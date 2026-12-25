using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;

namespace LanFileServer;

internal sealed record ManualInfo(string Salt);
internal sealed record ManualHello(string A);
internal sealed record ManualChallenge(string Id, string B);
internal sealed record ManualProof(string Id, string M1);
internal sealed record ManualResult(string M2, string Claim);

/// <summary>只存在于一张未认领的局域网票据内。8 位短码从不作为普通配对凭据提交。</summary>
internal sealed class ManualPairing
{
    internal string Code { get; } = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal byte[] Salt { get; } = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, Srp6Server> _attempts = [];
    private int _remaining = 5;
    private string? _claim;

    internal bool Accepts(string value) => _claim != null && SecurityHelpers.FixedTimeEquals(_claim, value);

    // SRP-6a, RFC 5054 3072 位组，SHA-256。身份中绑定实际监听证书，不能转接到另一张证书。
    internal ManualChallenge? Start(ManualHello hello, string pin)
    {
        if (_remaining <= 0 || _claim != null || hello.A?.Length != 768 || !hello.A.All(Uri.IsHexDigit))
        {
            return null;
        }
        var group = Srp6StandardGroups.rfc5054_3072;
        var a = new BigInteger(hello.A, 16);
        if (a.SignValue <= 0 || a.CompareTo(group.N) >= 0)
        {
            return null;
        }
        _remaining--;
        var verifier = new Srp6VerifierGenerator();
        verifier.Init(group.N, group.G, new Sha256Digest());
        var v = verifier.GenerateVerifier(Salt, Encoding.ASCII.GetBytes("LFS-3.1:" + pin), Encoding.ASCII.GetBytes(Code));
        var server = new Srp6Server();
        server.Init(group, v, new Sha256Digest(), new SecureRandom());
        var b = server.GenerateServerCredentials();
        server.CalculateSecret(a);
        string id = SecurityHelpers.NewToken(18);
        _attempts.Add(id, server);
        return new ManualChallenge(id, Convert.ToHexString(BigIntegers.AsUnsignedByteArray(384, b)));
    }

    internal ManualResult? Finish(ManualProof proof)
    {
        if (proof.Id == null || !_attempts.Remove(proof.Id, out var server) ||
            proof.M1?.Length != 64 || !proof.M1.All(Uri.IsHexDigit) ||
            !server.VerifyClientEvidenceMessage(new BigInteger(proof.M1, 16)))
        {
            return null;
        }
        _attempts.Clear();
        _claim = SecurityHelpers.NewToken(32);
        return new ManualResult(Convert.ToHexString(BigIntegers.AsUnsignedByteArray(32,
            server.CalculateServerEvidenceMessage())), _claim);
    }

    internal static IResult Exchange(HttpRequest request, Func<object?> action)
    {
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        if (!request.IsHttps || request.HttpContext.Connection.RemoteIpAddress is not { } ip || !IpNetwork.IsPrivate(ip))
        {
            return Results.NotFound();
        }
        return action() is { } result ? Results.Ok(result) : Results.BadRequest("手动配对失败，请核对地址或生成新码");
    }
}

public sealed partial class ServerStore
{
    private bool SupportsManualPairing() =>
        _config.NetworkSecurity.DeploymentMode == DeploymentModes.Lan &&
        _config.NetworkSecurity.HttpsMode == HttpsModes.SelfSigned && _config.NetworkSecurity.EnableHttps &&
        ListenerCertificate is { Available: true, FingerprintSha256.Length: 64 };

    private ManualPairing? CurrentManual() => SupportsManualPairing()
        ? _pairTickets.SingleOrDefault(x => x.ExpiresAt > DateTime.UtcNow && x.ClaimedRequestId == null)?.Manual
        : null;

    internal ManualInfo? ManualInfo()
    {
        lock (_sync)
        {
            return CurrentManual() is { } manual ? new ManualInfo(Convert.ToHexString(manual.Salt)) : null;
        }
    }

    internal ManualChallenge? ManualStart(ManualHello hello)
    {
        lock (_sync)
        {
            return CurrentManual()?.Start(hello, ListenerCertificate!.FingerprintSha256);
        }
    }

    internal ManualResult? ManualFinish(ManualProof proof)
    {
        lock (_sync)
        {
            return CurrentManual()?.Finish(proof);
        }
    }
}
