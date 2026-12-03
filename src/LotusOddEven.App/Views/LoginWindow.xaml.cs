using System.Windows;
using System.Windows.Input;
using LotusOddEven.App.Services;

namespace LotusOddEven.App.Views;

public partial class LoginWindow : Window
{
    private readonly AppServerClient _client;
    private readonly AppAccountStore _store;
    private bool _forceLogin;

    public LoginWindow(AppServerClient client, AppAccountStore store)
    {
        _client = client;
        _store = store;
        InitializeComponent();

        var saved = _store.Load();
        SaveCheck.IsChecked = saved.SaveAccount;
        AutoCheck.IsChecked = saved.AutoLogin;
        AutoCheck.IsEnabled = saved.SaveAccount;
        if (saved.SaveAccount)
        {
            IdBox.Text = saved.Id;
            PwdBox.Password = saved.Pwd;
        }

        Loaded += async (_, _) =>
        {
            if (saved.AutoLogin && saved.SaveAccount &&
                !string.IsNullOrWhiteSpace(saved.Id) &&
                !string.IsNullOrWhiteSpace(saved.Pwd))
            {
                await TryLoginAsync();
            }
            else
            {
                IdBox.Focus();
            }
        };
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        try { DragMove(); }
        catch { /* ignore */ }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void SaveCheck_Changed(object sender, RoutedEventArgs e)
    {
        AutoCheck.IsEnabled = SaveCheck.IsChecked == true;
        if (SaveCheck.IsChecked != true)
            AutoCheck.IsChecked = false;
    }

    private async void Login_Click(object sender, RoutedEventArgs e) => await TryLoginAsync();

    private async void PwdBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await TryLoginAsync();
    }

    private async Task TryLoginAsync()
    {
        var id = IdBox.Text.Trim();
        var pwd = PwdBox.Password ?? "";
        if (string.IsNullOrEmpty(id))
        {
            IdBox.Focus();
            return;
        }
        if (string.IsNullOrEmpty(pwd))
        {
            PwdBox.Focus();
            return;
        }

        LoginButton.IsEnabled = false;
        StatusText.Text = "로그인 중...";
        try
        {
            var result = await _client.LoginAsync(id, pwd, _forceLogin);
            if (result == AppServerResult.Success)
            {
                _store.Save(new AppAccountInfo
                {
                    Id = id,
                    Pwd = pwd,
                    SaveAccount = SaveCheck.IsChecked == true,
                    AutoLogin = AutoCheck.IsChecked == true,
                });
                DialogResult = true;
                Close();
                return;
            }

            if (result == AppServerResult.MultiUse)
                _forceLogin = true;

            StatusText.Text = AppServerClient.Describe(result);
            MessageBox.Show(this, AppServerClient.Describe(result), "로그인",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            LoginButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
