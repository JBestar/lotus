using LotusOddEven.App.Config;
using LotusOddEven.App.Models;

namespace LotusOddEven.App.Services;

/// <summary>
/// Bot state machine: Standby (manual entry) → Running (crop + monitor loop).
/// Auto-login / menu navigation are intentionally not used.
/// </summary>
public sealed class BotStateMachineService
{
    private readonly WebViewAutomationService _web;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private SiteCropKind _cropKind;
    private double _cssW;
    private double _cssH;

    public BotStateMachineService(WebViewAutomationService web)
    {
        _web = web;
    }

    public BotState CurrentState { get; private set; } = BotState.Standby;

    public event Action<BotState, string>? Log;
    public event Action<BotState>? StateChanged;
    public event Action? CompletedOrStopped;

    /// <summary>Raised with letterbox crop diagnostics (file log on MainViewModel).</summary>
    public event Action<string>? CropDiagnostics;

    public bool IsRunning => _cts is { IsCancellationRequested: false } && _loop is { IsCompleted: false };

    /// <summary>
    /// Starts Running: crop game view and enter the monitor loop.
    /// Caller must already be on the Lotus Odd/Even page.
    /// </summary>
    public void Start(SiteCropKind cropKind, double viewportCssWidth = 0, double viewportCssHeight = 0)
    {
        if (IsRunning)
            return;

        _cropKind = cropKind;
        _cssW = viewportCssWidth;
        _cssH = viewportCssHeight;

        // WebView2 COM calls must stay on the UI thread — do not use Task.Run.
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = RunAsync(ct);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private void SetState(BotState state, string message)
    {
        CurrentState = state;
        try { StateChanged?.Invoke(state); } catch { /* ignore */ }
        Emit(state, message);
    }

    private void Emit(BotState state, string message)
    {
        try { Log?.Invoke(state, message); }
        catch { /* ignore */ }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await _web.EnsureCoreAsync();

            SetState(BotState.Running, "자동 시작 — 게임 화면 크롭");

            if (_cropKind == SiteCropKind.Mn102Letterbox)
            {
                var (ok, diag) = await _web.CropMn102LetterboxAsync(_cssW, _cssH);
                try { CropDiagnostics?.Invoke(diag); } catch { /* ignore */ }
                if (ok)
                    Emit(BotState.Running, "크롭 완료: mn102 letterbox (1200x674 중앙)");
                else
                    Emit(BotState.Running, "크롭 실패 — mn102 stream_frm letterbox");
            }
            else if (_cropKind == SiteCropKind.Sho001Letterbox)
            {
                var (ok, diag) = await _web.CropSho001LetterboxAsync(_cssW, _cssH);
                try { CropDiagnostics?.Invoke(diag); } catch { /* ignore */ }
                if (ok)
                    Emit(BotState.Running, "크롭 완료: sho Vue letterbox (1024x558 중앙)");
                else
                    Emit(BotState.Running, "크롭 실패 — .mini-game-frame / iframe 체인을 확인하세요.");
            }
            else
            {
                var cropped = await _web.CropGameViewAsync(
                    SiteSelectors.GameCropRoot,
                    SiteSelectors.GameCropShell,
                    SiteSelectors.GameCropShellFallback);

                if (cropped)
                    Emit(BotState.Running, $"크롭 완료: {SiteSelectors.GameCropRoot} (중첩 체인)");
                else
                    Emit(BotState.Running,
                        $"크롭 실패 — #game_iframe / mainFrame 체인을 확인하세요.");
            }

            while (!ct.IsCancellationRequested)
                await Task.Delay(500, ct);
        }
        catch (OperationCanceledException)
        {
            Emit(CurrentState, "사용자 정지 요청으로 루프 종료");
        }
        catch (Exception ex)
        {
            Emit(CurrentState, $"상태머신 오류: {ex.Message}");
        }
        finally
        {
            try
            {
                await _web.RestoreGameViewAsync();
                Emit(BotState.Standby, "화면 레이아웃 원상 복구");
            }
            catch (Exception ex)
            {
                Emit(BotState.Standby, $"화면 복구 실패: {ex.Message}");
            }

            CurrentState = BotState.Standby;
            try { StateChanged?.Invoke(BotState.Standby); } catch { /* ignore */ }
            try { CompletedOrStopped?.Invoke(); } catch { /* ignore */ }
        }
    }
}
