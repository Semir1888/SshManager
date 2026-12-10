using Avalonia.Controls;
using Avalonia.Interactivity;
using SshManager.Core.Services;

namespace SshManager.App.Views;

/// <summary>创建用户对话框：用户名 + 初始密码 + sudo/家目录选项。</summary>
public partial class AddUserDialog : Window
{
    public string Username { get; private set; } = "";
    public string Password { get; private set; } = "";
    public bool AddToSudo => SudoBox.IsChecked == true;
    public bool CreateHome => HomeBox.IsChecked != false;

    public AddUserDialog()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) Close(false);
        }, RoutingStrategies.Tunnel);
        NameBox.AttachedToVisualTree += (_, _) => NameBox.Focus();
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        var pw = PwBox.Text ?? "";
        var pw2 = Pw2Box.Text ?? "";

        if (!AccountService.IsValidUsername(name))
        {
            ErrorText.Text = "用户名不合法（小写字母/下划线开头，可含小写字母、数字、中划线，最长 32 字符）。";
            return;
        }
        if (pw.Length < 6)
        {
            ErrorText.Text = "密码至少 6 个字符。";
            return;
        }
        if (pw != pw2)
        {
            ErrorText.Text = "两次输入的密码不一致。";
            return;
        }

        Username = name;
        Password = pw;
        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
