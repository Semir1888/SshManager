using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>账户列表行。</summary>
public partial class UserItemViewModel : ViewModelBase
{
    private readonly AccountsViewModel _parent;
    public required SystemUser Model { get; init; }

    public string Name => Model.Name;
    public string UidText => Model.Uid.ToString();
    public string Shell => Model.Shell;
    public string Home => Model.Home;
    public bool IsSudoer => Model.IsSudoer;
    public bool IsRoot => Model.IsRoot;
    public bool IsLocked => Model.IsLocked;

    public string LockedText => Model.IsLocked ? "已锁定" : "";
    public string SudoText => Model.IsSudoer ? "sudo" : "";
    public string SudoActionText => Model.IsSudoer ? "移出 sudo" : "加入 sudo";
    public string LockActionText => Model.IsLocked ? "解锁" : "锁定";
    public string HomeShellText => $"{Model.Home} · {Model.Shell}";

    public bool CanDelete => !Model.IsRoot;
    public bool CanToggleSudo => !Model.IsRoot;
    public bool CanLock => !Model.IsRoot;

    public UserItemViewModel(AccountsViewModel parent) => _parent = parent;

    [RelayCommand]
    private Task ChangePassword() => _parent.ChangePasswordAsync(this);

    [RelayCommand]
    private Task ToggleSudo() => _parent.ToggleSudoAsync(this);

    [RelayCommand]
    private Task ToggleLock() => _parent.ToggleLockAsync(this);

    [RelayCommand]
    private Task Delete() => _parent.DeleteUserAsync(this);
}

/// <summary>系统设置-账户子页：用户列表、创建、改密码、sudo 组、锁定、删除。</summary>
public partial class AccountsViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;
    private readonly AccountService _accounts;
    private bool _loaded;

    public AccountsViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _accounts = new AccountService(session);
    }

    public ObservableCollection<UserItemViewModel> Users { get; } = new();

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "";

    internal void Cleanup() { }

    /// <summary>首次切入该子页时加载（涉及 getent/passwd -S，避免连接时的多余命令）。</summary>
    internal async Task ActivateAsync()
    {
        if (_loaded) return;
        _loaded = true;
        await ReloadAsync();
    }

    [RelayCommand]
    public async Task Reload()
    {
        _loaded = true;
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        IsBusy = true;
        try
        {
            var users = await _accounts.ListUsersAsync();
            var names = users.Select(u => u.Name).ToList();
            var states = await _accounts.GetPasswordStatesAsync(names);

            Users.Clear();
            foreach (var u in users)
            {
                var withState = states.TryGetValue(u.Name, out var st) ? st : "";
                Users.Add(new UserItemViewModel(this)
                {
                    Model = new SystemUser
                    {
                        Name = u.Name, Uid = u.Uid, Gid = u.Gid, Gecos = u.Gecos,
                        Home = u.Home, Shell = u.Shell, IsSudoer = u.IsSudoer,
                        PasswordState = withState,
                    },
                });
            }
            StatusText = $"共 {Users.Count} 个账户";
        }
        catch (Exception ex)
        {
            StatusText = "读取账户列表失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task AddUser()
    {
        var dlg = new Views.AddUserDialog();
        var ok = await dlg.ShowDialog<bool>(Dialogs.MainWindow!);
        if (!ok) return;

        IsBusy = true;
        StatusText = $"正在创建用户 {dlg.Username} …";
        try
        {
            var r = await _accounts.AddUserAsync(
                dlg.Username, dlg.Password, dlg.AddToSudo, dlg.CreateHome, "/bin/bash", SudoAsync);
            if (!r.Ok)
            {
                StatusText = "创建失败：" + r.Error;
                _owner.SetStatus("创建用户失败", error: true);
            }
            else
            {
                StatusText = $"用户 {dlg.Username} 已创建";
                _owner.SetStatus($"用户 {dlg.Username} 已创建");
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    internal async Task ChangePasswordAsync(UserItemViewModel item)
    {
        var (ok, pw) = await Dialogs.InputAsync(
            $"修改 {item.Name} 的密码",
            $"输入用户 “{item.Name}” 的新密码（至少 6 个字符）：",
            "", password: true, okText: "修改");
        if (!ok || pw.Length == 0) return;

        IsBusy = true;
        try
        {
            var err = await _accounts.SetPasswordAsync(item.Name, pw, SudoAsync);
            if (err != null)
            {
                StatusText = $"修改 {item.Name} 密码失败：" + err;
                _owner.SetStatus("修改密码失败", error: true);
            }
            else
            {
                StatusText = $"已修改 {item.Name} 的密码";
                _owner.SetStatus($"已修改 {item.Name} 的密码");
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    internal async Task ToggleSudoAsync(UserItemViewModel item)
    {
        var toSudo = !item.IsSudoer;
        if (!await Dialogs.ConfirmAsync(
                "管理员权限",
                toSudo
                    ? $"把用户 “{item.Name}” 加入 sudo 组（获得管理员权限）？"
                    : $"把用户 “{item.Name}” 移出 sudo 组（撤销管理员权限）？",
                okText: toSudo ? "加入 sudo" : "移出 sudo",
                danger: !toSudo))
            return;

        IsBusy = true;
        try
        {
            var err = await _accounts.SetSudoAsync(item.Name, toSudo, SudoAsync);
            if (err != null) StatusText = "操作失败：" + err;
            else
            {
                StatusText = toSudo ? $"{item.Name} 已加入 sudo 组" : $"{item.Name} 已移出 sudo 组";
                _owner.SetStatus(StatusText);
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    internal async Task ToggleLockAsync(UserItemViewModel item)
    {
        var toLock = !item.IsLocked;
        if (!await Dialogs.ConfirmAsync(
                toLock ? "锁定账户" : "解锁账户",
                toLock
                    ? $"锁定后 “{item.Name}” 将无法登录（不影响已建立的 SSH 会话）。继续？"
                    : $"恢复 “{item.Name}” 的登录能力。继续？",
                danger: toLock, okText: toLock ? "锁定" : "解锁"))
            return;

        IsBusy = true;
        try
        {
            var err = await _accounts.SetLockedAsync(item.Name, toLock, SudoAsync);
            if (err != null) StatusText = "操作失败：" + err;
            else
            {
                StatusText = toLock ? $"{item.Name} 已锁定" : $"{item.Name} 已解锁";
                _owner.SetStatus(StatusText);
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    internal async Task DeleteUserAsync(UserItemViewModel item)
    {
        if (item.IsRoot) return;
        if (!await Dialogs.ConfirmAsync(
                "删除用户",
                $"删除用户 “{item.Name}”（UID {item.UidText}）及其家目录 {item.Home}？\n此操作不可恢复。",
                danger: true, okText: "删除"))
            return;

        IsBusy = true;
        try
        {
            var err = await _accounts.DeleteUserAsync(item.Name, removeHome: true, SudoAsync);
            if (err != null) StatusText = "删除失败：" + err;
            else
            {
                StatusText = $"用户 {item.Name} 已删除";
                _owner.SetStatus(StatusText);
                await ReloadAsync();
            }
        }
        finally { IsBusy = false; }
    }

    // ------------------------------------------------------------------ sudo

    /// <summary>sudo 执行：缺密码或密码错误时弹窗补齐重试。成功返回 null，失败返回错误信息。</summary>
    private async Task<string?> SudoAsync(string command)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var r = await _session.RunAsync(
                    _session.WrapSudoShell(command), TimeSpan.FromSeconds(90));
                if (r.ExitCode == 0) return null;
                var err = (r.Output + " " + r.Error).Trim();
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
                $"用户 {_session.Profile.Username} 需要修改账户设置，请输入其密码：",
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
}
