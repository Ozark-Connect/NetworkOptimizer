using QRCoder;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Draws text as a QR code on the server, as a PNG data URI: what it holds (a sign-in secret, a Wi-Fi password) goes to no
/// script, and the page needs no client-side library.
/// </summary>
public static class QrCodeImage
{
    /// <summary>Black on white whatever the theme: a QR code needs the light background and its quiet zone to scan.</summary>
    public static string ToPngDataUri(string text)
    {
        using var generator = new QRCodeGenerator();
        // Q correction tolerates a phone camera at an angle or a partially obscured code. UTF-8 without a byte order mark:
        // some cameras read the mark as part of the text, and Latin-1 would garble a name outside it.
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.Q, forceUtf8: true, utf8BOM: false);
        var png = new PngByteQRCode(data).GetGraphic(pixelsPerModule: 8);
        return $"data:image/png;base64,{Convert.ToBase64String(png)}";
    }
}
