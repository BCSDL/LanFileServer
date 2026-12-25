using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace LanFileServer;

/// <summary>
/// File-system helpers for safe path resolution, metadata projection, streaming, and zip creation.
/// </summary>
public static class FileAccessHelpers
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>Creates a file result with content-type detection and range support.</summary>
    public static IResult FileResult(string fullPath, bool download, bool includeValidators = false)
    {
        if (!ContentTypes.TryGetContentType(fullPath, out string? contentType))
        {
            contentType = "application/octet-stream";
        }

        var stream = File.OpenRead(fullPath);
        try
        {
            // 从打开的文件句柄取元数据，避免替换文件时把新版本标识附在旧流上。
            DateTime? modified = includeValidators ? File.GetLastWriteTimeUtc(stream.SafeFileHandle) : null;
            return Results.File(
                fileStream: stream,
                contentType: contentType,
                fileDownloadName: download ? Path.GetFileName(fullPath) : null,
                lastModified: modified,
                entityTag: modified.HasValue
                    ? new EntityTagHeaderValue($"\"{FileVersion(stream.Length, modified.Value)}\"")
                    : null,
                enableRangeProcessing: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // 串行化应用内版本校验与最终文件操作，传输和摘要计算不持锁。
    internal static readonly object MutationGate = new();

    internal static string FileVersion(long size, DateTime modifiedUtc) => $"{size}-{modifiedUtc.Ticks}";

    internal static async Task<bool> MatchesAsync(string path, string digest, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await System.Security.Cryptography.SHA256.HashDataAsync(input, token);
        return digest.Equals(Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase);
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
        if (IsUploadStage(fullPath))
        {
            throw new UnauthorizedAccessException("上传暂存文件不可访问");
        }

        if (!fullPath.Equals(rootFullPath, SharedRootSafety.Comparison) &&
            !fullPath.StartsWith(rootFullPath + Path.DirectorySeparatorChar, SharedRootSafety.Comparison))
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
               !normalizedName.Contains('\\') &&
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
    public static FileItem ToFileItem(SharedRoot root, string fullPath, string? effectivePermission = null, FileRights? rights = null)
    {
        bool isDir = Directory.Exists(fullPath);
        DateTime modifiedUtc = isDir ? Directory.GetLastWriteTimeUtc(fullPath) : File.GetLastWriteTimeUtc(fullPath);
        long size = isDir ? 0 : new FileInfo(fullPath).Length;

        return new FileItem
        {
            RootId = root.Id,
            Rights = rights ?? new(),
            Name = Path.GetFileName(fullPath),
            Path = ToVirtualPath(root.PhysicalPath, fullPath),
            Type = isDir ? "folder" : "file",
            Size = size,
            ModifiedTime = new DateTimeOffset(modifiedUtc).ToUnixTimeMilliseconds(),
            Etag = isDir ? $"dir-{modifiedUtc.Ticks}" : FileVersion(size, modifiedUtc),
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
                Etag = x.Etag,
                Path = NormalizeRelativePath(x.Path)
            })
            .DistinctBy(x => $"{x.RootId}:{x.Path}", SharedRootSafety.Comparer)
            .ToList();
    }

    internal static bool IsUploadStage(string path)
    {
        string name = Path.GetFileName(path);
        return name.StartsWith(".lfs-", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
            name.Length == 42 && Guid.TryParseExact(name.AsSpan(5, 32), "N", out _);
    }

    /// <summary>在目标目录暂存上传，完整写入并关闭文件后才替换原件。</summary>
    public static async Task SaveUploadAsync(Stream source, string destination, CancellationToken cancellationToken,
        Func<bool>? mayCommit = null, string? expectedSha256 = null, bool overwrite = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string stage = Path.Combine(directory, $".lfs-{Guid.NewGuid():N}.part");
        var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (output)
            {
                await source.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            if (expectedSha256 != null && !await MatchesAsync(stage, expectedSha256, cancellationToken))
            {
                throw new InvalidDataException("文件校验失败");
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (MutationGate)
            {
                if (mayCommit != null && !mayCommit())
                {
                    throw new UnauthorizedAccessException("共享路径或写入权限已变更");
                }
                File.Move(stage, destination, overwrite);
            }
        }
        catch
        {
            File.Delete(stage);
            throw;
        }
    }
}
