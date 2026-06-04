using QRCoder;

namespace LanFileServer;

/// <summary>
/// Creates QR code images used for device pairing and temporary download links.
/// </summary>
public static class QrCodeHelpers
{
    /// <summary>Encodes a text payload as a PNG data URL suitable for browser or WinForms display.</summary>
    public static string ToDataUrl(string payload)
    {
        using var qrGenerator = new QRCodeGenerator();
        using var qrCodeData = qrGenerator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var qrCode = new PngByteQRCode(qrCodeData);
        return $"data:image/png;base64,{Convert.ToBase64String(qrCode.GetGraphic(8))}";
    }
}
