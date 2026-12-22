using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MaidDesktop.Services;

public sealed record ClipFrame(
    string Base64Jpeg,
    DateTime CapturedUtc,
    string WindowTitle,
    byte[] Fingerprint
);

public sealed record ScreenClipResult(
    bool Allowed,
    List<ClipFrame> Frames,
    string? BlockedReason,
    ActiveWindowInfo ActiveWindow,
    double RequestedWindowSeconds
)
{
    public byte[]? LatestFingerprint => Frames.Count > 0 ? Frames[^1].Fingerprint : null;
}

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
    /// Captures a single downscaled JPEG frame (default 640px for compact multi-frame clips, ~22-35KB).
    /// </summary>
    public static (bool Allowed, ClipFrame? Frame, string? BlockedReason, ActiveWindowInfo ActiveWindow) CaptureSingleFrame(
        bool enforcePrivacyShield,
        int maxWidth = 680,
        long jpegQuality = 60L)
    {
        var active = Win32Interop.GetActiveWindowInfo();
        if (enforcePrivacyShield && IsSensitiveWindow(active))
        {
            return (false, null, $"Privacy Shield paused screen capture on \"{active.Title}\".", active);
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
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, jpegQuality);

            using var ms = new MemoryStream();
            resized.Save(ms, jpegCodec, encParams);
            var b64 = Convert.ToBase64String(ms.ToArray());

            var frame = new ClipFrame(b64, DateTime.UtcNow, active.Title, fingerprint);
            return (true, frame, null, active);
        }
        catch (Exception ex)
        {
            return (false, null, $"Screen capture failed: {ex.Message}", active);
        }
    }
}

/// <summary>
/// Ultra-light rolling visual keyframe ring buffer (~1 MB RAM, zero FFmpeg/GPU encoding).
/// Quietly keeps 1 small frame every ~2 seconds up to 120 seconds so:
/// - Manual glance (Alt+M) instantly grabs a 5–10s multi-frame mini-clip (4 frames)
/// - Automatic glance (30s / 60s / etc.) samples chronological keyframes across the full interval!
/// </summary>
public sealed class RollingScreenClipBuffer : IDisposable
{
    private const int SampleIntervalMs = 2000;
    private const int MaxRetentionSeconds = 125;
    private const int MaxStoredFrames = 45;

    private readonly List<ClipFrame> _buffer = [];
    private readonly object _lock = new();
    private Func<bool>? _privacyGetter;
    private CancellationTokenSource? _cts;
    private Thread? _worker;

    public void Start(Func<bool> getPrivacyShieldEnabled)
    {
        if (_worker is not null) return;
        _privacyGetter = getPrivacyShieldEnabled;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _worker = new Thread(() => RunLoop(ct))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "MaidRollingClipBuffer"
        };
        _worker.Start();
    }

    private void RunLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool enforcePrivacy = _privacyGetter?.Invoke() ?? true;
                var (allowed, frame, _, _) = ScreenCaptureService.CaptureSingleFrame(
                    enforcePrivacy,
                    maxWidth: 640,
                    jpegQuality: 58L
                );

                if (allowed && frame is not null)
                {
                    lock (_lock)
                    {
                        // Store if first frame or enough visual motion or >4s since last stored frame
                        bool shouldStore = _buffer.Count == 0
                            || (frame.CapturedUtc - _buffer[^1].CapturedUtc).TotalSeconds >= 4.0
                            || ScreenCaptureService.ComputeFrameDiffPercent(_buffer[^1].Fingerprint, frame.Fingerprint) >= 2.0;

                        if (shouldStore)
                        {
                            _buffer.Add(frame);
                            var cutoff = DateTime.UtcNow.AddSeconds(-MaxRetentionSeconds);
                            _buffer.RemoveAll(f => f.CapturedUtc < cutoff);
                            while (_buffer.Count > MaxStoredFrames)
                            {
                                _buffer.RemoveAt(0);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient desktop/UAC lock frames gracefully
            }

            try
            {
                Task.Delay(SampleIntervalMs, ct).Wait(ct);
            }
            catch
            {
                break;
            }
        }
    }

    /// <summary>
    /// Builds a chronological mini-clip spanning the requested windowSeconds (e.g., 8s for manual,
    /// or 30s/60s for automatic glances), evenly sampling up to maxFrames distinct keyframes
    /// and always ending with a crisp "now" frame.
    /// </summary>
    public ScreenClipResult SnapshotClip(double windowSeconds, int maxFrames, bool enforcePrivacyShield)
    {
        var (allowed, nowFrame, blockedReason, activeWindow) = ScreenCaptureService.CaptureSingleFrame(
            enforcePrivacyShield,
            maxWidth: 720,
            jpegQuality: 62L
        );

        if (!allowed || nowFrame is null)
        {
            return new ScreenClipResult(false, [], blockedReason, activeWindow, windowSeconds);
        }

        var cutoff = DateTime.UtcNow.AddSeconds(-Math.Max(3, windowSeconds));
        List<ClipFrame> windowFrames;
        lock (_lock)
        {
            windowFrames = _buffer
                .Where(f => f.CapturedUtc >= cutoff)
                .ToList();
        }

        // Select up to (maxFrames - 1) evenly spaced historical frames + the crisp current frame
        var selected = new List<ClipFrame>();
        int historySlots = Math.Max(0, maxFrames - 1);

        if (historySlots > 0 && windowFrames.Count > 0)
        {
            if (windowFrames.Count <= historySlots)
            {
                selected.AddRange(windowFrames);
            }
            else
            {
                double step = (double)(windowFrames.Count - 1) / historySlots;
                for (int i = 0; i < historySlots; i++)
                {
                    int idx = Math.Clamp((int)Math.Round(i * step), 0, windowFrames.Count - 1);
                    selected.Add(windowFrames[idx]);
                }
            }
        }

        // Deduplicate near-identical consecutive frames so static reading/coding doesn't waste tokens
        var deduped = new List<ClipFrame>();
        foreach (var f in selected)
        {
            if (deduped.Count == 0
                || ScreenCaptureService.ComputeFrameDiffPercent(deduped[^1].Fingerprint, f.Fingerprint) >= 2.2)
            {
                deduped.Add(f);
            }
        }

        // Always append the crisp "now" frame (replacing last if visually identical so we keep highest clarity)
        if (deduped.Count > 0
            && ScreenCaptureService.ComputeFrameDiffPercent(deduped[^1].Fingerprint, nowFrame.Fingerprint) < 1.8)
        {
            deduped[^1] = nowFrame;
        }
        else
        {
            deduped.Add(nowFrame);
        }

        return new ScreenClipResult(true, deduped, null, activeWindow, windowSeconds);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _worker = null;
    }
}
