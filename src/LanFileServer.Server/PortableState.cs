using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace LanFileServer;

/// <summary>无桌面实例的持久化目录、进程锁与只读管理命令。</summary>
internal static class PortableState
{
    internal const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static string DirectoryPath(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrEmpty(home))
            {
                throw new InvalidOperationException("请指定 LANFILESERVER_CONFIG_DIR 专用目录。");
            }
            configured = Path.Combine(home, "LanFileServer.Server");
        }
        if (!Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException("LANFILESERVER_CONFIG_DIR 必须是绝对路径。");
        }
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        if (path == Path.GetPathRoot(path) || FileAccessHelpers.PathTraversesReparsePoint(path))
        {
            throw new InvalidOperationException("配置目录不能是卷根目录或符号链接。");
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, Private);
            if ((File.GetUnixFileMode(path) & ~Private) != 0)
            {
                throw new InvalidOperationException($"配置目录仅允许服务账号访问，请检查权限 (0700)：{path}");
            }
        }
        return path;
    }

    internal static FileStream LockInstance() =>
        File.Open(Path.Combine(AppPaths.ConfigDirectory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // 服务运行期间只读配置，避免辅助命令与服务并发写入。
    internal static string ReadAdminToken()
    {
        using var file = File.Open(AppPaths.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var config = JsonSerializer.Deserialize<ServerConfig>(file) ?? throw new InvalidDataException("配置为空");
        return LocalSecretProtector.Unprotect(config.ProtectedAdminToken) ?? throw new InvalidDataException("管理密钥未初始化");
    }
}

/// <summary>无桌面宿主使用独立的 ASP.NET Core 数据保护密钥环，不读取 Windows DPAPI 配置。</summary>
public static class LocalSecretProtector
{
    private const string Prefix = "lfs-dp1:";
    internal static X509KeyStorageFlags ListenerKeyStorage => OperatingSystem.IsWindows()
        ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;

    private static IDataProtector Protector(bool writing)
    {
        var keys = new DirectoryInfo(Path.Combine(AppPaths.ConfigDirectory, "keys"));
        if (FileAccessHelpers.PathTraversesReparsePoint(keys.FullName) ||
            (!writing && (!keys.Exists || !keys.EnumerateFiles("key-*.xml").Any())))
        {
            throw new CryptographicException("无法读取密钥目录，请从同一份备份恢复配置及 keys。");
        }
        var provider = DataProtectionProvider.Create(keys, builder =>
        {
            builder.SetApplicationName("LanFileServer.Server");
            if (!writing)
            {
                builder.DisableAutomaticKeyGeneration();
            }
        });
        return provider.CreateProtector("LanFileServer.LocalSecrets.v1");
    }

    /// <summary>加密本机配置中的管理密钥和 PFX 密码。</summary>
    public static string Protect(string value) =>
        string.IsNullOrEmpty(value) ? "" : Prefix + Protector(true).Protect(value);

    /// <summary>只接受由本实例密钥环加密的值。</summary>
    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return null;
        }
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("配置格式不兼容，请使用独立的无桌面配置目录。");
        }
        return Protector(false).Unprotect(protectedValue[Prefix.Length..]);
    }
}
