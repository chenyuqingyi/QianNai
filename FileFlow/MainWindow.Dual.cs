using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FileFlow.Models;

namespace FileFlow;

/// <summary>
/// 主窗口第六部分：双栏模式（类似 MT 管理器）。
/// 左右两个独立文件面板，中间分隔条可拖动，工具栏按钮开关。
/// 每个面板各自有 Cwd / View / Selected（在 PaneState 里），
/// 右面板列表复用左面板的事件处理器，通过 sender 区分活动面板。
/// </summary>
public partial class MainWindow
{
    private bool _dualMode;
    private bool _treeCollapsed;

    // 右面板控件（代码创建）
    private ListView? _rightFileList;
    private ListBox? _rightIconList;
    private Border? _rightCrumb;
    private StackPanel? _rightCrumbPanel;
    private TextBlock? _rightCrumbText;
    private StackPanel? _rightEmpty;
    private TextBlock? _rightEmptyText;
    private Border? _rightLoading;
    private Border? _rightFocusBorder;

    private void Dual_Click(object sender, RoutedEventArgs e) => SetDualMode(!_dualMode);

    private void SetDualMode(bool on)
    {
        _dualMode = on;

        // 关闭双栏时右面板被隐藏，活动面板必须回到左侧，否则 ActiveList 会指向隐藏的右列表
        if (!on) SetActivePane(0);

        BuildRightPane();   // 确保右面板已构建

        RightCol.Width = on ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RightCol.MinWidth = on ? 260 : 0;
        RightPane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        DualSplitter.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        // 双栏时左右面板各自导航，文件夹树没有额外价值，直接收起腾出侧栏空间
        ApplyTreeState();

        // 双栏时收起预览，给两个列表腾空间；切回单栏按配置恢复
        if (on) SetPreviewVisible(false, save: false);
        else SetPreviewVisible(_state.ShowPreview, save: false);

        DualBtn.Foreground = (Brush)FindResource(on ? "AccentBrush" : "TextFaintBrush");
        DualBtn.ToolTip = on ? "退出双栏模式" : "双栏模式";

        // 首次开启：右面板如果还没加载过，让它显示和左面板相同的目录
        if (on && !ActiveTab.Right.Loaded)
        {
            string start = ActiveTab.Left.Cwd.Length > 0 && Directory.Exists(ActiveTab.Left.Cwd)
                ? ActiveTab.Left.Cwd
                : DefaultFolder();
            NavigatePane(ActiveTab.Right, start, push: true);
        }
        else
        {
            ApplyItemsSource();
        }

        // 面板宽度变了，强制布局后重算名称列宽（异步导航完成后再补一次）
        UpdateLayout();
        UpdateNameColumn();
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateLayout();
            UpdateNameColumn();
        }), DispatcherPriority.Loaded);

        ActiveList.Focus();
        UpdatePaneFocusVisuals();
    }

    /// <summary>切换当前焦点面板并刷新视觉标识。</summary>
    private void SetActivePane(int index)
    {
        // 双栏切换焦点 = 切出当前目录，自动退出多选模式
        if (_state.MultiSelectMode && ActiveTab.ActivePane != index)
            SetMultiSelectMode(false);
        if (ActiveTab.ActivePane != index) ActiveTab.ActivePane = index;
        UpdatePaneFocusVisuals();
    }

    private void LeftPane_PreviewMouseDown(object sender, MouseButtonEventArgs e) => SetActivePane(0);

    /// <summary>双栏时给当前面板描边，非焦点面板的右侧路径文字变淡。</summary>
    private void UpdatePaneFocusVisuals()
    {
        bool dual = _dualMode;
        bool leftActive = ActiveTab.ActivePane == 0;

        LeftFocusBorder.Visibility = dual && leftActive ? Visibility.Visible : Visibility.Collapsed;
        if (_rightFocusBorder != null)
            _rightFocusBorder.Visibility = dual && !leftActive ? Visibility.Visible : Visibility.Collapsed;

        if (_rightCrumbText != null)
            _rightCrumbText.Foreground = (Brush)FindResource(leftActive ? "TextDimBrush" : "AccentBrush");

        // 主路径栏始终显示左面板；焦点在右时弱化，避免误以为操作的是左边
        PathHost.Opacity = dual && !leftActive ? 0.72 : 1;
    }

    /// <summary>「文件夹树」标题：点小箭头收起 / 展开，状态会记住。</summary>
    private void TreeToggle_Click(object sender, RoutedEventArgs e)
    {
        _treeCollapsed = !_treeCollapsed;
        _state.TreeCollapsed = _treeCollapsed;
        StateStore.Save(_state);
        ApplyTreeState();
    }

    /// <summary>双栏时整块隐藏（优先于用户的手动折叠状态）。</summary>
    private void ApplyTreeState()
    {
        TreeSection.Visibility = _dualMode ? Visibility.Collapsed : Visibility.Visible;
        TreeHost.Visibility = _treeCollapsed ? Visibility.Collapsed : Visibility.Visible;
        TreeChevron.Data = (Geometry)FindResource(_treeCollapsed ? "Ico.Chevron" : "Ico.ChevronDown");
    }

    /// <summary>导航指定面板（不切换活动面板），只刷新该面板的数据与绑定。</summary>
    private async void NavigatePane(PaneState pane, string path, bool push)
    {
        // 固定到发起导航时的标签：加载期间用户切了标签的话，
        // 不能把新标签的 ActivePane 改成右侧，否则单栏下会读到空右面板而误显示「文件夹是空的」。
        var tab = ActiveTab;
        bool isRight = ReferenceEquals(pane, tab.Right);
        int saved = tab.ActivePane;
        tab.ActivePane = isRight ? 1 : 0;

        await NavigateAsync(path, push: push);

        tab.ActivePane = saved;
        if (ReferenceEquals(ActiveTab, tab))
        {
            UpdatePaneFocusVisuals();
            UpdateWindowTitle();
        }
    }

    // ============================================================ 右面板构建
    private void BuildRightPane()
    {
        if (_rightFileList != null) return;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ---- 面包屑（简化：路径文本 + 上一级）----
        var crumb = new Border
        {
            Height = 38,
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 8, 0),
        };
        _rightCrumb = crumb;
        var crumbGrid = new Grid();
        crumbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        crumbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var upBtn = new Button
        {
            Style = (Style)FindResource("ToolButton"),
            Width = 24,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "上一级 (Backspace)",
            Content = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("Ico.Up"),
                Style = (Style)FindResource("BtnIcon"),
                Width = 13,
                Height = 13,
            },
        };
        upBtn.Click += (_, _) => { ActiveTab.ActivePane = 1; Up_Click(this, new RoutedEventArgs()); };

        _rightCrumbPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _rightCrumbText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)FindResource("TextDimBrush"),
        };

        Grid.SetColumn(upBtn, 0);
        Grid.SetColumn(_rightCrumbText, 1);
        crumbGrid.Children.Add(upBtn);
        crumbGrid.Children.Add(_rightCrumbText);
        crumb.Child = crumbGrid;
        Grid.SetRow(crumb, 0);

        // ---- 列表容器 ----
        var listGrid = new Grid();
        Grid.SetRow(listGrid, 1);

        _rightFileList = new ListView
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionMode = SelectionMode.Extended,
            ItemContainerStyle = (Style)FindResource("FileRow"),
            Padding = new Thickness(12, 0, 0, 0),
            Margin = new Thickness(6, 2, 4, 0),
            AllowDrop = true,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_rightFileList, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(_rightFileList, ScrollBarVisibility.Auto);
        VirtualizingPanel.SetIsVirtualizing(_rightFileList, true);
        VirtualizingPanel.SetVirtualizationMode(_rightFileList, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_rightFileList, ScrollUnit.Pixel);
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(_rightFileList, true);
        _rightFileList.View = BuildRightGridView();
        // 围栏式组容器：右面板与左面板共用同一份 FenceGroupStyle 资源
        _rightFileList.GroupStyle.Add((GroupStyle)FindResource("FenceGroupStyle"));

        _rightIconList = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionMode = SelectionMode.Extended,
            ItemContainerStyle = (Style)FindResource("IconCard"),
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(12, 0, 0, 0),
            Margin = new Thickness(10, 6, 4, 0),
            AllowDrop = true,
        };
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(_rightIconList, true);
        _rightIconList.GroupStyle.Add((GroupStyle)FindResource("FenceGroupStyle"));
        ScrollViewer.SetHorizontalScrollBarVisibility(_rightIconList, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_rightIconList, ScrollBarVisibility.Auto);

        _rightEmpty = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _rightEmpty.Children.Add(new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Ico.Folder"),
            Stretch = Stretch.Uniform,
            Width = 46,
            Height = 46,
            Stroke = (Brush)FindResource("TextFaintBrush"),
            StrokeThickness = 1,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        _rightEmptyText = new TextBlock
        {
            Text = "这个文件夹是空的",
            Margin = new Thickness(0, 12, 0, 0),
            Foreground = (Brush)FindResource("TextFaintBrush"),
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _rightEmpty.Children.Add(_rightEmptyText);

        _rightLoading = new Border
        {
            Background = (Brush)FindResource("Surface2Brush"),
            CornerRadius = new CornerRadius(7),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { Text = "正在读取…", FontSize = 11, Foreground = (Brush)FindResource("TextDimBrush") },
        };

        listGrid.Children.Add(_rightFileList);
        listGrid.Children.Add(_rightIconList);
        listGrid.Children.Add(_rightEmpty);
        listGrid.Children.Add(_rightLoading);

        root.Children.Add(crumb);
        root.Children.Add(listGrid);

        RightPane.Children.Add(root);

        // 焦点描边覆盖整个右面板（含顶部路径条）
        _rightFocusBorder = new Border
        {
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            BorderBrush = (Brush)FindResource("AccentBrush"),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(1),
        };
        RightPane.Children.Add(_rightFocusBorder);
        RightPane.PreviewMouseDown += (_, _) => SetActivePane(1);

        WireRightEvents();
    }

    private GridView BuildRightGridView()
    {
        var gv = new GridView
        {
            ColumnHeaderContainerStyle = (Style)FindResource("ColHeader"),
        };

        void Add(string key, string header, double width)
        {
            if (!_colByKey.TryGetValue(key, out var leftCol)) return;
            if (FileList.View is not GridView lgv || !lgv.Columns.Contains(leftCol)) return;   // 跟随左面板列显隐
            gv.Columns.Add(new GridViewColumn
            {
                Header = header,
                Width = width,
                CellTemplate = leftCol.CellTemplate,
            });
        }

        // 右面板更窄，用适合的默认列宽，不复用左面板的 460px 名称列；
        // 总和控制在 1080 宽双栏的可用宽度内，避免一打开就出现横向滚动条
        Add("name", "名称", 150);
        Add("modified", "修改日期", 96);
        Add("type", "类型", 76);
        Add("size", "大小", 62);
        if (_state.SearchScope is "global" or "tool") Add("path", "位置", 140);

        return gv;
    }

    // ============================================================ 右面板事件
    private void WireRightEvents()
    {
        var fl = _rightFileList!;
        var il = _rightIconList!;

        // 任何交互先切到右面板，再复用左面板的处理器
        fl.MouseDoubleClick += (s, e) => { ActiveTab.ActivePane = 1; List_MouseDoubleClick(s, e); };
        fl.SelectionChanged += (s, e) => { ActiveTab.ActivePane = 1; List_SelectionChanged(s, e); };
        fl.PreviewKeyDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewKeyDown(s, e); };
        fl.PreviewMouseDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseDownAny(s, e); };
        fl.PreviewMouseLeftButtonDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseDown(s, e); };
        fl.PreviewMouseMove += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseMove(s, e); };
        fl.PreviewMouseRightButtonDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewRightDown(s, e); };
        fl.PreviewMouseLeftButtonUp += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseUp(s, e); };
        fl.DragOver += (s, e) => { ActiveTab.ActivePane = 1; List_DragOver(s, e); };
        fl.Drop += (s, e) => { ActiveTab.ActivePane = 1; List_Drop(s, e); };

        il.MouseDoubleClick += (s, e) => { ActiveTab.ActivePane = 1; List_MouseDoubleClick(s, e); };
        il.SelectionChanged += (s, e) => { ActiveTab.ActivePane = 1; List_SelectionChanged(s, e); };
        il.PreviewKeyDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewKeyDown(s, e); };
        il.PreviewMouseDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseDownAny(s, e); };
        il.PreviewMouseLeftButtonDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseDown(s, e); };
        il.PreviewMouseMove += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseMove(s, e); };
        il.PreviewMouseRightButtonDown += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewRightDown(s, e); };
        il.PreviewMouseLeftButtonUp += (s, e) => { ActiveTab.ActivePane = 1; List_PreviewMouseUp(s, e); };
        il.DragOver += (s, e) => { ActiveTab.ActivePane = 1; List_DragOver(s, e); };
        il.Drop += (s, e) => { ActiveTab.ActivePane = 1; List_Drop(s, e); };
    }

    // ============================================================ 右面板面包屑
    private void RefreshRightCrumb()
    {
        if (_rightCrumbText == null) return;
        string cwd = ActiveTab.Right.Cwd;
        _rightCrumbText.Text = cwd.Length == 0 ? "（空）" : cwd;
        _rightCrumbText.ToolTip = cwd;
    }

    /// <summary>切换主题后重刷右面板里由代码创建、按构建时取色的画刷。</summary>
    private void RefreshRightPaneTheme()
    {
        if (_rightFileList == null) return;

        if (_rightCrumb != null)
        {
            _rightCrumb.Background = (Brush)FindResource("SurfaceBrush");
            _rightCrumb.BorderBrush = (Brush)FindResource("LineBrush");
        }

        if (_rightEmpty?.Children.Count > 0 && _rightEmpty.Children[0] is System.Windows.Shapes.Path icon)
            icon.Stroke = (Brush)FindResource("TextFaintBrush");
        if (_rightEmptyText != null)
            _rightEmptyText.Foreground = (Brush)FindResource("TextFaintBrush");

        if (_rightLoading != null)
        {
            _rightLoading.Background = (Brush)FindResource("Surface2Brush");
            _rightLoading.BorderBrush = (Brush)FindResource("LineBrush");
            if (_rightLoading.Child is TextBlock loadingText)
                loadingText.Foreground = (Brush)FindResource("TextDimBrush");
        }

        if (_rightFocusBorder != null)
            _rightFocusBorder.BorderBrush = (Brush)FindResource("AccentBrush");
    }
}
