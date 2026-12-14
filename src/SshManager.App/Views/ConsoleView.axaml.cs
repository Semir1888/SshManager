using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using SshManager.App.Services;
using SshManager.App.ViewModels;

namespace SshManager.App.Views;

public partial class ConsoleView : UserControl
{
    private ConsoleViewModel? Vm => DataContext as ConsoleViewModel;

    public ConsoleView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Term.SearchRequested += OnTermSearchRequested;
        AttachedToVisualTree += (_, _) => FocusTermIfPty();
        LayoutUpdated += FocusTermIfPtyOnce;
    }

    private bool _focusPtyDone;
    private void FocusTermIfPtyOnce(object? sender, EventArgs e)
    {
        if (_focusPtyDone) return;
        _focusPtyDone = true;
        LayoutUpdated -= FocusTermIfPtyOnce;
        FocusTermIfPty();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var vm = Vm;
        if (vm == null) return;
        vm.Runs.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                PostScroll();
        };
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ConsoleViewModel.IsRunning))
                PostScroll();
            if (args.PropertyName == nameof(ConsoleViewModel.IsPtyMode) && vm.IsPtyMode)
                FocusTermIfPty();
        };
        // 搜索栏开关 → 聚焦搜索框 / 关闭时回到终端
        vm.Pty.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(TerminalViewModel.IsSearching))
            {
                if (vm.Pty.IsSearching)
                    Dispatcher.UIThread.Post(() =>
                    {
                        SearchInput.Focus();
                        SearchInput.CaretIndex = SearchInput.Text?.Length ?? 0;
                    }, Avalonia.Threading.DispatcherPriority.Input);
                else
                    Term.Focus();
            }
        };
        // 页面首次布局完成后：默认交互终端模式 → 聚焦终端
        Dispatcher.UIThread.Post(FocusTermIfPty, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>交互终端模式下聚焦终端（键盘直接输入，无需先点一下）。</summary>
    private void FocusTermIfPty()
    {
        var vm = Vm;
        if (vm is { IsPtyMode: true } && Term.Terminal?.IsAttached == true)
            Term.Focus();
    }

    private void OnTermSearchRequested()
    {
        var vm = Vm;
        if (vm == null) return;
        vm.Pty.IsSearching = true;
    }

    // ------------------------------------------------------------ 终端工具栏

    private void OnCopySelection(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Term.CopySelectionOrAll();

    private void OnPaste(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Term.Paste();

    private void OnSelectAll(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Term.SelectAll();

    // ------------------------------------------------------------ 终端搜索

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                DoSearch(backward: (e.KeyModifiers & KeyModifiers.Shift) != 0);
                e.Handled = true;
                break;
            case Key.Escape:
                CloseSearch();
                e.Handled = true;
                break;
        }
    }

    private void OnSearchNext(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => DoSearch(backward: false);

    private void OnSearchPrev(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => DoSearch(backward: true);

    private void OnSearchClose(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CloseSearch();

    private void DoSearch(bool backward)
    {
        var vm = Vm;
        if (vm == null) return;
        var text = vm.Pty.SearchText ?? "";
        if (text.Length == 0) return;
        if (!Term.FindNext(text, backward))
            vm.Pty.StatusText = $"未找到“{text}”。";
    }

    private void CloseSearch()
    {
        var vm = Vm;
        if (vm == null) return;
        vm.Pty.IsSearching = false;
    }

    // ------------------------------------------------------------ 命令库

    private async void OnOpenLibrary(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            var vm = Vm;
            if (vm == null) return;
            var owner = TopLevel.GetTopLevel(this) as Window ?? Dialogs.MainWindow;
            if (owner == null) return;
            var dlg = new CommandLibraryDialog();
            var pick = await dlg.ShowDialog<LibraryPick?>(owner);
            if (pick == null) return;

            vm.Input = pick.Command.Command;
            if (pick.Run)
            {
                if (pick.Command.Danger)
                {
                    var ok = await Dialogs.ConfirmAsync(
                        "危险命令确认",
                        $"“{pick.Command.Name}” 属于危险操作：\n{pick.Command.Command}\n\n确定执行？",
                        danger: true, okText: "执行", mono: true);
                    if (!ok) return;
                }
                vm.RunExternal(pick.Command.Command);
            }
            else
            {
                // 填入后聚焦输入框，光标移到末尾方便改占位符
                InputBox.Focus();
                InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
            }
        }
        catch { /* 对话框异常不致命 */ }
    }

    private void PostScroll()
    {
        Dispatcher.UIThread.Post(() =>
        {
            OutScroller.ScrollToEnd();
            InputBox.Focus();
        }, DispatcherPriority.Background);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = Vm;
        if (vm == null) return;
        switch (e.Key)
        {
            case Key.Enter:
                vm.RunCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
                var prev = vm.PrevInput();
                if (prev != null)
                {
                    vm.Input = prev;
                    e.Handled = true;
                }
                break;
            case Key.Down:
                var next = vm.NextInput();
                if (next != null)
                {
                    vm.Input = next;
                    e.Handled = true;
                }
                break;
        }
    }
}
