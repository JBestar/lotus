using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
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
    private readonly SessionSettingsStore _sessionSettings = new();
    private bool _loadingSession;
    private bool _suppressBalanceInput;
    /// <summary>User-typed virtual bankroll. Settlement must not overwrite the saved value.</summary>
    private decimal? _enteredVirtualBalance;
    /// <summary>Decimal odds locked when a virtual bet is placed. 2.00 if unread.</summary>
    private decimal _pendingVirtualOdds = 2m;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Random _rng = new();
    private readonly List<AlgorithmProfile> _allProfiles;
    private readonly List<int> _shoeStartBeadIndices = new();

    private int? _lastHandledRoundId;
    private string? _lastOpenToken;
    private string? _pendingOpenFingerprint;
    private bool _awaitingHidden;
    private DateTime? _awaitingHiddenSinceUtc;
    private bool _engineRoundOpened;
    private int _simRoundId = 1000;
    private DateTime _sessionStarted = DateTime.Now;
    private int _beadCount;
    private WebView2? _webView;
    private DateTime _timerSyncedAt = DateTime.MinValue;
    private int _timerSyncedSeconds;
    private int _openMissingPolls;
    private DateTime _lastOpenMissingLog = DateTime.MinValue;
    // private DateTime _lastRoiDebugLog = DateTime.MinValue; // ROI 캡처 로그 삭제
    private bool _awaitingFirstShuffle = true;
    private int? _prevParentBettingSeconds;
    private string? _sessionLogPath;
    private readonly object _sessionLogGate = new();
    /// <summary>After manual 셔플확인, auto-wrap to 1판 once shoe exceeds this board (11판 셔플로 간주).</summary>
    private const int MaxShoeRoundsBeforeSoftReset = 11;
    // --- 셔플교정/자동확정 게이트 (수동 셔플확인으로 대체 — 비활성 유지) ---
    /// <summary>Board number used to learn / arm the confirm gate (연속 2회 @11판).</summary>
    private const int ShuffleConfirmLearnRound = 11;
    /// <summary>After gate is ready, only detections at this board or higher become 확정.</summary>
    private const int ShuffleConfirmMinRound = 11;
    private bool _shuffleConfirmGateReady;
    private int _shuffleDetectStreakAt11;
    /// <summary>After a shuffle detect, temporarily enable 「셔플 샷 보관」 to arm the confirm gate.</summary>
    private bool _offerConfirmShuffleShot;
    private bool _markNextRoundAsShoeStart;
    private const int AwaitingHiddenTimeoutSeconds = 60;
    private const int BalanceWatchIntervalSeconds = 2;
    private const int BalanceWatchTimeoutSeconds = 45;
    private int? _pendingSettleRoundId;
    private CardModel? _pendingSettleHidden;
    private CardModel? _pendingSettleOpen;
    private bool _pendingSettleEngineOpened;
    private decimal? _lastPageBalance;
    private decimal? _pageBalanceWatchFrom;
    private DateTime? _balanceWatchUntilUtc;
    private DateTime _lastQuietBalancePollUtc = DateTime.MinValue;
    private int? _lastShuffleUiRoundId;
    private readonly List<int> _shoeStartRoundIds = new();
    private readonly HashSet<int> _shoeStartRoundsMarked = new();
    /// <summary>Rising-edge detect for 「적특」 void rows (avoid sticky void aborting next round).</summary>
    private bool _prevResultVoid;

    public MainViewModel(WebViewBridgeService bridge, WebViewAutomationService automation)
    {
        _loadingSession = true;
        _bridge = bridge;
        _automation = automation;
        _stateMachine = new BotStateMachineService(automation);
        _stateMachine.Log += OnStateMachineLog;
        _stateMachine.StateChanged += OnStateMachineStateChanged;
        _stateMachine.CompletedOrStopped += OnStateMachineStopped;
        _stateMachine.CropDiagnostics += OnMn102CropDiagnostics;

        _allProfiles = _catalog.LoadOrCreateDefaults();

        AlgorithmOptions = new ObservableCollection<BettingAlgorithmKind>(
            Enum.GetValues<BettingAlgorithmKind>());
        ProfileOptions = new ObservableCollection<AlgorithmProfile>();
        MartinSteps = new ObservableCollection<MartingaleStep>();
        ResultDots = new ObservableCollection<ResultDotItem>();
        Logs = new ObservableCollection<LogEntry>();
        SiteDomains = new ObservableCollection<string>
        {
            "sho-001.com",
            "sho-005.com",
            "mn102.com"
        };

        SelectedAlgorithm = BettingAlgorithmKind.Martingale;
        RefreshProfileOptions();
        SelectedProfile = ProfileOptions.FirstOrDefault(p => p.Name == "표준") ?? ProfileOptions.FirstOrDefault();
        LoadStepsFromSelectedProfile();

        SiteDomain = "sho-001.com";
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

        LoadSessionSettings();
        AddLog("프로그램 준비 완료. 수동 로그인 → 미니게임 → 로터스홀짝 진입 후 [시작]을 누르세요.", "시스템");
        AddLog($"카드맵 {_cardMap.Count}장 로드", "시스템");
        // 셔플교정 UI 비활성 — 수동 [셔플확인]으로 다음판→1 확정
        // AddLog(_shuffle.IsFullyCalibrated
        //     ? "셔플 교정 로드됨 (보통/셔플/톱뷰)"
        //     : _shuffle.IsCalibrated
        //         ? "셔플 교정 부분 로드 — 톱뷰 보관을 추가하면 오탐을 줄입니다"
        //         : "셔플 교정 필요: 보통(슈)/셔플(빈판)/톱뷰", "교정");
        AddLog("셔플은 [셔플확인] 버튼으로 확정합니다. 확정 후 11판마다 자동으로 1판 순환합니다.", "시스템");
        AddLog($"세션 로그 경로: {ResolveProjectLogsDirectory()}", "디버그", showInUi: false);
        // RefreshCalibButtonTexts();
    }

    public ObservableCollection<BettingAlgorithmKind> AlgorithmOptions { get; }
    public ObservableCollection<AlgorithmProfile> ProfileOptions { get; }
    public ObservableCollection<MartingaleStep> MartinSteps { get; }
    public ObservableCollection<ResultDotItem> ResultDots { get; }
    public ObservableCollection<LogEntry> Logs { get; }
    public ObservableCollection<string> SiteDomains { get; }

    [ObservableProperty] private string _appTitle = $"LOTUS 홀짝 매니저 v{FormatFourPartVersion()}";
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
    [ObservableProperty] private bool _isVirtualBetting;

    [ObservableProperty] private BettingAlgorithmKind _selectedAlgorithm;
    [ObservableProperty] private AlgorithmProfile? _selectedProfile;

    [ObservableProperty] private int _currentRoundId;
    [ObservableProperty] private int _currentShoeRound = 1;
    [ObservableProperty] private int _remainingSeconds = 60;
    [ObservableProperty] private string _remainingTimeText = "01:00";
    [ObservableProperty] private string _purchaseRemainingTimeText = "--:--";

    private bool _isShuffleCalibrating;
    private bool _isRoiSelecting;
    private const string ShuffleCalibPassword = "1235";

    /// <summary>Password-gated shuffle ROI calibration mode (default off). 셔플교정 UI 비활성.</summary>
    public bool IsShuffleCalibrating
    {
        get => _isShuffleCalibrating;
        set
        {
            // 셔플교정 체크박스 비활성 — 수동 셔플확인 플로우만 사용
            // 원본:
            // if (value == _isShuffleCalibrating) return;
            // if (value && !TryUnlockShuffleCalibration()) { OnPropertyChanged(...); return; }
            // ApplyShuffleCalibrating(value);
            if (value)
            {
                // Force checkbox to stay unchecked if somehow bound again
                OnPropertyChanged(nameof(IsShuffleCalibrating));
                return;
            }

            if (!_isShuffleCalibrating)
                return;
            ApplyShuffleCalibrating(false);
        }
    }

    /// <summary>WebView overlay visible for drag-selecting shoe ROI.</summary>
    public bool IsRoiSelecting
    {
        get => _isRoiSelecting;
        set
        {
            if (!SetProperty(ref _isRoiSelecting, value))
                return;
            OnPropertyChanged(nameof(ShowRoiOutline));
            NotifyShuffleCalibCommands();
        }
    }

    public bool HasShuffleRoi => _shuffle.HasUserRoi;
    public bool ShowRoiOutline => _isShuffleCalibrating && !_isRoiSelecting && _shuffle.HasUserRoi;
    public double ShuffleRoiX0 => _shuffle.RoiX0;
    public double ShuffleRoiY0 => _shuffle.RoiY0;
    public double ShuffleRoiX1 => _shuffle.RoiX1;
    public double ShuffleRoiY1 => _shuffle.RoiY1;

    public string RoiCalibButtonText => _shuffle.HasUserRoi ? "영역 갱신" : "영역 보관";
    public string NormalShotButtonText => _shuffle.HasNormalSample ? "보통 샷 갱신" : "보통 샷 보관";
    public string TopShotButtonText => _shuffle.HasTopSample ? "톱뷰 샷 갱신" : "톱뷰 샷 보관";
    public string ShuffleShotButtonText => _shuffle.HasShuffleSample ? "셔플 샷 갱신" : "셔플 샷 보관";

    private void RefreshCalibButtonTexts()
    {
        OnPropertyChanged(nameof(RoiCalibButtonText));
        OnPropertyChanged(nameof(NormalShotButtonText));
        OnPropertyChanged(nameof(TopShotButtonText));
        OnPropertyChanged(nameof(ShuffleShotButtonText));
        OnPropertyChanged(nameof(HasShuffleRoi));
    }

    private void NotifyShuffleCalibCommands()
    {
        BeginRoiSelectionCommand.NotifyCanExecuteChanged();
        SaveNormalShuffleSampleCommand.NotifyCanExecuteChanged();
        SaveShuffleSampleCommand.NotifyCanExecuteChanged();
        SaveTopViewSampleCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty] private int _currentStep = 1;
    [ObservableProperty] private string _phaseText = "대기";
    [ObservableProperty] private string _activeSideText = "-";
    [ObservableProperty] private string _nextBetText = "-";
    [ObservableProperty] private string _currentStepText = "-단계";
    [ObservableProperty] private string _currentShoeText = "-판";

    /// <summary>null until first Start sync (or manual 설정). Kept after Stop. Virtual ledger while 가상베팅 is on.</summary>
    [ObservableProperty] private decimal? _balance;
    /// <summary>Text in the 보유금액 box. Editable only while 가상베팅 is on and the bot is stopped.</summary>
    [ObservableProperty] private string _balanceInput = "";
    /// <summary>Site wallet. Never mixed into the virtual ledger.</summary>
    public decimal? RealBalance { get; private set; }
    private decimal? _realBalanceBaseline;
    /// <summary>CurrentBalance − start-sync baseline. null until first sync.</summary>
    [ObservableProperty] private decimal? _profit;
    [ObservableProperty] private decimal _targetProfit = 100_000;
    [ObservableProperty] private decimal _stopLoss = 100_000;
    [ObservableProperty] private decimal _totalWagered;

    /// <summary>보유금액 captured on Start sync; Profit = Balance − this.</summary>
    private decimal? _balanceBaseline;

    /// <summary>Session baseline for the ledger currently shown (virtual or real).</summary>
    public decimal? GetBalanceBaseline() => _balanceBaseline;

    /// <summary>Site-balance baseline. Kept apart from the virtual ledger.</summary>
    public decimal? GetRealBaseline() => IsVirtualBetting ? _realBalanceBaseline : _balanceBaseline;

    public bool IsBalanceReadOnly => !IsVirtualBetting || IsBotRunning;

    public void AttachWebView(WebView2 webView)
    {
        _webView = webView;
        _bridge.Attach(webView);
        _automation.Attach(webView);
        _live.Attach(webView);
        _live.LogMessage += OnLiveServiceLog;
        // Register DocumentCreated watch script as soon as CoreWebView2 is ready (before Navigate)
        _automation.CoreReady += async () =>
        {
            try { await _live.EnsureReadyAsync(); }
            catch (Exception ex) { AddLog($"라이브 감시 등록 실패: {ex.Message}", "경고"); }
        };
    }

    /// <summary>Ensure push-watch script is registered (call before first Navigate).</summary>
    public Task EnsureLiveWatchAsync() => _live.EnsureReadyAsync();

    private bool TryUnlockShuffleCalibration(string? guidance = null)
    {
        bool? ok = false;
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var dlg = new PasswordPromptWindow(guidance)
            {
                Owner = Application.Current.MainWindow
            };
            ok = dlg.ShowDialog() == true
                 && string.Equals(dlg.EnteredPassword, ShuffleCalibPassword, StringComparison.Ordinal);
            if (dlg.DialogResult == true && ok != true)
                MessageBox.Show(Application.Current.MainWindow,
                    "암호가 올바르지 않습니다.",
                    "셔플교정",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
        });
        return ok == true;
    }

    private void ApplyShuffleCalibrating(bool value)
    {
        if (!SetProperty(ref _isShuffleCalibrating, value))
        {
            OnPropertyChanged(nameof(IsShuffleCalibrating));
            return;
        }

        if (value)
        {
            IsRoiSelecting = false;
            AddLog("셔플교정 ON — [영역]/[보통 샷]/[톱뷰 샷]/[셔플 샷]으로 보관/갱신하세요.", "교정");
        }
        else
        {
            IsRoiSelecting = false;
            AddLog("셔플교정 OFF (보관된 샘플 유지)", "교정");
            AddLog(
                $"교정 상태 영역={_shuffle.HasUserRoi}, 보통={_shuffle.HasNormalSample}, " +
                $"톱뷰={_shuffle.HasTopSample}, 셔플={_shuffle.HasShuffleSample}",
                "디버그", showInUi: false);
        }

        OnPropertyChanged(nameof(IsShuffleCalibrating));
        OnPropertyChanged(nameof(ShowRoiOutline));
        RefreshCalibButtonTexts();
        NotifyShuffleCalibCommands();
    }

    // 셔플교정 샘플/영역 커맨드 비활성 (UI 주석 처리)
    private bool CanSaveNormalOrTopSample() => false;
        // _isShuffleCalibrating && !_isRoiSelecting && _shuffle.HasUserRoi && _webView is not null;

    private bool CanSaveShuffleCalibSample() => false;
        // CanSaveNormalOrTopSample()
        // || (_offerConfirmShuffleShot && !_isRoiSelecting && _shuffle.HasUserRoi && _webView is not null);

    private bool CanBeginRoiSelection() => false;
        // _isShuffleCalibrating && !_isRoiSelecting;

    [RelayCommand(CanExecute = nameof(CanBeginRoiSelection))]
    private void BeginRoiSelection()
    {
        IsRoiSelecting = true;
        AddLog("영역 선택 — 카드더미(슈) 자리를 드래그한 뒤 ROI 확정하세요.", "교정");
    }

    /// <summary>Called from MainWindow after user drags and confirms ROI.</summary>
    public void ConfirmShuffleRoi(double x0, double y0, double x1, double y1)
    {
        var (ok, msg) = _shuffle.SetUserRoi(x0, y0, x1, y1);
        if (!ok)
        {
            AddLog($"영역 보관 실패: {msg}", "경고");
            return;
        }

        IsRoiSelecting = false;
        RefreshCalibButtonTexts();
        OnPropertyChanged(nameof(ShowRoiOutline));
        OnPropertyChanged(nameof(ShuffleRoiX0));
        OnPropertyChanged(nameof(ShuffleRoiY0));
        OnPropertyChanged(nameof(ShuffleRoiX1));
        OnPropertyChanged(nameof(ShuffleRoiY1));
        NotifyShuffleCalibCommands();
        AddLog("영역 보관/갱신 완료", "교정");
        AddLog($"영역 ROI — {msg}", "디버그", showInUi: false);
    }

    /// <summary>Cancel ROI overlay without leaving calibration mode.</summary>
    public void CancelShuffleRoiSelection()
    {
        IsRoiSelecting = false;
        OnPropertyChanged(nameof(ShowRoiOutline));
        NotifyShuffleCalibCommands();
        AddLog("영역 선택 취소", "교정");
    }

    [RelayCommand(CanExecute = nameof(CanSaveNormalOrTopSample))]
    private async Task SaveNormalShuffleSampleAsync()
    {
        if (_webView is null)
        {
            AddLog("WebView가 없습니다.", "경고");
            return;
        }

        try
        {
            var sample = await _shuffle.SampleRoiAsync(_webView);
            var (ok, msg) = _shuffle.TrySaveNormalSample(sample);
            if (!ok)
            {
                AddLog($"보통 샷 보관 실패: {msg}", "경고");
                return;
            }

            RefreshCalibButtonTexts();
            AddLog("보통 샷 보관/갱신 완료", "교정");
            AddLog($"보통 샷 — {msg}", "디버그", showInUi: false);
            LogCalibrationProgress();
        }
        catch (Exception ex)
        {
            AddLog($"보통 샷 보관 오류: {ex.Message}", "경고");
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveShuffleCalibSample))]
    private async Task SaveShuffleSampleAsync()
    {
        if (_webView is null)
        {
            AddLog("WebView가 없습니다.", "경고");
            return;
        }

        var armGateFromOffer = _offerConfirmShuffleShot;
        try
        {
            var sample = await _shuffle.SampleRoiAsync(_webView);
            var (ok, msg) = _shuffle.TrySaveShuffleSample(sample);
            if (!ok)
            {
                AddLog($"셔플 샷 보관 실패: {msg}", "경고");
                return;
            }

            RefreshCalibButtonTexts();
            AddLog("셔플 샷 보관/갱신 완료", "교정");
            AddLog($"셔플 샷 — {msg}", "디버그", showInUi: false);
            LogCalibrationProgress();

            if (armGateFromOffer)
                ArmShuffleConfirmGate("셔플 샷 보관");

            SetOfferConfirmShuffleShot(false);
        }
        catch (Exception ex)
        {
            AddLog($"셔플 샷 보관 오류: {ex.Message}", "경고");
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveNormalOrTopSample))]
    private async Task SaveTopViewSampleAsync()
    {
        if (_webView is null)
        {
            AddLog("WebView가 없습니다.", "경고");
            return;
        }

        try
        {
            var sample = await _shuffle.SampleRoiAsync(_webView);
            var (ok, msg) = _shuffle.TrySaveTopSample(sample);
            if (!ok)
            {
                AddLog($"톱뷰 샷 보관 실패: {msg}", "경고");
                return;
            }

            RefreshCalibButtonTexts();
            AddLog("톱뷰 샷 보관/갱신 완료", "교정");
            AddLog($"톱뷰 샷 — {msg}", "디버그", showInUi: false);
            LogCalibrationProgress();
        }
        catch (Exception ex)
        {
            AddLog($"톱뷰 샷 보관 오류: {ex.Message}", "경고");
        }
    }

    private void LogCalibrationProgress()
    {
        if (_shuffle.IsFullyCalibrated)
        {
            AddLog("셔플 교정 샘플 준비됨 — 체크 해제로 교정 모드를 종료하세요.", "교정");
            return;
        }

        AddLog(
            $"교정 진행 중 — 영역={_shuffle.HasUserRoi}, 보통={_shuffle.HasNormalSample}, " +
            $"셔플={_shuffle.HasShuffleSample}, 톱뷰={_shuffle.HasTopSample}",
            "디버그", showInUi: false);
    }

    partial void OnSiteDomainChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        AddressUrl = WebViewAutomationService.NormalizeUrl(value);
        // 콤보 선택 시 WebView 이동 (시작 전·WebView 연결 후만)
        if (_webView is not null && !IsBotRunning)
            _ = NavigateAsync();
        SaveSessionSettings();
    }

    partial void OnSelectedAlgorithmChanged(BettingAlgorithmKind value)
    {
        RefreshProfileOptions();
        if (_loadingSession)
            return;
        SelectedProfile = ProfileOptions.FirstOrDefault(p => p.Name == "표준")
                          ?? ProfileOptions.FirstOrDefault();
        SaveSessionSettings();
    }

    partial void OnSelectedProfileChanged(AlgorithmProfile? value)
    {
        LoadStepsFromSelectedProfile();
        ApplySettingsToEngine();
        SaveSessionSettings();
    }

    [RelayCommand]
    private async Task NavigateAsync()
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(SiteDomain) ? AddressUrl : SiteDomain;
            AddressUrl = WebViewAutomationService.NormalizeUrl(url);
            await _automation.NavigateAsync(AddressUrl);
            AddLog($"사이트 이동: {AddressUrl}", "시스템");
        }
        catch (Exception ex)
        {
            AddLog($"이동 실패: {ex.Message}", "경고");
        }
    }

    [RelayCommand]
    private void RefreshPage()
    {
        _bridge.Reload();
        AddLog("새로고침", "시스템");
    }

    [RelayCommand]
    private void ResetShoe()
    {
        _engine.ResetShoeToRoundOne();
        _shoeStartBeadIndices.Add(_beadCount); // next bead will be shoe start; mark current index for next settle
        _shuffle.ResetShoeGate();
        RefreshStatusFromEngine();
        AddLog("수동 슈 리셋 → 다음 결과가 1판으로 표시됩니다.", "셔플 감지");
        _ = RefreshShoeOverlayAsync();
    }

    /// <summary>
    /// 유저 수동 셔플확인 — 확인 팝업 후 이번 회차를 1판으로 초기화하고 로드맵에 테두리를 그린다.
    /// 이후 11판마다 자동 1판 순환.
    /// </summary>
    [RelayCommand]
    private void ConfirmShuffleManual()
    {
        var confirmed = false;
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var result = MessageBox.Show(
                Application.Current.MainWindow,
                "셔플을 확인하시겠습니까?\n이번 회차를 1판으로 초기화합니다.",
                "셔플확인",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            confirmed = result == MessageBoxResult.Yes;
        });
        if (!confirmed)
            return;

        var roundLabel = CurrentRoundId > 0 ? $"{CurrentRoundId}회차" : "회차 ?";
        var wasAwaiting = _awaitingFirstShuffle;
        _awaitingFirstShuffle = false;
        _engine.ResetCurrentRoundAsShoeStart();

        var markRound = _engine.PendingRoundId is int pendingId && pendingId > 0
            ? pendingId
            : CurrentRoundId;
        if (markRound > 0)
        {
            _markNextRoundAsShoeStart = false;
            if (!_shoeStartRoundIds.Contains(markRound))
                _shoeStartRoundIds.Add(markRound);
            _shoeStartRoundsMarked.Remove(markRound);
            _ = WaitAndMarkShoeStartAsync(markRound);
        }
        else
        {
            _markNextRoundAsShoeStart = true;
        }

        AddLog(
            wasAwaiting
                ? $"셔플확정 (첫) · {roundLabel} · 이번 회차 1판"
                : $"셔플확정 · {roundLabel} · 이번 회차 1판",
            "셔플확정");
        RefreshStatusFromEngine();
    }

    /// <summary>Show Start when idle or paused.</summary>
    public bool IsStartVisible => !IsBotRunning || IsPaused;

    /// <summary>Show Pause only while actively running.</summary>
    public bool IsPauseVisible => IsBotRunning && !IsPaused;

    /// <summary>Domain combo enabled only while bot is stopped.</summary>
    public bool IsSiteDomainEnabled => !IsBotRunning;

    private bool IsMn102Site => SiteSelectors.DomainLooksLikeMn102(SiteDomain)
        || SiteSelectors.DomainLooksLikeMn102(AddressUrl);

    /// <summary>sho-001 / sho-005 Vue mini-game sites.</summary>
    private bool IsVueShoSite => SiteSelectors.DomainLooksLikeVueSho(SiteDomain)
        || SiteSelectors.DomainLooksLikeVueSho(AddressUrl);

    /// <summary>Resolved at [시작]: Vue sho domain or live DOM (.mini-game-frame).</summary>
    private bool _vueShoActive;

    private DateTime _lastMn102ShoeOverlayRefresh = DateTime.MinValue;
    private DateTime _lastMn102CropMaintain = DateTime.MinValue;
    private DateTime _lastSho001CropMaintain = DateTime.MinValue;
    private string? _lastMn102CropDiagKey;

    partial void OnIsBotRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStartVisible));
        OnPropertyChanged(nameof(IsPauseVisible));
        OnPropertyChanged(nameof(IsSiteDomainEnabled));
        OnPropertyChanged(nameof(IsBalanceReadOnly));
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
            AddLog("재개", "운영");
            return;
        }

        if (_stateMachine.IsRunning)
            return;

        if (IsVirtualBetting && (Balance is null || string.IsNullOrWhiteSpace(BalanceInput)))
        {
            MessageBox.Show(
                Application.Current?.MainWindow,
                "보유금액을 입력하고 다시 시작하세요.",
                AppTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // 셔플교정 필수 체크 비활성 — 수동 [셔플확인]으로 첫 슈 시작
        // if (!_shuffle.IsCalibrated)
        // {
        //     const string guidance =
        //         "셔플 교정 자료(보통 샷·셔플 샷)가 없어 셔플을 판정할 수 없습니다.\n\n" +
        //         "암호 입력 후 교정 모드에서 [영역]/[보통 샷]/[셔플 샷]을 보관해 주세요.\n" +
        //         "(톱뷰 샷은 오탐 감소에 권장됩니다.)";
        //     if (!TryUnlockShuffleCalibration(guidance))
        //     {
        //         AddLog("셔플교정 자료 없음 — 시작 취소", "경고");
        //         return;
        //     }
        //
        //     ApplyShuffleCalibrating(true);
        // }

        BeginSessionLog();
        IsPaused = false;
        IsBotRunning = true;
        ApplySettingsToEngine();
        PhaseText = BotState.Running.ToString();
        _awaitingFirstShuffle = true;
        _prevParentBettingSeconds = null;
        _prevResultVoid = false;
        ClearRoundAwaitState();
        ClearPendingSettleFields();
        StopBalanceWatch();
        if (_engine.HasUnsettledPending)
            _engine.AbortPendingRound();
        _lastShuffleUiRoundId = null;
        _markNextRoundAsShoeStart = false;
        ResetShuffleConfirmGate("시작");
        _shoeStartRoundIds.Clear();
        _shoeStartRoundsMarked.Clear();
        CurrentShoeText = "-판";
        CurrentStepText = "-단계";
        CurrentStep = 0;
        CurrentShoeRound = 0;
        PurchaseRemainingTimeText = "--:--";
        AddLog("자동 시작", "운영");
        AddLog($"세션 로그: {_sessionLogPath ?? "(생성 실패)"}", "디버그", showInUi: false);
        AddLog("첫 [셔플확인] 전까지 자동베팅 보류", "운영");

        if (IsVirtualBetting)
        {
            _balanceBaseline = Balance;
            Profit = 0;
            TotalWagered = 0;
            AddLog($"가상베팅 시작 — 보유 {Balance:N0}", "운영");
        }

        try
        {
            await SyncBalanceFromPageAsync(setAsSessionBaseline: !IsVirtualBetting);
        }
        catch (Exception ex)
        {
            AddLog($"보유금액 동기화 실패: {ex.Message}", "경고");
        }

        try
        {
            await _live.EnsureReadyAsync();
        }
        catch (Exception ex)
        {
            AddLog($"라이브 서비스 초기화 실패: {ex.Message}", "경고");
        }

        _shuffle.ResetShoeGate();
        _openMissingPolls = 0;
        _lastOpenMissingLog = DateTime.MinValue;
        _lastMn102CropDiagKey = null;
        var (cssW, cssH) = _automation.GetViewportCssSize();
        _vueShoActive = false;
        SiteCropKind cropKind;
        if (IsMn102Site)
        {
            cropKind = SiteCropKind.Mn102Letterbox;
            AddLog($"mn102 크롭 시작 wpf={cssW:0}x{cssH:0}", "디버그", showInUi: false);
        }
        else
        {
            var vueShoDom = false;
            try { vueShoDom = await _automation.HasSho001LayoutAsync(); }
            catch { /* page may not be ready */ }
            _vueShoActive = IsVueShoSite || vueShoDom;
            if (_vueShoActive)
            {
                cropKind = SiteCropKind.Sho001Letterbox;
                AddLog($"sho Vue 크롭 시작 wpf={cssW:0}x{cssH:0}", "디버그", showInUi: false);
            }
            else
            {
                cropKind = SiteCropKind.Sho005Nested;
            }
        }
        _stateMachine.Start(cropKind, cssW, cssH);
        _pollTimer.Start();
        if (!_live.HasRecentGamePush(TimeSpan.FromSeconds(15)))
            AddLog("게임 프레임 대기 중 — 로터스홀짝 진입 후 새로고침하세요.", "경고");
        AddLog("인게임 폴링 시작", "디버그", showInUi: false);
    }

    [RelayCommand]
    private void PauseBot()
    {
        if (!IsBotRunning || IsPaused)
            return;
        IsPaused = true;
        AddLog("일시정지", "운영");
    }

    [RelayCommand(CanExecute = nameof(CanStopBot))]
    private void StopBot()
    {
        _stateMachine.Stop();
        IsBotRunning = false;
        IsPaused = false;
        _pollTimer.Stop();
        ClearRoundAwaitState();
        ClearPendingSettleFields();
        StopBalanceWatch();
        if (_engine.HasUnsettledPending)
            _engine.AbortPendingRound();
        ResetShuffleConfirmGate("정지");
        if (IsMn102Site)
            _live.SetShoeWantRounds(Array.Empty<int>());
        _vueShoActive = false;
        PhaseText = BotState.Standby.ToString();
        AddLog("정지", "운영");
    }

    /// <summary>
    /// Clears open→settle latch so a stuck round cannot block all future open-card recognition.
    /// </summary>
    private void ClearRoundAwaitState()
    {
        _awaitingHidden = false;
        _awaitingHiddenSinceUtc = null;
        _lastHandledRoundId = null;
        _lastOpenToken = null;
        _pendingOpenFingerprint = null;
        _engineRoundOpened = false;
    }

    private void ClearPendingSettleFields()
    {
        _pendingSettleRoundId = null;
        _pendingSettleHidden = null;
        _pendingSettleOpen = null;
        _pendingSettleEngineOpened = false;
    }

    private void ArmBalanceWatch()
    {
        if (IsVirtualBetting)
            return;
        _pageBalanceWatchFrom = _lastPageBalance ?? Balance;
        _balanceWatchUntilUtc = DateTime.UtcNow.AddSeconds(BalanceWatchTimeoutSeconds);
        _lastQuietBalancePollUtc = DateTime.MinValue; // poll ASAP next tick
    }

    private void StopBalanceWatch()
    {
        _balanceWatchUntilUtc = null;
        _pageBalanceWatchFrom = null;
    }

    /// <summary>
    /// Reads cart balance (#temp_cart strong.mb_point) into Balance.
    /// When <paramref name="setAsSessionBaseline"/> is true (Start), that amount becomes the Profit baseline.
    /// When <paramref name="logOnlyOnChange"/> is true, UI log only if page amount differs from watch baseline.
    /// </summary>
    private async Task SyncBalanceFromPageAsync(
        bool setAsSessionBaseline = false,
        bool logOnlyOnChange = false)
    {
        await _automation.EnsureCoreAsync();

        var raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmount);
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmountFallback);
            if (!string.IsNullOrWhiteSpace(raw) && !logOnlyOnChange)
                AddLog($"카트 보유금 없음 → 헤더 mb_point 사용: '{raw}'", "디버그", showInUi: false);
        }

        // mn102.com — 보유머니 .money-color
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmountMn102);
            if (!string.IsNullOrWhiteSpace(raw) && !logOnlyOnChange)
                AddLog($"보유금 mn102 money-color 사용: '{raw}'", "디버그", showInUi: false);
        }

        // sho-001 / sho-005 Vue header money. span.mb_point exists but is empty.
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = await _automation.GetTextAsync(SiteSelectors.BalanceAmountSho001);
            if (!string.IsNullOrWhiteSpace(raw) && !logOnlyOnChange)
                AddLog($"보유금 sho Vue 헤더 사용: '{raw}'", "디버그", showInUi: false);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!logOnlyOnChange)
                AddLog("보유금 요소를 찾지 못했습니다. 로터스홀짝 페이지인지 확인하세요.", "경고");
            return;
        }

        if (!TryParseMoney(raw, out var amount))
        {
            if (!logOnlyOnChange)
                AddLog($"보유금 파싱 실패: '{raw}'", "경고");
            return;
        }

        var changedFromWatch = _pageBalanceWatchFrom is null || amount != _pageBalanceWatchFrom.Value;
        var realChanged = _lastPageBalance is null || _lastPageBalance != amount;
        _lastPageBalance = amount;
        RealBalance = amount;

        if (IsVirtualBetting)
        {
            if (_realBalanceBaseline is null)
                _realBalanceBaseline = amount;
            if (realChanged && !logOnlyOnChange)
                AddLog($"실제 보유금 {amount:N0} (가상 장부와 분리)", "보유금");
            return;
        }

        SetDisplayedBalance(amount);

        if (setAsSessionBaseline || _balanceBaseline is null)
        {
            _balanceBaseline = amount;
            _realBalanceBaseline = amount;
            Profit = 0;
            AddLog($"보유금액 동기화(기준): {amount:N0} — 손익 0", "보유금");
            return;
        }

        Profit = amount - _balanceBaseline.Value;

        if (logOnlyOnChange)
        {
            if (!changedFromWatch)
                return;
            AddLog($"보유금액 동기화: {amount:N0} / 손익 {Profit:N0}", "보유금");
            AddLog($"보유금 상세 기준={_balanceBaseline:N0} 원문='{raw}'", "디버그", showInUi: false);
            StopBalanceWatch();
            return;
        }

        AddLog($"보유금액 동기화: {amount:N0} / 손익 {Profit:N0}", "보유금");
        AddLog($"보유금 상세 기준={_balanceBaseline:N0} 원문='{raw}'", "디버그", showInUi: false);
    }

    private async Task PollBalanceWatchAsync()
    {
        if (_balanceWatchUntilUtc is not DateTime until)
            return;

        if (DateTime.UtcNow >= until)
        {
            StopBalanceWatch();
            return;
        }

        if ((DateTime.UtcNow - _lastQuietBalancePollUtc).TotalSeconds < BalanceWatchIntervalSeconds)
            return;

        _lastQuietBalancePollUtc = DateTime.UtcNow;
        try { await SyncBalanceFromPageAsync(logOnlyOnChange: true); }
        catch { /* quiet watch — ignore transient errors */ }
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
        // State-machine chatter is mostly operational detail → file; brief user lines stay in UI.
        var ui = message.Contains("완료", StringComparison.Ordinal)
                 || message.Contains("실패", StringComparison.Ordinal)
                 || message.Contains("오류", StringComparison.Ordinal)
                 || message.Contains("로그인", StringComparison.Ordinal);
        AddLog($"[{state}] {message}", ui ? "운영" : "디버그", showInUi: ui);
    }

    /// <summary>mn102 crop diagnostics → session log file only (dedupe identical lines).</summary>
    private void OnMn102CropDiagnostics(string diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics))
            return;
        // Dedupe noisy maintain loop: log when key metrics change
        var key = diagnostics;
        var scaleIdx = diagnostics.IndexOf("scale=", StringComparison.Ordinal);
        if (scaleIdx >= 0)
        {
            var end = diagnostics.IndexOf(' ', scaleIdx + 6);
            var oxIdx = diagnostics.IndexOf("ox=", StringComparison.Ordinal);
            var pathIdx = diagnostics.IndexOf("path=", StringComparison.Ordinal);
            key =
                (pathIdx >= 0 ? diagnostics.Substring(pathIdx, Math.Min(24, diagnostics.Length - pathIdx)) : "") + "|" +
                (scaleIdx >= 0 ? diagnostics.Substring(scaleIdx, end > scaleIdx ? end - scaleIdx : 16) : "") + "|" +
                (oxIdx >= 0 ? diagnostics.Substring(oxIdx, Math.Min(20, diagnostics.Length - oxIdx)) : "");
        }

        if (string.Equals(key, _lastMn102CropDiagKey, StringComparison.Ordinal))
            return;
        _lastMn102CropDiagKey = key;
        AddLog(diagnostics, "디버그", showInUi: false);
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
            AddLog("상태머신 종료 → Standby", "디버그", showInUi: false);
        });
    }

    [RelayCommand]
    private void ApplyMoneyLimits()
    {
        AddLog($"수익종료/손실종료 적용: 수익종료 {TargetProfit:N0} / 손실종료 {StopLoss:N0}", "운영");
    }

    [RelayCommand]
    private void ApplyBalance()
    {
        if (Balance is null)
        {
            AddLog("보유금액이 비어 있습니다.", "경고");
            return;
        }

        // Manual set: use entered balance as new baseline (손익 0).
        _balanceBaseline = Balance;
        Profit = 0;
        AddLog($"보유금액 기준 설정: {Balance:N0} — 손익 0", "보유금");
    }

    [RelayCommand]
    private void ToggleLock()
    {
        IsUiLocked = !IsUiLocked;
        AddLog(IsUiLocked ? "UI 잠금" : "UI 잠금 해제", "시스템");
    }

    [RelayCommand]
    private void ChangePassword()
    {
        AddLog("비밀번호 변경 기능은 추후 연동 예정입니다.", "시스템");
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
        AddLog($"알고리듬 프로필 저장: {SelectedAlgorithm} / {saved.Name}", "시스템");
    }

    [RelayCommand]
    private void SimulateRound()
    {
        ApplySettingsToEngine();
        AddLog("시뮬레이션 1회 실행", "시스템");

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
            NextBetText = decision.Side?.ToKorean() ?? "-";
            AddLog($"[시뮬] 베팅: {decision.Reason} / {decision.Side} {decision.Amount:N0}", "베팅");
            TotalWagered += decision.Amount;
        }
        else
        {
            AddLog($"[시뮬] 관망: {decision.Reason}", "베팅");
        }

        AddLog($"[시뮬] 정산: {settle.Message}", "정산");
        ApplySettleToBalance(settle);
        RecordStepStats(settle);
        AppendResultDotFromLastHistory(isShoeStart);
        RefreshStatusFromEngine();
        UpdateMartinStepStatuses();
        _ = RefreshShoeOverlayAsync();

        if (shoeBefore >= 12 && _rng.NextDouble() > 0.5)
        {
            HandleShuffleDetected("시뮬", _simRoundId);
        }
        else
        {
            MaybeSoftResetAfterMaxRounds();
            RefreshStatusFromEngine();
        }
    }

    private async Task PollOnceAsync()
    {
        if (!IsBotRunning || IsPaused)
            return;

        try
        {
            if (TargetProfit > 0 && Profit is decimal profitHit && profitHit >= TargetProfit)
            {
                AddLog($"목표수익 도달 ({profitHit:N0}). 자동 정지.", "운영");
                StopBot();
                return;
            }

            if (StopLoss > 0 && Profit is decimal profitLoss && profitLoss <= -StopLoss)
            {
                AddLog($"손절 도달 ({profitLoss:N0}). 자동 정지.", "운영");
                StopBot();
                return;
            }

            ApplySettingsToEngine();
            var snap = await _live.PollAsync();
            if (snap is null)
                return;

            // Stuck latch (e.g. minimize missed Game Result) → force-clear after timeout
            // Game Result 없는 회차: 판수(++ )하지 않고 폐기
            if (_awaitingHidden
                && _awaitingHiddenSinceUtc is DateTime since
                && (DateTime.UtcNow - since).TotalSeconds >= AwaitingHiddenTimeoutSeconds)
            {
                var timedOutRound = _lastHandledRoundId;
                var shoeBeforeAbort = _engine.CurrentShoeRound;
                AddLog(
                    $"히든/결과 대기 타임아웃 ({AwaitingHiddenTimeoutSeconds}초) — 래치 해제 (회차 {timedOutRound?.ToString() ?? "?"})",
                    "경고");
                ClearRoundAwaitState();
                ClearPendingSettleFields();
                if (_engine.HasUnsettledPending)
                {
                    _engine.AbortPendingRound(); // CurrentShoeRound 유지 — 결과 없는 회차는 판수 증가 안 함
                    AddLog(
                        $"회차 {timedOutRound?.ToString() ?? "?"} 결과 없음 — 판수 유지 ({shoeBeforeAbort}판)",
                        "운영");
                }
            }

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
                        "디버그", showInUi: false);
                }
            }

            // iframe 게임 타이머 (디버그/셔플 윈도우) + 부모 #countdown (구매남은시간/베팅게이트)
            if (snap.TimerSeconds is int sec)
                SyncRemainingTimer(sec);

            UpdatePurchaseCountdown(snap.ParentBettingSeconds);

            if (snap.RoundId is int rid)
                CurrentRoundId = rid;

            // mn102 / sho Vue: resize가 크롭을 덮어씀 → 주기 재적용
            if (IsMn102Site)
            {
                if ((DateTime.UtcNow - _lastMn102CropMaintain).TotalSeconds >= 1.5)
                {
                    _lastMn102CropMaintain = DateTime.UtcNow;
                    try
                    {
                        var (cssW, cssH) = _automation.GetViewportCssSize();
                        var (ok, diag) = await _automation.EnsureMn102LetterboxWithDiagAsync(cssW, cssH);
                        OnMn102CropDiagnostics(diag + (ok ? "" : " okFlag=false"));
                    }
                    catch (Exception ex)
                    {
                        AddLog($"mn102 크롭 유지 오류: {ex.Message}", "디버그", showInUi: false);
                    }
                }

                if (_shoeStartRoundIds.Count > 0
                    && (DateTime.UtcNow - _lastMn102ShoeOverlayRefresh).TotalSeconds >= 1.5)
                {
                    _lastMn102ShoeOverlayRefresh = DateTime.UtcNow;
                    _ = RefreshShoeOverlayAsync();
                }
            }
            else if (_vueShoActive)
            {
                if ((DateTime.UtcNow - _lastSho001CropMaintain).TotalSeconds >= 1.5)
                {
                    _lastSho001CropMaintain = DateTime.UtcNow;
                    try
                    {
                        var (cssW, cssH) = _automation.GetViewportCssSize();
                        var (ok, diag) = await _automation.EnsureSho001LetterboxWithDiagAsync(cssW, cssH);
                        OnMn102CropDiagnostics(diag + (ok ? "" : " okFlag=false"));
                    }
                    catch (Exception ex)
                    {
                        AddLog($"sho Vue 크롭 유지 오류: {ex.Message}", "디버그", showInUi: false);
                    }
                }
            }

            // --- Shuffle detect (ROI 주기 캡처/디버그 로그 삭제) ---
            if (_webView is not null)
            {
                var tSec = snap.TimerSeconds;
                // ROI 캡처 로그 전부 삭제
                // if ((DateTime.Now - _lastRoiDebugLog).TotalSeconds >= 2.0)
                // {
                //     _lastRoiDebugLog = DateTime.Now;
                //     try
                //     {
                //         var dbg = await _shuffle.SampleRoiAsync(_webView);
                //         var line = _shuffle.FormatRoiDebugLine(dbg, _engine.CurrentShoeRound, tSec);
                //         _shuffle.AppendRoiDebugFile(line);
                //     }
                //     catch (Exception ex)
                //     {
                //         var fail = $"[ROI] debug sample error: {ex.Message}";
                //         _shuffle.AppendRoiDebugFile(fail);
                //         AddLog(fail, "디버그", showInUi: false);
                //     }
                // }

                if (tSec is int timerForDetect)
                {
                    var (confirmed, sample) = await _shuffle.TryDetectAsync(
                        _webView, _engine.CurrentShoeRound, timerForDetect);
                    if (confirmed)
                    {
                        HandleShuffleDetected(sample.Message, snap.RoundId ?? CurrentRoundId);
                    }
                }
            }

            // --- 「적특」 void: no Game Result cards — discard pending, do not ++ 판수 ---
            var resultVoidEdge = snap.ResultVoid && !_prevResultVoid;
            _prevResultVoid = snap.ResultVoid;
            if (_awaitingHidden && resultVoidEdge)
            {
                var voidRound = _lastHandledRoundId ?? snap.RoundId;
                var shoeBefore = _engine.CurrentShoeRound;
                ClearRoundAwaitState();
                ClearPendingSettleFields();
                if (_engine.HasUnsettledPending)
                    _engine.AbortPendingRound();
                AddLog(
                    $"회차 {voidRound?.ToString() ?? "?"} 결과 없음(적특) — 판수 유지 ({shoeBefore}판)",
                    "운영");
                RefreshStatusFromEngine();
            }

            // --- Auto-learn: map pending open SVG fingerprint ← Game Result open cardface ---
            TryAutoLearnFromGameResult(snap);

            // --- Settle immediately when Game Result (open+hidden) appears ---
            // Skip while 「적특」 void row is showing (no real cards)
            if (_awaitingHidden
                && !snap.ResultVoid
                && _pendingSettleRoundId is null
                && snap.ResultRound is int resultRound
                && (_lastHandledRoundId is null || resultRound == _lastHandledRoundId)
                && !string.IsNullOrWhiteSpace(snap.ResultHiddenToken)
                && !string.IsNullOrWhiteSpace(snap.ResultOpenToken))
            {
                if (!TryParseCard(snap.ResultHiddenToken!, out var hidden) ||
                    !TryParseCard(snap.ResultOpenToken!, out var resultOpen))
                {
                    AddLog(
                        $"결과 카드 파싱 실패: open='{snap.ResultOpenToken}' hidden='{snap.ResultHiddenToken}'",
                        "디버그", showInUi: false);
                }
                else
                {
                    TryAutoLearnFromGameResult(snap);
                    _pendingSettleRoundId = resultRound;
                    _pendingSettleHidden = hidden;
                    _pendingSettleOpen = resultOpen;
                    _pendingSettleEngineOpened = _engineRoundOpened;
                    await CompletePendingSettleAsync(resultRound, snap.ResultText);
                }
            }

            // Quiet page-balance poll (2s) until amount changes after bet/settle
            await PollBalanceWatchAsync();

            // --- BeginRound + place bet while open SVG visible, hidden slot empty ---
            // 구매남은시간(#countdown)이 있어야 베팅 가능. 00:00이면 영상만 ~12초 남고 베팅 불가.
            var purchaseOpen = snap.ParentBettingSeconds is >= 5;
            if (!_awaitingHidden
                && snap.OpenPresent
                && !snap.HiddenSlotPresent
                && !snap.BettingLocked
                && purchaseOpen
                && !string.IsNullOrWhiteSpace(snap.OpenFingerprint))
            {
                var fp = snap.OpenFingerprint!;
                var roundKey = snap.RoundId ?? CurrentRoundId;

                if (_lastHandledRoundId == roundKey && _lastOpenToken == fp)
                    return;

                // Stale engine pending (missed settle) → Game Result settle or abort before BeginRound
                ResolveEnginePendingBeforeNewRound(snap);

                if (!_cardMap.TryResolve(fp, out var openCard))
                {
                    // No manual dialog — wait for this round's Game Result to teach the map
                    _lastHandledRoundId = roundKey;
                    _lastOpenToken = fp;
                    _pendingOpenFingerprint = fp;
                    _awaitingHidden = true;
                    _awaitingHiddenSinceUtc = DateTime.UtcNow;
                    _engineRoundOpened = false;
                    AddLog(
                        $"오픈카드 미등록 — 자동학습 대기 (회차 {roundKey}, 맵 {_cardMap.Count}장)",
                        "디버그", showInUi: false);
                    return;
                }

                AddLog(FormatOpenCardKo(openCard), "오픈 카드");

                try
                {
                    await SyncBalanceFromPageAsync();
                }
                catch (Exception ex)
                {
                    AddLog($"베팅 전 보유금액 동기화 실패: {ex.Message}", "경고");
                }

                if (StopLoss > 0 && Profit is decimal profitBeforeBet && profitBeforeBet <= -StopLoss)
                {
                    AddLog($"손절 도달 ({profitBeforeBet:N0}). 베팅 전 포기 · 자동 정지.", "운영");
                    StopBot();
                    return;
                }

                var decision = _engine.BeginRound(roundKey, openCard, Balance);
                _lastHandledRoundId = roundKey;
                _lastOpenToken = fp;
                _pendingOpenFingerprint = fp;
                _awaitingHidden = true;
                _awaitingHiddenSinceUtc = DateTime.UtcNow;
                _engineRoundOpened = true;
                // New board opened — reset shuffle fire latch for this 판
                _shuffle.ClearFiredLatch();

                if (_markNextRoundAsShoeStart && roundKey is int shoeStartRound)
                {
                    _markNextRoundAsShoeStart = false;
                    if (!_shoeStartRoundIds.Contains(shoeStartRound))
                        _shoeStartRoundIds.Add(shoeStartRound);
                    _shoeStartRoundsMarked.Remove(shoeStartRound);
                    _ = WaitAndMarkShoeStartAsync(shoeStartRound);
                }

                if (_awaitingFirstShuffle)
                {
                    NextBetText = "-";
                    AddLog(
                        $"첫 셔플 대기 — 자동베팅 보류 (구매남은 {snap.ParentBettingSeconds}s)",
                        "디버그", showInUi: false);
                }
                else if (decision.Place && decision.Side is not null)
                {
                    NextBetText = decision.Side.Value.ToKorean();
                    if (IsVirtualBetting)
                    {
                        _pendingVirtualOdds = await ReadVirtualOddsAsync(decision.Side.Value);
                        if (decision.Amount <= 0)
                        {
                            _engine.ConfirmUnfilledBet();
                            AddLog(
                                $"{decision.Reason} / {decision.Side.Value.ToKorean()} 금액 0 — 결과 후 단계 반영",
                                "가상베팅");
                        }
                        else
                        {
                            _engine.ConfirmBetPlaced();
                            TotalWagered += decision.Amount;
                            AddLog(
                                $"{decision.Reason} / {decision.Side.Value.ToKorean()} {decision.Amount:N0} 배당 {_pendingVirtualOdds:0.00}",
                                "가상베팅");
                        }
                    }
                    else if (decision.Amount <= 0)
                    {
                        _engine.ConfirmUnfilledBet();
                        AddLog(
                            $"{decision.Reason} / {decision.Side.Value.ToKorean()} 금액 0 — 미체결, 결과 후 단계 반영",
                            "베팅");
                    }
                    else
                    {
                        var placed = await _live.PlaceBetAsync(
                            decision.Side.Value, decision.Amount,
                            mn102Flow: IsMn102Site,
                            sho001Flow: _vueShoActive);
                        if (placed.Placed)
                        {
                            _engine.ConfirmBetPlaced();
                            TotalWagered += decision.Amount;
                            AddLog($"{decision.Reason} / {decision.Side.Value.ToKorean()} {decision.Amount:N0}", "베팅");
                            // 사이트 잔액 반영 지연 → 2초 간격 silent poll, 변화 시에만 로그
                            ArmBalanceWatch();
                        }
                        else if (placed.BelowMinimum)
                        {
                            _engine.ConfirmUnfilledBet();
                            var notice = string.IsNullOrWhiteSpace(placed.Message) ? "" : $" / {placed.Message}";
                            AddLog(
                                $"최소금액 미달 — 미체결, 결과 후 단계 반영 ({decision.Side.Value.ToKorean()} {decision.Amount:N0}){notice}",
                                "베팅");
                        }
                        else
                        {
                            _engine.AbandonMartingaleCycle(
                                $"베팅 실패 ({decision.Side} {decision.Amount:N0})");
                            AddLog(
                                $"베팅 실패 — 관망·단계 초기화 ({decision.Side.Value.ToKorean()} {decision.Amount:N0})",
                                "베팅");
                        }
                    }
                }
                else
                {
                    NextBetText = "-";
                    AddLog($"관망: {decision.Reason}", "베팅");
                }

                RefreshStatusFromEngine();
                UpdateMartinStepStatuses();
            }
        }
        catch (Exception ex)
        {
            AddLog($"폴링 오류: {ex.Message}", "경고");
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
        AddLog($"카드맵 학습: {FormatOpenCardKo(resultOpen)} (맵 {_cardMap.Count}장)", "오픈 카드");
    }

    private async Task RefreshShoeOverlayAsync()
    {
        try
        {
            if (IsMn102Site)
            {
                // Push want-rounds into play.lotusgm WatchScript (re-applies every 500ms tick)
                _live.SetShoeWantRounds(_shoeStartRoundIds);
                var script = _bridge.BuildShoeStartOverlayScript(
                    _shoeStartBeadIndices,
                    _shoeStartRoundIds);
                var marked = await _live.ApplyShoeOverlayToGameAsync(script);
                if (marked > 0)
                    AddLog($"슈 테두리 게임프레임 적용 marked={marked}", "디버그", showInUi: false);
                return;
            }

            // sho-005: existing bridge overlay path (unchanged)
            await _bridge.ApplyShoeStartOverlaysAsync(
                _shoeStartBeadIndices,
                _shoeStartRoundIds,
                _live.ExecuteScriptEverywhereAsync);
        }
        catch
        {
            // Site DOM may not be ready / selector mismatch — ignore quietly.
        }
    }

    /// <summary>
    /// Keep re-applying overlay until the detected round cell exists on the road map.
    /// </summary>
    private async Task WaitAndMarkShoeStartAsync(int? roundId)
    {
        if (roundId is not int target)
        {
            await RefreshShoeOverlayAsync();
            return;
        }

        for (var i = 0; i < 90; i++) // ~3 min @ 2s
        {
            if (!IsBotRunning)
                return;
            if (_shoeStartRoundsMarked.Contains(target))
                return;

            try
            {
                var marked = await ProbeAndApplyShoeOverlayAsync();
                var painted = !IsMn102Site
                    || _live.LastShoeMarkedCount > 0;
                if (marked.Contains(target) && painted)
                {
                    _shoeStartRoundsMarked.Add(target);
                    AddLog(
                        IsMn102Site
                            ? $"슈 시작 회차 {target} 로드맵 표시 (marked={_live.LastShoeMarkedCount})"
                            : $"슈 시작 회차 {target} 로드맵 표시",
                        "디버그", showInUi: false);
                    return;
                }

                if (IsMn102Site && _live.LastShoeMarkedCount > 0)
                {
                    _shoeStartRoundsMarked.Add(target);
                    AddLog($"슈 시작 회차 {target} WatchScript 테두리 확인", "디버그", showInUi: false);
                    return;
                }
            }
            catch
            {
                // ignore transient DOM errors
            }

            await Task.Delay(2000);
        }
    }

    private async Task<HashSet<int>> ProbeAndApplyShoeOverlayAsync()
    {
        var found = new HashSet<int>();
        if (_shoeStartRoundIds.Count == 0)
            return found;

        var roundCsv = string.Join(",", _shoeStartRoundIds);
        var probe = $$"""
            (() => {
              const want = new Set([{{roundCsv}}].filter(n => Number.isFinite(n)));
              const found = [];
              const sel = '.road-container .road-h.odd, .road-container .road-h.even, .road-container .road-h:not(.odd-head):not(.even-head), .bead-plate .cell';
              const nodes = [];
              for (const part of sel.split(',')) {
                document.querySelectorAll(part.trim()).forEach(el => nodes.push(el));
              }
              nodes.forEach(el => {
                const t = (el.textContent || '').replace(/\D/g, '');
                if (!t) return;
                const n = parseInt(t, 10);
                if (want.has(n)) found.push(n);
              });
              return JSON.stringify(found);
            })();
            """;

        found = await _live.QueryIntArrayEverywhereAsync(probe);
        await RefreshShoeOverlayAsync();

        // mn102: only treat as marked when WatchScript reports painted cells (not probe-only)
        if (IsMn102Site)
        {
            if (_live.LastShoeMarkedCount > 0)
            {
                foreach (var id in found)
                    _shoeStartRoundsMarked.Add(id);
                // Also accept want-rounds that WatchScript marked even if probe set lagged
                foreach (var id in _shoeStartRoundIds)
                {
                    if (_live.LastShoeMarkedCount > 0)
                        _shoeStartRoundsMarked.Add(id);
                }
            }
            return found;
        }

        foreach (var id in found)
            _shoeStartRoundsMarked.Add(id);

        return found;
    }

    /// <summary>
    /// Before a new BeginRound: settle stale engine pending from Game Result when possible, else abort.
    /// Prevents "이전 회차가 아직 정산되지 않았습니다" after latch timeout / missed settle.
    /// Only settles when Game Result roundId matches the pending round — never with stale results.
    /// </summary>
    private void ResolveEnginePendingBeforeNewRound(LiveGameSnapshot snap)
    {
        if (!_engine.HasUnsettledPending)
            return;

        var pendingId = _engine.PendingRoundId;
        var shoeBefore = _engine.CurrentShoeRound;

        // 해당 회차 Game Result가 명확히 일치할 때만 정산 (stale/적특으로 판수 ++ 금지)
        if (!snap.ResultVoid
            && pendingId is int pid
            && snap.ResultRound is int resultRound
            && resultRound == pid
            && !string.IsNullOrWhiteSpace(snap.ResultHiddenToken)
            && !string.IsNullOrWhiteSpace(snap.ResultOpenToken)
            && TryParseCard(snap.ResultHiddenToken!, out var hidden)
            && TryParseCard(snap.ResultOpenToken!, out _))
        {
            try
            {
                var pendingIsStart = _engine.CurrentShoeRound == 1;
                var settle = _engine.SettleHidden(hidden, shuffleAfter: false);
                LogSettle(settle, snap.ResultText);
                ApplySettleToBalance(settle);
                RecordStepStats(settle);
                AppendResultDotFromLastHistory(pendingIsStart);
                MaybeSoftResetAfterMaxRounds();
                _shuffle.ClearFiredLatch();
                RefreshStatusFromEngine();
                UpdateMartinStepStatuses();
                ArmBalanceWatch();
                ClearPendingSettleFields();
                return;
            }
            catch (Exception ex)
            {
                AddLog($"지연 정산 실패: {ex.Message}", "디버그", showInUi: false);
            }
        }

        _engine.AbortPendingRound(); // 판수 증가 없음
        AddLog(
            $"회차 {pendingId?.ToString() ?? "?"} 결과 없음 — 판수 유지 ({shoeBefore}판), 신규 회차 진행",
            "운영");
    }

    private async Task CompletePendingSettleAsync(int settleRound, string? resultText)
    {
        var hidden = _pendingSettleHidden!;
        var resultOpen = _pendingSettleOpen!;
        var engineOpened = _pendingSettleEngineOpened;

        ClearPendingSettleFields();
        ClearRoundAwaitState();

        var pendingIsStart = _engine.CurrentShoeRound == 1;
        SettleResult settle;
        if (engineOpened)
        {
            settle = _engine.SettleHidden(hidden, shuffleAfter: false);
        }
        else
        {
            var played = _engine.PlayRound(settleRound, resultOpen, hidden, autoConfirm: false);
            settle = played.Settle;
        }

        LogSettle(settle, resultText);
        ApplySettleToBalance(settle);
        RecordStepStats(settle);
        AppendResultDotFromLastHistory(pendingIsStart);
        MaybeSoftResetAfterMaxRounds();
        // New board after settle — allow shuffle detect again even if board # stayed 1
        _shuffle.ClearFiredLatch();
        RefreshStatusFromEngine();
        UpdateMartinStepStatuses();
        // 결과 직후 사이트 잔액 지연 → 2초 silent poll, 변화 시에만 로그창 기록
        ArmBalanceWatch();
        await RefreshShoeOverlayAsync();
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
        if (_awaitingFirstShuffle)
        {
            CurrentShoeRound = 0;
            CurrentStep = 0;
            CurrentShoeText = "-판";
            CurrentStepText = "-단계";
        }
        else
        {
            CurrentShoeRound = _engine.CurrentShoeRound;
            CurrentStep = _engine.CurrentStep;
            CurrentShoeText = $"{CurrentShoeRound}판";
            CurrentStepText = _engine.Phase == EnginePhase.Active
                ? $"{CurrentStep}단계"
                : "-단계";
        }

        PhaseText = _engine.Phase == EnginePhase.Active ? "진행중" : "대기";
        ActiveSideText = _engine.ActiveSide?.ToKorean() ?? "-";
        NextBetText = _engine.Phase == EnginePhase.Active && _engine.ActiveSide is BetSide side
            ? side.ToKorean()
            : "-";
    }

    /// <summary>Title-bar version always prints four parts (1.0.0.1).</summary>
    private static string FormatFourPartVersion()
    {
        var asm = typeof(MainViewModel).Assembly;
        var raw = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (string.IsNullOrWhiteSpace(raw))
            raw = asm.GetName().Version?.ToString();
        raw = (raw ?? "1.0.0.0").Split('+')[0].Trim();

        var parts = raw.Split('.');
        var nums = new int[4];
        for (var i = 0; i < nums.Length && i < parts.Length; i++)
        {
            if (int.TryParse(parts[i], out var n))
                nums[i] = n;
        }

        return $"{nums[0]}.{nums[1]}.{nums[2]}.{nums[3]}";
    }

    /// <summary>External UI (e.g. KeepAlive) → session/UI log.</summary>
    public void LogExternal(string message, string category = "시스템") =>
        AddLog(message, category);

    private void ResetShuffleConfirmGate(string reason)
    {
        if (_shuffleConfirmGateReady || _shuffleDetectStreakAt11 > 0)
            AddLog($"셔플 확정조건 초기화 ({reason})", "디버그", showInUi: false);
        _shuffleConfirmGateReady = false;
        _shuffleDetectStreakAt11 = 0;
        SetOfferConfirmShuffleShot(false);
    }

    private void ArmShuffleConfirmGate(string reason)
    {
        if (_shuffleConfirmGateReady)
            return;
        _shuffleConfirmGateReady = true;
        _shuffleDetectStreakAt11 = 2;
        AddLog($"셔플 확정조건 확립 ({reason}) — 이후 11판 이상만 다음판→1", "셔플 확정");
    }

    private void SetOfferConfirmShuffleShot(bool offer)
    {
        if (_offerConfirmShuffleShot == offer)
            return;
        _offerConfirmShuffleShot = offer;
        SaveShuffleSampleCommand.NotifyCanExecuteChanged();
    }

    private void HandleShuffleDetected(string detail, int? roundId)
    {
        // Same round → ignore repeat detections (fired latch may clear each countdown)
        if (roundId is int rid && _lastShuffleUiRoundId == rid)
        {
            // AddLog($"셔플 중복 무시 (회차 {rid})", "디버그", showInUi: false);
            return;
        }

        // Latch this round so ROI spam does not re-enter every poll
        _lastShuffleUiRoundId = roundId;
        _shuffle.NotifyShuffleHandled();

        // 셔플 감지 로그 비활성 (판 리셋은 수동 [셔플확인] / 11판 소프트 리셋만)
        // var board = _engine.CurrentShoeRound;
        // var roundLabel = roundId is int r ? $"회차 {r}" : "회차 ?";
        // var detectMsg = $"셔플 감지 → {roundLabel} · 현재 {board}판";
        // _shuffle.AppendRoiDebugFile($"{detectMsg} ({detail})");
        // AddLog(detectMsg, "셔플 감지");
        // AddLog($"{detectMsg} ({detail})", "디버그", showInUi: false);
        // AddLog("자동 확정 생략 — [셔플확인]을 눌러 다음판→1 로 확정하세요.", "디버그", showInUi: false);
        _ = detail; // unused while detect logging is disabled
    }

    /// <summary>
    /// Gate OFF: every detection resets next board→1; also learn 2× @11 to arm gate.
    /// Gate ON: only board ≥ 11 resets. Soft-reset/Stop clears via <see cref="ResetShuffleConfirmGate"/>.
    /// </summary>
    private bool ShouldApplyShuffleShoeReset(int board)
    {
        if (!_shuffleConfirmGateReady)
        {
            if (board == ShuffleConfirmLearnRound)
            {
                _shuffleDetectStreakAt11++;
                AddLog(
                    $"셔플 학습 11판 연속 {_shuffleDetectStreakAt11}/2",
                    "디버그", showInUi: false);
                if (_shuffleDetectStreakAt11 >= 2)
                    ArmShuffleConfirmGate("연속 2회 11판 감지");
            }
            else if (_shuffleDetectStreakAt11 > 0)
            {
                AddLog(
                    $"셔플 학습 연속 끊김 ({board}판) — 11판 연속 카운트 리셋",
                    "디버그", showInUi: false);
                _shuffleDetectStreakAt11 = 0;
            }

            return true;
        }

        return board >= ShuffleConfirmMinRound;
    }

    private void MaybeSoftResetAfterMaxRounds()
    {
        if (_awaitingFirstShuffle)
            return;
        if (_engine.CurrentShoeRound <= MaxShoeRoundsBeforeSoftReset)
            return;

        _engine.SoftResetShoeWithoutShuffle(MaxShoeRoundsBeforeSoftReset);
        _shuffle.ClearFiredLatch();
        // 수동 셔플확인 전까지 11판 순환 유지 — 게이트 초기화하지 않음
        // ResetShuffleConfirmGate("소프트 리셋");
        // 다음 BeginRound 회차에 주황 슈스타트 테두리
        _markNextRoundAsShoeStart = true;
        var roundLabel = CurrentRoundId > 0 ? $"{CurrentRoundId}회차" : "회차 ?";
        AddLog($"소프트 리셋 ({roundLabel})", "셔플 감지");
        RefreshStatusFromEngine();
    }

    private void UpdatePurchaseCountdown(int? parentSeconds)
    {
        // Do not clear fired latch every countdown — that re-triggers shuffle UI/logs.
        // Latch clears on board change / after settle / soft-reset.
        if (_prevParentBettingSeconds is > 0 && parentSeconds is 0 or null)
        {
            AddLog("구매남은시간 종료", "디버그", showInUi: false);
            // End of betting window → withdraw temporary 「셔플 샷 보관」 offer
            SetOfferConfirmShuffleShot(false);
        }

        _prevParentBettingSeconds = parentSeconds;
        PurchaseRemainingTimeText = parentSeconds is int s
            ? TimeSpan.FromSeconds(Math.Max(0, s)).ToString(@"mm\:ss")
            : "--:--";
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
        if (settle.Outcome == BetOutcome.Skip || !settle.StakeAccepted)
            return;

        var bal = Balance ?? _balanceBaseline ?? 0;
        if (IsVirtualBetting && settle.StakeAccepted)
        {
            var net = settle.Won
                ? decimal.Round(settle.Amount * (_pendingVirtualOdds - 1m), 0, MidpointRounding.AwayFromZero)
                : -settle.Amount;
            bal += net;
        }
        else if (settle.Won)
            bal += settle.Amount;
        else
            bal -= settle.Amount;

        SetDisplayedBalance(bal);
        if (_balanceBaseline is decimal baseline)
            Profit = bal - baseline;
        else
            Profit = settle.Won ? settle.Amount : -settle.Amount;
    }

    private void LogSettle(SettleResult settle, string? resultText)
    {
        var virtualSettle = IsVirtualBetting && settle.Outcome != BetOutcome.Skip;
        var oddsNote = virtualSettle ? $" 배당 {_pendingVirtualOdds:0.00}" : "";
        AddLog(
            $"{settle.Message}{oddsNote} (결과 {resultText})",
            virtualSettle ? "가상정산" : "정산");
    }

    /// <summary>
    /// mn102: <c>.items-ratio-color-ratio</c>.
    /// sho-001 / sho-005 Vue: <c>.mini-betting-button__dividend</c> on the matching side chip.
    /// Legacy sho-005: <c>span.divd</c>.
    /// Falls back to 2.00 when the page value cannot be read.
    /// </summary>
    private async Task<decimal> ReadVirtualOddsAsync(BetSide side)
    {
        try
        {
            var raw = IsMn102Site
                ? await ReadMn102OddsTextAsync(side)
                : _vueShoActive || IsVueShoSite
                    ? await ReadSho001OddsTextAsync(side)
                    : await ReadSho005OddsTextAsync();
            if (TryReadOdds(raw, out var odds))
                return odds;
        }
        catch (Exception ex)
        {
            AddLog($"배당율 읽기 실패: {ex.Message}", "가상베팅");
        }

        AddLog("배당율을 읽지 못해 2.00으로 정산합니다.", "가상베팅");
        return 2m;
    }

    private async Task<string> ReadSho005OddsTextAsync()
    {
        var raw = await _automation.GetTextAsync("center.blue-bg span.divd");
        if (string.IsNullOrWhiteSpace(raw))
            raw = await _automation.GetTextAsync("span.divd");
        return raw;
    }

    private async Task<string> ReadMn102OddsTextAsync(BetSide side)
    {
        var labels = side switch
        {
            BetSide.Under => new[] { "언더" },
            BetSide.Over => new[] { "오버" },
            BetSide.Red => new[] { "빨강", "레드" },
            BetSide.Black => new[] { "검정", "블랙" },
            _ => Array.Empty<string>()
        };
        if (labels.Length == 0)
            return "";

        var wants = string.Join(", ", labels.Select(label => $"'{label.Replace("'", "")}'"));
        return await _automation.EvalTextAsync($$"""
            (() => {
              function collectDocs(rootDoc, out) {
                out.push(rootDoc);
                const frames = rootDoc.querySelectorAll('iframe');
                for (const f of frames) {
                  try {
                    const d = f.contentDocument;
                    if (d) collectDocs(d, out);
                  } catch (_) {}
                }
              }
              const wants = [{{wants}}];
              const docs = [];
              collectDocs(document, docs);
              for (const doc of docs) {
                const titles = doc.querySelectorAll('.items-ratio-color-title');
                for (const t of titles) {
                  const text = (t.textContent || '').replace(/\s+/g, '').trim();
                  if (!wants.some(w => text.includes(w))) continue;
                  const box = t.closest('.mini-bet-items') || t.parentElement;
                  const ratio = box && box.querySelector('.items-ratio-color-ratio');
                  if (ratio) return (ratio.textContent || '').trim();
                }
              }
              return '';
            })()
            """);
    }

    private async Task<string> ReadSho001OddsTextAsync(BetSide side)
    {
        var label = side switch
        {
            BetSide.Under => "언더",
            BetSide.Over => "오버",
            BetSide.Red => "레드",
            BetSide.Black => "블랙",
            _ => ""
        };
        if (string.IsNullOrEmpty(label))
            return "";

        return await _automation.EvalTextAsync($$"""
            (() => {
              const want = '{{label}}';
              const chips = document.querySelectorAll('.mini-betting-button__chip');
              for (const chip of chips) {
                const text = ((chip.getAttribute('data-label') || chip.textContent || '') + '')
                  .replace(/\s+/g, '').trim();
                if (text !== want) continue;
                const btn = chip.closest('button.mini-betting-button') || chip.closest('button');
                const odds = btn && btn.querySelector('.mini-betting-button__dividend');
                if (odds) return (odds.textContent || '').trim();
              }
              return '';
            })()
            """);
    }

    private static bool TryReadOdds(string raw, out decimal odds)
    {
        var cleaned = raw.Trim();
        if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out odds)
            && odds > 1m && odds < 20m)
            return true;
        if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.CurrentCulture, out odds)
            && odds > 1m && odds < 20m)
            return true;
        odds = 0m;
        return false;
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

    /// <summary>
    /// Session file always gets the line. UI log only when <paramref name="showInUi"/> is true.
    /// <paramref name="category"/> fills the classification column (베팅, 셔플 감지, …).
    /// </summary>
    private void AddLog(string message, string category = "시스템", bool showInUi = true)
    {
        var time = DateTime.Now.ToString("HH:mm:ss");
        AppendSessionLog($"[{time}] [{category}] {message}");
        if (!showInUi)
            return;

        var entry = new LogEntry
        {
            Time = time,
            Level = category,
            Message = message
        };
        Application.Current?.Dispatcher.Invoke(() =>
        {
            Logs.Insert(0, entry);
            while (Logs.Count > 300)
                Logs.RemoveAt(Logs.Count - 1);
        });
    }

    private void OnLiveServiceLog(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        // 사이트 통보 원문 → 분류 「사이트」
        if (message.StartsWith("[사이트통보]", StringComparison.Ordinal))
        {
            var text = message["[사이트통보]".Length..].Trim();
            AddLog(string.IsNullOrWhiteSpace(text) ? message : text, "사이트");
            StopIfLoggedOut(string.IsNullOrWhiteSpace(text) ? message : text);
            return;
        }

        // 사이트 통보(alert/confirm) → 분류 「사이트」, 원문 그대로
        if (message.StartsWith("[다이얼로그/", StringComparison.Ordinal))
        {
            var text = message;
            var idx = message.IndexOf(']');
            if (idx >= 0 && idx + 1 < message.Length)
                text = message[(idx + 1)..].Trim();
            var notice = string.IsNullOrWhiteSpace(text) ? message : text;
            AddLog(notice, "사이트");
            StopIfLoggedOut(notice);
            return;
        }

        if (message.Contains("베팅 성공", StringComparison.Ordinal))
        {
            // Alert 원문이 이미 UI에 올라감 — 확인 라인은 파일만
            AddLog(message, "베팅", showInUi: false);
            return;
        }

        if (message.Contains("베팅 실패", StringComparison.Ordinal)
            || message.Contains("베팅금액 입력 실패", StringComparison.Ordinal)
            || message.Contains("베팅하기 클릭 실패", StringComparison.Ordinal)
            || message.Contains("베팅 사이드 선택 실패", StringComparison.Ordinal)
            || message.Contains("베팅 alert 대기", StringComparison.Ordinal))
        {
            AddLog(message, "베팅");
            return;
        }

        if (message.Contains("게임 프레임 연결 성공", StringComparison.Ordinal))
        {
            AddLog(message, "시스템");
            return;
        }

        if (message.Contains("SCRIPT_ERROR", StringComparison.Ordinal)
            || string.Equals(level, "WARN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            // Keep serious live warnings in UI as 경고; noisy ones go file-only below
            if (message.Contains("DocumentCreated", StringComparison.Ordinal)
                || message.Contains("WebMessage 파싱", StringComparison.Ordinal)
                || message.Contains("후킹 스크립트", StringComparison.Ordinal)
                || message.Contains("감시 스크립트", StringComparison.Ordinal))
            {
                AddLog(message, "디버그", showInUi: false);
                return;
            }

            AddLog(message, "경고");
            return;
        }

        // Script install / routine chatter → file only
        AddLog(message, "디버그", showInUi: false);
    }

    private static string ResolveProjectLogsDirectory() => AppStorage.LogsDirectory;

    private void BeginSessionLog()
    {
        try
        {
            var logsDir = ResolveProjectLogsDirectory();
            Directory.CreateDirectory(logsDir);
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
            _sessionLogPath = Path.Combine(logsDir, $"{stamp}.log");
            _shuffle.SessionLogFilePath = _sessionLogPath;
            File.WriteAllText(_sessionLogPath,
                $"=== LotusOddEven session {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
        }
        catch (Exception ex)
        {
            _sessionLogPath = null;
            _shuffle.SessionLogFilePath = null;
            AddLog($"세션 로그 파일 생성 실패: {ex.Message}", "경고");
        }
    }

    private void AppendSessionLog(string line)
    {
        var path = _sessionLogPath;
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            lock (_sessionLogGate)
                File.AppendAllText(path, line + Environment.NewLine);
        }
        catch
        {
            // ignore disk errors
        }
    }

    partial void OnTargetProfitChanged(decimal value) => SaveSessionSettings();
    partial void OnStopLossChanged(decimal value) => SaveSessionSettings();
    partial void OnSiteUserIdChanged(string value) => SaveSessionSettings();
    partial void OnSitePasswordChanged(string value) => SaveSessionSettings();
    partial void OnIsUnderOverEnabledChanged(bool value)
    {
        ApplySettingsToEngine();
        SaveSessionSettings();
    }
    partial void OnIsRedBlackEnabledChanged(bool value)
    {
        ApplySettingsToEngine();
        SaveSessionSettings();
    }
    partial void OnTargetStreakCountChanged(int value)
    {
        ApplySettingsToEngine();
        SaveSessionSettings();
    }
    partial void OnStepFinishRoundChanged(int value)
    {
        ApplySettingsToEngine();
        SaveSessionSettings();
    }

    partial void OnIsVirtualBettingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBalanceReadOnly));
        if (_loadingSession)
            return;
        if (value && _enteredVirtualBalance is decimal entered)
            SetDisplayedBalance(entered);
        else if (!value && RealBalance is decimal real)
        {
            SetDisplayedBalance(real);
            if (_realBalanceBaseline is decimal baseline)
            {
                _balanceBaseline = baseline;
                Profit = real - baseline;
            }
        }
        SaveSessionSettings();
    }

    partial void OnBalanceInputChanged(string value)
    {
        if (_suppressBalanceInput || !IsVirtualBetting)
            return;
        if (string.IsNullOrWhiteSpace(value))
        {
            Balance = null;
            _enteredVirtualBalance = null;
            SaveSessionSettings();
            return;
        }
        if (!TryParseMoney(value, out var amount))
            return;
        Balance = amount;
        _enteredVirtualBalance = amount;
        SaveSessionSettings();
    }

    private void StopIfLoggedOut(string notice)
    {
        if (!IsBotRunning)
            return;
        if (notice.Contains("로그아웃", StringComparison.Ordinal)
            || notice.Contains("인증만료", StringComparison.Ordinal)
            || notice.Contains("다시 로그인", StringComparison.Ordinal))
        {
            AddLog("로그아웃 통보 — 자동 정지", "운영");
            StopBot();
        }
    }

    private void SetDisplayedBalance(decimal? amount)
    {
        Balance = amount;
        _suppressBalanceInput = true;
        BalanceInput = amount is decimal n ? n.ToString("N0", CultureInfo.CurrentCulture) : "";
        _suppressBalanceInput = false;
    }

    private void LoadSessionSettings()
    {
        _loadingSession = true;
        try
        {
            var saved = _sessionSettings.Load();
            TargetProfit = saved.TargetProfit;
            StopLoss = saved.StopLoss;
            if (!string.IsNullOrWhiteSpace(saved.SiteDomain))
                SiteDomain = saved.SiteDomain;
            SiteUserId = saved.SiteUserId ?? "";
            SitePassword = saved.SitePassword ?? "";
            IsUnderOverEnabled = saved.UnderOver;
            IsRedBlackEnabled = saved.RedBlack;
            if (saved.TargetStreak > 0)
                TargetStreakCount = saved.TargetStreak;
            if (saved.StepFinishRound > 0)
                StepFinishRound = saved.StepFinishRound;
            if (Enum.TryParse<BettingAlgorithmKind>(saved.Algorithm, out var algorithm))
                SelectedAlgorithm = algorithm;
            if (!string.IsNullOrWhiteSpace(saved.ProfileName))
            {
                SelectedProfile = ProfileOptions.FirstOrDefault(p => p.Name == saved.ProfileName)
                                  ?? SelectedProfile;
            }
            IsVirtualBetting = saved.VirtualBetting;
            var entered = saved.EnteredVirtualBalance ?? saved.VirtualBalance;
            if (entered is decimal typed)
            {
                _enteredVirtualBalance = typed;
                if (saved.VirtualBetting)
                    SetDisplayedBalance(typed);
            }
        }
        finally
        {
            _loadingSession = false;
        }
    }

    private void SaveSessionSettings()
    {
        if (_loadingSession)
            return;
        try
        {
            _sessionSettings.Save(new SessionSettings
            {
                TargetProfit = TargetProfit,
                StopLoss = StopLoss,
                VirtualBetting = IsVirtualBetting,
                EnteredVirtualBalance = _enteredVirtualBalance,
                VirtualBalance = _enteredVirtualBalance,
                SiteDomain = SiteDomain,
                SiteUserId = SiteUserId,
                SitePassword = SitePassword,
                Algorithm = SelectedAlgorithm.ToString(),
                ProfileName = SelectedProfile?.Name ?? "",
                UnderOver = IsUnderOverEnabled,
                RedBlack = IsRedBlackEnabled,
                TargetStreak = TargetStreakCount,
                StepFinishRound = StepFinishRound
            });
        }
        catch
        {
            // Disk errors must not stop betting.
        }
    }
}
