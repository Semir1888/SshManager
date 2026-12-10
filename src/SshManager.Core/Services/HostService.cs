using System.Text.RegularExpressions;
using SshManager.Core.Helpers;

namespace SshManager.Core.Services;

/// <summary>主机管理：主机名（hostnamectl）与时区设置；时间/NTP 状态与配置见 <see cref="NtpService"/>。</summary>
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

    // ------------------------------------------------------------------ 时区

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

    private static string Q(string s) => UnixPath.ShellQuote(s);
}
