using System.Text.RegularExpressions;
using SshManager.Core.Helpers;
using SshManager.Core.Models;

namespace SshManager.Core.Services;

/// <summary>主机管理：主机名（hostnamectl）与时间/时区/NTP（timedatectl）。</summary>
public sealed partial class HostService(SshSession session)
{
    private readonly SshSession _s = session;

    // ------------------------------------------------------------------ 主机名

    public async Task<string> GetHostnameAsync(CancellationToken ct = default)
    {
        var r = await _s.RunAsync("hostname", TimeSpan.FromSeconds(10), ct);
        return r.Output.Trim();
    }

    /// <summary>校验主机名字符集（RFC 1123 子集）。</summary>
    public static bool IsValidHostname(string name) =>
        Regex.IsMatch(name ?? "", @"^[a-zA-Z0-9][a-zA-Z0-9.-]{0,62}$");

    public Task<string?> SetHostnameAsync(
        string name, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
        => sudoRun($"hostnamectl set-hostname {Q(name)}");

    // ------------------------------------------------------------------ 时间 / 时区 / NTP

    /// <summary>读取 timedatectl 状态（不可用时返回 TimedatectlAvailable=false）。</summary>
    public async Task<HostTimeInfo> GetTimeInfoAsync(CancellationToken ct = default)
    {
        var r = await _s.RunAsync(
            "LC_ALL=C timedatectl show -p Timezone -p NTP -p NTPSynchronized -p TimeUSec --value 2>/dev/null",
            TimeSpan.FromSeconds(15), ct);
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.Output))
            return new HostTimeInfo { TimedatectlAvailable = false };

        var lines = r.Output.Split('\n', StringSplitOptions.TrimEntries);
        string At(int i) => i < lines.Length ? lines[i] : "";

        return new HostTimeInfo
        {
            TimedatectlAvailable = true,
            Timezone = At(0),
            NtpActive = At(1).Equals("yes", StringComparison.OrdinalIgnoreCase),
            NtpSynced = At(2).Equals("yes", StringComparison.OrdinalIgnoreCase),
            LocalTime = ParseTimeUsec(At(3)),
        };
    }

    /// <summary>timedatectl 的 TimeUSec 形如 "1730853600000000"（微秒）；转为本地时间文本。</summary>
    private static string ParseTimeUsec(string usec)
    {
        if (!long.TryParse(usec, out var us) || us <= 0) return "";
        try
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(us / 1000)
                .ToLocalTime();
            return local.ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch
        {
            return "";
        }
    }

    /// <summary>全部可用时区（Area/City）。</summary>
    public async Task<List<string>> ListTimezonesAsync(CancellationToken ct = default)
    {
        var r = await _s.RunAsync("LC_ALL=C timedatectl list-timezones 2>/dev/null",
            TimeSpan.FromSeconds(15), ct);
        return r.ExitCode == 0
            ? r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length > 0).ToList()
            : new List<string>();
    }

    public Task<string?> SetTimezoneAsync(
        string timezone, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
        => sudoRun($"timedatectl set-timezone {Q(timezone)}");

    public Task<string?> SetNtpAsync(
        bool enabled, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
        => sudoRun($"timedatectl set-ntp {(enabled ? "true" : "false")}");

    private static string Q(string s) => UnixPath.ShellQuote(s);
}
