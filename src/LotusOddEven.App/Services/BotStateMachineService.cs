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

    public BotStateMachineService(WebViewAutomationService web)
    {
        _web = web;
    }

    public BotState CurrentState { get; private set; } = BotState.Standby;

    public event Action<BotState, string>? Log;
    public event Action<BotState>? StateChanged;
    public event Action? CompletedOrStopped;

    public bool IsRunning => _cts is { IsCancellationRequested: false } && _loop is { IsCompleted: false };

    /// <summary>
    /// Starts Running: crop #game_iframe and enter the monitor loop.
    /// Caller must already be on the Lotus Odd/Even page.
    /// </summary>
    public void Start()
    {
        if (IsRunning)
            return;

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

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await _web.EnsureCoreAsync();

            SetState(BotState.Running, "자동 시작 — 게임 화면 크롭");

            var cropped = await _web.CropGameViewAsync(
                SiteSelectors.GameCropRoot,
                SiteSelectors.GameCropShell,
                SiteSelectors.GameCropShellFallback);

            if (cropped)
                Emit(BotState.Running, $"크롭 완료: {SiteSelectors.GameCropRoot} (중첩 체인)");
            else
                Emit(BotState.Running,
                    $"크롭 실패 — #game_iframe / mainFrame / lotus.livevd.com 체인을 확인하세요.");

            // Monitor / bet loop placeholder — card & timer parsing connects next.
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
                Emit(BotState.Standby, $"레이아웃 복구 실패: {ex.Message}");
            }

            SetState(BotState.Standby, "Standby");
            CompletedOrStopped?.Invoke();
        }
    }

    private void SetState(BotState state, string message)
    {
        CurrentState = state;
        StateChanged?.Invoke(state);
        Emit(state, message);
    }

    private void Emit(BotState state, string message) =>
        Log?.Invoke(state, message);
}
