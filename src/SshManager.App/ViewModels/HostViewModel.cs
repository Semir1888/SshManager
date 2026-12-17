using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>
/// 系统设置-主机子页：主机名（hostnamectl）+ 时间/时区/手动设时 +
/// NTP/SNTP（客户端开关与配置、服务端 chrony allow）。
/// 页面可见时每秒走表、每 5 秒轮询一次服务端状态；按钮启用/禁用随状态实时联动。
/// </summary>
public partial class HostViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;
    private readonly HostService _host;
    private readonly NtpService _ntp;
    private bool _loaded;
    private bool _tabVisible;
    private DispatcherTimer? _timer;
    private int _tick;
    private bool _pollInFlight;
    private NtpBackend _backend = NtpBackend.None;

    /// <summary>最近一次轮询得到的服务器墙钟时间与取回时刻（本地走表用）。</summary>
    private DateTime _serverWall = DateTime.MinValue;
    private DateTime _fetchedAt = DateTime.MinValue;

    public HostViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _host = new HostService(session);
        _ntp = new NtpService(session);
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
    [ObservableProperty] private bool _chronyInstalled;
    [ObservableProperty] private string _backendText = "—";
    [ObservableProperty] private string _ntpSourceText = "—";
    [ObservableProperty] private string _timeStatus = "";
    [ObservableProperty] private bool _isBusy;

    // 手动设置系统时间
    [ObservableProperty] private string _manualTimeInput = "";
    [ObservableProperty] private string _manualTimeStatus = "";

    // 时区选择（中英文 + 偏移，支持筛选）
    [ObservableProperty] private string _tzFilter = "";
    [ObservableProperty] private TimezoneItem? _selectedTimezoneItem;
    private List<TimezoneItem> _allTimezones = new();
    public ObservableCollection<TimezoneItem> Timezones { get; } = new();

    // ------------------------------------------------------------------ NTP 客户端配置

    /// <summary>同步源服务器数量上限（与 Apply 校验一致）。</summary>
    private const int MaxNtpServers = 6;

    /// <summary>待应用的同步源服务器列表（点“应用”后才写入服务器配置）。</summary>
    public ObservableCollection<NtpServerItemViewModel> NtpServers { get; } = new();

    [ObservableProperty] private string _newNtpServerInput = "";
    [ObservableProperty] private string _clientConfigText = "";
    [ObservableProperty] private string _serverListHint = "";

    public bool HasNtpServers => NtpServers.Count > 0;
    public bool HasServerListHint => ServerListHint.Length > 0;
    public bool CanAddNtpServer => !IsBusy;

    // ------------------------------------------------------------------ NTP 服务端（chrony allow）

    [ObservableProperty] private bool _serveSupported;
    [ObservableProperty] private bool _serveEnabled;
    [ObservableProperty] private bool _serveManagedByApp;
    [ObservableProperty] private bool _chronyRunning;
    [ObservableProperty] private string _serveAllowInput = "";
    [ObservableProperty] private string _serveHint = "";
    [ObservableProperty] private string _serveStatus = "未检测";

    // ------------------------------------------------------------------ 计算属性（状态驱动 UI）

    public string NtpText => NtpActive ? "已开启" : "已关闭";
    public string SyncText => NtpSynced ? "已同步" : (NtpActive ? "同步中…" : "未同步");
    public string TimezoneDisplay => Timezone.Length == 0 ? "—"
        : TimezoneDisplayText(Timezone);

    /// <summary>NTP 开关在开启状态时，关掉它会同时停掉对局域网的服务，需要提示。</summary>
    public bool ServeAlsoStops => ServeEnabled && NtpActive && _backend == NtpBackend.Chrony;

    /// <summary>手动改时间只在 NTP 关闭时可用（timedatectl set-time 的硬性要求）。</summary>
    public bool CanSetManualTime => TimedateAvailable && !NtpActive && !IsBusy;
    public string ManualTimeHint => NtpActive ? "NTP 同步开启时无法手动修改时间——请先关闭 NTP 同步。" : "";

    /// <summary>NTP 同步总开关是否可点。</summary>
    public bool CanToggleNtp => TimedateAvailable && !IsBusy;
    public bool CanApplyNtpServers => TimedateAvailable && !IsBusy;
    public bool CanToggleServe => ServeSupported && !IsBusy;
    public bool CanApplyTimezone => TimedateAvailable && !IsBusy && SelectedTimezoneItem != null;

    /// <summary>设置列表操作提示并联动可见性。</summary>
    private void SetServerListHint(string text)
    {
        ServerListHint = text;
        OnPropertyChanged(nameof(HasServerListHint));
    }

    public string ServeToggleText => ServeEnabled ? "关闭服务端" : "开启服务端";

    partial void OnNtpActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(NtpText));
        OnPropertyChanged(nameof(CanSetManualTime));
        OnPropertyChanged(nameof(ManualTimeHint));
        OnPropertyChanged(nameof(ServeAlsoStops));
    }

    partial void OnNtpSyncedChanged(bool value) => OnPropertyChanged(nameof(SyncText));
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSetManualTime));
        OnPropertyChanged(nameof(CanToggleNtp));
        OnPropertyChanged(nameof(CanApplyNtpServers));
        OnPropertyChanged(nameof(CanToggleServe));
        OnPropertyChanged(nameof(CanApplyTimezone));
        OnPropertyChanged(nameof(CanAddNtpServer));
    }

    partial void OnSelectedTimezoneItemChanged(TimezoneItem? value)
        => OnPropertyChanged(nameof(CanApplyTimezone));

    partial void OnServeEnabledChanged(bool value) => OnPropertyChanged(nameof(ServeToggleText));

    partial void OnTimedateAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSetManualTime));
        OnPropertyChanged(nameof(CanToggleNtp));
        OnPropertyChanged(nameof(CanApplyNtpServers));
        OnPropertyChanged(nameof(CanApplyTimezone));
    }

    partial void OnServeSupportedChanged(bool value) => OnPropertyChanged(nameof(CanToggleServe));

    private static string TimezoneDisplayText(string id)
    {
        var zh = TimezoneNames.Lookup(id);
        var offset = "";
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
            offset = $"（UTC{FormatOffset(tz.GetUtcOffset(DateTimeOffset.UtcNow))}）";
        }
        catch { }
        return zh.Length > 0 ? $"{zh} · {id}{offset}" : id + offset;
    }

    private static string FormatOffset(TimeSpan o)
    {
        var sign = o >= TimeSpan.Zero ? "+" : "-";
        var a = o.Duration();
        return $"{sign}{a.Hours:D2}:{a.Minutes:D2}";
    }

    // ------------------------------------------------------------------ 生命周期 / 轮询

    internal void Cleanup()
    {
        _tabVisible = false;
        _timer?.Stop();
        _timer = null;
    }

    /// <summary>子 Tab 可见性变化（进入/离开主机页或系统设置页）。</summary>
    internal void SetTabVisible(bool visible)
    {
        _tabVisible = visible;
        if (visible)
        {
            _ = ActivateAsync();
            EnsureTimer();
        }
        else
        {
            _timer?.Stop();
        }
    }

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

    private void EnsureTimer()
    {
        if (_timer != null)
        {
            if (!_timer.IsEnabled) _timer.Start();
            return;
        }
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
    }

    private void OnTimerTick()
    {
        // 本地走表：服务器墙钟 + 流逝时间
        if (_serverWall > DateTime.MinValue)
        {
            var elapsed = DateTime.Now - _fetchedAt;
            LocalTime = _serverWall.Add(elapsed).ToString("yyyy-MM-dd HH:mm:ss");
        }

        // 每 5 秒轮询一次服务端状态（忙碌/页面隐藏/timedatectl 不可用时跳过）
        if (++_tick < 5) return;
        _tick = 0;
        if (_tabVisible && !_pollInFlight && !_session.IsConnected) { Cleanup(); return; }
        if (_tabVisible && !_pollInFlight && !IsBusy && TimedateAvailable)
            _ = PollStatusAsync();
    }

    private async Task PollStatusAsync()
    {
        _pollInFlight = true;
        try
        {
            var st = await _ntp.GetStatusAsync();
            if (st.TimedatectlAvailable)
                ApplyStatus(st, silent: true);
        }
        catch
        {
            // 轮询失败不打扰用户：保留旧值，下轮再试
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    /// <summary>把状态快照应用到界面。</summary>
    private void ApplyStatus(NtpStatus st, bool silent)
    {
        TimedateAvailable = st.TimedatectlAvailable;
        if (!st.TimedatectlAvailable) return;

        Timezone = st.Timezone;
        NtpActive = st.NtpActive;
        NtpSynced = st.NtpSynced;
        ChronyInstalled = st.ChronyInstalled;
        _backend = st.Backend;
        BackendText = st.Backend switch
        {
            NtpBackend.Timesyncd => "systemd-timesyncd",
            NtpBackend.Chrony => "chrony",
            _ => "未运行",
        };
        NtpSourceText = st.Backend == NtpBackend.Chrony
            ? (st.ChronyReference.Length > 0 ? st.ChronyReference : "—")
            : (st.TimesyncdSource.Length > 0 ? st.TimesyncdSource : "—");

        if (st.TimeUSec > 0)
        {
            _serverWall = ParseServerWall(st.TimeUSec, st.Timezone);
            _fetchedAt = DateTime.Now;
            LocalTime = _serverWall.ToString("yyyy-MM-dd HH:mm:ss");
        }
        else if (st.LocalTime.Length > 0)
        {
            LocalTime = st.LocalTime;
        }
        OnPropertyChanged(nameof(TimezoneDisplay));
        if (!silent) TimeStatus = "";
    }

    private static DateTime ParseServerWall(long usec, string timezoneId)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(usec / 1000).UtcDateTime;
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        }
        catch
        {
            return utc;
        }
    }

    private async Task ReloadAsync()
    {
        IsBusy = true;
        try
        {
            Hostname = await _host.GetHostnameAsync();

            var st = await _ntp.GetStatusAsync();
            ApplyStatus(st, silent: false);
            if (!st.TimedatectlAvailable)
            {
                TimeStatus = "服务器没有 timedatectl（非 systemd 或极老系统）。";
                return;
            }

            // 时区列表（只加载一次）
            if (_allTimezones.Count == 0)
            {
                var zones = await _host.ListTimezonesAsync();
                _allTimezones = TimezoneNames.BuildItems(zones);
                ApplyTzFilter();
                SelectedTimezoneItem = _allTimezones.FirstOrDefault(t => t.Id == Timezone)
                                       ?? _allTimezones.FirstOrDefault(t => t.Id == "Asia/Shanghai");
            }
            else
            {
                SelectedTimezoneItem = _allTimezones.FirstOrDefault(t => t.Id == Timezone) ?? SelectedTimezoneItem;
            }

            await LoadNtpConfigAsync();
        }
        catch (Exception ex)
        {
            TimeStatus = "读取主机信息失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>加载 NTP 客户端配置与服务端状态。</summary>
    private async Task LoadNtpConfigAsync()
    {
        try
        {
            var (client, serve) = await _ntp.GetConfigAsync(_backend, _backend == NtpBackend.Chrony);
            NtpServers.Clear();
            foreach (var s in client.Servers)
                NtpServers.Add(new NtpServerItemViewModel(s, this));
            OnPropertyChanged(nameof(HasNtpServers));
            SetServerListHint("");
            ClientConfigText = client.Servers.Count > 0
                ? $"当前源：{string.Join("、", client.Servers)}（{client.SourceText}）"
                : $"当前未自定义同步源（{client.SourceText}）";
            ServeSupported = serve.Supported;
            ServeEnabled = serve.Enabled;
            ServeManagedByApp = serve.ManagedByApp;
            ChronyRunning = serve.ChronyRunning;
            ServeHint = serve.Hint;
            ServeAllowInput = serve.ManagedByApp ? string.Join(' ', serve.AllowedNets) : "";
            ServeStatus = !serve.Supported ? "不可用"
                : serve.Enabled ? $"已开启（allow {string.Join(" ", serve.AllowedNets)}）"
                : "已关闭";
            OnPropertyChanged(nameof(ServeAlsoStops));
        }
        catch (Exception ex)
        {
            ClientConfigText = "读取 NTP 配置失败：" + ex.Message;
        }
    }

    // ------------------------------------------------------------------ 时区筛选

    partial void OnTzFilterChanged(string value) => ApplyTzFilter();

    private void ApplyTzFilter()
    {
        var f = (TzFilter ?? "").Trim();
        Timezones.Clear();
        foreach (var t in _allTimezones)
        {
            if (f.Length == 0 || t.Matches(f))
                Timezones.Add(t);
        }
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

    // ------------------------------------------------------------------ 修改时区

    [RelayCommand]
    private async Task ApplyTimezoneAsync()
    {
        var item = SelectedTimezoneItem;
        if (item == null) { TimeStatus = "请选择时区。"; return; }
        if (item.Id == Timezone) { TimeStatus = "时区未变化。"; return; }
        if (!await Dialogs.ConfirmAsync("修改时区",
                $"把时区从 “{TimezoneDisplayText(Timezone)}” 改为 “{item}”？", okText: "修改"))
            return;
        IsBusy = true;
        try
        {
            var err = await _host.SetTimezoneAsync(item.Id, SudoAsync);
            if (err != null) TimeStatus = "修改时区失败：" + err;
            else
            {
                TimeStatus = $"时区已改为 {item.Id}";
                _owner.SetStatus(TimeStatus);
                await PollStatusAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------ 手动设置系统时间

    [RelayCommand]
    private void FillLocalTime() => ManualTimeInput = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [RelayCommand]
    private async Task ApplyManualTimeAsync()
    {
        if (NtpActive)
        {
            ManualTimeStatus = "NTP 同步开启中，无法手动修改时间——请先关闭 NTP 同步。";
            return;
        }
        var input = (ManualTimeInput ?? "").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(input, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$")
            || !DateTime.TryParseExact(input, "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var t)
            || t.Year < 2000 || t.Year > 2100)
        {
            ManualTimeStatus = "时间格式不正确，应为 2026-12-10 15:30:00 这样的完整日期时间。";
            return;
        }
        if (!await Dialogs.ConfirmAsync("修改系统时间",
                $"把服务器时间设置为 {input}？\n修改立即生效，可能影响依赖时间的业务（证书校验、定时任务等）。",
                danger: true, okText: "设置"))
            return;
        IsBusy = true;
        try
        {
            var err = await _ntp.SetSystemTimeAsync(t, SudoAsync);
            if (err != null) ManualTimeStatus = "设置失败：" + err;
            else
            {
                ManualTimeStatus = $"系统时间已设置为 {input}";
                _owner.SetStatus(ManualTimeStatus);
                await PollStatusAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------ NTP 开关 / 配置

    [RelayCommand]
    private async Task ToggleNtpAsync()
    {
        var enable = !NtpActive;
        var extra = !enable && ServeAlsoStops
            ? "\n注意：NTP 服务端依赖 chrony 运行，关闭同步后对局域网的时间服务也会停止。"
            : "";
        if (!await Dialogs.ConfirmAsync("网络时间同步（NTP）",
                (enable
                    ? "开启 NTP 后，系统时间将自动与网络时间服务器同步。"
                    : "关闭 NTP 后，系统时间将不再自动同步。") + extra,
                okText: enable ? "开启" : "关闭"))
            return;
        IsBusy = true;
        try
        {
            var err = await _ntp.SetNtpEnabledAsync(enable, SudoAsync);
            if (err != null) TimeStatus = "设置 NTP 失败：" + err;
            else
            {
                TimeStatus = enable ? "NTP 已开启" : "NTP 已关闭";
                _owner.SetStatus(TimeStatus);
                await Task.Delay(800); // 等服务切换
                await PollStatusAsync();
                await LoadNtpConfigAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyNtpServersAsync()
    {
        var servers = NtpServers.Select(i => i.Host).ToList();
        var backendName = _backend == NtpBackend.Chrony ? "chrony" : "systemd-timesyncd";
        var msg = servers.Count > 0
            ? $"把同步源设置为：{string.Join("、", servers)}？\n（经 {backendName} 生效，会重启对应服务）"
            : "清空同步源将删除本工具写入的配置，恢复发行版默认 NTP 源。\n继续？";
        if (servers.Count > MaxNtpServers)
        {
            TimeStatus = $"NTP 服务器最多 {MaxNtpServers} 个。";
            return;
        }
        if (!await Dialogs.ConfirmAsync(servers.Count > 0 ? "应用 NTP 客户端配置" : "恢复默认 NTP 源",
                msg, okText: servers.Count > 0 ? "应用" : "恢复"))
            return;
        IsBusy = true;
        try
        {
            var err = _backend == NtpBackend.Chrony
                ? await _ntp.ApplyChronyServersAsync(servers, SudoAsync)
                : await _ntp.ApplyTimesyncdServersAsync(servers, SudoAsync);
            if (err != null) TimeStatus = "应用失败：" + err;
            else
            {
                TimeStatus = servers.Count > 0
                    ? $"NTP 同步源已应用（{backendName}）"
                    : "已恢复发行版默认 NTP 源";
                _owner.SetStatus(TimeStatus);
                await Task.Delay(800);
                await PollStatusAsync();
                await LoadNtpConfigAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------ 同步源列表增删

    /// <summary>
    /// 添加服务器：参数为空 = 取输入框内容（支持空格/逗号分隔批量添加）；
    /// 快捷预设按钮直接传域名。只改本地列表，点“应用”后才写入配置。
    /// </summary>
    [RelayCommand]
    private void AddNtpServer(string? candidate)
    {
        var fromInput = string.IsNullOrWhiteSpace(candidate);
        var text = (fromInput ? NewNtpServerInput : candidate) ?? "";
        var hosts = NtpService.ParseHostList(text);
        if (hosts.Count == 0)
        {
            SetServerListHint(text.Trim().Length == 0 ? "" : "未输入有效的服务器（应为域名或 IP）。");
            if (fromInput) NewNtpServerInput = "";
            return;
        }

        var added = 0;
        var dup = 0;
        var limitHit = false;
        foreach (var host in hosts)
        {
            if (NtpServers.Any(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                dup++;
                continue;
            }
            if (NtpServers.Count >= MaxNtpServers)
            {
                limitHit = true;
                break;
            }
            NtpServers.Add(new NtpServerItemViewModel(host, this));
            added++;
        }

        if (limitHit) SetServerListHint($"最多配置 {MaxNtpServers} 个同步源服务器。");
        else if (added > 0) SetServerListHint("");
        else if (dup > 0) SetServerListHint("该服务器已在列表中。");

        OnPropertyChanged(nameof(HasNtpServers));
        if (fromInput) NewNtpServerInput = "";
    }

    /// <summary>从待应用列表移除一台服务器（点“应用”后才生效到服务器）。</summary>
    internal void RemoveNtpServerItem(NtpServerItemViewModel item)
    {
        NtpServers.Remove(item);
        SetServerListHint("");
        OnPropertyChanged(nameof(HasNtpServers));
    }

    // ------------------------------------------------------------------ NTP 服务端

    [RelayCommand]
    private async Task ToggleServeAsync()
    {
        if (ServeEnabled)
        {
            if (!await Dialogs.ConfirmAsync("关闭 NTP 服务端",
                    "关闭后局域网设备将无法再从本机同步时间（本机作为客户端不受影响）。",
                    okText: "关闭"))
                return;
            IsBusy = true;
            try
            {
                var keepClient = NtpActive && _backend == NtpBackend.Chrony;
                var err = await _ntp.DisableServeAsync(keepClient, SudoAsync);
                if (err != null) TimeStatus = "关闭服务端失败：" + err;
                else
                {
                    TimeStatus = "NTP 服务端已关闭";
                    _owner.SetStatus(TimeStatus);
                    if (!keepClient && !NtpActive)
                        await _ntp.SetNtpEnabledAsync(false, SudoAsync);
                    await Task.Delay(800);
                    await PollStatusAsync();
                    await LoadNtpConfigAsync();
                }
            }
            finally
            {
                IsBusy = false;
            }
            return;
        }

        // 开启：解析网段（空 = 全部放行，需二次确认）
        var nets = NtpService.ParseHostList(ServeAllowInput)
            .Where(n => NtpService.IsCidrOrIp(n)).ToList();
        var netText = nets.Count == 0 ? "全部网段（不限制来源）" : string.Join("、", nets);
        if (!await Dialogs.ConfirmAsync("开启 NTP 服务端",
                $"允许 {netText} 的设备通过 NTP/SNTP（UDP 123）从本机同步时间？\n" +
                "开启需要 chrony 运行（本机也会同时保持网络对时）。",
                okText: "开启"))
            return;
        if (nets.Count == 0
            && !await Dialogs.ConfirmAsync("安全提示",
                "未填写网段 = 对所有来源开放 UDP 123。建议只允许内网网段（如 192.168.1.0/24）。仍要继续？",
                danger: true, okText: "继续"))
            return;
        IsBusy = true;
        try
        {
            var err = await _ntp.EnableServeAsync(nets, SudoAsync);
            if (err != null) TimeStatus = "开启服务端失败：" + err;
            else
            {
                TimeStatus = $"NTP 服务端已开启（{netText}）";
                _owner.SetStatus(TimeStatus);
                await Task.Delay(1200); // 等 chrony 启停切换
                await PollStatusAsync();
                await LoadNtpConfigAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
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
