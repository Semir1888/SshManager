using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>网卡列表行。</summary>
public partial class NetIfItemViewModel : ViewModelBase
{
    public required NetInterface Model { get; init; }
    public string Name => Model.Name;
    public bool IsWifi => Model.IsWifi;
    public string Kind => Model.IsWifi ? "无线" : "有线";
    public string StateText => Model.State == "UP" ? "已启用" : Model.State;
    public string AddrText => Model.Ipv4Addresses.Count > 0
        ? string.Join("  ", Model.Ipv4Addresses.Select(a => a.Cidr))
        : "无 IPv4 地址";
    public string MethodText => Model.NmManaged
        ? (Model.NmMethod == "manual" ? "NetworkManager · 静态"
            : Model.NmMethod == "auto" ? "NetworkManager · DHCP" : "NetworkManager")
        : "netplan / networkd";
    public string AddressSummary => Model.Ipv4Addresses.Count > 0
        ? string.Join(", ", Model.Ipv4Addresses.Select(a => a.Cidr))
        : "无 IPv4 地址";
    public string Ipv6Summary => Model.Ipv6Addresses.Count > 0
        ? string.Join(", ", Model.Ipv6Addresses.Take(4))
        : "";
    public string GatewaySummary => Model.Gateways.Count > 0
        ? string.Join(", ", Model.Gateways)
        : "—";
    public string DnsSummary => Model.DnsServers.Count > 0
        ? string.Join(", ", Model.DnsServers)
        : "—";
    public bool Unsupported => Model.UnsupportedKind;
}

/// <summary>WiFi 扫描行。</summary>
public partial class WifiItemViewModel : ViewModelBase
{
    private readonly NetworkViewModel _parent;
    public required WifiNetwork Model { get; init; }
    public string Ssid => Model.Ssid;
    public string SecurityText => Model.IsOpen ? "开放" : Model.Security;
    public string Channel => Model.Channel;
    public string Signal => Model.Signal;
    public bool InUse => Model.InUse;
    public bool IsOpen => Model.IsOpen;
    public bool IsSecured => !Model.IsOpen;
    public int SignalNum => int.TryParse(Model.Signal, out var s) ? s : 0;

    public WifiItemViewModel(NetworkViewModel parent) => _parent = parent;

    [RelayCommand]
    private Task Connect() => _parent.ConnectWifiAsync(this);
}

/// <summary>已保存 WiFi 连接行。</summary>
public partial class WifiConnItemViewModel : ViewModelBase
{
    private readonly NetworkViewModel _parent;
    public required WifiConnection Model { get; init; }
    public string Name => Model.Name;
    public string Device => string.IsNullOrEmpty(Model.Device) ? "未连接" : Model.Device;
    public bool IsActive => !string.IsNullOrEmpty(Model.Device);

    public WifiConnItemViewModel(NetworkViewModel parent) => _parent = parent;

    [RelayCommand]
    private Task Disconnect() => _parent.DisconnectWifiAsync(this);

    [RelayCommand]
    private Task Forget() => _parent.ForgetWifiAsync(this);
}

/// <summary>
/// 系统设置-网络子页：网卡 IP（Ubuntu 风格编辑面板 + 权威接管 + 120 秒回滚）、WiFi 扫描与连接。
/// 防火墙在 FirewallViewModel，主机名/时间在 HostViewModel。
/// </summary>
public partial class NetworkViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly NetworkService _net;
    private readonly MainWindowViewModel _owner;
    private bool _suppressIfSelection;

    public NetworkViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _net = new NetworkService(session);
        Ip = new IpConfigPanelViewModel(session, _net, owner, LoadInterfacesAsync);
        _ = LoadAllAsync();
    }

    // ------------------------------------------------------------------ 总体状态

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _errorText = "";

    // ------------------------------------------------------------------ 网卡

    public ObservableCollection<NetIfItemViewModel> Interfaces { get; } = new();
    public IpConfigPanelViewModel Ip { get; }

    [ObservableProperty] private NetIfItemViewModel? _selectedInterface;

    public bool HasInterface => SelectedInterface != null;

    partial void OnSelectedInterfaceChanged(NetIfItemViewModel? value)
    {
        // 列表重建时选择控件会瞬时把选中项置空，这里的副作用会覆盖正在编辑的表单
        if (!_suppressIfSelection) Ip.SetInterface(value);
        OnPropertyChanged(nameof(HasInterface));
    }

    internal void Cleanup() => Ip.Cleanup();

    // ------------------------------------------------------------------ WiFi

    public ObservableCollection<WifiItemViewModel> WifiList { get; } = new();
    public ObservableCollection<WifiConnItemViewModel> WifiConns { get; } = new();

    [ObservableProperty] private bool _wifiSupported = true;
    [ObservableProperty] private bool _wifiBusy;
    [ObservableProperty] private string _wifiStatus = "";

    public bool HasWifiConns => WifiConns.Count > 0;

    [RelayCommand]
    private async Task ScanWifiAsync()
    {
        if (WifiBusy) return;
        WifiBusy = true;
        WifiStatus = "";
        try
        {
            WifiSupported = await _net.HasNmAsync();
            if (!WifiSupported) return;
            var list = await _net.ScanWifiAsync();
            WifiList.Clear();
            foreach (var w in list) WifiList.Add(new WifiItemViewModel(this) { Model = w });
            await LoadWifiConnsAsync();
            WifiStatus = $"扫描到 {WifiList.Count} 个网络";
        }
        catch (Exception ex) { WifiStatus = "扫描失败：" + ex.Message; }
        finally { WifiBusy = false; }
    }

    internal async Task ConnectWifiAsync(WifiItemViewModel item)
    {
        if (WifiBusy) return;
        WifiBusy = true;
        try
        {
            string? pw = null;
            if (!item.Model.IsOpen)
            {
                var (ok, v) = await Dialogs.InputAsync(
                    "连接 WiFi", $"输入 “{item.Ssid}” 的密码：", "", password: true, okText: "连接");
                if (!ok) return;
                pw = v;
            }
            else
            {
                if (!await Dialogs.ConfirmAsync("连接 WiFi", $"连接开放网络 “{item.Ssid}”？", okText: "连接"))
                    return;
            }
            WifiStatus = $"正在连接 {item.Ssid} …";
            var err = await _net.ConnectWifiAsync(item.Model.Dev, item.Model.Ssid, pw, SudoAsync);
            if (err != null) WifiStatus = "连接失败：" + err;
            else
            {
                WifiStatus = $"已连接 {item.Ssid}";
                _owner.SetStatus($"WiFi 已连接 {item.Ssid}");
                await Task.Delay(1200);
                await LoadAllAsync();
            }
        }
        finally { WifiBusy = false; }
    }

    internal async Task DisconnectWifiAsync(WifiConnItemViewModel item)
    {
        if (string.IsNullOrEmpty(item.Model.Device)) return;
        var err = await SudoAsync($"nmcli device disconnect {Core.Helpers.UnixPath.ShellQuote(item.Model.Device)}");
        if (err != null) WifiStatus = "断开失败：" + err;
        else { WifiStatus = "已断开"; await Task.Delay(800); await LoadAllAsync(); }
    }

    internal async Task ForgetWifiAsync(WifiConnItemViewModel item)
    {
        if (!await Dialogs.ConfirmAsync("忘记 WiFi", $"删除已保存的连接 “{item.Name}”？", danger: true, okText: "忘记"))
            return;
        var err = await _net.ForgetWifiAsync(item.Model.Uuid, SudoAsync);
        if (err != null) WifiStatus = "删除失败：" + err;
        else { WifiStatus = "已删除"; await LoadWifiConnsAsync(); }
    }

    private async Task LoadWifiConnsAsync()
    {
        if (!await _net.HasNmAsync()) return;
        var conns = await _net.ListWifiConnectionsAsync();
        WifiConns.Clear();
        foreach (var c in conns) WifiConns.Add(new WifiConnItemViewModel(this) { Model = c });
        OnPropertyChanged(nameof(HasWifiConns));
    }

    // ------------------------------------------------------------------ 加载

    [RelayCommand]
    private async Task Refresh()
    {
        if (IsBusy) return;
        await LoadAllAsync();
    }

    private async Task LoadAllAsync()
    {
        IsBusy = true;
        ErrorText = "";
        try
        {
            await LoadInterfacesAsync();
            WifiSupported = await _net.HasNmAsync();
            if (WifiSupported && WifiList.Count == 0)
            {
                var list = await _net.ScanWifiAsync();
                WifiList.Clear();
                foreach (var w in list) WifiList.Add(new WifiItemViewModel(this) { Model = w });
            }
            if (WifiSupported) await LoadWifiConnsAsync();
        }
        catch (Exception ex)
        {
            ErrorText = "读取网络信息失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task LoadInterfacesAsync()
    {
        var list = await _net.ListInterfacesAsync();
        var selected = SelectedInterface?.Name;

        _suppressIfSelection = true;
        try
        {
            Interfaces.Clear();
            foreach (var i in list) Interfaces.Add(new NetIfItemViewModel { Model = i });
            SelectedInterface = Interfaces.FirstOrDefault(i => i.Name == selected)
                                ?? Interfaces.FirstOrDefault();
        }
        finally
        {
            _suppressIfSelection = false;
        }

        // 重建完成后只同步一次面板；同名时只更新摘要，不覆盖表单
        Ip.SetInterface(SelectedInterface);
    }

    // ------------------------------------------------------------------ sudo

    /// <summary>sudo 执行：缺密码或密码错误时弹窗补齐重试。成功返回 null，失败返回错误信息。</summary>
    private async Task<string?> SudoAsync(string command)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var err = await RunSudoAsync(command);
                if (err == null) return null;
                if (!IsSudoPasswordError(err)) return err;

                // 密码错误：清空后重新弹窗
                _session.SudoPassword = null;
            }
            catch (SudoPasswordRequiredException)
            {
                // 继续弹窗
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            var (ok, pw) = await Dialogs.InputAsync(
                "sudo 密码",
                $"用户 {_session.Profile.Username} 需要修改系统设置，请输入其密码：",
                "", password: true);
            if (!ok || pw.Length == 0)
                return "已取消：未提供 sudo 密码。";
            _session.SudoPassword = pw;
        }
        return "sudo 密码错误或权限不足。";
    }

    private static bool IsSudoPasswordError(string text)
        => text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase)
           || text.Contains("Sorry, try again", StringComparison.OrdinalIgnoreCase)
           || text.Contains("密码不正确", StringComparison.OrdinalIgnoreCase)
           || text.Contains("抱歉，请重试", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> RunSudoAsync(string command)
    {
        // 用 shell 包装整条命令：netplan/UFW 修改包含 ; 与 &&，普通 sudo 只会提权第一段
        var r = await _net.RunSudoShellAsync(command, TimeSpan.FromSeconds(90));
        return r.ExitCode == 0 ? null : (r.Output + " " + r.Error).Trim();
    }
}
