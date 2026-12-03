using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FileFlow.Models;

namespace FileFlow;

/// <summary>
/// 主窗口第四部分：视图档位、列宽记忆、列显示隐藏、分组。
/// GridViewColumn 不是 FrameworkElement，没有 Tag，所以用字典把列和键对应起来。
/// </summary>
public partial class MainWindow
{
    private static readonly string[] ColumnOrder =
    {
        "name", "modified", "created", "accessed", "taken", "tags", "rating",
        "dimensions", "duration", "authors", "type", "size", "path",
    };

    private readonly Dictionary<GridViewColumn, string> _colKeys = new();
    private readonly Dictionary<string, GridViewColumn> _colByKey = new();

    // 窄面板时临时压缩固定列，空间恢复后按这里记录的原宽度还原
    private bool _columnsCompressed;
    private readonly Dictionary<string, double> _colPreferred = new();

    private void InitColumns()
    {
        if (FileList.View is not GridView gv) return;

        void Bind(GridViewColumn col, string key)
        {
            _colKeys[col] = key;
            _colByKey[key] = col;
        }

        Bind(ColName, "name");
        Bind(ColModified, "modified");
        Bind(ColCreated, "created");
        Bind(ColAccessed, "accessed");
        Bind(ColTaken, "taken");
        Bind(ColTags, "tags");
        Bind(ColRating, "rating");
        Bind(ColDimensions, "dimensions");
        Bind(ColDuration, "duration");
        Bind(ColAuthors, "authors");
        Bind(ColType, "type");
        Bind(ColSize, "size");
        Bind(ColPath, "path");

        ColName.HeaderContainerStyle = (Style)FindResource("ColHeaderFirst");
        ColSize.HeaderContainerStyle = (Style)FindResource("ColHeaderRight");

        // 点击列头排序：用列的键而不是下标，隐藏列之后也不会错位
        FileList.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
            new RoutedEventHandler((_, e) =>
            {
                if (e.OriginalSource is not GridViewColumnHeader header || header.Column == null) return;
                if (!_colKeys.TryGetValue(header.Column, out var key)) return;
                ApplySort(key);
            }));

        // 双击列头：按内容自动适应该列宽度
        FileList.AddHandler(System.Windows.Controls.Control.MouseDoubleClickEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, e) =>
            {
                if (e.OriginalSource is not GridViewColumnHeader header || header.Column == null) return;
                if (!_colKeys.TryGetValue(header.Column, out var key)) return;
                AutoFitColumn(key);
                e.Handled = true;
            }));

        ApplyColumnState();
    }

    /// <summary>该列内容的最大文本宽度（用于双击列头 / 全部自动调整）。</summary>
    private double MeasureColumn(string key)
    {
        double max = key switch
        {
            "name" => 120,
            "modified" => 96,
            "type" => 72,
            "size" => 56,
            "path" => 120,
            "taken" => 96,
            "tags" => 72,
            "rating" => 60,
            "dimensions" => 72,
            "duration" => 52,
            "authors" => 72,
            _ => 60,
        };

        foreach (var it in _view.Take(800))
        {
            string text = key switch
            {
                "name" => it.Name,
                "modified" => Format.FullDate(it.Modified),
                "created" => it.CreatedText,
                "accessed" => it.AccessedText,
                "taken" => it.DateTakenText,
                "tags" => it.TagsText,
                "rating" => it.RatingText,
                "dimensions" => it.DimensionsText,
                "duration" => it.DurationText,
                "authors" => it.AuthorsText,
                "type" => it.TypeText,
                "size" => it.IsDir ? "—" : it.SizeText,
                "path" => it.ParentText,
                _ => "",
            };
            if (string.IsNullOrEmpty(text)) continue;
            max = Math.Max(max, TextWidth(text));
        }
        return max;
    }

    private double TextWidth(string text)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
                FontSize, Brushes.Black, dpi.PixelsPerDip);
            return ft.Width;
        }
        catch
        {
            return text.Length * 8;   // 兜底估算
        }
    }

    /// <summary>按内容自动适应当前列宽（名称列仍按剩余空间自适应）。</summary>
    private void AutoFitColumn(string key)
    {
        if (key == "name") { UpdateNameColumn(); return; }
        if (!_colByKey.TryGetValue(key, out var col)) return;

        col.Width = Math.Clamp(MeasureColumn(key) + 28, 56, 460);
        SaveColumnWidths();
        RememberFolderView();
        StateStore.Save(_state);
    }

    /// <summary>全部列按内容自动调整。</summary>
    private void AutoFitAllColumns()
    {
        if (FileList.View is not GridView gv) return;
        foreach (var key in ColumnOrder)
        {
            if (key == "name") continue;
            if (!_colByKey.TryGetValue(key, out var col)) continue;
            if (!gv.Columns.Contains(col)) continue;   // 隐藏列跳过
            col.Width = Math.Clamp(MeasureColumn(key) + 28, 56, 460);
        }
        UpdateNameColumn();
        SaveColumnWidths();
        StateStore.Save(_state);
        ShowToast("已按内容自动调整全部列宽");
    }

    /// <summary>按状态同步列的显示与宽度。</summary>
    private void ApplyColumnState()
    {
        if (FileList.View is not GridView gv) return;

        // 「位置」列只在跨文件夹搜索（全盘 / 外部工具）或 Shell 命名空间（回收站原位置）时出现
        bool showPath = _state.SearchScope is "global" or "tool" || InShell;

        var wanted = ColumnOrder
            .Where(k => k switch
            {
                "name" => true,
                "path" => showPath,
                _ => !_state.HiddenColumns.Contains(k),
            })
            .ToList();

        foreach (var col in gv.Columns.ToList())
            if (_colKeys.TryGetValue(col, out var key) && !wanted.Contains(key))
                gv.Columns.Remove(col);

        for (int i = 0; i < wanted.Count; i++)
        {
            var col = _colByKey[wanted[i]];
            if (gv.Columns.Contains(col)) continue;
            gv.Columns.Insert(Math.Min(i, gv.Columns.Count), col);
        }

        // 列宽：优先用当前文件夹自己的记录，没有则用全局默认
        Dictionary<string, double> widths = _state.ColumnWidths;
        if (_cwd.Length > 0
            && _state.FolderViews.TryGetValue(StateStore.FolderKey(_cwd), out var fv)
            && fv.ColumnWidths.Count > 0)
        {
            widths = fv.ColumnWidths;
        }

        foreach (var key in ColumnOrder)
        {
            if (key == "name") continue;
            if (widths.TryGetValue(key, out double w) && w >= 40)
                _colByKey[key].Width = w;
        }

        UpdateHeaderTexts();
        UpdateNameColumn();
    }

    private void SaveColumnWidths()
    {
        if (_columnsCompressed) return;   // 压缩显示中的临时宽度不写回配置

        foreach (var key in ColumnOrder)
        {
            if (key == "name") continue;
            if (!_colByKey.TryGetValue(key, out var col)) continue;
            double w = col.Width;
            if (!double.IsNaN(w) && w >= 40) _state.ColumnWidths[key] = w;
        }
    }

    private void ToggleColumn(string key)
    {
        if (key == "name") return;

        if (_state.HiddenColumns.Contains(key)) _state.HiddenColumns.Remove(key);
        else _state.HiddenColumns.Add(key);

        StateStore.Save(_state);
        ApplyColumnState();
        StartMetaLoad();   // 首次显示元数据列时立即开始后台读取
    }

    private ContextMenu BuildColumnMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = FileList,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        foreach (var (key, title) in new[]
                 {
                     ("modified", "修改日期列"), ("created", "创建日期列"), ("accessed", "访问日期列"),
                     ("taken", "拍摄日期列"), ("tags", "标签列"), ("rating", "评级列"),
                     ("dimensions", "尺寸列"), ("duration", "时长列"), ("authors", "作者列"),
                     ("type", "类型列"), ("size", "大小列"),
                 })
        {
            string mark = _state.HiddenColumns.Contains(key) ? "    " : "✓  ";
            menu.Items.Add(Mi(mark + title, null, () => ToggleColumn(key)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("恢复默认列宽", "Ico.Refresh", () =>
        {
            _state.ColumnWidths.Clear();
            StateStore.Save(_state);
            _colByKey["modified"].Width = 152;
            _colByKey["type"].Width = 132;
            _colByKey["size"].Width = 96;
            UpdateNameColumn();
        }));
        menu.Items.Add(Mi("名称列适应窗口", "Ico.ArrowRight", UpdateNameColumn));
        menu.Items.Add(Mi("自动适应所有列", "Ico.Sort", AutoFitAllColumns));

        menu.Items.Add(new Separator());
        menu.Items.Add(GroupSubmenu());

        return menu;
    }

    // ============================================================ 视图 / 分组菜单
    private void ViewMenuBtn_Click(object sender, RoutedEventArgs e) => ViewMenu(null, null);

    private void ViewMenu(object? sender, MouseButtonEventArgs? e)
    {
        if (e != null) e.Handled = true;

        var menu = BuildViewMenu();
        menu.PlacementTarget = ViewSplit;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.Closed += (_, _) => ViewSplit.Tag = null;
        ViewSplit.Tag = "active";
        menu.IsOpen = true;
    }

    private ContextMenu BuildViewMenu()
    {
        var menu = new ContextMenu();

        void AddIcon(double size, string label)
        {
            bool active = _viewMode == "icons" && Math.Abs(_tileSize - size) < 1;
            menu.Items.Add(Mi((active ? "●  " : "    ") + label, null, () =>
            {
                SetTileSize(size);
                SetViewMode("icons");
            }));
        }

        void AddView(string mode, string label, string gesture)
        {
            string mark = _viewMode == mode ? "●  " : "    ";
            menu.Items.Add(Mi(mark + label, null, () => SetViewMode(mode), gesture));
        }

        // 与资源管理器一致的排列：四档图标 → 平铺 → 列表 → 详细信息
        AddIcon(256, "超大图标");
        AddIcon(96, "大图标");
        AddIcon(48, "中图标");
        AddIcon(16, "小图标");

        menu.Items.Add(new Separator());
        AddView("tiles", "平铺", "Ctrl+4");
        AddView("list", "列表", "Ctrl+2");
        AddView("details", "详细信息", "Ctrl+1");

        menu.Items.Add(new Separator());
        menu.Items.Add(GroupSubmenu());
        menu.Items.Add(Mi("把当前视图应用到所有文件夹", "Ico.Check", ApplyViewToAllFolders));

        return menu;
    }

    /// <summary>右键菜单里的「视图」子菜单（空区域右键、视图按钮右键共用）。</summary>
    private MenuItem ViewSubmenu()
    {
        var sub = new MenuItem { Header = "视图" };

        void AddIcon(double size, string label)
        {
            bool active = _viewMode == "icons" && Math.Abs(_tileSize - size) < 1;
            sub.Items.Add(Mi((active ? "●  " : "    ") + label, null, () =>
            {
                SetTileSize(size);
                SetViewMode("icons");
            }));
        }

        AddIcon(256, "超大图标");
        AddIcon(96, "大图标");
        AddIcon(48, "中图标");
        AddIcon(16, "小图标");

        sub.Items.Add(new Separator());
        foreach (var (mode, label, gesture) in new[]
                 {
                     ("tiles", "平铺", "Ctrl+4"), ("list", "列表", "Ctrl+2"), ("details", "详细信息", "Ctrl+1"),
                 })
        {
            string m = mode;
            string mark = _viewMode == m ? "●  " : "    ";
            sub.Items.Add(Mi(mark + label, null, () => SetViewMode(m), gesture));
        }

        sub.Items.Add(new Separator());
        sub.Items.Add(GroupSubmenu());
        return sub;
    }

    private MenuItem GroupSubmenu()
    {
        var sub = new MenuItem { Header = "分组依据" };

        foreach (var (key, label) in new[]
                 {
                     ("none", "不分组"), ("custom", "自定义分组"), ("type", "类型"), ("date", "修改日期"),
                     ("created", "创建日期"), ("accessed", "访问日期"),
                     ("taken", "拍摄日期"), ("rating", "评级"),
                     ("authors", "作者"), ("tags", "标签"), ("dimensions", "尺寸"),
                     ("duration", "时长"), ("size", "大小"),
                 })
        {
            string k = key;
            string mark = _state.GroupBy == k ? "●  " : "    ";
            sub.Items.Add(Mi(mark + label, null, () =>
            {
                _state.GroupBy = k;
                RememberFolderView();
                StateStore.Save(_state);
                Rebuild();
                if (k != "none" && _viewMode != "details")
                    ShowToast("分组只在“详细信息”视图里显示");
                if (k == "custom" && CustomGroupsFor(_cwd).Count == 0)
                {
                    // 还没建组：直接带用户去创建
                    ShowFolderGroupDialog();
                }
            }));
        }

        sub.Items.Add(new Separator());
        sub.Items.Add(Mi("自定义分组设置…", "Ico.Sort", ShowFolderGroupDialog));

        return sub;
    }

    /// <summary>打开当前文件夹的「自定义分组」编辑对话框；保存后应用分组。
    /// 注意：不再强制切换全局分组模式——建关键词组≠启用关键词分段（用户仍需在
    /// 「分组依据」里显式选择，否则此前的强制切换会静默压掉标记聚合）。</summary>
    internal void ShowFolderGroupDialog()
    {
        if (_viewMode != "details")
        {
            SetViewMode("details");   // 分组只在详细信息视图显示，先切过去
        }
        var dlg = new FolderGroupDialog(_cwd, CustomGroupsFor(_cwd)) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result != null)
        {
            SaveCustomGroups(_cwd, dlg.Result);
            Rebuild();
        }
    }

    // ============================================================ 视图切换的快捷键
    private void CycleView(int dir)
    {
        string[] order = { "details", "list", "tiles", "icons" };
        int i = Array.IndexOf(order, _viewMode);
        if (i < 0) i = 0;
        SetViewMode(order[(i + dir + order.Length) % order.Length]);
    }
}

/// <summary>自定义分组：组名 → 组头色条画刷（查主窗口当前文件夹的 CustomGroups）。</summary>
public sealed class GroupColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (value is string name && Application.Current?.MainWindow is MainWindow mw)
            return mw.GroupColorOf(name);
        var fallback = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8E));
        fallback.Freeze();
        return fallback;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>围栏组头管理按钮可见性：组名属于当前文件夹的标记分组才显示（散文件/系统分组隐藏）。</summary>
public sealed class MarkGroupActionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (value is string name && Application.Current?.MainWindow is MainWindow mw
            && mw.HasMarkGroupNamed(name))
            return Visibility.Visible;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 拖拽标记分组时的动效层（挂窗口根 Grid）：跟随鼠标的**整组快照幻影**（VisualBrush 抓源组围栏，
/// 半透明+组色边框+阴影+淡入）+ 目标组标签条上/下边缘的插入位置指示线。
/// 位置由 MainWindow 在 GiveFeedback / DragOver 中驱动。
/// </summary>
internal sealed class FenceDragAdorner : Adorner
{
    private readonly Canvas _canvas = new() { IsHitTestVisible = false };
    private readonly Border _ghost;
    private readonly double _ghostWidth;
    private readonly System.Windows.Shapes.Rectangle _line = new()
    {
        Height = 3,
        RadiusX = 1.5,
        RadiusY = 1.5,
        Fill = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Visibility = Visibility.Collapsed,
    };

    public FenceDragAdorner(UIElement adorned, string name, Brush color, Visual? snapshot) : base(adorned)
    {
        Brush bg;
        double w = double.NaN, h = double.NaN;
        if (snapshot is FrameworkElement fe && fe.ActualWidth > 10 && fe.ActualHeight > 10)
        {
            // 整组快照：所见即所拖（围栏边框 + 标签条 + 成员行）
            bg = new VisualBrush(snapshot)
            {
                Stretch = Stretch.Uniform,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            w = fe.ActualWidth;
            h = fe.ActualHeight;
        }
        else
        {
            bg = color;   // 无快照时退回组名胶囊
        }

        _ghost = new Border
        {
            CornerRadius = new CornerRadius(8),
            Width = w,
            Height = h,
            Padding = snapshot == null ? new Thickness(12, 4, 12, 4) : new Thickness(0),
            Background = bg,
            BorderBrush = color,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(-4000, -4000),   // 显示前藏在窗口外
            Opacity = 0,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.5,
            },
        };
        if (snapshot == null)
        {
            _ghost.Child = new TextBlock
            {
                Text = name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x18)),
            };
        }
        _ghostWidth = double.IsNaN(w) ? 0 : w;
        _canvas.Children.Add(_ghost);
        _canvas.Children.Add(_line);
        AddVisualChild(_canvas);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _canvas;

    protected override Size ArrangeOverride(Size finalSize)
    {
        _canvas.Arrange(new Rect(new Point(0, 0), finalSize));
        return finalSize;
    }

    /// <summary>幻影淡入并定位到指定点（窗口客户区坐标；光标近似"抓着组头"：水平居中、垂直上移 18px）。</summary>
    public void Show(Point at)
    {
        MoveTo(at);
        _ghost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.78, TimeSpan.FromMilliseconds(140)));
    }

    public void MoveTo(Point at)
    {
        var tt = (TranslateTransform)_ghost.RenderTransform!;
        tt.X = double.IsNaN(_ghostWidth) ? at.X + 14 : at.X - _ghostWidth / 2;
        tt.Y = at.Y - 18;
    }

    /// <summary>在目标标签条上/下边缘画插入指示线（窗口客户区坐标）。</summary>
    public void ShowLine(double x, double y, double width)
    {
        _line.Visibility = Visibility.Visible;
        Canvas.SetLeft(_line, x);
        Canvas.SetTop(_line, y);
        _line.Width = width;
    }

    public void HideLine() => _line.Visibility = Visibility.Collapsed;

    public void HideAll()
    {
        _ghost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(80)));
        HideLine();
    }
}
