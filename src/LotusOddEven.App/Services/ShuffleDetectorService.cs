using System.IO;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.Services;

public sealed class ShuffleSampleResult
{
    public bool Ok { get; init; }
    public double Hue { get; init; }
    public double Saturation { get; init; }
    public double Value { get; init; }
    public bool LooksMagenta { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// Detects shoe shuffle by ROI average HSV on the dealer video
/// (deck grey → empty magenta table). Requires CurrentShoeRound &gt;= 11 to confirm.
/// </summary>
public sealed class ShuffleDetectorService
{
    // Video-relative ROI (front camera): deck seat above DRAGON TIGER
    public double RoiX0 { get; set; } = 0.66;
    public double RoiX1 { get; set; } = 0.73;
    public double RoiY0 { get; set; } = 0.43;
    public double RoiY1 { get; set; } = 0.49;

    public int MinShoeRoundToArm { get; set; } = 11;
    public int ConfirmFrames { get; set; } = 3;

    private int _magentaStreak;
    private bool _firedThisShoe;

    public void ResetShoeGate()
    {
        _magentaStreak = 0;
        _firedThisShoe = false;
    }

    public void NotifyShuffleHandled()
    {
        _firedThisShoe = true;
        _magentaStreak = 0;
    }

    public async Task<(bool Confirmed, ShuffleSampleResult Sample)> TryDetectAsync(
        WebView2 webView,
        int currentShoeRound,
        int timerSeconds,
        CancellationToken ct = default)
    {
        var empty = new ShuffleSampleResult { Message = "skip" };
        if (webView?.CoreWebView2 is null)
            return (false, empty);

        // Sample only mid betting window (55..25) as specified
        if (timerSeconds is < 25 or > 55)
        {
            _magentaStreak = 0;
            return (false, new ShuffleSampleResult { Message = "timer-out-of-window" });
        }

        if (currentShoeRound < MinShoeRoundToArm || _firedThisShoe)
            return (false, new ShuffleSampleResult { Message = "shoe-gate" });

        var sample = await SampleRoiAsync(webView, ct);
        if (!sample.Ok)
            return (false, sample);

        if (sample.LooksMagenta)
            _magentaStreak++;
        else
            _magentaStreak = 0;

        var confirmed = _magentaStreak >= ConfirmFrames;
        return (confirmed, sample);
    }

    public async Task<ShuffleSampleResult> SampleRoiAsync(WebView2 webView, CancellationToken ct = default)
    {
        try
        {
            await webView.EnsureCoreWebView2Async();
            using var ms = new MemoryStream();
            await webView.CoreWebView2.CapturePreviewAsync(
                CoreWebView2CapturePreviewImageFormat.Png, ms);
            ms.Position = 0;

            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var wb = new WriteableBitmap(frame);
            wb.Freeze();

            // Prefer video element rect from page; fallback full preview
            var rect = await TryGetVideoRectAsync(webView);
            int imgW = wb.PixelWidth;
            int imgH = wb.PixelHeight;

            double vx = 0, vy = 0, vw = imgW, vh = imgH;
            if (rect is { } r && r.W > 10 && r.H > 10)
            {
                // CapturePreview is the WebView surface; JS rect is CSS pixels ≈ device pixels for WV2
                vx = Math.Clamp(r.X, 0, imgW - 1);
                vy = Math.Clamp(r.Y, 0, imgH - 1);
                vw = Math.Clamp(r.W, 1, imgW - vx);
                vh = Math.Clamp(r.H, 1, imgH - vy);
            }

            int x0 = (int)(vx + vw * RoiX0);
            int x1 = (int)(vx + vw * RoiX1);
            int y0 = (int)(vy + vh * RoiY0);
            int y1 = (int)(vy + vh * RoiY1);
            x0 = Math.Clamp(x0, 0, imgW - 1);
            x1 = Math.Clamp(x1, x0 + 1, imgW);
            y0 = Math.Clamp(y0, 0, imgH - 1);
            y1 = Math.Clamp(y1, y0 + 1, imgH);

            AvgRgb(wb, x0, y0, x1, y1, out var rAvg, out var gAvg, out var bAvg);
            RgbToHsv(rAvg, gAvg, bAvg, out var h, out var s, out var v);

            // Magenta/pink table: high saturation, hue near 300–340 (or wrap near 0 for pinkish)
            var magentaHue = (h >= 280 && h <= 350) || h <= 20;
            var looksMagenta = magentaHue && s >= 0.28 && v >= 0.25;

            return new ShuffleSampleResult
            {
                Ok = true,
                Hue = h,
                Saturation = s,
                Value = v,
                LooksMagenta = looksMagenta,
                Message = $"HSV({h:0},{s:0.00},{v:0.00}) rgb({rAvg:0},{gAvg:0},{bAvg:0})"
            };
        }
        catch (Exception ex)
        {
            return new ShuffleSampleResult { Ok = false, Message = ex.Message };
        }
    }

    private static async Task<(double X, double Y, double W, double H)?> TryGetVideoRectAsync(WebView2 webView)
    {
        try
        {
            var raw = await webView.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  function docs(root, out) {
                    out.push(root);
                    for (const f of root.querySelectorAll('iframe')) {
                      try { const d = f.contentDocument; if (d) docs(d, out); } catch {}
                    }
                  }
                  const all = []; docs(document, all);
                  for (const d of all) {
                    const el = d.querySelector('#video, .video-placeholder.video-live, #lgplayer, canvas#video');
                    if (!el) continue;
                    const r = el.getBoundingClientRect();
                    if (r.width < 20 || r.height < 20) continue;
                    // Map nested iframe offset roughly via frameElement chain
                    let x = r.left, y = r.top;
                    try {
                      let win = d.defaultView;
                      while (win && win.frameElement) {
                        const fr = win.frameElement.getBoundingClientRect();
                        x += fr.left; y += fr.top;
                        win = win.parent;
                      }
                    } catch {}
                    return JSON.stringify({ x, y, w: r.width, h: r.height });
                  }
                  return null;
                })()
                """);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null")
                return null;
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(raw) ?? raw.Trim('"');
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            return (
                root.GetProperty("x").GetDouble(),
                root.GetProperty("y").GetDouble(),
                root.GetProperty("w").GetDouble(),
                root.GetProperty("h").GetDouble());
        }
        catch
        {
            return null;
        }
    }

    private static void AvgRgb(WriteableBitmap wb, int x0, int y0, int x1, int y1,
        out double r, out double g, out double b)
    {
        int w = x1 - x0;
        int h = y1 - y0;
        if (w <= 0 || h <= 0) { r = g = b = 0; return; }

        var crop = new CroppedBitmap(wb, new System.Windows.Int32Rect(x0, y0, w, h));
        var converted = new FormatConvertedBitmap(crop, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int stride = w * 4;
        var pixels = new byte[stride * h];
        converted.CopyPixels(pixels, stride, 0);

        long sumR = 0, sumG = 0, sumB = 0, n = 0;
        for (int y = 0; y < h; y += 2)
        for (int x = 0; x < w; x += 2)
        {
            int i = y * stride + x * 4;
            sumB += pixels[i];
            sumG += pixels[i + 1];
            sumR += pixels[i + 2];
            n++;
        }

        if (n == 0) { r = g = b = 0; return; }
        r = sumR / (double)n;
        g = sumG / (double)n;
        b = sumB / (double)n;
    }

    private static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        r /= 255.0; g /= 255.0; b /= 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        v = max;
        var d = max - min;
        s = max < 1e-6 ? 0 : d / max;
        if (d < 1e-6) { h = 0; return; }
        if (Math.Abs(max - r) < 1e-9) h = 60 * (((g - b) / d) % 6);
        else if (Math.Abs(max - g) < 1e-9) h = 60 * (((b - r) / d) + 2);
        else h = 60 * (((r - g) / d) + 4);
        if (h < 0) h += 360;
    }
}
