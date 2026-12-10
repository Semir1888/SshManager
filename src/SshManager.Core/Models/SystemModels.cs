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
