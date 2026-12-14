using System.Text.Json;

namespace SshManager.App.Services;

/// <summary>
/// 界面偏好持久化（%APPDATA%/SshManager/ui.json）：
/// 侧栏收起状态、主题等，启动时恢复上次的选择。
/// </summary>
public sealed class UiSettings
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>最近一次 Load 的实例（供终端字号等局部偏好直接读写；与 MainWindowViewModel 持有的是同一对象）。</summary>
    public static UiSettings Current { get; private set; } = new();

    public bool SidebarCollapsed { get; set; }
    public bool DarkTheme { get; set; } = true;
    public int TransfersDrawerHeight { get; set; } = 240;
    /// <summary>终端字号（Ctrl+滚轮 / Ctrl+±0 调节，重启保持）。</summary>
    public int TerminalFontSize { get; set; } = 13;

    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SshManager");

    private static string FilePath => Path.Combine(Dir, "ui.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath));
                if (s != null) return Current = s;
            }
        }
        catch { /* 损坏则使用默认值 */ }
        return Current = new UiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { /* 保存失败不影响使用 */ }
    }
}
