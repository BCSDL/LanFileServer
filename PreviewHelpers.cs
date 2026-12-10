using System.Text;

namespace LanFileServer;

/// <summary>为移动端生成受限的文本预览和图片缩略图。</summary>
public static partial class PreviewHelpers
{
    private const int MaxPreviewBytes = 128 * 1024;

    /// <summary>读取 UTF-8 文本摘要，并限制最大读取量。</summary>
    public static async Task<TextPreview> ReadTextPreviewAsync(
        string fullPath,
        int? maxChars,
        CancellationToken cancellationToken)
    {
        long fileSize = new FileInfo(fullPath).Length;
        int bytesToRead = (int)Math.Min(fileSize, MaxPreviewBytes);
        byte[] buffer = new byte[bytesToRead];

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int read = await stream.ReadAsync(buffer.AsMemory(0, bytesToRead), cancellationToken);
        if (LooksBinary(buffer.AsSpan(0, read)))
        {
            throw new InvalidOperationException("该文件不像文本文件，无法生成文本摘要");
        }

        string text = Encoding.UTF8.GetString(buffer, 0, read);
        int limit = Math.Clamp(maxChars ?? 4000, 200, 20000);
        bool truncated = fileSize > read || text.Length > limit;
        if (text.Length > limit)
        {
            text = text[..limit];
        }

        return new TextPreview
        {
            Name = Path.GetFileName(fullPath),
            Size = fileSize,
            Text = text,
            Encoding = "utf-8",
            Truncated = truncated
        };
    }

    private static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return false;
        }

        int suspicious = 0;
        foreach (byte value in bytes)
        {
            if (value == 0)
            {
                return true;
            }

            if (value < 0x09 || (value > 0x0D && value < 0x20))
            {
                suspicious++;
            }
        }

        return suspicious > bytes.Length / 20;
    }

}

/// <summary>返回给移动端的文本预览数据。</summary>
public sealed class TextPreview
{
    /// <summary>原始文件名。</summary>
    public string Name { get; set; } = "";

    /// <summary>原始文件大小，单位字节。</summary>
    public long Size { get; set; }

    /// <summary>预览文本编码。</summary>
    public string Encoding { get; set; } = "";

    /// <summary>受限长度的预览文本。</summary>
    public string Text { get; set; } = "";

    /// <summary>是否因为大小限制截断了内容。</summary>
    public bool Truncated { get; set; }
}
