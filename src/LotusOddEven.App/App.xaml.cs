using System.Windows;
using LotusOddEven.App.Services;
using LotusOddEven.App.Views;

namespace LotusOddEven.App;

public partial class App : Application
{
    public static AppServerClient AppServer { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Prevent exit when login dialog (only window) closes before MainWindow is shown.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        AppServer = new AppServerClient();
        var accountStore = new AppAccountStore();

        // 1) Login (required)
        var login = new LoginWindow(AppServer, accountStore);
        var loginOk = login.ShowDialog() == true;
        if (!loginOk)
        {
            Shutdown();
            return;
        }

        // 2) Version / update check
        try
        {
            var updater = new AppUpdateService(AppServer);
            var (needUpdate, serverVersion, files) = await updater.CheckAsync();
            if (needUpdate)
            {
                var updateWin = new UpdateWindow(updater, serverVersion, files);
                var updated = updateWin.ShowDialog() == true && updateWin.UpdateSucceeded;
                if (!updated)
                {
                    await AppServer.LogoutAsync();
                    Shutdown();
                    return;
                }

                await AppServer.LogoutAsync();
                AppUpdateService.DeleteBackupFiles();
                MessageBox.Show("업데이트가 완료되었습니다. 다시 실행시켜 주세요.", "업데이트",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"업데이트 확인 실패:\n{ex.Message}\n\n계속 진행합니다.", "업데이트",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 3) Main window
        var main = new MainWindow();
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            AppServer?.StopKeepAlive();
            if (AppServer is not null)
                await AppServer.LogoutAsync();
            AppServer?.Dispose();
        }
        catch { /* ignore */ }

        base.OnExit(e);
    }
}
