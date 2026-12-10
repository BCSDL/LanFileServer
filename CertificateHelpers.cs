using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanFileServer;

/// <summary>管理 HTTPS 证书的生成、加载和指纹计算。</summary>
public static class CertificateHelpers
{
    /// <summary>验证公网直连 PFX 是否可读取、含私钥、未过期并匹配配置域名。</summary>
    public static void ValidatePublicPfx(string path, string? password, string host)
    {
        using X509Certificate2 certificate = LoadPfx(path, password, X509KeyStorageFlags.EphemeralKeySet);
        DateTime now = DateTime.UtcNow;
        if (!certificate.HasPrivateKey)
        {
            throw new InvalidOperationException("PFX 证书不包含私钥");
        }
        if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now.AddDays(7))
        {
            throw new InvalidOperationException("PFX 证书尚未生效或将在 7 天内过期");
        }
        if (!certificate.MatchesHostname(host, allowWildcards: true, allowCommonName: false))
        {
            throw new InvalidOperationException($"PFX 证书不匹配公网域名 {host}");
        }
    }

    /// <summary>根据配置加载当前 HTTPS 证书；自签名模式会在缺失时自动生成。</summary>
    public static X509Certificate2? LoadHttpsCertificate(ServerStore store)
    {
        // Windows TLS 监听器需要可供 Schannel 打开的密钥。证书释放时清理本次导入的密钥。
        return LoadHttpsCertificate(store, LocalSecretProtector.ListenerKeyStorage);
    }

    private static X509Certificate2? LoadHttpsCertificate(ServerStore store, X509KeyStorageFlags flags)
    {
        var config = store.DeviceSnapshot();
        var security = config.NetworkSecurity;
        if (!security.EnableHttps || string.Equals(security.HttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(security.HttpsMode, HttpsModes.Pfx, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(security.PfxPath))
            {
                throw new InvalidOperationException("HTTPS PFX 模式需要配置 PfxPath。");
            }

            string? password = LocalSecretProtector.Unprotect(security.ProtectedPfxPassword) ?? security.PfxPassword;
            return LoadPfx(security.PfxPath, password, flags);
        }

        return LoadOrCreateSelfSigned(config.ServerName, flags);
    }

    /// <summary>返回当前 HTTPS 证书的公开元数据，失败时返回不可用状态。</summary>
    public static HttpsCertificateInfo GetHttpsCertificateInfo(ServerStore store)
    {
        try
        {
            using X509Certificate2? certificate = LoadHttpsCertificate(store, X509KeyStorageFlags.EphemeralKeySet);
            if (certificate == null)
            {
                return new HttpsCertificateInfo { Available = false };
            }

            return FromCertificate(certificate);
        }
        catch (Exception ex)
        {
            return new HttpsCertificateInfo
            {
                Available = false,
                Error = ex.Message
            };
        }
    }

    /// <summary>计算证书原始 DER 数据的 SHA-256 指纹。</summary>
    public static string CertificateFingerprintSha256(X509Certificate2 certificate)
    {
        return Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    }

    private static X509Certificate2 LoadPfx(string path, string? password, X509KeyStorageFlags flags)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("找不到配置的 HTTPS PFX 证书。", fullPath);
        }

        return X509CertificateLoader.LoadPkcs12FromFile(fullPath, password, CompatibleFlags(flags));
    }

    // macOS 的 Keychain 不支持临时 PFX 密钥导入。
    private static X509KeyStorageFlags CompatibleFlags(X509KeyStorageFlags flags) =>
        OperatingSystem.IsMacOS() ? flags & ~X509KeyStorageFlags.EphemeralKeySet : flags;

    private static X509Certificate2 LoadOrCreateSelfSigned(string serverName, X509KeyStorageFlags flags)
    {
        if (File.Exists(AppPaths.SelfSignedCertificatePath))
        {
            var existing = LoadPfx(AppPaths.SelfSignedCertificatePath, null, flags);
            if (existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
            {
                return existing;
            }

            existing.Dispose();
        }

        Directory.CreateDirectory(AppPaths.CertificateDirectory);
        using X509Certificate2 generated = CreateSelfSigned(serverName);
        byte[] pfx = generated.Export(X509ContentType.Pkcs12);
        File.WriteAllBytes(AppPaths.SelfSignedCertificatePath, pfx);
        return LoadPfx(AppPaths.SelfSignedCertificatePath, null, flags);
    }

    private static X509Certificate2 CreateSelfSigned(string serverName)
    {
        using RSA rsa = RSA.Create(2048);
        string subjectName = string.IsNullOrWhiteSpace(serverName) ? Environment.MachineName : serverName.Trim();
        var subject = new X500DistinguishedName($"CN={EscapeDistinguishedName(subjectName)}");
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new("1.3.6.1.5.5.7.3.1")
                },
                critical: false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        if (!string.IsNullOrWhiteSpace(subjectName) && !IPAddress.TryParse(subjectName, out _))
        {
            san.AddDnsName(subjectName);
        }

        san.AddIpAddress(IPAddress.Loopback);
        if (IPAddress.TryParse(NetworkHelpers.GetLocalIPv4(), out var localAddress))
        {
            san.AddIpAddress(localAddress);
        }

        request.CertificateExtensions.Add(san.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(3));
        return X509CertificateLoader.LoadPkcs12(
            certificate.Export(X509ContentType.Pkcs12),
            null,
            CompatibleFlags(X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable));
    }

    internal static HttpsCertificateInfo FromCertificate(X509Certificate2 certificate)
    {
        return new HttpsCertificateInfo
        {
            Available = true,
            Subject = certificate.Subject,
            Issuer = certificate.Issuer,
            NotBefore = certificate.NotBefore.ToUniversalTime(),
            NotAfter = certificate.NotAfter.ToUniversalTime(),
            FingerprintSha256 = CertificateFingerprintSha256(certificate)
        };
    }

    private static string EscapeDistinguishedName(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal);
    }
}

/// <summary>HTTPS 证书对外公开的安全元数据。</summary>
public sealed class HttpsCertificateInfo
{
    /// <summary>当前是否成功加载了 HTTPS 证书。</summary>
    public bool Available { get; set; }

    /// <summary>证书主题。</summary>
    public string Subject { get; set; } = "";

    /// <summary>证书签发者。</summary>
    public string Issuer { get; set; } = "";

    /// <summary>证书生效时间，UTC。</summary>
    public DateTime? NotBefore { get; set; }

    /// <summary>证书过期时间，UTC。</summary>
    public DateTime? NotAfter { get; set; }

    /// <summary>证书 SHA-256 指纹；移动端应保存并校验这个值。</summary>
    public string FingerprintSha256 { get; set; } = "";

    /// <summary>证书不可用时的错误说明。</summary>
    public string? Error { get; set; }
}
