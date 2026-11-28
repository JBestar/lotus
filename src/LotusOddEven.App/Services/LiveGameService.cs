using System.Text.Json;
using LotusOddEven.Core.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.Services;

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
        HandleWebMessage(e.WebMessageAsJson);

    private void OnFrameWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e) =>
        HandleWebMessage(e.WebMessageAsJson);

    private void HandleWebMessage(string? json)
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
        EmitLog("INFO", $"[다이얼로그/{kind}] {message}");

        if (!kind.Equals("alert", StringComparison.OrdinalIgnoreCase))
            return;

        var success = message.Contains("베팅이 정상적으로 되었습니다", StringComparison.Ordinal);
        if (success)
            EmitLog("INFO", "베팅 성공 확인 (alert)");
        else
            EmitLog("WARN", $"베팅 실패/경고 alert: {message}");

        var tcs = _betDialogTcs;
        tcs?.TrySetResult(success);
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

    public async Task<bool> PlaceBetAsync(BetSide side, int amount)
    {
        await EnsureReadyAsync();
        var zone = side is BetSide.Under or BetSide.Over ? "02" : "01";
        var which = side switch
        {
            BetSide.Under or BetSide.Red => "left",
            BetSide.Over or BetSide.Black => "right",
            _ => "left"
        };

        // 1) Select market side (UO / RB) on parent page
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

        // 2) Amount + submit + wait for alert hook
        return await ExecuteBetAsync(amount);
    }

    /// <summary>
    /// Sets #price, dispatches input/change, waits briefly, clicks #btnBett,
    /// then waits for hooked alert ("베팅이 정상적으로 되었습니다" = success).
    /// Betting cart is on the parent page (not inside the game iframe).
    /// </summary>
    public async Task<bool> ExecuteBetAsync(int amount, TimeSpan? alertTimeout = null)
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

    private async Task MergeParentFlagsAsync(LiveGameSnapshot snap)
    {
        try
        {
            var raw = await _webView!.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const lock = document.querySelector('.betting_lock');
                  const locked = !!(lock && getComputedStyle(lock).display !== 'none');
                  const cd = document.querySelector('#countdown');
                  const round = document.querySelector('#round');
                  let parentSec = null;
                  if (cd) {
                    const t = (cd.textContent || '').trim();
                    const m = t.match(/(\d+):(\d+)/);
                    if (m) parentSec = parseInt(m[1],10)*60 + parseInt(m[2],10);
                  }
                  let parentRound = null;
                  if (round) {
                    const n = (round.textContent || '').replace(/\D/g,'');
                    if (n) parentRound = parseInt(n,10);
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
        if (/lotus\.livevd\.com/i.test(href) || /\/oe(\/|$|\?)/i.test(href) || /livevd/i.test(href))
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

      const row = document.querySelector('table.table-standings tbody tr, .table-standings tbody tr');
      if (row) {
        const rh = row.querySelector('.round-col h6') || row.querySelector('.round-col');
        const ro = row.querySelector('.opencard-col .cardface');
        const rhc = row.querySelector('.hiddencard-col .cardface');
        const rr = row.querySelector('.result-col');
        const rn = rh ? (rh.textContent || '').replace(/\D/g, '') : '';
        if (rn) resultRound = parseInt(rn, 10);
        resultOpenToken = parseCardface(ro);
        resultHiddenToken = parseCardface(rhc);
        resultText = rr ? (rr.textContent || '').trim() : null;
      }

      return {
        type: 'GAME_SNAP',
        roundId, timerSeconds, openPresent, openFingerprint,
        hiddenSlotPresent, hiddenIsFaceSvg, hiddenIsBack,
        resultRound, resultOpenToken, resultHiddenToken, resultText,
        url: location.href
      };
    }

    function startWatch() {
      if (window.__lotusWatchStarted) return;
      window.__lotusWatchStarted = true;
      post({ type: 'FrameReady', url: location.href });
      let lastOpenFp = '';
      let lastHiddenFace = false;
      let lastSnapKey = '';

      const tick = () => {
        try {
          const st = readState();
          const key = [
            st.roundId, st.timerSeconds, st.openPresent, st.openFingerprint,
            st.hiddenSlotPresent, st.hiddenIsFaceSvg, st.resultRound,
            st.resultOpenToken, st.resultHiddenToken
          ].join('|');
          if (key !== lastSnapKey) {
            lastSnapKey = key;
            post(st);
          }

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
