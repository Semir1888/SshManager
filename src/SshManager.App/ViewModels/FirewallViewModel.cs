using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>UFW 规则行。</summary>
public partial class UfwRuleItemViewModel : ViewModelBase
{
    private readonly FirewallViewModel _parent;
    public required UfwRule Model { get; init; }
    public int Num => Model.Num;
    public string Action => Model.Action;
    public string To => Model.To;
    public string From => Model.From;
    public Avalonia.Media.IBrush ActionBrush => Action.StartsWith("ALLOW")
        ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#10b981"))
        : Action.StartsWith("LIMIT")
            ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#f59e0b"))
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#f43f5e"));

    public UfwRuleItemViewModel(FirewallViewModel parent) => _parent = parent;

    [RelayCommand]
    private Task Edit() => _parent.EditUfwRuleAsync(this);

    [RelayCommand]
    private Task Delete() => _parent.DeleteUfwRuleAsync(this);
}

/// <summary>系统设置-防火墙子页（UFW）：启用/禁用、默认策略、规则增删改。</summary>
public partial class FirewallViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly NetworkService _net;
    private readonly MainWindowViewModel _owner;

    public FirewallViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _net = new NetworkService(session);
        _ = LoadAsync();
    }

    public ObservableCollection<UfwRuleItemViewModel> UfwRules { get; } = new();

    [ObservableProperty] private bool _ufwInstalled = true;
    [ObservableProperty] private bool _ufwActive;
    [ObservableProperty] private string _ufwIncoming = "";
    [ObservableProperty] private string _ufwOutgoing = "";
    [ObservableProperty] private string _ufwStatus = "";
    [ObservableProperty] private bool _ufwBusy;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _addPort = "";
    [ObservableProperty] private string _addProto = "TCP";
    [ObservableProperty] private string _addAction = "允许";
    [ObservableProperty] private string _addFrom = "";
    [ObservableProperty] private string _defaultIncomingChoice = "deny";

    public string UfwToggleText => UfwActive ? "禁用防火墙" : "启用防火墙";

    public IReadOnlyList<string> ProtoChoices { get; } = new[] { "TCP", "UDP", "任意" };
    public IReadOnlyList<string> ActionChoices { get; } = new[] { "允许", "拒绝", "限制" };
    public IReadOnlyList<string> DefaultInChoices { get; } = new[] { "deny", "reject", "allow" };

    partial void OnUfwActiveChanged(bool value) => OnPropertyChanged(nameof(UfwToggleText));

    internal void Cleanup() { }

    [RelayCommand]
    public async Task Refresh()
    {
        if (IsBusy) return;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var st = await _net.GetUfwAsync();
            UfwInstalled = st.Installed;
            UfwActive = st.Active;
            UfwIncoming = st.DefaultIncoming;
            UfwOutgoing = st.DefaultOutgoing;
            DefaultIncomingChoice = st.DefaultIncoming switch
            {
                "allow" => "allow", "reject" => "reject", _ => "deny",
            };
            UfwRules.Clear();
            foreach (var r in st.Rules) UfwRules.Add(new UfwRuleItemViewModel(this) { Model = r });
        }
        catch (Exception ex)
        {
            UfwStatus = "读取防火墙状态失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ToggleUfwAsync()
    {
        if (UfwBusy) return;
        UfwBusy = true;
        try
        {
            var enable = !UfwActive;
            if (enable && !await Dialogs.ConfirmAsync(
                    "启用防火墙",
                    "启用 UFW 后，未明确放行的入站连接都会被拒绝。\n请确认已放行 SSH（22 端口），否则会把自己锁在门外。\n继续？",
                    danger: true, okText: "启用"))
                return;
            var err = await _net.SetUfwEnabledAsync(enable, SudoAsync);
            if (err != null) UfwStatus = "操作失败：" + err;
            else
            {
                UfwStatus = enable ? "防火墙已启用" : "防火墙已禁用";
                _owner.SetStatus(UfwStatus);
                await LoadAsync();
            }
        }
        finally { UfwBusy = false; }
    }

    [RelayCommand]
    private async Task ApplyUfwDefaultAsync()
    {
        if (UfwBusy) return;
        UfwBusy = true;
        try
        {
            var err = await _net.SetUfwDefaultAsync(DefaultIncomingChoice, SudoAsync);
            if (err != null) UfwStatus = "设置失败：" + err;
            else
            {
                UfwStatus = $"默认入站策略已设为 {DefaultIncomingChoice}";
                await LoadAsync();
            }
        }
        finally { UfwBusy = false; }
    }

    [RelayCommand]
    private async Task AddUfwRuleAsync()
    {
        if (UfwBusy) return;
        var port = AddPort.Trim();
        var from = AddFrom.Trim();
        if (port.Length == 0 && from.Length == 0) { UfwStatus = "请填写端口（或来源）。"; return; }
        // 端口允许数字 / 范围（8000:8010）/ 服务名（ssh），具体由 ufw 自行校验
        var cmd = NetworkService.BuildAddRuleCommand(AddAction, port, AddProto, from);
        if (cmd == null) { UfwStatus = "不限来源时必须指定端口。"; return; }

        UfwBusy = true;
        try
        {
            if (!await Dialogs.ConfirmAsync("添加防火墙规则", $"执行：{cmd}", okText: "添加", mono: true))
                return;
            var err = await _net.AddUfwRuleAsync(cmd, SudoAsync);
            if (err != null) UfwStatus = "添加失败：" + err;
            else
            {
                UfwStatus = "规则已添加";
                AddPort = "";
                AddFrom = "";
                await LoadAsync();
            }
        }
        finally { UfwBusy = false; }
    }

    internal async Task DeleteUfwRuleAsync(UfwRuleItemViewModel item)
    {
        if (!await Dialogs.ConfirmAsync("删除防火墙规则",
                $"删除规则 [{item.Num}] {item.Action} {item.To}（来自 {item.From}）？",
                danger: true, okText: "删除"))
            return;
        var err = await _net.DeleteUfwRuleAsync(item.Num, SudoAsync);
        if (err != null) UfwStatus = "删除失败：" + err;
        else { UfwStatus = "规则已删除"; await LoadAsync(); }
    }

    /// <summary>修改规则：弹表单预填解析结果，确认后“删原编号 + 添加新规则”一次执行。</summary>
    internal async Task EditUfwRuleAsync(UfwRuleItemViewModel item)
    {
        var (action, outbound, port, proto, from) = ParseUfwRule(item.Model);
        var dlg = new Views.UfwRuleDialog(true, action, outbound, port, proto, from);
        var ok = await dlg.ShowDialog<bool>(Dialogs.MainWindow!);
        if (!ok) return;

        var cmd = NetworkService.BuildAddRuleCommand(dlg.Action, dlg.Port, dlg.Proto, dlg.From, dlg.Outbound);
        if (cmd == null) { UfwStatus = "不限来源时必须指定端口。"; return; }

        var v6Note = (item.To.Contains("(v6)") || item.From.Contains("(v6)"))
            ? "\n注意：原规则为 IPv6 行，保存后会按服务器设置同时重建 v4/v6。"
            : "";
        if (!await Dialogs.ConfirmAsync("修改防火墙规则",
                $"将删除规则 [{item.Num}] 并添加：\n{cmd}{v6Note}\n\n继续？",
                danger: true, okText: "保存修改", mono: true))
            return;

        UfwBusy = true;
        try
        {
            var err = await _net.ModifyUfwRuleAsync(item.Num, cmd, SudoAsync);
            if (err != null) UfwStatus = "修改失败（原规则可能已被删除，请刷新查看）：" + err;
            else
            {
                UfwStatus = "规则已修改";
                await LoadAsync();
            }
        }
        finally { UfwBusy = false; }
    }

    /// <summary>把 ufw 规则文本解析回表单字段：动作/方向/端口/协议/来源。</summary>
    internal static (string Action, bool Outbound, string Port, string Proto, string From) ParseUfwRule(UfwRule r)
    {
        // 动作 + 方向："ALLOW IN" / "DENY OUT" / "LIMIT" ...
        var act = r.Action ?? "";
        var outbound = act.EndsWith(" OUT", StringComparison.OrdinalIgnoreCase);
        var action = act.StartsWith("ALLOW", StringComparison.OrdinalIgnoreCase) ? "允许"
            : act.StartsWith("DENY", StringComparison.OrdinalIgnoreCase) ? "拒绝"
            : act.StartsWith("LIMIT", StringComparison.OrdinalIgnoreCase) ? "限制"
            : "允许";

        // 目标："22/tcp (OpenSSH)" / "Anywhere" / "8000:8010/udp" → 剥注释
        var to = (r.To ?? "").Trim();
        var cut = to.IndexOf(" (");
        if (cut > 0) to = to[..cut];
        to = to.Trim();
        string port, proto;
        if (to.Length == 0 || to.Equals("Anywhere", StringComparison.OrdinalIgnoreCase))
        {
            port = "";
            proto = "任意";
        }
        else if (to.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase))
        {
            port = to[..^4];
            proto = "TCP";
        }
        else if (to.EndsWith("/udp", StringComparison.OrdinalIgnoreCase))
        {
            port = to[..^4];
            proto = "UDP";
        }
        else
        {
            port = to;
            proto = "任意";
        }

        // 来源："Anywhere" → 空；剥 " (v6)" 注释
        var from = (r.From ?? "").Trim();
        if (from.EndsWith(" (v6)", StringComparison.OrdinalIgnoreCase)) from = from[..^5].Trim();
        if (from.Length == 0 || from.Equals("Anywhere", StringComparison.OrdinalIgnoreCase)) from = "";

        return (action, outbound, port, proto, from);
    }

    // ------------------------------------------------------------------ sudo

    /// <summary>sudo 执行：缺密码或密码错误时弹窗补齐重试。成功返回 null，失败返回错误信息。</summary>
    private async Task<string?> SudoAsync(string command)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var err = await RunSudoAsync(command);
                if (err == null) return null;
                if (!IsSudoPasswordError(err)) return err;
                _session.SudoPassword = null;
            }
            catch (SudoPasswordRequiredException) { /* 继续弹窗 */ }
            catch (Exception ex)
            {
                return ex.Message;
            }

            var (ok, pw) = await Dialogs.InputAsync(
                "sudo 密码",
                $"用户 {_session.Profile.Username} 需要修改防火墙设置，请输入其密码：",
                "", password: true);
            if (!ok || pw.Length == 0)
                return "已取消：未提供 sudo 密码。";
            _session.SudoPassword = pw;
        }
        return "sudo 密码错误或权限不足。";
    }

    private static bool IsSudoPasswordError(string text)
        => text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase)
           || text.Contains("Sorry, try again", StringComparison.OrdinalIgnoreCase)
           || text.Contains("密码不正确", StringComparison.OrdinalIgnoreCase)
           || text.Contains("抱歉，请重试", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> RunSudoAsync(string command)
    {
        var r = await _net.RunSudoShellAsync(command, TimeSpan.FromSeconds(90));
        return r.ExitCode == 0 ? null : (r.Output + " " + r.Error).Trim();
    }
}
