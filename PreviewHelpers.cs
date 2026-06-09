using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace LanFileServer;

/// <summary>为移动端生成受限的文本预览和图片缩略图。</summary>
public static class PreviewHelpers
{
    private const int MaxPreviewBytes = 128 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp",
        ".gif",
        ".jpeg",
        ".jpg",
        ".png"
    };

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

    /// <summary>为常见图片生成 JPEG 缩略图。</summary>
    public static MemoryStream CreateThumbnail(string fullPath, int? maxSize)
    {
        string extension = Path.GetExtension(fullPath);
        if (!ImageExtensions.Contains(extension))
        {
            throw new InvalidOperationException("该图片格式暂不支持生成缩略图");
        }

        int size = Math.Clamp(maxSize ?? 256, 64, 512);
        using var image = Image.FromFile(fullPath);
        (int width, int height) = FitInside(image.Width, image.Height, size);
        using var thumbnail = new Bitmap(width, height);
        using (Graphics graphics = Graphics.FromImage(thumbnail))
        {
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.DrawImage(image, 0, 0, width, height);
        }

        var output = new MemoryStream();
        thumbnail.Save(output, ImageFormat.Jpeg);
        output.Position = 0;
        return output;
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

    private static (int Width, int Height) FitInside(int width, int height, int maxSize)
    {
        if (width <= 0 || height <= 0)
        {
            return (maxSize, maxSize);
        }

        double scale = Math.Min(maxSize / (double)width, maxSize / (double)height);
        scale = Math.Min(scale, 1.0);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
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
