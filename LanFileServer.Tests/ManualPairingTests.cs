using System.Net;
using System.Net.Http.Json;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
    private static (Srp6Client Client, ManualHello Hello) BeginManual(string code, string pin, byte[] salt)
    {
        var client = new Srp6Client();
        client.Init(Srp6StandardGroups.rfc5054_3072, new Sha256Digest(), new SecureRandom());
        var a = client.GenerateClientCredentials(salt, Encoding.ASCII.GetBytes("LFS-3.1:" + pin), Encoding.ASCII.GetBytes(code));
        return (client, new ManualHello(Convert.ToHexString(BigIntegers.AsUnsignedByteArray(384, a))));
    }

    private static ManualProof AnswerManual(Srp6Client client, ManualChallenge challenge)
    {
        client.CalculateSecret(new BigInteger(challenge.B, 16));
        var m1 = client.CalculateClientEvidenceMessage();
        return new ManualProof(challenge.Id, Convert.ToHexString(BigIntegers.AsUnsignedByteArray(32, m1)));
    }

    [Fact]
    public async Task ManualPairing_RequiresProofAndAdministrativeApproval()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var code = Assert.IsType<ManualPairing>(ticket.Manual).Code;
        Assert.Equal(8, code.Length);
        Assert.Throws<InvalidOperationException>(() => store.CreatePairRequest(new PairRequest { PairCode = code }));
        var info = await http.GetFromJsonAsync<ManualInfo>("/api/pair/manual/info");
        var (client, hello) = BeginManual(code, store.ListenerCertificate!.FingerprintSha256, Convert.FromHexString(info!.Salt));
        var challenge = await (await http.PostAsJsonAsync("/api/pair/manual/start", hello)).Content.ReadFromJsonAsync<ManualChallenge>();
        var proof = AnswerManual(client, challenge!);
        var response = await http.PostAsJsonAsync("/api/pair/manual/finish", proof);
        var result = await response.Content.ReadFromJsonAsync<ManualResult>();
        Assert.True(client.VerifyServerEvidenceMessage(new BigInteger(result!.M2, 16)));
        Assert.Empty(store.PairRequests());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/pair/manual/finish", proof)).StatusCode);
        var pending = store.CreatePairRequest(new PairRequest { ClientId = "one", PairCode = result.Claim });
        Assert.Equal("pending", pending.Status);
        Assert.Null(store.ManualInfo());
        Assert.Throws<InvalidOperationException>(() => store.CreatePairRequest(new PairRequest { ClientId = "two", PairCode = ticket.PairCode }));
    }

    [Fact]
    public async Task ManualPairing_BindsCertificateAndExpiresWithTicket()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        await using var app = await StartLoopbackAsync(store);
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var manual = ticket.Manual!;
        Assert.Null(store.ManualStart(new ManualHello(new string('0', 768))));
        for (int i = 0; i < 5; i++)
        {
            var (client, hello) = BeginManual(i == 0 ? "00000000" : manual.Code,
                i == 0 ? store.ListenerCertificate!.FingerprintSha256 : new string('0', 64), manual.Salt);
            var proof = AnswerManual(client, store.ManualStart(hello)!);
            Assert.Null(store.ManualFinish(proof));
            Assert.Null(store.ManualFinish(proof));
        }
        var (valid, offer) = BeginManual(manual.Code, store.ListenerCertificate!.FingerprintSha256, manual.Salt);
        Assert.Null(store.ManualStart(offer));
        store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var stale = AnswerManual(valid, store.ManualStart(offer)!);
        store.CreatePairTicket(TimeSpan.FromMinutes(2));
        Assert.Null(store.ManualFinish(stale));
        store.CreatePairTicket(TimeSpan.Zero);
        Assert.Null(store.ManualInfo());
        Assert.Empty(store.PairRequests());
    }
}
