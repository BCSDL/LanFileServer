namespace LanFileServer;

/// <summary>按共享目录所在的文件系统读取容量，不遍历目录或向客户端暴露物理路径。</summary>
internal sealed record StorageCapacity(string RootId, string Name, long? Total, long? Free)
{
    public bool Low => Total > 0 && Free <= Total / 10;

    internal static StorageCapacity Read(SharedRoot root)
    {
        var drive = ForDirectory(root.PhysicalPath);
        try
        {
            if (drive != null)
            {
                return new(root.Id, root.Name, drive.TotalSize, drive.AvailableFreeSpace);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 移动盘可能在两次系统调用之间断开。
        }
        return new(root.Id, root.Name, null, null);
    }

    internal static bool Insufficient(string folder, long required)
    {
        if (required <= 0)
        {
            return false;
        }
        try
        {
            return ForDirectory(folder)?.AvailableFreeSpace < required;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 无法读取配额的存储仍以实际文件系统写入结果为准。
            return false;
        }
    }

    private static DriveInfo? ForDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path) || FileAccessHelpers.PathTraversesReparsePoint(path))
            {
                return null;
            }
            if (OperatingSystem.IsWindows())
            {
                string? volume = Path.GetPathRoot(path);
                return volume is { Length: 3 } && volume[1] == ':' ? new DriveInfo(volume) : null;
            }
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + "/";
            return DriveInfo.GetDrives().Where(d => folder.StartsWith(
                d.Name == "/" ? "/" : d.Name.TrimEnd('/') + "/", StringComparison.Ordinal))
                .MaxBy(d => d.Name.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
