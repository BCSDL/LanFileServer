namespace LanFileServer;

public static partial class PreviewHelpers
{
    internal static bool SupportsThumbnails => false;

    /// <summary>无桌面版暂不包含图片解码器，不能将整张原图伪装为缩略图。</summary>
    public static MemoryStream CreateThumbnail(string fullPath, int? maxSize) =>
        throw new NotSupportedException("当前服务端不提供缩略图。");
}
