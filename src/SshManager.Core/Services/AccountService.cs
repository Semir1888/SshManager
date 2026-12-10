using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SshManager.Core.Helpers;
using SshManager.Core.Models;

namespace SshManager.Core.Services;

/// <summary>
/// 账户管理：getent passwd 列表、创建/删除用户、改密码（chpasswd 临时文件，
/// 密码绝不进命令行与应用日志）、sudo 组、锁定/解锁。
/// </summary>
public sealed partial class AccountService(SshSession session)
{
    private readonly SshSession _s = session;

    /// <summary>Linux 用户名规则：小写字母/下划线开头，小写字母数字、中划线、下划线续尾。</summary>
    public static bool IsValidUsername(string name)
        => Regex.IsMatch(name ?? "", @"^[a-z_][a-z0-9_-]{0,31}$");

    /// <summary>可登录 shell（nologin/false 等视为系统账户，不展示）。</summary>
    private static readonly HashSet<string> NonLoginShells = new(StringComparer.Ordinal)
    {
        "/usr/sbin/nologin", "/sbin/nologin", "/bin/false", "/usr/bin/false",
        "/bin/sync", "/usr/bin/sync", "/sbin/halt", "/sbin/shutdown",
    };

    // ------------------------------------------------------------------ 读取

    /// <summary>
    /// 列出可登录用户（root + uid≥1000 且 shell 非 nologin）。
    /// sudo 组成员通过 getent group sudo 一次取回。
    /// </summary>
    public async Task<List<SystemUser>> ListUsersAsync(CancellationToken ct = default)
    {
        var result = new List<SystemUser>();

        var passwd = await _s.RunAsync("LC_ALL=C getent passwd", TimeSpan.FromSeconds(15), ct);
        if (passwd.ExitCode != 0) return result;

        var sudoers = new HashSet<string>(StringComparer.Ordinal);
        var grp = await _s.RunAsync("LC_ALL=C getent group sudo 2>/dev/null", TimeSpan.FromSeconds(10), ct);
        if (grp.ExitCode == 0 && grp.Output.Trim().Length > 0)
        {
            // sudo:x:27:user1,user2
            var idx = grp.Output.LastIndexOf(':');
            if (idx >= 0 && idx + 1 < grp.Output.Length)
                foreach (var n in grp.Output[(idx + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    sudoers.Add(n);
        }

        foreach (var raw in passwd.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = raw.Split(':');
            if (f.Length < 7) continue;
            if (!int.TryParse(f[2], out var uid) || !int.TryParse(f[3], out var gid)) continue;
            var shell = f[6].Trim();
            var isHuman = uid == 0 || (uid >= 1000 && !NonLoginShells.Contains(shell));
            if (!isHuman) continue;

            result.Add(new SystemUser
            {
                Name = f[0],
                Uid = uid,
                Gid = gid,
                Gecos = f[4],
                Home = f[5],
                Shell = shell,
                IsSudoer = sudoers.Contains(f[0]) || uid == 0,
            });
        }

        return result.OrderBy(u => u.Uid == 0 ? 0 : 1).ThenBy(u => u.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>补充密码状态（passwd -S；批量逐个执行，仅对已列出的用户）。</summary>
    public async Task<Dictionary<string, string>> GetPasswordStatesAsync(
        IReadOnlyList<string> users, CancellationToken ct = default)
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in users)
        {
            var r = await _s.RunAsync($"LC_ALL=C passwd -S {Q(user)} 2>/dev/null",
                TimeSpan.FromSeconds(10), ct);
            if (r.ExitCode != 0) continue;
            // "user P 2024-01-01 0 99999 7 -1"：第二列 P/L/NP
            var f = r.Output.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 2) states[user] = f[1];
        }
        return states;
    }

    // ------------------------------------------------------------------ 修改

    /// <summary>
    /// 创建用户并设置密码。密码经临时文件交给 chpasswd（不进命令行/日志）。
    /// </summary>
    public async Task<AccountOpResult> AddUserAsync(
        string username,
        string password,
        bool sudo,
        bool createHome,
        string shell,
        Func<string, Task<string?>> sudoRun,
        CancellationToken ct = default)
    {
        if (!IsValidUsername(username))
            return new AccountOpResult { Error = "用户名不合法（小写字母/下划线开头，可含小写字母、数字、中划线，最长 32 字符）。" };
        if (string.IsNullOrEmpty(password))
            return new AccountOpResult { Error = "请设置初始密码。" };

        var exist = await _s.RunAsync($"id {Q(username)} 2>/dev/null", TimeSpan.FromSeconds(10), ct);
        if (exist.ExitCode == 0)
            return new AccountOpResult { Error = $"用户 {username} 已存在。" };

        var homePart = createHome ? "-m " : "";
        var shellPart = string.IsNullOrWhiteSpace(shell) ? "" : $"-s {Q(shell)} ";
        var addCmd = $"useradd {homePart}{shellPart}{Q(username)}";
        var err = await sudoRun(addCmd);
        if (err != null) return new AccountOpResult { Error = "创建用户失败：" + err };

        var pwErr = await SetPasswordViaFileAsync(username, password, sudoRun, ct);
        if (pwErr != null)
        {
            await sudoRun($"userdel {Q(username)} 2>/dev/null; true");
            return new AccountOpResult { Error = "设置密码失败（用户已创建，请到列表中重试改密码）：" + pwErr };
        }

        if (sudo)
        {
            err = await sudoRun($"usermod -aG sudo {Q(username)}");
            if (err != null)
                return new AccountOpResult { Error = $"用户已创建，但加入 sudo 组失败：{err}" };
        }

        return new AccountOpResult { Ok = true };
    }

    /// <summary>修改密码：临时文件 + chpasswd，密码不出现在任何命令字符串中。</summary>
    public async Task<string?> SetPasswordAsync(
        string username,
        string password,
        Func<string, Task<string?>> sudoRun,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password))
            return "密码不能为空。";
        return await SetPasswordViaFileAsync(username, password, sudoRun, ct);
    }

    private async Task<string?> SetPasswordViaFileAsync(
        string username, string password, Func<string, Task<string?>> sudoRun, CancellationToken ct)
    {
        var tmp = $"/tmp/sshmanager-chpasswd-{RandomToken()}";
        try
        {
            // chpasswd 输入行：user:password（临时文件 600，用完即删）
            var payload = Encoding.UTF8.GetBytes(username + ":" + password + "\n");
            var w = await _s.WriteFileBytesAsync(tmp, payload, ct);
            if (w.Status != WriteStatus.Ok)
                return "上传密码临时文件失败：" + w.Describe();
            // 注意：此命令不含密码，可安全记录日志
            return await sudoRun(
                $"chpasswd < {Q(tmp)} && rm -f -- {Q(tmp)}");
        }
        finally
        {
            // 双保险清理
            try { await _s.RunAsync($"rm -f -- {Q(tmp)}", TimeSpan.FromSeconds(5), ct); }
            catch { /* ignore */ }
        }
    }

    /// <summary>删除用户（-r 删除家目录；家目录缺失/占用时退回仅删账户）。</summary>
    public async Task<string?> DeleteUserAsync(
        string username, bool removeHome, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        if (username == "root")
            return "不能删除 root 账户。";
        var r = await sudoRun(removeHome
            ? $"userdel -r {Q(username)} 2>/dev/null || userdel {Q(username)}"
            : $"userdel {Q(username)}");
        return r;
    }

    /// <summary>加入/移出 sudo 组。</summary>
    public Task<string?> SetSudoAsync(
        string username, bool sudo, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        if (username == "root")
            return Task.FromResult<string?>("root 无需加入 sudo 组。");
        return sudoRun(sudo
            ? $"usermod -aG sudo {Q(username)}"
            : $"gpasswd -d sudo {Q(username)}");
    }

    /// <summary>锁定/解锁账户登录。</summary>
    public Task<string?> SetLockedAsync(
        string username, bool locked, Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        if (username == "root")
            return Task.FromResult<string?>("不能锁定 root 账户。");
        return sudoRun(locked
            ? $"usermod -L {Q(username)}"
            : $"usermod -U {Q(username)}");
    }

    private static string RandomToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static string Q(string s) => UnixPath.ShellQuote(s);
}
