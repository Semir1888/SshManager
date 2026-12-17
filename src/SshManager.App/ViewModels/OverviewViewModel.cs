using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core.Helpers;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

public partial class OverviewViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly SystemInfoService _info;
    private readonly MainWindowViewModel _owner;
    private DispatcherTimer? _timer;

    /// <summary>秒级走表定时器：让“服务器时间”每秒前进，无需每次都发 SSH 命令。</summary>
    private DispatcherTimer? _clockTimer;

    /// <summary>最近一次校准得到的服务器时刻（UTC，对应 epoch 秒）与本机取回时刻。</summary>
    private DateTime _serverEpochUtc = DateTime.MinValue;
    private DateTime _clockFetchedAt = DateTime.MinValue;
    private TimeZoneInfo? _serverTz;
    private string _serverTzId = "";
    private int _clockTicks;
    private bool _clockSyncing;

    [ObservableProperty] private string _os = "—";
    [ObservableProperty] private string _kernel = "—";
    [ObservableProperty] private string _arch = "—";
    [ObservableProperty] private string _hostname = "—";
    [ObservableProperty] private string _lanIp = "—";
    [ObservableProperty] private string _uptime = "—";
    [ObservableProperty] private string _bootTime = "—";
    [ObservableProperty] private string _cpuModel = "—";

    /// <summary>服务器实时时间（按服务器时区显示，每秒走表）。</summary>
    [ObservableProperty] private string _serverTime = "—";
    /// <summary>服务器时区展示文本（中文名 + IANA ID）。</summary>
    [ObservableProperty] private string _serverTimezoneText = "";

    [ObservableProperty] private double _cpuPercent = -1;
    [ObservableProperty] private string _cpuText = "—";
    [ObservableProperty] private double _memPercent = -1;
    [ObservableProperty] private string _memPercentText = "—";
    [ObservableProperty] private string _memText = "—";
    [ObservableProperty] private double _diskPercent = -1;
    [ObservableProperty] private string _diskPercentText = "—";
    [ObservableProperty] private string _diskText = "—";

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _autoRefresh;
    [ObservableProperty] private string _updatedText = "";

    public OverviewViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _info = new SystemInfoService(session);
        _ = LoadAsync();
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    partial void OnAutoRefreshChanged(bool value)
    {
        if (value)
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _timer.Tick += async (_, _) =>
                {
                    if (!IsLoading) await LoadAsync();
                };
            }
            _timer.Start();
        }
        else
        {
            _timer?.Stop();
        }
    }

    private async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        try
        {
            var s = await _info.GetSnapshotAsync();
            Os = Dash(s.Os);
            Kernel = Dash(s.Kernel);
            Arch = Dash(s.Arch);
            Hostname = Dash(s.Hostname);
            LanIp = Dash(s.LanIp);
            Uptime = Dash(s.Uptime);
            BootTime = string.IsNullOrWhiteSpace(s.BootTime) ? "—" : $"开机于 {s.BootTime}";
            CpuModel = Dash(s.CpuModel);

            ApplyServerClock(s.ServerEpochSeconds, s.ServerTimezone);

            CpuPercent = s.CpuUsagePercent ?? -1;
            CpuText = s.CpuUsagePercent is > 0 ? s.CpuUsagePercent.Value.ToString("0.0") + " %" : "—";

            var memUsed = s.MemTotalBytes - s.MemAvailableBytes;
            MemPercent = s.MemUsedPercent ?? -1;
            MemPercentText = s.MemUsedPercent is >= 0 ? s.MemUsedPercent.Value.ToString("0.0") + " %" : "—";
            MemText = s.MemTotalBytes > 0
                ? $"{UnixPath.HumanSize(memUsed)} / {UnixPath.HumanSize(s.MemTotalBytes)}"
                : "—";

            DiskPercent = s.DiskUsedPercent ?? -1;
            DiskPercentText = s.DiskUsedPercent is >= 0 ? s.DiskUsedPercent.Value.ToString("0.0") + " %" : "—";
            DiskText = s.DiskTotalBytes > 0
                ? $"{UnixPath.HumanSize(s.DiskUsedBytes)} / {UnixPath.HumanSize(s.DiskTotalBytes)}"
                : "—";

            UpdatedText = "更新于 " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex)
        {
            UpdatedText = "刷新失败：" + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static string Dash(string s) => string.IsNullOrWhiteSpace(s) ? "—" : s;

    public void Cleanup()
    {
        _timer?.Stop();
        _timer = null;
        _clockTimer?.Stop();
        _clockTimer = null;
    }

    // ------------------------------------------------------------------ 服务器实时时间

    /// <summary>把校准结果（epoch 秒 + 时区 ID）落地，并启动秒级走表。</summary>
    private void ApplyServerClock(long epochSeconds, string timezoneId)
    {
        if (epochSeconds <= 0) return;
        _serverEpochUtc = DateTimeOffset.FromUnixTimeSeconds(epochSeconds).UtcDateTime;
        _clockFetchedAt = DateTime.Now;
        if (timezoneId != _serverTzId || _serverTz == null)
        {
            _serverTzId = timezoneId;
            _serverTz = TryFindTz(timezoneId);
            ServerTimezoneText = FormatTimezoneText(timezoneId);
        }
        StartClockTimer();
        UpdateServerTimeText();
    }

    private void StartClockTimer()
    {
        if (_clockTimer != null)
        {
            if (!_clockTimer.IsEnabled) _clockTimer.Start();
            return;
        }
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += OnClockTick;
        _clockTimer.Start();
    }

    private async void OnClockTick(object? sender, EventArgs e)
    {
        UpdateServerTimeText();

        // 开启自动刷新时每 5s 全量快照已顺带校准；未开启则每 30s 轻量校准一次，
        // 修正本机走表漂移/休眠恢复造成的偏差。
        if (AutoRefresh || ++_clockTicks < 30 || _clockSyncing) return;
        _clockTicks = 0;
        _clockSyncing = true;
        try
        {
            var (epoch, tz) = await _info.GetServerClockAsync();
            if (epoch > 0)
                ApplyServerClock(epoch, tz.Length > 0 ? tz : _serverTzId);
        }
        catch
        {
            // 校准失败不打扰用户：继续本地走表，下轮再试
        }
        finally
        {
            _clockSyncing = false;
        }
    }

    /// <summary>服务器时刻 = 校准时刻 + 本机流逝时间；按服务器时区（未知则 UTC）换算显示。</summary>
    private void UpdateServerTimeText()
    {
        if (_serverEpochUtc == DateTime.MinValue) return;
        var nowUtc = _serverEpochUtc + (DateTime.Now - _clockFetchedAt);
        var local = _serverTz == null ? nowUtc : TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _serverTz);
        ServerTime = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static TimeZoneInfo? TryFindTz(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch { return null; }
    }

    private static string FormatTimezoneText(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var zh = TimezoneNames.Lookup(id);
        return zh.Length > 0 ? $"{zh}（{id}）" : id;
    }

    /// <summary>快捷命令按钮：跳转到命令台执行。</summary>
    [RelayCommand]
    private void QuickRun(string? command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            _owner.RunInConsole(command);
    }
}
