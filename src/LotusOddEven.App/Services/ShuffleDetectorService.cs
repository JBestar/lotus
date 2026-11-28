using System.IO;
using System.Text.Json;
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
    public double R { get; init; }
    public double G { get; init; }
    public double B { get; init; }
    /// <summary>Fraction of ROI pixels that look like magenta table felt.</summary>
    public double MagentaRatio { get; init; }
    /// <summary>Fraction of ROI pixels that look like shoe/cards (bright or blue-back).</summary>
    public double ShoeRatio { get; init; }
    public bool LooksLikeShuffle { get; init; }
    /// <summary>Legacy alias used by poll loop.</summary>
    public bool LooksMagenta => LooksLikeShuffle;
    public string ClassifyMode { get; init; } = "";
    public int RoiX0 { get; init; }
    public int RoiY0 { get; init; }
    public int RoiX1 { get; init; }
    public int RoiY1 { get; init; }
    public string Message { get; init; } = "";
}

public sealed class ShuffleCalibrationData
{
    public bool HasNormal { get; set; }
    public double NormalH { get; set; }
    public double NormalS { get; set; }
    public double NormalV { get; set; }
    public double NormalMagentaRatio { get; set; }
    public double NormalShoeRatio { get; set; }

    public bool HasShuffle { get; set; }
    public double ShuffleH { get; set; }
    public double ShuffleS { get; set; }
    public double ShuffleV { get; set; }
    public double ShuffleMagentaRatio { get; set; }
    public double ShuffleShoeRatio { get; set; }

    /// <summary>Overhead/top-cam empty mat (reject frozen top-view false positives).</summary>
    public bool HasTop { get; set; }
    public double TopH { get; set; }
    public double TopS { get; set; }
    public double TopV { get; set; }
    public double TopMagentaRatio { get; set; }
    public double TopShoeRatio { get; set; }

    /// <summary>True when user dragged a shoe ROI on the WebView overlay.</summary>
    public bool HasUserRoi { get; set; }

    // Fractions of full WebView CapturePreview (0..1) — shoe mat above DRAGON
    public double RoiX0 { get; set; } = 0.38;
    public double RoiX1 { get; set; } = 0.54;
    public double RoiY0 { get; set; } = 0.34;
    public double RoiY1 { get; set; } = 0.50;
}

/// <summary>
/// Detects shoe shuffle by ROI on the dealer table mat above "DRAGON":
/// normal = shoe/cards present, shuffle = empty magenta felt (no overhead-cam logic).
/// </summary>
public sealed class ShuffleDetectorService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Minimum HSV distance (and/or magenta gap) required between normal vs shuffle samples.</summary>
    public const double MinSampleHsvDistance = 0.12;
    public const double MinMagentaGap = 0.12;

    /// <summary>Deferred: was 11. Keep at 1 so shoe-round gate does not block detection.</summary>
    public int MinShoeRoundToArm { get; set; } = 1;
    public int ConfirmFrames { get; set; } = 3;
    /// <summary>Front-view window after top-cam ends (~48s). Avoids top-view false positives.</summary>
    public int DetectTimerMin { get; set; } = 5;
    public int DetectTimerMax { get; set; } = 40;

    private readonly string _calibPath;
    private readonly string _debugLogPath;
    private readonly object _debugGate = new();
    private ShuffleCalibrationData _calib = new();
    private int _shuffleStreak;
    private bool _firedThisShoe;
    private int _lastShoeRound = -1;

    public ShuffleDetectorService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LotusOddEven");
        Directory.CreateDirectory(dir);
        _calibPath = Path.Combine(dir, "shuffle_calib.json");
        _debugLogPath = Path.Combine(dir, "shuffle_roi_debug.log");
        LoadCalibration();
    }

    public string CalibrationFilePath => _calibPath;
    public string DebugLogFilePath => _debugLogPath;
    public int ShuffleStreak => _shuffleStreak;
    public bool FiredThisShoe => _firedThisShoe;
    public bool HasNormalSample => _calib.HasNormal;
    public bool HasShuffleSample => _calib.HasShuffle;
    public bool HasTopSample => _calib.HasTop;
    /// <summary>Normal + shuffle samples present (detection can run).</summary>
    public bool IsCalibrated => _calib.HasNormal && _calib.HasShuffle;
    /// <summary>All three refs saved (normal / shuffle / top).</summary>
    public bool IsFullyCalibrated => IsCalibrated && _calib.HasTop;
    public bool HasUserRoi => _calib.HasUserRoi;

    public double RoiX0 => _calib.RoiX0;
    public double RoiX1 => _calib.RoiX1;
    public double RoiY0 => _calib.RoiY0;
    public double RoiY1 => _calib.RoiY1;

    /// <summary>
    /// Sets ROI as normalized fractions of the full WebView capture (same space as drag overlay).
    /// </summary>
    public (bool Ok, string Message) SetUserRoi(double x0, double y0, double x1, double y1)
    {
        var left = Math.Clamp(Math.Min(x0, x1), 0, 1);
        var right = Math.Clamp(Math.Max(x0, x1), 0, 1);
        var top = Math.Clamp(Math.Min(y0, y1), 0, 1);
        var bottom = Math.Clamp(Math.Max(y0, y1), 0, 1);

        if (right - left < 0.02 || bottom - top < 0.02)
            return (false, "ROI가 너무 작습니다. 카드더미가 들어가는 자리를 더 크게 드래그하세요.");

        _calib.RoiX0 = left;
        _calib.RoiX1 = right;
        _calib.RoiY0 = top;
        _calib.RoiY1 = bottom;
        _calib.HasUserRoi = true;
        // New ROI invalidates previous color samples
        _calib.HasNormal = false;
        _calib.HasShuffle = false;
        _calib.HasTop = false;
        SaveCalibration();
        return (true,
            $"ROI 저장 ({left:0.000},{top:0.000})-({right:0.000},{bottom:0.000})");
    }

    public void ResetShoeGate()
    {
        _shuffleStreak = 0;
        _firedThisShoe = false;
        _lastShoeRound = -1;
    }

    public void NotifyShuffleHandled()
    {
        _firedThisShoe = true;
        _shuffleStreak = 0;
    }

    /// <summary>Clear fire latch at end of betting window / round (countdown → 0).</summary>
    public void ClearFiredLatch()
    {
        _firedThisShoe = false;
        _shuffleStreak = 0;
    }

    /// <summary>Optional session log path; when set, ROI debug lines append here too.</summary>
    public string? SessionLogFilePath { get; set; }

    public async Task<(bool Confirmed, ShuffleSampleResult Sample)> TryDetectAsync(
        WebView2 webView,
        int currentShoeRound,
        int timerSeconds,
        CancellationToken ct = default)
    {
        var empty = new ShuffleSampleResult { Message = "skip" };
        if (webView?.CoreWebView2 is null)
            return (false, empty);

        // Any board-number change (up or down) → new 판, clear fire latch
        if (_lastShoeRound >= 0 && currentShoeRound != _lastShoeRound)
        {
            _firedThisShoe = false;
            _shuffleStreak = 0;
        }
        _lastShoeRound = currentShoeRound;

        // Front-view window. Top-cam starts with the next countdown (~48s+), so Min=5 is safe.
        if (timerSeconds < DetectTimerMin || timerSeconds > DetectTimerMax)
        {
            _shuffleStreak = 0;
            return (false, new ShuffleSampleResult
            {
                Message = $"timer-out-of-window ({DetectTimerMin}-{DetectTimerMax})"
            });
        }

        if (currentShoeRound < MinShoeRoundToArm || _firedThisShoe)
            return (false, new ShuffleSampleResult { Message = "shoe-gate" });

        var sample = await SampleRoiAsync(webView, ct);
        if (!sample.Ok)
            return (false, sample);

        // Extra guard: empty mat should have little shoe/card texture
        var strongEmpty = sample.LooksLikeShuffle && sample.ShoeRatio <= 0.10;
        if (strongEmpty)
            _shuffleStreak++;
        else
            _shuffleStreak = 0;

        var confirmed = _shuffleStreak >= ConfirmFrames;
        return (confirmed, sample);
    }

    public (bool Ok, string Message) TrySaveNormalSample(ShuffleSampleResult sample)
    {
        if (!sample.Ok)
            return (false, sample.Message);

        if (_calib.HasShuffle)
        {
            var err = ValidateSamplePair(
                sample.Hue, sample.Saturation, sample.Value, sample.MagentaRatio,
                _calib.ShuffleH, _calib.ShuffleS, _calib.ShuffleV, _calib.ShuffleMagentaRatio,
                expectNormalLowerMagenta: true);
            if (err is not null)
                return (false, err);
        }

        _calib.HasNormal = true;
        _calib.NormalH = sample.Hue;
        _calib.NormalS = sample.Saturation;
        _calib.NormalV = sample.Value;
        _calib.NormalMagentaRatio = sample.MagentaRatio;
        _calib.NormalShoeRatio = sample.ShoeRatio;
        SaveCalibration();
        return (true, sample.Message);
    }

    public (bool Ok, string Message) TrySaveShuffleSample(ShuffleSampleResult sample)
    {
        if (!sample.Ok)
            return (false, sample.Message);

        if (_calib.HasNormal)
        {
            var err = ValidateSamplePair(
                _calib.NormalH, _calib.NormalS, _calib.NormalV, _calib.NormalMagentaRatio,
                sample.Hue, sample.Saturation, sample.Value, sample.MagentaRatio,
                expectNormalLowerMagenta: true);
            if (err is not null)
                return (false, err);
        }

        // Shuffle frame should look empty-magenta (high magenta, low shoe)
        if (sample.MagentaRatio < 0.35 && sample.ShoeRatio > 0.25)
        {
            return (false,
                $"셔플 화면으로 보이지 않습니다 (magenta={sample.MagentaRatio:0.00}, shoe={sample.ShoeRatio:0.00}). " +
                "슈가 사라지고 분홍 테이블만 보일 때 보관하세요.");
        }

        if (_calib.HasTop)
        {
            var errTop = ValidateTopVsShuffle(
                sample.Hue, sample.Saturation, sample.Value, sample.MagentaRatio,
                _calib.TopH, _calib.TopS, _calib.TopV, _calib.TopMagentaRatio);
            if (errTop is not null)
                return (false, errTop);
        }

        _calib.HasShuffle = true;
        _calib.ShuffleH = sample.Hue;
        _calib.ShuffleS = sample.Saturation;
        _calib.ShuffleV = sample.Value;
        _calib.ShuffleMagentaRatio = sample.MagentaRatio;
        _calib.ShuffleShoeRatio = sample.ShoeRatio;
        SaveCalibration();
        return (true, sample.Message);
    }

    public (bool Ok, string Message) TrySaveTopSample(ShuffleSampleResult sample)
    {
        if (!sample.Ok)
            return (false, sample.Message);

        // Top-cam empty: high sat magenta, almost no shoe texture
        if (sample.ShoeRatio > 0.15)
        {
            return (false,
                $"톱뷰로 보이지 않습니다 (shoe={sample.ShoeRatio:0.00}). " +
                "타이머 ~50초대 톱뷰(또는 멈춘 톱뷰)에서 슈가 ROI에 안 보일 때 보관하세요.");
        }

        if (_calib.HasShuffle)
        {
            var err = ValidateTopVsShuffle(
                _calib.ShuffleH, _calib.ShuffleS, _calib.ShuffleV, _calib.ShuffleMagentaRatio,
                sample.Hue, sample.Saturation, sample.Value, sample.MagentaRatio);
            if (err is not null)
                return (false, err);
        }

        _calib.HasTop = true;
        _calib.TopH = sample.Hue;
        _calib.TopS = sample.Saturation;
        _calib.TopV = sample.Value;
        _calib.TopMagentaRatio = sample.MagentaRatio;
        _calib.TopShoeRatio = sample.ShoeRatio;
        SaveCalibration();
        return (true, sample.Message);
    }

    /// <summary>Clears stored samples (keeps ROI).</summary>
    public void ClearSamples()
    {
        _calib.HasNormal = false;
        _calib.HasShuffle = false;
        _calib.HasTop = false;
        SaveCalibration();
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

            int imgW = wb.PixelWidth;
            int imgH = wb.PixelHeight;

            // User ROI (and defaults) are fractions of the full CapturePreview —
            // same coordinate space as the drag overlay on the WebView.
            int x0 = (int)(imgW * RoiX0);
            int x1 = (int)(imgW * RoiX1);
            int y0 = (int)(imgH * RoiY0);
            int y1 = (int)(imgH * RoiY1);
            x0 = Math.Clamp(x0, 0, imgW - 1);
            x1 = Math.Clamp(x1, x0 + 1, imgW);
            y0 = Math.Clamp(y0, 0, imgH - 1);
            y1 = Math.Clamp(y1, y0 + 1, imgH);

            AnalyzeRoi(wb, x0, y0, x1, y1,
                out var rAvg, out var gAvg, out var bAvg,
                out var h, out var s, out var v,
                out var magentaRatio, out var shoeRatio);

            var looks = ClassifyLooksLikeShuffle(h, s, v, magentaRatio, shoeRatio, out var mode);

            return new ShuffleSampleResult
            {
                Ok = true,
                Hue = h,
                Saturation = s,
                Value = v,
                R = rAvg,
                G = gAvg,
                B = bAvg,
                MagentaRatio = magentaRatio,
                ShoeRatio = shoeRatio,
                LooksLikeShuffle = looks,
                ClassifyMode = mode,
                RoiX0 = x0,
                RoiY0 = y0,
                RoiX1 = x1,
                RoiY1 = y1,
                Message =
                    $"{mode} HSV({h:0},{s:0.00},{v:0.00}) mag={magentaRatio:0.00} shoe={shoeRatio:0.00} " +
                    $"roi=({x0},{y0})-({x1},{y1}) rgb({rAvg:0},{gAvg:0},{bAvg:0})"
            };
        }
        catch (Exception ex)
        {
            return new ShuffleSampleResult { Ok = false, Message = ex.Message };
        }
    }

    /// <summary>One-line ROI debug for UI + file (includes calibration refs).</summary>
    public string FormatRoiDebugLine(ShuffleSampleResult s, int shoeRound, int? timerSeconds)
    {
        if (!s.Ok)
            return $"[ROI] shoe={shoeRound} t={timerSeconds?.ToString() ?? "-"} FAIL {s.Message}";

        var refN = HasNormalSample
            ? $"N(mag={_calib.NormalMagentaRatio:0.00},shoe={_calib.NormalShoeRatio:0.00},HSV({_calib.NormalH:0},{_calib.NormalS:0.00},{_calib.NormalV:0.00}))"
            : "N(-)";
        var refS = HasShuffleSample
            ? $"S(mag={_calib.ShuffleMagentaRatio:0.00},shoe={_calib.ShuffleShoeRatio:0.00},HSV({_calib.ShuffleH:0},{_calib.ShuffleS:0.00},{_calib.ShuffleV:0.00}))"
            : "S(-)";
        var refT = HasTopSample
            ? $"T(mag={_calib.TopMagentaRatio:0.00},shoe={_calib.TopShoeRatio:0.00},HSV({_calib.TopH:0},{_calib.TopS:0.00},{_calib.TopV:0.00}))"
            : "T(-)";

        var inWin = timerSeconds is int t
                    && t >= DetectTimerMin && t <= DetectTimerMax;
        return
            $"[ROI] shoe={shoeRound} t={timerSeconds?.ToString() ?? "-"} " +
            $"HSV({s.Hue:0},{s.Saturation:0.00},{s.Value:0.00}) " +
            $"rgb({s.R:0},{s.G:0},{s.B:0}) mag={s.MagentaRatio:0.00} shoePx={s.ShoeRatio:0.00} " +
            $"looks={s.LooksLikeShuffle} mode={s.ClassifyMode} streak={_shuffleStreak} fired={_firedThisShoe} " +
            $"win={DetectTimerMin}-{DetectTimerMax} inWin={inWin} " +
            $"hasRoi={HasUserRoi} calib={IsCalibrated} full={IsFullyCalibrated} {refN} {refS} {refT} " +
            $"roi=({s.RoiX0},{s.RoiY0})-({s.RoiX1},{s.RoiY1})";
    }

    public void AppendRoiDebugFile(string line)
    {
        try
        {
            lock (_debugGate)
            {
                var stamped = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}";
                var path = !string.IsNullOrWhiteSpace(SessionLogFilePath)
                    ? SessionLogFilePath!
                    : _debugLogPath;
                File.AppendAllText(path, stamped);
            }
        }
        catch
        {
            // ignore disk errors during debug logging
        }
    }

    private bool ClassifyLooksLikeShuffle(
        double h, double s, double v,
        double magentaRatio, double shoeRatio,
        out string mode)
    {
        if (IsCalibrated)
        {
            mode = "calib";
            var midMag = (_calib.NormalMagentaRatio + _calib.ShuffleMagentaRatio) / 2.0;
            var midShoe = (_calib.NormalShoeRatio + _calib.ShuffleShoeRatio) / 2.0;

            // Primary: empty magenta table vs shoe covering the mat (images 1 vs 3)
            var magSaysShuffle = magentaRatio >= midMag
                                 && magentaRatio >= _calib.NormalMagentaRatio + 0.06;
            var shoeSaysShuffle = shoeRatio <= midShoe
                                  && shoeRatio <= _calib.NormalShoeRatio - 0.05;

            var dShuffle = HsvDistance(h, s, v, _calib.ShuffleH, _calib.ShuffleS, _calib.ShuffleV);
            var dNormal = HsvDistance(h, s, v, _calib.NormalH, _calib.NormalS, _calib.NormalV);
            var hsvSaysShuffle = dShuffle < dNormal && dShuffle <= 0.50;

            // Reject frozen/overhead top-cam when closer to top sample than shuffle
            if (_calib.HasTop)
            {
                var dTop = HsvDistance(h, s, v, _calib.TopH, _calib.TopS, _calib.TopV);
                if (dTop <= dShuffle + 0.02)
                {
                    mode = "calib-top";
                    return false;
                }
            }

            // Need magenta/shoe evidence; HSV alone is not enough (avoids same-beige false calib)
            return (magSaysShuffle || shoeSaysShuffle) && (hsvSaysShuffle || magSaysShuffle);
        }

        mode = "heuristic";
        // Uncalibrated: empty pink felt dominates, little shoe/card texture
        return magentaRatio >= 0.55 && shoeRatio <= 0.20;
    }

    private string? ValidateSamplePair(
        double nH, double nS, double nV, double nMag,
        double sH, double sS, double sV, double sMag,
        bool expectNormalLowerMagenta)
    {
        var dHsv = HsvDistance(nH, nS, nV, sH, sS, sV);
        var dMag = Math.Abs(nMag - sMag);

        if (dHsv < MinSampleHsvDistance && dMag < MinMagentaGap)
        {
            return
                $"보통/셔플 샘플이 거의 같습니다 (hsvΔ={dHsv:0.00}, magΔ={dMag:0.00}). " +
                "슈가 보이는 화면과 슈가 사라진 분홍 테이블을 각각 보관하세요.";
        }

        if (expectNormalLowerMagenta && nMag > sMag - 0.05 && dMag < MinMagentaGap)
        {
            return
                $"셔플 샘플의 마젠타 비율이 보통보다 높지 않습니다 (보통 mag={nMag:0.00}, 셔플 mag={sMag:0.00}). " +
                "빈 테이블(분홍)일 때 셔플 보관을 다시 하세요.";
        }

        return null;
    }

    /// <summary>Shuffle (front empty) vs top-cam must differ in HSV and/or magenta.</summary>
    private string? ValidateTopVsShuffle(
        double shuffleH, double shuffleS, double shuffleV, double shuffleMag,
        double topH, double topS, double topV, double topMag)
    {
        var dHsv = HsvDistance(shuffleH, shuffleS, shuffleV, topH, topS, topV);
        var dMag = Math.Abs(shuffleMag - topMag);

        if (dHsv < MinSampleHsvDistance && dMag < MinMagentaGap)
        {
            return
                $"셔플/톱뷰 샘플이 거의 같습니다 (hsvΔ={dHsv:0.00}, magΔ={dMag:0.00}). " +
                "프론트 빈 테이블(셔플)과 톱뷰(~50초)를 각각 보관하세요.";
        }

        return null;
    }

    private void LoadCalibration()
    {
        try
        {
            if (!File.Exists(_calibPath))
            {
                _calib = CreateDefaultCalib();
                return;
            }

            var json = File.ReadAllText(_calibPath);
            _calib = JsonSerializer.Deserialize<ShuffleCalibrationData>(json, JsonOpts)
                     ?? CreateDefaultCalib();

            // Migrate old identical samples → clear so user re-calibrates
            if (_calib.HasNormal && _calib.HasShuffle)
            {
                var dHsv = HsvDistance(
                    _calib.NormalH, _calib.NormalS, _calib.NormalV,
                    _calib.ShuffleH, _calib.ShuffleS, _calib.ShuffleV);
                var dMag = Math.Abs(_calib.NormalMagentaRatio - _calib.ShuffleMagentaRatio);
                if (dHsv < MinSampleHsvDistance && dMag < MinMagentaGap)
                {
                    _calib.HasNormal = false;
                    _calib.HasShuffle = false;
                    _calib.HasTop = false;
                    SaveCalibration();
                }
            }

            // Ensure ROI defaults if file had zeros from older schema
            if (_calib.RoiX1 <= _calib.RoiX0 || _calib.RoiY1 <= _calib.RoiY0)
            {
                var d = CreateDefaultCalib();
                _calib.RoiX0 = d.RoiX0;
                _calib.RoiX1 = d.RoiX1;
                _calib.RoiY0 = d.RoiY0;
                _calib.RoiY1 = d.RoiY1;
            }
        }
        catch
        {
            _calib = CreateDefaultCalib();
        }
    }

    private static ShuffleCalibrationData CreateDefaultCalib() => new()
    {
        // Shoe mat above DRAGON text (table center), after game crop fills WebView
        RoiX0 = 0.38,
        RoiX1 = 0.54,
        RoiY0 = 0.34,
        RoiY1 = 0.50
    };

    private void SaveCalibration()
    {
        var json = JsonSerializer.Serialize(_calib, JsonOpts);
        File.WriteAllText(_calibPath, json);
    }

    private static double HsvDistance(double h1, double s1, double v1, double h2, double s2, double v2)
    {
        var dh = Math.Min(Math.Abs(h1 - h2), 360 - Math.Abs(h1 - h2)) / 180.0;
        var ds = Math.Abs(s1 - s2);
        var dv = Math.Abs(v1 - v2);
        return Math.Sqrt(dh * dh + ds * ds + dv * dv);
    }

    private static void AnalyzeRoi(
        WriteableBitmap wb, int x0, int y0, int x1, int y1,
        out double rAvg, out double gAvg, out double bAvg,
        out double h, out double s, out double v,
        out double magentaRatio, out double shoeRatio)
    {
        int w = x1 - x0;
        int hPx = y1 - y0;
        if (w <= 0 || hPx <= 0)
        {
            rAvg = gAvg = bAvg = h = s = v = 0;
            magentaRatio = shoeRatio = 0;
            return;
        }

        var crop = new CroppedBitmap(wb, new System.Windows.Int32Rect(x0, y0, w, hPx));
        var converted = new FormatConvertedBitmap(crop, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int stride = w * 4;
        var pixels = new byte[stride * hPx];
        converted.CopyPixels(pixels, stride, 0);

        long sumR = 0, sumG = 0, sumB = 0, n = 0, magenta = 0, shoe = 0;
        for (int y = 0; y < hPx; y += 2)
        for (int x = 0; x < w; x += 2)
        {
            int i = y * stride + x * 4;
            int bb = pixels[i];
            int gg = pixels[i + 1];
            int rr = pixels[i + 2];
            sumB += bb;
            sumG += gg;
            sumR += rr;
            n++;

            RgbToHsv(rr, gg, bb, out var ph, out var ps, out var pv);
            if (IsMagentaFelt(ph, ps, pv)) magenta++;
            if (IsShoeOrCard(ph, ps, pv, rr, gg, bb)) shoe++;
        }

        if (n == 0)
        {
            rAvg = gAvg = bAvg = h = s = v = 0;
            magentaRatio = shoeRatio = 0;
            return;
        }

        rAvg = sumR / (double)n;
        gAvg = sumG / (double)n;
        bAvg = sumB / (double)n;
        RgbToHsv(rAvg, gAvg, bAvg, out h, out s, out v);
        magentaRatio = magenta / (double)n;
        shoeRatio = shoe / (double)n;
    }

    /// <summary>Pink/magenta casino felt.</summary>
    private static bool IsMagentaFelt(double h, double s, double v) =>
        s >= 0.22 && v >= 0.18 && ((h >= 280 && h <= 350) || h <= 25);

    /// <summary>White/gray shoe plastic or blue card backs.</summary>
    private static bool IsShoeOrCard(double h, double s, double v, int r, int g, int b)
    {
        // Bright low-sat (white shoe / gray cards)
        if (v >= 0.55 && s <= 0.22 && (r + g + b) / 3.0 >= 140)
            return true;
        // Blue card back
        if (h is >= 190 and <= 250 && s >= 0.25 && v >= 0.25)
            return true;
        return false;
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
