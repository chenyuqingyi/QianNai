using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FileFlow.Models;

namespace FileFlow;

/// <summary>
/// 主窗口第五部分：多标签页。
/// 每个标签的状态都在 TabState 里，切换标签 = 换一个 ActiveTab，再把界面按它重画一次。
/// </summary>
public partial class MainWindow
{
    private void InitTabs(string fallback)
    {
        var saved = _state.Tabs
            .Where(t => !string.IsNullOrWhiteSpace(t) && Directory.Exists(t))
            .ToList();

        // 构造阶段 InitColumns → InShell 会通过 ActiveTab 自动创建一个空占位标签，
        // 若不清掉会与恢复的标签叠加，表现为“启动后多一个重复标签”。
        _tabs.Clear();

        if (saved.Count == 0) saved.Add(fallback);

        foreach (var p in saved) _tabs.Add(new TabState { Cwd = p });
        _tabIndex = Math.Clamp(_state.ActiveTab, 0, _tabs.Count - 1);
    }

    /// <summary>按当前标签重画整个界面（切标签、关标签都走这里）。</summary>
    private void ShowActiveTab()
    {
        _cts?.Cancel();
        _renaming = null;

        _state.ActiveTab = _tabIndex;
        StateStore.Save(_state);

        RefreshCrumbs();
        RefreshRightCrumb();
        RefreshSidebarActive();
        UpdateScopeSegments();
        UpdateTabStrip();
        UpdatePaneFocusVisuals();

        if (SearchBox.Text != _filter) SearchBox.Text = _filter;   // 会触发 Rebuild

        // 从配置恢复出来的标签只有路径，第一次切过去要真正列举一次
        if (!ActiveTab.Loaded && ActiveTab.Cwd.Length > 0 && Directory.Exists(ActiveTab.Cwd))
        {
            _ = NavigateAsync(ActiveTab.Cwd, push: false);
            UpdateWindowTitle();
            return;
        }

        Rebuild();
        RestoreSelection();
        UpdateStatus();
        UpdateWindowTitle();

        ActiveList.Focus();
    }

    private void SwitchTab(int index)
    {
        if (index < 0 || index >= _tabs.Count || index == _tabIndex) return;
        // 切换标签 = 切出当前目录，自动退出多选模式
        if (_state.MultiSelectMode) SetMultiSelectMode(false);
        _tabIndex = index;
        ShowActiveTab();
    }

    private void NewTab(string? path = null)
    {
        string target = path ?? (_cwd.Length > 0 ? _cwd : DefaultFolder());
        _tabs.Add(new TabState { Cwd = target });
        _tabIndex = _tabs.Count - 1;
        UpdateTabStrip();
        _ = NavigateAsync(target, push: true);
        UpdateWindowTitle();
    }

    private void NewTab_Click(object sender, RoutedEventArgs e) => NewTab();

    private void CloseActiveTab() => CloseTab(_tabIndex);

    private void CloseTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;

        // 关掉最后一个标签 = 关掉窗口，和浏览器一致
        if (_tabs.Count == 1) { Close(); return; }

        // 记住关闭的标签（路径），支持「恢复关闭的标签」
        string closedPath = _tabs[index].Cwd;
        if (!string.IsNullOrWhiteSpace(closedPath))
        {
            _closedTabs.Add(closedPath);
            if (_closedTabs.Count > 10) _closedTabs.RemoveAt(0);
        }

        bool active = index == _tabIndex;
        _tabs.RemoveAt(index);

        if (index < _tabIndex) _tabIndex--;
        else if (index == _tabIndex) _tabIndex = Math.Min(_tabIndex, _tabs.Count - 1);

        if (active) ShowActiveTab();
        else UpdateTabStrip();
    }

    private void CycleTab(int dir)
    {
        if (_tabs.Count < 2) return;
        SwitchTab((_tabIndex + dir + _tabs.Count) % _tabs.Count);
    }

    // ============================================================ 标签复制 / 恢复

    private readonly List<string> _closedTabs = new();

    /// <summary>复制当前标签：复制路径、历史、筛选、选中与双栏面板状态，并切过去。</summary>
    private void DuplicateTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        var src = _tabs[index];
        string path = src.Active.Cwd;
        if (string.IsNullOrWhiteSpace(path)) return;

        var dup = new TabState { ActivePane = src.ActivePane };
        CopyPaneState(src.Left, dup.Left);
        CopyPaneState(src.Right, dup.Right);

        _tabs.Add(dup);
        _tabIndex = _tabs.Count - 1;
        UpdateTabStrip();
        UpdateWindowTitle();
        _ = LoadDuplicatedTabAsync(dup);
    }

    private static void CopyPaneState(PaneState from, PaneState to)
    {
        to.Cwd = from.Cwd;
        to.Filter = from.Filter;
        to.Hi = from.Hi;
        foreach (var h in from.History) to.History.Add(h);
        foreach (var s in from.Selected) to.Selected.Add(s);
        to.Pins = from.Pins;
        to.Loaded = false;
    }

    /// <summary>复制标签后重新列举目录，再把筛选 / 选中恢复成源标签的状态。</summary>
    private async Task LoadDuplicatedTabAsync(TabState tab)
    {
        var pane = tab.Active;
        string path = pane.Cwd;
        string filter = pane.Filter;
        var selected = new HashSet<string>(pane.Selected, StringComparer.OrdinalIgnoreCase);
        if (path.Length == 0) return;

        await NavigateAsync(path, push: false);
        if (!ReferenceEquals(ActiveTab, tab)) return;

        if (filter.Length > 0)
        {
            _filter = filter;
            SearchBox.Text = filter;
        }

        _selected.Clear();
        _selected.UnionWith(selected);
        Rebuild();
        RestoreSelection();
        UpdateStatus();
        UpdateTabStrip();
    }

    /// <summary>恢复最近关闭的标签。</summary>
    private void ReopenTab()
    {
        while (_closedTabs.Count > 0)
        {
            string path = _closedTabs[^1];
            _closedTabs.RemoveAt(_closedTabs.Count - 1);
            if (!Directory.Exists(path))
            {
                ShowToast($"「{path}」已不存在，跳过", true);
                continue;
            }
            _tabs.Add(new TabState { Cwd = path });
            _tabIndex = _tabs.Count - 1;
            UpdateTabStrip();
            _ = NavigateAsync(path, push: true);
            UpdateWindowTitle();
            return;
        }
        ShowToast("没有可恢复的标签页");
    }

    private void UpdateWindowTitle()
        => Title = $"{ActiveTab.Title} — 千奈资源管理喵";

    private static string DefaultFolder()
    {
        string desk = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        return Directory.Exists(desk) ? desk : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // ============================================================ 标签栏绘制
    private void UpdateTabStrip()
    {
        if (TabPanel == null) return;
        TabPanel.Children.Clear();

        for (int i = 0; i < _tabs.Count; i++)
            TabPanel.Children.Add(BuildTab(i));
    }

    private Border BuildTab(int index)
    {
        var tab = _tabs[index];
        bool active = index == _tabIndex;

        var icon = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Ico.Folder"),
            Style = (Style)FindResource("IconPath"),
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Stroke = active ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("TextFaintBrush"),
        };

        var label = new TextBlock
        {
            Text = tab.Title,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = active ? (Brush)FindResource("TextBrush") : (Brush)FindResource("TextDimBrush"),
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            MaxWidth = 150,
        };

        var close = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "关闭标签页 (Ctrl+W)",
            Content = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("Ico.Close"),
                Style = (Style)FindResource("IconPath"),
                Width = 9,
                Height = 9,
            },
            Opacity = active ? 0.75 : 0.4,
        };
        close.Click += (_, _) => CloseTab(index);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(close, 2);
        grid.Children.Add(icon);
        grid.Children.Add(label);
        grid.Children.Add(close);

        var body = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Padding = new Thickness(9, 0, 6, 0),
            Background = active ? (Brush)FindResource("SurfaceBrush") : Brushes.Transparent,
            BorderBrush = active ? (Brush)FindResource("LineSoftBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(1, 1, 1, 0),
            Child = grid,
        };

        // 活动标签底部一条强调线，比整块变色更清楚
        var accentLine = new Border
        {
            Height = 2,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(2, 2, 0, 0),
            Background = active ? (Brush)FindResource("AccentBrush") : Brushes.Transparent,
            Margin = new Thickness(6, 0, 6, 0),
        };

        var stack = new Grid();
        stack.Children.Add(body);
        stack.Children.Add(accentLine);

        var host = new Border
        {
            Tag = index,
            Margin = new Thickness(0, 0, 2, 0),
            MinWidth = 116,
            MaxWidth = 210,
            Background = Brushes.Transparent,
            Child = stack,
            ToolTip = tab.Cwd,
        };

        if (!active)
        {
            host.MouseEnter += (_, _) => body.Background = (Brush)FindResource("HoverBrush");
            host.MouseLeave += (_, _) => body.Background = Brushes.Transparent;
        }

        host.MouseLeftButtonDown += (s, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle) { CloseTab((int)((Border)s).Tag); return; }
            if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) != null) return;
            SwitchTab((int)((Border)s).Tag);
        };

        // 右键：复制标签 / 恢复关闭的标签 / 关闭
        host.ContextMenu = BuildTabMenu(index);

        return host;
    }

    private ContextMenu BuildTabMenu(int index)
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem
        {
            Header = "复制标签页",
            Command = new RelayCommandSimple(() => DuplicateTab(index)),
        });
        menu.Items.Add(new MenuItem
        {
            Header = _closedTabs.Count > 0 ? $"恢复关闭的标签页（{_closedTabs.Count}）" : "恢复关闭的标签页",
            IsEnabled = _closedTabs.Count > 0,
            Command = new RelayCommandSimple(ReopenTab),
        });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "关闭标签页",
            Command = new RelayCommandSimple(() => CloseTab(index)),
        });
        return menu;
    }

    /// <summary>轻量 ICommand：菜单项点击直接执行回调。</summary>
    private sealed class RelayCommandSimple : System.Windows.Input.ICommand
    {
        private readonly Action _run;
        public RelayCommandSimple(Action run) => _run = run;

        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _run();
    }
}
