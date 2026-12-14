using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using SshManager.App.Services;
using SshManager.App.Services.Terminal;
using SshManager.App.ViewModels;

namespace SshManager.App.Views;

/// <summary>
/// 终端渲染控件：等宽字符网格绘制（256 色 + RGB + 粗体/反色）+ 键盘输入映射 +
/// 回滚滚轮查看 + 文本选择/复制/搜索/字号缩放（对标 Windows Terminal）。
/// 配色跟随应用主题（深/浅两套）。每个字符独立锚定在自己的
/// 单元格内（字符缓存，居中绘制），与背景色块、光标三者严格同一网格，
/// 不随行长累积偏移；光标为 Windows 控制台风格的细竖线并闪烁（失焦常亮）。
/// 选择区域按“顶部锚定绝对行号”存储：流式输出滚动时选择始终钉在同一批文本上。
/// </summary>
public class TerminalControl : Control
{
    // ------------------------------------------------------------ 依赖属性

    public static readonly StyledProperty<TerminalViewModel?> TerminalProperty =
        AvaloniaProperty.Register<TerminalControl, TerminalViewModel?>(nameof(Terminal));

    public TerminalViewModel? Terminal
    {
        get => GetValue(TerminalProperty);
        set => SetValue(TerminalProperty, value);
    }

    /// <summary>用户按 Ctrl+Shift+F：由视图打开搜索栏（控件自身不持有搜索 UI）。</summary>
    public event Action? SearchRequested;

    // ------------------------------------------------------------ 主题配色

    /// <summary>一套终端主题：背景/前景/光标 + 基础 16 色。</summary>
    private sealed record TermTheme(Color Bg, Color Fg, Color Cursor, Color[] Base16);

    // 深色主题（沿用原配色）
    private static readonly Color[] DarkBase16 =
    {
        Color.Parse("#1c1f26"), Color.Parse("#cc0401"), Color.Parse("#19cb00"), Color.Parse("#cecb00"),
        Color.Parse("#0d73cc"), Color.Parse("#cb1ed1"), Color.Parse("#0dcdcd"), Color.Parse("#dddddd"),
        Color.Parse("#767676"), Color.Parse("#f2201f"), Color.Parse("#23fd00"), Color.Parse("#ffad0c"),
        Color.Parse("#1a8fff"), Color.Parse("#fd28ff"), Color.Parse("#14ffff"), Color.Parse("#ffffff"),
    };

    // 浅色主题（浅底友好的亮度适配版）
    private static readonly Color[] LightBase16 =
    {
        Color.Parse("#616161"), Color.Parse("#a31705"), Color.Parse("#0c7a0c"), Color.Parse("#8b6c00"),
        Color.Parse("#0d4faf"), Color.Parse("#8c2fa8"), Color.Parse("#0b7c7c"), Color.Parse("#c9c9c9"),
        Color.Parse("#8a8a8a"), Color.Parse("#d82416"), Color.Parse("#14a814"), Color.Parse("#b08800"),
        Color.Parse("#1858c4"), Color.Parse("#a642c4"), Color.Parse("#0fa0a0"), Color.Parse("#ffffff"),
    };

    private static readonly TermTheme DarkTheme =
        new(Color.Parse("#0c0f14"), Color.Parse("#d8dee9"), Color.Parse("#d8dee9"), DarkBase16);

    private static readonly TermTheme LightTheme =
        new(Color.Parse("#fafbfc"), Color.Parse("#24292f"), Color.Parse("#24292f"), LightBase16);

    /// <summary>当前应使用的主题（跟随应用主题切换，与 ConsoleView 的 C_TermBg 保持一致）。</summary>
    private TermTheme CurrentTheme =>
        Application.Current?.RequestedThemeVariant == ThemeVariant.Light ? LightTheme : DarkTheme;

    /// <summary>xterm 标准 256 色调色板（16-255；基础 16 色按主题从 CurrentTheme.Base16 取）。</summary>
    private static readonly Color[] Palette = BuildPalette();

    private static Color[] BuildPalette()
    {
        var p = new Color[256];
        for (var i = 0; i < 16; i++) p[i] = Colors.Black; // 占位，渲染时按主题替换
        // 6×6×6 色立方（16-231）
        int[] ramp = { 0, 95, 135, 175, 215, 255 };
        var idx = 16;
        for (var r = 0; r < 6; r++)
            for (var g = 0; g < 6; g++)
                for (var b = 0; b < 6; b++)
                    p[idx++] = Color.FromArgb(255, (byte)ramp[r], (byte)ramp[g], (byte)ramp[b]);
        // 灰阶（232-255）
        for (var i = 0; i < 24; i++)
        {
            var v = (byte)(8 + i * 10);
            p[232 + i] = Color.FromArgb(255, v, v, v);
        }
        return p;
    }

    private Color PaletteColor(int idx) => idx < 16 ? CurrentTheme.Base16[idx] : Palette[idx];

    // ------------------------------------------------------------ 字体度量

    private readonly Typeface _typeface = new(FontFamily.Parse(
        "Consolas, 'DejaVu Sans Mono', 'Courier New', 'Noto Sans Mono CJK SC', monospace"));
    private readonly Typeface _boldTypeface;
    private double _fontSize = 13;
    private double _cellW = 8;
    private double _cellH = 17;
    private bool _metricsReady;

    // ------------------------------------------------------------ 选择状态

    /// <summary>选择位置（绝对行号 + 列号；列号为排他终点语义由使用处决定）。</summary>
    private readonly record struct SelPos(int Line, int Col);

    private SelPos? _selAnchor;          // 拖选锚点（null = 无选择）
    private SelPos _selFocus;            // 当前焦点端（拖动中跟随指针）
    private SelPos _selStart, _selEnd;   // 常规模式归一化区间（start ≤ end，end 列排他）
    private bool _selActive;             // 非空选择（锚点 ≠ 焦点）
    private bool _selBox;                // Alt+拖拽列选择（块选）
    private bool _selecting;             // 拖选进行中（指针已捕获）

    // 双击/三击检测（Avalonia 自定义控件无 ClickCount，手动计数）
    private long _lastClickMs;
    private Point _lastClickPos;
    private int _clickCount;

    private static readonly SolidColorBrush DarkSelBrush = new(Color.FromArgb(0x59, 0x4f, 0x8f, 0xd4));
    private static readonly SolidColorBrush LightSelBrush = new(Color.FromArgb(0x4d, 0x2f, 0x6f, 0xd8));
    private SolidColorBrush SelBrush =>
        Application.Current?.RequestedThemeVariant == ThemeVariant.Light ? LightSelBrush : DarkSelBrush;

    public TerminalControl()
    {
        _boldTypeface = new Typeface(_typeface.FontFamily, FontStyle.Normal, FontWeight.Bold);
        _fontSize = Math.Clamp(UiSettings.Current.TerminalFontSize, 8, 28);
        Cursor = new Cursor(StandardCursorType.Ibeam);
        _blink = new DispatcherTimer { Interval = BlinkInterval };
        _blink.Tick += (_, _) =>
        {
            _cursorOn = !_cursorOn;
            InvalidateVisual();
        };
    }

    private void EnsureMetrics()
    {
        if (_metricsReady) return;
        var ft = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            _typeface, _fontSize, Brushes.White);
        _cellW = Math.Ceiling(ft.Width);
        _cellH = Math.Ceiling(ft.Height * 1.1);
        _metricsReady = true;
    }

    // ------------------------------------------------------------ 生命周期

    static TerminalControl()
    {
        FocusableProperty.OverrideDefaultValue<TerminalControl>(true);
    }

    private TerminalBuffer? _subscribed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookBuffer();
        EffectiveViewportChanged += OnViewportChanged;
        if (Application.Current != null)
            Application.Current.PropertyChanged += OnAppPropertyChanged;
        _blink.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        UnhookBuffer();
        if (Application.Current != null)
            Application.Current.PropertyChanged -= OnAppPropertyChanged;
        _blink.Stop();
    }

    /// <summary>应用主题切换（深/浅）→ 立即换配色重绘。</summary>
    private void OnAppPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Application.RequestedThemeVariantProperty)
            InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TerminalProperty)
            HookBuffer();
    }

    private void HookBuffer()
    {
        UnhookBuffer();
        var buf = Terminal?.Buffer;
        if (buf == null) return;
        _subscribed = buf;
        buf.Changed += OnBufferChanged;
        buf.ScrollbackTrimmed += OnScrollbackTrimmed;
        InvalidateVisual();
    }

    private void UnhookBuffer()
    {
        if (_subscribed != null)
        {
            _subscribed.Changed -= OnBufferChanged;
            _subscribed.ScrollbackTrimmed -= OnScrollbackTrimmed;
        }
        _subscribed = null;
    }

    private void OnBufferChanged()
    {
        // 有输出/输入时光标立即可见并重新起闪（终端惯例）
        _cursorOn = true;
        InvalidateVisual();
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        EnsureMetrics();
        var size = e.EffectiveViewport.Size;
        var cols = (int)(size.Width / _cellW);
        var rows = (int)(size.Height / _cellH);
        if (cols >= 10 && rows >= 4)
            Terminal?.Resize(cols, rows);
    }

    // ------------------------------------------------------------ 鼠标（选择 / 复制 / 粘贴）

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var vm = Terminal;
        var buf = vm?.Buffer;
        if (buf == null) { e.Handled = true; return; }
        var p = e.GetCurrentPoint(this);
        var pos = e.GetPosition(this);

        if (p.Properties.IsLeftButtonPressed)
        {
            // 双击/三击检测：500ms 内同一位置重复点击（6px 容差）
            var now = Environment.TickCount64;
            _clickCount = now - _lastClickMs < 500
                          && Math.Abs(pos.X - _lastClickPos.X) < 6
                          && Math.Abs(pos.Y - _lastClickPos.Y) < 6
                ? _clickCount % 3 + 1
                : 1;
            _lastClickMs = now;
            _lastClickPos = pos;

            var sel = PointToSelPos(pos);
            switch (_clickCount)
            {
                case 2: // 双击选词
                    SelectWordAt(sel);
                    break;
                case 3: // 三击选行
                    SelectLineAt(sel);
                    break;
                default:
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0 && _selAnchor != null)
                    {
                        // Shift+点击：扩展选择
                        _selFocus = sel;
                    }
                    else
                    {
                        _selAnchor = sel;
                        _selFocus = sel;
                        _selBox = (e.KeyModifiers & KeyModifiers.Alt) != 0; // Alt+拖拽列选择
                    }
                    _selecting = true;
                    e.Pointer.Capture(this);
                    break;
            }
            UpdateSelActive();
            InvalidateVisual();
        }
        else if (p.Properties.IsRightButtonPressed)
        {
            // 右键：有选择 → 复制；无选择 → 粘贴（Windows Terminal 习惯）
            if (_selActive)
            {
                CopySelectionInternal();
                ClearSelection();
            }
            else PasteFromClipboard();
        }
        else if (p.Properties.IsMiddleButtonPressed)
        {
            PasteFromClipboard(); // 中键粘贴（Linux 惯例）
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_selecting || e.Pointer.Captured != this) return;
        var buf = Terminal?.Buffer;
        if (buf == null) return;
        var pos = e.GetPosition(this);
        _selFocus = PointToSelPos(pos);
        // 拖到上下边缘自动滚屏（每次移动事件 1 行，避免过快）
        if (pos.Y < 0) buf.ScrollView(1);
        else if (pos.Y > Bounds.Height) buf.ScrollView(-1);
        UpdateSelActive();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_selecting)
        {
            _selecting = false;
            try { e.Pointer.Capture(null); } catch { }
        }
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var buf = Terminal?.Buffer;
        if (buf == null) return;

        // Ctrl+滚轮：字号缩放（Windows Terminal 习惯）
        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            ZoomFont(e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }

        var dy = e.Delta.Y;
        if (buf.IsAltScreen)
        {
            // 全屏程序（less/vim）：滚轮转为方向键
            var key = dy > 0 ? "\x1b[A" : "\x1b[B";
            for (var i = 0; i < 3; i++) Terminal?.Send(key);
        }
        else
        {
            // dy > 0（向上滚）→ 回看历史；负 → 回到最新
            buf.ScrollView((int)(dy * 3));
        }
        e.Handled = true;
    }

    /// <summary>像素坐标 → 选择位置（视图行/列 → 绝对行号；列允许到 Cols 作排他终点）。</summary>
    private SelPos PointToSelPos(Point p)
    {
        var buf = Terminal!.Buffer;
        var col = (int)Math.Floor(p.X / _cellW);
        var row = (int)Math.Floor(p.Y / _cellH);
        row = Math.Clamp(row, 0, buf.Rows - 1);
        col = Math.Clamp(col, 0, buf.Cols);
        return new SelPos(buf.ViewRowToAbs(row), col);
    }

    /// <summary>双击选词。</summary>
    private void SelectWordAt(SelPos pos)
    {
        var buf = Terminal!.Buffer;
        var line = buf.GetAbsLine(pos.Line);
        if (line == null) return;
        var (start, end) = TerminalText.WordRange(line, buf.Cols, pos.Col);
        _selAnchor = new SelPos(pos.Line, start);
        _selFocus = new SelPos(pos.Line, end);
        _selBox = false;
    }

    /// <summary>三击选整行。</summary>
    private void SelectLineAt(SelPos pos)
    {
        var buf = Terminal!.Buffer;
        var line = buf.GetAbsLine(pos.Line);
        if (line == null) return;
        var len = Math.Min(line.Length, buf.Cols);
        while (len < line.Length && line[len].Continuation) len++;
        _selAnchor = new SelPos(pos.Line, 0);
        _selFocus = new SelPos(pos.Line, len);
        _selBox = false;
    }

    /// <summary>归一化选择区间并计算是否非空。</summary>
    private void UpdateSelActive()
    {
        if (_selAnchor == null) { _selActive = false; return; }
        var a = _selAnchor.Value;
        var f = _selFocus;
        _selActive = a.Line != f.Line || a.Col != f.Col;
        if (!_selBox && (f.Line < a.Line || f.Line == a.Line && f.Col < a.Col))
        {
            _selStart = f; _selEnd = a;
        }
        else
        {
            _selStart = a; _selEnd = f;
        }
    }

    /// <summary>回滚顶部被裁剪：选中区域同步下移，越界则清除。</summary>
    private void OnScrollbackTrimmed(int count)
    {
        if (_selAnchor == null && !_selActive) return;
        if (_selAnchor != null)
        {
            var line = _selAnchor.Value.Line - count;
            _selAnchor = line < 0 ? null : _selAnchor.Value with { Line = line };
        }
        _selFocus = _selFocus with { Line = _selFocus.Line - count };
        if (_selAnchor == null || _selFocus.Line < 0) { ClearSelection(); return; }
        UpdateSelActive();
        if (!_selActive) ClearSelection();
        else InvalidateVisual();
    }

    // ------------------------------------------------------------ 选择公共 API

    public bool HasSelection => _selActive;

    /// <summary>清除选择。</summary>
    public void ClearSelection()
    {
        _selAnchor = null;
        _selActive = false;
        _selecting = false;
        InvalidateVisual();
    }

    /// <summary>全选（含回滚历史）。</summary>
    public void SelectAll()
    {
        var buf = Terminal?.Buffer;
        if (buf == null) return;
        _selAnchor = new SelPos(0, 0);
        _selFocus = new SelPos(buf.HistoryLines - 1, buf.Cols);
        _selBox = false;
        UpdateSelActive();
        InvalidateVisual();
    }

    /// <summary>复制选中内容。</summary>
    public void CopySelection()
    {
        if (!_selActive) return;
        CopySelectionInternal();
    }

    /// <summary>工具栏“复制”：有选择复制选择，无选择复制全部可见文本。</summary>
    public void CopySelectionOrAll()
    {
        if (_selActive) { CopySelectionInternal(); return; }
        var buf = Terminal?.Buffer;
        if (buf == null) return;
        var text = TerminalText.ExtractRange(buf, 0, 0, buf.HistoryLines - 1, buf.Cols, box: false);
        if (text.Length == 0) { Terminal!.StatusText = "终端没有可复制的文本。"; return; }
        _ = SetClipboardAsync(text, "全部");
    }

    /// <summary>粘贴（工具栏/中键/右键入口）。</summary>
    public void Paste() => PasteFromClipboard();

    private void CopySelectionInternal()
    {
        var text = ExtractSelection();
        if (text.Length == 0)
        {
            if (Terminal != null) Terminal.StatusText = "选择内容为空。";
            return;
        }
        _ = SetClipboardAsync(text, _selBox ? "列选择" : "");
    }

    private string ExtractSelection()
    {
        var buf = Terminal?.Buffer;
        if (!_selActive || buf == null) return "";
        if (_selBox)
        {
            var a = _selAnchor!.Value;
            var f = _selFocus;
            return TerminalText.ExtractRange(buf,
                Math.Min(a.Line, f.Line), Math.Min(a.Col, f.Col),
                Math.Max(a.Line, f.Line), Math.Max(a.Col, f.Col), box: true);
        }
        return TerminalText.ExtractRange(buf, _selStart.Line, _selStart.Col,
            _selEnd.Line, _selEnd.Col, box: false);
    }

    private async Task SetClipboardAsync(string text, string kind)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip == null) return;
#pragma warning disable CS0618
            await clip.SetTextAsync(text);
#pragma warning restore CS0618
            if (Terminal != null)
                Terminal.StatusText = $"已复制 {text.Length} 字符" +
                    (kind.Length > 0 ? $"（{kind}）。" : "。");
        }
        catch
        {
            if (Terminal != null) Terminal.StatusText = "复制失败：剪贴板不可用。";
        }
    }

    // ------------------------------------------------------------ 搜索

    /// <summary>
    /// 在回滚历史 + 当前屏中查找（不区分大小写）。命中则选中并滚动到该行，
    /// 从当前选择之后（或之前）继续；环绕一周后仍未命中返回 false。
    /// </summary>
    public bool FindNext(string text, bool backward)
    {
        var buf = Terminal?.Buffer;
        if (buf == null || string.IsNullOrEmpty(text)) return false;

        var h = buf.HistoryLines;
        // 起点：从当前选择的前一行/后一行继续；无选择时从视口顶（向前找则视口底）
        var start = _selActive
            ? (backward ? _selStart.Line - 1 : _selEnd.Line + 1)
            : (backward ? buf.ViewRowToAbs(buf.Rows - 1) : buf.ViewRowToAbs(0));

        for (var k = 0; k < h; k++)
        {
            var l = backward ? start - k : start + k;
            if (l < 0 || l >= h) l = ((l % h) + h) % h; // 环绕

            var line = buf.GetAbsLine(l);
            if (line == null) continue;
            var (s, cols) = TerminalText.BuildLine(line, buf.Cols);
            if (s.Length == 0 || cols.Length == 0) continue;
            var idx = backward
                ? s.LastIndexOf(text, StringComparison.OrdinalIgnoreCase)
                : s.IndexOf(text, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 || idx >= cols.Length) continue;

            var colStart = cols[idx];
            var colEnd = cols[Math.Min(idx + text.Length - 1, cols.Length - 1)] + 1;
            // 末端落在双宽字符的续格上 → 连同续格一起选中
            if (colEnd < line.Length && line[colEnd].Continuation) colEnd++;

            _selAnchor = new SelPos(l, colStart);
            _selFocus = new SelPos(l, colEnd);
            _selBox = false;
            UpdateSelActive();
            buf.ScrollToAbs(l);
            InvalidateVisual();
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------ 字号

    /// <summary>字号缩放：+1 放大 / -1 缩小 / 0 重置（Ctrl+滚轮、Ctrl+±/0；持久化到 ui.json）。</summary>
    private void ZoomFont(int direction)
    {
        var size = Math.Clamp(direction == 0 ? 13.0 : _fontSize + direction, 8.0, 28.0);
        if (Math.Abs(size - _fontSize) < 0.01) return;
        _fontSize = size;
        UiSettings.Current.TerminalFontSize = (int)Math.Round(size);
        try { UiSettings.Current.Save(); } catch { }
        _metricsReady = false;
        _charCache.Clear();
        InvalidateVisual();
        if (Terminal != null)
            Terminal.StatusText = $"终端字号 {(int)Math.Round(size)}pt（Ctrl+滚轮或 Ctrl+加减号调节，Ctrl+0 重置）";
    }

    // ------------------------------------------------------------ 渲染

    // 光标闪烁（约 530ms，与常见终端一致）；失焦时常亮不闪
    private static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(530);
    private readonly DispatcherTimer _blink;
    private bool _cursorOn = true;

    public override void Render(DrawingContext ctx)
    {
        EnsureMetrics();
        var size = Bounds.Size;
        var theme = CurrentTheme;
        ctx.FillRectangle(new SolidColorBrush(theme.Bg), new Rect(0, 0, size.Width, size.Height));

        var vm = Terminal;
        var buf = vm?.Buffer;
        if (buf == null || _cellW <= 0 || _cellH <= 0) return;

        var rows = Math.Min(buf.Rows, (int)(size.Height / _cellH));
        var cols = Math.Min(buf.Cols, (int)(size.Width / _cellW));

        // 选择有效性（清屏/回滚全部丢弃后越界 → 清除）
        if (_selActive && (_selStart.Line < 0 || _selEnd.Line >= buf.HistoryLines))
        {
            _selActive = false;
            _selAnchor = null;
        }

        for (var r = 0; r < rows; r++)
        {
            var line = buf.GetViewLine(r);
            DrawRowBackgrounds(ctx, line, r, cols);
            DrawSelectionOverlay(ctx, buf, r, cols);
            DrawRowCharacters(ctx, line, r, cols);
        }

        // 光标：细竖线（聚焦时闪烁，失焦常亮），与字符网格严格对齐、紧贴最后字符
        if (buf.CursorVisible && (_cursorOn || !IsFocused))
        {
            var vr = buf.ViewCursorRow;
            if (vr >= 0 && vr < rows && buf.CursorCol < cols)
            {
                // 光标落在双宽字符的续格时，退回到该字符起点
                var cursorCol = buf.CursorCol;
                if (cursorCol > 0)
                {
                    var cursorLine = buf.GetViewLine(vr);
                    if (cursorCol < cursorLine.Length && cursorLine[cursorCol].Continuation)
                        cursorCol--;
                }
                ctx.FillRectangle(new SolidColorBrush(theme.Cursor),
                    new Rect(cursorCol * _cellW + 0.5, vr * _cellH + 1.5, 2, _cellH - 3));
            }
        }
    }

    /// <summary>选择高亮（覆盖在背景色块之上、字符之下）：半透明叠加。</summary>
    private void DrawSelectionOverlay(DrawingContext ctx, TerminalBuffer buf, int r, int cols)
    {
        if (!_selActive || _selAnchor == null) return;
        var abs = buf.ViewRowToAbs(r);
        int c0, c1;
        if (_selBox)
        {
            var a = _selAnchor.Value;
            var f = _selFocus;
            var r0 = Math.Min(a.Line, f.Line);
            var r1 = Math.Max(a.Line, f.Line);
            if (abs < r0 || abs > r1) return;
            c0 = Math.Min(a.Col, f.Col);
            c1 = Math.Max(a.Col, f.Col);
        }
        else
        {
            if (abs < _selStart.Line || abs > _selEnd.Line) return;
            c0 = abs == _selStart.Line ? _selStart.Col : 0;
            c1 = abs == _selEnd.Line ? _selEnd.Col : cols;
        }
        c0 = Math.Clamp(c0, 0, cols);
        c1 = Math.Clamp(c1, 0, cols);
        if (c1 <= c0) return;
        ctx.FillRectangle(SelBrush, new Rect(c0 * _cellW, r * _cellH, (c1 - c0) * _cellW, _cellH));
    }

    /// <summary>一行的背景色块：连续同底色合并为矩形（与字符同网格）。</summary>
    private void DrawRowBackgrounds(DrawingContext ctx, Cell[] line, int r, int cols)
    {
        var c = 0;
        while (c < cols)
        {
            var bg = ResolveBg(GetCell(line, c));
            if (bg == null) { c++; continue; }
            var start = c;
            while (c < cols)
            {
                var next = ResolveBg(GetCell(line, c));
                if (next == null || next.Value != bg.Value) break;
                c++;
            }
            ctx.FillRectangle(new SolidColorBrush(bg.Value),
                new Rect(start * _cellW, r * _cellH, (c - start) * _cellW, _cellH));
        }
    }

    /// <summary>一行的字符：连续同样式段一次扫描，段内逐字符绘制——
    /// 每个字符独立锚定在自己的单元格（水平/垂直居中），不随行长累积偏移。</summary>
    private void DrawRowCharacters(DrawingContext ctx, Cell[] line, int r, int cols)
    {
        var c = 0;
        while (c < cols)
        {
            var cell = GetCell(line, c);
            if (cell.Ch == '\0' || cell.Ch == ' ') { c++; continue; }

            var (fg, _) = ResolveColors(cell);
            var bold = (cell.Flags & CellFlags.Bold) != 0;

            // 合并连续同样式字符段（减少逐格判断）
            var start = c;
            c++;
            while (c < cols)
            {
                var next = GetCell(line, c);
                if (next.Ch == '\0' || next.Ch == ' ') break;
                if (!SameStyle(cell, next)) break;
                c++;
            }

            // 段内逐字符：窄字符占 1 格；CJK 等双宽字符跨 2 格绘制并跳过续格
            for (var i = start; i < c; i++)
            {
                var glyphCell = GetCell(line, i);
                if (glyphCell.Continuation) continue;
                var ft = GetCharText(glyphCell.Ch, fg, bold);
                var y = r * _cellH + (_cellH - ft.Height) / 2;
                if (TerminalWidth.IsWide(glyphCell.Ch))
                {
                    var left = i * _cellW;
                    // 限制在 2 格内，避免回退字体过宽时压到下一个字符
                    using (ctx.PushClip(new Rect(left, r * _cellH, 2 * _cellW, _cellH)))
                    {
                        ctx.DrawText(ft, new Point(left + (2 * _cellW - ft.Width) / 2, y));
                    }
                    i++; // 跳过续格
                }
                else
                {
                    ctx.DrawText(ft, new Point(i * _cellW + (_cellW - ft.Width) / 2, y));
                }
            }
        }
    }

    // ------------------------------------------------------------ 字形缓存

    private readonly struct CharKey : IEquatable<CharKey>
    {
        private readonly char _ch;
        private readonly uint _fg;
        private readonly bool _bold;
        public CharKey(char ch, Color fg, bool bold)
        {
            _ch = ch; _fg = fg.ToUInt32(); _bold = bold;
        }
        public bool Equals(CharKey other) => _ch == other._ch && _fg == other._fg && _bold == other._bold;
        public override bool Equals(object? obj) => obj is CharKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(_ch, _fg, _bold);
    }

    private readonly Dictionary<CharKey, FormattedText> _charCache = new();

    /// <summary>字符级字形缓存：稳态渲染（打字 / 滚动查看）全部命中缓存，构建成本为零。</summary>
    private FormattedText GetCharText(char ch, IBrush brush, bool bold)
    {
        var key = new CharKey(ch, (brush as SolidColorBrush)?.Color ?? Colors.White, bold);
        if (_charCache.TryGetValue(key, out var ft)) return ft;
        if (_charCache.Count > 16384) _charCache.Clear(); // 防爆内存
        ft = new FormattedText(ch.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            bold ? _boldTypeface : _typeface, _fontSize, brush);
        _charCache[key] = ft;
        return ft;
    }

    // ------------------------------------------------------------ 样式解析

    private static Cell GetCell(Cell[] line, int c) => c < line.Length ? line[c] : Cell.Blank;

    private static bool SameStyle(Cell a, Cell b)
        => a.FgIdx == b.FgIdx && a.BgIdx == b.BgIdx
           && a.DirectFg == b.DirectFg && a.DirectBg == b.DirectBg
           && a.Flags == b.Flags;

    /// <summary>解析单元格的背景色；默认背景返回 null（整块跳过，由主题背景承担）。</summary>
    private Color? ResolveBg(Cell cell)
    {
        Color bg;
        if ((cell.Flags & CellFlags.Inverse) != 0)
        {
            // 反色：背景取前景色
            bg = ResolveFg(cell);
            return bg == CurrentTheme.Bg ? null : bg;
        }
        if (cell.BgIdx != Cell.DefaultColor && cell.BgIdx < 256)
            bg = PaletteColor(cell.BgIdx);
        else if (cell.DirectBg != 0)
            bg = Color.FromUInt32(cell.DirectBg);
        else
            return null;
        return bg == CurrentTheme.Bg ? null : bg;
    }

    /// <summary>解析单元格的前景色。</summary>
    private Color ResolveFg(Cell cell)
    {
        if (cell.FgIdx != Cell.DefaultColor && cell.FgIdx < 256)
            return PaletteColor(cell.FgIdx);
        if (cell.DirectFg != 0) return Color.FromUInt32(cell.DirectFg);
        return CurrentTheme.Fg;
    }

    private (IBrush Fg, IBrush? Bg) ResolveColors(Cell cell)
    {
        if ((cell.Flags & CellFlags.Inverse) != 0)
        {
            // 反色：前景背景互换
            var fg = ResolveBg(cell) ?? CurrentTheme.Bg;
            var bg = ResolveFg(cell);
            return (new SolidColorBrush(fg), new SolidColorBrush(bg));
        }
        var f = ResolveFg(cell);
        if ((cell.Flags & CellFlags.Dim) != 0)
            f = Color.FromArgb(160, f.R, f.G, f.B);
        return (new SolidColorBrush(f), null);
    }

    // ------------------------------------------------------------ 键盘

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var vm = Terminal;
        if (vm == null) return;
        var mods = e.KeyModifiers;
        var ctrl = (mods & KeyModifiers.Control) != 0;
        var shift = (mods & KeyModifiers.Shift) != 0;

        // ---- 选中态快捷键（先于普通映射；对标 Windows Terminal）
        // 回车：有选择 → 复制并清除选择，不发送回车
        if (e.Key == Key.Enter && !ctrl && !shift && _selActive)
        {
            CopySelectionInternal();
            ClearSelection();
            e.Handled = true;
            return;
        }
        // Esc：仅清除选择
        if (e.Key == Key.Escape && _selActive)
        {
            ClearSelection();
            e.Handled = true;
            return;
        }
        // Ctrl+C：有选择 → 复制；无选择 → 发送 ^C（落入下方 Ctrl+字母映射）
        if (ctrl && !shift && e.Key == Key.C && _selActive)
        {
            CopySelectionInternal();
            ClearSelection();
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+C：强制复制
        if (ctrl && shift && e.Key == Key.C)
        {
            if (_selActive) CopySelectionInternal();
            e.Handled = true;
            return;
        }
        // Ctrl+Insert：复制；Shift+Insert：粘贴
        if (ctrl && !shift && e.Key == Key.Insert)
        {
            if (_selActive) CopySelectionInternal();
            e.Handled = true;
            return;
        }
        if (!ctrl && shift && e.Key == Key.Insert)
        {
            PasteFromClipboard();
            e.Handled = true;
            return;
        }
        // Ctrl+V 粘贴（括号粘贴感知，见 TerminalViewModel.PasteText）
        if (ctrl && !shift && e.Key == Key.V)
        {
            PasteFromClipboard();
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+F 搜索
        if (ctrl && shift && e.Key == Key.F)
        {
            SearchRequested?.Invoke();
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+A 全选
        if (ctrl && shift && e.Key == Key.A)
        {
            SelectAll();
            e.Handled = true;
            return;
        }
        // 字号：Ctrl+= / Ctrl+- / Ctrl+0（Windows Terminal 习惯，取代发送 ^_ / ^^）
        if (ctrl && !shift && e.Key is Key.OemPlus or Key.Add)
        {
            ZoomFont(1);
            e.Handled = true;
            return;
        }
        if (ctrl && !shift && e.Key is Key.OemMinus or Key.Subtract)
        {
            ZoomFont(-1);
            e.Handled = true;
            return;
        }
        if (ctrl && !shift && (e.Key == Key.D0 || e.Key == Key.NumPad0))
        {
            ZoomFont(0);
            e.Handled = true;
            return;
        }
        // Shift+Home/End：跳到回滚顶/底
        if (shift && !ctrl && e.Key == Key.Home)
        {
            vm.Buffer.ScrollView(int.MaxValue);
            e.Handled = true;
            return;
        }
        if (shift && !ctrl && e.Key == Key.End)
        {
            vm.Buffer.ScrollView(int.MinValue);
            e.Handled = true;
            return;
        }

        // 其余任何按键：清除选择（Windows Terminal 行为：输入即取消选中）
        if (_selActive) ClearSelection();

        // Ctrl+字母 → 控制字符
        if (ctrl && mods == KeyModifiers.Control
            && e.Key is >= Key.A and <= Key.Z)
        {
            vm.Send(((char)(e.Key - Key.A + 1)).ToString());
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+字母（部分终端习惯发送 Ctrl 字符，bash 的 Ctrl+C 常被系统拦截）
        if (ctrl && shift
            && e.Key is >= Key.A and <= Key.Z)
        {
            vm.Send(((char)(e.Key - Key.A + 1)).ToString());
            e.Handled = true;
            return;
        }
        if (ctrl && mods == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.OemOpenBrackets: // Ctrl+[
                    vm.Send("\x1b"); e.Handled = true; return;
                case Key.OemCloseBrackets: // Ctrl+]
                    vm.Send("\x1d"); e.Handled = true; return;
                case Key.OemBackslash:
                    vm.Send("\x1c"); e.Handled = true; return;
                case Key.Space:
                    vm.Send("\x00"); e.Handled = true; return;
            }
        }

        string? seq = e.Key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab when (mods & KeyModifiers.Shift) != 0 => "\x1b[Z",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5A",
            Key.Down when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5B",
            Key.Right when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5C",
            Key.Left when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5D",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5H",
            Key.End when (mods & KeyModifiers.Control) != 0 => "\x1b[1;5F",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Delete => "\x1b[3~",
            Key.Insert => "\x1b[2~",
            Key.PageUp when (mods & KeyModifiers.Shift) != 0 => null, // 本地回滚（下处理）
            Key.PageDown when (mods & KeyModifiers.Shift) != 0 => null,
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null,
        };

        if (seq != null)
        {
            vm.Send(seq);
            e.Handled = true;
            return;
        }

        // Shift+PageUp/Down：本地回滚
        if ((mods & KeyModifiers.Shift) != 0 && e.Key is Key.PageUp or Key.PageDown)
        {
            vm.Buffer.ScrollView(e.Key == Key.PageUp ? vm.Buffer.Rows : -vm.Buffer.Rows);
            e.Handled = true;
            return;
        }

        // 其余按键（字母数字等可打印字符）交给 TextInput 事件
        base.OnKeyDown(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        var vm = Terminal;
        if (vm == null || string.IsNullOrEmpty(e.Text)) return;
        if (_selActive) ClearSelection();
        vm.Send(e.Text);
        e.Handled = true;
    }

    private async void PasteFromClipboard()
    {
        var vm = Terminal;
        if (vm == null) return;
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip == null) return;
#pragma warning disable CS0618
            var text = await clip.GetTextAsync();
#pragma warning restore CS0618
            if (!string.IsNullOrEmpty(text))
                vm.PasteText(text); // 括号粘贴感知：多行不会被逐行执行
        }
        catch { /* 剪贴板不可用时忽略 */ }
    }
}
