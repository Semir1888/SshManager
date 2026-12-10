namespace SshManager.Core.Models;

/// <summary>一个 IPv4 地址及其前缀长度。</summary>
public readonly record struct Ipv4Address(string Address, int Prefix)
{
    public string Cidr => $"{Address}/{Prefix}";
    public override string ToString() => Cidr;
}

/// <summary>IPv4 配置模式（与 Ubuntu 网络设置的“方法”一致）。</summary>
public enum IpMode
{
    Dhcp,
    Static,
    /// <summary>禁用 IPv4（dhcp4: false 且无地址；IPv6 不受影响）。</summary>
    Disabled,
}

/// <summary>持久化 IPv4 配置的来源。</summary>
public enum IpSourceKind
{
    None,
    Netplan,
    NetworkManager,
    RuntimeOnly,
    Unknown,
}

/// <summary>对单个 netplan 文件的接管动作。</summary>
public enum NetplanTakeoverAction
{
    /// <summary>该文件未定义目标网卡，无需处理。</summary>
    None,
    /// <summary>文件只定义了目标网卡：备份后整体移除。</summary>
    RemoveFile,
    /// <summary>文件定义了多张网卡：备份后原位剥离目标网卡（保留其余网卡）。</summary>
    StripInterface,
}

/// <summary>接管计划中的一个 netplan 文件。</summary>
public sealed class NetplanTakeoverFile
{
    public string Path { get; init; } = "";
    public NetplanTakeoverAction Action { get; init; }
    /// <summary>文件是否由 cloud-init 生成（接管后需禁用其网络配置防重建）。</summary>
    public bool IsCloudInit { get; init; }
    /// <summary>文件中定义的网卡总数。</summary>
    public int DeviceCount { get; init; }
    /// <summary>UI 展示用的说明文本。</summary>
    public string Detail { get; init; } = "";
    /// <summary>文件原始 YAML（剥离/继承用，已读取成功）。</summary>
    public string Yaml { get; init; } = "";
}

/// <summary>netplan 权威接管计划：把目标网卡的所有定义收敛到单一 99 文件。</summary>
public sealed class NetplanTakeoverPlan
{
    public List<NetplanTakeoverFile> Files { get; } = new();
    /// <summary>无法安全接管的具体原因（非空则拒绝应用）。</summary>
    public List<string> Blockers { get; } = new();
    /// <summary>定义该网卡的全部来源文件（含我们自己的 99 文件）。</summary>
    public List<string> SourceFiles { get; } = new();
    /// <summary>该网卡跨文件深度合并后的定义（YAML 文本，用于继承与剥离）。</summary>
    public string MergedYaml { get; set; } = "";
    /// <summary>是否需要禁用 cloud-init 网络配置（接管了 cloud-init 文件时）。</summary>
    public bool DisableCloudInit { get; set; }
    /// <summary>部分文件读取失败（可能需要 sudo）。</summary>
    public string ReadError { get; set; } = "";

    /// <summary>需要处理的文件（RemoveFile / StripInterface）。</summary>
    public IReadOnlyList<NetplanTakeoverFile> AffectedFiles
        => Files.Where(f => f.Action != NetplanTakeoverAction.None).ToList();

    public bool NeedTakeover => AffectedFiles.Count > 0;
}

/// <summary>从 netplan / NetworkManager 读到的持久化配置（不是运行时租约）。</summary>
public sealed class PersistentIpConfig
{
    public IpSourceKind Source { get; init; } = IpSourceKind.None;
    public IpMode Mode { get; init; } = IpMode.Dhcp;
    public List<Ipv4Address> Addresses { get; init; } = new();
    public string Gateway { get; init; } = "";
    public List<string> Dns { get; init; } = new();
    public string Renderer { get; init; } = "";          // NetworkManager / networkd
    public string PrimaryFile { get; init; } = "";
    public List<string> SourceFiles { get; init; } = new();
    /// <summary>netplan 接管计划（Source 为 netplan 时非空）。</summary>
    public NetplanTakeoverPlan? Takeover { get; init; }
    public string NmConnectionName { get; init; } = "";
    public string NmUuid { get; init; } = "";
    public string NmFile { get; init; } = "";
    public bool NmEphemeral { get; init; }               // /run 或只读/未保存连接
    public bool IsAuthoritative { get; init; }
    public string ReadError { get; init; } = "";

    public bool IsDhcp => Mode == IpMode.Dhcp;
}

/// <summary>一次网络环境探测结果。</summary>
public sealed class NetworkEnvironment
{
    public bool NetplanInstalled { get; init; }
    public bool NetplanGetSupported { get; init; }
    public string NetplanVersion { get; init; } = "";
    public bool NmInstalled { get; init; }
    public bool NmRunning { get; init; }
    public bool CloudInitPresent { get; init; }
    public bool IpJsonSupported { get; init; }
    public List<string> NetplanFiles { get; init; } = new();
    /// <summary>$SSH_CONNECTION 第 3 段（服务端 IP），用于判断改 IP 是否会断线。</summary>
    public string SshServerIp { get; init; } = "";
    public string ReadError { get; init; } = "";
}

/// <summary>一次 IP 下发的完整计划（确认框展示 + 实际执行）。</summary>
public sealed class IpApplyPlan
{
    public string Backend { get; init; } = "";           // netplan / nm
    public string Target { get; init; } = "";            // netplan 文件或 NM UUID
    public string Renderer { get; init; } = "";
    public string Preview { get; init; } = "";           // 不含 sudo 密码
    public string BackupRoot { get; init; } = "";        // /var/lib/sshmanager-net
    public bool NeedTakeover { get; init; }
    public List<string> TakeoverFiles { get; init; } = new();
    /// <summary>接管的逐文件动作（含原文件内容，供剥离计算）。</summary>
    public IReadOnlyList<NetplanTakeoverFile> TakeoverDetails { get; init; } = Array.Empty<NetplanTakeoverFile>();
    /// <summary>接管动作的逐文件说明（确认框展示）。</summary>
    public List<string> TakeoverSummary { get; init; } = new();
    /// <summary>接管的同时禁用 cloud-init 网络配置（Ubuntu 官方做法，防止重启重建）。</summary>
    public bool DisableCloudInit { get; init; }
    public List<string> Warnings { get; init; } = new();
    public List<string> Errors { get; init; } = new();
    public bool SshIpRemoved { get; init; }
    public bool SshIpRemovedUnknown { get; init; }
    public string SshServerIp { get; init; } = "";
    /// <summary>网卡名（已剥离 @peer）。</summary>
    public string Iface { get; init; } = "";
    public IpConfigSnapshot? TargetConfig { get; init; }
}

/// <summary>计划中要写入的目标配置（与 IpConfig 解耦，便于纯逻辑测试）。</summary>
public sealed class IpConfigSnapshot
{
    public IpMode Mode { get; init; }
    public List<Ipv4Address> Addresses { get; init; } = new();
    public string Gateway { get; init; } = "";
    public List<string> Dns { get; init; } = new();
}

/// <summary>应用结果。</summary>
public sealed class IpApplyResult
{
    public bool Success { get; init; }
    public bool Committed { get; init; }
    public bool RolledBack { get; init; }
    public bool Pending { get; init; }
    public string Message { get; init; } = "";
    public string Error { get; init; } = "";
    public string Token { get; init; } = "";
    public string Target { get; init; } = "";
    public bool SessionLost { get; init; }
}

/// <summary>服务器上等待确认（120 秒看门狗）的变更。</summary>
public sealed class PendingIpChange
{
    public string Token { get; init; } = "";
    public string Iface { get; init; } = "";
    public string Backend { get; init; } = "";
    public string Target { get; init; } = "";
    public long DeadlineEpoch { get; init; }
    public long ServerNowEpoch { get; init; }
    public int RemainingSeconds { get; init; }
    public bool Committed { get; init; }
    public bool RolledBack { get; init; }
    public string Summary { get; init; } = "";
    public string Result { get; init; } = "";
}
