using System.Text.RegularExpressions;
using SshManager.Core.Helpers;
using SshManager.Core.Models;

namespace SshManager.Core.Services;

/// <summary>
/// 音频（输出音量）管理：
/// - PipeWire / PulseAudio（pactl）：多输出设备、音量百分比、静音、默认设备。支持
///   “SSH 用户 ≠ 桌面用户”场景（自动发现 /run/user/&lt;uid&gt;/pulse/native，经 sudo -u 借桌面用户执行）。
/// - ALSA（amixer）兜底：无桌面音频服务时直接操作硬件混音器（Master 控制）。
/// - 播放测试音（PlayTestAsync）：TTS 语音播报 → 系统音效 → 正弦音逐级回退，零服务器依赖。
/// 修改类操作经调用方的 sudo 委托（仅跨用户 / ALSA 时实际需要 root）。
/// </summary>
public sealed partial class AudioService(SshSession session)
{
    private readonly SshSession _s = session;

    /// <summary>检测结果：音频路由与执行前缀。</summary>
    private sealed class AudioRoute
    {
        public bool UsePactl { get; init; }
        public bool UseAmixer { get; init; }
        /// <summary>当前 SSH 用户 uid。</summary>
        public string CurrentUid { get; init; } = "";
        /// <summary>桌面用户 uid（有 pulse 套接字的那个）。</summary>
        public string DesktopUid { get; init; } = "";
        /// <summary>桌面用户名。</summary>
        public string DesktopUser { get; init; } = "";
        public bool CrossUser => DesktopUid.Length > 0 && DesktopUid != CurrentUid;
    }

    private AudioRoute? _route;
    private PlayTools? _play;
    private string _amixerControl = "Master";

    /// <summary>探测音频路由（pactl 套接字 / amixer），缓存结果。</summary>
    private async Task<AudioRoute> DetectRouteAsync(CancellationToken ct)
    {
        if (_route != null) return _route;
        var cmd =
            "echo ===PA; command -v pactl >/dev/null 2>&1 && echo yes || echo no; " +
            "echo ===AMI; command -v amixer >/dev/null 2>&1 && echo yes || echo no; " +
            "echo ===CUR; id -u; " +
            "echo ===SOCK; for s in /run/user/*/pulse/native; do " +
            "if [ -S \"$s\" ]; then u=${s#/run/user/}; u=${u%%/*}; " +
            "echo \"$u|$(id -nu \"$u\" 2>/dev/null)\"; fi; done; " +
            "echo ===END";
        var r = await _s.RunAsync(cmd, TimeSpan.FromSeconds(10), ct);
        var sec = SplitSections(r.Output);
        var hasPactl = Sec(sec, "PA").Trim() == "yes";
        var hasAmixer = Sec(sec, "AMI").Trim() == "yes";
        var curUid = Sec(sec, "CUR").Trim();

        // 套接字优先取当前用户的；没有再取第一个（跨用户场景）
        var socks = Sec(sec, "SOCK")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var uid = "";
        var user = "";
        foreach (var line in socks)
        {
            var p = line.Split('|');
            if (p[0] == curUid) { uid = p[0]; user = p.Length > 1 ? p[1] : ""; break; }
        }
        if (uid.Length == 0 && socks.Length > 0)
        {
            var p = socks[0].Split('|');
            uid = p[0];
            user = p.Length > 1 ? p[1] : "";
        }

        _route = new AudioRoute
        {
            UsePactl = hasPactl && uid.Length > 0,
            UseAmixer = hasAmixer,
            CurrentUid = curUid,
            DesktopUid = uid,
            DesktopUser = user,
        };
        return _route;
    }

    /// <summary>重置探测缓存（重连/重试时用）。</summary>
    public void ResetRoute()
    {
        _route = null;
        _play = null;
    }

    // ------------------------------------------------------------------ 状态

    public async Task<AudioStatus> GetStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var route = await DetectRouteAsync(ct);
            if (route.UsePactl)
                return await GetPactlStatusAsync(route, ct);
            if (route.UseAmixer)
                return await GetAmixerStatusAsync(ct);
            return new AudioStatus
            {
                Available = false,
                Hint = "未检测到音频系统（pactl / amixer 均不可用）。无桌面的服务器通常没有音频输出。",
            };
        }
        catch (Exception ex)
        {
            return new AudioStatus { Available = false, Error = ex.Message,
                Hint = "读取音频状态失败：" + ex.Message };
        }
    }

    private async Task<AudioStatus> GetPactlStatusAsync(AudioRoute route, CancellationToken ct)
    {
        // 三段输出：info（Server Name）/ 默认 sink / sink 列表
        var cmd = "pactl info 2>/dev/null | grep -E '^Server Name'; " +
                  "echo ===DEF; pactl get-default-sink 2>/dev/null; " +
                  "echo ===SINKS; pactl list sinks 2>/dev/null; echo ===END";
        var r = await RunPactlAsync(route, cmd, ct);
        if (r.ExitCode != 0 && r.Output.Trim().Length == 0)
        {
            ResetRoute();
            return new AudioStatus { Available = false,
                Hint = "pactl 无法连接音频服务（桌面会话可能未运行）。" };
        }
        var sec = SplitSections(r.Output);
        var serverName = r.Output.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("Server Name"), "");
        serverName = serverName.Contains(':') ? serverName[("Server Name".Length)..].Trim(':', ' ') : "";
        var def = Sec(sec, "DEF").Trim();
        var sinks = ParseSinks(Sec(sec, "SINKS"));
        if (sinks.Count == 0)
        {
            ResetRoute();
            return new AudioStatus { Available = false,
                Hint = "没有可用的音频输出设备（sink 列表为空）。" };
        }
        return new AudioStatus
        {
            Available = true,
            BackendName = serverName.Length > 0 ? serverName : "PulseAudio 兼容层",
            RunAsUser = route.CrossUser ? route.DesktopUser : "",
            Sinks = sinks,
            DefaultSink = sinks.FirstOrDefault(s => s.Name == def)?.Name ?? sinks[0].Name,
        };
    }

    /// <summary>解析 pactl list sinks 的文本块。</summary>
    private static List<AudioSink> ParseSinks(string? block)
    {
        var sinks = new List<AudioSink>();
        int? idx = null;
        string name = "", desc = "";
        bool muted = false;
        int vol = 0;

        foreach (var rawLine in (block ?? "").Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var t = line.Trim();
            if (t.StartsWith("Sink #", StringComparison.Ordinal))
            {
                if (idx != null) sinks.Add(Make());
                idx = int.TryParse(t[6..].Trim(), out var i) ? i : null;
                name = ""; desc = ""; muted = false; vol = 0;
            }
            else if (idx != null)
            {
                if (t.StartsWith("Name:", StringComparison.Ordinal)) name = t[5..].Trim();
                else if (t.StartsWith("Description:", StringComparison.Ordinal)) desc = t[12..].Trim();
                else if (t.StartsWith("Mute:", StringComparison.Ordinal)) muted = t[5..].Trim() == "yes";
                else if (t.StartsWith("Volume:", StringComparison.Ordinal))
                {
                    var m = Regex.Match(t, @"(\d+)%");
                    if (m.Success) vol = int.Parse(m.Groups[1].Value);
                }
            }
        }
        if (idx != null) sinks.Add(Make());
        return sinks;

        AudioSink Make() => new()
        {
            Index = idx ?? 0, Name = name, Description = desc.Length > 0 ? desc : name,
            Muted = muted, VolumePercent = vol,
        };
    }

    private async Task<AudioStatus> GetAmixerStatusAsync(CancellationToken ct)
    {
        var ctrls = await _s.RunAsync("amixer scontrols 2>/dev/null", TimeSpan.FromSeconds(10), ct);
        var names = new List<string>();
        foreach (Match m in Regex.Matches(ctrls.Output, @"'([^']+)'"))
            names.Add(m.Groups[1].Value);
        var control = names.FirstOrDefault(n => n == "Master") ?? names.FirstOrDefault(n => n == "PCM")
                      ?? names.FirstOrDefault() ?? "";
        if (control.Length == 0)
            return new AudioStatus { Available = false, Hint = "未检测到 ALSA 播放控制（无声卡或被独占）。" };
        _amixerControl = control;

        var r = await _s.RunAsync($"amixer sget {UnixPath.ShellQuote(control)} 2>/dev/null",
            TimeSpan.FromSeconds(10), ct);
        var outText = r.Output;
        // 直接读取失败（无权限）时尝试 sudo
        if (outText.Trim().Length == 0)
        {
            var sudo = await _s.RunAsync(_s.WrapSudo($"amixer sget {UnixPath.ShellQuote(control)}"),
                TimeSpan.FromSeconds(10), ct);
            outText = sudo.Output;
        }
        var pm = Regex.Match(outText, @"\[(\d+)%\]");
        var on = !Regex.IsMatch(outText, @"\[off\]");
        if (!pm.Success)
            return new AudioStatus { Available = false, Hint = "无法读取 ALSA 音量（" + control + "）。" };
        return new AudioStatus
        {
            Available = true,
            BackendName = "ALSA (" + control + ")",
            Sinks = { new AudioSink { Index = 0, Name = control, Description = control + "（ALSA 硬件混音）",
                Muted = !on, VolumePercent = int.Parse(pm.Groups[1].Value) } },
            DefaultSink = control,
        };
    }

    // ------------------------------------------------------------------ 修改（pactl / amixer）

    /// <summary>设置指定输出设备音量（0-100）。</summary>
    public async Task<string?> SetVolumeAsync(int sinkIndex, int percent,
        Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        percent = Math.Clamp(percent, 0, 100);
        var route = await DetectRouteAsync(ct);
        if (route.UsePactl)
        {
            var r = await RunPactlAsync(route, $"pactl set-sink-volume {sinkIndex} {percent}%", ct);
            return r.ExitCode == 0 ? null : "pactl 设置音量失败：" + (r.Output + r.Error).Trim();
        }
        if (route.UseAmixer)
        {
            var err = await sudoRun($"amixer -q sset {UnixPath.ShellQuote(_amixerControl)} {percent}%");
            return err;
        }
        return "没有可用的音频系统。";
    }

    /// <summary>静音 / 取消静音。</summary>
    public async Task<string?> SetMuteAsync(int sinkIndex, bool mute,
        Func<string, Task<string?>> sudoRun, CancellationToken ct = default)
    {
        var route = await DetectRouteAsync(ct);
        if (route.UsePactl)
        {
            var r = await RunPactlAsync(route, $"pactl set-sink-mute {sinkIndex} {(mute ? "1" : "0")}", ct);
            return r.ExitCode == 0 ? null : "pactl 设置静音失败：" + (r.Output + r.Error).Trim();
        }
        if (route.UseAmixer)
            return await sudoRun($"amixer -q sset {UnixPath.ShellQuote(_amixerControl)} {(mute ? "mute" : "unmute")}");
        return "没有可用的音频系统。";
    }

    /// <summary>设为默认输出设备（仅 pactl 路线）。</summary>
    public async Task<string?> SetDefaultAsync(int sinkIndex, CancellationToken ct = default)
    {
        var route = await DetectRouteAsync(ct);
        if (!route.UsePactl) return null; // ALSA 单控制，无需默认设备
        var r = await RunPactlAsync(route, $"pactl set-default-sink {sinkIndex}", ct);
        return r.ExitCode == 0 ? null : "pactl 设置默认设备失败：" + (r.Output + r.Error).Trim();
    }

    // ------------------------------------------------------------------ 播放测试音

    /// <summary>服务器上可用的播放/TTS 工具探测结果。</summary>
    internal sealed class PlayTools
    {
        public bool EspeakNg, Espeak, Flite, Pico2Wave, Festival;
        public bool Paplay, PwPlay, Aplay, SpeakerTest;
        /// <summary>freedesktop 音效主题里的提示音文件（空=没有）。</summary>
        public string BellFile = "";
    }

    /// <summary>测试播报文本（中文 / 英文）。</summary>
    internal const string ZhText = "音量测试，一，二，三。";
    internal const string EnText = "Volume test. One, two, three.";

    /// <summary>探测播放工具（一次 SSH 往返，缓存）。</summary>
    private async Task<PlayTools> DetectPlayToolsAsync(CancellationToken ct)
    {
        if (_play != null) return _play;
        var cmd =
            "echo ===T; for c in espeak-ng espeak flite pico2wave festival paplay pw-play aplay speaker-test; do " +
            "command -v \"$c\" >/dev/null 2>&1 && echo \"$c\"; done; " +
            "echo ===B; for f in /usr/share/sounds/freedesktop/stereo/bell.oga " +
            "/usr/share/sounds/freedesktop/stereo/complete.oga " +
            "/usr/share/sounds/freedesktop/stereo/message.oga; do " +
            "[ -f \"$f\" ] && { echo \"$f\"; break; }; done; echo ===END";
        var r = await _s.RunAsync(cmd, TimeSpan.FromSeconds(10), ct);
        var sec = SplitSections(r.Output);
        _play = ParsePlayTools(Sec(sec, "T"), Sec(sec, "B"));
        return _play;
    }

    /// <summary>解析工具探测输出（每行一个工具名；B 节为音效文件路径）。</summary>
    internal static PlayTools ParsePlayTools(string toolsSection, string bellSection)
    {
        var t = new PlayTools();
        foreach (var raw in toolsSection.Split('\n'))
        {
            switch (raw.Trim())
            {
                case "espeak-ng": t.EspeakNg = true; break;
                case "espeak": t.Espeak = true; break;
                case "flite": t.Flite = true; break;
                case "pico2wave": t.Pico2Wave = true; break;
                case "festival": t.Festival = true; break;
                case "paplay": t.Paplay = true; break;
                case "pw-play": t.PwPlay = true; break;
                case "aplay": t.Aplay = true; break;
                case "speaker-test": t.SpeakerTest = true; break;
            }
        }
        var bell = bellSection.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (bell.Length > 0) t.BellFile = bell[0];
        return t;
    }

    /// <summary>
    /// 构造按优先级排列的播放尝试链：TTS 语音（espeak-ng/espeak 中文，flite/pico2wave/festival 英文）
    /// → pactl 系统音效样本（定向到所选设备）→ freedesktop 提示音 → speaker-test 正弦音。
    /// 纯函数，便于单测验证命令拼接与转义。
    /// </summary>
    internal static List<(string Label, string Cmd)> BuildPlayAttempts(PlayTools t, bool usePactl, int sinkIndex)
    {
        var a = new List<(string, string)>();
        if (t.EspeakNg)
        {
            a.Add(("espeak-ng 中文语音", $"timeout 12 espeak-ng -v zh -s 150 {UnixPath.ShellQuote(ZhText)}"));
            a.Add(("espeak-ng 中文语音", $"timeout 12 espeak-ng -v cmn -s 150 {UnixPath.ShellQuote(ZhText)}"));
            a.Add(("espeak-ng 语音", $"timeout 12 espeak-ng {UnixPath.ShellQuote(EnText)}"));
        }
        if (t.Espeak)
        {
            a.Add(("espeak 中文语音", $"timeout 12 espeak -v zh -s 150 {UnixPath.ShellQuote(ZhText)}"));
            a.Add(("espeak 语音", $"timeout 12 espeak {UnixPath.ShellQuote(EnText)}"));
        }
        if (t.Flite) a.Add(("flite 语音", $"timeout 12 flite -t {UnixPath.ShellQuote(EnText)}"));
        if (t.Pico2Wave && (t.Paplay || t.PwPlay || t.Aplay))
        {
            var player = t.Paplay ? "paplay" : t.PwPlay ? "pw-play" : "aplay";
            a.Add(("pico2wave 语音",
                $"f=$(mktemp /tmp/sshmgr-tts-XXXXXX.wav); pico2wave -l en-US -w \"$f\" {UnixPath.ShellQuote(EnText)} " +
                $"&& timeout 12 {player} \"$f\"; rc=$?; rm -f \"$f\"; exit $rc"));
        }
        if (t.Festival) a.Add(("festival 语音", $"echo {UnixPath.ShellQuote(EnText)} | timeout 12 festival --tts"));
        if (usePactl)
            a.Add(("系统音效样本", $"timeout 8 pactl play-sample bell-window-system {sinkIndex}"));
        if (t.BellFile.Length > 0 && t.Paplay)
            a.Add(("系统提示音", $"timeout 12 paplay {UnixPath.ShellQuote(t.BellFile)}"));
        else if (t.BellFile.Length > 0 && t.PwPlay)
            a.Add(("系统提示音", $"timeout 12 pw-play {UnixPath.ShellQuote(t.BellFile)}"));
        if (t.SpeakerTest)
            // exit 124 = timeout 截断（说明一直在出声）也视为成功
            a.Add(("正弦测试音 660Hz", "timeout 6 speaker-test -t sine -f 660 -l 1 >/dev/null 2>&1 || [ $? -eq 124 ]"));
        return a;
    }

    /// <summary>
    /// 播放测试音：按尝试链逐级回退，任一方式成功即返回。
    /// 返回 (Error=null, Method=实际使用的播报方式)；全失败时 Error 汇总各方式的原因。
    /// 跨用户路由需要 sudo 密码时抛 SudoPasswordRequiredException（调用方弹窗后重试）。
    /// </summary>
    public async Task<(string? Error, string Method)> PlayTestAsync(int sinkIndex, CancellationToken ct = default)
    {
        var route = await DetectRouteAsync(ct);
        var tools = await DetectPlayToolsAsync(ct);
        var attempts = BuildPlayAttempts(tools, route.UsePactl, sinkIndex);
        if (attempts.Count == 0)
            return ("服务器上没有任何可用的播放工具（espeak-ng / paplay / speaker-test 等均不存在），" +
                    "无法播放测试音。", "");

        var failures = new List<string>();
        foreach (var (label, cmd) in attempts)
        {
            var r = await RunPactlAsync(route, cmd, ct, TimeSpan.FromSeconds(25));
            if (r.ExitCode == 0) return (null, label);
            var line = (r.Output + "\n" + r.Error)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Length > 0, "");
            if (line.Length > 90) line = line[..90] + "…";
            failures.Add($"{label}：{line}");
        }
        return ($"尝试了 {attempts.Count} 种播放方式均失败（{string.Join("；", failures)}）。", "");
    }

    /// <summary>
    /// 执行音频命令（按路由）：SSH 用户与桌面用户相同时直接执行；
    /// 跨用户时借桌面用户执行（root 直接 sudo -u；普通用户经 sudo 委托，密码由会话缓存）。
    /// </summary>
    private async Task<CommandResult> RunPactlAsync(AudioRoute route, string cmd, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var to = timeout ?? TimeSpan.FromSeconds(15);
        if (!route.CrossUser)
            return await _s.RunAsync(cmd, to, ct);
        var asUser = $"sudo -u {UnixPath.ShellQuote(route.DesktopUser)} " +
                     $"env XDG_RUNTIME_DIR=/run/user/{route.DesktopUid} {cmd}";
        if (_s.IsRoot)
            return await _s.RunAsync(asUser, to, ct);
        // 普通用户 → 需要密码时抛 SudoPasswordRequiredException，由调用方弹窗补齐
        return await _s.RunAsync(_s.WrapSudo(asUser), to, ct);
    }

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
}
