using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MaidDesktop.Services;

public sealed record ScreenCaptureResult(
    bool Allowed,
    string? Base64Jpeg,
    string? BlockedReason,
    ActiveWindowInfo ActiveWindow,
    byte[]? FrameFingerprint = null
);

public static class ScreenCaptureService
{
    private static readonly Regex SensitiveWindowRegex = new(
        @"(incognito|inprivate|private browsing|keepass|bitwarden|1password|lastpass|authenticator|\.env\b|password|bank|bca|mandiri|bri|bni|paypal|checkout|wallet|seed phrase|secret key)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public static bool IsSensitiveWindow(ActiveWindowInfo info)
    {
        var combined = $"{info.ProcessName} {info.Title}";
        return SensitiveWindowRegex.IsMatch(combined);
    }

    /// <summary>
    /// Computes average percentage difference (0..100) between two 16x9 grayscale fingerprints.
    /// Lets M'aid skip burning Gemini Vision calls when the screen is frozen / idle.
    /// </summary>
    public static double ComputeFrameDiffPercent(byte[]? prev, byte[]? curr)
    {
        if (prev is null || curr is null || prev.Length != curr.Length || curr.Length == 0)
            return 100.0;

        long totalDiff = 0;
        for (int i = 0; i < curr.Length; i++)
        {
            totalDiff += Math.Abs(curr[i] - prev[i]);
        }
        return (totalDiff / (double)(curr.Length * 255)) * 100.0;
    }

    private static byte[] ExtractFingerprint(Bitmap bmp)
    {
        const int w = 16;
        const int h = 9;
        using var tiny = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(tiny))
        {
            g.InterpolationMode = InterpolationMode.Low;
            g.DrawImage(bmp, 0, 0, w, h);
        }

        var data = new byte[w * h];
        int idx = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var c = tiny.GetPixel(x, y);
                data[idx++] = (byte)((c.R * 30 + c.G * 59 + c.B * 11) / 100);
            }
        }
        return data;
    }

    /// <summary>
    /// Captures the primary display cleanly as a downscaled JPEG (max 960px wide, ~45-70KB)
    /// plus a tiny 144-byte perceptual fingerprint for change detection.
    /// </summary>
    public static ScreenCaptureResult CapturePrimaryScreen(bool enforcePrivacyShield)
    {
        var active = Win32Interop.GetActiveWindowInfo();
        if (enforcePrivacyShield && IsSensitiveWindow(active))
        {
            return new ScreenCaptureResult(
                Allowed: false,
                Base64Jpeg: null,
                BlockedReason: $"Privacy Shield paused screen capture on \"{active.Title}\".",
                ActiveWindow: active
            );
        }

        try
        {
            var bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 720);
            using var fullBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(fullBmp))
            {
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            var fingerprint = ExtractFingerprint(fullBmp);

            const int maxWidth = 960;
            int targetW = fullBmp.Width > maxWidth ? maxWidth : fullBmp.Width;
            int targetH = (int)Math.Round(fullBmp.Height * (targetW / (double)fullBmp.Width));

            using var resized = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using (var rg = Graphics.FromImage(resized))
            {
                rg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                rg.DrawImage(fullBmp, 0, 0, targetW, targetH);
            }

            var jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, 65L);

            using var ms = new MemoryStream();
            resized.Save(ms, jpegCodec, encParams);
            var b64 = Convert.ToBase64String(ms.ToArray());

            return new ScreenCaptureResult(true, b64, null, active, fingerprint);
        }
        catch (Exception ex)
        {
            return new ScreenCaptureResult(false, null, $"Screen capture failed: {ex.Message}", active);
        }
    }
}
