using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>客户端登录锁：用户名/密码 + 动态 4 位验证码，验证通过才进入主界面。</summary>
public partial class LoginWindow : Window
{
    private readonly AccountsStore store;
    private string code = "";
    private DateTimeOffset codeExpiresAt;

    public LoginWindow(AccountsStore store, ThemePalette palette)
    {
        this.store = store;
        InitializeComponent();
        WindowChromeHelper.Apply(this, palette);
        Background = palette.DrawerBg;
        Foreground = palette.Foreground;
        UserBox.Text = store.GetLoginUsername();
        RefreshCode();
        Loaded += (_, _) => PasswordBox.Focus();
    }

    private void RefreshCode()
    {
        code = RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
        codeExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        CodeText.Text = code;
        CodeBox.Clear();
    }

    private void OnRefreshCodeClick(object sender, MouseButtonEventArgs e) => RefreshCode();

    private void OnLoginClick(object sender, RoutedEventArgs e)
    {
        if (DateTimeOffset.UtcNow > codeExpiresAt || CodeBox.Text.Trim() != code)
        {
            ShowError("验证码不正确或已过期，已刷新，请重新输入。");
            RefreshCode();
            return;
        }
        if (!store.VerifyLogin(UserBox.Text, PasswordBox.Password))
        {
            ShowError("用户名或密码不正确。");
            RefreshCode();
            PasswordBox.Clear();
            PasswordBox.Focus();
            return;
        }
        DialogResult = true;
        Close();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
