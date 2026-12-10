using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SshManager.App.Services;
using SshManager.Core;
using SshManager.Core.Models;
using SshManager.Core.Services;

namespace SshManager.App.ViewModels;

/// <summary>
/// 系统设置-声音与显示子页：输出音量（PipeWire/PulseAudio pactl，ALSA 兜底）
/// 与屏幕背光（/sys/class/backlight）。音量/亮度均用 −10%/+10% 按钮步进，
/// 连续点击经防抖合并下发，避免 SSH 命令洪水；音量另提供「播放测试音」确认语音播报。
/// </summary>
public partial class SoundDisplayViewModel : ViewModelBase
{
    private readonly SshSession _session;
    private readonly MainWindowViewModel _owner;
    private readonly AudioService _audio;
    private readonly BacklightService _backlight;
    private bool _loaded;
    /// <summary>UI 回填抑制（嵌套安全）：深度 &gt; 0 时属性变更只更新显示、不触发下发。
    /// 用计数而非布尔：OnSelectedSinkChanged/OnSelectedDeviceChanged 自身也会回填，
    /// 嵌套时布尔会被内层提前复位导致外层失效。</summary>
    private int _loadingDepth;
    private bool LoadingUi => _loadingDepth > 0;
    private void BeginUiFill() => _loadingDepth++;
    private void EndUiFill()
    {
        if (_loadingDepth > 0) _loadingDepth--;
    }
    private CancellationTokenSource? _volCts;
    private CancellationTokenSource? _briCts;

    public SoundDisplayViewModel(SshSession session, MainWindowViewModel owner)
    {
        _session = session;
        _owner = owner;
        _audio = new AudioService(session);
        _backlight = new BacklightService(session);
    }

    internal void Cleanup()
    {
        _volCts?.Cancel();
        _briCts?.Cancel();
    }

    // ------------------------------------------------------------------ 音频

    [ObservableProperty] private bool _audioAvailable;
    [ObservableProperty] private string _audioHint = "";
    [ObservableProperty] private string _audioBackend = "";
    [ObservableProperty] private string _audioStatus = "";
    [ObservableProperty] private ObservableCollection<AudioSink> _sinks = new();
    [ObservableProperty] private AudioSink? _selectedSink;
    [ObservableProperty] private double _volumePercent;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _audioBusy;
    [ObservableProperty] private bool _testing;

    public bool CanAdjustVolume => AudioAvailable && SelectedSink != null && !AudioBusy && !IsBusy;
    public bool CanPlayTest => AudioAvailable && SelectedSink != null && !AudioBusy && !IsBusy && !Testing;
    public string MuteText => IsMuted ? "取消静音" : "静音";
    public string VolumeText => ((int)Math.Round(VolumePercent)) + "%";
    public int VolumePercentInt => (int)Math.Round(VolumePercent);
    public string PlayTestText => Testing ? "播放中…" : "播放测试音";

    partial void OnSelectedSinkChanged(AudioSink? value)
    {
        BeginUiFill();
        if (value != null)
        {
            VolumePercent = Math.Clamp(value.VolumePercent, 0, 100);
            IsMuted = value.Muted;
        }
        EndUiFill();
        OnPropertyChanged(nameof(CanAdjustVolume));
        OnPropertyChanged(nameof(CanPlayTest));
    }

    partial void OnIsMutedChanged(bool value) => OnPropertyChanged(nameof(MuteText));

    partial void OnVolumePercentChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(VolumePercentInt));
        if (LoadingUi) return;
        ScheduleVolumeApply();
    }

    partial void OnTestingChanged(bool value) => OnPropertyChanged(nameof(PlayTestText));

    /// <summary>连续点击步进后 450ms 才真正下发（连点合并为一次 SSH 命令）。</summary>
    private void ScheduleVolumeApply()
    {
        _volCts?.Cancel();
        _volCts = new CancellationTokenSource();
        var token = _volCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, token);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => _ = ApplyVolumeAsync());
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task ApplyVolumeAsync()
    {
        var sink = SelectedSink;
        if (sink == null) return;
        // 其他音频命令（静音/默认设备）执行中 → 最多等 2 秒再下发，避免丢掉本次音量
        for (var i = 0; i < 20 && AudioBusy; i++) await Task.Delay(100);
        if (AudioBusy) return;
        AudioBusy = true;
        try
        {
            var err = await RunAudioWithSudoRetryAsync(
                () => _audio.SetVolumeAsync(sink.Index, VolumePercentInt, SudoAsync));
            if (err != null) AudioStatus = "设置音量失败：" + err;
            else
            {
                AudioStatus = $"音量已设置为 {VolumePercentInt}%（{sink.Description}）";
                _owner.SetStatus(AudioStatus);
            }
        }
        finally
        {
            AudioBusy = false;
        }
    }

    /// <summary>步进音量（±10%）；属性 setter 触发防抖下发，连点自动合并。</summary>
    private Task StepVolume(int delta)
    {
        if (SelectedSink == null) return Task.CompletedTask;
        VolumePercent = Math.Clamp(VolumePercent + delta, 0, 100);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task VolumeMinus() => StepVolume(-10);

    [RelayCommand]
    private Task VolumePlus() => StepVolume(10);

    /// <summary>
    /// 播放测试音：确认现场扬声器/播报链路正常。后端逐级回退
    /// （TTS 语音 → 系统音效 → 正弦音），返回实际使用的播报方式。
    /// </summary>
    [RelayCommand]
    private async Task PlayTest()
    {
        var sink = SelectedSink;
        if (sink == null || Testing) return;
        Testing = true;
        try
        {
            string? err;
            string method;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    (err, method) = await _audio.PlayTestAsync(sink.Index);
                    break;
                }
                catch (SudoPasswordRequiredException)
                {
                    if (attempt >= 2) { err = "sudo 密码错误或权限不足。"; method = ""; break; }
                    var (ok, pw) = await Dialogs.InputAsync(
                        "sudo 密码",
                        $"桌面会话属于其他用户，播放测试音需借助 sudo 切换用户。\n请输入用户 {_session.Profile.Username} 的密码：",
                        "", password: true);
                    if (!ok || pw.Length == 0) { err = "已取消：未提供 sudo 密码。"; method = ""; break; }
                    _session.SudoPassword = pw;
                }
                catch (Exception ex)
                {
                    err = ex.Message; method = ""; break;
                }
            }

            if (err == null)
            {
                AudioStatus = $"测试音已播放（{method}）——请到现场确认能听到声音。";
                if (IsMuted)
                    AudioStatus += " 注意：当前设备处于静音状态，若听不到请先取消静音再试。";
                _owner.SetStatus(AudioStatus);
            }
            else
            {
                AudioStatus = "播放测试音失败：" + err;
            }
        }
        finally
        {
            Testing = false;
        }
    }

    [RelayCommand]
    private async Task ToggleMuteAsync()
    {
        var sink = SelectedSink;
        if (sink == null) return;
        var target = !IsMuted;
        AudioBusy = true;
        try
        {
            var err = await RunAudioWithSudoRetryAsync(() => _audio.SetMuteAsync(sink.Index, target, SudoAsync));
            if (err != null) AudioStatus = "设置静音失败：" + err;
            else
            {
                IsMuted = target;
                // 替换集合项后把选中项指回新对象，否则 ComboBox 选择被清空（同背光修复）
                var newSink = new AudioSink { Index = sink.Index, Name = sink.Name,
                    Description = sink.Description, Muted = target, VolumePercent = sink.VolumePercent };
                BeginUiFill();
                ReplaceSink(sink, newSink);
                SelectedSink = newSink;
                EndUiFill();
                AudioStatus = target ? "已静音" : "已取消静音";
                _owner.SetStatus(AudioStatus);
            }
        }
        finally
        {
            AudioBusy = false;
        }
    }

    [RelayCommand]
    private async Task SetDefaultSinkAsync()
    {
        var sink = SelectedSink;
        if (sink == null) return;
        AudioBusy = true;
        try
        {
            var err = await RunAudioWithSudoRetryAsync(() => _audio.SetDefaultAsync(sink.Index));
            if (err != null) AudioStatus = "设置默认输出失败：" + err;
            else
            {
                AudioStatus = $"默认输出设备已设为 {sink.Description}";
                _owner.SetStatus(AudioStatus);
            }
        }
        finally
        {
            AudioBusy = false;
        }
    }

    partial void OnAudioBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAdjustVolume));
        OnPropertyChanged(nameof(CanPlayTest));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAdjustVolume));
        OnPropertyChanged(nameof(CanPlayTest));
        OnPropertyChanged(nameof(CanAdjustBrightness));
    }

    private void ReplaceSink(AudioSink oldSink, AudioSink newSink)
    {
        var idx = Sinks.IndexOf(oldSink);
        if (idx >= 0) Sinks[idx] = newSink;
    }

    // ------------------------------------------------------------------ 背光

    [ObservableProperty] private bool _brightnessAvailable;
    [ObservableProperty] private string _brightnessHint = "";
    [ObservableProperty] private string _brightnessStatus = "";
    [ObservableProperty] private ObservableCollection<BacklightDevice> _devices = new();
    [ObservableProperty] private BacklightDevice? _selectedDevice;
    [ObservableProperty] private double _brightnessPercent;

    public bool CanAdjustBrightness => BrightnessAvailable && SelectedDevice != null && !IsBusy;
    public string BrightnessText => SelectedDevice == null ? "—"
        : $"{(int)Math.Round(BrightnessPercent)}%（{SelectedDevice.Max * (long)Math.Round(BrightnessPercent) / 100} / {SelectedDevice.Max}）";
    public int BrightnessPercentInt => (int)Math.Round(BrightnessPercent);

    partial void OnSelectedDeviceChanged(BacklightDevice? value)
    {
        BeginUiFill();
        if (value != null) BrightnessPercent = Math.Clamp(value.Percent, 0, 100);
        EndUiFill();
        OnPropertyChanged(nameof(CanAdjustBrightness));
        OnPropertyChanged(nameof(BrightnessText));
    }

    partial void OnBrightnessPercentChanged(double value)
    {
        OnPropertyChanged(nameof(BrightnessText));
        OnPropertyChanged(nameof(BrightnessPercentInt));
        if (LoadingUi) return;
        ScheduleBrightnessApply();
    }

    private void ScheduleBrightnessApply()
    {
        _briCts?.Cancel();
        _briCts = new CancellationTokenSource();
        var token = _briCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600, token);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => _ = ApplyBrightnessAsync());
            }
            catch (OperationCanceledException) { }
        });
    }

    [RelayCommand]
    private Task BrightnessMinus() => StepBrightness(-10);

    [RelayCommand]
    private Task BrightnessPlus() => StepBrightness(10);

    /// <summary>步进亮度（±10%）；属性 setter 会触发防抖下发。</summary>
    private Task StepBrightness(int delta)
    {
        if (SelectedDevice == null) return Task.CompletedTask;
        BrightnessPercent = Math.Clamp(BrightnessPercent + delta, 0, 100);
        return Task.CompletedTask;
    }

    private async Task ApplyBrightnessAsync()
    {
        var dev = SelectedDevice;
        if (dev == null) return;
        var value = dev.Max * BrightnessPercentInt / 100;
        var err = await _backlight.SetAsync(dev, value, SudoAsync);
        if (err != null) BrightnessStatus = "设置亮度失败：" + err;
        else
        {
            // 用新对象回填最新数值。注意：ComboBox 选中项被替换时 Avalonia 会把选择清空
            // 并把 null 推回 SelectedDevice（下拉框被清空、按钮全部禁用），
            // 因此必须在防抖抑制期内把选中项显式指回新对象。
            var userPercent = BrightnessPercentInt;   // 先留住用户设定的百分比
            var newDev = new BacklightDevice { Name = dev.Name, Brightness = value, Max = dev.Max };
            var idx = Devices.IndexOf(dev);
            BeginUiFill();
            if (idx >= 0) Devices[idx] = newDev;
            SelectedDevice = newDev;
            BrightnessPercent = Math.Clamp(userPercent, 0, 100);   // 防整数往返漂移（Max 很小时）
            EndUiFill();
            BrightnessStatus = $"亮度已设置为 {BrightnessPercentInt}%（{value}/{dev.Max}）";
            _owner.SetStatus(BrightnessStatus);
        }
    }

    // ------------------------------------------------------------------ 加载

    /// <summary>首次切入该子页时加载。</summary>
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
            // ---- 音频
            try
            {
                var st = await _audio.GetStatusAsync();
                AudioAvailable = st.Available;
                AudioHint = st.Hint;
                AudioBackend = st.Available ? st.BackendName : "";
                BeginUiFill();
                var prevSink = SelectedSink?.Name;
                Sinks.Clear();
                foreach (var s in st.Sinks) Sinks.Add(s);
                SelectedSink = st.Sinks.FirstOrDefault(s => s.Name == prevSink)
                               ?? st.Sinks.FirstOrDefault(s => s.Name == st.DefaultSink)
                               ?? st.Sinks.FirstOrDefault();
                EndUiFill();
                if (st.Available)
                    AudioStatus = st.RunAsUser.Length > 0
                        ? $"音频服务：{st.BackendName}（经用户 {st.RunAsUser} 的桌面会话）"
                        : $"音频服务：{st.BackendName}";
                else _volCts?.Cancel();
                if (st.Available && IsMuted)
                    AudioStatus += " 当前设备已静音。";
            }
            catch (Exception ex)
            {
                AudioAvailable = false;
                AudioHint = "读取音频状态失败：" + ex.Message;
            }

            // ---- 背光
            try
            {
                var devs = await _backlight.ListAsync();
                BrightnessAvailable = devs.Count > 0;
                BeginUiFill();
                var prevDev = SelectedDevice?.Name;
                Devices.Clear();
                foreach (var d in devs) Devices.Add(d);
                SelectedDevice = devs.FirstOrDefault(d => d.Name == prevDev) ?? devs.FirstOrDefault();
                EndUiFill();
                if (devs.Count == 0)
                {
                    _briCts?.Cancel();
                    BrightnessHint = "未检测到背光设备（/sys/class/backlight 为空）。" +
                                     "台式机外接显示器请在显示器菜单调节，或安装 ddcutil 支持 DDC/CI。";
                    BrightnessStatus = "";
                }
                else BrightnessStatus = "点击 −10% / +10% 按钮调节，连续点击自动合并下发。";
            }
            catch (Exception ex)
            {
                BrightnessAvailable = false;
                BrightnessHint = "读取背光状态失败：" + ex.Message;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [ObservableProperty] private bool _isBusy;

    // ------------------------------------------------------------------ sudo

    /// <summary>音频操作：跨用户桌面（sudo -u）需要密码时弹窗补齐后重试。</summary>
    private async Task<string?> RunAudioWithSudoRetryAsync(Func<Task<string?>> op)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await op();
            }
            catch (SudoPasswordRequiredException)
            {
                var (ok, pw) = await Dialogs.InputAsync(
                    "sudo 密码",
                    $"桌面会话属于其他用户，调节音量需借助 sudo 切换用户。\n请输入用户 {_session.Profile.Username} 的密码：",
                    "", password: true);
                if (!ok || pw.Length == 0) return "已取消：未提供 sudo 密码。";
                _session.SudoPassword = pw;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
        return "sudo 密码错误或权限不足。";
    }

    /// <summary>sudo 执行（背光写 sysfs 等）：缺密码或密码错误时弹窗补齐重试。</summary>
    private async Task<string?> SudoAsync(string command)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var r = await _session.RunAsync(
                    _session.WrapSudoShell(command), TimeSpan.FromSeconds(30));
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
                $"用户 {_session.Profile.Username} 需要修改显示亮度，请输入其密码：",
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
