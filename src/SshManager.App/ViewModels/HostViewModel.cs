using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>系统设置-主机子页：主机名（hostnamectl）、时间/时区/NTP（timedatectl）。</summary>
public partial class HostViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;
    private readonly HostService _host;
    private bool _loaded;

    public HostViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _host = new HostService(session);
    }

    // ------------------------------------------------------------------ 主机名

    [ObservableProperty] private string _hostname = "";
    [ObservableProperty] private string _hostnameInput = "";
    [ObservableProperty] private string _hostnameStatus = "";

    // ------------------------------------------------------------------ 时间 / 时区

    [ObservableProperty] private string _localTime = "";
    [ObservableProperty] private string _timezone = "";
    [ObservableProperty] private bool _ntpActive;
    [ObservableProperty] private bool _ntpSynced;
    [ObservableProperty] private bool _timedateAvailable = true;
    [ObservableProperty] private string _timeStatus = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _selectedTimezone;

    public ObservableCollection<string> Timezones { get; } = new();

    public string NtpText => NtpActive ? "已开启（NTP 同步）" : "已关闭（手动时间）";
    public string SyncText => NtpSynced ? "已同步" : (NtpActive ? "同步中…" : "未同步");
    public string NtpActionText => NtpActive ? "关闭 NTP" : "开启 NTP";

    partial void OnNtpActiveChanged(bool value) => OnPropertyChanged(nameof(NtpText));
    partial void OnNtpSyncedChanged(bool value) => OnPropertyChanged(nameof(SyncText));

    internal void Cleanup() { }

    /// <summary>首次切入该子页时加载（避免连接时多余命令）。</summary>
    internal async Task ActivateAsync()
    {
        if (_loaded) return;
        _loaded = true;
        await ReloadAsync();
    }

    [RelayCommand]
    public async Task Reload()
    {
        _loaded = true;
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        IsBusy = true;
        try
        {
            Hostname = await _host.GetHostnameAsync();

            var info = await _host.GetTimeInfoAsync();
            TimedateAvailable = info.TimedatectlAvailable;
            if (info.TimedatectlAvailable)
            {
                LocalTime = info.LocalTime;
                Timezone = info.Timezone;
                NtpActive = info.NtpActive;
                NtpSynced = info.NtpSynced;
                SelectedTimezone = info.Timezone;
            }

            if (Timezones.Count == 0)
            {
                var zones = await _host.ListTimezonesAsync();
                Timezones.Clear();
                foreach (var z in zones) Timezones.Add(z);
                if (SelectedTimezone == null || SelectedTimezone.Length == 0)
                    SelectedTimezone = Timezones.Contains("Asia/Shanghai") ? "Asia/Shanghai" : null;
            }
        }
        catch (Exception ex)
        {
            TimeStatus = "读取主机信息失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    // ------------------------------------------------------------------ 主机名修改

    [RelayCommand]
    private async Task SetHostnameAsync()
    {
        var name = HostnameInput.Trim();
        if (!HostService.IsValidHostname(name))
        {
            HostnameStatus = "主机名不合法（仅字母/数字/点/中划线，63 字符内）。";
            return;
        }
        if (!await Dialogs.ConfirmAsync("修改主机名", $"把主机名从 “{Hostname}” 改为 “{name}”？", okText: "修改"))
            return;
        var err = await _host.SetHostnameAsync(name, SudoAsync);
        if (err != null) HostnameStatus = "修改失败：" + err;
        else
        {
            HostnameStatus = "已修改";
            Hostname = name;
            HostnameInput = "";
            _owner.SetStatus($"主机名已改为 {name}");
        }
    }

    // ------------------------------------------------------------------ 时区 / NTP

    [RelayCommand]
    private async Task ApplyTimezoneAsync()
    {
        var tz = SelectedTimezone;
        if (string.IsNullOrEmpty(tz)) { TimeStatus = "请选择时区。"; return; }
        if (tz == Timezone) { TimeStatus = "时区未变化。"; return; }
        if (!await Dialogs.ConfirmAsync("修改时区", $"把时区从 “{Timezone}” 改为 “{tz}”？", okText: "修改"))
            return;
        IsBusy = true;
        try
        {
            var err = await _host.SetTimezoneAsync(tz, SudoAsync);
            if (err != null) TimeStatus = "修改时区失败：" + err;
            else
            {
                TimeStatus = $"时区已改为 {tz}";
                _owner.SetStatus(TimeStatus);
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ToggleNtpAsync()
    {
        var enable = !NtpActive;
        if (!await Dialogs.ConfirmAsync("网络时间同步（NTP）",
                enable ? "开启 NTP 后，系统时间将自动与网络时间服务器同步。" : "关闭 NTP 后，系统时间将不再自动同步。",
                okText: enable ? "开启" : "关闭"))
            return;
        IsBusy = true;
        try
        {
            var err = await _host.SetNtpAsync(enable, SudoAsync);
            if (err != null) TimeStatus = "设置 NTP 失败：" + err;
            else
            {
                TimeStatus = enable ? "NTP 已开启" : "NTP 已关闭";
                _owner.SetStatus(TimeStatus);
                await Task.Delay(600);
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    // ------------------------------------------------------------------ sudo

    /// <summary>sudo 执行：缺密码或密码错误时弹窗补齐重试。成功返回 null，失败返回错误信息。</summary>
    private async Task<string?> SudoAsync(string command)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var r = await _session.RunAsync(
                    _session.WrapSudoShell(command), TimeSpan.FromSeconds(90));
                if (r.ExitCode == 0) return null;
                var err = (r.Output + " " + r.Error).Trim();
                if (!IsSudoPasswordError(err)) return err;
                _session.SudoPassword = null;
            }
            catch (SudoPasswordRequiredException) { /* 继续弹窗 */ }
            catch (Exception ex)
            {
                return ex.Message;
            }

            var (ok, pw) = await Dialogs.InputAsync(
                "sudo 密码",
                $"用户 {_session.Profile.Username} 需要修改主机设置，请输入其密码：",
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
}
