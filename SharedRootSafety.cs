namespace LanFileServer;

/// <summary>
/// Validates configured shared roots so file-management APIs cannot expose protected system areas.
/// </summary>
public static class SharedRootSafety
{
    private const string ProtectedRootMessage = "不能共享卷根目录、系统目录或服务端配置目录。请改为共享明确的业务文件夹。";
    internal static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    /// <summary>Normalizes user-entered Windows drive shorthand such as D\Share into D:\Share.</summary>
    public static string NormalizePhysicalPath(string physicalPath)
    {
        string trimmed = physicalPath.Trim().Trim('"');
        if (!OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(trimmed))
        {
            throw new InvalidOperationException("请输入服务端的绝对路径。");
        }
        if (OperatingSystem.IsWindows() &&
            trimmed.Length >= 2 &&
            char.IsLetter(trimmed[0]) &&
            (trimmed[1] == Path.DirectorySeparatorChar || trimmed[1] == Path.AltDirectorySeparatorChar))
        {
            trimmed = $"{trimmed[0]}:{trimmed[1..]}";
        }

        return Path.GetFullPath(trimmed);
    }

    /// <summary>Normalizes a configured shared-root path into an absolute physical path.</summary>
    public static string NormalizeConfiguredPhysicalPath(string physicalPath)
    {
        return NormalizePhysicalPath(physicalPath);
    }

    /// <summary>Normalizes command-line file arguments and rejoins paths that were split at spaces.</summary>
    public static List<string> NormalizeCommandLinePaths(IEnumerable<string> rawPaths)
    {
        var parts = rawPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Trim('"'))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        var paths = new List<string>();
        for (int index = 0; index < parts.Count;)
        {
            string? matchedPath = null;
            int nextIndex = index + 1;

            for (int end = parts.Count; end > index; end--)
            {
                string candidate = string.Join(" ", parts.Skip(index).Take(end - index));
                if (TryNormalizeExistingPath(candidate, out string normalized))
                {
                    matchedPath = normalized;
                    nextIndex = end;
                    break;
                }
            }

            if (matchedPath == null)
            {
                matchedPath = NormalizePhysicalPath(parts[index]);
            }

            paths.Add(matchedPath);
            index = nextIndex;
        }

        return paths
            .Distinct(Comparer)
            .ToList();
    }

    /// <summary>Throws when a shared root points at a protected system area.</summary>
    public static void EnsureSharedRootAllowed(string physicalPath)
    {
        if (IsProtectedSharedRoot(physicalPath))
        {
            throw new InvalidOperationException(ProtectedRootMessage);
        }

        if (FileAccessHelpers.PathTraversesReparsePoint(physicalPath))
        {
            throw new InvalidOperationException("不要把符号链接或 junction 直接配置为共享路径，请选择真实业务文件夹。");
        }
    }

    /// <summary>Returns true when the root is a drive root or protected system directory.</summary>
    public static bool IsProtectedSharedRoot(string physicalPath)
    {
        if (!Path.IsPathFullyQualified(physicalPath))
        {
            return true;
        }
        string expandedPath = Path.GetFullPath(physicalPath);
        string fullPath = NormalizeForComparison(expandedPath);

        string? driveRoot = Path.GetPathRoot(expandedPath);
        if (!string.IsNullOrWhiteSpace(driveRoot) &&
            string.Equals(fullPath, NormalizeForComparison(driveRoot), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!AppPaths.DesktopIntegration)
        {
            string state = NormalizeForComparison(AppPaths.ConfigDirectory);
            if (Within(state, fullPath) || Within(fullPath, state))
            {
                return true;
            }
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

    private static bool Within(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static bool IsBlockedDirectPath(string path)
    {
        if (IsProtectedSharedRoot(path))
        {
            return true;
        }

        string full = NormalizeForComparison(path);
        string config = NormalizeForComparison(AppPaths.ConfigDirectory);
        return Within(full, config) || Within(config, full);
    }

    private static IEnumerable<string> ProtectedDirectories()
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (string systemPath in new[] { "/bin", "/boot", "/dev", "/etc", "/proc", "/root", "/run",
                "/sbin", "/sys", "/usr", "/System", "/Library", "/private/etc", "/private/var/db", "/var/lib", "/var/log" })
            {
                yield return systemPath;
            }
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

    private static bool TryNormalizeExistingPath(string path, out string normalized)
    {
        try
        {
            normalized = NormalizePhysicalPath(path);
            return File.Exists(normalized) || Directory.Exists(normalized);
        }
        catch
        {
            normalized = "";
            return false;
        }
    }

}
