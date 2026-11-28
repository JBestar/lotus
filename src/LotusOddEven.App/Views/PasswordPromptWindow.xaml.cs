using System.Windows;
using System.Windows.Input;

namespace LotusOddEven.App.Views;

public partial class PasswordPromptWindow : Window
{
    public string EnteredPassword { get; private set; } = "";

    public PasswordPromptWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PwdBox.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        EnteredPassword = PwdBox.Password ?? "";
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void PwdBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            Ok_Click(sender, e);
    }
}
