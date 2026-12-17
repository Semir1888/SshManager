using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SshManager.App.ViewModels;

/// <summary>
/// NTP 同步源列表中的一台服务器（行项）：域名或 IP + 移除按钮。
/// 移除只改本地待应用列表，点“应用”后才写入服务器配置。
/// </summary>
public partial class NtpServerItemViewModel : ViewModelBase
{
    private readonly HostViewModel _owner;

    public NtpServerItemViewModel(string host, HostViewModel owner)
    {
        Host = host;
        _owner = owner;
    }

    /// <summary>服务器域名或 IP（已通过字符集校验）。</summary>
    public string Host { get; }

    [RelayCommand]
    private void Remove() => _owner.RemoveNtpServerItem(this);
}
