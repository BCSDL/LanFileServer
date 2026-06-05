namespace LanFileServer;

/// <summary>
/// Validates configured shared roots so file-management APIs cannot expose protected system areas.
/// </summary>
public static class SharedRootSafety
{
    private const string ProtectedRootMessage = "不要共享磁盘根目录、Windows、Program Files 或 ProgramData 等系统目录。请改为共享明确的业务文件夹。";
    private const string ProtectedDirectShareMessage = "不要临时分享磁盘根目录、Windows、Program Files、ProgramData 等系统目录或其中的文件。请改为分享明确的业务文件。";
    private const string ReparsePointMessage = "不要分享符号链接、快捷映射或其他重解析点。请直接分享真实文件夹或文件。";

    /// <summary>Normalizes user-entered Windows drive shorthand such as D\Share into D:\Share.</summary>
    public static string NormalizeConfiguredPhysicalPath(string physicalPath)
    {
        string trimmed = physicalPath.Trim().Trim('"');
        if (OperatingSystem.IsWindows() &&
            trimmed.Length >= 2 &&
            char.IsLetter(trimmed[0]) &&
            (trimmed[1] == Path.DirectorySeparatorChar || trimmed[1] == Path.AltDirectorySeparatorChar))
        {
            trimmed = $"{trimmed[0]}:{trimmed[1..]}";
        }

        return Path.GetFullPath(trimmed);
    }

    /// <summary>Throws when a shared root points at a protected system area.</summary>
    public static void EnsureSharedRootAllowed(string physicalPath)
    {
        if (IsProtectedSharedRoot(physicalPath))
        {
            throw new InvalidOperationException(ProtectedRootMessage);
        }
    }

    /// <summary>Throws when a direct temporary-share path points at protected or redirected storage.</summary>
    public static void EnsureDirectSharePathAllowed(string physicalPath)
    {
        string fullPath = Path.GetFullPath(physicalPath);
        if (IsProtectedSharedRoot(fullPath))
        {
            throw new InvalidOperationException(ProtectedDirectShareMessage);
        }

        if (IsReparsePoint(fullPath))
        {
            throw new InvalidOperationException(ReparsePointMessage);
        }
    }

    /// <summary>Returns true when the root is a drive root or protected system directory.</summary>
    public static bool IsProtectedSharedRoot(string physicalPath)
    {
        string expandedPath = Path.GetFullPath(physicalPath);
        string fullPath = NormalizeForComparison(expandedPath);

        string? driveRoot = Path.GetPathRoot(expandedPath);
        if (!string.IsNullOrWhiteSpace(driveRoot) &&
            string.Equals(fullPath, NormalizeForComparison(driveRoot), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string protectedDirectory in ProtectedDirectories())
        {
            if (string.IsNullOrWhiteSpace(protectedDirectory))
            {
                continue;
            }

            string protectedPath = NormalizeForComparison(protectedDirectory);
            if (fullPath.Equals(protectedPath, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(protectedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> ProtectedDirectories()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.System);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    }

    private static string NormalizeForComparison(string path)
    {
        return Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }
}
