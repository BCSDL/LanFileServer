using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace LanFileServer;

/// <summary>使用 Windows DPAPI 保护只应由本机服务读取的配置秘密。</summary>
public static class LocalSecretProtector
{
    internal static X509KeyStorageFlags ListenerKeyStorage => WindowsServiceHelpers.IsWindowsService()
        ? X509KeyStorageFlags.MachineKeySet
        : X509KeyStorageFlags.UserKeySet;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LanFileServer.NetworkSecurity.v1");

    /// <summary>使用 LocalMachine 范围加密秘密，便于 Windows 服务重启后读取。</summary>
    public static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        byte[] protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(value),
            Entropy,
            DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(protectedBytes);
    }

    /// <summary>解密 DPAPI 值；无值时返回 null。</summary>
    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return null;
        }
        byte[] bytes = ProtectedData.Unprotect(
            Convert.FromBase64String(protectedValue),
            Entropy,
            DataProtectionScope.LocalMachine);
        return Encoding.UTF8.GetString(bytes);
    }
}
