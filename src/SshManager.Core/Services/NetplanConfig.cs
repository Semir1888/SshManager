using System.Text;
using SshManager.Core.Models;
using YamlDotNet.RepresentationModel;

namespace SshManager.Core.Services;

/// <summary>单个 netplan 文件的冲突分析结果。</summary>
public sealed class NetplanFileAnalysis
{
    public string Path { get; init; } = "";
    public bool DefinesInterface { get; init; }
    /// <summary>文件中定义的网卡总数。</summary>
    public int DeviceCount { get; init; }
    /// <summary>该网卡是 bond/bridge/vlan 的成员（无法安全接管）。</summary>
    public bool IsMember { get; init; }
    /// <summary>该网卡本身是 bond/bridge/vlan（上层接口才可配置）。</summary>
    public bool IsVirtualDef { get; init; }
    public bool IsCloudInit { get; init; }
    public string Error { get; init; } = "";
}

/// <summary>
/// netplan YAML 的解析/合并/剥离/渲染（纯逻辑，可单测）。
/// 权威接管策略：把目标网卡在所有文件中的定义深度合并成单一权威配置，
/// 用户管理 IPv4 字段（dhcp4/addresses/默认网关/IPv4 DNS），其余字段原样继承。
/// </summary>
public static class NetplanConfig
{
    private static readonly string[] DeviceSections = { "ethernets", "wifis", "bonds", "bridges", "vlans" };
    private static readonly string[] AggSections = { "bonds", "bridges", "vlans" };

    /// <summary>用户管理的 IPv4 字段（接管时会用表单值替换）。</summary>
    private static readonly string[] ManagedKeys =
        { "dhcp4", "addresses", "gateway4", "routes", "nameservers" };

    private static YamlNode? Get(YamlMappingNode map, string key)
    {
        foreach (var pair in map.Children)
        {
            if (pair.Key is YamlScalarNode s && string.Equals(s.Value, key, StringComparison.Ordinal))
                return pair.Value;
        }
        return null;
    }

    private static void Set(YamlMappingNode map, string key, YamlNode value)
    {
        for (var i = 0; i < map.Children.Count; i++)
        {
            if (map.Children[i].Key is YamlScalarNode s && string.Equals(s.Value, key, StringComparison.Ordinal))
            {
                map.Children[i] = new KeyValuePair<YamlNode, YamlNode>(s, value);
                return;
            }
        }
        map.Children.Add(new YamlScalarNode(key), value);
    }

    private static void RemoveKey(YamlMappingNode map, string key)
    {
        for (var i = map.Children.Count - 1; i >= 0; i--)
        {
            if (map.Children[i].Key is YamlScalarNode s && string.Equals(s.Value, key, StringComparison.Ordinal))
                map.Children.RemoveAt(i);
        }
    }

    private static string Scalar(YamlNode? node)
        => node is YamlScalarNode s ? (s.Value ?? "") : "";

    private static bool BoolValue(YamlNode? node)
        => string.Equals(Scalar(node), "true", StringComparison.OrdinalIgnoreCase);

    private static YamlMappingNode? Map(YamlNode? node) => node as YamlMappingNode;

    private static YamlSequenceNode? Seq(YamlNode? node) => node as YamlSequenceNode;

    /// <summary>
    /// 容错：sudo/stderr 泄漏时 YAML 前部可能出现 WARNING/日志行。
    /// 从第一行 network: 开始截取，避免整份配置解析失败。
    /// </summary>
    private static string SanitizeYaml(string text)
    {
        var t = (text ?? "").Replace("\r\n", "\n");
        var lines = t.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("network:", StringComparison.Ordinal))
                return i == 0 ? t : string.Join('\n', lines.Skip(i));
        }
        return t;
    }

    private static YamlMappingNode? ParseRoot(string? yamlText)
    {
        if (string.IsNullOrWhiteSpace(yamlText)) return null;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(SanitizeYaml(yamlText)));
            if (stream.Documents.Count == 0) return null;
            return Map(stream.Documents[0].RootNode);
        }
        catch
        {
            return null;
        }
    }

    private static YamlMappingNode? NetworkOf(YamlMappingNode? root)
        => root != null ? Map(Get(root, "network")) : null;

    /// <summary>解析 netplan get 的有效合并配置。若未定义接口，返回 Source=None。</summary>
    public static PersistentIpConfig ParseEffective(string? yamlText, string iface)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
            return new PersistentIpConfig { Source = IpSourceKind.None };

        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(SanitizeYaml(yamlText)));
            if (stream.Documents.Count == 0) return new PersistentIpConfig { Source = IpSourceKind.None };
            var root = Map(stream.Documents[0].RootNode);
            var network = NetworkOf(root);
            if (network == null) return new PersistentIpConfig { Source = IpSourceKind.None };

            var renderer = Scalar(Get(network, "renderer"));
            var node = FindDevice(network, iface);
            if (node == null) return new PersistentIpConfig { Source = IpSourceKind.None, Renderer = renderer };

            var devRenderer = Scalar(Get(node, "renderer"));
            if (devRenderer.Length > 0) renderer = devRenderer;

            var dhcp = BoolValue(Get(node, "dhcp4"));
            var addresses = new List<Ipv4Address>();
            if (Seq(Get(node, "addresses")) is { } seq)
            {
                foreach (var item in seq.Children)
                {
                    var cidr = Scalar(item).Trim();
                    var addr = ParseCidr(cidr);
                    if (addr != null && !addresses.Contains(addr.Value)) addresses.Add(addr.Value);
                }
            }

            var gateway = "";
            if (Seq(Get(node, "routes")) is { } routes)
            {
                foreach (var item in routes.Children)
                {
                    var route = Map(item);
                    if (route == null) continue;
                    var to = Scalar(Get(route, "to")).Trim();
                    if (!(to.Equals("default", StringComparison.OrdinalIgnoreCase)
                          || to.Equals("0.0.0.0/0", StringComparison.Ordinal)))
                        continue;
                    var via = Scalar(Get(route, "via")).Trim();
                    if (IpValidation.TryParseIPv4Strict(via, out var gw))
                    {
                        gateway = gw;
                        break;
                    }
                }
            }
            if (gateway.Length == 0)
            {
                // 旧版 netplan 的 gateway4
                if (IpValidation.TryParseIPv4Strict(Scalar(Get(node, "gateway4")), out var gw4))
                    gateway = gw4;
            }

            var dns = new List<string>();
            var ns = Map(Get(node, "nameservers"));
            if (ns != null && Seq(Get(ns, "addresses")) is { } dnsSeq)
            {
                foreach (var item in dnsSeq.Children)
                {
                    if (IpValidation.TryParseIPv4Strict(Scalar(item), out var d) && !dns.Contains(d))
                        dns.Add(d);
                }
            }

            var mode = dhcp ? IpMode.Dhcp
                : addresses.Count > 0 ? IpMode.Static
                : IpMode.Disabled;

            return new PersistentIpConfig
            {
                Source = IpSourceKind.Netplan,
                Mode = mode,
                Addresses = addresses,
                Gateway = gateway,
                Dns = dns,
                Renderer = renderer,
                IsAuthoritative = true,
            };
        }
        catch (Exception ex)
        {
            return new PersistentIpConfig
            {
                Source = IpSourceKind.Unknown,
                ReadError = "解析 netplan 配置失败：" + ex.Message,
            };
        }
    }

    private static Ipv4Address? ParseCidr(string s)
    {
        var slash = s.IndexOf('/');
        var ipText = slash > 0 ? s[..slash] : s;
        var prefixText = slash > 0 ? s[(slash + 1)..] : "32";
        if (!IpValidation.TryParseIPv4Strict(ipText, out var ip)) return null;
        if (!IpValidation.TryParsePrefixOrMaskStrict(prefixText, out var prefix)) return null;
        return new Ipv4Address(ip, prefix);
    }

    private static YamlMappingNode? FindDevice(YamlMappingNode network, string iface)
    {
        foreach (var section in new[] { "ethernets", "wifis" })
        {
            var sec = Map(Get(network, section));
            if (sec == null) continue;
            var dev = Map(Get(sec, iface));
            if (dev != null) return dev;
        }
        return null;
    }

    /// <summary>
    /// 分析一个 netplan 文件：是否定义该网卡、网卡总数、是否为聚合成员。
    /// 与旧版不同：match/set-name、cloud-init、多网卡文件都不再视为“复杂”，
    /// 它们都可以通过“继承 + 剥离”安全接管。
    /// </summary>
    public static NetplanFileAnalysis AnalyzeFile(string path, string? yamlText, string iface)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
            return new NetplanFileAnalysis { Path = path, Error = "空文件" };

        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(SanitizeYaml(yamlText)));
            if (stream.Documents.Count == 0)
                return new NetplanFileAnalysis { Path = path, Error = "无 YAML 文档" };

            var network = NetworkOf(Map(stream.Documents[0].RootNode));
            if (network == null) return new NetplanFileAnalysis { Path = path };

            var totalDevices = 0;
            var defines = false;
            var isVirtualDef = false;
            foreach (var section in DeviceSections)
            {
                var sec = Map(Get(network, section));
                if (sec == null) continue;
                foreach (var pair in sec.Children)
                {
                    totalDevices++;
                    if (pair.Key is not YamlScalarNode name) continue;
                    if (!string.Equals(name.Value, iface, StringComparison.Ordinal)) continue;
                    defines = true;
                    if (section is "bonds" or "bridges" or "vlans")
                        isVirtualDef = true;
                }
            }

            // 该网卡是否作为 bond/bridge/vlan 的成员被引用
            var isMember = false;
            foreach (var section in AggSections)
            {
                var sec = Map(Get(network, section));
                if (sec == null) continue;
                foreach (var pair in sec.Children)
                {
                    if (Map(pair.Value) is not { } dev) continue;
                    if (Seq(Get(dev, "interfaces")) is not { } members) continue;
                    foreach (var m in members.Children)
                        if (string.Equals(Scalar(m), iface, StringComparison.Ordinal))
                            isMember = true;
                }
            }

            return new NetplanFileAnalysis
            {
                Path = path,
                DefinesInterface = defines,
                DeviceCount = totalDevices,
                IsMember = isMember,
                IsVirtualDef = isVirtualDef,
                IsCloudInit = path.Contains("cloud-init", StringComparison.OrdinalIgnoreCase),
            };
        }
        catch (Exception ex)
        {
            return new NetplanFileAnalysis { Path = path, Error = ex.Message };
        }
    }

    // ================================================================ 深度合并 / 剥离 / 接管渲染

    /// <summary>
    /// 深度合并：overlay 覆盖 base。mapping 递归合并；标量与序列整体覆盖。
    /// netplan 的文件合并语义即“后文件覆盖先文件的同名叶子”。
    /// </summary>
    internal static void MergeInto(YamlMappingNode base_, YamlMappingNode overlay)
    {
        foreach (var pair in overlay.Children)
        {
            if (pair.Key is not YamlScalarNode keyNode) continue;
            var key = keyNode.Value ?? "";
            var existing = Get(base_, key);
            if (existing is YamlMappingNode existMap && pair.Value is YamlMappingNode overlayMap)
            {
                MergeInto(existMap, overlayMap);
            }
            else
            {
                Set(base_, key, pair.Value);
            }
        }
    }

    private static YamlMappingNode CloneMap(YamlMappingNode src)
    {
        var copy = new YamlMappingNode();
        foreach (var pair in src.Children)
            copy.Children.Add(pair.Key, pair.Value);
        return copy;
    }

    /// <summary>
    /// 把多个文件中对目标网卡的定义按文件顺序深度合并，返回合并后的网卡节点（克隆副本）。
    /// </summary>
    public static YamlMappingNode? MergeDeviceConfigs(
        IEnumerable<(string Path, string Yaml)> files, string iface)
    {
        YamlMappingNode? merged = null;
        foreach (var (_, yaml) in files)
        {
            var network = NetworkOf(ParseRoot(yaml));
            if (network == null) continue;
            var dev = FindDevice(network, iface);
            if (dev == null) continue;
            if (merged == null)
                merged = CloneMap(dev);
            else
                MergeInto(merged, dev);
        }
        return merged;
    }

    /// <summary>序列化节点树为 YAML 文本（无文档头）。</summary>
    public static string SerializeNode(YamlNode node)
    {
        var stream = new YamlStream(new YamlDocument(node));
        var sw = new StringWriter();
        stream.Save(sw, false);
        return sw.ToString().Replace("\r\n", "\n").TrimEnd() + "\n";
    }

    /// <summary>把 SerializeNode 输出的网卡节点文本重新解析为 mapping（继承用）。</summary>
    public static YamlMappingNode? ParseDeviceNode(string? yaml)
        => ParseRoot(yaml);

    /// <summary>
    /// 从文件 YAML 中剥离目标网卡定义。
    /// 返回 (null, true, null) 表示文件剥离后不再包含任何网卡，应整体移除；
    /// 返回 (yaml, false, null) 表示应把原文件替换为剥离后的内容；
    /// 第三个分量非空表示解析失败。
    /// </summary>
    public static (string? NewYaml, bool RemoveFile, string? Error) StripInterface(
        string yamlText, string iface)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(SanitizeYaml(yamlText)));
            if (stream.Documents.Count == 0)
                return (null, true, null);
            var root = Map(stream.Documents[0].RootNode);
            var network = NetworkOf(root);
            if (network == null || FindDevice(network, iface) == null)
                return (null, true, null);

            var totalDevices = 0;
            foreach (var section in DeviceSections)
            {
                var sec = Map(Get(network, section));
                if (sec == null) continue;
                totalDevices += sec.Children.Count;
            }

            foreach (var section in new[] { "ethernets", "wifis" })
            {
                var sec = Map(Get(network, section));
                if (sec == null) continue;
                RemoveKey(sec, iface);
                if (sec.Children.Count == 0)
                    RemoveKey(network, section);
            }

            // 剥离后是否还有网卡定义
            var remaining = 0;
            foreach (var section in DeviceSections)
            {
                if (Map(Get(network, section)) is { } sec)
                    remaining += sec.Children.Count;
            }
            if (remaining == 0)
                return (null, true, null);

            var header =
                "# SshManager：已移除其中的 “" + iface + "” 定义（由 99-sshmanager 接管）。\n" +
                "# 原文件已备份在 /var/lib/sshmanager-net/ 下。\n";
            return (header + SerializeNode(root!), false, null);
        }
        catch (Exception ex)
        {
            return (null, false, "剥离 netplan 文件失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 生成接管后的权威 99 文件：用户表单管理 IPv4 字段 + 原配置其余字段原样继承
    /// （match/set-name/mtu/wakeonlan/optional/accept-ra/IPv6 配置/IPv6 DNS/搜索域/
    /// 非默认路由/access-points 等），保证改 IPv4 不丢任何其他配置。
    /// </summary>
    public static string BuildTakeoverYaml(
        IpConfig cfg, string renderer, string iface, YamlMappingNode? inherited, bool isWifi = false)
    {
        renderer = renderer is "NetworkManager" or "networkd" ? renderer : "networkd";

        var device = new YamlMappingNode();
        if (inherited != null)
        {
            var keep = CloneMap(inherited);
            foreach (var key in ManagedKeys)
                RemoveKey(keep, key);
            // 继承其余全部字段
            foreach (var pair in keep.Children)
                device.Children.Add(pair.Key, pair.Value);
        }

        // ---- 用户管理的 IPv4 字段 ----
        if (cfg.Mode == IpMode.Dhcp)
        {
            Set(device, "dhcp4", new YamlScalarNode("true"));
        }
        else
        {
            Set(device, "dhcp4", new YamlScalarNode("false"));
        }

        if (cfg.Mode == IpMode.Static && cfg.Addresses.Count > 0)
        {
            // netplan 的 addresses 同时容纳 IPv4/IPv6：IPv4 由表单管理，
            // 继承的 IPv6 地址必须原样保留，否则改 IPv4 会丢 IPv6。
            var addrs = new YamlSequenceNode();
            foreach (var a in cfg.Addresses)
                addrs.Add(new YamlScalarNode(a.Cidr));
            if (inherited != null && Seq(Get(inherited, "addresses")) is { } oldAddrs)
            {
                foreach (var item in oldAddrs.Children)
                {
                    // 只保留 IPv6（含 : 的条目）；IPv4 已由表单替换
                    var s = Scalar(item).Trim();
                    if (s.Contains(':'))
                        addrs.Add(item);
                }
            }
            Set(device, "addresses", addrs);
        }
        else if (cfg.Mode == IpMode.Dhcp || cfg.Mode == IpMode.Disabled)
        {
            // DHCP/禁用只管 IPv4：IPv6 静态地址仍需保留
            YamlSequenceNode? addrs = null;
            if (inherited != null && Seq(Get(inherited, "addresses")) is { } oldAddrs2)
            {
                foreach (var item in oldAddrs2.Children)
                {
                    if (Scalar(item).Trim().Contains(':'))
                    {
                        addrs ??= new YamlSequenceNode();
                        addrs.Add(item);
                    }
                }
            }
            if (addrs != null)
                Set(device, "addresses", addrs);
        }

        // 路由：继承非默认路由 + 表单网关生成默认路由
        YamlSequenceNode? routes = null;
        if (inherited != null && Seq(Get(inherited, "routes")) is { } oldRoutes)
        {
            foreach (var r in oldRoutes.Children)
            {
                if (Map(r) is not { } route) continue;
                var to = Scalar(Get(route, "to")).Trim();
                if (to.Equals("default", StringComparison.OrdinalIgnoreCase)
                    || to.Equals("0.0.0.0/0", StringComparison.Ordinal))
                    continue;
                routes ??= new YamlSequenceNode();
                routes.Add(r);
            }
        }
        if (cfg.Mode == IpMode.Static && cfg.Gateway.Length > 0)
        {
            routes ??= new YamlSequenceNode();
            var def = new YamlMappingNode();
            Set(def, "to", new YamlScalarNode("default"));
            Set(def, "via", new YamlScalarNode(cfg.Gateway));
            routes.Add(def);
        }
        if (routes != null)
            Set(device, "routes", routes);

        // DNS：继承 IPv6 DNS + 表单 IPv4 DNS；搜索域等原样继承
        YamlSequenceNode? dnsAddrs = null;
        if (inherited != null
            && Map(Get(inherited, "nameservers")) is { } oldNs
            && Seq(Get(oldNs, "addresses")) is { } oldDns)
        {
            foreach (var d in oldDns.Children)
            {
                var s = Scalar(d).Trim();
                if (s.Length == 0) continue;
                // IPv4 由表单管理；这里只保留 IPv6 DNS
                if (IpValidation.TryParseIPv4Strict(s, out _)) continue;
                dnsAddrs ??= new YamlSequenceNode();
                dnsAddrs.Add(d);
            }
        }
        if (cfg.Mode == IpMode.Static)
        {
            foreach (var d in cfg.Dns)
            {
                dnsAddrs ??= new YamlSequenceNode();
                dnsAddrs.Add(new YamlScalarNode(d));
            }
        }
        if (dnsAddrs != null)
        {
            var ns = new YamlMappingNode();
            // 搜索域等其余 nameservers 子项原样继承
            if (inherited != null && Map(Get(inherited, "nameservers")) is { } oldNs2)
            {
                foreach (var pair in oldNs2.Children)
                {
                    if (pair.Key is YamlScalarNode k
                        && !string.Equals(k.Value, "addresses", StringComparison.Ordinal))
                        ns.Children.Add(pair.Key, pair.Value);
                }
            }
            Set(ns, "addresses", dnsAddrs);
            Set(device, "nameservers", ns);
        }

        var network = new YamlMappingNode();
        Set(network, "version", new YamlScalarNode("2"));
        Set(network, "renderer", new YamlScalarNode(renderer));
        var section = new YamlMappingNode();
        section.Children.Add(new YamlScalarNode(iface), device);
        Set(network, isWifi ? "wifis" : "ethernets", section);

        var root = new YamlMappingNode();
        root.Children.Add(new YamlScalarNode("network"), network);
        return SerializeNode(root);
    }

    /// <summary>校验 netplan get 的有效配置是否与目标完全一致（模式/地址集合/网关/DNS）。</summary>
    public static (bool Ok, string Error) EffectiveMatches(string? effectiveYaml, string iface, IpConfig cfg)
    {
        var effective = ParseEffective(effectiveYaml, iface);
        if (effective.Source == IpSourceKind.Unknown)
            return (false, effective.ReadError);
        if (effective.Source == IpSourceKind.None)
            return (false, "合并后的 netplan 配置中未找到该网卡（可能被其他文件覆盖）。");

        switch (cfg.Mode)
        {
            case IpMode.Dhcp:
                if (effective.Mode != IpMode.Dhcp)
                    return (false, "目标为 DHCP，但有效配置不是 dhcp4: true。");
                if (effective.Addresses.Count > 0)
                    return (false, $"目标为 DHCP，但有效配置仍残留静态地址：[{string.Join(", ", effective.Addresses)}]。");
                return (true, "");

            case IpMode.Disabled:
                if (effective.Mode != IpMode.Disabled)
                    return (false, "目标为禁用 IPv4，但有效配置不是“dhcp4: false 且无地址”。");
                return (true, "");
        }

        if (effective.Mode != IpMode.Static)
            return (false, "目标为静态，但有效配置仍为 DHCP 或已禁用。");

        var want = cfg.Addresses.Select(a => a.Cidr).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var got = effective.Addresses.Select(a => a.Cidr).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!want.SequenceEqual(got))
            return (false, $"有效配置的地址集合不一致：期望 [{string.Join(", ", want)}]，实际 [{string.Join(", ", got)}]。");

        if (!string.Equals(cfg.Gateway, effective.Gateway, StringComparison.Ordinal))
            return (false, $"有效配置的默认网关不一致：期望 {cfg.Gateway}，实际 {effective.Gateway}。");

        var wantDns = cfg.Dns.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var gotDns = effective.Dns.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!wantDns.SequenceEqual(gotDns))
            return (false, $"有效配置的 DNS 不一致：期望 [{string.Join(", ", wantDns)}]，实际 [{string.Join(", ", gotDns)}]。");

        return (true, "");
    }
}
