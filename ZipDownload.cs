using System.IO.Compression;
using System.IO.Pipelines;

namespace LanFileServer;

/// <summary>先核对所有选项，再逐个读取文件并异步写入 HTTP 响应。</summary>
internal sealed class ZipDownload(CancellationToken cancellation)
{
    private static readonly EnumerationOptions Recursive = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };
    private readonly List<(string Path, string Name, bool IsDirectory)> _sources = [];
    private readonly Dictionary<string, string> _rootNames = new(StringComparer.OrdinalIgnoreCase);

    public bool Add(string path, string name, SharedRoot? root = null)
    {
        bool directory = Directory.Exists(path);
        if ((!directory && !File.Exists(path)) || FileAccessHelpers.PathTraversesReparsePoint(path) ||
            FileAccessHelpers.IsUploadStage(path))
        {
            return false;
        }

        if (root != null)
        {
            if (!_rootNames.TryGetValue(root.Id, out string? prefix))
            {
                string label = SafeLabel(root.Name);
                prefix = label;
                for (int i = 2; _rootNames.Values.Contains(prefix, StringComparer.OrdinalIgnoreCase); i++)
                {
                    prefix = $"{label} ({i})";
                }
                _rootNames.Add(root.Id, prefix);
            }
            string relative = Path.GetRelativePath(root.PhysicalPath, path).Replace('\\', '/');
            name = relative == "." ? prefix : $"{prefix}/{relative}";
        }
        else
        {
            name = SafeLabel(name);
        }

        _sources.Add((path, name, directory));
        return true;
    }

    private static string SafeLabel(string name)
    {
        string label = string.Join("-", name.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(label) ? "files" : label;
    }

    public IResult Result(string fileName)
    {
        return Results.Stream(WriteAsync, "application/zip", fileName);
    }

    internal async Task WriteAsync(Stream output)
    {
        cancellation.ThrowIfCancellationRequested();
        var writer = PipeWriter.Create(output, new StreamPipeWriterOptions(leaveOpen: true));
        try
        {
            using var buffer = new ArchiveOutput(writer);
            await WriteArchiveAsync(buffer);
            await writer.FlushAsync(cancellation);
        }
        finally
        {
            await writer.CompleteAsync();
        }
    }

    private async Task WriteArchiveAsync(ArchiveOutput output)
    {
        cancellation.ThrowIfCancellationRequested();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, cancellation);
        foreach (var (path, name, directory) in _sources)
        {
            cancellation.ThrowIfCancellationRequested();
            await AddEntryAsync(path, name, directory);
            if (!directory)
            {
                continue;
            }

            foreach (string child in Directory.EnumerateFileSystemEntries(path, "*", Recursive))
            {
                cancellation.ThrowIfCancellationRequested();
                if (FileAccessHelpers.IsUploadStage(child))
                {
                    continue;
                }
                string relative = Path.GetRelativePath(path, child).Replace('\\', '/');
                await AddEntryAsync(child, $"{name}/{relative}", Directory.Exists(child));
            }
        }

        async Task AddEntryAsync(string path, string name, bool directory)
        {
            await output.FlushIfFullAsync(cancellation);
            if (!added.Add(name))
            {
                return;
            }
            if (directory)
            {
                var folder = archive.CreateEntry(name + "/");
                await using var empty = await folder.OpenAsync(cancellation);
                return;
            }

            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var entry = archive.CreateEntry(name, CompressionFor(path));
            DateTimeOffset modified = File.GetLastWriteTime(path);
            if (modified.Year is >= 1980 and <= 2107)
            {
                entry.LastWriteTime = modified;
            }
            await using var target = await entry.OpenAsync(cancellation);
            await input.CopyToAsync(target, 65536, cancellation);
        }
    }

    // .NET 10 关闭 ZIP 条目时仍会同步写入压缩尾部。同步部分仅进入缓冲区，
    // 文件内容与条目边界均异步刷新，保留 Kestrel 的背压和取消行为。
    private sealed class ArchiveOutput(PipeWriter writer) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override async Task FlushAsync(CancellationToken token) => await writer.FlushAsync(token);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            buffer.CopyTo(writer.GetSpan(buffer.Length));
            writer.Advance(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Write(buffer.Span);
            await FlushIfFullAsync(token);
        }

        public async ValueTask FlushIfFullAsync(CancellationToken token)
        {
            if (writer.UnflushedBytes >= 65536)
            {
                await writer.FlushAsync(token);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static CompressionLevel CompressionFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".zip" or ".7z" or ".gz" or ".rar" or ".jpg" or ".jpeg" or ".png" or ".webp" or
        ".mp4" or ".mov" or ".mkv" or ".pdf" or ".docx" or ".xlsx" or ".pptx" => CompressionLevel.NoCompression,
        _ => CompressionLevel.Fastest
    };
}
