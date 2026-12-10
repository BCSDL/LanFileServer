using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LanFileServer;

public static partial class PreviewHelpers
{
    internal static bool SupportsThumbnails => true;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp",
        ".gif",
        ".jpeg",
        ".jpg",
        ".png"
    };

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
