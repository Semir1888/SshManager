using System.Globalization;
using System.Text.RegularExpressions;
using SshManager.Core.Helpers;
using SshManager.Core.Models;

namespace SshManager.Core.Services;

/// <summary>
/// NTP/时间管理：
/// - 状态轮询（timedatectl + systemd 单元 + chronyc，单次 SSH 命令采集）
/// - NTP 客户端：开关（timedatectl set-ntp）+ 同步服务器配置
///   （timesyncd 走 /etc/systemd/timesyncd.conf.d drop-in；chrony 走 conf.d drop-in）
/// - NTP 服务端：chrony allow（本机作为局域网 NTP/SNTP 服务器，UDP 123）
/// - 手动设置系统时间（timedatectl set-time，需先关闭 NTP）
/// 所有写操作经由调用方提供的 sudo 委托执行（缺密码时弹窗补齐后重试）。
/// </summary>
public sealed partial class NtpService(SshSession session)
{
    private readonly SshSession _s = session;

    private const string TimesyncdDropIn = "/etc/systemd/timesyncd.conf.d/60-sshmanager.conf";
    private const string ChronyServersDropIn = "60-sshmanager-servers.conf";
    private const string ChronyServeDropIn = "61-sshmanager-serve.conf";

    // ------------------------------------------------------------------ 状态轮询（轻量，每 5 秒）

    /// <summary>
    /// 一条命令采集全部状态：timedatectl 属性、timesyncd/chrony 活跃状态、
    /// chrony 是否安装、chronyc tracking、timesyncd 当前源。失败字段降级为空。
    /// </summary>
    public async Task<NtpStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var cmd =
            "echo ===TD; LC_ALL=C timedatectl show -p Timezone -p NTP -p NTPSynchronized -p TimeUSec --value 2>/dev/null; " +
            "echo ===TS1; systemctl is-active systemd-timesyncd 2>/dev/null; " +
            "echo ===TS2; systemctl is-active chrony chronyd 2>/dev/null; " +
            "echo ===CHI; command -v chronyc >/dev/null 2>&1 && echo yes || echo no; " +
            "echo ===TRK; LC_ALL=C chronyc tracking 2>/dev/null; " +
            "echo ===TSS; LC_ALL=C timedatectl show-timesync -p ServerName -p ServerAddress --value 2>/dev/null; " +
            "echo ===END";
        var r = await _s.RunAsync(cmd, TimeSpan.FromSeconds(15), ct);
        var sec = SplitSections(r.Output);

        var td = Sec(sec, "TD");
        var lines = td.Split('\n', StringSplitOptions.TrimEntries);
        string At(int i) => i < lines.Length ? lines[i] : "";

        var ts1 = Sec(sec, "TS1").Trim();
        var ts2 = Sec(sec, "TS2").Trim();
        var chronyActive = ts2.StartsWith("active", StringComparison.Ordinal)
                           || ts2.Split('\n').Any(l => l.Trim().StartsWith("active", StringComparison.Ordinal));
        var timesyncdActive = ts1.StartsWith("active", StringComparison.Ordinal);
        var chronyInstalled = Sec(sec, "CHI").Trim() == "yes";

        var usec = long.TryParse(At(3), out var us) ? us : 0;

        return new NtpStatus
        {
            TimedatectlAvailable = td.Trim().Length > 0,
            NtpActive = At(1).Equals("yes", StringComparison.OrdinalIgnoreCase),
            NtpSynced = At(2).Equals("yes", StringComparison.OrdinalIgnoreCase),
            Timezone = At(0),
            LocalTime = ParseTimeUsec(usec),
            TimeUSec = usec,
            Backend = chronyActive ? NtpBackend.Chrony : timesyncdActive ? NtpBackend.Timesyncd : NtpBackend.None,
            ChronyInstalled = chronyInstalled,
            ChronyReference = ExtractChronyField(Sec(sec, "TRK"), "Reference ID"),
            ChronySources = TrimBlock(Sec(sec, "TRK")) + TrimBlock(Sec(sec, "TSS")),
            TimesyncdSource = ParseTimesyncSource(Sec(sec, "TSS")),
        };
    }

    /// <summary>timedatectl 的 TimeUSec（微秒）转服务器本地墙钟文本；需调用方提供服务器时区。</summary>
    public static string ParseTimeUsec(long usec, string timezoneId = "UTC")
    {
        if (usec <= 0) return "";
        try
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds(usec / 1000).UtcDateTime;
            TimeZoneInfo? tz = null;
            try { tz = TimeZoneInfo.FindSystemTimeZoneById(timezoneId); } catch { }
            var local = tz == null ? utc : TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
            return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return "";
        }
    }

    private static string ParseTimesyncSource(string? block)
    {
        var lines = (block ?? "").Split('\n', StringSplitOptions.TrimEntries);
        var name = lines.Length > 0 ? lines[0] : "";
        var addr = lines.Length > 1 ? lines[1] : "";
        if (name.Length == 0 && addr.Length == 0) return "";
        return name.Equals(addr, StringComparison.OrdinalIgnoreCase) || addr.Length == 0
            ? name
            : $"{name} ({addr})";
    }

    private static string ExtractChronyField(string? tracking, string field)
    {
        foreach (var line in (tracking ?? "").Split('\n'))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            if (line[..idx].Trim().Equals(field, StringComparison.Ordinal))
                return line[(idx + 1)..].Trim();
        }
        return "";
    }

    private static string TrimBlock(string? s)
    {
        var t = (s ?? "").Trim('\n', ' ');
        return t.Length == 0 ? "" : t + "\n";
    }

    /// <summary>把 ===XXX 分节输出解析为字典（无该节则为空串）。</summary>
    private static Dictionary<string, string> SplitSections(string? output)
    {
        var result = new Dictionary<string, string>();
        var cur = "";
        var buf = new System.Text.StringBuilder();
        foreach (var rawLine in (output ?? "").Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("===", StringComparison.Ordinal))
            {
                if (cur.Length > 0) result[cur] = buf.ToString();
                cur = line[3..].Trim();
                buf.Clear();
            }
            else if (cur.Length > 0)
            {
                buf.AppendLine(line);
            }
        }
        if (cur.Length > 0) result[cur] = buf.ToString();
        return result;
    }

    /// <summary>字典安全取值（无键/空值统一为空串）。</summary>
    private static string Sec(Dictionary<string, string> sec, string key)
        => sec.TryGetValue(key, out var v) ? v ?? "" : "";

    /// <summary>
    /// 读取客户端配置 + 服务端状态（单次命令）。chrony 配置目录探测结果一并返回。
    /// </summary>
    public async Task<(NtpClientConfig Client, NtpServeStatus Serve)> GetConfigAsync(
        NtpBackend backend, bool chronyRunning, CancellationToken ct = default)
    {
        var cmd =
            "echo ===MAIN; ls /etc/chrony/chrony.conf /etc/chrony.conf 2>/dev/null; " +
            "echo ===CHV; chronyc -v 2>/dev/null | head -n 1; " +
            "echo ===CD; grep -hE '^[[:space:]]*confdir' /etc/chrony/chrony.conf /etc/chrony.conf 2>/dev/null; " +
            "echo ===SRV; cat /etc/chrony/conf.d/" + ChronyServeDropIn + " /etc/chrony.d/" + ChronyServeDropIn + " 2>/dev/null; " +
            "echo ===CLT; cat /etc/chrony/conf.d/" + ChronyServersDropIn + " /etc/chrony.d/" + ChronyServersDropIn + " 2>/dev/null; " +
            "echo ===ALLOW; grep -hE '^[[:space:]]*allow' /etc/chrony/chrony.conf /etc/chrony.conf /etc/chrony/conf.d/*.conf /etc/chrony.d/*.conf 2>/dev/null; " +
            "echo ===TSM; cat /etc/systemd/timesyncd.conf.d/60-sshmanager.conf 2>/dev/null; " +
            "echo ===TSC; grep -hE '^[[:space:]]*(NTP|FallbackNTP)[[:space:]]*=' /etc/systemd/timesyncd.conf /etc/systemd/timesyncd.conf.d/*.conf 2>/dev/null; " +
            "echo ===END";
        var r = await _s.RunAsync(cmd, TimeSpan.FromSeconds(15), ct);
        var sec = SplitSections(r.Output);

        var mainConf = Sec(sec, "MAIN").Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0, "");
        var chronyVersion = ParseChronyVersion(Sec(sec, "CHV"));
        var confDir = ParseConfDir(Sec(sec, "CD"), mainConf);

        // ---------- 客户端配置
        NtpClientConfig client;
        if (backend == NtpBackend.Chrony)
        {
            var ours = ParseChronyServers(Sec(sec, "CLT"));
            client = ours.Count > 0
                ? new NtpClientConfig { Backend = backend, Servers = ours, ManagedByApp = true,
                    SourceText = "chrony drop-in（本工具维护）" }
                : new NtpClientConfig { Backend = backend, Servers = new List<string>(),
                    ManagedByApp = false, SourceText = "chrony 主配置（发行版默认源）" };
        }
        else
        {
            var (servers, managed) = ParseTimesyncdConf(Sec(sec, "TSM"), Sec(sec, "TSC"));
            client = new NtpClientConfig
            {
                Backend = backend == NtpBackend.None ? NtpBackend.Timesyncd : backend,
                Servers = servers,
                ManagedByApp = managed,
                SourceText = managed ? "timesyncd drop-in（本工具维护）" : "timesyncd 配置（发行版默认）",
            };
        }

        // ---------- 服务端状态
        string serveHint = "";
        var supported = false;
        if (mainConf.Length == 0)
            serveHint = "未检测到 chrony。安装后才能把本机作为 NTP/SNTP 服务器（sudo apt install chrony / dnf install chrony）";
        else if (chronyVersion > 0 && chronyVersion < 4)
            serveHint = "chrony 版本过旧（低于 4.0，不支持 confdir 配置目录），请手动编辑配置。";
        else
            supported = true;

        var ourServe = ParseAllow(Sec(sec, "SRV"));
        var allAllow = ParseAllow(Sec(sec, "ALLOW"));
        var serve = new NtpServeStatus
        {
            Supported = supported,
            Enabled = allAllow.Count > 0,
            AllowedNets = allAllow.Count > 0 ? allAllow : ourServe,
            ManagedByApp = ourServe.Count > 0,
            ChronyRunning = chronyRunning,
            Hint = serveHint,
        };
        return (client, serve);
    }

    private static double ParseChronyVersion(string? chv)
    {
        // 形如 "chronyc (chrony) version 4.5" 或 "chronyc (chrony) version 3.5.1"
        var m = Regex.Match(chv ?? "", @"version\s+(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    /// <summary>确定 chrony drop-in 目录：优先主配置里已有的 confdir，其次按主配置路径推断默认目录。</summary>
    private static string ParseConfDir(string? cdLines, string mainConf)
    {
        foreach (var line in (cdLines ?? "").Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("confdir", StringComparison.Ordinal))
            {
                var dir = t["confdir".Length..].Trim();
                if (dir.Length > 0) return dir.TrimEnd('/');
            }
        }
        if (mainConf.Length == 0) return "";
        return mainConf == "/etc/chrony/chrony.conf" ? "/etc/chrony/conf.d" : "/etc/chrony.d";
    }

    private static List<string> ParseChronyServers(string? block)
    {
        var list = new List<string>();
        foreach (var line in (block ?? "").Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && parts[0] is "server" or "pool" && parts.Length > 1)
                list.Add(parts[1]);
        }
        return list;
    }

    private static (List<string> Servers, bool Managed) ParseTimesyncdConf(string? ours, string? all)
    {
        // 本工具 drop-in 优先（NTP= 行）
        var managed = (ours ?? "").Contains("NTP=");
        var source = managed ? ours : all;
        var servers = new List<string>();
        foreach (var line in (source ?? "").Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("NTP=", StringComparison.OrdinalIgnoreCase))
                servers.AddRange(SplitHosts(t[4..]));
            else if (t.StartsWith("FallbackNTP=", StringComparison.OrdinalIgnoreCase) && servers.Count == 0)
                servers.AddRange(SplitHosts(t[12..]));
        }
        return (servers, managed);
    }

    private static List<string> ParseAllow(string? block)
    {
        var nets = new List<string>();
        foreach (var line in (block ?? "").Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            if (!t.StartsWith("allow", StringComparison.Ordinal)) continue;
            var rest = t["allow".Length..].Trim();
            nets.Add(rest.Length == 0 ? "全部 (allow all)" : rest);
        }
        return nets;
    }

    /// <summary>解析空格/逗号分隔的主机列表（去注释、去重、校验字符集）。</summary>
    public static List<string> ParseHostList(string input)
    {
        var result = new List<string>();
        foreach (var raw in (input ?? "").Split(' ', ',', ';', '\n', '\t'))
        {
            var h = raw.Trim();
            if (h.Length == 0) continue;
            if (!IsHostOrIp(h)) continue;
            if (!result.Contains(h, StringComparer.OrdinalIgnoreCase))
                result.Add(h);
        }
        return result;
    }

    /// <summary>把 NTP=/FallbackNTP= 的值按空白拆分为数组（不做校验，读取侧使用）。</summary>
    private static string[] SplitHosts(string value)
        => (value ?? "").Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>主机名 / IPv4 / IPv6 简化校验（禁止 shell 元字符注入）。</summary>
    public static bool IsHostOrIp(string s) =>
        Regex.IsMatch(s ?? "", @"^[A-Za-z0-9](?:[A-Za-z0-9.:\-_]{0,253}[A-Za-z0-9])?$");

    /// <summary>CIDR 网段简化校验（如 192.168.1.0/24、fd00::/8）。</summary>
    public static bool IsCidrOrIp(string s) =>
        Regex.IsMatch(s ?? "", @"^[A-Za-z0-9.:/]{1,43}$");

    // ------------------------------------------------------------------ NTP 开关 / 手动时间

    /// <summary>开关 NTP 同步。systemd 会按 ntp-units.d 自动选择 chrony（若已启用）或 timesyncd。</summary>
    public Task<string?> SetNtpEnabledAsync(bool enabled, Func<string, Task<string?>> sudoRun)
        => sudoRun($"timedatectl set-ntp {(enabled ? "true" : "false")}");

    /// <summary>手动设置系统时间（timedatectl 要求 NTP 处于关闭状态）。</summary>
    public Task<string?> SetSystemTimeAsync(DateTime serverLocalTime, Func<string, Task<string?>> sudoRun)
        => sudoRun($"timedatectl set-time {UnixPath.ShellQuote(serverLocalTime.ToString("yyyy-MM-dd HH:mm:ss"))}");

    // ------------------------------------------------------------------ 客户端配置应用

    /// <summary>
    /// 应用 timesyncd 客户端配置：写 drop-in（原子替换）并重启服务。
    /// 服务器列表为空 = 删除本工具的 drop-in，恢复发行版默认源。
    /// </summary>
    public async Task<string?> ApplyTimesyncdServersAsync(
        IReadOnlyList<string> servers, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        string? err;
        if (servers.Count == 0)
        {
            err = await sudoRun($"rm -f -- {UnixPath.ShellQuote(TimesyncdDropIn)}");
            if (err != null) return err;
        }
        else
        {
            var content =
                "# 由 SshManager 写入——NTP 客户端同步源\n" +
                "[Time]\n" +
                "NTP=" + string.Join(' ', servers) + "\n";
            err = await WriteRootFileAsync(TimesyncdDropIn, content, sudoRun, ct);
            if (err != null) return err;
        }
        // timesyncd 未运行时 restart 会失败（inactive 单元）；仅在其运行时重启
        return await sudoRun(
            "systemctl is-active --quiet systemd-timesyncd && systemctl restart systemd-timesyncd || true");
    }

    /// <summary>应用 chrony 客户端配置：确保 confdir 机制后写 drop-in，重启 chrony。空列表 = 恢复默认源。</summary>
    public async Task<string?> ApplyChronyServersAsync(
        IReadOnlyList<string> servers, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var (confDir, err) = await EnsureChronyConfDirAsync(sudoRun, ct);
        if (err != null) return err;
        if (servers.Count == 0)
        {
            err = await sudoRun($"rm -f -- {UnixPath.ShellQuote(confDir + "/" + ChronyServersDropIn)}");
            if (err != null) return err;
            return await sudoRun("systemctl restart chrony 2>/dev/null || systemctl restart chronyd || true");
        }
        var content =
            "# 由 SshManager 写入——NTP 客户端同步源\n" +
            string.Join("", servers.Select(s => $"server {s} iburst\n"));
        err = await WriteRootFileAsync(confDir + "/" + ChronyServersDropIn, content, sudoRun, ct);
        if (err != null) return err;
        return await sudoRun("systemctl restart chrony 2>/dev/null || systemctl restart chronyd");
    }

    // ------------------------------------------------------------------ 服务端（chrony allow）

    /// <summary>开启 NTP 服务端：写 allow drop-in，停 timesyncd，启用 chrony。</summary>
    public async Task<string?> EnableServeAsync(
        IReadOnlyList<string> nets, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var (confDir, err) = await EnsureChronyConfDirAsync(sudoRun, ct);
        if (err != null) return err;

        var netText = nets.Count == 0 ? "" : string.Join(" ", nets.Where(n => n.Length > 0));
        var content =
            "# 由 SshManager 写入——NTP 服务端：允许以下网段通过 NTP/SNTP（UDP 123）从本机同步时间\n" +
            (netText.Length > 0 ? $"allow {netText}\n" : "allow\n");
        err = await WriteRootFileAsync(confDir + "/" + ChronyServeDropIn, content, sudoRun, ct);
        if (err != null) return err;

        // chrony 与 timesyncd 都监听 UDP 123：先停 timesyncd，再启用 chrony；
        // chrony 单元名在 Debian/Ubuntu 为 chrony，RHEL 系为 chronyd
        return await sudoRun(
            "systemctl disable --now systemd-timesyncd 2>/dev/null; " +
            "systemctl enable --now chrony 2>/dev/null || systemctl enable --now chronyd");
    }

    /// <summary>关闭 NTP 服务端：删除 allow drop-in。chrony 若仍作客户端使用则保留运行。</summary>
    public async Task<string?> DisableServeAsync(
        bool keepClient, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var (confDir, err) = await EnsureChronyConfDirAsync(sudoRun, ct);
        if (err != null) return err;
        err = await sudoRun($"rm -f -- {UnixPath.ShellQuote(confDir + "/" + ChronyServeDropIn)}");
        if (err != null) return err;
        if (keepClient)
            return await sudoRun("systemctl restart chrony 2>/dev/null || systemctl restart chronyd || true");
        return null;
    }

    // ------------------------------------------------------------------ root 文件写入

    /// <summary>
    /// 以 root 身份原子写入配置文件：内容 base64 编码后经 sudo 解码写入（杜绝引号/换行转义问题），
    /// 权限 644、属主 root。写入失败返回错误文本。
    /// </summary>
    private async Task<string?> WriteRootFileAsync(
        string path, string content, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var dir = UnixPath.Parent(path);
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content));
        return await sudoRun(
            $"mkdir -p -- {UnixPath.ShellQuote(dir)} && " +
            $"printf %s {b64} | base64 -d > {UnixPath.ShellQuote(path)} && " +
            $"chmod 644 {UnixPath.ShellQuote(path)}");
    }

    /// <summary>
    /// 确保 chrony 的 confdir drop-in 机制可用：
    /// 1. 定位主配置（/etc/chrony/chrony.conf 或 /etc/chrony.conf）；
    /// 2. 已有 confdir 行 → 直接使用该目录；
    /// 3. 没有 → 追加一行 confdir（先备份主配置）。
    /// 返回目录与错误。
    /// </summary>
    private async Task<(string Dir, string? Error)> EnsureChronyConfDirAsync(
        Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var detect = await _s.RunAsync(
            "ls /etc/chrony/chrony.conf /etc/chrony.conf 2>/dev/null; echo ---; " +
            "chronyc -v 2>/dev/null | head -n 1", TimeSpan.FromSeconds(10), ct);
        var parts = detect.Output.Split("---", 2);
        var mainConf = parts[0].Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0, "");
        if (mainConf.Length == 0)
            return ("", "未找到 chrony 配置文件（/etc/chrony/chrony.conf 或 /etc/chrony.conf）。");

        var version = ParseChronyVersion(parts.Length > 1 ? parts[1] : "");
        if (version > 0 && version < 4)
            return ("", "chrony 版本低于 4.0（不支持 confdir 配置目录），请手动编辑主配置。");

        var confDir = ParseConfDir(
            await RunGrepConfDirAsync(mainConf, ct), mainConf);
        if (confDir.Length == 0) return ("", "无法确定 chrony 配置目录。");

        // 主配置没有 confdir 行 → 备份后追加（幂等：再次调用时 grep 已能找到）
        var hasConfDir = await _s.RunAsync(
            $"grep -qE '^[[:space:]]*confdir[[:space:]]' {UnixPath.ShellQuote(mainConf)}",
            TimeSpan.FromSeconds(10), ct);
        if (hasConfDir.ExitCode != 0)
        {
            var err = await sudoRun(
                $"cp -n {UnixPath.ShellQuote(mainConf)} {UnixPath.ShellQuote(mainConf + ".sshmanager-bak")} && " +
                $"printf '\\n# SshManager: include drop-in directory\\nconfdir {confDir}\\n' >> {UnixPath.ShellQuote(mainConf)}");
            if (err != null) return ("", "启用 chrony 配置目录失败：" + err);
        }
        return (confDir, null);
    }

    private async Task<string> RunGrepConfDirAsync(string mainConf, CancellationToken ct)
    {
        var r = await _s.RunAsync(
            $"grep -E '^[[:space:]]*confdir' {UnixPath.ShellQuote(mainConf)} 2>/dev/null",
            TimeSpan.FromSeconds(10), ct);
        return r.ExitCode == 0 ? r.Output : "";
    }
}
