using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>
/// 系统设置页（主菜单入口）：内部子 Tab —— 网络设置 / 防火墙 / 账户管理 / 主机管理。
/// 各子模块独立 ViewModel，互不感知；Cleanup 转发。
/// </summary>
public partial class SystemSettingsViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;

    public SystemSettingsViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;

        Network = new NetworkViewModel(session, owner);
        Firewall = new FirewallViewModel(session, owner);
        Accounts = new AccountsViewModel(session, owner);
        Host = new HostViewModel(session, owner);

        SelectSubTab("network");
    }

    public NetworkViewModel Network { get; }
    public FirewallViewModel Firewall { get; }
    public AccountsViewModel Accounts { get; }
    public HostViewModel Host { get; }

    [ObservableProperty] private object? _currentTab;
    [ObservableProperty] private bool _isTabNetwork = true;
    [ObservableProperty] private bool _isTabFirewall;
    [ObservableProperty] private bool _isTabAccounts;
    [ObservableProperty] private bool _isTabHost;

    [RelayCommand]
    private void SelectSubTab(string key)
    {
        IsTabNetwork = key == "network";
        IsTabFirewall = key == "firewall";
        IsTabAccounts = key == "accounts";
        IsTabHost = key == "host";
        CurrentTab = key switch
        {
            "network" => Network,
            "firewall" => Firewall,
            "accounts" => Accounts,
            "host" => Host,
            _ => Network,
        };

        // 账户/主机页按需首次加载（网络/防火墙已在构造时加载）
        if (key == "accounts") _ = Accounts.ActivateAsync();
        if (key == "host") _ = Host.ActivateAsync();
    }

    internal void Cleanup()
    {
        Network.Cleanup();
        Firewall.Cleanup();
        Accounts.Cleanup();
        Host.Cleanup();
    }
}
