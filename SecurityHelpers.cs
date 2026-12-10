using System.Security.Cryptography;
using System.Text;

namespace LanFileServer;

/// <summary>
/// Provides cryptographic identifiers, pairing codes, token hashes, and bearer-token extraction helpers.
/// </summary>
public static class SecurityHelpers
{
    /// <summary>Creates a random hexadecimal identifier with a stable human-readable prefix.</summary>
    public static string NewId(string prefix, int bytes = 8)
    {
        return $"{prefix}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant()}";
    }

    /// <summary>Creates a URL-safe random token suitable for admin and client authorization.</summary>
    public static string NewToken(int bytes = 32)
    {
        return Base64Url(RandomNumberGenerator.GetBytes(bytes));
    }

    /// <summary>Creates a six-digit pairing code for short-lived QR/device pairing flows.</summary>
    public static string NewPairCode()
    {
        return RandomNumberGenerator.GetInt32(100000, 999999).ToString();
    }

    /// <summary>Computes the lowercase SHA-256 hash used for stored client token hashes and fingerprints.</summary>
    public static string Sha256(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>使用固定时间比较两个 ASCII 安全值，避免凭据比较泄露时序信息。</summary>
    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left == null || right == null)
        {
            return false;
        }

        byte[] leftBytes = Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
            CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    /// <summary>Reads a bearer token from an HTTP Authorization header, returning an empty string when absent.</summary>
    public static string ExtractBearerToken(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var header))
        {
            return "";
        }

        string value = header.ToString().Trim();
        const string prefix = "Bearer ";

        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value[prefix.Length..].Trim()
            : value;
    }

    private static string Base64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
