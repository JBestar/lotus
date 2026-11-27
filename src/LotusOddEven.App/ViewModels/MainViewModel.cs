using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LotusOddEven.App.Config;
using LotusOddEven.App.Models;
using LotusOddEven.App.Services;
using LotusOddEven.App.Views;
using LotusOddEven.Core.Models;
using LotusOddEven.Core.Services;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly BettingEngine _engine = new();
    private readonly WebViewBridgeService _bridge;
    private readonly WebViewAutomationService _automation;
    private readonly LiveGameService _live = new();
    private readonly CardMapService _cardMap = new();
    private readonly ShuffleDetectorService _shuffle = new();
    private readonly BotStateMachineService _stateMachine;
    private readonly AlgorithmCatalogService _catalog = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Random _rng = new();
    private readonly List<AlgorithmProfile> _allProfiles;
    private readonly List<int> _shoeStartBeadIndices = new();

    private int? _lastHandledRoundId;
    private string? _lastOpenToken;
    private string? _pendingOpenFingerprint;
    private bool _awaitingHidden;
    private bool _engineRoundOpened;
    private int _simRoundId = 1000;
    private DateTime _sessionStarted = DateTime.Now;
    private int _beadCount;
    private WebView2? _webView;
    private DateTime _timerSyncedAt = DateTime.MinValue;
    private int _timerSyncedSeconds;
    private int _openMissingPolls;
    private DateTime _lastOpenMissingLog = DateTime.MinValue;

    public MainViewModel(WebViewBridgeService bridge, WebViewAutomationService automation)
    {
        _bridge = bridge;
        _automation = automation;
        _stateMachine = new BotStateMachineService(automation);
        _stateMachine.Log += OnStateMachineLog;
        _stateMachine.StateChanged += OnStateMachineStateChanged;
        _stateMachine.CompletedOrStopped += OnStateMachineStopped;

        _allProfiles = _catalog.LoadOrCreateDefaults();

        AlgorithmOptions = new ObservableCollection<BettingAlgorithmKind>(
            Enum.GetValues<BettingAlgorithmKind>());
        ProfileOptions = new ObservableCollection<AlgorithmProfile>();
        MartinSteps = new ObservableCollection<MartingaleStep>();
        ResultDots = new ObservableCollection<ResultDotItem>();
        Logs = new ObservableCollection<LogEntry>();
        SiteDomains = new ObservableCollection<string>
        {
            "sho-005.com",
            "mn102.com",
            "lotuscasino.com",
            "lotus-game.com",
            "localhost"
        };

        SelectedAlgorithm = BettingAlgorithmKind.Martingale;
        RefreshProfileOptions();
        SelectedProfile = ProfileOptions.FirstOrDefault(p => p.Name == "표준") ?? ProfileOptions.FirstOrDefault();
        LoadStepsFromSelectedProfile();

        SiteDomain = "sho-005.com";
        AddressUrl = WebViewAutomationService.NormalizeUrl(SiteDomain);

        // Always-on features (UI checkboxes locked on)
        IsStreakSettingEnabled = true;
        IsStepFinishEnabled = true;

        ApplySettingsToEngine();
        RefreshStatusFromEngine();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _elapsedTimer.Tick += (_, _) =>
        {
            var span = DateTime.Now - _sessionStarted;
            ElapsedText = span.ToString(@"hh\:mm\:ss");
            RefreshRemainingTimeDisplay();
        };
        _elapsedTimer.Start();

        AddLog("프로그램 준비 완료. 수동 로그인 → 미니게임 → 로터스홀짝 진입 후 [시작]을 누르세요.");
        AddLog($"카드맵 {_cardMap.Count}장 로드 ({_cardMap.FilePath}). 시뮬레이션: Ctrl+Shift+S");
    }

    public ObservableCollection<BettingAlgorithmKind> AlgorithmOptions { get; }
    public ObservableCollection<AlgorithmProfile> ProfileOptions { get; }
    public ObservableCollection<MartingaleStep> MartinSteps { get; }
    public ObservableCollection<ResultDotItem> ResultDots { get; }
    public ObservableCollection<LogEntry> Logs { get; }
    public ObservableCollection<string> SiteDomains { get; }

    [ObservableProperty] private string _appTitle = "LOTUS 홀짝 매니저 v1.3.5";
    [ObservableProperty] private string _elapsedText = "00:00:00";
    [ObservableProperty] private string _addressUrl = "https://www.google.com";

    [ObservableProperty] private string _siteDomain = "lotuscasino.com";
    [ObservableProperty] private string _siteUserId = "";
    [ObservableProperty] private string _sitePassword = "";
    [ObservableProperty] private bool _isUiLocked;

    [ObservableProperty] private bool _isBotRunning;
    [ObservableProperty] private bool _isPaused;

    [ObservableProperty] private bool _isUnderOverEnabled = true;
    [ObservableProperty] private bool _isRedBlackEnabled = true;
    [ObservableProperty] private bool _isStreakSettingEnabled = true;
    [ObservableProperty] private int _targetStreakCount = 5;
    [ObservableProperty] private bool _isStepFinishEnabled = true;
    [ObservableProperty] private int _stepFinishRound = 8;

    [ObservableProperty] private BettingAlgorithmKind _selectedAlgorithm;
    [ObservableProperty] private AlgorithmProfile? _selectedProfile;

    [ObservableProperty] private int _currentRoundId;
    [ObservableProperty] private int _currentShoeRound = 1;
    [ObservableProperty] private int _remainingSeconds = 60;
    [ObservableProperty] private string _remainingTimeText = "01:00";
    [ObservableProperty] private int _currentStep = 1;
    [ObservableProperty] private string _phaseText = "대기";
    [ObservableProperty] private string _activeSideText = "-";
    [ObservableProperty] private string _nextBetText = "-";
    [ObservableProperty] private string _currentStepText = "1단계";
    [ObservableProperty] private string _currentShoeText = "1판";

    [ObservableProperty] private decimal _balance = 1_000_000;
    [ObservableProperty] private decimal _profit;
    [ObservableProperty] private decimal _targetProfit = 100_000;
    [ObservableProperty] private decimal _stopLoss = 100_000;
    [ObservableProperty] private decimal _totalWagered;

    public void AttachWebView(WebView2 webView)
    {
        _webView = webView;
        _bridge.Attach(webView);
        _automation.Attach(webView);
        _live.Attach(webView);
        _live.LogMessage += (level, message) => AddLog(message, level);
        // Register DocumentCreated watch script as soon as CoreWebView2 is ready (before Navigate)
        _automation.CoreReady += async () =>
        {
            try { await _live.EnsureReadyAsync(); }
            catch (Exception ex) { AddLog($"라이브 감시 등록 실패: {ex.Message}", "WARN"); }
        };
    }

    /// <summary>Ensure push-watch script is registered (call before first Navigate).</summary>
    public Task EnsureLiveWatchAsync() => _live.EnsureReadyAsync();

    partial void OnSiteDomainChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            AddressUrl = WebViewAutomationService.NormalizeUrl(value);
    }

    partial void OnSelectedAlgorithmChanged(BettingAlgorithmKind value)
    {
        RefreshProfileOptions();
        SelectedProfile = ProfileOptions.FirstOrDefault(p => p.Name == "표준")
                          ?? ProfileOptions.FirstOrDefault();
    }

    partial void OnSelectedProfileChanged(AlgorithmProfile? value)
    {
        LoadStepsFromSelectedProfile();
        ApplySettingsToEngine();
    }

    [RelayCommand]
    private async Task NavigateAsync()
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(SiteDomain) ? AddressUrl : SiteDomain;
            AddressUrl = WebViewAutomationService.NormalizeUrl(url);
            await _automation.NavigateAsync(AddressUrl);
            AddLog($"사이트 이동: {AddressUrl}");
        }
        catch (Exception ex)
        {
            AddLog($"이동 실패: {ex.Message}");
        }
    }

    [RelayCommand]
    private void RefreshPage()
    {
        _bridge.Reload();
        AddLog("새로고침");
    }

    [RelayCommand]
    private void ResetShoe()
    {
        _engine.ResetShoeToRoundOne();
        _shoeStartBeadIndices.Add(_beadCount); // next bead will be shoe start; mark current index for next settle
        _shuffle.ResetShoeGate();
        RefreshStatusFromEngine();
        AddLog("수동 슈 리셋 → 다음 결과가 1판으로 표시됩니다.");
        _ = RefreshShoeOverlayAsync();
    }

    /// <summary>Show Start when idle or paused.</summary>
    public bool IsStartVisible => !IsBotRunning || IsPaused;

    /// <summary>Show Pause only while actively running.</summary>
    public bool IsPauseVisible => IsBotRunning && !IsPaused;

    partial void OnIsBotRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStartVisible));
        OnPropertyChanged(nameof(IsPauseVisible));
        StopBotCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStartVisible));
        OnPropertyChanged(nameof(IsPauseVisible));
    }

    [RelayCommand]
    private async Task StartBotAsync()
    {
        // Paused → resume
        if (IsBotRunning && IsPaused)
        {
            IsPaused = false;
            AddLog("재개");
            return;
        }

        if (_stateMachine.IsRunning)
            return;

        IsPaused = false;
        IsBotRunning = true;
        ApplySettingsToEngine();
        PhaseText = BotState.Running.ToString();
        AddLog("자동 시작 — 보유금 동기화 + 게임 화면 크롭");

        try
        {
            await SyncBalanceFromPageAsync();
        }
        catch (Exception ex)
        {
            AddLog($"보유금액 동기화 실패: {ex.Message}");
        }

        try
        {
            await _live.EnsureReadyAsync();
        }
        catch (Exception ex)
        {
            AddLog($"라이브 서비스 초기화 실패: {ex.Message}");
        }

        _shuffle.ResetShoeGate();
        _openMissingPolls = 0;
        _lastOpenMissingLog = DateTime.MinValue;
        _stateMachine.Start();
        _pollTimer.Start();
        if (!_live.HasRecentGamePush(TimeSpan.FromSeconds(15)))
            AddLog("게임 프레임 WebMessage 대기 중 — 로터스홀짝 진입 후 새로고침하면 감시 스크립트가 주입됩니다.", "WARN");
        AddLog("인게임 폴링 시작 (푸시 스냅샷 + UO/RB 자동 베팅)");
    }

    [RelayCommand]
    private void PauseBot()
    {
        if (!IsBotRunning || IsPaused)
            return;
        IsPaused = true;
        AddLog("일시정지");
    }

    [RelayCommand(CanExecute = nameof(CanStopBot))]
    private void StopBot()
    {
        _stateMachine.Stop();
        IsBotRunning = false;
        IsPaused = false;
        _pollTimer.Stop();
        PhaseText = BotState.Standby.ToString();
        AddLog("정지");
    }

    /// <summary>
    /// Reads cart balance (#temp_cart strong.mb_point) into Balance.
    /// </summary>
    private async Task SyncBalanceFromPageAsync()
    {
        await _automation.EnsureCoreAsync();

        var raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmount);
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmountFallback);
            if (!string.IsNullOrWhiteSpace(raw))
                AddLog($"카트 보유금 없음 → 헤더 mb_point 사용: '{raw}'");
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            AddLog("보유금 요소를 찾지 못했습니다. 로터스홀짝 페이지인지 확인하세요.");
            return;
        }

        if (!TryParseMoney(raw, out var amount))
        {
            AddLog($"보유금 파싱 실패: '{raw}'");
            return;
        }

        Balance = amount;
        AddLog($"보유금액 동기화: {Balance:N0} (원문: '{raw}')");
    }

    private static bool TryParseMoney(string raw, out decimal amount)
    {
        amount = 0;
        // keep digits and separators, drop currency text
        var cleaned = Regex.Replace(raw, @"[^\d.,]", "");
        cleaned = cleaned.Replace(",", "");
        if (string.IsNullOrWhiteSpace(cleaned))
            return false;
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
    }

    private bool CanStopBot() => IsBotRunning;

    private void OnStateMachineLog(BotState state, string message)
    {
        var entry = new LogEntry
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Level = state.ToString(),
            Message = message
        };
        Application.Current?.Dispatcher.Invoke(() =>
        {
            Logs.Insert(0, entry);
            while (Logs.Count > 300)
                Logs.RemoveAt(Logs.Count - 1);
        });
    }

    private void OnStateMachineStateChanged(BotState state)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            PhaseText = state.ToString();
        });
    }

    private void OnStateMachineStopped()
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            IsBotRunning = false;
            IsPaused = false;
            _pollTimer.Stop();
            PhaseText = BotState.Standby.ToString();
            AddLog("상태머신 종료 → Standby");
        });
    }

    [RelayCommand]
    private void ApplyMoneyLimits()
    {
        AddLog($"수익종료/손실종료 적용: 수익종료 {TargetProfit:N0} / 손실종료 {StopLoss:N0}");
    }

    [RelayCommand]
    private void ApplyBalance()
    {
        AddLog($"보유금액 기준 설정: {Balance:N0}");
    }

    [RelayCommand]
    private void ToggleLock()
    {
        IsUiLocked = !IsUiLocked;
        AddLog(IsUiLocked ? "UI 잠금" : "UI 잠금 해제");
    }

    [RelayCommand]
    private void ChangePassword()
    {
        AddLog("비밀번호 변경 기능은 추후 연동 예정입니다.");
        MessageBox.Show("비밀번호 변경 기능은 추후 연동 예정입니다.", AppTitle,
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    [RelayCommand]
    private void MinimizeWindow()
    {
        if (Application.Current.MainWindow is { } w)
            w.WindowState = WindowState.Minimized;
    }

    [RelayCommand]
    private void ToggleMaximizeWindow()
    {
        if (Application.Current.MainWindow is not { } w)
            return;
        w.WindowState = w.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    [RelayCommand]
    private void CloseWindow()
    {
        Application.Current.MainWindow?.Close();
    }

    [RelayCommand]
    private void EditAlgorithm()
    {
        var source = SelectedProfile ?? new AlgorithmProfile
        {
            Name = "표준",
            Algorithm = SelectedAlgorithm,
            Amounts = MartinSteps.Select(s => s.Amount).ToList()
        };

        var vm = new EditAlgorithmViewModel(SelectedAlgorithm, CloneProfile(source));
        var dlg = new EditAlgorithmWindow(vm)
        {
            Owner = Application.Current.MainWindow
        };

        if (dlg.ShowDialog() != true)
            return;

        var saved = vm.ToProfile();
        UpsertProfile(saved);
        _catalog.Save(_allProfiles);
        RefreshProfileOptions();
        SelectedProfile = ProfileOptions.FirstOrDefault(p =>
            p.Algorithm == saved.Algorithm && p.Name == saved.Name);
        AddLog($"알고리듬 프로필 저장: {SelectedAlgorithm} / {saved.Name}");
    }

    [RelayCommand]
    private void SimulateRound()
    {
        ApplySettingsToEngine();
        AddLog("시뮬레이션 1회 실행 (Ctrl+Shift+S)");

        CardModel open;
        CardModel hidden;

        if (_engine.Phase == EnginePhase.Active && _engine.ActiveSide is not null)
        {
            open = RandomCard();
            hidden = CardMatching(_engine.ActiveSide.Value, win: _rng.NextDouble() > 0.45);
        }
        else
        {
            var axis = IsUnderOverEnabled ? BetAxis.UnderOver : BetAxis.RedBlack;
            var streakSide = _rng.NextDouble() > 0.5
                ? (axis == BetAxis.UnderOver ? BetSide.Over : BetSide.Red)
                : (axis == BetAxis.UnderOver ? BetSide.Under : BetSide.Black);

            SeedSimulatedStreak(axis, streakSide, Math.Max(1, TargetStreakCount) - 1);
            open = CardMatching(streakSide, win: true);
            var betSide = streakSide.Opposite();
            hidden = CardMatching(betSide, win: _rng.NextDouble() > 0.4);
        }

        var shoeBefore = _engine.CurrentShoeRound;
        var isShoeStart = _engine.CurrentShoeRound == 1;
        var (decision, settle) = _engine.PlayRound(++_simRoundId, open, hidden);

        CurrentRoundId = _simRoundId;
        RemainingSeconds = 35;

        if (decision.Place)
        {
            NextBetText = decision.Side?.ToString() ?? "-";
            AddLog($"[시뮬] 베팅: {decision.Reason} / {decision.Side} {decision.Amount:N0}");
            TotalWagered += decision.Amount;
        }
        else
        {
            AddLog($"[시뮬] 스킵: {decision.Reason}");
        }

        AddLog($"[시뮬] 정산: {settle.Message}");
        ApplySettleToBalance(settle);
        RecordStepStats(settle);
        AppendResultDotFromLastHistory(isShoeStart);
        RefreshStatusFromEngine();
        UpdateMartinStepStatuses();
        _ = RefreshShoeOverlayAsync();

        if (shoeBefore >= 12 && _rng.NextDouble() > 0.5)
        {
            _engine.OnShuffleDetected();
            AddLog("[시뮬] 셔플 감지 → 1판");
            RefreshStatusFromEngine();
        }

    }

    private async Task PollOnceAsync()
    {
        if (!IsBotRunning || IsPaused)
            return;

        try
        {
            if (TargetProfit > 0 && Profit >= TargetProfit)
            {
                AddLog($"목표수익 도달 ({Profit:N0}). 자동 정지.");
                StopBot();
                return;
            }

            if (StopLoss > 0 && Profit <= -StopLoss)
            {
                AddLog($"손절 도달 ({Profit:N0}). 자동 정지.");
                StopBot();
                return;
            }

            ApplySettingsToEngine();
            var snap = await _live.PollAsync();
            if (snap is null)
                return;

            if (snap.OpenPresent)
            {
                _openMissingPolls = 0;
            }
            else if (!_awaitingHidden)
            {
                _openMissingPolls++;
                // Throttle: after ~4s without open DOM, then every ~8s
                if (_openMissingPolls >= 5
                    && (DateTime.Now - _lastOpenMissingLog).TotalSeconds >= 8)
                {
                    _lastOpenMissingLog = DateTime.Now;
                    var age = snap.UpdatedAtUtc == default
                        ? "never"
                        : $"{(DateTime.UtcNow - snap.UpdatedAtUtc).TotalSeconds:0}s";
                    AddLog(
                        $"오픈카드 DOM 없음 (source={snap.Source ?? "?"}, frameReady={snap.FrameReady}, url={snap.FrameUrl ?? "-"}, pushAge={age})",
                        snap.FrameReady ? "INFO" : "WARN");
                }
            }

            // UI 남은시간 = iframe 게임 카운트다운 (부모 #countdown 베팅시계와 분리)
            if (snap.TimerSeconds is int sec)
                SyncRemainingTimer(sec);

            if (snap.RoundId is int rid)
                CurrentRoundId = rid;

            // --- Shuffle (ROI magenta) ---
            if (_webView is not null && snap.TimerSeconds is int tSec)
            {
                var (confirmed, sample) = await _shuffle.TryDetectAsync(
                    _webView, _engine.CurrentShoeRound, tSec);
                if (confirmed)
                {
                    _engine.OnShuffleDetected();
                    _shuffle.NotifyShuffleHandled();
                    AddLog($"셔플 감지 → 1판 ({sample.Message})");
                    RefreshStatusFromEngine();
                }
            }

            // --- Auto-learn: map pending open SVG fingerprint ← Game Result open cardface ---
            TryAutoLearnFromGameResult(snap);

            // --- Settle when Game Result updates after hidden reveal ---
            if (_awaitingHidden
                && snap.ResultRound is int resultRound
                && (_lastHandledRoundId is null || resultRound == _lastHandledRoundId)
                && !string.IsNullOrWhiteSpace(snap.ResultHiddenToken)
                && !string.IsNullOrWhiteSpace(snap.ResultOpenToken))
            {
                if (!TryParseCard(snap.ResultHiddenToken!, out var hidden) ||
                    !TryParseCard(snap.ResultOpenToken!, out var resultOpen))
                {
                    AddLog($"결과 카드 파싱 실패: open='{snap.ResultOpenToken}' hidden='{snap.ResultHiddenToken}'");
                }
                else
                {
                    // Ensure learn happened even if open token arrived in the same tick as hidden
                    TryAutoLearnFromGameResult(snap);

                    var pendingIsStart = _engine.CurrentShoeRound == 1;
                    SettleResult settle;
                    if (_engineRoundOpened)
                    {
                        settle = _engine.SettleHidden(hidden, shuffleAfter: false);
                    }
                    else
                    {
                        // Missed BeginRound (미등록 관망) → 결과로 히스토리만 채움
                        var played = _engine.PlayRound(resultRound, resultOpen, hidden, autoConfirm: false);
                        settle = played.Settle;
                    }

                    _awaitingHidden = false;
                    _engineRoundOpened = false;
                    _pendingOpenFingerprint = null;
                    AddLog($"정산: {settle.Message} (결과 {snap.ResultText})");
                    ApplySettleToBalance(settle);
                    RecordStepStats(settle);
                    AppendResultDotFromLastHistory(pendingIsStart);
                    RefreshStatusFromEngine();
                    UpdateMartinStepStatuses();
                    await SyncBalanceFromPageAsync();
                    await RefreshShoeOverlayAsync();
                }
            }

            // --- BeginRound + place bet while open SVG visible, hidden slot empty ---
            if (!_awaitingHidden
                && snap.OpenPresent
                && !snap.HiddenSlotPresent
                && !snap.BettingLocked
                && snap.TimerSeconds is >= 5 and <= 55
                && !string.IsNullOrWhiteSpace(snap.OpenFingerprint))
            {
                var fp = snap.OpenFingerprint!;
                var roundKey = snap.RoundId ?? CurrentRoundId;

                if (_lastHandledRoundId == roundKey && _lastOpenToken == fp)
                    return;

                if (!_cardMap.TryResolve(fp, out var openCard))
                {
                    // No manual dialog — wait for this round's Game Result to teach the map
                    _lastHandledRoundId = roundKey;
                    _lastOpenToken = fp;
                    _pendingOpenFingerprint = fp;
                    _awaitingHidden = true;
                    _engineRoundOpened = false;
                    AddLog($"오픈카드: 미등록 — Game Result 자동학습 대기 (회차 {roundKey}, 맵 {_cardMap.Count}장)");
                    return;
                }

                AddLog($"오픈카드: {FormatOpenCardKo(openCard)}");

                var decision = _engine.BeginRound(roundKey, openCard);
                _lastHandledRoundId = roundKey;
                _lastOpenToken = fp;
                _pendingOpenFingerprint = fp;
                _awaitingHidden = true;
                _engineRoundOpened = true;

                if (decision.Place && decision.Side is not null)
                {
                    NextBetText = decision.Side.Value.ToString();
                    var ok = await _live.PlaceBetAsync(decision.Side.Value, decision.Amount);
                    if (ok)
                    {
                        _engine.ConfirmBetPlaced();
                        TotalWagered += decision.Amount;
                        AddLog($"자동 베팅: {decision.Reason} / {decision.Side} {decision.Amount:N0}");
                    }
                    else
                    {
                        AddLog($"베팅 클릭 실패 — 관망 처리 ({decision.Side} {decision.Amount:N0})");
                    }
                }
                else
                {
                    NextBetText = "-";
                    AddLog($"관망: {decision.Reason}");
                }

                RefreshStatusFromEngine();
                UpdateMartinStepStatuses();
            }
        }
        catch (Exception ex)
        {
            AddLog($"폴링 오류: {ex.Message}");
        }
    }

    /// <summary>
    /// Registers pending open-card SVG fingerprint from Game Result .opencard-col .cardface.
    /// Same fingerprint will resolve on the next shoe appearance — no manual learn UI.
    /// </summary>
    private void TryAutoLearnFromGameResult(LiveGameSnapshot snap)
    {
        if (string.IsNullOrWhiteSpace(_pendingOpenFingerprint))
            return;
        if (_cardMap.TryResolve(_pendingOpenFingerprint, out _))
            return;
        if (string.IsNullOrWhiteSpace(snap.ResultOpenToken))
            return;
        if (!TryParseCard(snap.ResultOpenToken!, out var resultOpen))
            return;

        // Only learn from the result row that matches the pending round (avoid previous-round face)
        if (snap.ResultRound is int resultRound
            && _lastHandledRoundId is int pendingRound
            && resultRound != pendingRound)
            return;

        // If resultRound is missing, require both open+hidden tokens so the row is finalized
        if (snap.ResultRound is null
            && (string.IsNullOrWhiteSpace(snap.ResultHiddenToken) || !TryParseCard(snap.ResultHiddenToken!, out _)))
            return;

        _cardMap.Register(_pendingOpenFingerprint, resultOpen.Rank, resultOpen.Suit);
        AddLog($"카드맵 자동학습: {FormatOpenCardKo(resultOpen)} → 맵 {_cardMap.Count}장");
    }

    private async Task RefreshShoeOverlayAsync()
    {
        try
        {
            await _bridge.ApplyShoeStartOverlaysAsync(_shoeStartBeadIndices);
        }
        catch
        {
            // Site DOM may not be ready / selector mismatch — ignore quietly.
        }
    }

    private void RefreshProfileOptions()
    {
        ProfileOptions.Clear();
        foreach (var p in _allProfiles.Where(p => p.Algorithm == SelectedAlgorithm)
                     .OrderBy(p => p.Name == "표준" ? 0 : 1)
                     .ThenBy(p => p.Name))
            ProfileOptions.Add(p);
    }

    private void LoadStepsFromSelectedProfile()
    {
        MartinSteps.Clear();
        var amounts = SelectedProfile?.Amounts;
        if (amounts is null || amounts.Count == 0)
            amounts = [1000, 2000, 4000, 8000, 16000, 32000, 64000, 128000];

        for (var i = 0; i < amounts.Count; i++)
            MartinSteps.Add(new MartingaleStep(i + 1, amounts[i]));
    }

    private void UpsertProfile(AlgorithmProfile saved)
    {
        var existing = _allProfiles.FirstOrDefault(p =>
            p.Algorithm == saved.Algorithm &&
            string.Equals(p.Name, saved.Name, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            _allProfiles.Add(saved);
            return;
        }

        existing.Amounts = saved.Amounts;
        existing.IsBuiltIn = saved.Name == "표준";
    }

    private static AlgorithmProfile CloneProfile(AlgorithmProfile source) => new()
    {
        Name = source.Name,
        Algorithm = source.Algorithm,
        IsBuiltIn = source.IsBuiltIn,
        Amounts = source.Amounts.ToList()
    };

    private void ApplySettingsToEngine()
    {
        // Locked features remain always enabled.
        IsStreakSettingEnabled = true;
        IsStepFinishEnabled = true;

        var settings = new BettingSettings
        {
            IsUnderOverEnabled = IsUnderOverEnabled,
            IsRedBlackEnabled = IsRedBlackEnabled,
            TargetStreakCount = Math.Max(1, TargetStreakCount),
            IsStepFinishEnabled = true,
            StepFinishRound = StepFinishRound,
            MartinAmounts = MartinSteps.OrderBy(s => s.Step).Select(s => s.Amount).ToList()
        };
        _engine.UpdateSettings(settings);
    }

    private void RefreshStatusFromEngine()
    {
        CurrentShoeRound = _engine.CurrentShoeRound;
        CurrentStep = _engine.CurrentStep;
        CurrentShoeText = $"{CurrentShoeRound}판";
        CurrentStepText = $"{CurrentStep}단계";
        PhaseText = _engine.Phase == EnginePhase.Active ? "진행중" : "대기";
        ActiveSideText = _engine.ActiveSide?.ToString() ?? "-";
        if (_engine.ActiveSide is not null)
            NextBetText = _engine.ActiveSide.Value.ToString();
    }

    private void UpdateMartinStepStatuses()
    {
        foreach (var step in MartinSteps)
        {
            if (_engine.Phase == EnginePhase.Active && step.Step == _engine.CurrentStep)
                step.Status = "진행";
            else if (step.Step < _engine.CurrentStep && _engine.Phase == EnginePhase.Active)
                step.Status = "완료";
            else
                step.Status = "대기";
        }
    }

    private void RecordStepStats(SettleResult settle)
    {
        if (settle.Outcome == BetOutcome.Skip || settle.StepBefore < 1)
            return;

        var row = MartinSteps.FirstOrDefault(s => s.Step == settle.StepBefore);
        if (row is null)
            return;

        row.PlayCount++;
        if (!settle.Won)
            row.LossRecord++;
    }

    private void AppendResultDotFromLastHistory(bool isShoeStart)
    {
        var last = _engine.History.LastOrDefault();
        if (last is null)
            return;

        if (isShoeStart)
            _shoeStartBeadIndices.Add(_beadCount);

        _beadCount++;

        Application.Current.Dispatcher.Invoke(() =>
        {
            var item = ResultDotItem.FromRound(last);
            item.IsShoeStart = isShoeStart;
            ResultDots.Add(item);
            while (ResultDots.Count > 80)
                ResultDots.RemoveAt(0);
        });
    }

    private void ApplySettleToBalance(SettleResult settle)
    {
        if (settle.Outcome == BetOutcome.Skip)
            return;

        if (settle.Won)
        {
            Balance += settle.Amount;
            Profit += settle.Amount;
        }
        else
        {
            Balance -= settle.Amount;
            Profit -= settle.Amount;
        }
    }

    private void SeedSimulatedStreak(BetAxis axis, BetSide side, int priorCardCount)
    {
        _ = axis;
        _engine.ClearHistory();
        var need = priorCardCount - (priorCardCount % 2);
        var rounds = new List<RoundResult>();
        var id = 1;
        for (var i = 0; i < need; i += 2)
        {
            rounds.Add(new RoundResult
            {
                RoundId = id++,
                OpenCard = CardMatching(side, true),
                HiddenCard = CardMatching(side, true),
                ShoeRound = Math.Max(1, _engine.CurrentShoeRound),
                IsShoeStart = false
            });
        }

        _engine.SeedHistory(rounds);
    }

    private CardModel RandomCard() =>
        new(_rng.Next(1, 11), (Suit)_rng.Next(0, 4));

    private CardModel CardMatching(BetSide side, bool win)
    {
        var target = win ? side : side.Opposite();
        return target switch
        {
            BetSide.Under => new CardModel(_rng.Next(1, 6), RandomSuit()),
            BetSide.Over => new CardModel(_rng.Next(6, 11), RandomSuit()),
            BetSide.Black => new CardModel(_rng.Next(1, 11), _rng.NextDouble() > 0.5 ? Suit.Spade : Suit.Club),
            BetSide.Red => new CardModel(_rng.Next(1, 11), _rng.NextDouble() > 0.5 ? Suit.Diamond : Suit.Heart),
            _ => RandomCard()
        };
    }

    private Suit RandomSuit() => (Suit)_rng.Next(0, 4);

    private static bool TryParseCard(string token, out CardModel card)
    {
        try
        {
            card = CardModel.Parse(token);
            return true;
        }
        catch
        {
            card = null!;
            return false;
        }
    }

    private static string FormatOpenCardKo(CardModel card)
    {
        var suit = card.Suit switch
        {
            Suit.Spade => "스페이드",
            Suit.Club => "클로버",
            Suit.Diamond => "다이아",
            Suit.Heart => "하트",
            _ => card.Suit.ToString()
        };
        return $"{suit} {card.Rank}";
    }

    /// <summary>
    /// Anchor UI countdown to the last DOM sample so it stays in sync between polls.
    /// </summary>
    private void SyncRemainingTimer(int secondsFromDom)
    {
        _timerSyncedSeconds = Math.Max(0, secondsFromDom);
        _timerSyncedAt = DateTime.UtcNow;
        RemainingSeconds = _timerSyncedSeconds;
        RefreshRemainingTimeDisplay();
    }

    private void RefreshRemainingTimeDisplay()
    {
        var live = RemainingSeconds;
        if (_timerSyncedAt != DateTime.MinValue)
        {
            var elapsed = (DateTime.UtcNow - _timerSyncedAt).TotalSeconds;
            live = Math.Max(0, (int)Math.Floor(_timerSyncedSeconds - elapsed));
            RemainingSeconds = live;
        }

        RemainingTimeText = TimeSpan.FromSeconds(live).ToString(@"mm\:ss");
    }

    private void AddLog(string message, string level = "INFO")
    {
        var entry = new LogEntry
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Level = level,
            Message = message
        };
        Application.Current?.Dispatcher.Invoke(() =>
        {
            Logs.Insert(0, entry);
            while (Logs.Count > 300)
                Logs.RemoveAt(Logs.Count - 1);
        });
    }

    partial void OnIsUnderOverEnabledChanged(bool value) => ApplySettingsToEngine();
    partial void OnIsRedBlackEnabledChanged(bool value) => ApplySettingsToEngine();
    partial void OnTargetStreakCountChanged(int value) => ApplySettingsToEngine();
    partial void OnStepFinishRoundChanged(int value) => ApplySettingsToEngine();
}
