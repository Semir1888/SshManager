using System.Text.RegularExpressions;
using SshManager.Core.Helpers;
using SshManager.Core.Models;

namespace SshManager.Core.Services;

/// <summary>
/// 屏幕背光管理：/sys/class/backlight/* 设备枚举 + sudo 写 brightness。
/// 外接显示器通常没有 backlight 结点（需 DDC/CI），此时返回空列表并给出提示。
/// </summary>
public sealed class BacklightService(SshSession session)
{
    private readonly SshSession _s = session;

    /// <summary>枚举背光设备（name|brightness|max_brightness）。空列表 = 无背光设备。</summary>
    public async Task<List<BacklightDevice>> ListAsync(CancellationToken ct = default)
    {
        var cmd =
            "for d in /sys/class/backlight/*; do " +
            "if [ -d \"$d\" ]; then printf '%s|%s|%s\\n' \"${d##*/}\" " +
            "\"$(cat \"$d/brightness\" 2>/dev/null)\" \"$(cat \"$d/max_brightness\" 2>/dev/null)\"; fi; done; true";
        var r = await _s.RunAsync(cmd, TimeSpan.FromSeconds(10), ct);
        var list = new List<BacklightDevice>();
        foreach (var line in r.Output.Split('\n', StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            if (p.Length != 3 || !IsSafeName(p[0])) continue;
            if (!long.TryParse(p[1], out var cur) || !long.TryParse(p[2], out var max)) continue;
            if (max <= 0) continue;
            list.Add(new BacklightDevice { Name = p[0], Brightness = Math.Min(cur, max), Max = max });
        }
        return list;
    }

    /// <summary>
    /// 设置背光亮度（写 sysfs，需要 root）。写入后回读校验，返回错误或 null。
    /// </summary>
    public async Task<string?> SetAsync(BacklightDevice device, long value,
        Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        if (!IsSafeName(device.Name)) return "背光设备名不合法。";
        if (device.Max <= 0) return "背光设备最大亮度无效。";
        var v = Math.Clamp(value, 0, device.Max);
        var path = device.SysPath + "/brightness";
        // 复合命令（含重定向）必须经 sudo sh -c 整体提权；写入后回读校验
        var err = await sudoRun($"printf %s {v} > {UnixPath.ShellQuote(path)} && cat {UnixPath.ShellQuote(path)}");
        if (err != null) return "写入背光失败：" + err;
        return null;
    }

    /// <summary>sysfs 设备名只允许字母数字与 - _ .（防注入）。</summary>
    private static bool IsSafeName(string s) =>
        Regex.IsMatch(s ?? "", @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$");
}
