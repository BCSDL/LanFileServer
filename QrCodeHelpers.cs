using QRCoder;

namespace LanFileServer;

/// <summary>
/// 生成设备配对和临时分享使用的二维码图片。
/// </summary>
public static class QrCodeHelpers
{
    /// <summary>把文本内容编码成适合浏览器或 WinForms 显示的 PNG data URL。</summary>
    public static string ToDataUrl(string payload)
    {
        using var qrGenerator = new QRCodeGenerator();
        using var qrCodeData = qrGenerator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new PngByteQRCode(qrCodeData);
        return $"data:image/png;base64,{Convert.ToBase64String(qrCode.GetGraphic(14))}";
    }
}
