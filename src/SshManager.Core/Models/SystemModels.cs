namespace SshManager.Core.Models;

/// <summary>主机时间/时区信息（timedatectl）。</summary>
public sealed class HostTimeInfo
{
    public bool TimedatectlAvailable { get; init; }
    public string Timezone { get; init; } = "";
    public bool NtpActive { get; init; }
    public bool NtpSynced { get; init; }
    public string LocalTime { get; init; } = "";
    public string Error { get; init; } = "";
}

// ------------------------------------------------------------------ NTP / 时间

/// <summary>NTP 客户端后端（当前正在运行的同步服务）。</summary>
public enum NtpBackend
{
    /// <summary>systemd-timesyncd（Ubuntu 默认，仅客户端，轻量 SNTP）。</summary>
    Timesyncd,
    /// <summary>chrony（完整 NTP 实现，可同时作为客户端与服务端）。</summary>
    Chrony,
    /// <summary>没有 NTP 服务在运行。</summary>
    None,
}

/// <summary>NTP/时间运行状态快照（单次 SSH 命令采集，供轮询）。</summary>
public sealed class NtpStatus
{
    public bool TimedatectlAvailable { get; init; }
    /// <summary>timedatectl 的 NTP 开关（是否有同步服务在运行）。</summary>
    public bool NtpActive { get; init; }
    /// <summary>系统时间是否已与 NTP 源同步。</summary>
    public bool NtpSynced { get; init; }
    public string Timezone { get; init; } = "";
    /// <summary>服务器本地墙钟时间（按服务器时区换算，yyyy-MM-dd HH:mm:ss）。</summary>
    public string LocalTime { get; init; } = "";
    /// <summary>解析失败时的原始微秒值（0=不可用）。</summary>
    public long TimeUSec { get; init; }
    public NtpBackend Backend { get; init; }
    /// <summary>chrony 是否已安装（chronyc 可用）。</summary>
    public bool ChronyInstalled { get; init; }
    /// <summary>timesyncd 当前源（ServerName/ServerAddress）。</summary>
    public string TimesyncdSource { get; init; } = "";
    /// <summary>chrony tracking 的 Reference 行（当前同步源）。</summary>
    public string ChronyReference { get; init; } = "";
    /// <summary>chrony sources 输出（原始行，供详情展示）。</summary>
    public string ChronySources { get; init; } = "";
    public string Error { get; init; } = "";
}

/// <summary>NTP 客户端配置（当前生效的同步服务器列表 + 归属配置文件）。</summary>
public sealed class NtpClientConfig
{
    public NtpBackend Backend { get; init; }
    /// <summary>当前生效（或建议）的 NTP 服务器列表。</summary>
    public List<string> Servers { get; init; } = new();
    /// <summary>配置是否来自本工具维护的 drop-in 文件。</summary>
    public bool ManagedByApp { get; init; }
    /// <summary>来源说明（文件路径或“发行版默认”）。</summary>
    public string SourceText { get; init; } = "";
    /// <summary>chrony 配置目录不可用等原因导致无法写入时非空。</summary>
    public string Error { get; init; } = "";
}

/// <summary>NTP 服务端（chrony allow）状态。</summary>
public sealed class NtpServeStatus
{
    /// <summary>chrony 已安装且配置目录可用（支持一键开关）。</summary>
    public bool Supported { get; init; }
    /// <summary>是否存在生效的 allow（本机作为 NTP/SNTP 服务器对局域网开放）。</summary>
    public bool Enabled { get; init; }
    /// <summary>allow 的网段列表。</summary>
    public List<string> AllowedNets { get; init; } = new();
    /// <summary>allow 是否由本工具的 drop-in 写入（可安全一键关闭）。</summary>
    public bool ManagedByApp { get; init; }
    /// <summary>chrony 服务当前是否在运行。</summary>
    public bool ChronyRunning { get; init; }
    /// <summary>不支持时给出的提示（未安装 chrony / 版本过旧等）。</summary>
    public string Hint { get; init; } = "";
}

// ------------------------------------------------------------------ 音频 / 背光

/// <summary>一个音频输出设备（pactl sink）。</summary>
public sealed class AudioSink
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public bool Muted { get; init; }
    public int VolumePercent { get; init; }
}

/// <summary>音频子系统状态。</summary>
public sealed class AudioStatus
{
    public bool Available { get; init; }
    /// <summary>PipeWire/PulseAudio/ALSA。</summary>
    public string BackendName { get; init; } = "";
    /// <summary>音频命令需要借助哪个用户执行（多用户桌面场景），空=当前用户。</summary>
    public string RunAsUser { get; init; } = "";
    public List<AudioSink> Sinks { get; init; } = new();
    /// <summary>默认输出设备名。</summary>
    public string DefaultSink { get; init; } = "";
    /// <summary>不可用时向用户展示的原因与建议。</summary>
    public string Hint { get; init; } = "";
    public string Error { get; init; } = "";
}

/// <summary>一个背光设备（/sys/class/backlight/*）。</summary>
public sealed class BacklightDevice
{
    public string Name { get; init; } = "";
    public long Brightness { get; init; }
    public long Max { get; init; }
    public int Percent => Max > 0 ? (int)Math.Round(Brightness * 100.0 / Max) : 0;
    public string SysPath => "/sys/class/backlight/" + Name;
}

// ------------------------------------------------------------------ 系统账户

/// <summary>一个可登录的系统账户（getent passwd 条目）。</summary>
public sealed class SystemUser
{
    public string Name { get; init; } = "";
    public int Uid { get; init; }
    public int Gid { get; init; }
    public string Gecos { get; init; } = "";
    public string Home { get; init; } = "";
    public string Shell { get; init; } = "";
    public bool IsSudoer { get; init; }
    /// <summary>密码状态：P=已设置 L=锁定 NP=无密码。</summary>
    public string PasswordState { get; init; } = "";

    public bool IsLocked => PasswordState == "L";
    public bool IsRoot => Uid == 0;
}

/// <summary>账户操作结果（结果对象模式，不抛异常）。</summary>
public sealed class AccountOpResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
}
