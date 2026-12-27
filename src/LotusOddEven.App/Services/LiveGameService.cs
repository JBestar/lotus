using System.Text.Json;
using LotusOddEven.Core.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.Services;

/// <summary>Outcome of one site bet attempt.</summary>
public readonly record struct BetPlaceResult(bool Placed, bool BelowMinimum, string Message);

public sealed class LiveGameSnapshot
{
    public int? RoundId { get; set; }
    /// <summary>Iframe game countdown (video/sidebar) — UI 표시용.</summary>
    public int? TimerSeconds { get; set; }
    /// <summary>Parent #countdown 베팅 마감 초 (closeTime 반영). 표시와 다를 수 있음.</summary>
    public int? ParentBettingSeconds { get; set; }
    public string? OpenFingerprint { get; set; }
    public bool OpenPresent { get; set; }
    public bool HiddenSlotPresent { get; set; }
    public bool HiddenIsFaceSvg { get; set; }
    public bool HiddenIsBack { get; set; }
    public int? ResultRound { get; set; }
    public string? ResultOpenToken { get; set; }
    public string? ResultHiddenToken { get; set; }
    public string? ResultText { get; set; }
    /// <summary>Game Result row shows 「적특」 (void / no cards) instead of a round number.</summary>
    public bool ResultVoid { get; set; }
    public bool BettingLocked { get; set; }
    public string? Source { get; set; }
    public string? FrameUrl { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public bool FrameReady { get; set; }
}

/// <summary>
/// Push-based lotus game reader: injects a watch script into every document
/// (AddScriptToExecuteOnDocumentCreated) and receives card/timer state via WebMessage.
/// </summary>
public sealed class LiveGameService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private readonly HashSet<CoreWebView2Frame> _messageFrames = new();
    private WebView2? _webView;
    private bool _hooksReady;
    private string? _docScriptId;
    private string? _dialogScriptId;
    private LiveGameSnapshot _latest = new() { Source = "idle" };
    private TaskCompletionSource<bool>? _betDialogTcs;
    private bool _captureBetReject;
    private string? _betRejectText;
    /// <summary>Last iframe that pushed GAME_SNAP / FrameReady (road map lives here).</summary>
    private CoreWebView2Frame? _lastGameFrame;
    private int[] _shoeWantRounds = Array.Empty<int>();
    private int _lastShoeMarkedCount;
    private DateTime _lastShoeStatusUtc;

    /// <summary>Diagnostic / FrameReady / SCRIPT_ERROR / dialog lines for the UI log.</summary>
    public event Action<string, string>? LogMessage; // level, message

    public void Attach(WebView2 webView)
    {
        _webView = webView;
        if (webView.CoreWebView2 is not null)
            _ = EnsureReadyAsync();
        else
            webView.CoreWebView2InitializationCompleted += async (_, e) =>
            {
                if (e.IsSuccess)
                    await EnsureReadyAsync();
            };
    }

    public async Task EnsureReadyAsync()
    {
        if (_webView is null)
            throw new InvalidOperationException("WebView2가 연결되지 않았습니다.");
        await _webView.EnsureCoreWebView2Async();
        HookCore();
        await EnsureDocumentScriptAsync();
        // Re-inject into frames that may have loaded before script registration
        await ReinjectionTrackedFramesAsync();
    }

    private void HookCore()
    {
        var core = _webView!.CoreWebView2;
        if (_hooksReady)
            return;

        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.ScriptDialogOpening += (_, e) => e.Accept();
        core.WebMessageReceived += OnWebMessageReceived;
        core.FrameCreated += (_, e) => TrackFrame(e.Frame);
        _hooksReady = true;
    }

    private void TrackFrame(CoreWebView2Frame frame)
    {
        if (!_messageFrames.Add(frame))
            return;

        frame.WebMessageReceived += OnFrameWebMessageReceived;
        frame.Destroyed += (_, _) =>
        {
            frame.WebMessageReceived -= OnFrameWebMessageReceived;
            _messageFrames.Remove(frame);
        };
        frame.FrameCreated += (_, e) => TrackFrame(e.Frame);

        // Inject watcher into this frame (covers docs that skipped DocumentCreated)
        _ = InjectIntoFrameAsync(frame);
    }

    private async Task EnsureDocumentScriptAsync()
    {
        var core = _webView!.CoreWebView2;
        try
        {
            if (_dialogScriptId is null)
            {
                _dialogScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(DialogHookScript);
                EmitLog("INFO", "confirm/alert 후킹 스크립트 DocumentCreated 등록 완료");
            }

            if (_docScriptId is null)
            {
                _docScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(WatchScript);
                EmitLog("INFO", "게임 감시 스크립트 DocumentCreated 등록 완료");
            }

            // Already-loaded parent page (betting cart lives here)
            try { await core.ExecuteScriptAsync(DialogHookScript); }
            catch { /* ignore */ }
        }
        catch (Exception ex)
        {
            EmitLog("WARN", $"DocumentCreated 스크립트 등록 실패: {ex.Message}");
        }
    }

    private async Task ReinjectionTrackedFramesAsync()
    {
        foreach (var frame in _messageFrames.ToArray())
        {
            try
            {
                if (frame.IsDestroyed() != 0)
                    continue;
                await InjectIntoFrameAsync(frame);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static async Task InjectIntoFrameAsync(CoreWebView2Frame frame)
    {
        try
        {
            await frame.ExecuteScriptAsync(DialogHookScript);
            await frame.ExecuteScriptAsync(WatchScript);
        }
        catch
        {
            // frame not ready / destroyed
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e) =>
        HandleWebMessage(e.WebMessageAsJson, gameFrame: null);

    private void OnFrameWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var frame = sender as CoreWebView2Frame;
        HandleWebMessage(e.WebMessageAsJson, gameFrame: frame);
    }

    private void HandleWebMessage(string? json, CoreWebView2Frame? gameFrame)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "null")
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(type))
                return;

            switch (type)
            {
                case "FrameReady":
                {
                    var url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    if (gameFrame is not null && IsGameFrameUrl(url))
                    {
                        _lastGameFrame = gameFrame;
                        _ = PushShoeWantToFrameAsync(gameFrame);
                    }
                    lock (_gate)
                    {
                        _latest.FrameReady = true;
                        _latest.FrameUrl = url;
                        _latest.Source = "push:" + Truncate(url);
                        _latest.UpdatedAtUtc = DateTime.UtcNow;
                    }
                    EmitLog("INFO", $"게임 프레임 연결 성공: {url}");
                    break;
                }
                case "SHOE_MARK_STATUS":
                {
                    var marked = root.TryGetProperty("marked", out var mk) && mk.TryGetInt32(out var mi) ? mi : 0;
                    var nodes = root.TryGetProperty("nodes", out var nd) && nd.TryGetInt32(out var ni) ? ni : 0;
                    var href = root.TryGetProperty("href", out var h) ? h.GetString() ?? "" : "";
                    _lastShoeMarkedCount = marked;
                    _lastShoeStatusUtc = DateTime.UtcNow;
                    if (marked > 0)
                        EmitLog("INFO", $"슈 테두리 적용 marked={marked} nodes={nodes} ({Truncate(href)})");
                    else
                        EmitLog("DEBUG", $"슈 테두리 대기 marked=0 nodes={nodes} ({Truncate(href)})");
                    break;
                }
                case "OPEN_CARD":
                {
                    var fp = root.TryGetProperty("svgData", out var s) ? s.GetString() : null;
                    var url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
                    ApplyPartial(snap =>
                    {
                        snap.OpenPresent = !string.IsNullOrWhiteSpace(fp);
                        snap.OpenFingerprint = fp;
                        snap.FrameUrl = url ?? snap.FrameUrl;
                        snap.Source = "push:OPEN_CARD";
                    });
                    MergeFromElement(root);
                    break;
                }
                case "HIDDEN_CARD":
                {
                    ApplyPartial(snap =>
                    {
                        snap.HiddenSlotPresent = true;
                        snap.HiddenIsFaceSvg = root.TryGetProperty("isFace", out var f) && f.ValueKind == JsonValueKind.True;
                        snap.HiddenIsBack = root.TryGetProperty("isBack", out var b) && b.ValueKind == JsonValueKind.True;
                        snap.Source = "push:HIDDEN_CARD";
                    });
                    MergeFromElement(root);
                    break;
                }
                case "GAME_SNAP":
                {
                    var snap = JsonSerializer.Deserialize<LiveGameSnapshot>(json, JsonOpts);
                    if (snap is null) break;
                    if (gameFrame is not null)
                        _lastGameFrame = gameFrame;
                    lock (_gate)
                    {
                        snap.FrameReady = _latest.FrameReady || snap.OpenPresent || snap.RoundId is not null;
                        snap.FrameUrl ??= _latest.FrameUrl;
                        snap.Source = "push:GAME_SNAP";
                        snap.UpdatedAtUtc = DateTime.UtcNow;
                        // Preserve betting lock from parent merge
                        snap.BettingLocked = _latest.BettingLocked;
                        snap.ParentBettingSeconds = _latest.ParentBettingSeconds;
                        _latest = snap;
                    }
                    break;
                }
                case "SCRIPT_ERROR":
                {
                    var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "?" : "?";
                    var url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
                    EmitLog("WARN", $"SCRIPT_ERROR: {msg}" + (url is null ? "" : $" ({url})"));
                    break;
                }
                case "DIALOG":
                {
                    HandleDialogMessage(root);
                    break;
                }
                case "SITE_NOTICE":
                {
                    var message = root.TryGetProperty("message", out var notice) ? notice.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        NoteBetReject(message);
                        EmitLog("INFO", $"[사이트통보] {message.Trim()}");
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            EmitLog("WARN", $"WebMessage 파싱 실패: {ex.Message}");
        }
    }

    private void HandleDialogMessage(JsonElement root)
    {
        var kind = root.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
        var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        // 사이트 통보(쪽지/마일리지 등) 포함 — OnLiveServiceLog에서 「메시지」로 분류
        EmitLog("INFO", $"[다이얼로그/{kind}] {message}");

        // sho-005 / sho-001 alert 경로. mn102는 Element UI 폴링만 사용 (_betDialogTcs == null).
        if (!kind.Equals("alert", StringComparison.OrdinalIgnoreCase))
            return;

        var success = IsSho001BetSuccessText(message)
            || message.Contains("베팅이 정상적으로 되었습니다", StringComparison.Ordinal)
            || message.Contains("베팅이 완료", StringComparison.Ordinal)
            || message.Contains("정상적으로 베팅", StringComparison.Ordinal);
        var tcs = _betDialogTcs;

        // 베팅 대기 중이 아니면 사이트 통보만 남기고 종료 (베팅 실패로 오분류하지 않음)
        if (tcs is null)
            return;

        // 베팅 대기 중에도 비베팅 통보(쪽지/마일리지 등)는 TCS를 완료하지 않음
        var isBetRelated = success
            || message.Contains("베팅", StringComparison.Ordinal)
            || message.Contains("배팅", StringComparison.Ordinal);
        if (!isBetRelated)
            return;

        if (success)
            EmitLog("INFO", "베팅 성공 확인 (alert)");
        else
        {
            NoteBetReject(message);
            EmitLog("WARN", $"베팅 실패/경고 alert: {message}");
        }

        tcs.TrySetResult(success);
    }

    private void MergeFromElement(JsonElement root)
    {
        ApplyPartial(snap =>
        {
            if (root.TryGetProperty("roundId", out var rid) && rid.ValueKind == JsonValueKind.Number)
                snap.RoundId = rid.GetInt32();
            if (root.TryGetProperty("timerSeconds", out var ts) && ts.ValueKind == JsonValueKind.Number)
                snap.TimerSeconds = ts.GetInt32();
            if (root.TryGetProperty("resultRound", out var rr) && rr.ValueKind == JsonValueKind.Number)
                snap.ResultRound = rr.GetInt32();
            if (root.TryGetProperty("resultOpenToken", out var ro) && ro.ValueKind == JsonValueKind.String)
                snap.ResultOpenToken = ro.GetString();
            if (root.TryGetProperty("resultHiddenToken", out var rh) && rh.ValueKind == JsonValueKind.String)
                snap.ResultHiddenToken = rh.GetString();
            if (root.TryGetProperty("resultText", out var rt) && rt.ValueKind == JsonValueKind.String)
                snap.ResultText = rt.GetString();
            if (root.TryGetProperty("resultVoid", out var rv))
                snap.ResultVoid = rv.ValueKind == JsonValueKind.True
                    || (rv.ValueKind == JsonValueKind.String
                        && bool.TryParse(rv.GetString(), out var rb) && rb);
            snap.UpdatedAtUtc = DateTime.UtcNow;
        });
    }

    private void ApplyPartial(Action<LiveGameSnapshot> mutator)
    {
        lock (_gate)
        {
            mutator(_latest);
            _latest.UpdatedAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Returns latest pushed game state, merged with parent betting lock / countdown.
    /// </summary>
    public async Task<LiveGameSnapshot?> PollAsync()
    {
        await EnsureReadyAsync();
        LiveGameSnapshot snap;
        lock (_gate)
            snap = Clone(_latest);

        await MergeParentFlagsAsync(snap);

        lock (_gate)
        {
            _latest.BettingLocked = snap.BettingLocked;
            _latest.ParentBettingSeconds = snap.ParentBettingSeconds;
            if (_latest.RoundId is null && snap.RoundId is not null)
                _latest.RoundId = snap.RoundId;
        }

        return snap;
    }

    public bool HasRecentGamePush(TimeSpan maxAge)
    {
        lock (_gate)
        {
            if (!_latest.FrameReady && !_latest.OpenPresent && _latest.RoundId is null)
                return false;
            return _latest.UpdatedAtUtc != default
                   && DateTime.UtcNow - _latest.UpdatedAtUtc <= maxAge;
        }
    }

    /// <summary>
    /// Runs script in the top document and every tracked iframe (for road-map overlays etc.).
    /// </summary>
    public async Task ExecuteScriptEverywhereAsync(string script)
    {
        if (_webView?.CoreWebView2 is null || string.IsNullOrWhiteSpace(script))
            return;

        try { await _webView.CoreWebView2.ExecuteScriptAsync(script); }
        catch { /* top doc may be mid-navigation */ }

        foreach (var frame in _messageFrames.ToArray())
        {
            try
            {
                if (frame.IsDestroyed() != 0)
                    continue;
                await frame.ExecuteScriptAsync(script);
            }
            catch
            {
                // frame not ready / destroyed / cross-check fail
            }
        }
    }

    /// <summary>Remember shoe-start round ids; game WatchScript re-applies marks every tick.</summary>
    public void SetShoeWantRounds(IReadOnlyList<int> rounds)
    {
        _shoeWantRounds = rounds?.Distinct().Where(r => r > 0).ToArray() ?? Array.Empty<int>();
        _lastShoeMarkedCount = 0;
    }

    public int LastShoeMarkedCount => _lastShoeMarkedCount;

    /// <summary>
    /// Push want-rounds + apply marks into the known game iframe first, then everywhere.
    /// Returns marked count from game frame when available.
    /// </summary>
    public async Task<int> ApplyShoeOverlayToGameAsync(string applyScript)
    {
        if (string.IsNullOrWhiteSpace(applyScript))
            return 0;

        var marked = 0;
        var game = _lastGameFrame;
        if (game is not null && game.IsDestroyed() == 0)
        {
            try
            {
                await PushShoeWantToFrameAsync(game);
                var raw = await game.ExecuteScriptAsync(applyScript);
                marked = ParseScriptIntResult(raw);
            }
            catch
            {
                // fall through to everywhere
            }
        }

        await ExecuteScriptEverywhereAsync(BuildShoeWantPushScript());
        await ExecuteScriptEverywhereAsync(applyScript);
        return marked;
    }

    private async Task PushShoeWantToFrameAsync(CoreWebView2Frame frame)
    {
        try
        {
            if (frame.IsDestroyed() != 0)
                return;
            await frame.ExecuteScriptAsync(BuildShoeWantPushScript());
        }
        catch
        {
            // ignore
        }
    }

    private string BuildShoeWantPushScript()
    {
        var csv = string.Join(",", _shoeWantRounds);
        return $$"""
            (() => {
              window.__lotusShoeForceInWatch = true;
              window.__lotusShoeWantRounds = [{{csv}}].filter(n => Number.isFinite(n) && n > 0);
              try {
                if (typeof window.__lotusApplyShoeMarks === 'function')
                  return window.__lotusApplyShoeMarks();
              } catch (_) {}
              return 0;
            })()
            """;
    }

    private static bool IsGameFrameUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        return url.Contains("play.lotusgm.net", StringComparison.OrdinalIgnoreCase)
               || url.Contains("lotus.livevd.com", StringComparison.OrdinalIgnoreCase)
               || url.Contains("/oe", StringComparison.OrdinalIgnoreCase);
    }

    private static int ParseScriptIntResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            return 0;
        var text = raw.Trim();
        if (text.StartsWith('"'))
        {
            try { text = JsonSerializer.Deserialize<string>(text) ?? text; }
            catch { return 0; }
        }
        return int.TryParse(text, out var n) ? n : 0;
    }

    /// <summary>
    /// Runs an IIFE that returns a JSON array of ints; merges results from top + all frames.
    /// </summary>
    public async Task<HashSet<int>> QueryIntArrayEverywhereAsync(string scriptReturningJsonIntArray)
    {
        var found = new HashSet<int>();
        if (_webView?.CoreWebView2 is null || string.IsNullOrWhiteSpace(scriptReturningJsonIntArray))
            return found;

        async Task IngestAsync(Func<Task<string>> exec)
        {
            try
            {
                var raw = await exec();
                foreach (var n in ParseIntArrayResult(raw))
                    found.Add(n);
            }
            catch { /* ignore */ }
        }

        await IngestAsync(() => _webView.CoreWebView2.ExecuteScriptAsync(scriptReturningJsonIntArray));

        foreach (var frame in _messageFrames.ToArray())
        {
            if (frame.IsDestroyed() != 0)
                continue;
            var f = frame;
            await IngestAsync(() => f.ExecuteScriptAsync(scriptReturningJsonIntArray));
        }

        return found;
    }

    private static IEnumerable<int> ParseIntArrayResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            yield break;

        var text = raw;
        // ExecuteScriptAsync JSON-encodes string returns: "\"[1,2]\"" → "[1,2]"
        if (text.StartsWith('"'))
        {
            try { text = JsonSerializer.Deserialize<string>(text) ?? text; }
            catch { yield break; }
        }

        if (string.IsNullOrWhiteSpace(text) || text[0] != '[')
            yield break;

        int[]? arr = null;
        try { arr = JsonSerializer.Deserialize<int[]>(text); }
        catch { yield break; }

        if (arr is null)
            yield break;
        foreach (var n in arr)
            yield return n;
    }

    /// <param name="mn102Flow">
    /// true = mn102 Element UI (확인박스→승인→notification).
    /// false = sho Vue / legacy sho-005 parent betting UI.
    /// </param>
    /// <param name="sho001Flow">
    /// true = sho-001 / sho-005 Vue mini-betting-button → slip input → 배팅하기.
    /// Ignored when <paramref name="mn102Flow"/> is true.
    /// </param>
    public async Task<BetPlaceResult> PlaceBetAsync(
        BetSide side,
        int amount,
        bool mn102Flow = false,
        bool sho001Flow = false)
    {
        _captureBetReject = true;
        _betRejectText = null;
        try
        {
            var placed = mn102Flow
                ? await PlaceBetMn102Async(side, amount)
                : sho001Flow
                    ? await PlaceBetSho001Async(side, amount)
                    : await PlaceBetSho005Async(side, amount);
            var message = _betRejectText?.Trim() ?? "";
            var below = !placed && message.Contains("최소", StringComparison.Ordinal);
            return new BetPlaceResult(placed, below, message);
        }
        finally
        {
            _captureBetReject = false;
        }
    }

    private void NoteBetReject(string message)
    {
        if (!_captureBetReject || string.IsNullOrWhiteSpace(message))
            return;
        if (!message.Contains("최소", StringComparison.Ordinal))
            return;
        _betRejectText = message.Trim();
    }

    /// <summary>sho-005 only: .btn_zone* → #price → #btnBett → window.alert 성공문구.</summary>
    public async Task<bool> PlaceBetSho005Async(BetSide side, int amount)
    {
        await EnsureReadyAsync();
        var zone = side is BetSide.Under or BetSide.Over ? "02" : "01";
        var which = side switch
        {
            BetSide.Under or BetSide.Red => "left",
            BetSide.Over or BetSide.Black => "right",
            _ => "left"
        };

        var pickScript = $$"""
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              if (document.querySelector('.betting_lock') &&
                  getComputedStyle(document.querySelector('.betting_lock')).display !== 'none')
                return 'locked';

              const zone = document.querySelector('.btn_zone{{zone}}');
              if (!zone) return 'no-zone';
              const sel = '{{which}}' === 'left'
                ? 'a.float_left.betting, a.betting.float_left, a.float_left.unbetting'
                : 'a.float_right.betting, a.betting.float_right, a.float_right.unbetting';
              let btn = zone.querySelector(sel);
              if (!btn) btn = zone.querySelector('a.betting, a.unbetting');
              if (!btn || btn.getAttribute('flag') === 'N') return 'no-btn';
              dispatchClick(btn);
              return 'ok';
            })()
            """;

        var pickRaw = await _webView!.CoreWebView2.ExecuteScriptAsync(pickScript);
        var pick = UnwrapJsonString(pickRaw) ?? pickRaw;
        if (!pick.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"베팅 사이드 선택 실패: {pick}");
            return false;
        }

        return await ExecuteBetSho005Async(amount);
    }

    /// <summary>
    /// sho-005: #price → #btnBett → hooked alert ("베팅이 정상적으로 되었습니다").
    /// </summary>
    public async Task<bool> ExecuteBetSho005Async(int amount, TimeSpan? alertTimeout = null)
    {
        await EnsureReadyAsync();
        var timeout = alertTimeout ?? TimeSpan.FromSeconds(5);

        var setPriceScript = $$"""
            (() => {
              const price = document.querySelector('#price');
              if (!price) return 'no-price';
              price.focus();
              const desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
              const v = String({{amount}});
              if (desc && desc.set) desc.set.call(price, v);
              else price.value = v;
              price.dispatchEvent(new Event('input', { bubbles: true }));
              price.dispatchEvent(new Event('keyup', { bubbles: true }));
              price.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """;

        var setRaw = await _webView!.CoreWebView2.ExecuteScriptAsync(setPriceScript);
        var setResult = UnwrapJsonString(setRaw) ?? setRaw;
        if (!setResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"베팅금액 입력 실패: {setResult}");
            return false;
        }

        await Task.Delay(150);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _betDialogTcs = tcs;

        const string clickSubmitScript = """
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const submit = document.querySelector('#btnBett');
              if (!submit) return 'no-submit';
              dispatchClick(submit);
              return 'ok';
            })()
            """;

        var clickRaw = await _webView.CoreWebView2.ExecuteScriptAsync(clickSubmitScript);
        var clickResult = UnwrapJsonString(clickRaw) ?? clickRaw;
        if (!clickResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            _betDialogTcs = null;
            EmitLog("WARN", $"베팅하기 클릭 실패: {clickResult}");
            return false;
        }

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
        if (completed != tcs.Task)
        {
            tcs.TrySetResult(false);
            if (ReferenceEquals(_betDialogTcs, tcs))
                _betDialogTcs = null;
            EmitLog("WARN", $"베팅 alert 대기 타임아웃 ({timeout.TotalSeconds:0}s) — 성공 미확인");
            return false;
        }

        if (ReferenceEquals(_betDialogTcs, tcs))
            _betDialogTcs = null;

        return await tcs.Task;
    }

    /// <summary>
    /// mn102 only: .items-ratio → input.bet-amount → cart_btn2 →
    /// el-message-box 승인 → el-notification 승인성공/승인실패.
    /// Does not use window.alert / _betDialogTcs (sho-005 path).
    /// </summary>
    public async Task<bool> PlaceBetMn102Async(BetSide side, int amount)
    {
        await EnsureReadyAsync();
        // Ensure sho-005 alert waiter cannot be completed by stray dialogs during mn102 bet
        _betDialogTcs = null;

        var mnLabel = side switch
        {
            BetSide.Under => "언더",
            BetSide.Over => "오버",
            BetSide.Red => "빨강",
            BetSide.Black => "검정",
            _ => ""
        };
        if (string.IsNullOrEmpty(mnLabel))
        {
            EmitLog("WARN", "mn102 베팅: 지원하지 않는 사이드");
            return false;
        }

        var pickScript = $$"""
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const want = '{{mnLabel}}';
              const titles = document.querySelectorAll('.items-ratio-color-title');
              for (const t of titles) {
                const text = (t.textContent || '').replace(/\s+/g, '').trim();
                if (!text.includes(want)) continue;
                const btn = t.closest('.items') || t.closest('.mini_btn') || t.parentElement;
                if (!btn) continue;
                dispatchClick(btn);
                return 'ok';
              }
              return 'no-zone';
            })()
            """;

        var pickRaw = await _webView!.CoreWebView2.ExecuteScriptAsync(pickScript);
        var pick = UnwrapJsonString(pickRaw) ?? pickRaw;
        if (!pick.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"mn102 베팅 사이드 선택 실패: {pick}");
            return false;
        }

        var setPriceScript = $$"""
            (() => {
              const price = document.querySelector('input.bet-amount');
              if (!price) return 'no-price';
              price.focus();
              const desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
              const v = String({{amount}});
              if (desc && desc.set) desc.set.call(price, v);
              else price.value = v;
              price.dispatchEvent(new Event('input', { bubbles: true }));
              price.dispatchEvent(new Event('keyup', { bubbles: true }));
              price.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """;

        var setRaw = await _webView.CoreWebView2.ExecuteScriptAsync(setPriceScript);
        var setResult = UnwrapJsonString(setRaw) ?? setRaw;
        if (!setResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"mn102 베팅금액 입력 실패: {setResult}");
            return false;
        }

        await Task.Delay(150);

        // Ignore notifications that already exist before this bet attempt
        await _webView.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              const ids = [];
              document.querySelectorAll('.el-notification').forEach((n, i) => {
                if (!n.getAttribute('data-lotus-note-id'))
                  n.setAttribute('data-lotus-note-id', 'pre-' + Date.now() + '-' + i);
                ids.push(n.getAttribute('data-lotus-note-id'));
              });
              window.__lotusMn102IgnoreNotes = ids;
              return ids.length;
            })()
            """);

        const string clickSubmitScript = """
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const submit = document.querySelector('button.cart_btn2');
              if (!submit) return 'no-submit';
              dispatchClick(submit);
              return 'ok';
            })()
            """;

        var clickRaw = await _webView.CoreWebView2.ExecuteScriptAsync(clickSubmitScript);
        var clickResult = UnwrapJsonString(clickRaw) ?? clickRaw;
        if (!clickResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"mn102 베팅하기 클릭 실패: {clickResult}");
            return false;
        }

        return await CompleteMn102BetUiAsync(TimeSpan.FromSeconds(8));
    }

    /// <summary>
    /// sho-001 / sho-005 Vue: .mini-betting-button (레드/블랙/오버/언더) → .slip-summary__input → .slip-actions__bet.
    /// Confirms from the site popup that appears after submit (no confirm button; auto-dismiss),
    /// then balance drop / slip reset. Does not scan always-visible slip labels.
    /// </summary>
    public async Task<bool> PlaceBetSho001Async(BetSide side, int amount)
    {
        await EnsureReadyAsync();
        _betDialogTcs = null;

        var label = side switch
        {
            BetSide.Under => "언더",
            BetSide.Over => "오버",
            BetSide.Red => "레드",
            BetSide.Black => "블랙",
            _ => ""
        };
        if (string.IsNullOrEmpty(label))
        {
            EmitLog("WARN", "sho-001 베팅: 지원하지 않는 사이드");
            return false;
        }

        var pickScript = $$"""
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const want = '{{label}}';
              const chips = document.querySelectorAll('.mini-betting-button__chip');
              for (const chip of chips) {
                const text = ((chip.getAttribute('data-label') || chip.textContent || '') + '')
                  .replace(/\s+/g, '').trim();
                if (text !== want) continue;
                const btn = chip.closest('button.mini-betting-button') || chip.closest('button');
                if (!btn) continue;
                dispatchClick(btn);
                return 'ok';
              }
              return 'no-zone';
            })()
            """;

        var pickRaw = await _webView!.CoreWebView2.ExecuteScriptAsync(pickScript);
        var pick = UnwrapJsonString(pickRaw) ?? pickRaw;
        if (!pick.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"sho-001 베팅 사이드 선택 실패: {pick}");
            return false;
        }

        await Task.Delay(120);

        var setPriceScript = $$"""
            (() => {
              const price = document.querySelector('.default-layout__aside input.slip-summary__input')
                || document.querySelector('input.slip-summary__input');
              if (!price) return 'no-price';
              price.focus();
              const desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
              const v = String({{amount}});
              if (desc && desc.set) desc.set.call(price, v);
              else price.value = v;
              price.dispatchEvent(new Event('input', { bubbles: true }));
              price.dispatchEvent(new Event('keyup', { bubbles: true }));
              price.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """;

        var setRaw = await _webView.CoreWebView2.ExecuteScriptAsync(setPriceScript);
        var setResult = UnwrapJsonString(setRaw) ?? setRaw;
        if (!setResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            EmitLog("WARN", $"sho-001 베팅금액 입력 실패: {setResult}");
            return false;
        }

        var enabled = false;
        for (var i = 0; i < 15; i++)
        {
            var readyRaw = await _webView.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const btn = document.querySelector('.default-layout__aside button.slip-actions__bet')
                    || document.querySelector('button.slip-actions__bet');
                  if (!btn) return 'no-submit';
                  if (btn.disabled || btn.classList.contains('is-disabled')) return 'disabled';
                  return 'ok';
                })()
                """);
            var ready = UnwrapJsonString(readyRaw) ?? readyRaw;
            if (ready.Contains("ok", StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                break;
            }
            await Task.Delay(80);
        }
        if (!enabled)
        {
            EmitLog("WARN", "sho-001 베팅하기 버튼이 활성화되지 않았습니다.");
            return false;
        }

        var beforeBalance = await ReadSho001BalanceAsync();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _betDialogTcs = tcs;
        await ArmSho001BetWatchAsync();

        const string clickSubmitScript = """
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const submit = document.querySelector('.default-layout__aside button.slip-actions__bet')
                || document.querySelector('button.slip-actions__bet');
              if (!submit) return 'no-submit';
              if (submit.disabled || submit.classList.contains('is-disabled')) return 'disabled';
              dispatchClick(submit);
              return 'ok';
            })()
            """;

        var clickRaw = await _webView.CoreWebView2.ExecuteScriptAsync(clickSubmitScript);
        var clickResult = UnwrapJsonString(clickRaw) ?? clickRaw;
        if (!clickResult.Contains("ok", StringComparison.OrdinalIgnoreCase))
        {
            await DisarmSho001BetWatchAsync();
            _betDialogTcs = null;
            EmitLog("WARN", $"sho-001 베팅하기 클릭 실패: {clickResult}");
            return false;
        }

        var seenNotes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                if (tcs.Task.IsCompleted)
                    return await tcs.Task;

                var poll = await PollSho001BetWatchAsync();
                if (poll.StartsWith("min:", StringComparison.OrdinalIgnoreCase))
                {
                    var notice = poll[4..].Trim();
                    NoteBetReject(notice);
                    EmitSho001BetNotice(notice);
                    EmitLog("WARN", $"sho-001 베팅 최소금액 미달: {notice}");
                    return false;
                }
                if (poll.StartsWith("fail:", StringComparison.OrdinalIgnoreCase))
                {
                    var notice = poll[5..].Trim();
                    EmitSho001BetNotice(notice);
                    EmitLog("WARN", $"sho-001 베팅 실패 문구 확인: {notice}");
                    return false;
                }
                if (poll.StartsWith("success:", StringComparison.OrdinalIgnoreCase))
                {
                    var notice = poll[8..].Trim();
                    EmitSho001BetNotice(notice);
                    EmitLog("INFO", $"sho-001 베팅 성공 확인 (팝업 {notice})");
                    return true;
                }
                if (poll.StartsWith("note:", StringComparison.OrdinalIgnoreCase))
                {
                    var notice = poll[5..].Trim();
                    if (seenNotes.Add(notice))
                        EmitSho001BetNotice(notice);
                }
                else if (poll.Equals("slip-reset", StringComparison.OrdinalIgnoreCase))
                {
                    EmitLog("INFO", "sho-001 베팅 성공 확인 (slip-reset)");
                    return true;
                }

                var afterBalance = await ReadSho001BalanceAsync();
                if (beforeBalance is decimal before && afterBalance is decimal after
                    && after <= before - amount)
                {
                    EmitLog("INFO", $"sho-001 베팅 성공 확인 (잔액 {before:N0} → {after:N0})");
                    return true;
                }

                await Task.Delay(120);
            }

            tcs.TrySetResult(false);
            EmitLog("WARN", "sho-001 베팅 확인 타임아웃 — 성공 미확인");
            return false;
        }
        finally
        {
            if (ReferenceEquals(_betDialogTcs, tcs))
                _betDialogTcs = null;
            await DisarmSho001BetWatchAsync();
        }
    }

    private async Task ArmSho001BetWatchAsync()
    {
        try
        {
            await ExecuteSho001BetWatchScriptAsync(Sho001BetWatchArmScript);
        }
        catch
        {
            // Observer is best-effort; poll still reads visible popups.
        }
    }

    private async Task DisarmSho001BetWatchAsync()
    {
        try
        {
            await ExecuteSho001BetWatchScriptAsync(Sho001BetWatchDisarmScript);
        }
        catch
        {
            // ignore
        }
    }

    private async Task<string> PollSho001BetWatchAsync()
    {
        try
        {
            var raw = await ExecuteSho001BetWatchScriptAsync(Sho001BetWatchPollScript);
            if (string.IsNullOrWhiteSpace(raw))
                return "wait";
            return UnwrapJsonString(raw) ?? raw;
        }
        catch
        {
            return "wait";
        }
    }

    private async Task<string?> ExecuteSho001BetWatchScriptAsync(string script)
    {
        if (_webView?.CoreWebView2 is null)
            return null;

        string? top = null;
        try
        {
            top = await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
            // top doc may be mid-navigation
        }

        var topText = UnwrapJsonString(top ?? "") ?? top;
        if (IsSho001BetWatchHit(topText))
            return top;

        foreach (var frame in _messageFrames.ToArray())
        {
            try
            {
                if (frame.IsDestroyed() != 0)
                    continue;
                var raw = await frame.ExecuteScriptAsync(script);
                var text = UnwrapJsonString(raw) ?? raw;
                if (IsSho001BetWatchHit(text))
                    return raw;
            }
            catch
            {
                // frame not ready / cross-origin
            }
        }

        return top;
    }

    private static bool IsSho001BetWatchHit(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.StartsWith("min:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fail:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("success:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("note:", StringComparison.OrdinalIgnoreCase)
            || text.Equals("slip-reset", StringComparison.OrdinalIgnoreCase));

    private void EmitSho001BetNotice(string notice)
    {
        if (string.IsNullOrWhiteSpace(notice))
            return;
        EmitLog("INFO", $"[사이트통보] {notice.Trim()}");
    }

    private static bool IsSho001BetSuccessText(string message) =>
        message.Contains("배팅이 정상", StringComparison.Ordinal)
        || message.Contains("베팅이 정상", StringComparison.Ordinal)
        || message.Contains("배팅이 완료", StringComparison.Ordinal)
        || message.Contains("베팅이 완료", StringComparison.Ordinal)
        || message.Contains("정상적으로 배팅", StringComparison.Ordinal)
        || message.Contains("정상적으로 베팅", StringComparison.Ordinal)
        || message.Contains("배팅 완료", StringComparison.Ordinal)
        || message.Contains("베팅 완료", StringComparison.Ordinal)
        || message.Contains("배팅성공", StringComparison.Ordinal)
        || message.Contains("베팅성공", StringComparison.Ordinal)
        || message.Contains("배팅이 성공", StringComparison.Ordinal)
        || message.Contains("베팅이 성공", StringComparison.Ordinal);

    private async Task<decimal?> ReadSho001BalanceAsync()
    {
        try
        {
            var raw = await _webView!.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const el = document.querySelector('.app-header-user-bar__money');
                  return el ? (el.textContent || '').trim() : '';
                })()
                """);
            var text = UnwrapJsonString(raw) ?? raw ?? "";
            var digits = new string(text.Where(c => char.IsDigit(c)).ToArray());
            if (decimal.TryParse(digits, out var n))
                return n;
        }
        catch
        {
            // ignore
        }
        return null;
    }

    /// <summary>
    /// Snapshot existing overlays, then record newly appeared sho-001 bet popups.
    /// Popup has no confirm button and disappears on its own.
    /// </summary>
    private const string Sho001BetWatchArmScript = """
(() => {
  function isVisible(el) {
    if (!el || el.nodeType !== 1) return false;
    const st = getComputedStyle(el);
    if (st.display === 'none' || st.visibility === 'hidden' || Number(st.opacity) === 0) return false;
    const r = el.getBoundingClientRect();
    return r.width > 1 && r.height > 1;
  }
  function nodeText(el) {
    return ((el && (el.innerText || el.textContent)) || '').replace(/\s+/g, ' ').trim();
  }
  function looksLikePopup(el) {
    if (!el || el.nodeType !== 1) return false;
    const role = String(el.getAttribute('role') || '').toLowerCase();
    if (role === 'alert' || role === 'status' || role === 'dialog' || el.hasAttribute('aria-live'))
      return true;
    const cls = String(el.className || '');
    if (/toast|modal|popup|alert|notify|snack|dialog|overlay|notice|msgbox|message-box/i.test(cls))
      return true;
    const st = getComputedStyle(el);
    const z = parseInt(st.zIndex, 10);
    return (st.position === 'fixed' || st.position === 'sticky') && !isNaN(z) && z >= 100;
  }
  function collectVisiblePopupTexts() {
    const out = [];
    const seen = new Set();
    document.querySelectorAll('body *').forEach(el => {
      if (!looksLikePopup(el) || !isVisible(el)) return;
      if (el.parentElement && looksLikePopup(el.parentElement) && isVisible(el.parentElement)) return;
      const t = nodeText(el);
      if (!t || t.length > 240 || seen.has(t)) return;
      seen.add(t);
      out.push(t);
    });
    return out;
  }
  function interesting(text) {
    return /배팅|베팅|최소|잔액|성공|실패|완료|마감|불가|부족/.test(String(text || ''));
  }
  function pushNote(text) {
    const t = String(text || '').replace(/\s+/g, ' ').trim();
    if (!t || t.length < 4 || t.length > 240 || !interesting(t)) return;
    if (!window.__lotusSho001BetNotes) window.__lotusSho001BetNotes = [];
    if (window.__lotusSho001BetNotes.indexOf(t) >= 0) return;
    window.__lotusSho001BetNotes.push(t);
  }

  window.__lotusSho001BetBaseline = collectVisiblePopupTexts();
  window.__lotusSho001BetNotes = [];
  if (window.__lotusSho001BetObs) {
    try { window.__lotusSho001BetObs.disconnect(); } catch (_) {}
  }
  window.__lotusSho001BetObs = new MutationObserver(muts => {
    for (const m of muts) {
      if (m.type === 'childList') {
        m.addedNodes.forEach(n => {
          if (n.nodeType !== 1) return;
          pushNote(nodeText(n));
          if (!n.querySelectorAll) return;
          n.querySelectorAll('*').forEach(ch => {
            if (looksLikePopup(ch)) pushNote(nodeText(ch));
          });
        });
      } else {
        const el = m.target && m.target.nodeType === 1 ? m.target : (m.target && m.target.parentElement);
        if (!el) continue;
        const root = (el.closest && el.closest('[role="alert"],[role="status"],[role="dialog"],[aria-live],[class*="toast"],[class*="modal"],[class*="popup"],[class*="alert"],[class*="notify"],[class*="snack"],[class*="dialog"],[class*="overlay"]')) || el;
        if (root && (looksLikePopup(root) || interesting(nodeText(root))))
          pushNote(nodeText(root));
      }
    }
  });
  window.__lotusSho001BetObs.observe(document.documentElement, {
    childList: true,
    subtree: true,
    characterData: true,
    attributes: true,
    attributeFilter: ['class', 'style', 'hidden']
  });
  return 'armed';
})()
""";

    private const string Sho001BetWatchPollScript = """
(() => {
  function isVisible(el) {
    if (!el || el.nodeType !== 1) return false;
    const st = getComputedStyle(el);
    if (st.display === 'none' || st.visibility === 'hidden' || Number(st.opacity) === 0) return false;
    const r = el.getBoundingClientRect();
    return r.width > 1 && r.height > 1;
  }
  function nodeText(el) {
    return ((el && (el.innerText || el.textContent)) || '').replace(/\s+/g, ' ').trim();
  }
  function looksLikePopup(el) {
    if (!el || el.nodeType !== 1) return false;
    const role = String(el.getAttribute('role') || '').toLowerCase();
    if (role === 'alert' || role === 'status' || role === 'dialog' || el.hasAttribute('aria-live'))
      return true;
    const cls = String(el.className || '');
    if (/toast|modal|popup|alert|notify|snack|dialog|overlay|notice|msgbox|message-box/i.test(cls))
      return true;
    const st = getComputedStyle(el);
    const z = parseInt(st.zIndex, 10);
    return (st.position === 'fixed' || st.position === 'sticky') && !isNaN(z) && z >= 100;
  }
  function classify(text) {
    const t = String(text || '').replace(/\s+/g, ' ').trim();
    if (!t) return '';
    const bet = /배팅|베팅/.test(t);
    if (/최소/.test(t) && (bet || /금액/.test(t))) return 'min';
    if (bet && /(정상|완료|성공|접수|처리되었|반영되었)/.test(t)) return 'success';
    if ((bet && /(실패|불가|마감|취소|오류|초과)/.test(t)) || /잔액이 부족|금액이 부족|보유.{0,6}부족/.test(t))
      return 'fail';
    if (/배팅|베팅|최소|잔액|성공|실패|완료/.test(t)) return 'note';
    return '';
  }

  const baseline = new Set(window.__lotusSho001BetBaseline || []);
  const fresh = [];
  const seen = new Set();
  function addFresh(text) {
    const t = String(text || '').replace(/\s+/g, ' ').trim();
    if (!t || t.length > 240 || baseline.has(t) || seen.has(t)) return;
    seen.add(t);
    fresh.push(t);
  }
  (window.__lotusSho001BetNotes || []).forEach(addFresh);
  document.querySelectorAll('body *').forEach(el => {
    if (!looksLikePopup(el) || !isVisible(el)) return;
    if (el.parentElement && looksLikePopup(el.parentElement) && isVisible(el.parentElement)) return;
    addFresh(nodeText(el));
  });

  let note = '';
  for (const t of fresh) {
    const kind = classify(t);
    if (kind === 'min') return 'min:' + t;
    if (kind === 'fail') return 'fail:' + t;
    if (kind === 'success') return 'success:' + t;
    if (kind === 'note' && !note) note = t;
  }
  if (note) return 'note:' + note;

  const btn = document.querySelector('.default-layout__aside button.slip-actions__bet')
    || document.querySelector('button.slip-actions__bet');
  const input = document.querySelector('.default-layout__aside input.slip-summary__input')
    || document.querySelector('input.slip-summary__input');
  const disabled = !!(btn && (btn.disabled || btn.classList.contains('is-disabled')));
  const empty = !input || !String(input.value || '').trim() || String(input.value).trim() === '0';
  if (disabled && empty) return 'slip-reset';
  return 'wait';
})()
""";

    private const string Sho001BetWatchDisarmScript = """
(() => {
  try {
    if (window.__lotusSho001BetObs) window.__lotusSho001BetObs.disconnect();
  } catch (_) {}
  window.__lotusSho001BetObs = null;
  window.__lotusSho001BetNotes = [];
  window.__lotusSho001BetBaseline = [];
  return 'disarmed';
})()
""";

    /// <summary>
    /// mn102: poll for el-message-box (승인), then el-notification (승인성공/승인실패).
    /// </summary>
    private async Task<bool> CompleteMn102BetUiAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var approved = false;

        while (DateTime.UtcNow < deadline)
        {
            var step = await EvalMn102BetUiStepAsync(approved);
            var bar = step.IndexOf('|');
            var kind = bar < 0 ? step : step[..bar];
            var detail = bar < 0 ? "" : step[(bar + 1)..];
            switch (kind)
            {
                case "approved":
                    if (!approved)
                    {
                        approved = true;
                        EmitLog("INFO", "mn102 베팅확인 승인 클릭");
                    }
                    break;
                case "success":
                    EmitLog("INFO", "mn102 베팅 성공 확인 (승인성공)");
                    return true;
                case "fail":
                case "fail-msg":
                case "min":
                    if (!string.IsNullOrWhiteSpace(detail))
                        NoteBetReject(detail);
                    EmitLog("WARN", string.IsNullOrWhiteSpace(detail)
                        ? "mn102 베팅 실패 (승인실패)"
                        : $"mn102 베팅 실패: {detail}");
                    return false;
            }

            await Task.Delay(120);
        }

        EmitLog("WARN", approved
            ? "mn102 베팅 notification 대기 타임아웃 — 성공 미확인"
            : "mn102 베팅확인 박스/승인 대기 타임아웃");
        return false;
    }

    private async Task<string> EvalMn102BetUiStepAsync(bool alreadyApproved)
    {
        var approvedJs = alreadyApproved ? "true" : "false";
        var script = $$"""
            (() => {
              function dispatchClick(el) {
                const opts = { bubbles: true, cancelable: true, view: window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              function isVisible(el) {
                if (!el) return false;
                const st = getComputedStyle(el);
                if (st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0')
                  return false;
                const r = el.getBoundingClientRect();
                return r.width > 0 && r.height > 0;
              }

              function claimNotice(el, title, body) {
                if (!el || el.getAttribute('data-lotus-notice-logged') === '1') return;
                const t = String(title || '').replace(/\s+/g, ' ').trim();
                const b = String(body || '').replace(/\s+/g, ' ').trim();
                const text = t && b ? (t + '\n' + b) : (b || t);
                if (!text) return;
                el.setAttribute('data-lotus-notice-logged', '1');
                try {
                  if (window.chrome && chrome.webview && chrome.webview.postMessage)
                    chrome.webview.postMessage({ type: 'SITE_NOTICE', message: text });
                } catch (_) {}
              }

              const ignore = new Set(window.__lotusMn102IgnoreNotes || []);

              // New notifications only (after this bet click)
              const notes = document.querySelectorAll('.el-notification');
              for (const n of notes) {
                const id = n.getAttribute('data-lotus-note-id');
                if (id && ignore.has(id)) continue;
                if (!n.getAttribute('data-lotus-note-id'))
                  n.setAttribute('data-lotus-note-id', 'new-' + Date.now());
                const title = ((n.querySelector('.el-notification__title') || {}).textContent || '').trim();
                const body = ((n.querySelector('.el-notification__content') || {}).textContent || '').trim();
                claimNotice(n, title, body);
                const note = (title + ' ' + body).replace(/\s+/g, ' ').trim();
                if (note.includes('최소')) return 'min|' + note;
                if (title.includes('승인성공') || body.includes('베팅이 승인'))
                  return 'success';
                if (title.includes('승인실패') || body.includes('승인실패') || body.includes('최대베팅횟수'))
                  return 'fail|' + note;
              }

              const toasts = document.querySelectorAll('.el-message');
              for (const n of toasts) {
                const body = ((n.querySelector('.el-message__content') || n).textContent || '').replace(/\s+/g, ' ').trim();
                if (!body.includes('최소')) continue;
                claimNotice(n, '', body);
                return 'min|' + body;
              }

              if ({{approvedJs}})
                return 'waiting';

              // Confirm dialog: 베팅확인 → 승인
              const boxes = document.querySelectorAll('.el-message-box');
              for (const box of boxes) {
                const wrap = box.closest('.el-message-box__wrapper') || box.parentElement || box;
                if (!isVisible(box) && !isVisible(wrap))
                  continue;
                const title = ((box.querySelector('.el-message-box__title') || {}).textContent || '').trim();
                const msg = ((box.querySelector('.el-message-box__message') || {}).textContent || '').trim();
                claimNotice(box, title, msg);
                const boxText = (title + ' ' + msg).replace(/\s+/g, ' ').trim();
                if (boxText.includes('최소')) return 'min|' + boxText;
                const isBetConfirm = title.includes('베팅확인')
                  || msg.includes('베팅을 진행')
                  || msg.includes('베팅을 진행하시겠습니까');
                if (!isBetConfirm) continue;

                let primary = box.querySelector('.el-message-box__btns .el-button--primary');
                if (!primary) {
                  const buttons = box.querySelectorAll('.el-message-box__btns button');
                  for (const b of buttons) {
                    if (((b.textContent || '').replace(/\s+/g, '')).includes('승인')) {
                      primary = b;
                      break;
                    }
                  }
                }
                if (!primary) return 'no-approve-btn';
                dispatchClick(primary);
                return 'approved';
              }
              return 'waiting';
            })()
            """;

        try
        {
            var raw = await _webView!.CoreWebView2.ExecuteScriptAsync(script);
            return UnwrapJsonString(raw) ?? raw?.Trim('"') ?? "waiting";
        }
        catch
        {
            return "waiting";
        }
    }

    // Back-compat alias used nowhere critical — keep sho-005 semantics if referenced.
    public Task<bool> ExecuteBetAsync(int amount, TimeSpan? alertTimeout = null) =>
        ExecuteBetSho005Async(amount, alertTimeout);

    private async Task MergeParentFlagsAsync(LiveGameSnapshot snap)
    {
        try
        {
            var raw = await _webView!.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const lock = document.querySelector('.betting_lock');
                  let locked = !!(lock && getComputedStyle(lock).display !== 'none');
                  // sho-005: #countdown / #round — mn102: .close-timer / .turn-value
                  // sho-001: .mini-round-info 마감 / 회차
                  const cd = document.querySelector('#countdown')
                    || document.querySelector('.close-timer');
                  const round = document.querySelector('#round')
                    || document.querySelector('.turn-value');
                  let parentSec = null;
                  if (cd) {
                    const t = (cd.textContent || '').trim();
                    const m = t.match(/(\d+)\s*:\s*(\d+)/);
                    if (m) parentSec = parseInt(m[1],10)*60 + parseInt(m[2],10);
                  }
                  let parentRound = null;
                  if (round) {
                    const n = (round.textContent || '').replace(/\D/g,'');
                    if (n) parentRound = parseInt(n,10);
                  }
                  const sho001 = document.querySelector('.mini-round-info');
                  if (sho001) {
                    const cells = sho001.querySelectorAll('.mini-round-info__cell');
                    cells.forEach(cell => {
                      const label = ((cell.querySelector('.mini-round-info__label') || {}).textContent || '').trim();
                      const value = ((cell.querySelector('.mini-round-info__value') || cell).textContent || '').trim();
                      if (label.indexOf('마감') >= 0) {
                        const m = value.match(/(\d+)\s*:\s*(\d+)/);
                        if (m) parentSec = parseInt(m[1],10)*60 + parseInt(m[2],10);
                      }
                      if (label.indexOf('회차') >= 0) {
                        const n = value.replace(/\D/g,'');
                        if (n) parentRound = parseInt(n,10);
                      }
                    });
                    const betBtn = document.querySelector('.default-layout__aside button.slip-actions__bet')
                      || document.querySelector('button.slip-actions__bet');
                    if (parentSec === 0) locked = true;
                    if (betBtn && betBtn.disabled && parentSec !== null && parentSec < 5) locked = true;
                  }
                  return JSON.stringify({ locked, parentSec, parentRound });
                })()
                """);
            var json = UnwrapJsonString(raw);
            if (json is null) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            snap.BettingLocked = root.GetProperty("locked").GetBoolean();
            if (root.TryGetProperty("parentSec", out var ps) && ps.ValueKind == JsonValueKind.Number)
                snap.ParentBettingSeconds = ps.GetInt32();
            if (snap.RoundId is null && root.TryGetProperty("parentRound", out var pr) && pr.ValueKind == JsonValueKind.Number)
                snap.RoundId = pr.GetInt32();
            // Parent clock only when iframe timer never pushed
            if (snap.TimerSeconds is null && snap.ParentBettingSeconds is not null
                && string.Equals(snap.Source, "idle", StringComparison.OrdinalIgnoreCase))
                snap.TimerSeconds = snap.ParentBettingSeconds;
        }
        catch
        {
            // ignore
        }
    }

    private void EmitLog(string level, string message)
    {
        try { LogMessage?.Invoke(level, message); }
        catch { /* UI subscriber must not break reader */ }
    }

    private static LiveGameSnapshot Clone(LiveGameSnapshot s) => new()
    {
        RoundId = s.RoundId,
        TimerSeconds = s.TimerSeconds,
        ParentBettingSeconds = s.ParentBettingSeconds,
        OpenFingerprint = s.OpenFingerprint,
        OpenPresent = s.OpenPresent,
        HiddenSlotPresent = s.HiddenSlotPresent,
        HiddenIsFaceSvg = s.HiddenIsFaceSvg,
        HiddenIsBack = s.HiddenIsBack,
        ResultRound = s.ResultRound,
        ResultOpenToken = s.ResultOpenToken,
        ResultHiddenToken = s.ResultHiddenToken,
        ResultText = s.ResultText,
        ResultVoid = s.ResultVoid,
        BettingLocked = s.BettingLocked,
        Source = s.Source,
        FrameUrl = s.FrameUrl,
        UpdatedAtUtc = s.UpdatedAtUtc,
        FrameReady = s.FrameReady
    };

    private static string Truncate(string url) =>
        url.Length <= 90 ? url : url[..90] + "…";

    private static string? UnwrapJsonString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            return null;
        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? raw.Trim('"');
        }
        catch
        {
            return raw.Trim('"');
        }
    }

    /// <summary>
    /// Overrides window.confirm / window.alert so OS dialogs never appear;
    /// messages are forwarded to C# via chrome.webview.postMessage.
    /// </summary>
    private const string DialogHookScript = """
(() => {
  try {
    if (window.__lotusDialogHooked) return;
    window.__lotusDialogHooked = true;

    function postDialog(kind, message) {
      try {
        if (window.chrome && chrome.webview && typeof chrome.webview.postMessage === 'function')
          chrome.webview.postMessage({ type: 'DIALOG', kind: kind, message: String(message == null ? '' : message) });
      } catch (_) {}
    }

    window.confirm = function (msg) {
      postDialog('confirm', msg);
      return true;
    };
    window.alert = function (msg) {
      postDialog('alert', msg);
    };
  } catch (_) {}
})();
""";

    /// <summary>
    /// Injected into every document (top + iframes) via DocumentCreated and FrameCreated reinject.
    /// </summary>
    private const string WatchScript = """
(() => {
  try {
    if (window.__lotusWatchInstalled) return;
    window.__lotusWatchInstalled = true;

    function post(obj) {
      try {
        if (window.chrome && chrome.webview && typeof chrome.webview.postMessage === 'function')
          chrome.webview.postMessage(obj);
      } catch (_) {}
    }

    function isGameDoc() {
      try {
        const href = String(location.href || '');
        if (/lotus\.livevd\.com/i.test(href) || /play\.lotusgm\.net/i.test(href)
            || /\/oe(\/|$|\?)/i.test(href) || /livevd/i.test(href))
          return true;
        if (document.querySelector('.oddeven-hands, .oddeven-hands.open, .table-standings'))
          return true;
      } catch (_) {}
      return false;
    }

    function fpHash(svg) {
      if (!svg) return '';
      const parts = Array.from(svg.querySelectorAll('path')).map(p =>
        (p.getAttribute('fill') || '') + '|' + (p.getAttribute('d') || ''));
      parts.sort();
      const text = parts.join('\n');
      let h = 2166136261 >>> 0;
      for (let i = 0; i < text.length; i++) {
        h ^= text.charCodeAt(i);
        h = Math.imul(h, 16777619) >>> 0;
      }
      let h2 = 2166136261 >>> 0;
      for (let i = text.length - 1; i >= 0; i--) {
        h2 ^= text.charCodeAt(i);
        h2 = Math.imul(h2, 16777619) >>> 0;
      }
      return ('00000000' + h.toString(16)).slice(-8) + ('00000000' + h2.toString(16)).slice(-8) + text.length.toString(16);
    }

    function parseSec(el) {
      if (!el) return null;
      const n = (el.textContent || '').replace(/\D/g, '');
      if (!n) return null;
      const v = parseInt(n, 10);
      return Number.isFinite(v) ? v : null;
    }

    function parseCardface(el) {
      if (!el) return null;
      const cls = (el.className || '').toString().toLowerCase();
      let suit = null;
      if (cls.includes('spade')) suit = 's';
      else if (cls.includes('club')) suit = 'c';
      else if (cls.includes('diamond')) suit = 'd';
      else if (cls.includes('heart')) suit = 'h';
      const rank = (el.textContent || '').trim();
      if (!suit || !rank) return null;
      return rank + suit;
    }

    function readState() {
      let roundId = null, timerSeconds = null;
      let openPresent = false, hiddenSlotPresent = false, hiddenIsFaceSvg = false, hiddenIsBack = false;
      let openFingerprint = '';
      let resultRound = null, resultOpenToken = null, resultHiddenToken = null, resultText = null;

      const roundEl = document.querySelector('.timer-item.round');
      if (roundEl) {
        const n = (roundEl.textContent || '').replace(/\D/g, '');
        if (n) roundId = parseInt(n, 10);
      }

      const liveCd = document.querySelector('.live-counter .countdown, .lds-ring .countdown, span.countdown.alarm');
      const sideCd = document.querySelector('.timer-countdown .embossed');
      timerSeconds = parseSec(liveCd);
      if (timerSeconds == null) timerSeconds = parseSec(sideCd);

      const openHand = document.querySelector('.oddeven-hands.open');
      if (openHand) {
        const svg = openHand.querySelector('.card-box svg');
        if (svg) {
          openPresent = true;
          openFingerprint = fpHash(svg);
        }
      }

      const hid = document.querySelector('.oddeven-hands.hidden');
      if (hid) {
        hiddenSlotPresent = true;
        hiddenIsFaceSvg = !!hid.querySelector('.card-box svg');
        hiddenIsBack = !!hid.querySelector('img.bg, img[src*="play-card"]');
      }

      let resultVoid = false;
      const row = document.querySelector('table.table-standings tbody tr, .table-standings tbody tr');
      if (row) {
        const rh = row.querySelector('.round-col h6') || row.querySelector('.round-col');
        const ro = row.querySelector('.opencard-col .cardface');
        const rhc = row.querySelector('.hiddencard-col .cardface');
        const rr = row.querySelector('.result-col');
        const rhText = rh ? (rh.textContent || '').trim() : '';
        // 「적특」 = void round (no cards / no odd-even result)
        resultVoid = /적특/.test(rhText);
        const rn = rhText.replace(/\D/g, '');
        if (!resultVoid && rn) resultRound = parseInt(rn, 10);
        if (!resultVoid) {
          resultOpenToken = parseCardface(ro);
          resultHiddenToken = parseCardface(rhc);
          resultText = rr ? (rr.textContent || '').trim() : null;
        } else {
          resultText = rhText || '적특';
        }
      }

      return {
        type: 'GAME_SNAP',
        roundId, timerSeconds, openPresent, openFingerprint,
        hiddenSlotPresent, hiddenIsFaceSvg, hiddenIsBack,
        resultRound, resultOpenToken, resultHiddenToken, resultText, resultVoid,
        url: location.href
      };
    }

    function applyLotusShoeMarksFromWant() {
      // mn102 only — enabled via C# push (__lotusShoeForceInWatch). sho-005 uses bridge overlay.
      if (!window.__lotusShoeForceInWatch) return 0;
      const want = window.__lotusShoeWantRounds;
      if (!Array.isArray(want) || want.length === 0) return 0;
      const roundMark = new Set(want.filter(n => Number.isFinite(n) && n > 0));
      if (roundMark.size === 0) return 0;

      const styleId = 'lotus-shoe-overlay-style';
      if (!document.getElementById(styleId)) {
        const style = document.createElement('style');
        style.id = styleId;
        style.textContent = `
          .lotus-shoe-start {
            outline: 3px solid #F59E0B !important;
            outline-offset: 1px !important;
            border: 2px solid #F59E0B !important;
            box-shadow: inset 0 0 0 2px rgba(245,158,11,0.85), 0 0 6px rgba(245,158,11,0.7) !important;
            background-color: rgba(245,158,11,0.28) !important;
            position: relative !important;
            z-index: 20 !important;
          }
          .lotus-shoe-start::after {
            content: '1';
            position: absolute;
            top: -7px;
            right: -7px;
            background: #F59E0B;
            color: #111;
            font-size: 10px;
            font-weight: 700;
            line-height: 1;
            padding: 1px 3px;
            border-radius: 3px;
            z-index: 21;
          }
        `;
        (document.head || document.documentElement).appendChild(style);
      }

      const sel = '.road-container .road-h.odd, .road-container .road-h.even, .road-container .road-h:not(.odd-head):not(.even-head), .bead-plate .cell';
      const nodes = [];
      for (const part of sel.split(',')) {
        const p = part.trim();
        if (!p) continue;
        document.querySelectorAll(p).forEach(el => nodes.push(el));
      }
      document.querySelectorAll('.lotus-shoe-start').forEach(el => el.classList.remove('lotus-shoe-start'));
      let marked = 0;
      nodes.forEach(el => {
        const t = (el.textContent || '').replace(/\D/g, '');
        if (!t) return;
        const n = parseInt(t, 10);
        if (!roundMark.has(n)) return;
        el.classList.add('lotus-shoe-start');
        marked++;
      });
      window.__lotusApplyShoeMarks = applyLotusShoeMarksFromWant;
      return marked;
    }

    function lotusNoticeText(el) {
      const titleEl = el.querySelector('.el-notification__title, .el-message-box__title, .el-message__title');
      const bodyEl = el.querySelector('.el-notification__content, .el-message-box__message, .el-message__content');
      const title = titleEl ? (titleEl.textContent || '').replace(/\s+/g, ' ').trim() : '';
      const body = bodyEl ? (bodyEl.textContent || '').replace(/\s+/g, ' ').trim() : '';
      if (title && body) return title + '\n' + body;
      if (body) return body;
      if (title) return title;
      return (el.textContent || '').replace(/\s+/g, ' ').trim();
    }

    function lotusNoticeVisible(el) {
      if (!el) return false;
      const st = getComputedStyle(el);
      if (st.display === 'none' || st.visibility === 'hidden') return false;
      const r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    }

    function scanSiteNotices() {
      const nodes = document.querySelectorAll('.el-notification, .el-message, .el-message-box');
      nodes.forEach(el => {
        try {
          if (!el || el.getAttribute('data-lotus-notice-logged') === '1') return;
          const wrap = el.closest('.el-message-box__wrapper') || el.parentElement;
          if (!lotusNoticeVisible(el) && !lotusNoticeVisible(wrap)) return;
          const text = lotusNoticeText(el);
          if (!text) return;
          el.setAttribute('data-lotus-notice-logged', '1');
          post({ type: 'SITE_NOTICE', message: text });
        } catch (_) {}
      });
    }

    function startSiteNoticeWatch() {
      if (window.__lotusNoticeWatchStarted) return;
      window.__lotusNoticeWatchStarted = true;
      scanSiteNotices();
      setInterval(scanSiteNotices, 400);
      try {
        const obs = new MutationObserver(() => scanSiteNotices());
        obs.observe(document.documentElement, { childList: true, subtree: true });
      } catch (_) {}
    }

    function startWatch() {
      if (window.__lotusWatchStarted) return;
      window.__lotusWatchStarted = true;
      window.__lotusApplyShoeMarks = applyLotusShoeMarksFromWant;
      post({ type: 'FrameReady', url: location.href });
      let lastOpenFp = '';
      let lastHiddenFace = false;
      let lastSnapKey = '';
      let lastShoeStatusKey = '';

      const tick = () => {
        try {
          const st = readState();
          const key = [
            st.roundId, st.timerSeconds, st.openPresent, st.openFingerprint,
            st.hiddenSlotPresent, st.hiddenIsFaceSvg, st.resultRound,
            st.resultOpenToken, st.resultHiddenToken, st.resultVoid ? '1' : '0'
          ].join('|');
          if (key !== lastSnapKey) {
            lastSnapKey = key;
            post(st);
          }

          // Shoe-start outline — keep re-applying inside game doc (Vue-safe)
          try {
            const marked = applyLotusShoeMarksFromWant();
            const want = window.__lotusShoeWantRounds;
            const wantKey = Array.isArray(want) ? want.join(',') : '';
            const statusKey = wantKey + '|' + marked;
            if (wantKey && statusKey !== lastShoeStatusKey) {
              lastShoeStatusKey = statusKey;
              const nodeCount = document.querySelectorAll(
                '.road-container .road-h.odd, .road-container .road-h.even, .road-container .road-h').length;
              post({
                type: 'SHOE_MARK_STATUS',
                marked: marked,
                nodes: nodeCount,
                want: want,
                href: location.href
              });
            }
          } catch (_) {}

          if (st.openPresent && st.openFingerprint && st.openFingerprint !== lastOpenFp) {
            lastOpenFp = st.openFingerprint;
            post({
              type: 'OPEN_CARD',
              svgData: st.openFingerprint,
              url: location.href,
              roundId: st.roundId,
              timerSeconds: st.timerSeconds,
              resultRound: st.resultRound,
              resultOpenToken: st.resultOpenToken,
              resultHiddenToken: st.resultHiddenToken,
              resultText: st.resultText
            });
          }
          if (!st.openPresent) lastOpenFp = '';

          if (st.hiddenSlotPresent && st.hiddenIsFaceSvg && !lastHiddenFace) {
            lastHiddenFace = true;
            post({
              type: 'HIDDEN_CARD',
              isFace: true,
              isBack: !!st.hiddenIsBack,
              url: location.href,
              roundId: st.roundId,
              timerSeconds: st.timerSeconds,
              resultRound: st.resultRound,
              resultOpenToken: st.resultOpenToken,
              resultHiddenToken: st.resultHiddenToken,
              resultText: st.resultText
            });
          }
          if (!st.hiddenIsFaceSvg) lastHiddenFace = false;
        } catch (err) {
          post({
            type: 'SCRIPT_ERROR',
            message: String(err && err.message ? err.message : err),
            url: location.href
          });
        }
      };

      tick();
      setInterval(tick, 500);

      try {
        const obs = new MutationObserver(() => tick());
        obs.observe(document.documentElement, { childList: true, subtree: true, attributes: true });
      } catch (_) {}
    }

    startSiteNoticeWatch();

    if (isGameDoc()) {
      startWatch();
    } else {
      const boot = new MutationObserver(() => {
        if (isGameDoc()) {
          boot.disconnect();
          startWatch();
        }
      });
      try {
        boot.observe(document.documentElement, { childList: true, subtree: true });
      } catch (_) {}
      // Late SPA routes
      setTimeout(() => { if (isGameDoc()) startWatch(); }, 2000);
    }
  } catch (err) {
    try {
      if (window.chrome && chrome.webview)
        chrome.webview.postMessage({
          type: 'SCRIPT_ERROR',
          message: String(err && err.message ? err.message : err),
          url: String(location.href || '')
        });
    } catch (_) {}
  }
})();
""";
}
