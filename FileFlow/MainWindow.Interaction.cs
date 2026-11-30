using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow;

/// <summary>
/// 主窗口第三部分：拖放语义、侧栏投放、中键、首字母定位、反选、历史列表。
/// 这些是「用起来像不像资源管理器」的关键手感，单独放在一个文件里。
/// </summary>
public partial class MainWindow
{
    // ============================================================ 拖放：语义判定
    private static List<string> DropPaths(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] arr)
            return arr.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return new List<string>();
    }

    private static bool IsSameOrInside(string candidate, string source)
        => DropLogic.IsSameOrInside(candidate, source);

    /// <summary>按修饰键 + 是否同盘，决定这次拖放该做复制、移动还是建快捷方式。</summary>
    private static DragDropEffects ResolveEffect(IReadOnlyList<string> sources, string dest,
        DragDropKeyStates keys)
        => DropLogic.Resolve(sources, dest, keys);

    /// <summary>
    /// 注意：Drop 事件里的 e.Effects 是「允许的效果掩码」（常见是 Copy|Move|Link），
    /// 不是单一结果，所以这里必须按修饰键重新判定，并裁剪到对方允许的范围内。
    /// </summary>
    private void ExecuteDrop(IReadOnlyList<string> sources, string dest,
        DragDropEffects allowed, DragDropKeyStates keys)
    {
        var effect = ResolveEffect(sources, dest, keys);
        if (effect == DragDropEffects.None) { ShowToast("不能放到这里", true); return; }

        if ((allowed & effect) == 0)
        {
            effect = (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
                : (allowed & DragDropEffects.Move) != 0 ? DragDropEffects.Move
                : DragDropEffects.Link;
        }

        switch (effect)
        {
            case DragDropEffects.Link:
                CreateShortcutsIn(sources, dest);
                break;
            case DragDropEffects.Copy:
                CopyFiles(sources, dest);
                break;
            case DragDropEffects.Move:
                MoveFiles(sources, dest);
                break;
            default:
                ShowToast("不能放到这里", true);
                break;
        }
    }

    // ============================================================ 拖放：列表
    private void List_DragOver(object sender, DragEventArgs e)
    {
        ActivatePaneBySender(sender);
        e.Handled = true;
        var files = DropPaths(e);
        if (files.Count == 0) { e.Effects = DragDropEffects.None; return; }

        string? dest = DropTargetFolder(sender as UIElement, e);
        e.Effects = string.IsNullOrEmpty(dest)
            ? DragDropEffects.None
            : ResolveEffect(files, dest, e.KeyStates);
    }

    private void List_Drop(object sender, DragEventArgs e)
    {
        ActivatePaneBySender(sender);
        var files = DropPaths(e);
        if (files.Count == 0) return;

        string? dest = DropTargetFolder(sender as UIElement, e);
#if DEBUG
        DragLog($"drop {files.Count} item(s) -> \"{dest}\" effect={e.Effects} keys={e.KeyStates}");
#endif
        if (string.IsNullOrEmpty(dest)) return;

        ExecuteDrop(files, dest, e.Effects, e.KeyStates);
    }

    // ============================================================ 拖放：地址栏面包屑
    /// <summary>拖到面包屑上时，投放目标是鼠标下那一段对应的文件夹（和资源管理器一致）。</summary>
    private static Button? CrumbUnder(object? src)
    {
        if (src is not DependencyObject d) return null;
        var btn = FindAncestor<Button>(d);
        return btn?.Tag is string ? btn : null;
    }

    private void SetPathDropHover(bool on)
    {
        PathHost.BorderBrush = on ? (Brush)FindResource("AccentBrush") : Brushes.Transparent;
    }

    private void PathHost_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (InZip || PathBox.Visibility == Visibility.Visible) { e.Effects = DragDropEffects.None; return; }

        var files = DropPaths(e);
        var btn = CrumbUnder(e.OriginalSource);
        if (files.Count == 0 || btn == null) { SetPathDropHover(false); e.Effects = DragDropEffects.None; return; }

        var effect = ResolveEffect(files, (string)btn.Tag, e.KeyStates);
        SetPathDropHover(effect != DragDropEffects.None);
        e.Effects = effect;
    }

    private void PathHost_DragLeave(object sender, DragEventArgs e) => SetPathDropHover(false);

    private void PathHost_Drop(object sender, DragEventArgs e)
    {
        SetPathDropHover(false);
        var files = DropPaths(e);
        var btn = CrumbUnder(e.OriginalSource);
        if (files.Count == 0 || btn == null) return;

        SetActivePane(0);       // 面包屑始终显示左面板路径
        ExecuteDrop(files, (string)btn.Tag, e.Effects, e.KeyStates);
    }

    // ============================================================ 拖放：侧栏
    private Button? _sideDropHover;

    private void SetSideDropHover(Button? btn)
    {
        if (ReferenceEquals(_sideDropHover, btn)) return;

        if (_sideDropHover != null)
        {
            _sideDropHover.Tag = null;
            RefreshSidebarActive();     // 恢复原本的 active 高亮
        }

        _sideDropHover = btn;

        if (btn != null)
        {
            btn.Tag = "drop";
            RefreshSidebarActive();
        }
    }

    private void Sidebar_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var files = DropPaths(e);
        if (files.Count == 0) { SetSideDropHover(null); e.Effects = DragDropEffects.None; return; }

        var btn = SideTargetButton(e);
        if (btn == null) { SetSideDropHover(null); e.Effects = DragDropEffects.None; return; }

        string path = (string)btn.CommandParameter;
        var effect = ResolveEffect(files, path, e.KeyStates);

        SetSideDropHover(effect == DragDropEffects.None ? null : btn);
        e.Effects = effect;
    }

    private void Sidebar_DragLeave(object sender, DragEventArgs e)
    {
        SetSideDropHover(null);
    }

    private void Sidebar_Drop(object sender, DragEventArgs e)
    {
        var files = DropPaths(e);
        var btn = SideTargetButton(e);
        SetSideDropHover(null);

        if (files.Count == 0 || btn == null) return;
        string path = (string)btn.CommandParameter;
        ExecuteDrop(files, path, e.Effects, e.KeyStates);
    }

    private Button? SideTargetButton(DragEventArgs e)
    {
        if (SidebarHost == null) return null;
        var pos = e.GetPosition(SidebarHost);
        if (SidebarHost.InputHitTest(pos) is not DependencyObject hit) return null;

        var btn = FindAncestor<Button>(hit);
        if (btn?.CommandParameter is string path && path.Length > 0 && Directory.Exists(path))
            return btn;
        return null;
    }

    private void Sidebar_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 中键点侧栏 → 在新窗口打开
        if (e.ChangedButton != MouseButton.Middle) return;
        if (e.OriginalSource is not DependencyObject src) return;

        var btn = FindAncestor<Button>(src);
        if (btn?.CommandParameter is not string path || path.Length == 0) return;

        e.Handled = true;
        OpenInNewWindow(path);
    }

    // ============================================================ 复制 / 建快捷方式
    private void CopyFiles(IEnumerable<string> files, string dest)
        => StartTransfer(files.ToList(), dest, cut: false);

    private void CreateShortcutsIn(IReadOnlyList<string> sources, string dest)
    {
        int ok = 0;
        foreach (var src in sources)
        {
            string stem = Directory.Exists(src)
                ? Path.GetFileName(src.TrimEnd('\\'))
                : Path.GetFileNameWithoutExtension(src);
            string name = FileSystemService.UniqueName(dest, stem + " - 快捷方式.lnk");
            if (ShellLink.Create(src, Path.Combine(dest, name)) == null) ok++;
        }

        if (ok == 0) { ShowToast("创建快捷方式失败", true); return; }
        ShowToast($"已在「{FolderLabel(dest)}」创建 {ok} 个快捷方式");
        _ = ReloadAsync(keepSelection: false);
    }

    private static string FolderLabel(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\'));
        return name.Length > 0 ? name : path.TrimEnd('\\');
    }

    // ============================================================ 中键
    private void List_PreviewMouseDownAny(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (ItemOf(e.OriginalSource) is not { } item) return;

        e.Handled = true;
        if (item.IsDir) OpenInNewWindow(item.FullPath);
        else OpenItem(item);
    }

    // ============================================================ 首字母定位
    private string _typeBuffer = "";
    private DateTime _typeAt = DateTime.MinValue;
    private int _typeCursor = -1;

    private void List_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        string text = e.Text;
        if (string.IsNullOrEmpty(text) || char.IsControl(text[0])) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;
        if (_view.Count == 0) return;

        bool cycle = _typeAt != DateTime.MinValue
                     && (DateTime.UtcNow - _typeAt).TotalMilliseconds < 900
                     && _typeBuffer.Length > 0
                     && text.Length == 1
                     && _typeBuffer.All(c => c == text[0]);

        if ((DateTime.UtcNow - _typeAt).TotalMilliseconds > 900)
        {
            _typeBuffer = "";
            _typeCursor = -1;
        }

        _typeAt = DateTime.UtcNow;
        if (!cycle) _typeBuffer += text;

        var matches = _view
            .Where(i => i.Name.StartsWith(_typeBuffer, StringComparison.CurrentCultureIgnoreCase))
            .ToList();

        if (matches.Count == 0 && !cycle)
        {
            _typeBuffer = text;
            matches = _view
                .Where(i => i.Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0) return;

        _typeCursor = cycle ? (_typeCursor + 1) % matches.Count : 0;
        if (_typeCursor < 0 || _typeCursor >= matches.Count) _typeCursor = 0;

        var target = matches[_typeCursor];
        _selected.Clear();
        _selected.Add(target.FullPath);
        RestoreSelection();
        ActiveList.ScrollIntoView(target);
        e.Handled = true;
    }

    // ============================================================ 反选 / 全选
    private void InvertSelection()
    {
        var next = _view.Where(i => !_selected.Contains(i.FullPath))
            .Select(i => i.FullPath)
            .ToList();

        _selected.Clear();
        foreach (var p in next) _selected.Add(p);
        RestoreSelection();
        ShowToast($"已反选，选中 {next.Count} 项");
    }

    // ============================================================ 历史列表
    private void HistoryMenu(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button btn) return;
        e.Handled = true;

        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        if (_history.Count == 0)
        {
            menu.Items.Add(Mi("还没有历史记录", null, () => { }, enabled: false));
        }
        else
        {
            int from = Math.Max(0, _hi - 12);
            int to = Math.Min(_history.Count - 1, Math.Max(_hi, 0) + 12);

            // 往前的历史放前面，当前的打勾
            for (int i = to; i >= from; i--)
            {
                int idx = i;
                string path = _history[i];
                string label = i == _hi ? "●  " + ShortPath(path) : "    " + ShortPath(path);
                menu.Items.Add(Mi(label, i == _hi ? "Ico.Check" : "Ico.Folder", () =>
                {
                    _hi = idx;
                    _ = NavigateAsync(_history[idx], push: false);
                }));
                if (i == _hi && i > from) menu.Items.Add(new Separator());
            }
        }

        menu.IsOpen = true;
    }

    private static string ShortPath(string path)
    {
        string p = path.TrimEnd('\\');
        if (p.Length <= 2) return p;
        string name = Path.GetFileName(p);
        string parent = Path.GetFileName(Path.GetDirectoryName(p) ?? "");
        return parent.Length > 0 ? $"{parent}\\{name}" : p;
    }
}
