using System.IO.Compression;
using Microsoft.AspNetCore.StaticFiles;

namespace LanFileServer;

/// <summary>
/// File-system helpers for safe path resolution, metadata projection, streaming, and zip creation.
/// </summary>
public static class FileAccessHelpers
{
    private static readonly EnumerationOptions RecursiveZipEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    /// <summary>Creates a file result with content-type detection and range support.</summary>
    public static IResult FileResult(string fullPath, bool download)
    {
        var provider = new FileExtensionContentTypeProvider();
        if (!provider.TryGetContentType(fullPath, out string? contentType))
        {
            contentType = "application/octet-stream";
        }

        return Results.File(
            fileStream: File.OpenRead(fullPath),
            contentType: contentType,
            fileDownloadName: download ? Path.GetFileName(fullPath) : null,
            enableRangeProcessing: true);
    }

    /// <summary>
    /// Resolves a user-provided relative path under a root folder and rejects directory traversal.
    /// </summary>
    public static string SafePath(string root, string? relativePath)
    {
        string normalizedRelative = NormalizeRelativePath(relativePath)
            .Replace('/', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);

        string rootFullPath = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(rootFullPath, normalizedRelative));

        if (!fullPath.Equals(rootFullPath, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(rootFullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("非法路径");
        }

        EnsureNoReparsePointTraversal(rootFullPath, fullPath);

        return fullPath;
    }

    /// <summary>判断现有文件或目录是否为符号链接、junction 等重解析点。</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>判断从卷根目录到指定路径的任一现有节点是否为重解析点。</summary>
    public static bool PathTraversesReparsePoint(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? pathRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(pathRoot))
        {
            return IsReparsePoint(fullPath);
        }

        string current = pathRoot;
        string relative = Path.GetRelativePath(pathRoot, fullPath);
        foreach (string segment in relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePoint(current))
            {
                return true;
            }

            if (!File.Exists(current) && !Directory.Exists(current))
            {
                break;
            }
        }

        return false;
    }

    /// <summary>Normalizes a browser/API path into a slash-based relative path without a leading slash.</summary>
    public static string NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return "";
        }

        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    private static void EnsureNoReparsePointTraversal(string rootFullPath, string fullPath)
    {
        if (PathTraversesReparsePoint(rootFullPath))
        {
            throw new UnauthorizedAccessException("共享路径不能使用符号链接或 junction");
        }

        string relative = Path.GetRelativePath(rootFullPath, fullPath);
        if (relative == ".")
        {
            return;
        }

        string current = rootFullPath;
        foreach (string segment in relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePoint(current))
            {
                throw new UnauthorizedAccessException("路径包含符号链接或 junction，已拒绝访问");
            }

            if (!File.Exists(current) && !Directory.Exists(current))
            {
                break;
            }
        }
    }

    /// <summary>Validates and trims a single file-system entry name without accepting a path.</summary>
    public static bool TryNormalizeEntryName(string? value, out string normalizedName)
    {
        normalizedName = value?.Trim() ?? "";
        return !string.IsNullOrWhiteSpace(normalizedName) &&
               normalizedName is not "." and not ".." &&
               !normalizedName.EndsWith('.') &&
               normalizedName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
               string.Equals(normalizedName, Path.GetFileName(normalizedName), StringComparison.Ordinal);
    }

    /// <summary>Converts a physical path under a shared root into the virtual API path used by clients.</summary>
    public static string ToVirtualPath(string root, string fullPath)
    {
        string relative = Path.GetRelativePath(root, fullPath);
        return relative == "." ? "/" : "/" + relative.Replace("\\", "/");
    }

    /// <summary>Projects a physical file or folder into API metadata.</summary>
    public static FileItem ToFileItem(SharedRoot root, string fullPath, string? effectivePermission = null)
    {
        bool isDir = Directory.Exists(fullPath);
        DateTime modifiedUtc = isDir ? Directory.GetLastWriteTimeUtc(fullPath) : File.GetLastWriteTimeUtc(fullPath);
        long size = isDir ? 0 : new FileInfo(fullPath).Length;

        return new FileItem
        {
            RootId = root.Id,
            Name = Path.GetFileName(fullPath),
            Path = ToVirtualPath(root.PhysicalPath, fullPath),
            Type = isDir ? "folder" : "file",
            Size = size,
            ModifiedTime = new DateTimeOffset(modifiedUtc).ToUnixTimeMilliseconds(),
            Etag = isDir ? $"dir-{modifiedUtc.Ticks}" : $"{size}-{modifiedUtc.Ticks}",
            Permission = string.IsNullOrWhiteSpace(effectivePermission)
                ? root.Permission
                : Permissions.Normalize(effectivePermission)
        };
    }

    /// <summary>Normalizes selected files/folders and removes duplicates before batch operations.</summary>
    public static List<FileSelection> NormalizeSelections(List<FileSelection>? items)
    {
        return (items ?? new List<FileSelection>())
            .Where(x => !string.IsNullOrWhiteSpace(x.RootId))
            .Select(x => new FileSelection
            {
                RootId = x.RootId.Trim(),
                Path = NormalizeRelativePath(x.Path)
            })
            .DistinctBy(x => $"{x.RootId}:{x.Path}", StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Adds a shared-root file or folder to a zip archive.</summary>
    public static void AddToZip(ZipArchive archive, SharedRoot root, string fullPath, HashSet<string> addedEntries)
    {
        if (File.Exists(fullPath))
        {
            AddFileToZip(archive, root, fullPath, addedEntries);
            return;
        }

        if (!Directory.Exists(fullPath))
        {
            return;
        }

        AddDirectoryToZip(archive, root, fullPath, addedEntries);
        foreach (var directory in Directory.EnumerateDirectories(fullPath, "*", RecursiveZipEnumeration))
        {
            AddDirectoryToZip(archive, root, directory, addedEntries);
        }

        foreach (var file in Directory.EnumerateFiles(fullPath, "*", RecursiveZipEnumeration))
        {
            AddFileToZip(archive, root, file, addedEntries);
        }
    }

    /// <summary>Adds an arbitrary physical file or folder to a temporary-share zip archive.</summary>
    public static void AddDirectPathToZip(
        ZipArchive archive,
        string fullPath,
        HashSet<string> addedEntries,
        string? baseNameOverride = null)
    {
        string baseName = string.IsNullOrWhiteSpace(baseNameOverride)
            ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : baseNameOverride.Trim().TrimEnd('/');

        if (File.Exists(fullPath))
        {
            AddDirectFileToZip(archive, fullPath, baseName, addedEntries);
            return;
        }

        if (!Directory.Exists(fullPath))
        {
            return;
        }

        string directoryEntry = baseName.TrimEnd('/') + "/";
        if (addedEntries.Add(directoryEntry))
        {
            archive.CreateEntry(directoryEntry);
        }

        foreach (var directory in Directory.EnumerateDirectories(fullPath, "*", RecursiveZipEnumeration))
        {
            string relative = Path.GetRelativePath(fullPath, directory).Replace("\\", "/");
            string entryName = $"{baseName}/{relative}/";
            if (addedEntries.Add(entryName))
            {
                archive.CreateEntry(entryName);
            }
        }

        foreach (var file in Directory.EnumerateFiles(fullPath, "*", RecursiveZipEnumeration))
        {
            string relative = Path.GetRelativePath(fullPath, file).Replace("\\", "/");
            AddDirectFileToZip(archive, file, $"{baseName}/{relative}", addedEntries);
        }
    }

    private static string ZipEntryName(SharedRoot root, string fullPath)
    {
        string relative = Path.GetRelativePath(root.PhysicalPath, fullPath).Replace("\\", "/");
        string rootName = string.IsNullOrWhiteSpace(root.Name) ? root.Id : root.Name;
        return relative == "." ? $"{rootName}/" : $"{rootName}/{relative}";
    }

    private static void AddDirectoryToZip(ZipArchive archive, SharedRoot root, string fullPath, HashSet<string> addedEntries)
    {
        string entryName = ZipEntryName(root, fullPath).TrimEnd('/') + "/";
        if (addedEntries.Add(entryName))
        {
            archive.CreateEntry(entryName);
        }
    }

    private static void AddFileToZip(ZipArchive archive, SharedRoot root, string fullPath, HashSet<string> addedEntries)
    {
        string entryName = ZipEntryName(root, fullPath);
        if (!addedEntries.Add(entryName))
        {
            return;
        }

        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        using var entryStream = entry.Open();
        using var fileStream = File.OpenRead(fullPath);
        fileStream.CopyTo(entryStream);
    }

    private static void AddDirectFileToZip(ZipArchive archive, string fullPath, string entryName, HashSet<string> addedEntries)
    {
        if (!addedEntries.Add(entryName))
        {
            return;
        }

        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        using var entryStream = entry.Open();
        using var fileStream = File.OpenRead(fullPath);
        fileStream.CopyTo(entryStream);
    }
}
