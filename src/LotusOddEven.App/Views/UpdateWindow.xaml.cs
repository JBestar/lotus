using System.Windows;
using LotusOddEven.App.Services;

namespace LotusOddEven.App.Views;

public partial class UpdateWindow : Window
{
    private readonly AppUpdateService _updater;
    private readonly string _serverVersion;
    private readonly IReadOnlyList<AppUpdateFile> _files;
    private CancellationTokenSource? _cts;
    private bool _completed;

    public bool UpdateSucceeded => _completed;

    public UpdateWindow(AppUpdateService updater, string serverVersion, IReadOnlyList<AppUpdateFile> files)
    {
        _updater = updater;
        _serverVersion = serverVersion;
        _files = files;
        InitializeComponent();
        Loaded += async (_, _) => await RunAsync();
    }

    private async Task RunAsync()
    {
        _cts = new CancellationTokenSource();
        TotalProgress.Maximum = Math.Max(1, _files.Count);
        TotalProgress.Value = 0;

        var progress = new Progress<(int Index, int Total, string FileName, long Bytes)>(p =>
        {
            FileStatus.Text = $"Downloading {p.FileName}... ({p.Bytes:N0} bytes)";
            TotalStatus.Text = $"{p.Index}/{p.Total} file(s) downloaded.";
            TotalProgress.Value = p.Index;
            FileProgress.IsIndeterminate = true;
        });

        try
        {
            await _updater.DownloadAllAsync(_serverVersion, _files, progress, _cts.Token);
            FileProgress.IsIndeterminate = false;
            FileProgress.Value = 100;
            TotalProgress.Value = _files.Count;
            TotalStatus.Text = $"{_files.Count}/{_files.Count} file(s) downloaded.";
            _completed = true;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            DialogResult = false;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"다운로드 오류:\n{ex.Message}", "업데이트",
                MessageBoxButton.OK, MessageBoxImage.Error);
            DialogResult = false;
            Close();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "업데이트를 그만 두시겠습니까?", "업데이트",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _cts?.Cancel();
        DialogResult = false;
        Close();
    }
}
