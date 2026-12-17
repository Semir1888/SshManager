using Avalonia.Controls;
using Avalonia.Input;
using SshManager.App.ViewModels;

namespace SshManager.App.Views;

public partial class HostView : UserControl
{
    public HostView()
    {
        InitializeComponent();
    }

    /// <summary>新增同步源输入框内按回车 = 点击“添加”。</summary>
    private void NewServerBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not HostViewModel vm) return;
        vm.AddNtpServerCommand.Execute(null);
        e.Handled = true;
    }
}
