using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using LotusOddEven.App.Config;
using LotusOddEven.App.Services;
using LotusOddEven.App.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.Views;

public partial class MainWindow : Window
{
    private System.Windows.Point _roiDragStart;
    private bool _roiDragging;
    private System.Windows.Rect _roiDragRect;
    private MainViewModel? _vm;
    private bool _roiUiBusy;

    public MainWindow()
    {
        InitializeComponent();

        // Must be set before the first EnsureCoreWebView2Async; keeps browser data out of the exe folder.
        GameWebView.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LotusOddEven", "WebView2"),
        };

        var bridge = new WebViewBridgeService(new DefaultGameDomSelectors());
        var automation = new WebViewAutomationService();
        var vm = new MainViewModel(bridge, automation);
        _vm = vm;
        DataContext = vm;
        if (!string.IsNullOrEmpty(vm.SitePassword))
            SitePasswordBox.Password = vm.SitePassword;
        vm.AttachWebView(GameWebView);

        // App-server keep-alive (Biking StartKA)
        try
        {
            var ka = new MainKeepAliveSource(vm);
            App.AppServer.KeepAliveFailed += OnAppKeepAliveFailed;
            App.AppServer.StartKeepAlive(ka);
        }
        catch { /* AppServer may be null in designer */ }
        vm.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsRoiSelecting))
            {
                if (vm.IsRoiSelecting)
                    await EnterRoiPickModeAsync();
                else
                    ExitRoiPickMode();
            }

            if (e.PropertyName is nameof(MainViewModel.ShowRoiOutline)
                or nameof(MainViewModel.IsShuffleCalibrating)
                or nameof(MainViewModel.HasShuffleRoi)
                or nameof(MainViewModel.IsRoiSelecting))
                UpdateSavedRoiOutline();
        };
        SizeChanged += (_, _) => UpdateSavedRoiOutline();

        UpdateMaximizeRestoreIcon();
        Closed += (_, _) =>
        {
            try
            {
                App.AppServer.KeepAliveFailed -= OnAppKeepAliveFailed;
                App.AppServer.StopKeepAlive();
            }
            catch { /* ignore */ }
        };

        Loaded += async (_, _) =>
        {
            try
            {
                await automation.EnsureCoreAsync();
                // Register iframe watch script BEFORE first navigation so lotus frames get it
                try { await vm.EnsureLiveWatchAsync(); }
                catch { /* logged inside EnsureReady */ }
                // Standby: load site so user can captcha → login → enter game before [자동 시작]
                if (!string.IsNullOrWhiteSpace(vm.SiteDomain))
                {
                    await automation.NavigateAsync(vm.SiteDomain);
                    vm.AddressUrl = WebViewAutomationService.NormalizeUrl(vm.SiteDomain);
                }
                UpdateSavedRoiOutline();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    $"WebView2 초기화 실패:\n{ex.Message}\n\nEvergreen WebView2 Runtime이 설치돼 있는지 확인하세요.",
                    "Lotus Bot",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        };
    }

    /// <summary>
    /// WebView2 HWND sits above WPF visuals (airspace) and eats mouse input.
    /// Freeze a snapshot Image and collapse the WebView while picking ROI.
    /// </summary>
    private async Task EnterRoiPickModeAsync()
    {
        if (_roiUiBusy) return;
        _roiUiBusy = true;
        try
        {
            _roiDragging = false;
            _roiDragRect = default;
            RoiDragRect.Visibility = Visibility.Collapsed;

            await CaptureWebViewToBackdropAsync();

            // Collapse HWND host so WPF overlay receives mouse (airspace fix)
            GameWebView.Visibility = Visibility.Collapsed;
            RoiBackdropImage.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"ROI용 화면 캡처 실패:\n{ex.Message}",
                "셔플교정",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            _vm?.CancelShuffleRoiSelection();
        }
        finally
        {
            _roiUiBusy = false;
        }
    }

    private void ExitRoiPickMode()
    {
        _roiDragging = false;
        RoiDragRect.Visibility = Visibility.Collapsed;
        RoiBackdropImage.Visibility = Visibility.Collapsed;
        RoiBackdropImage.Source = null;
        GameWebView.Visibility = Visibility.Visible;
    }

    private async Task CaptureWebViewToBackdropAsync()
    {
        if (GameWebView.CoreWebView2 is null)
            await GameWebView.EnsureCoreWebView2Async();

        // Ensure WebView is visible for a real capture
        GameWebView.Visibility = Visibility.Visible;
        await Task.Delay(50);

        using var ms = new MemoryStream();
        await GameWebView.CoreWebView2!.CapturePreviewAsync(
            CoreWebView2CapturePreviewImageFormat.Png, ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        RoiBackdropImage.Source = bmp;
    }

    private void RoiPickCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks on confirm/cancel buttons
        if (e.OriginalSource is DependencyObject d && FindAncestorButton(d) is not null)
            return;

        _roiDragging = true;
        _roiDragStart = e.GetPosition(RoiPickerHost);
        _roiDragRect = new System.Windows.Rect(_roiDragStart, _roiDragStart);
        RoiDragRect.Visibility = Visibility.Visible;
        ApplyDragRectVisual();
        RoiPickerHost.CaptureMouse();
        e.Handled = true;
    }

    private void RoiPickCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_roiDragging) return;
        var p = e.GetPosition(RoiPickerHost);
        _roiDragRect = new System.Windows.Rect(_roiDragStart, p);
        ApplyDragRectVisual();
        e.Handled = true;
    }

    private void RoiPickCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_roiDragging) return;
        _roiDragging = false;
        RoiPickerHost.ReleaseMouseCapture();
        var p = e.GetPosition(RoiPickerHost);
        _roiDragRect = NormalizeRoiRect(new System.Windows.Rect(_roiDragStart, p));
        ApplyDragRectVisual();
        e.Handled = true;
    }

    private static System.Windows.Controls.Button? FindAncestorButton(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is System.Windows.Controls.Button b)
                return b;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private void ApplyDragRectVisual()
    {
        var r = NormalizeRoiRect(_roiDragRect);
        Canvas.SetLeft(RoiDragRect, r.X);
        Canvas.SetTop(RoiDragRect, r.Y);
        RoiDragRect.Width = Math.Max(1, r.Width);
        RoiDragRect.Height = Math.Max(1, r.Height);
    }

    private static System.Windows.Rect NormalizeRoiRect(System.Windows.Rect r)
    {
        var x = Math.Min(r.X, r.X + r.Width);
        var y = Math.Min(r.Y, r.Y + r.Height);
        return new System.Windows.Rect(x, y, Math.Abs(r.Width), Math.Abs(r.Height));
    }

    private void RoiConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var w = RoiPickerHost.ActualWidth;
        var h = RoiPickerHost.ActualHeight;
        if (w < 10 || h < 10) return;

        var r = NormalizeRoiRect(_roiDragRect);
        if (r.Width < 4 || r.Height < 4)
        {
            MessageBox.Show(this, "영역을 드래그로 선택한 뒤 확정하세요.", "셔플교정",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _vm.ConfirmShuffleRoi(r.X / w, r.Y / h, (r.X + r.Width) / w, (r.Y + r.Height) / h);
        RoiDragRect.Visibility = Visibility.Collapsed;
        UpdateSavedRoiOutline();
    }

    private void RoiCancel_Click(object sender, RoutedEventArgs e)
    {
        _roiDragging = false;
        RoiDragRect.Visibility = Visibility.Collapsed;
        _vm?.CancelShuffleRoiSelection();
    }

    private void UpdateSavedRoiOutline()
    {
        if (_vm is null || RoiSavedOutline is null) return;
        if (!_vm.ShowRoiOutline || !_vm.HasShuffleRoi)
        {
            RoiSavedOutline.Visibility = Visibility.Collapsed;
            return;
        }

        var host = GameWebView.Parent as FrameworkElement ?? GameWebView;
        var w = host.ActualWidth;
        var h = host.ActualHeight;
        if (w < 10 || h < 10)
        {
            RoiSavedOutline.Visibility = Visibility.Collapsed;
            return;
        }

        var x0 = _vm.ShuffleRoiX0 * w;
        var y0 = _vm.ShuffleRoiY0 * h;
        var x1 = _vm.ShuffleRoiX1 * w;
        var y1 = _vm.ShuffleRoiY1 * h;
        Canvas.SetLeft(RoiSavedOutline, x0);
        Canvas.SetTop(RoiSavedOutline, y0);
        RoiSavedOutline.Width = Math.Max(1, x1 - x0);
        RoiSavedOutline.Height = Math.Max(1, y1 - y0);
        RoiSavedOutline.Visibility = Visibility.Visible;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WindowStyle=None 최대화 시 작업표시줄까지 덮지 않도록 제한
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WndProc);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmGetMinMaxInfo = 0x0024;
        if (msg == wmGetMinMaxInfo)
        {
            RestrictMaximizedSizeToWorkArea(hwnd, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void RestrictMaximizedSizeToWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);

        const uint monitorDefaultToNearest = 2;
        var monitor = MonitorFromWindow(hwnd, monitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return;

        var monitorInfo = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return;

        var work = monitorInfo.Work;
        var monitorArea = monitorInfo.Monitor;

        // 최대화 위치/크기를 해당 모니터의 작업 영역(태스크바 제외)으로 맞춤
        mmi.MaxPosition.X = Math.Abs(work.Left - monitorArea.Left);
        mmi.MaxPosition.Y = Math.Abs(work.Top - monitorArea.Top);
        mmi.MaxSize.X = Math.Abs(work.Right - work.Left);
        mmi.MaxSize.Y = Math.Abs(work.Bottom - work.Top);

        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e) => UpdateMaximizeRestoreIcon();

    private void UpdateMaximizeRestoreIcon()
    {
        var maximized = WindowState == WindowState.Maximized;
        if (MaximizeIcon is not null)
            MaximizeIcon.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        if (RestoreIcon is not null)
            RestoreIcon.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        if (MaximizeRestoreButton is not null)
            MaximizeRestoreButton.ToolTip = maximized ? "이전 크기로 복원" : "최대화";
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (WindowState == WindowState.Maximized)
            return;

        try
        {
            DragMove();
        }
        catch
        {
            // ignore during state transitions
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void SitePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.SitePassword = SitePasswordBox.Password;
    }

    #region Win32 maximize work-area

    private void OnAppKeepAliveFailed(AppServerResult result)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var detail = AppServerClient.Describe(result);

            // 네트워크/서버 일시 오류 — 팝업 없이 로그만 (20초 KeepAlive 스팸 방지)
            if (result is AppServerResult.CannotConnect or AppServerResult.InvalidServer)
            {
                _vm?.LogExternal($"앱서버 KeepAlive: {detail} (code={(int)result})", "경고");
                return;
            }

            MessageBox.Show(this,
                detail,
                "세션",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            if (result is AppServerResult.UsageExpired or AppServerResult.UserBlocked)
                Close();
        });
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    #endregion
}
