using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>
/// 系统设置页（主菜单入口）：内部子 Tab —— 网络设置 / 防火墙 / 账户管理 / 主机管理 / 声音与显示。
/// 各子模块独立 ViewModel，互不感知；Cleanup 转发。
/// 主页面（系统设置）可见性经 <see cref="SetActive"/> 通知：主机页的实时轮询只在页面可见时运行。
/// </summary>
public partial class SystemSettingsViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;
    private bool _pageActive;

    public SystemSettingsViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;

        Network = new NetworkViewModel(session, owner);
        Firewall = new FirewallViewModel(session, owner);
        Accounts = new AccountsViewModel(session, owner);
        Host = new HostViewModel(session, owner);
        SoundDisplay = new SoundDisplayViewModel(session, owner);

        SelectSubTab("network");
    }

    public NetworkViewModel Network { get; }
    public FirewallViewModel Firewall { get; }
    public AccountsViewModel Accounts { get; }
    public HostViewModel Host { get; }
    public SoundDisplayViewModel SoundDisplay { get; }

    [ObservableProperty] private object? _currentTab;
    [ObservableProperty] private bool _isTabNetwork = true;
    [ObservableProperty] private bool _isTabFirewall;
    [ObservableProperty] private bool _isTabAccounts;
    [ObservableProperty] private bool _isTabHost;
    [ObservableProperty] private bool _isTabSoundDisplay;

    [RelayCommand]
    private void SelectSubTab(string key)
    {
        IsTabNetwork = key == "network";
        IsTabFirewall = key == "firewall";
        IsTabAccounts = key == "accounts";
        IsTabHost = key == "host";
        IsTabSoundDisplay = key == "sounddisplay";
        CurrentTab = key switch
        {
            "network" => Network,
            "firewall" => Firewall,
            "accounts" => Accounts,
            "host" => Host,
            "sounddisplay" => SoundDisplay,
            _ => Network,
        };

        // 各子页按需首次加载（网络/防火墙已在构造时加载）
        if (key == "accounts") _ = Accounts.ActivateAsync();
        Host.SetTabVisible(key == "host");       // 进入/离开主机页 → 启停实时轮询
        if (key == "sounddisplay") _ = SoundDisplay.ActivateAsync();

        // 页面不可见时切子 Tab：主机轮询保持停止
        if (!_pageActive) Host.SetTabVisible(false);
    }

    /// <summary>主页面（系统设置）显示/隐藏。隐藏时停掉所有轮询。</summary>
    internal void SetActive(bool active)
    {
        _pageActive = active;
        Host.SetTabVisible(active && IsTabHost);
    }

    internal void Cleanup()
    {
        Network.Cleanup();
        Firewall.Cleanup();
        Accounts.Cleanup();
        Host.Cleanup();
        SoundDisplay.Cleanup();
    }
}
