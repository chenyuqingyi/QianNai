using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileFlow.Models;
using FileFlow.Services;
using FileFlow.Views;
using Microsoft.Win32;
using ShapePath = System.Windows.Shapes.Path;

namespace FileFlow;

public partial class MainWindow : Window
{
    private readonly AppState _state;

    // ---- 多标签：所有「跟文件夹走」的状态都放在 TabState 里，
    //      这里用同名属性转发，原有代码一行都不用改。
    private readonly List<TabState> _tabs = new();
    private int _tabIndex;

    private TabState ActiveTab
    {
        get
        {
            if (_tabs.Count == 0) _tabs.Add(new TabState());
            return _tabs[Math.Clamp(_tabIndex, 0, _tabs.Count - 1)];
        }
    }

    // ---- 当前活动面板（双栏时是左/右之一，单栏时恒为 Left）
    private PaneState ActivePane => ActiveTab.Active;

    private List<FileItem> _all { get => ActivePane.All; set => ActivePane.All = value; }
    private List<FileItem> _view { get => ActivePane.View; set => ActivePane.View = value; }
    private string _cwd { get => ActivePane.Cwd; set => ActivePane.Cwd = value; }
    private List<string> _history => ActivePane.History;
    private int _hi { get => ActivePane.Hi; set => ActivePane.Hi = value; }
    private PinConfig? _pins { get => ActivePane.Pins; set => ActivePane.Pins = value; }
    private string _filter { get => ActivePane.Filter; set => ActivePane.Filter = value; }
    private bool _deepMode => _state.SearchScope != "folder";
    private List<FileItem>? _deepResults { get => ActivePane.DeepResults; set => ActivePane.DeepResults = value; }
    private HashSet<string> _selected => ActivePane.Selected;
    private System.ComponentModel.ICollectionView? _grouped
    {
        get => ActivePane.Grouped;
        set => ActivePane.Grouped = value;
    }

    private CancellationTokenSource? _cts;
    private string _deepResultsSource = "索引";
    private FileItem? _renaming;
    private Point _dragOrigin;
    private bool _mayDrag;
    private string _themeMode = "system";

    // 视图 / 选中 / 预览
    private string _viewMode = "details";   // details | list | icons | tiles
    private bool _iconView => _viewMode != "details";
    private bool _syncingSelection;
    private bool _titleSearchSyncing;
    private CancellationTokenSource? _previewCts;
    private readonly DispatcherTimer _mediaTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _mediaPlaying;
    private bool _mediaDragging;
    private TextBlock? _metaSizeValue;
    private FileItem? _previewItem;

    // 启动尚未完成时，其他程序通过 ShellExecute 传来的目录；OnLoaded 直接用它作为起始目录
    private string? _pendingShellOpen;
    private bool _loaded;

    // 冷启动动画：窗口首次显示时淡入并让内容轻微上浮
    private bool _launchAnimation;

    // 更新安装前的程序退出：跳过「正在传输 / 外壳模式」的关闭确认
    internal bool ExitForUpdate;

    // 托盘常驻：真退出标志（托盘菜单退出 / 系统关机）。false 时关闭窗口 = 隐藏到托盘。
    private bool _realExit;
    private WindowState _preTrayState = WindowState.Normal;

    // 启动耗时打点（仅 FF_PERF_LOG=1 时写入 %TEMP%\ff_perf.log）
    private static readonly System.Diagnostics.Stopwatch LaunchSw = System.Diagnostics.Stopwatch.StartNew();

    // 图标网格缩放 / PDF 会话
    private List<DriveVm> _drives = new();
    private double _tileSize = 96;
    private PdfSession? _pdf;
    private int _pdfPage;

    public MainWindow()
    {
        PerfLog("ctor begin");
        InitializeComponent();
        PerfLog("ctor: xaml");
        _state = StateStore.Load();
        _themeMode = _state.Theme;
        PerfLog("ctor: state");
        InitNoticeCenter();   // 通知状态面板：订阅全局异常/错误状态源（集合通知报错等）

        // 方案 B：接管不再写注册表，无需迁移；历史残留统一在 OnLoaded 中还原。
        PerfLog("ctor: folder-open");

        // 开机自启动项跟随当前 exe 自愈（设置里关闭则移除）。
        // 启动阶段保持普通优先级：WPF 初始化很吃 CPU，先不抢占桌面/资源管理器，
        // 等首帧和目录加载完成后再恢复用户设置的优先级（见 OnLoaded）。
        AutoStartService.Apply(_state.AutoStart);
        PerfLog("ctor: autostart");

        Width = Math.Max(1080, _state.WindowWidth);
        Height = Math.Max(560, _state.WindowHeight);
        if (_state.WindowMaximized) WindowState = WindowState.Maximized;

        // 由登录启动项拉起且开启“启动后最小化”时，在窗口出现前就最小化，避免闪一下抢焦点
        bool autoStartLaunch = Environment.GetCommandLineArgs().Skip(1)
            .Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        if (autoStartLaunch && _state.StartMinimized) WindowState = WindowState.Minimized;

        // 冷启动动画：窗口淡入 + 内容轻微上浮；最小化启动或系统关闭动画时跳过
        _launchAnimation = WindowState != WindowState.Minimized && SystemParameters.ClientAreaAnimation;
        if (_launchAnimation) Opacity = 0;

        Loaded += OnLoaded;
        Closed += OnClosed;
        Closing += OnClosing;
        SizeChanged += (_, _) => UpdateNameColumn();
        PreviewMouseDown += (_, _) => NoteVaultActivity();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewMouseWheel += OnWindowPreviewMouseWheel;
        SourceInitialized += (_, _) => Native.UseRoundedCorners(this, WindowState == WindowState.Normal);
        StateChanged += (_, _) =>
        {
            UpdateCaptionGlyphs();
            // 圆角只在普通窗口状态启用；最大化 / 全屏贴边时用直角
            Native.UseRoundedCorners(this, WindowState == WindowState.Normal);
        };
        UpdateCaptionGlyphs();
        Native.ConstrainMaximizeToWorkArea(this);

        InitColumns();
        PerfLog("ctor: columns");
        ApplyFontFamily();
        PerfLog("ctor: font");
        _mediaTimer.Tick += (_, _) => UpdateMediaPosition();
        PerfLog("ctor done");

        // 系统关机 / 注销时走真退出，不缩托盘
        if (Application.Current != null)
            Application.Current.SessionEnding += (_, _) => _realExit = true;
    }

    /// <summary>启动时每天最多检查一次更新；失败静默，手动检查在 设置 → 关于 / 更新。</summary>
    private async Task CheckDailyUpdateAsync()
    {
        if (!_state.UpdateCheckEnabled || string.IsNullOrWhiteSpace(_state.UpdateSource)) return;
        if (_state.LastUpdateCheckUtc is { } last && last.ToLocalTime().Date >= DateTime.Today) return;

        try
        {
            var info = await UpdateService.CheckAsync(_state.UpdateSource);
            if (info == null) return;

            if (_state.AutoInstallUpdates)
            {
                ShowToast($"正在下载更新 {info.Version}…");
                await UpdateService.DownloadAndInstallSilentlyAsync(info);
                ShowToast($"安装程序已启动，程序将退出并自动重启到 {info.Version}");
                await Task.Delay(1200);
                ExitForUpdate = true;
                Application.Current.Shutdown();
                return;
            }

            ShowToast($"发现新版本 {info.Version}：设置 → 关于 / 更新 中下载");
        }
        catch (Exception ex)
        {
            if (_state.AutoInstallUpdates)
                ShowToast("自动更新失败：" + ex.Message, true);
        }
        finally
        {
            _state.LastUpdateCheckUtc = DateTime.UtcNow;
            StateStore.Save(_state);
        }
    }

    /// <summary>
    /// 窗口级快捷键：原生资源管理器键位 + 应用扩展键位，均可由用户在
    /// 设置 → 快捷键 中重新绑定。文本输入框获得焦点时不抢按键。
    /// </summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        NoteVaultActivity();

        // 重命名输入框：Enter/Esc 交给列表处理
        if (_renaming != null && e.OriginalSource is TextBox) return;

        // 全屏 / 系统对话框接管：Esc 优先，即使在文本框中
        if (e.Key == Key.Escape)
        {
            if (_fullScreen) { e.Handled = true; ToggleFullScreen(); return; }
        }


        if (IsTextInputFocused()) return;

        string gesture = GestureOf(e);
        if (gesture.Length == 0) return;

        foreach (var action in ShortcutCatalog.All)
        {
            if (!string.Equals(ShortcutCatalog.Get(_state, action.Id), gesture,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            e.Handled = true;
            ExecuteShortcut(action.Id);
            return;
        }
    }

    /// <summary>把按键事件转成规范化的手势字符串（Ctrl+Shift+Alt+Win+Key）。</summary>
    private static string GestureOf(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin)
            return "";

        var mods = Keyboard.Modifiers;
        var parts = new List<string>();
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(key.ToString());
        return ShortcutCatalog.Normalize(string.Join("+", parts));
    }

    private static bool IsTextInputFocused()
    {
        DependencyObject? node = Keyboard.FocusedElement as DependencyObject;
        while (node != null)
        {
            if (node is TextBoxBase or PasswordBox or ComboBox) return true;
            node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void ExecuteShortcut(string id)
    {
        switch (id)
        {
            case "copy": SetClipboard(cut: false); break;
            case "cut": SetClipboard(cut: true); break;
            case "paste": PasteInto(_cwd); break;
            case "delete": DeleteSelected(); break;
            case "deletePermanent": DeletePermanent(); break;
            case "rename": StartRename(); break;
            case "properties": ShowProperties(); break;
            case "newFolder": NewFolder(); break;
            case "selectAll": SelectAllItems(); break;
            case "invertSelection": InvertSelection(); break;
            case "undo": UndoLast(); break;
            case "redo": RedoLast(); break;
            case "back": Back_Click(this, new RoutedEventArgs()); break;
            case "forward": Forward_Click(this, new RoutedEventArgs()); break;
            case "up": Up_Click(this, new RoutedEventArgs()); break;
            case "refresh": _ = ReloadAsync(); break;
            case "addressBar": ShowPathEditor(); break;
            case "search":
                SearchBox.Focus();
                SearchBox.SelectAll();
                break;
            case "preview": SetPreviewVisible(PreviewHost.Visibility != Visibility.Visible); break;
            case "viewDetails": SetViewMode("details"); break;
            case "viewList": SetViewMode("list"); break;
            case "viewIcons": SetViewMode("icons"); break;
            case "viewTiles": SetViewMode("tiles"); break;
            case "fullscreen": ToggleFullScreen(); break;
            case "dualPane": SetDualMode(!_dualMode); break;
            case "multiSelect": SetMultiSelectMode(!_state.MultiSelectMode); break;
            case "zoomIn": ZoomIcons(1); break;
            case "zoomOut": ZoomIcons(-1); break;
            case "zoomReset": SetTileSize(96); break;
            case "newTab": NewTab(); break;
            case "closeTab": CloseActiveTab(); break;
            case "nextTab": CycleTab(1); break;
            case "prevTab": CycleTab(-1); break;
            case "settings": SettingsButton_Click(this, new RoutedEventArgs()); break;
        }
    }

    private void SelectAllItems()
    {
        if (_state.MultiSelectMode)
        {
            foreach (var it in _view)
                if (_selected.Add(it.FullPath)) it.Check = true;
            UpdateStatus();
            UpdatePreview();
            UpdateBatchBar();
        }
        else
        {
            ActiveList.SelectAll();
        }
    }

    /// <summary>Ctrl+滚轮缩放：详细信息/列表下先切到图标视图，保证缩放可见。</summary>
    private void ZoomIcons(int dir)
    {
        if (_viewMode is "details" or "list") SetViewMode("icons");
        CycleIconSize(dir);
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

        DependencyObject? src = e.OriginalSource as DependencyObject;

        if (FindAncestor<FrameworkElement>(src, x => x.Name == "PreviewHost") != null)
        {
            e.Handled = true;
            ResizePreview(e.Delta > 0 ? 24 : -24);
            return;
        }

        if (IsFileArea(src))
        {
            e.Handled = true;
            // 只有真的命中右面板才切活动面板。单栏时 _rightFileList / _rightIconList 还是 null，
            // 直接用 == 比较会把「没有 ListView 祖先（图标视图）」误判成右面板（null == null），
            // 活动面板被切到空的右栏后，下一次 Rebuild 就会把「这个文件夹是空的」写到左栏。
            var hit = FindAncestor<ListBox>(src, null);
            if ((_rightFileList != null && ReferenceEquals(hit, _rightFileList))
                || (_rightIconList != null && ReferenceEquals(hit, _rightIconList)))
                SetActivePane(1);
            ZoomIcons(e.Delta > 0 ? 1 : -1);
        }
    }

    private void ResizePreview(int delta)
    {
        if (PreviewCol == null || PreviewHost.Visibility != Visibility.Visible) return;

        double w = Math.Clamp(PreviewCol.ActualWidth + delta, 240, 900);
        PreviewCol.Width = new GridLength(w);
        _state.PreviewWidth = w;
        StateStore.Save(_state);
    }

    private static bool IsFileArea(DependencyObject? node)
    {
        while (node != null)
        {
            // 侧栏列表是 ItemsControl，只有文件区才使用 ListView / ListBox
            if (node is ListView or ListBox) return true;
            node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? node, Func<T, bool>? match = null)
        where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T t && (match == null || match(t))) return t;
            node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void ApplySort(string key)
    {
        if (_state.SortKey == key) _state.SortDesc = !_state.SortDesc;
        else { _state.SortKey = key; _state.SortDesc = false; }

        RememberFolderView();
        StateStore.Save(_state);
        Rebuild();
    }

    private ListBox ActiveList
    {
        get
        {
            bool right = ActiveTab.ActivePane == 1;
            if (_iconView)
                return right && _rightIconList != null ? _rightIconList : IconList;
            return right && _rightFileList != null ? _rightFileList : FileList;
        }
    }

    /// <summary>根据事件来源列表，把活动面板切到对应的一侧。左右列表共用处理器时靠它区分。</summary>
    private void ActivatePaneBySender(object sender)
    {
        if (_rightFileList != null
            && (ReferenceEquals(sender, _rightFileList) || ReferenceEquals(sender, _rightIconList)))
            SetActivePane(1);
        else
            SetActivePane(0);
    }

    private void UpdateSearchHint()
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        SearchHint.Text = _state.SearchScope switch
        {
            "deep" => "搜索当前文件夹及子文件夹",
            "global" => "全盘搜索（系统索引）",
            "tool" => $"用 {ExternalSearch.ToolDisplayName(_state.SearchToolPath)} 搜索",
            _ => "搜索当前文件夹",
        };
        // 有筛选条件时按钮高亮，避免用户忘记筛选仍在生效
        if (SearchFilterBtn != null)
            SearchFilterBtn.Foreground = (Brush)FindResource(HasSearchFilter ? "AccentBrush" : "TextFaintBrush");
    }

    // ============================================================ 启动

    /// <summary>启动完成后恢复用户设置的进程优先级，避免启动阶段与桌面/资源管理器抢 CPU。</summary>
    private async Task RestorePriorityAfterStartupAsync()
    {
        await Task.Delay(3000);
        AutoStartService.ApplyPriority(_state.ProcessPriority);
    }

    /// <summary>首次显示：窗口淡入，内容从下方轻微归位；最大化时只淡入。</summary>
    private void PlayLaunchAnimation()
    {
        if (!_launchAnimation) return;
        _launchAnimation = false;

        // 等首帧渲染完再开始，避免初始化工作把动画卡在半透明状态
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = ease,
            });

            if (WindowState == WindowState.Normal && Content is UIElement root)
            {
                var move = new TranslateTransform(0, 6);
                root.RenderTransform = move;
                move.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            }
        }));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlayLaunchAnimation();
        PerfLog("loaded begin");

        // 托盘常驻：窗口句柄就绪后安装托盘图标（关闭=缩托盘，右键退出）。
        // 仅持有单实例锁的进程安装，多开实例不装。
        if (App.TrayIconAllowed)
            TrayIcon.Install(this, ShowFromTray, ExitForReal);

        string fallback = _state.LastPath ?? "";

        // 命令行传入路径时优先（用于“在新窗口中打开”）
        var cmdArgs = Environment.GetCommandLineArgs();
        bool fromCli = cmdArgs.Length > 1 && !cmdArgs[1].StartsWith('-')
                       && Directory.Exists(cmdArgs[1]);
        if (fromCli) fallback = Path.GetFullPath(cmdArgs[1]);

        if (string.IsNullOrEmpty(fallback) || !Directory.Exists(fallback))
            fallback = DefaultFolder();

        // 新窗口只开一个标签；正常启动则恢复上次的标签页
        InitTabs(fallback);
        if (fromCli)
        {
            _tabs.Clear();
            _tabs.Add(new TabState { Cwd = fallback });
            _tabIndex = 0;
        }
        PerfLog("tabs done");

        ApplyTheme(_themeMode, save: false);
        SetViewMode(_state.View, save: false);
        SetTileSize(_state.IconTile, save: false);
        SetPreviewVisible(_state.ShowPreview, save: false);
        ApplyTitleBarVisibility();
        SetMultiSelectMode(false);   // 多选模式是会话级状态，启动总是关闭
        PerfLog("ui settings done");

        // 每次启动都保证私密空间与文件夹锁处于锁定状态（除非用户关闭了启动锁定）
        if (_state.VaultLockOnStart && !VaultService.IsLocked)
        {
            try { VaultService.Lock(); } catch { }
        }
        try { FolderLockService.LockAll(); } catch { }
        UpdateVaultUi();
        PerfLog("locks done");

        _treeCollapsed = _state.TreeCollapsed;
        ApplyTreeState();

        string start = Directory.Exists(ActiveTab.Cwd) ? ActiveTab.Cwd : fallback;

        // 上次退出时可能停在已上锁的文件夹里：从它的上一级开始，避免启动就弹密码框
        if (FolderLockService.IsUnderLocked(start) && !FolderLockService.IsSessionUnlocked(start))
        {
            string? root = FolderLockService.LockRootOf(start);
            start = root != null ? (Path.GetDirectoryName(root) ?? fallback) : fallback;
        }

        // 冷启动时其他程序已请求打开目录：直接以它为起点，避免「先恢复上次目录再跳转」的双重导航
        if (_pendingShellOpen is { } shellTarget)
        {
            _pendingShellOpen = null;
            start = shellTarget;
        }
        var navTask = NavigateAsync(start, push: true);
        _loaded = true;
        if (_pendingShellOpen is { } pending)
        {
            _pendingShellOpen = null;
            navTask = NavigateAsync(pending, push: true);
        }
        PerfLog("nav started");
        await navTask;
        PerfLog("nav done");
        UpdateTabStrip();
        UpdateWindowTitle();
        UpdateNameColumn();
        UpdatePaneFocusVisuals();
        ActiveList.Focus();

        // 首帧稳定后再恢复用户设置的进程优先级，避免启动阶段拖慢桌面右键等系统响应
        _ = RestorePriorityAfterStartupAsync();

        // 首帧已出：插件扫描、接管监听、文件夹关联重写都推迟到首帧之后，避免拖慢冷启动
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            ReloadPlugins();
            PerfLog("deferred plugins done");
            SyncTakeover();
            PerfLog("deferred takeover done");
        }));

        // 方案 B 资源管理器接管：不再写任何 Shell 注册表（消除右键菜单卡顿源头）。
        // 开关语义变为「监听新 explorer 窗口 → 千奈接管打开 → 关闭该窗口」。
        // 无论开关状态如何，都先把历史注册表接管还原为系统默认。
        _ = Task.Run(() =>
        {
            if (FolderOpenService.IsEnabled()) FolderOpenService.Apply(false, "");
        });
        if (_state.FolderOpenHandler)
        {
            ExplorerWatchService.Start(Dispatcher, OpenPathFromShell);
        }

        // 启动时每天最多检查一次更新，不阻塞目录浏览
        _ = CheckDailyUpdateAsync();

        // 配置里开启过“替代资源管理器”，但当前 Winlogon Shell 不是本程序（例如换了 exe 位置）：
        // 不静默失败，提示用户重新应用
        if (_state.ReplaceExplorer && !ShellReplacementService.IsFileFlowShell())
            ShowToast("系统外壳接管未生效（程序位置可能已变化），请到 设置 → 启动 重新应用", true);

#if DEBUG
        // 验证三按钮选择框渲染
        if (Environment.GetEnvironmentVariable("FF_DEV_CONFIRM") == "1")
            _ = Dispatcher.BeginInvoke(new Action(() => ConfirmWindow.AskChoice(this, "移入私密空间",
                    "选择移入私密空间的方式：", "IMG_20261027_202016.png",
                    "移动（删除原文件）", "复制（保留原文件）", danger: true)),
                DispatcherPriority.ApplicationIdle);

        // 验证内嵌网页窗口
        if (Environment.GetEnvironmentVariable("FF_DEV_WEBWIN") == "1")
            _ = Dispatcher.BeginInvoke(new Action(() => WebWindow.Show(this, "about:blank", "内嵌页面测试")),
                DispatcherPriority.ApplicationIdle);
#endif

        _ = LoadSidebarAsync();

        // 内置 AList 随启动自动运行（用户在设置里勾选过）
        if (_state.AListAutoStart && AListService.IsInstalled && !AListService.IsManagedRunning)
        {
            _ = Task.Run(async () =>
            {
                var (err, pwd) = await AListService.StartAsync();
                if (err == null)
                {
                    AListService.EnsureBuiltinLocation(_state.NetworkLocations, pwd);
                    Dispatcher.Invoke(RefreshNetworkLocations);
                }
            });
        }

        _ = Dispatcher.BeginInvoke(new Action(() =>
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged),
            DispatcherPriority.Background);

#if DEBUG
        if (Environment.GetEnvironmentVariable("FF_DEV_RENAME") is "1" or "2" or "3" && _view.Count > 0)
            _ = Dispatcher.BeginInvoke(new Action(() => OpenBatchRename(_view.Take(4).ToList())),
                DispatcherPriority.ApplicationIdle);

        if (Environment.GetEnvironmentVariable("FF_DEV_CONTEXTMENU") == "1" && _view.Count > 0)
            _ = Dispatcher.BeginInvoke(new Action(() => ShowWin11Menu(new List<string> { _view[0].FullPath }, _view[0])),
                DispatcherPriority.ApplicationIdle);

        string? devSel = Environment.GetEnvironmentVariable("FF_DEV_SELECT");
        if (!string.IsNullOrEmpty(devSel))
        {
            var target = _view.FirstOrDefault(i => i.Name.Contains(devSel, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                _selected.Clear();
                _selected.Add(target.FullPath);
                RestoreSelection();
                ActiveList.ScrollIntoView(target);

                if (Environment.GetEnvironmentVariable("FF_DEV_OPENWITH") == "1")
                    _ = Dispatcher.BeginInvoke(new Action(() => OpenWith(target)),
                        DispatcherPriority.ApplicationIdle);
            }
        }

        string? devScroll = Environment.GetEnvironmentVariable("FF_DEV_SCROLL");
        if (double.TryParse(devScroll, out double off) && _iconView)
        {
            var panel = FindVisualChild<Controls.VirtualizingWrapPanel>(IconList);
            panel?.SetVerticalOffset(off);
        }

        if (double.TryParse(Environment.GetEnvironmentVariable("FF_DEV_TILE"), out double tile))
            SetTileSize(tile, save: false);

        string? devNav = Environment.GetEnvironmentVariable("FF_DEV_NAV");
        if (!string.IsNullOrEmpty(devNav))
        {
            foreach (var p in devNav.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                await NavigateAsync(p);
                await Task.Delay(250);
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_PASTE") == "1")
        {
            await Task.Delay(600);
            PasteInto(_cwd);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_SIDEPOS") == "1")
        {
            await Task.Delay(1200);
            foreach (var b in FindVisualChildren<Button>(QuickList)
                         .Concat(FindVisualChildren<Button>(FavList))
                         .Concat(FindVisualChildren<Button>(DriveList)))
            {
                if (b.CommandParameter is not string sp || b.ActualWidth <= 0) continue;
                var tl = b.PointToScreen(new Point(0, 0));
                DragLog($"side {sp} @ {tl.X:0},{tl.Y:0} {b.ActualWidth:0}x{b.ActualHeight:0}");
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_FOCUS") == "1")
        {
            await Task.Delay(300);
            ActiveList.Focus();
            Keyboard.Focus(ActiveList);
            DragLog($"focus set, focused={Keyboard.FocusedElement?.GetType().Name}");
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("FF_DEV_TABS"), out int extraTabs))
        {
            string[] demo = { @"C://Windows", @"C://Program Files", @"D://", @"E://" };
            for (int i = 0; i < extraTabs && i < demo.Length; i++)
            {
                if (!Directory.Exists(demo[i])) continue;
                NewTab(demo[i]);
                await Task.Delay(400);
            }
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("FF_DEV_TAB"), out int tabIdx))
        {
            await Task.Delay(400);
            SwitchTab(tabIdx);
            await Task.Delay(600);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_DIAG") == "1")
        {
            string kw = Environment.GetEnvironmentVariable("FF_DEV_DIAG_KW") ?? "readme";
            DragLog("=== diag ===\n" + GlobalSearch.Diagnose(kw));
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_DETAILS") == "1")
        {
            await Task.Delay(300);
            SetDetailsMode(true);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_SYSMENU") == "1")
        {
            await Task.Delay(400);
            var tgt = _view.FirstOrDefault() ?? null;
            var paths = tgt != null
                ? new List<string> { tgt.FullPath }
                : new List<string> { _cwd };
            ShowSystemMenu(paths);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_WIN11MENU") == "1")
        {
            await Task.Delay(1500);
            var tgt = _view.FirstOrDefault();
            if (tgt != null)
            {
                _selected.Clear();
                _selected.Add(tgt.FullPath);
                RestoreSelection();
                ActiveList.ScrollIntoView(tgt);
                await Task.Delay(300);
                ShowWin11Menu(new List<string> { tgt.FullPath }, tgt);
            }
            else
            {
                ShowWin11EmptyMenu();
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_WIN11EMPTY") == "1")
        {
            await Task.Delay(1500);
            ShowWin11EmptyMenu();
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_SETTINGS") == "1")
        {
            await Task.Delay(500);
            int page = int.TryParse(Environment.GetEnvironmentVariable("FF_DEV_SETTINGS_PAGE"), out int p) ? p : -1;
            Views.SettingsWindow.Show(this, _state, ApplySettingsFromState, m => ApplyTheme(m), page);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_STRESS") == "1")
        {
            // 压力测试：反复开关双栏 + 切视图 + 切面板，验证不崩溃
            for (int i = 0; i < 3; i++)
            {
                SetDualMode(true);
                await Task.Delay(300);
                SetViewMode(i % 2 == 0 ? "list" : "details");
                await Task.Delay(200);
                ActiveTab.ActivePane = 1;
                await Task.Delay(150);
                SetDualMode(false);
                await Task.Delay(200);
            }
            SetViewMode("details");
            await Task.Delay(300);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_DUAL") == "1")
        {
            await Task.Delay(500);
            SetDualMode(true);
            await Task.Delay(600);

            string? rpath = Environment.GetEnvironmentVariable("FF_DEV_DUAL_RPATH");
            if (!string.IsNullOrEmpty(rpath) && Directory.Exists(rpath))
            {
                ActiveTab.ActivePane = 1;
                await NavigateAsync(rpath, push: true);
                ActiveTab.ActivePane = 0;
                await Task.Delay(500);
            }

            if (Environment.GetEnvironmentVariable("FF_DEV_FOCUS_RIGHT") == "1")
                SetActivePane(1);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_ZIP") == "1")
        {
            await Task.Delay(400);
            var z = _view.FirstOrDefault(i => i.Ext.Equals("zip", StringComparison.OrdinalIgnoreCase));
            if (z != null) { OpenZip(z.FullPath); }
            await Task.Delay(900);

            string? zsub = Environment.GetEnvironmentVariable("FF_DEV_ZIP_ENTER");
            if (!string.IsNullOrEmpty(zsub))
            {
                var d = _view.FirstOrDefault(i => i.IsDir && i.ZipPath.Length > 0 && i.Name == zsub);
                if (d != null) { OpenZipItem(d); }
            }
            await Task.Delay(900);
        }

        string? devSearch = Environment.GetEnvironmentVariable("FF_DEV_SEARCH");
        if (!string.IsNullOrEmpty(devSearch))
        {
            await Task.Delay(400);
            SetSearchScope(Environment.GetEnvironmentVariable("FF_DEV_SEARCH_SCOPE") ?? "global");
            SearchBox.Text = devSearch;
            await Task.Delay(2200);
        }

        string? devView = Environment.GetEnvironmentVariable("FF_DEV_VIEW");
        if (!string.IsNullOrEmpty(devView)) SetViewMode(devView, save: false);

        if (Environment.GetEnvironmentVariable("FF_DEV_CRUMBHIT") == "1")
        {
            await Task.Delay(1200);
            var btn = CrumbPanel.Children.OfType<Button>().LastOrDefault(b => b.ActualWidth > 0);
            if (btn == null) DragLog("crumb hit: no button");
            else
            {
                var pt = btn.TranslatePoint(new Point(btn.ActualWidth / 2, btn.ActualHeight / 2), PathHost);
                var hit = CrumbUnder(PathHost.InputHitTest(pt));
                DragLog($"crumb hit: {hit?.Tag ?? "<null>"} expect {btn.Tag}");
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_CYCLE") == "1")
        {
            await Task.Delay(800);
            for (int i = 0; i < 8; i++)
            {
                CycleView();
                DragLog($"cycle {i + 1}: {_viewMode}/{_tileSize} glyph={ViewGlyph()}");
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_NEWMENU") == "1")
        {
            await Task.Delay(800);
            foreach (var t in ShellNew.Types)
                DragLog($"newtype {t.Extension} \"{t.DisplayName}\" template={t.TemplatePath ?? "-"} data={t.Data?.Length ?? 0}");
            DragLog("newmenu " + string.Join(" | ", BuildWin11EmptyItems()
                .Where(i => !i.Separator).Select(i => i.Label)));
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_VAULT_DLG") is string vaultDlg
            && vaultDlg is "create" or "create-mode" or "unlock")
        {
            await Task.Delay(900);
            var d = new VaultDialog(vaultDlg != "unlock", cryptoMode: vaultDlg == "create-mode") { Owner = this };
            bool? ok = d.ShowDialog();
            DragLog($"vault dialog closed ok={ok}");
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_VAULT") == "1")
        {
            await Task.Delay(600);
            string vp = VaultService.VaultPath;
            string probe = Path.Combine(vp, "probe.txt");
            try
            {
                if (VaultService.Created)
                {
                    DragLog("vault test skipped: already exists");
                }
                else
                {
                    VaultService.Create("test1234");
                    VaultService.Unlock("test1234");
                    File.WriteAllText(probe, "vault-probe");
                    DragLog($"vault created unlocked={!VaultService.IsLocked} content={File.ReadAllText(probe)}");

                    VaultService.Lock();
                    bool blocked;
                    try { File.ReadAllText(probe); blocked = false; }
                    catch (UnauthorizedAccessException) { blocked = true; }
                    catch (IOException) { blocked = true; }
                    DragLog($"vault locked readBlocked={blocked}");

                    DragLog($"vault password wrongRejected={!VaultService.Verify("bad-pass")} rightAccepted={VaultService.Verify("test1234")}");

                    VaultService.Unlock("test1234");
                    DragLog("vault unlocked content=" + File.ReadAllText(probe));

                    File.Delete(probe);
                    File.Delete(VaultService.MetaPath);
                    Directory.Delete(vp, recursive: true);
                    DragLog("vault test cleaned");
                }
            }
            catch (Exception ex)
            {
                DragLog("vault test failed: " + ex);
                try { VaultService.Unlock(); } catch { }
            }
            UpdateVaultUi();
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_FLOCK") == "1")
        {
            await Task.Delay(400);
            string dir = Path.Combine(Path.GetTempPath(), "ff-flock-test");
            bool createdVault = false;
            try
            {
                if (VaultService.Created)
                {
                    DragLog("flock test skipped: vault already exists");
                }
                else
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, "inside.txt");
                    File.WriteAllText(probe, "flock-probe");

                    VaultService.Create("test1234");
                    createdVault = true;
                    VaultService.Unlock();

                    FolderLockService.LockFolder(dir, "f1234");
                    DragLog($"flock locked blocked={!CanRead(probe)}");

                    VaultService.WriteBookEntry(dir, "f1234", "测试上锁");
                    string book = Path.Combine(VaultService.VaultPath, VaultService.BookFileName);
                    string bookText = File.Exists(book) ? File.ReadAllText(book) : "";
                    DragLog($"flock book hasEntry={bookText.Contains(dir) && bookText.Contains("f1234")}");

                    DragLog($"flock password wrongRejected={!FolderLockService.Verify(dir, "bad")} rightAccepted={FolderLockService.Verify(dir, "f1234")}");
                    bool unlocked = FolderLockService.UnlockFolder(dir, "f1234");
                    DragLog($"flock unlock result={unlocked} readable={CanRead(probe)}");

                    FolderLockService.Relock(dir);
                    DragLog($"flock relocked blocked={!CanRead(probe)}");

                    DragLog($"flock sensitive rootGuard={FolderLockService.IsSensitive(Path.GetPathRoot(dir) ?? "C:\\")} normalGuard={FolderLockService.IsSensitive(dir)}");

                    FolderLockService.RemoveLock(dir);
                    DragLog($"flock removed readable={CanRead(probe)} registered={FolderLockService.IsLockedPath(dir)}");

                    // 仅隐藏模式：不改 ACL，仍可读；只切换隐藏属性
                    FolderLockService.LockFolder(dir, "f5678", "hide");
                    bool hideLocked = (File.GetAttributes(dir) & FileAttributes.Hidden) != 0;
                    DragLog($"flock hide locked hidden={hideLocked} readable={CanRead(probe)}");

                    bool hideUnlocked = FolderLockService.UnlockFolder(dir, "f5678");
                    bool hideAfterUnlock = (File.GetAttributes(dir) & FileAttributes.Hidden) != 0;
                    DragLog($"flock hide unlock result={hideUnlocked} hidden={hideAfterUnlock} readable={CanRead(probe)}");

                    FolderLockService.Relock(dir);
                    DragLog($"flock hide relocked hidden={(File.GetAttributes(dir) & FileAttributes.Hidden) != 0}");

                    FolderLockService.RemoveLock(dir);
                    DragLog($"flock hide removed hidden={(File.GetAttributes(dir) & FileAttributes.Hidden) != 0} registered={FolderLockService.IsLockedPath(dir)}");
                }
            }
            catch (Exception ex)
            {
                DragLog("flock test failed: " + ex);
                try { FolderLockService.RemoveLock(dir); } catch { }
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                if (createdVault)
                {
                    try
                    {
                        File.Delete(Path.Combine(VaultService.VaultPath, VaultService.BookFileName));
                        File.Delete(VaultService.MetaPath);
                        Directory.Delete(VaultService.VaultPath, true);
                        DragLog("flock test vault cleaned");
                    }
                    catch (Exception ex)
                    {
                        DragLog("flock cleanup failed: " + ex.Message);
                    }
                }
                UpdateVaultUi();
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_FLOCK_OPEN") is string flockOpen
            && flockOpen.Length > 0)
        {
            await Task.Delay(1200);
            var target = _view.FirstOrDefault(i => i.IsDir
                && i.Name.Contains(flockOpen, StringComparison.OrdinalIgnoreCase));
            if (target == null) DragLog($"flock open: '{flockOpen}' not found");
            else OpenItem(target);
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_FLOCK_NEW") is string flockNew
            && flockNew.Length > 0)
        {
            await Task.Delay(1200);
            var target = _view.FirstOrDefault(i => i.IsDir
                && i.Name.Contains(flockNew, StringComparison.OrdinalIgnoreCase));
            if (target == null) DragLog($"flock new: '{flockNew}' not found");
            else LockFolder(target);
        }

        // 稳定性：应用内高频操作（视图/双栏/预览/搜索/排序/文件夹树）
        if (Environment.GetEnvironmentVariable("FF_DEV_STRESS2") == "1")
        {
            await Task.Delay(800);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long mem0 = GC.GetTotalMemory(true);
            int handles0 = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
            string sortKey0 = _state.SortKey;
            bool sortDesc0 = _state.SortDesc;
            int fail = 0;

            try
            {
                string[] paths = { @"C:\Windows", @"C:\Windows\System32", @"C:\Users",
                                   @"C:\Program Files", _cwd };
                for (int round = 0; round < 2; round++)
                {
                    foreach (var p in paths)
                    {
                        if (!Directory.Exists(p)) continue;
                        await NavigateAsync(p, push: true);
                        await Task.Delay(50);
                    }
                }

                var modes = new (string Mode, double Tile)[]
                {
                    ("details", 0), ("list", 0), ("tiles", 0),
                    ("icons", 256), ("icons", 96), ("icons", 48), ("icons", 16),
                };
                for (int i = 0; i < 70; i++)
                {
                    var m = modes[i % modes.Length];
                    if (m.Mode == "icons") SetTileSize(m.Tile, save: false);
                    SetViewMode(m.Mode, save: false);
                    await Task.Delay(12);
                }

                for (int i = 0; i < 20; i++)
                {
                    SetPreviewVisible(i % 2 == 0, save: false);
                    await Task.Delay(12);
                }
                SetPreviewVisible(false, save: false);

                for (int i = 0; i < 16; i++)
                {
                    SetDualMode(i % 2 == 0);
                    await Task.Delay(40);
                }
                SetDualMode(false);

                for (int i = 0; i < 24; i++)
                {
                    _treeCollapsed = i % 2 == 0;
                    ApplyTreeState();
                    await Task.Delay(8);
                }
                _treeCollapsed = _state.TreeCollapsed;
                ApplyTreeState();

                for (int i = 0; i < 10; i++)
                {
                    SearchBox.Text = "win";
                    await Task.Delay(70);
                    SearchBox.Text = "";
                    await Task.Delay(30);
                }

                for (int i = 0; i < 8; i++)
                {
                    _state.SortKey = i % 2 == 0 ? "name" : "modified";
                    Rebuild();
                    await Task.Delay(25);
                }
                _state.SortKey = sortKey0;
                _state.SortDesc = sortDesc0;
            }
            catch (Exception ex)
            {
                fail++;
                DragLog("stress2 failed: " + ex);
            }

            sw.Stop();
            long mem1 = GC.GetTotalMemory(true);
            int handles1 = System.Diagnostics.Process.GetCurrentProcess().HandleCount;
            DragLog($"stress2 done fail={fail} elapsed={sw.ElapsedMilliseconds}ms " +
                    $"managed={mem0 / 1048576}->{mem1 / 1048576}MB handles={handles0}->{handles1}");

            SetViewMode("details", save: false);
            SetPreviewVisible(_state.ShowPreview, save: false);
            Rebuild();
        }

        // 稳定性：私密空间反复解锁/锁定
        if (Environment.GetEnvironmentVariable("FF_DEV_VAULT_LOOP") is string vaultLoop
            && int.TryParse(vaultLoop, out int vaultRuns) && vaultRuns > 0)
        {
            await Task.Delay(400);
            if (VaultService.Created)
            {
                DragLog("vault loop skipped: already exists");
            }
            else
            {
                string vp = VaultService.VaultPath;
                string probe = Path.Combine(vp, "loop.txt");
                int ok = 0, bad = 0;
                try
                {
                    VaultService.Create("test1234");
                    for (int i = 0; i < vaultRuns; i++)
                    {
                        VaultService.Unlock("test1234");
                        File.WriteAllText(probe, "x" + i);
                        VaultService.Lock();
                        bool blocked = !CanRead(probe);
                        VaultService.Unlock("test1234");
                        bool readable = CanRead(probe);
                        if (blocked && readable) ok++; else bad++;
                    }
                    DragLog($"vault loop ok={ok} bad={bad}");
                }
                catch (Exception ex)
                {
                    DragLog("vault loop failed: " + ex);
                }
                finally
                {
                    try
                    {
                        VaultService.Unlock();
                        File.Delete(probe);
                        File.Delete(VaultService.MetaPath);
                        Directory.Delete(vp, recursive: true);
                        DragLog("vault loop cleaned");
                    }
                    catch (Exception ex)
                    {
                        DragLog("vault loop cleanup failed: " + ex.Message);
                    }
                }
            }
        }

        // 稳定性：文件夹锁反复加锁/解锁/改模式
        if (Environment.GetEnvironmentVariable("FF_DEV_FLOCK_LOOP") is string flockLoop
            && int.TryParse(flockLoop, out int flockRuns) && flockRuns > 0)
        {
            await Task.Delay(400);
            if (VaultService.Created)
            {
                DragLog("flock loop skipped: vault already exists");
            }
            else
            {
                string dir = Path.Combine(Path.GetTempPath(), "ff-flock-loop");
                string probe = Path.Combine(dir, "probe.txt");
                bool createdVault = false;
                int ok = 0, bad = 0;
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(probe, "probe");

                    VaultService.Create("test1234");
                    createdVault = true;
                    VaultService.Unlock();

                    for (int i = 0; i < flockRuns; i++)
                    {
                        FolderLockService.LockFolder(dir, "f1234", "acl");
                        bool aclBlocked = !CanRead(probe);
                        FolderLockService.UnlockFolder(dir, "f1234");
                        bool aclReadable = CanRead(probe);

                        FolderLockService.LockFolder(dir, "f5678", "hide");
                        bool hidden = (File.GetAttributes(dir) & FileAttributes.Hidden) != 0;
                        FolderLockService.UnlockFolder(dir, "f5678");
                        bool unhidden = (File.GetAttributes(dir) & FileAttributes.Hidden) == 0;

                        FolderLockService.RemoveLock(dir);
                        if (aclBlocked && aclReadable && hidden && unhidden) ok++; else bad++;
                    }
                    DragLog($"flock loop ok={ok} bad={bad}");
                }
                catch (Exception ex)
                {
                    DragLog("flock loop failed: " + ex);
                }
                finally
                {
                    try
                    {
                        FolderLockService.RemoveLock(dir);
                        if (Directory.Exists(dir)) Directory.Delete(dir, true);
                        VaultService.Unlock();
                        File.Delete(VaultService.MetaPath);
                        if (createdVault) Directory.Delete(VaultService.VaultPath, true);
                        DragLog("flock loop cleaned");
                    }
                    catch (Exception ex)
                    {
                        DragLog("flock loop cleanup failed: " + ex.Message);
                    }
                }
            }
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_TREE") == "collapse")
        {
            await Task.Delay(1000);
            TreeToggle_Click(this, new RoutedEventArgs());
        }

        string? devGroup = Environment.GetEnvironmentVariable("FF_DEV_GROUP");
        if (!string.IsNullOrEmpty(devGroup))
        {
            _state.GroupBy = devGroup;
            Rebuild();
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_VIEWMENU") == "1")
        {
            var vm = BuildViewMenu();
            vm.PlacementTarget = ViewBtn;
            vm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            vm.IsOpen = true;
        }

        if (Environment.GetEnvironmentVariable("FF_DEV_COLMENU") == "1")
        {
            var cm3 = BuildColumnMenu();
            cm3.PlacementTarget = FileList;
            cm3.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
            cm3.HorizontalOffset = 300;
            cm3.VerticalOffset = 30;
            cm3.IsOpen = true;
        }

        string? devItemMenu = Environment.GetEnvironmentVariable("FF_DEV_ITEMMENU");
        if (!string.IsNullOrEmpty(devItemMenu) && _view.Count > 0)
        {
            var target = _view.FirstOrDefault(i =>
                i.Name.Contains(devItemMenu, StringComparison.OrdinalIgnoreCase)) ?? _view[0];
            _selected.Clear();
            _selected.Add(target.FullPath);
            RestoreSelection();

            var cm2 = BuildItemMenu(target);
            cm2.PlacementTarget = ActiveList;
            cm2.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
            cm2.HorizontalOffset = 120;
            cm2.VerticalOffset = 70;
            cm2.IsOpen = true;
        }

        string? devMenu = Environment.GetEnvironmentVariable("FF_DEV_SIDEMENU");
        if (!string.IsNullOrEmpty(devMenu))
        {
            await Task.Delay(1000);   // 等侧栏异步加载完成
            var btn = FindVisualChildren<Button>(DriveList)
                .Concat(FindVisualChildren<Button>(QuickList))
                .FirstOrDefault(b => string.Equals(b.CommandParameter as string, devMenu, StringComparison.OrdinalIgnoreCase));
            if (btn != null)
            {
                bool fav = _state.Favorites.Any(f =>
                    string.Equals(f.Path.TrimEnd('\\'), devMenu.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                var cm = BuildSidebarMenu(devMenu, fav);
                cm.PlacementTarget = btn;
                cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
                cm.IsOpen = true;
            }
        }

        string? devProps = Environment.GetEnvironmentVariable("FF_DEV_PROPS");
        if (!string.IsNullOrEmpty(devProps))
        {
            var targets = _view.Where(i => i.Name.Contains(devProps, StringComparison.OrdinalIgnoreCase)).ToList();
            if (devProps.Contains('+')) targets = _view.Take(3).ToList();
            if (targets.Count > 0)
            {
                _selected.Clear();
                foreach (var t in targets) _selected.Add(t.FullPath);
                RestoreSelection();
                ShowProperties();
            }
        }
#endif
    }

    /// <summary>只刷新驱动器列表（映射 / 断开网络驱动器后调用）。</summary>
    private async Task RefreshDrivesAsync()
    {
        try
        {
            var drives = await Task.Run(() => FileSystemService.Drives());
            _drives = drives;
            DriveList.ItemsSource = drives;
            RefreshCrumbs();
            BuildTree();
        }
        catch { }
    }

    private async Task LoadSidebarAsync()
    {
        List<QuickVm> quick;
        List<DriveVm> drives;
        try
        {
            (quick, drives) = await Task.Run(() =>
                (FileSystemService.QuickAccess(), FileSystemService.Drives()));
        }
        catch
        {
            return;
        }

        foreach (var q in quick)
        {
            q.Icon = (Geometry)FindResource(q.Kind == "home" ? "Ico.Home"
                : q.Name == "下载" ? "Ico.Download" : "Ico.Folder");
        }

        _drives = drives;
        QuickList.ItemsSource = quick;
        DriveList.ItemsSource = drives;
        FavList.ItemsSource = _state.Favorites;
        FavEmpty.Visibility = _state.Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshNetworkLocations();
        ApplySidebarVisibility();

        RefreshSidebarActive();
        RefreshCrumbs();   // 盘符卷标要等驱动器列表就绪后才知道

        BuildTree();       // 目录树依赖驱动器列表
        RevealInTree(_cwd);
    }

    /// <summary>传输进行中 / 正作为系统外壳时，关闭主窗口前先确认。</summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        App.FolderLog("main closing begin");
        // 更新安装前的退出由用户确认过，不再被传输/外壳确认拦下
        if (ExitForUpdate) return;

        // 托盘常驻：普通关闭 = 隐藏到托盘，进程继续接收「打开目录」（秒开）。
        // 作为系统外壳运行时保持原确认逻辑（关闭意味着桌面消失）。
        if (_state.CloseToTray && !_realExit && !ShellReplacementService.IsFileFlowShell())
        {
            e.Cancel = true;
            _preTrayState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            Hide();
            App.FolderLog("main hidden to tray");
            ShowToast("已最小化到托盘：点托盘图标恢复，托盘右键可退出");
            return;
        }

        if (ShellReplacementService.IsFileFlowShell())
        {
            bool exitShell = ConfirmWindow.Ask(this,
                "正在作为系统外壳运行",
                "关闭后桌面将没有任务栏和开始菜单，可稍后用任务管理器运行 explorer.exe 恢复。确定关闭吗？",
                "", "退出");
            if (!exitShell) { e.Cancel = true; return; }
        }

        if (TransferCenter.IsRunning)
        {
            bool exit = ConfirmWindow.Ask(this,
                "正在传输文件",
                "退出会取消当前传输，已完成的文件会保留，正在写入的文件会被清理。确定退出吗？",
                "", "退出");
            if (!exit)
            {
                _realExit = false;   // 用户取消退出 → 回到托盘常驻
                e.Cancel = true;
                return;
            }
        }

        // 确认退出后立即让出「打开文件夹」接收权和单实例锁：
        // 后续清理（私密空间临时文件、AList 等）期间，新请求由新进程直接接管。
        App.StopOpenPathServer();

        // 同时让出剪贴板所有权：owner 是死窗口会卡住全系统右键菜单（RPC 超时）
        try
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            Native.ClearClipboardIfOwner(helper.Handle);
        }
        catch { }

        App.FolderLog("main closing confirmed");
    }

    /// <summary>托盘「显示」：从托盘恢复主窗口。</summary>
    internal void ShowFromTray()
    {
        if (!IsVisible) Show();
        WindowState = _preTrayState;
        Activate();
    }

    /// <summary>托盘「退出」：走完整的退出路径（含传输确认与清理）。</summary>
    internal void ExitForReal()
    {
        _realExit = true;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var closeSw = System.Diagnostics.Stopwatch.StartNew();
        App.FolderLog("closed begin");
        TrayIcon.Remove();
        ExplorerWatchService.Stop();   // 停止资源管理器窗口监听
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        SaveColumnWidths();
        DialogTakeover.Stop();   // 退出时把被隐藏的对话框恢复
        App.FolderLog($"closed takeover {closeSw.ElapsedMilliseconds}ms");

        // 退出时自动锁定私密空间与已解锁的文件夹锁
        if (!VaultService.IsLocked)
        {
            try { VaultService.Lock(); } catch { /* 退出阶段尽力而为 */ }
        }
        App.FolderLog($"closed lock {closeSw.ElapsedMilliseconds}ms");
        VaultService.CleanupOnExit();   // 清空深度加密模式解密出的临时文件
        App.FolderLog($"closed vault {closeSw.ElapsedMilliseconds}ms");
        WebDavService.CleanupTemp();    // 清空 WebDAV 下载的临时文件
        App.FolderLog($"closed webdav {closeSw.ElapsedMilliseconds}ms");
        AListService.StopManaged();     // 停止内置 AList 子进程
        App.FolderLog($"closed alist {closeSw.ElapsedMilliseconds}ms");
        TransferCenter.Shutdown();      // 关闭传输进度窗（不阻塞退出）
        try { FolderLockService.RelockUnlocked(); } catch { }
        App.FolderLog($"closed relock {closeSw.ElapsedMilliseconds}ms");
        string home = DefaultFolder();

        // 窗口未完成初始化（标签尚未建立）时不要清空用户的标签页历史
        if (_tabs.Count > 0)
        {
            _state.Tabs = _tabs.Select(t => VaultService.IsInside(t.Cwd) ? home : t.Cwd)
                .Where(p => p.Length > 0).ToList();
            _state.ActiveTab = _tabIndex;
        }
        ClosePdf();
        StopMedia();
        _metaCts?.Cancel();
        _state.WindowWidth = RestoreBounds.Width > 0 ? RestoreBounds.Width : Width;
        _state.WindowHeight = RestoreBounds.Height > 0 ? RestoreBounds.Height : Height;
        _state.WindowMaximized = WindowState == WindowState.Maximized;
        if (_cwd.Length > 0) _state.LastPath = VaultService.IsInside(_cwd) ? home : _cwd;
        StateStore.Save(_state);
        App.FolderLog($"closed done {closeSw.ElapsedMilliseconds}ms");
    }

    // ============================================================ 全屏
    private bool _fullScreen;
    private WindowState _preFullState = WindowState.Normal;
    private WindowStyle _preFullStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _preFullResize = ResizeMode.CanResize;

    /// <summary>F11 进入/退出全屏（无边框最大化），Esc 也可退出。</summary>
    // ============================================================ 自定义标题栏

    private void CaptionMin_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void CaptionMax_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CaptionClose_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>最大化/还原切换按钮的图标与提示。</summary>
    private void UpdateCaptionGlyphs()
    {
        if (MaxGlyph == null || RestoreGlyph == null) return;

        bool max = WindowState == WindowState.Maximized;
        MaxGlyph.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = max ? Visibility.Visible : Visibility.Collapsed;
        if (CaptionMaxBtn != null) CaptionMaxBtn.ToolTip = max ? "还原" : "最大化";
    }

    private void ToggleFullScreen()
    {
        if (!_fullScreen)
        {
            _preFullState = WindowState;
            _preFullStyle = WindowStyle;
            _preFullResize = ResizeMode;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;    // 先还原，避免 None 下无法覆盖任务栏
            WindowState = WindowState.Maximized;
            CaptionBar.Visibility = Visibility.Collapsed;
            CaptionRow.Height = new GridLength(0);
            _fullScreen = true;
            ShowToast("已进入全屏（F11 或 Esc 退出）");
        }
        else
        {
            _fullScreen = false;
            WindowStyle = _preFullStyle;
            ResizeMode = _preFullResize;
            WindowState = _preFullState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
            CaptionBar.Visibility = Visibility.Visible;
            CaptionRow.Height = new GridLength(42);
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && _themeMode == "system")
            _ = Dispatcher.BeginInvoke(() => ApplyTheme("system", save: false));
    }

    // ============================================================ 主题
    private void ApplyTheme(string mode, bool save = true)
    {
        _themeMode = mode;
        string resolved = mode == "system" ? (App.SystemUsesDark() ? "dark" : "light") : mode;
        App.ApplyThemeResources(resolved);

        Native.UseDarkTitleBar(this, resolved == "dark");
        TitleSearchHint.Visibility = string.IsNullOrEmpty(TitleSearchBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;

        UpdateTitleThemeButton();

        // 标签页、双栏右面板的控件是代码创建、按创建时的主题取色（XAML 里的 DynamicResource 才会自动更新），
        // 切换主题后必须重建/重刷一次，否则文件标签栏会停留在旧主题的深色底。
        UpdateTabStrip();
        UpdatePaneFocusVisuals();
        RefreshRightPaneTheme();

        if (save)
        {
            _state.Theme = mode;
            StateStore.Save(_state);
        }
    }

    /// <summary>标题栏主题按钮：浅色 → 深色 → 跟随系统 循环。</summary>
    private void TitleTheme_Click(object sender, RoutedEventArgs e)
    {
        string next = _themeMode switch
        {
            "light" => "dark",
            "dark" => "system",
            _ => "light",
        };
        ApplyTheme(next);
    }

    private void UpdateTitleThemeButton()
    {
        if (TitleThemeBtn == null || TitleThemeIcon == null) return;

        string key = _themeMode == "light" ? "Ico.Sun"
            : _themeMode == "dark" ? "Ico.Moon" : "Ico.Monitor";
        TitleThemeIcon.Data = (Geometry)FindResource(key);

        string name = _themeMode switch
        {
            "light" => "浅色",
            "dark" => "深色",
            _ => "跟随系统",
        };
        TitleThemeBtn.ToolTip = $"主题：{name}（点击切换）";
    }

    /// <summary>按用户设置显示/隐藏标题栏里的搜索、主题、设置按钮。</summary>
    private void ApplyTitleBarVisibility()
    {
        if (TitleSearchHost == null) return;

        TitleSearchHost.Visibility = _state.TitleBarSearch ? Visibility.Visible : Visibility.Collapsed;
        TitleThemeBtn.Visibility = _state.TitleBarTheme ? Visibility.Visible : Visibility.Collapsed;
        TitleSettingsBtn.Visibility = _state.TitleBarSettings ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        Views.SettingsWindow.Show(this, _state, ApplySettingsFromState, m => ApplyTheme(m));
    }

    /// <summary>设置窗口保存后，把最新配置立即应用到界面。</summary>
    internal void ApplySettingsFromState()
    {
        ApplyTheme(_state.Theme, save: false);
        ApplyFontFamily();
        SetViewMode(_state.View, save: false);
        SetTileSize(_state.IconTile, save: false);
        SetPreviewVisible(_state.ShowPreview, save: false);
        ApplyTitleBarVisibility();
        ReloadPlugins();
        SyncTakeover();
        UpdateScopeSegments();
        ApplyColumnState();
        RefreshNetworkLocations();
        ApplySidebarVisibility();
        _ = NavigateAsync(_cwd, push: false);   // 应用隐藏文件 / 排序 / 分组
    }

    /// <summary>刷新侧栏「云盘 / NAS」自定义位置列表（设置窗口保存 / 内置 AList 状态变化时调用）。</summary>
    internal void RefreshNetworkLocationsFromSettings() => RefreshNetworkLocations();

    private void RefreshNetworkLocations()
    {
        NetList.ItemsSource = null;
        NetList.ItemsSource = _state.NetworkLocations;
        NetEmpty.Visibility = _state.NetworkLocations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSidebarActive();
    }

    /// <summary>应用自定义界面字体（空 = 回到 XAML 默认）。</summary>
    internal void ApplyFontFamily()
    {
        if (!string.IsNullOrWhiteSpace(_state.FontFamily))
            FontFamily = new System.Windows.Media.FontFamily(_state.FontFamily);
        else
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
    }

    // ============================================================ 视图切换
    /// <summary>图标档位：小 / 中 / 大 / 超大，与资源管理器一致。</summary>
    private static readonly double[] IconTiers = { 16, 48, 96, 256 };

    private void ViewBtn_Click(object sender, RoutedEventArgs e) => CycleView();

    /// <summary>
    /// 左侧按钮依次循环：超大 → 大 → 中 → 小 → 平铺 → 列表 → 详细信息 → 回到超大。
    /// 顺序与视图菜单保持一致。
    /// </summary>
    private void CycleView()
    {
        var order = new (string Mode, double Tile)[]
        {
            ("icons", 256), ("icons", 96), ("icons", 48), ("icons", 16), ("tiles", 0), ("list", 0), ("details", 0),
        };

        int cur = -1;
        for (int i = 0; i < order.Length; i++)
        {
            var (mode, tile) = order[i];
            if (mode != _viewMode) continue;
            if (mode == "icons" && Math.Abs(tile - _tileSize) >= 1) continue;
            cur = i;
            break;
        }

        var (nextMode, nextTile) = order[(cur + 1) % order.Length];

        if (nextMode == "icons")
        {
            // 已在图标视图时只调尺寸（SetTileSize 内部负责重排），避免重复 Rebuild
            SetTileSize(nextTile);
            if (_viewMode != "icons")
            {
                SetViewMode("icons");
            }
            else
            {
                _state.View = "icons";
                StateStore.Save(_state);
            }
        }
        else
        {
            SetViewMode(nextMode);
        }
    }

    /// <summary>视图按钮的图标随当前档位变化，和资源管理器的视图按钮一致。</summary>
    private string ViewGlyph()
    {
        if (_viewMode == "details") return "Ico.List";
        if (_viewMode == "list") return "Ico.ViewList";
        if (_viewMode == "tiles") return "Ico.ViewTiles";
        if (_tileSize <= 20) return "Ico.ViewS";
        if (_tileSize <= 60) return "Ico.ViewM";
        if (_tileSize <= 120) return "Ico.ViewL";
        return "Ico.ViewXL";
    }

    private void SetViewMode(string mode, bool save = true)
    {
        if (mode is not ("details" or "list" or "icons" or "tiles")) mode = "details";
        _viewMode = mode;

        bool details = mode == "details";
        FileList.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        IconList.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
        if (_rightFileList != null) _rightFileList.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        if (_rightIconList != null) _rightIconList.Visibility = details ? Visibility.Collapsed : Visibility.Visible;

        if (!details)
        {
            ApplyIconVisual(IconList, mode);
            if (_rightIconList != null) ApplyIconVisual(_rightIconList, mode);
        }

        ViewIcon.Data = (Geometry)FindResource(ViewGlyph());
        ViewBtn.ToolTip = "切换视图：超大 → 大 → 中 → 小 → 平铺 → 列表 → 详细信息（Ctrl+1 详细信息/图标）";


        Rebuild();
        if (details) UpdateNameColumn();

        if (save)
        {
            _state.View = mode;
            RememberFolderView();
            StateStore.Save(_state);
        }
    }

    private void ApplyIconVisual(ListBox box, string mode)
    {
        // 小图标（16px）用「图标在左、名称在右」的多列网格；平铺固定 48px + 两行文字；其余档位用卡片网格
        bool compact = mode == "list";
        bool tiles = mode == "tiles";
        bool smallIcons = mode == "icons" && _tileSize <= 20;

        string panel = compact ? "PanelCompact" : tiles ? "PanelTilesView"
            : smallIcons ? "PanelSmallIcons" : "PanelTiles";
        string cell = compact ? "CompactCell" : tiles ? "TilesCell"
            : smallIcons ? "SmallIconCell" : "TileCell";
        string row = compact || smallIcons ? "CompactRow" : tiles ? "TilesRow" : "IconCard";

        box.ItemsPanel = (ItemsPanelTemplate)FindResource(panel);
        box.ItemTemplate = (DataTemplate)FindResource(cell);
        box.ItemContainerStyle = (Style)FindResource(row);
        box.Margin = compact
            ? new Thickness(6, 2, 4, 0)
            : tiles ? new Thickness(8, 4, 4, 0)
            : smallIcons ? new Thickness(8, 4, 4, 0) : new Thickness(10, 6, 4, 0);
    }

    private void ApplyItemsSource()
    {
        BindPane(FileList, IconList, ActiveTab.Left, EmptyState, EmptyText);
        if (_rightFileList != null && _rightIconList != null)
            BindPane(_rightFileList, _rightIconList, ActiveTab.Right, _rightEmpty!, _rightEmptyText!);
    }

    private void BindPane(ListBox fileList, ListBox iconList, PaneState pane, UIElement empty, TextBlock emptyText)
    {
        var src = pane.Grouped ?? (System.Collections.IEnumerable)pane.View;

        if (_iconView)
        {
            fileList.ItemsSource = null;
            iconList.ItemsSource = src;
        }
        else
        {
            iconList.ItemsSource = null;
            fileList.ItemsSource = src;
        }

        int boundCount = src is System.Collections.ICollection c ? c.Count : pane.View.Count;
        bool isEmpty = boundCount == 0;
        empty.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (isEmpty) emptyText.Text = EmptyMessage(pane);
    }

    private string EmptyMessage(PaneState pane)
    {
        if (!string.IsNullOrWhiteSpace(pane.Filter))
            return $"没有名称包含“{pane.Filter}”的项目";
        if (pane.DeepResults != null) return "没有匹配的搜索结果";
        if (HasSearchFilter) return "没有符合筛选条件的项目";
        return "这个文件夹是空的";
    }

    // ============================================================ 图标缩放
    private void CycleIconSize(int dir)
    {
        int i = Array.IndexOf(IconTiers, _tileSize);
        if (i < 0)
        {
            i = 0;
            double best = double.MaxValue;
            for (int k = 0; k < IconTiers.Length; k++)
            {
                double d = Math.Abs(IconTiers[k] - _tileSize);
                if (d < best) { best = d; i = k; }
            }
        }

        i = Math.Clamp(i + dir, 0, IconTiers.Length - 1);
        SetTileSize(IconTiers[i]);
    }

    private void SetTileSize(double w, bool save = true)
    {
        w = AppState.NormalizeIconTile(w);
        _tileSize = w;

        double thumb, tileW, tileH, font;
        int request;
        switch (w)
        {
            case 16:
                thumb = 16; tileW = 220; tileH = 26; font = 12.5; request = 16;
                break;
            case 48:
                thumb = 48; tileW = 86; tileH = 104; font = 11.5; request = 48;
                break;
            case 96:
                thumb = 96; tileW = 120; tileH = 148; font = 12; request = 96;
                break;
            default:
                thumb = 256; tileW = 276; tileH = 316; font = 12.5; request = 256;
                break;
        }

        Resources["TileWidth"] = tileW;
        Resources["TileHeight"] = tileH;
        Resources["TileThumb"] = thumb;
        Resources["TileThumbBox"] = thumb + 8;
        Resources["TileRequest"] = request;
        Resources["TileFont"] = font;

        // 16px 与其它档位使用不同模板，切换后要重套一次
        if (_viewMode == "icons")
        {
            ApplyIconVisual(IconList, _viewMode);
            if (_rightIconList != null) ApplyIconVisual(_rightIconList, _viewMode);
            Rebuild();
            ViewIcon.Data = (Geometry)FindResource(ViewGlyph());
        }

        if (save)
        {
            _state.IconTile = w;
            RememberFolderView();
            StateStore.Save(_state);
        }
    }

    // ============================================================ 预览面板
    private void PreviewBtn_Click(object sender, RoutedEventArgs e)
        => SetPreviewVisible(PreviewHost.Visibility != Visibility.Visible);

    private void SetPreviewVisible(bool show, bool save = true)
    {
        PreviewHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        // XAML 里的 MinWidth=240 会让「宽度设成 0」仍然占 240px（双栏/关闭预览时右侧留白），
        // 所以隐藏时必须一并把 MinWidth 归零。
        PreviewCol.MinWidth = show ? 240 : 0;
        PreviewCol.Width = show
            ? new GridLength(Math.Max(240, _state.PreviewWidth))
            : new GridLength(0);
        PreviewIcon.Opacity = show ? 1 : 0.6;

        if (save)
        {
            _state.ShowPreview = show;
            StateStore.Save(_state);
        }

        UpdatePreview();
    }

    private void PreviewSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (PreviewCol.ActualWidth < 240) return;
        _state.PreviewWidth = PreviewCol.ActualWidth;
        StateStore.Save(_state);
    }

    private void UpdatePreview()
    {
        if (PreviewHost.Visibility != Visibility.Visible) return;

        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        ClosePdf();
        _previewItem = null;

        PreviewImage.Source = null;
        PreviewImageScroll.Visibility = Visibility.Collapsed;
        PreviewTextHost.Visibility = Visibility.Collapsed;
        MediaHost.Visibility = Visibility.Collapsed;
        StopMedia();
        PreviewText.Text = "";
        PreviewCaption.Text = "";
        PreviewCaption.Visibility = Visibility.Collapsed;
        PreviewGeneric.Visibility = Visibility.Visible;
        PreviewThumb.Visibility = Visibility.Collapsed;
        PreviewThumb.Source = null;
        PreviewGenericIcon.Visibility = Visibility.Collapsed;
        PreviewNote.Visibility = Visibility.Visible;
        PreviewMeta.Children.Clear();
        _metaSizeValue = null;

        var sel = SelectedItemsList();

        if (sel.Count == 0)
        {
            PreviewTitle.Text = "预览";
            PreviewNote.Text = "选中一个文件即可预览内容";
            return;
        }

        if (sel.Count > 1)
        {
            PreviewTitle.Text = $"已选择 {sel.Count} 项";
            PreviewNote.Text = "多选时不显示预览";
            return;
        }

        var item = sel[0];
        _previewItem = item;
        PreviewTitle.Text = item.Name;
        PreviewNote.Visibility = Visibility.Collapsed;

        AddMeta("类型", item.TypeText);
        _metaSizeValue = AddMeta("大小", item.IsDir ? "统计中…" : $"{item.SizeText}  ·  {item.Size:N0} 字节");
        AddMeta("修改时间", Format.FullDate(item.Modified));
        AddMeta("位置", Path.GetDirectoryName(item.FullPath) ?? item.FullPath);

        if (item.IsDir)
        {
            PreviewGenericIcon.Data = (Geometry)FindResource("Ico.Folder");
            PreviewGenericIcon.Visibility = Visibility.Visible;
            PreviewNote.Visibility = Visibility.Visible;
            PreviewNote.Text = "正在统计文件夹…";
            _ = LoadFolderInfoAsync(item, cts);
            return;
        }

        string ext = item.Ext;

        if (ext == "pdf")
        {
            _ = LoadPdfAsync(item, cts);
            return;
        }

        if (IsImageExt(ext) && item.Size is > 0 and < 120L * 1024 * 1024)
        {
            _ = LoadImageAsync(item, cts);
            return;
        }

        if (IsMediaExt(ext) && item.Size > 0)
        {
            _ = LoadMediaAsync(item, cts);
            return;
        }

        if (DocumentText.CanExtract(ext))
        {
            _ = LoadDocumentTextAsync(item, cts);
            return;
        }

        if (IsTextExt(ext) && item.Size is > 0 and < 4L * 1024 * 1024)
        {
            _ = LoadTextAsync(item, cts);
            return;
        }

        _ = LoadThumbnailAsync(item, cts);

        UpdateDetails();
    }

    // ============================================================ 音视频预览播放
    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "ts",
        "mp3", "flac", "wav", "aac", "ogg", "m4a", "wma", "ape", "opus",
    };

    private static bool IsMediaExt(string ext) => MediaExts.Contains(ext);

    private async Task LoadMediaAsync(FileItem item, CancellationTokenSource cts)
    {
        MediaHost.Visibility = Visibility.Visible;
        PreviewGeneric.Visibility = Visibility.Collapsed;
        PreviewNote.Visibility = Visibility.Collapsed;
        MediaPlayGlyph.Text = "▶";
        MediaTimeText.Text = "0:00 / 0:00";
        MediaPosition.Value = 0;
        MediaPosition.Maximum = 1;

        string rp;
        try
        {
            rp = await Task.Run(() => RealPath(item), cts.Token);
        }
        catch
        {
            return;
        }
        if (cts.IsCancellationRequested) return;

        try
        {
            PreviewMedia.Source = new Uri(rp);
            PreviewMedia.Volume = 0.8;
            PreviewMedia.Play();
            _mediaPlaying = true;
            MediaPlayGlyph.Text = "⏸";
            _mediaTimer.Start();
        }
        catch
        {
            MediaFailedNote();
        }

        UpdateDetails();
    }

    private void PreviewMedia_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (PreviewMedia.NaturalDuration.HasTimeSpan)
        {
            double secs = PreviewMedia.NaturalDuration.TimeSpan.TotalSeconds;
            MediaPosition.Maximum = Math.Max(1, secs);
            MediaTimeText.Text = $"0:00 / {FormatClock(PreviewMedia.NaturalDuration.TimeSpan)}";
        }
        MediaHost.Visibility = Visibility.Visible;
        PreviewGeneric.Visibility = Visibility.Collapsed;
    }

    private void PreviewMedia_MediaEnded(object sender, RoutedEventArgs e)
    {
        _mediaPlaying = false;
        MediaPlayGlyph.Text = "▶";
        MediaPosition.Value = 0;
        _mediaTimer.Stop();
    }

    private void PreviewMedia_MediaFailed(object sender, ExceptionRoutedEventArgs e) => MediaFailedNote();

    private void MediaFailedNote()
    {
        _mediaPlaying = false;
        _mediaTimer.Stop();
        PreviewMedia.Source = null;
        MediaHost.Visibility = Visibility.Collapsed;
        PreviewGeneric.Visibility = Visibility.Visible;
        PreviewGenericIcon.Data = (Geometry)FindResource("Ico.Page");
        PreviewGenericIcon.Visibility = Visibility.Visible;
        PreviewNote.Visibility = Visibility.Visible;
        PreviewNote.Text = "无法播放：格式不支持或系统缺少解码器";
    }

    private void MediaPlay_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewMedia.Source == null) return;
        if (_mediaPlaying)
        {
            PreviewMedia.Pause();
            _mediaPlaying = false;
            MediaPlayGlyph.Text = "▶";
            _mediaTimer.Stop();
        }
        else
        {
            PreviewMedia.Play();
            _mediaPlaying = true;
            MediaPlayGlyph.Text = "⏸";
            _mediaTimer.Start();
        }
    }

    private void MediaPosition_DragStart(object sender, MouseButtonEventArgs e) => _mediaDragging = true;

    private void MediaVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PreviewMedia != null) PreviewMedia.Volume = e.NewValue;
    }

    private void MediaPosition_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _mediaDragging = false;
        if (PreviewMedia.Source != null && MediaPosition.Maximum > 0)
            PreviewMedia.Position = TimeSpan.FromSeconds(MediaPosition.Value);
    }

    private void UpdateMediaPosition()
    {
        if (_mediaDragging) return;
        var dur = PreviewMedia.NaturalDuration.HasTimeSpan
            ? PreviewMedia.NaturalDuration.TimeSpan
            : TimeSpan.Zero;
        if (dur.TotalSeconds > 0.5) MediaPosition.Maximum = dur.TotalSeconds;
        if (!_mediaDragging && dur.TotalSeconds > 0)
            MediaPosition.Value = Math.Min(PreviewMedia.Position.TotalSeconds, MediaPosition.Maximum);
        MediaTimeText.Text = $"{FormatClock(PreviewMedia.Position)} / {FormatClock(dur)}";
    }

    private static string FormatClock(TimeSpan ts)
        => ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";

    private void StopMedia()
    {
        _mediaTimer.Stop();
        _mediaPlaying = false;
        try
        {
            PreviewMedia.Stop();
            PreviewMedia.Close();
            PreviewMedia.Source = null;
        }
        catch
        {
            /* 释放失败不影响界面 */
        }
    }

    // ============================================================ 详细信息
    private bool _detailsMode;

    private void PreviewTab_Click(object sender, RoutedEventArgs e) => SetDetailsMode(false);

    private void DetailTab_Click(object sender, RoutedEventArgs e) => SetDetailsMode(true);

    private void SetDetailsMode(bool details)
    {
        _detailsMode = details;
        PreviewDetailsHost.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        PreviewTabBtn.Foreground = (Brush)FindResource(details ? "TextDimBrush" : "AccentBrush");
        DetailTabBtn.Foreground = (Brush)FindResource(details ? "AccentBrush" : "TextDimBrush");
        UpdateDetails();
    }

    private async void UpdateDetails()
    {
        if (!_detailsMode || PreviewHost.Visibility != Visibility.Visible) return;

        PreviewDetailsPanel.Children.Clear();

        var sel = SelectedItemsList();
        if (sel.Count == 0) return;
        var item = sel[0];

        AddDetailRow("名称", item.Name);
        AddDetailRow("类型", item.TypeText);
        AddDetailRow("大小", item.IsDir ? "—" : item.SizeText);
        AddDetailRow("修改时间", Format.FullDate(item.Modified));
        AddDetailRow("位置", item.ParentText.Length > 0 ? item.ParentText : item.FullPath);

        if (item.IsDir)
        {
            var (count, size) = await Task.Run(() =>
            {
                long total = FileSystemService.FolderSize(item.FullPath, 1500, out int files);
                return (files, total);
            });
            AddDetailRow("包含", $"{count} 个文件");
            AddDetailRow("总大小", Format.Size(size));
            return;
        }

        var props = await ShellProps.ReadAsync(item.FullPath);
        if (_detailsMode && SelectedItemsList().FirstOrDefault()?.FullPath == item.FullPath)
        {
            foreach (var (label, value) in props)
            {
                if (label is "类型" or "大小" or "修改时间") continue;
                AddDetailRow(label, value);
            }
        }
    }

    private void AddDetailRow(string label, string value)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var l = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("TextFaintBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var v = new TextBlock
        {
            Text = value,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(v, 1);

        grid.Children.Add(l);
        grid.Children.Add(v);

        PreviewDetailsPanel.Children.Add(new Border
        {
            Padding = new Thickness(0, 5, 0, 5),
            BorderBrush = (Brush)FindResource("LineSoftBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid,
        });
    }

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    { "jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff", "ico" };

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "log", "json", "xml", "yml", "yaml", "ini", "cfg", "conf",
        "csv", "tsv", "html", "htm", "css", "scss", "js", "ts", "jsx", "tsx", "py", "java",
        "c", "cpp", "h", "hpp", "cs", "go", "rs", "rb", "php", "sh", "bat", "ps1", "sql",
        "vue", "lua", "kt", "swift", "gradle", "properties",
    };

    private static bool IsImageExt(string ext) => ImageExts.Contains(ext);
    private static bool IsTextExt(string ext) => TextExts.Contains(ext);

    private async Task LoadImageAsync(FileItem item, CancellationTokenSource cts)
    {
        try
        {
            string rp = RealPath(item);
            var (bmp, w, h) = await Task.Run(() =>
            {
                // 先读原始像素尺寸（延迟创建，开销极小）
                int ow = 0, oh = 0;
                try
                {
                    using var fs = new FileStream(rp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var decoder = BitmapDecoder.Create(fs,
                        BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreImageCache,
                        BitmapCacheOption.None);
                    var frame = decoder.Frames[0];
                    ow = frame.PixelWidth;
                    oh = frame.PixelHeight;
                }
                catch { /* 读不到就用解码尺寸 */ }

                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bi.UriSource = new Uri(rp);
                bi.DecodePixelWidth = 900;
                bi.EndInit();
                bi.Freeze();

                return (bi, ow > 0 ? ow : bi.PixelWidth, oh > 0 ? oh : bi.PixelHeight);
            }, cts.Token);

            if (cts.IsCancellationRequested || _previewCts != cts) return;

            PreviewImage.Source = bmp;
            PreviewImageScroll.Visibility = Visibility.Visible;
            PreviewGeneric.Visibility = Visibility.Collapsed;

            _metaSizeValue?.SetValue(TextBlock.TextProperty, $"{w} × {h}  ·  {item.SizeText}");
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (cts.IsCancellationRequested || _previewCts != cts) return;
            await LoadThumbnailAsync(item, cts);
        }
    }

    private async Task LoadTextAsync(FileItem item, CancellationTokenSource cts)
    {
        try
        {
            string rp = RealPath(item);
            var text = await Task.Run(() =>
            {
                using var fs = new FileStream(rp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int len = (int)Math.Min(fs.Length, 160 * 1024);
                var buf = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = fs.Read(buf, read, len - read);
                    if (n <= 0) break;
                    read += n;
                }

                // 带 BOM 的文本（UTF-16/UTF-8）合法地含 0 字节，不要误判为二进制
                bool hasBom =
                    (read >= 2 && ((buf[0] == 0xFF && buf[1] == 0xFE) || (buf[0] == 0xFE && buf[1] == 0xFF)))
                    || (read >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF);

                if (!hasBom)
                {
                    int probe = Math.Min(read, 4096);
                    int zeros = 0;
                    for (int i = 0; i < probe; i++) if (buf[i] == 0) zeros++;
                    if (probe > 0 && zeros > probe / 50) return null;
                }

                string decoded = Native.DecodeText(buf, read);
                var lines = decoded.Replace("\r\n", "\n").Split('\n');
                if (lines.Length > 3000) decoded = string.Join('\n', lines.Take(3000)) + "\n…";
                return decoded;
            }, cts.Token);

            if (cts.IsCancellationRequested || _previewCts != cts) return;

            if (text == null)
            {
                await LoadThumbnailAsync(item, cts);
                return;
            }

            PreviewText.Text = text;
            PreviewCaption.Text = "";
            PreviewCaption.Visibility = Visibility.Collapsed;
            PreviewTextHost.Visibility = Visibility.Visible;
            PreviewGeneric.Visibility = Visibility.Collapsed;

            long lines = text.Count(c => c == '\n') + 1;
            _metaSizeValue?.SetValue(TextBlock.TextProperty, $"{item.SizeText}  ·  约 {lines:N0} 行");
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!cts.IsCancellationRequested && _previewCts == cts)
                await LoadThumbnailAsync(item, cts);
        }
    }

    // ============================================================ PDF 预览
    private void ClosePdf()
    {
        _pdf?.Dispose();
        _pdf = null;
        _pdfPage = 0;
        PdfBar.Visibility = Visibility.Collapsed;
    }

    private async Task LoadPdfAsync(FileItem item, CancellationTokenSource cts)
    {
        var (session, error) = await PdfSession.OpenAsync(RealPath(item));

        if (cts.IsCancellationRequested || _previewCts != cts)
        {
            session?.Dispose();
            return;
        }

        if (session == null)
        {
            PreviewGenericIcon.Data = (Geometry)FindResource("Ico.Page");
            PreviewGenericIcon.Visibility = Visibility.Visible;
            PreviewNote.Visibility = Visibility.Visible;
            PreviewNote.Text = error ?? "无法预览这个 PDF";
            return;
        }

        _pdf = session;
        _pdfPage = 0;
        PdfBar.Visibility = Visibility.Visible;

#if DEBUG
        if (int.TryParse(Environment.GetEnvironmentVariable("FF_DEV_PDFPAGE"), out int devPage)
            && devPage > 0 && devPage < session.PageCount)
            _pdfPage = devPage;
#endif

        await RenderPdfPageAsync(cts);
    }

    private async Task RenderPdfPageAsync(CancellationTokenSource cts)
    {
        var pdf = _pdf;
        if (pdf == null) return;

        int width = (int)Math.Clamp(PreviewHost.ActualWidth * 2.2, 600, 1800);
        System.Windows.Media.Imaging.BitmapSource? bmp;
        try
        {
            bmp = await pdf.RenderAsync(_pdfPage, width);
        }
        catch
        {
            bmp = null;
        }

        if (cts.IsCancellationRequested || _previewCts != cts || !ReferenceEquals(_pdf, pdf)) return;
        if (bmp == null) return;

        PreviewImage.Source = bmp;
        PreviewImageScroll.Visibility = Visibility.Visible;
        PreviewGeneric.Visibility = Visibility.Collapsed;

        PdfPageText.Text = $"{_pdfPage + 1} / {pdf.PageCount}";
        PdfPrevBtn.IsEnabled = _pdfPage > 0;
        PdfNextBtn.IsEnabled = _pdfPage < pdf.PageCount - 1;

        if (_previewItem != null)
            _metaSizeValue?.SetValue(TextBlock.TextProperty,
                $"{pdf.PageCount} 页  ·  {_previewItem.SizeText}");
    }

    private async void PdfPrev_Click(object sender, RoutedEventArgs e)
    {
        var cts = _previewCts;
        if (_pdf == null || cts == null || cts.IsCancellationRequested || _pdfPage <= 0) return;
        _pdfPage--;
        await RenderPdfPageAsync(cts);
    }

    private async void PdfNext_Click(object sender, RoutedEventArgs e)
    {
        var cts = _previewCts;
        if (_pdf == null || cts == null || cts.IsCancellationRequested) return;
        if (_pdfPage >= _pdf.PageCount - 1) return;
        _pdfPage++;
        await RenderPdfPageAsync(cts);
    }

    // ============================================================ Office / 压缩包内容
    private async Task LoadDocumentTextAsync(FileItem item, CancellationTokenSource cts)
    {
        try
        {
            var res = await Task.Run(() => DocumentText.Extract(RealPath(item), item.Ext), cts.Token);

            if (cts.IsCancellationRequested || _previewCts != cts) return;

            if (string.IsNullOrEmpty(res.Text))
            {
                await LoadThumbnailAsync(item, cts);
                return;
            }

            PreviewText.Text = res.Text;
            PreviewCaption.Text = res.Caption ?? "";
            PreviewCaption.Visibility = string.IsNullOrEmpty(res.Caption)
                ? Visibility.Collapsed
                : Visibility.Visible;
            PreviewTextHost.Visibility = Visibility.Visible;
            PreviewGeneric.Visibility = Visibility.Collapsed;

            long lines = res.Text.Count(c => c == '\n') + 1;
            _metaSizeValue?.SetValue(TextBlock.TextProperty, $"{item.SizeText}  ·  {lines:N0} 行");
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!cts.IsCancellationRequested && _previewCts == cts)
                await LoadThumbnailAsync(item, cts);
        }
    }

    private async Task LoadThumbnailAsync(FileItem item, CancellationTokenSource cts)
    {
        try
        {
            var img = await ThumbnailService.GetAsync(RealPath(item), 384);
            if (cts.IsCancellationRequested || _previewCts != cts) return;

            if (img == null)
            {
                PreviewGenericIcon.Data = (Geometry)FindResource("Ico.Page");
                PreviewGenericIcon.Visibility = Visibility.Visible;
                PreviewNote.Visibility = Visibility.Visible;
                PreviewNote.Text = "该类型没有可用的缩略图";
                return;
            }

            PreviewThumb.Source = img;
            PreviewThumb.Visibility = Visibility.Visible;
            PreviewNote.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadFolderInfoAsync(FileItem item, CancellationTokenSource cts)
    {
        try
        {
            var (size, count) = await Task.Run(() =>
            {
                long s = FileSystemService.FolderSize(item.FullPath, 1500, out int c);
                return (s, c);
            }, cts.Token);

            if (cts.IsCancellationRequested || _previewCts != cts) return;

            _metaSizeValue?.SetValue(TextBlock.TextProperty,
                $"{Format.Size(size)}  ·  {count:N0} 个文件");
            PreviewNote.Text = count > 0 ? $"递归统计到 {count:N0} 个文件" : "空文件夹";
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private TextBlock AddMeta(string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lab = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Top,
        };
        var val = new TextBlock
        {
            Text = value,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetColumn(val, 1);

        grid.Children.Add(lab);
        grid.Children.Add(val);
        PreviewMeta.Children.Add(grid);
        return val;
    }

    // ============================================================ 侧栏导航
    private async void SideNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.CommandParameter is not string path || string.IsNullOrEmpty(path)) return;

        // 最近打开的文件：直接交给系统打开（目录才做导航）
        if (!Directory.Exists(path) && File.Exists(path))
        {
            RememberRecentFile(path);
            string? openErr = FileSystemService.Open(path);
            if (openErr != null) ShowToast("打开失败：" + openErr, true);
            return;
        }

        // 云盘 / NAS 条目：进入前先确认可达（WebDAV 探测 / SMB 会话）
        var loc = _state.NetworkLocations.FirstOrDefault(f =>
            string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (loc != null && (WebDavService.IsHttpUrl(loc.Path) || (!string.IsNullOrEmpty(loc.User) && loc.Path.StartsWith("\\\\"))))
        {
            Mouse.OverrideCursor = Cursors.Wait;
            string? err;
            try
            {
                if (WebDavService.IsHttpUrl(loc.Path))
                    err = await Task.Run(() => WebDavService.Probe(_state, loc));
                else
                    err = await Task.Run(() => NetConnectionService.EnsureConnected(
                        loc.Path, loc.User, loc.EncryptedPassword));
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (err != null)
            {
                ShowToast("无法连接「" + loc.Name + "」：" + err, true);
                return;
            }
        }

        await NavigateAsync(path);
    }

    private void RefreshSidebarActive()
    {
        // Tag 只用来标记高亮，路径一律从 CommandParameter 取，避免互相覆盖
        foreach (var list in new ItemsControl[] { QuickList, FavList, DriveList, RecentList })
        {
            foreach (var b in FindVisualChildren<Button>(list))
            {
                if (b.CommandParameter is not string path || path.Length == 0) continue;
                bool active = string.Equals(path.TrimEnd('\\'), _cwd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                b.Tag = active ? "active" : null;
            }
        }

        VaultBtn.Tag = VaultService.IsInside(_cwd) ? "active" : null;
    }

    // ============================================================ 导航
    private async Task NavigateAsync(string path, bool push = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        // Shell 命名空间（回收站 / 控制面板 / 此电脑 / 网络）：不走文件系统锁与路径规范化
        bool shellPath = ShellNamespaceService.IsShellPath(path);

        // 单个文件夹锁：进锁根目录要密码；锁内子目录在解锁前禁止进入
        if (!shellPath)
        {
            if (FolderLockService.IsEffectiveLocked(path))
            {
                if (!UnlockFolderInteractive(path)) return;
            }
            else if (FolderLockService.IsUnderLocked(path) && !FolderLockService.IsSessionUnlocked(path))
            {
                ShowToast("该文件夹已锁定，请先在上一级解锁", true);
                return;
            }
        }

        _cts?.Cancel();
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;

        _zipPath = "";
        _zipInner = "";

        LoadingChip.Visibility = Visibility.Visible;

        List<FileItem> items;
        var perfSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            items = await Task.Run(() => FileSystemService.List(path, _state.ShowHidden, cts.Token, _state), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LoadingChip.Visibility = Visibility.Collapsed;
            ShowToast(ex is UnauthorizedAccessException ? "没有访问权限" : "无法打开：" + ex.Message, true);
            return;
        }

        if (cts.IsCancellationRequested) return;
        PerfLog($"list '{path}' {perfSw.ElapsedMilliseconds}ms items={items.Count}");
        LoadingChip.Visibility = Visibility.Collapsed;

        // 切换到别的目录 / 磁盘后自动退出多选模式（同目录刷新不退出）
        bool wasShell = InShell;
        string normalized = shellPath ? path : Path.GetFullPath(path);
        bool dirChanged = !string.Equals(_cwd, normalized, StringComparison.OrdinalIgnoreCase);
        _cwd = normalized;
        _all = items;
        ActiveTab.Loaded = true;
        _pins = GetPins(_cwd);
        _deepResults = null;
        UpdateScopeSegments();
        _filter = "";
        SearchBox.Text = "";
        _selected.Clear();
        _multiAnchor = -1;
        _multiCursor = -1;

        if (_state.MultiSelectMode && dirChanged)
            SetMultiSelectMode(false);

        // 按文件夹恢复视图 / 排序 / 分组 / 图标尺寸（没有记录则沿用当前全局值）
        ApplyFolderView(_cwd);

        // 进出 Shell 命名空间时切换「位置」列（回收站显示原位置）
        if (shellPath || wasShell) ApplyColumnState();

        var uiSw = System.Diagnostics.Stopwatch.StartNew();
        RefreshCrumbs();
        RefreshRightCrumb();
        PerfLog($"  crumbs {uiSw.ElapsedMilliseconds}ms");
        RefreshSidebarActive();
        if (!shellPath) RevealInTree(_cwd);
        PerfLog($"  sidebar/tree {uiSw.ElapsedMilliseconds}ms");
        Rebuild(focusFirst: true);
        PerfLog($"  rebuild done {uiSw.ElapsedMilliseconds}ms");

        if (push) PushHistory(_cwd);
        UpdateStatus();
        UpdateTabStrip();
        UpdateWindowTitle();
        PerfLog($"  status/tabs {uiSw.ElapsedMilliseconds}ms");

        if (!shellPath)
        {
            _state.LastPath = _cwd;
            RememberRecentFolder(_cwd);
            RefreshRecentList();
        }
        PerfLog($"  recent {uiSw.ElapsedMilliseconds}ms (total from list done)");
    }

    /// <summary>最近访问最多保留的条数（文件夹 + 文件合计，5~100）。</summary>
    private int RecentLimit => Math.Clamp(_state.RecentLimit, 5, 100);

    /// <summary>按用户设置的上限淘汰较旧的最近访问记录。</summary>
    private void TrimRecentHistory()
    {
        int limit = RecentLimit;
        while (_state.RecentFolders.Count + _state.RecentFiles.Count > limit)
        {
            // 无时间戳，先淘汰文件列表末尾，再淘汰文件夹列表末尾，尽量保住常用目录
            if (_state.RecentFiles.Count > 0)
                _state.RecentFiles.RemoveAt(_state.RecentFiles.Count - 1);
            else if (_state.RecentFolders.Count > 0)
                _state.RecentFolders.RemoveAt(_state.RecentFolders.Count - 1);
            else
                break;
        }
    }

    /// <summary>把访问过的目录记到「最近访问」（去重、最新在前、按设置上限截断）。</summary>
    private void RememberRecentFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _state.RecentFolders.RemoveAll(p => string.Equals(p.TrimEnd('\\'), path.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase));
        _state.RecentFolders.Insert(0, path);
        TrimRecentHistory();
    }

    /// <summary>把打开过的文件记到「最近访问」（去重、最新在前、按设置上限截断）。</summary>
    private void RememberRecentFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _state.RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _state.RecentFiles.Insert(0, path);
        TrimRecentHistory();
        StateStore.Save(_state);
        RefreshRecentList();
    }

    /// <summary>刷新侧栏「最近访问」列表（不存在的目录 / 文件自动跳过，总条数受设置限制）。</summary>
    private void RefreshRecentList()
    {
        if (RecentList.ContextMenu == null)
        {
            var menu = new ContextMenu();
            menu.Items.Add(Mi("清空最近访问", "Ico.Trash", ClearRecentHistory));
            RecentList.ContextMenu = menu;
        }

        int limit = RecentLimit;
        var items = new List<QuickVm>();
        foreach (var p in _state.RecentFolders)
        {
            if (items.Count >= limit) break;
            if (!Directory.Exists(p)) continue;
            items.Add(new QuickVm
            {
                Name = FolderLabel(p),
                Path = p,
                Kind = "recent",
                Icon = (Geometry)FindResource("Ico.Folder"),
            });
        }
        foreach (var p in _state.RecentFiles)
        {
            if (items.Count >= limit) break;
            if (!File.Exists(p)) continue;
            items.Add(new QuickVm
            {
                Name = Path.GetFileName(p),
                Path = p,
                Kind = "recentFile",
                Icon = (Geometry)FindResource("Ico.Page"),
            });
        }
        RecentList.ItemsSource = items;
        RecentSection.Visibility = _state.ShowRecent && items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebarHostVisibility();
    }

    /// <summary>按设置显示 / 隐藏侧栏各功能区块；全部都关时整列收起。</summary>
    private void ApplySidebarVisibility()
    {
        QuickSection.Visibility = _state.ShowQuickAccess ? Visibility.Visible : Visibility.Collapsed;
        VaultSection.Visibility = _state.ShowVaultSection ? Visibility.Visible : Visibility.Collapsed;
        FavSection.Visibility = _state.ShowFavoritesSection ? Visibility.Visible : Visibility.Collapsed;
        NetSection.Visibility = _state.ShowNetworkSection ? Visibility.Visible : Visibility.Collapsed;
        TreeSection.Visibility = _state.ShowFolderTreeSection ? Visibility.Visible : Visibility.Collapsed;
        SystemSection.Visibility = _state.ShowSystemLocations ? Visibility.Visible : Visibility.Collapsed;
        DrivesSection.Visibility = _state.ShowDrivesSection ? Visibility.Visible : Visibility.Collapsed;
        TrimRecentHistory();
        RefreshRecentList();
        UpdateSidebarHostVisibility();
    }

    /// <summary>没有任何可见区块时把侧栏整列收起，避免留一条空白。</summary>
    private void UpdateSidebarHostVisibility()
    {
        bool anyVisible = QuickSection.Visibility == Visibility.Visible
                          || VaultSection.Visibility == Visibility.Visible
                          || FavSection.Visibility == Visibility.Visible
                          || NetSection.Visibility == Visibility.Visible
                          || TreeSection.Visibility == Visibility.Visible
                          || SystemSection.Visibility == Visibility.Visible
                          || DrivesSection.Visibility == Visibility.Visible
                          || RecentSection.Visibility == Visibility.Visible;
        SidebarHost.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
        SidebarCol.Width = new GridLength(anyVisible ? 238 : 0);
    }

    /// <summary>清空最近访问（设置页与侧栏右键共用）。</summary>
    private void ClearRecentHistory()
    {
        _state.RecentFolders.Clear();
        _state.RecentFiles.Clear();
        StateStore.Save(_state);
        RefreshRecentList();
        ShowToast("已清空最近访问");
    }

    /// <summary>当前是否停在 Shell 命名空间（回收站等），此时文件操作要禁用。</summary>
    private bool InShell => ShellNamespaceService.IsShellPath(_cwd);

    // ============================================================ 按文件夹记住视图

    /// <summary>恢复某个文件夹上次的视图 / 排序 / 分组 / 图标尺寸。</summary>
    private void ApplyFolderView(string path)
    {
        if (ShellNamespaceService.IsShellPath(path) || path.Length == 0) return;
        if (!_state.FolderViews.TryGetValue(StateStore.FolderKey(path), out var fv)) return;

        if (!string.IsNullOrEmpty(fv.View) && fv.View != _viewMode)
            SetViewMode(fv.View, save: false);
        if (fv.IconTile > 0 && Math.Abs(fv.IconTile - _tileSize) > 0.5)
            SetTileSize(fv.IconTile, save: false);
        if (!string.IsNullOrEmpty(fv.SortKey))
        {
            _state.SortKey = fv.SortKey;
            _state.SortDesc = fv.SortDesc;
        }
        if (!string.IsNullOrEmpty(fv.GroupBy)) _state.GroupBy = fv.GroupBy;
    }

    /// <summary>把当前视图偏好记到当前文件夹名下。</summary>
    private void RememberFolderView()
    {
        if (InShell || _cwd.Length == 0) return;

        // 同时记录当前列宽，实现「每个文件夹记住自己的列宽」
        var widths = new Dictionary<string, double>();
        foreach (var key in ColumnOrder)
        {
            if (key == "name") continue;
            if (_colByKey.TryGetValue(key, out var col) && !double.IsNaN(col.Width) && col.Width >= 40)
                widths[key] = col.Width;
        }

        // 保留该文件夹的自定义分组与标记分组（重建记录时必须带上，否则切换排序/视图会丢组）
        var existing = _state.FolderViews.TryGetValue(StateStore.FolderKey(_cwd), out var oldFv)
            ? oldFv.CustomGroups
            : new List<FolderCustomGroup>();
        var existingMarks = _state.FolderViews.TryGetValue(StateStore.FolderKey(_cwd), out oldFv!)
            ? oldFv.MarkGroups
            : new List<FolderMarkGroup>();

        _state.FolderViews[StateStore.FolderKey(_cwd)] = new FolderView
        {
            View = _viewMode,
            SortKey = _state.SortKey,
            SortDesc = _state.SortDesc,
            GroupBy = _state.GroupBy,
            IconTile = (int)_tileSize,
            ColumnWidths = widths,
            CustomGroups = existing,
            MarkGroups = existingMarks,
        };

        // 简单上限：超过 800 个目录时丢掉一半旧记录（Dictionary 无序，取一半即可）
        if (_state.FolderViews.Count > 800)
        {
            var keep = _state.FolderViews.Keys.Take(400)
                .ToDictionary(k => k, k => _state.FolderViews[k]);
            _state.FolderViews = keep;
        }
    }

    /// <summary>把当前文件夹的视图偏好应用到所有文件夹（清空按目录记录，但保留各文件夹的分组）。</summary>
    private void ApplyViewToAllFolders()
    {
        var groups = _state.FolderViews.ToDictionary(kv => kv.Key, kv => kv.Value.CustomGroups);
        var marks = _state.FolderViews.ToDictionary(kv => kv.Key, kv => kv.Value.MarkGroups);
        _state.FolderViews.Clear();
        _state.View = _viewMode;
        _state.IconTile = (int)_tileSize;
        StateStore.Save(_state);
        // 恢复各文件夹的自定义分组与标记分组（分组数据是用户手建的，不能被清掉）
        foreach (var kv in groups)
        {
            if (kv.Value.Count > 0)
                _state.FolderViews[kv.Key] = new FolderView { CustomGroups = kv.Value };
        }
        foreach (var kv in marks)
        {
            if (kv.Value.Count > 0)
            {
                if (_state.FolderViews.TryGetValue(kv.Key, out var fv)) fv.MarkGroups = kv.Value;
                else _state.FolderViews[kv.Key] = new FolderView { MarkGroups = kv.Value };
            }
        }
        ShowToast("已把当前视图设置应用到所有文件夹");
    }

    private PinConfig? GetPins(string path)
    {
        string key = StateStore.FolderKey(path);
        foreach (var kv in _state.Pins)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }
        return null;
    }

    private void PushHistory(string path)
    {
        if (_hi >= 0 && _hi < _history.Count && string.Equals(_history[_hi], path, StringComparison.OrdinalIgnoreCase))
            return;

        if (_hi < _history.Count - 1)
            _history.RemoveRange(_hi + 1, _history.Count - _hi - 1);

        _history.Add(path);
        _hi = _history.Count - 1;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (InZip) { ZipUp(); return; }
        if (_hi > 0) { _hi--; _ = NavigateAsync(_history[_hi], push: false); }
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_hi < _history.Count - 1) { _hi++; _ = NavigateAsync(_history[_hi], push: false); }
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (InZip) { ZipUp(); return; }
        if (IsRootPath(_cwd)) return;
        string? parent = Path.GetDirectoryName(_cwd.TrimEnd('\\'));
        if (!string.IsNullOrEmpty(parent)) _ = NavigateAsync(parent);
    }

    private static bool IsRootPath(string p)
    {
        if (string.IsNullOrEmpty(p)) return true;
        string t = p.TrimEnd('\\');
        return t.Length <= 2 || Path.GetDirectoryName(t) == null;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    private async Task ReloadAsync(bool keepSelection = true)
    {
        if (InZip) { await ListZipAsync(); return; }
        if (string.IsNullOrEmpty(_cwd)) return;

        var selected = keepSelection ? new HashSet<string>(_selected, StringComparer.OrdinalIgnoreCase) : new();
        await NavigateAsync(_cwd, push: false);

        if (selected.Count > 0)
        {
            _selected.Clear();
            foreach (var it in _view)
                if (selected.Contains(it.FullPath)) _selected.Add(it.FullPath);
            RestoreSelection();
        }
    }

    /// <summary>刷新当前面板；双栏模式下同时刷新左右两个面板（跨面板复制/移动后源和目标都要更新）。</summary>
    private async Task ReloadAllAsync(bool keepSelection = false)
    {
        if (!_dualMode) { await ReloadAsync(keepSelection); return; }

        int saved = ActiveTab.ActivePane;
        ActiveTab.ActivePane = 0;
        await ReloadAsync(keepSelection);
        ActiveTab.ActivePane = 1;
        await ReloadAsync(keepSelection);
        ActiveTab.ActivePane = saved;
        UpdatePaneFocusVisuals();
    }

    // ============================================================ 面包屑
    private void RefreshCrumbs()
    {
        CrumbPanel.Children.Clear();

        if (InZip)
        {
            RefreshZipCrumbs();
            return;
        }

        // 左面板的面包屑始终显示左面板路径（双栏时导航右面板不能覆盖它）
        string cwd = ActiveTab.Left.Cwd;

        // Shell 命名空间：只显示一个静态标签（回收站 / 控制面板 …）
        if (ShellNamespaceService.IsShellPath(cwd))
        {
            var shellBtn = new Button
            {
                Content = ShellNamespaceService.DisplayName(cwd),
                Style = (Style)FindResource("GhostButton"),
                IsEnabled = false,
                Opacity = 1,
            };
            CrumbPanel.Children.Add(shellBtn);
            RefreshRightCrumb();
            return;
        }

        var parts = new List<(string Label, string Path)>();
        if (IsRootPath(cwd))
        {
            string root = cwd.TrimEnd('\\');
            var drive = _drives.FirstOrDefault(d =>
                string.Equals(d.Letter, root.TrimEnd(':'), StringComparison.OrdinalIgnoreCase));
            parts.Add((drive != null && drive.Label.Length > 0 ? $"{root}  {drive.Label}" : root, cwd));
        }
        else
        {
            var segs = cwd.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            string acc = "";
            for (int i = 0; i < segs.Length; i++)
            {
                acc = i == 0 ? segs[0] + "\\" : acc.TrimEnd('\\') + "\\" + segs[i];
                parts.Add((segs[i], acc));
            }
        }

        var btnStyle = (Style)FindResource("GhostButton");
        var iconStyle = (Style)FindResource("IconPath");

        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                CrumbPanel.Children.Add(new ShapePath
                {
                    Data = (Geometry)FindResource("Ico.Chevron"),
                    Style = iconStyle,
                    Width = 10,
                    Height = 10,
                    Margin = new Thickness(1, 0, 1, 0),
                    Opacity = 0.5,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            bool last = i == parts.Count - 1;
            var btn = new Button
            {
                Content = parts[i].Label,
                Style = btnStyle,
                Height = 23,
                Padding = new Thickness(7, 0, 7, 0),
                FontSize = 12,
                Tag = parts[i].Path,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (last)
            {
                btn.FontWeight = FontWeights.SemiBold;
                btn.Foreground = (Brush)FindResource("TextBrush");
            }
            btn.Click += (_, _) => { SetActivePane(0); _ = NavigateAsync((string)btn.Tag); };
            CrumbPanel.Children.Add(btn);
        }

        _ = Dispatcher.BeginInvoke(new Action(() => CrumbScroll.ScrollToRightEnd()), DispatcherPriority.Loaded);
    }

    private void PathHost_Click(object sender, MouseButtonEventArgs e)
    {
        if (PathBox.Visibility == Visibility.Visible) return;
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null) return;
        ShowPathEditor();
    }

    /// <summary>打开地址栏并全选当前路径（鼠标点击空白处与 Ctrl+L 共用）。</summary>
    private void ShowPathEditor()
    {
        SetActivePane(0);
        CrumbScroll.Visibility = Visibility.Collapsed;
        PathBox.Visibility = Visibility.Visible;
        PathBox.Text = ActiveTab.Left.Cwd;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    /// <summary>路径输入时的自动补全建议（最近访问前缀 + 目录子项）。</summary>
    private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PathBox.Visibility != Visibility.Visible) return;
        ShowPathSuggestions();
    }

    private void ShowPathSuggestions()
    {
        string text = Environment.ExpandEnvironmentVariables(PathBox.Text.Trim().Trim('"'));
        if (text.Length == 0) { PathSuggestPopup.IsOpen = false; return; }

        var list = new List<QuickVm>();

        // 1) 最近访问过的路径前缀匹配
        foreach (var p in _state.RecentFolders)
        {
            if (list.Count >= 6) break;
            if (p.StartsWith(text, StringComparison.OrdinalIgnoreCase) && Directory.Exists(p))
                list.Add(new QuickVm { Name = FolderLabel(p), Path = p });
        }

        // 2) 把输入当目录或目录前缀，列出匹配的子文件夹
        try
        {
            string dir = text;
            string prefix = "";
            if (!Directory.Exists(dir))
            {
                string parent = Path.GetDirectoryName(text.TrimEnd('\\')) ?? "";
                if (parent.Length > 0 && Directory.Exists(parent))
                {
                    dir = parent;
                    prefix = Path.GetFileName(text.TrimEnd('\\'));
                }
            }
            if (Directory.Exists(dir))
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    if (list.Count >= 8) break;
                    string name = Path.GetFileName(d);
                    if (prefix.Length > 0 && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (list.Any(x => string.Equals(x.Path, d, StringComparison.OrdinalIgnoreCase))) continue;
                    list.Add(new QuickVm { Name = name, Path = d });
                }
            }
        }
        catch { }

        PathSuggestList.ItemsSource = list;
        if (list.Count > 0)
        {
            PathSuggestList.SelectedIndex = 0;
            PathSuggestPopup.IsOpen = true;
        }
        else PathSuggestPopup.IsOpen = false;
    }

    private void PathSuggest_DoubleClick(object sender, MouseButtonEventArgs e)
        => AcceptPathSuggestion();

    private void PathSuggest_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; AcceptPathSuggestion(); }
        else if (e.Key == Key.Escape) { e.Handled = true; PathSuggestPopup.IsOpen = false; PathBox.Focus(); }
    }

    private void AcceptPathSuggestion()
    {
        if (PathSuggestList.SelectedItem is not QuickVm vm) return;
        PathSuggestPopup.IsOpen = false;
        HidePathBox();
        _ = NavigateAsync(vm.Path);
    }

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string raw = PathBox.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(raw)) { HidePathBox(); return; }

            // 建议列表打开且有选中项：先记下，输入不是完整路径时回车采纳建议
            string? suggestion = PathSuggestPopup.IsOpen && PathSuggestList.SelectedItem is QuickVm vm
                ? vm.Path
                : null;

            HidePathBox();
            try
            {
                string v = Environment.ExpandEnvironmentVariables(raw);

                // Shell 命名空间（回收站 / 控制面板 / 此电脑 / 网络）
                if (ShellNamespaceService.IsShellPath(v)) { _ = NavigateAsync(v); return; }
                if (Directory.Exists(v)) { _ = NavigateAsync(Path.GetFullPath(v)); return; }
                if (File.Exists(v)) { FileSystemService.Open(v); return; }
                if (!string.IsNullOrEmpty(suggestion)) { _ = NavigateAsync(suggestion); return; }
                ShowToast("找不到该路径", true);
            }
            catch
            {
                ShowToast("路径无效", true);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            PathSuggestPopup.IsOpen = false;
            HidePathBox();
            ActiveList.Focus();
        }
        else if (e.Key == Key.Down && PathSuggestPopup.IsOpen)
        {
            e.Handled = true;
            PathSuggestList.Focus();
            if (PathSuggestList.SelectedIndex < 0) PathSuggestList.SelectedIndex = 0;
        }
        else if (e.Key == Key.Tab && PathSuggestPopup.IsOpen
                 && PathSuggestList.Items.Count > 0)
        {
            // Tab 补全第一个建议的完整路径，再按 Enter 进入
            e.Handled = true;
            if (PathSuggestList.Items[0] is QuickVm first)
            {
                PathBox.Text = first.Path;
                PathBox.CaretIndex = PathBox.Text.Length;
            }
        }
    }

    private void PathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // 焦点进入建议列表时不关闭输入框
        if (PathSuggestPopup.IsOpen && PathSuggestList.IsKeyboardFocusWithin) return;
        PathSuggestPopup.IsOpen = false;
        HidePathBox();
    }

    private void HidePathBox()
    {
        PathSuggestPopup.IsOpen = false;
        PathBox.Visibility = Visibility.Collapsed;
        CrumbScroll.Visibility = Visibility.Visible;
    }

    // ============================================================ 渲染
    private SortKey CurrentSortKey => _state.SortKey switch
    {
        "modified" => SortKey.Modified,
        "created" => SortKey.Created,
        "accessed" => SortKey.Accessed,
        "taken" => SortKey.Taken,
        "tags" => SortKey.Tags,
        "rating" => SortKey.Rating,
        "dimensions" => SortKey.Dimensions,
        "duration" => SortKey.Duration,
        "authors" => SortKey.Authors,
        "type" => SortKey.Type,
        "size" => SortKey.Size,
        _ => SortKey.Name,
    };

    /// <summary>详细信息列表的数据源：启用分组时用分组视图，否则直接绑列表。</summary>
    private System.Collections.IEnumerable DetailSource => _grouped ?? (System.Collections.IEnumerable)_view;

    /// <summary>性能诊断日志：仅在环境变量 FF_PERF_LOG=1 时写入 %TEMP%\ff_perf.log。</summary>
    private static void PerfLog(string message)
    {
        if (Environment.GetEnvironmentVariable("FF_PERF_LOG") != "1") return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff_perf.log"),
                $"{DateTime.Now:HH:mm:ss.fff} +{LaunchSw.ElapsedMilliseconds}ms {message}\r\n");
        }
        catch { }
    }

    private void Rebuild(bool focusFirst = false)
    {
        var perfSw = System.Diagnostics.Stopwatch.StartNew();
        // 悬停排序菜单的 PlacementTarget 是组头按钮——容器即将重建，先收起菜单，
        // 避免 Popup 引用已销毁元素（集合通知/元素失效类报错的防御）
        if (_sortMenu != null) CloseSortMenu();
        // 单栏模式下 ActivePane 必须回到左侧：右侧面板未加载时把它的空计数
        // 写到左栏，会出现「列表里有文件却提示这个文件夹是空的」。
        if (!_dualMode && ActiveTab.ActivePane != 0) ActiveTab.ActivePane = 0;

        IEnumerable<FileItem> src = _deepResults ?? _all;
        if (!string.IsNullOrWhiteSpace(_filter) || HasSearchFilter)
            src = src.Where(i =>
                (string.IsNullOrWhiteSpace(_filter)
                 || i.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                && MatchSearchFilter(i));

        var list = src as List<FileItem> ?? src.ToList();
        long tFilter = perfSw.ElapsedMilliseconds;
        _view = FileSystemService.Arrange(list, CurrentSortKey, _state.SortDesc, _pins);
        long tArrange = perfSw.ElapsedMilliseconds;

        ApplyGrouping();
        long tGroup = perfSw.ElapsedMilliseconds;
        ApplyMarkGroups();
        ApplyItemsSource();
        long tBind = perfSw.ElapsedMilliseconds;
        RestoreSelection();
        long tSelect = perfSw.ElapsedMilliseconds;

        if (_view.Count >= 1000)
            PerfLog($"rebuild items={_view.Count} filter={tFilter}ms arrange={tArrange - tFilter}ms " +
                    $"group={tGroup - tArrange}ms bind={tBind - tGroup}ms select={tSelect - tBind}ms");

        // 空状态统一由 ApplyItemsSource → BindPane 按实际绑定集合写入（见 EmptyMessage），
        // 这里不再用活动面板的 _view 计数覆盖左栏，避免双栏/分组时误显示「这个文件夹是空的」。

        UpdateHeaderTexts();
        UpdateStatus();
        StartMetaLoad();

        if (focusFirst && _view.Count > 0) ActiveList.SelectedIndex = -1;
    }

    // ============================================================ 元数据列（异步填充）

    private static readonly HashSet<string> MetaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff", "heic", "raw",
        "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "ts",
        "mp3", "flac", "wav", "aac", "ogg", "m4a", "wma", "ape", "opus",
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "rtf", "odt", "epub",
    };

    private static readonly string[] MetaColumnKeys = { "taken", "tags", "rating", "dimensions", "duration", "authors" };

    private CancellationTokenSource? _metaCts;

    /// <summary>
    /// 后台读取媒体 / 文档元数据列。只有元数据列可见或正按元数据排序 / 分组时才读取，
    /// 默认隐藏这些列时不产生额外 IO（避免浏览大量文件时的性能回退）。
    /// </summary>
    private void StartMetaLoad()
    {
        bool needed = MetaColumnKeys.Any(k => !_state.HiddenColumns.Contains(k))
                      || MetaColumnKeys.Contains(_state.SortKey)
                      || MetaColumnKeys.Contains(_state.GroupBy);
        if (!needed) return;

        _metaCts?.Cancel();
        var cts = new CancellationTokenSource();
        _metaCts = cts;

        var targets = _view.Where(i => !i.IsDir && !i.MetaLoaded).Take(300).ToList();
        if (targets.Count == 0) return;

        _ = Task.Run(async () =>
        {
            bool any = false;
            foreach (var it in targets)
            {
                if (cts.IsCancellationRequested) return;
                if (!MetaExts.Contains(it.Ext)) { it.MetaLoaded = true; continue; }

                var meta = await ShellProps.ReadMetaAsync(it.FullPath);
                it.MetaLoaded = true;
                if (meta == null) continue;

                any = true;
                await Dispatcher.InvokeAsync(() => ApplyMeta(it, meta));
            }

            // 已按元数据排序 / 分组时，等数据到齐再排一次
            if (any && !cts.IsCancellationRequested
                && (MetaColumnKeys.Contains(_state.SortKey) || MetaColumnKeys.Contains(_state.GroupBy)))
            {
                await Dispatcher.InvokeAsync(() => Rebuild());
            }
        }, cts.Token);
    }

    private static void ApplyMeta(FileItem it, ShellProps.FileMeta m)
    {
        it.TakenRaw = m.Taken ?? DateTime.MinValue;
        it.DateTakenText = m.Taken is DateTime t && t.Year > 1900 ? t.ToString("yyyy/MM/dd HH:mm") : "";
        it.TagsText = m.Tags;
        it.Rating = m.Rating;
        it.DimensionsText = m.Dimensions;
        it.DurationSeconds = m.DurationSeconds;
        it.DurationText = ShellProps.FormatSeconds(m.DurationSeconds);
        it.AuthorsText = m.Authors;
        it.PixelArea = m.PixelArea;
    }

    private void ApplyGrouping()
    {
        _grouped = null;
        string mode = _state.GroupBy;

        // 标记分组聚合（Fences 效果）：只要当前文件夹有标记组就聚合，优先于一切分组模式
        // （圈组是用户在该文件夹的显式动作；type/date/custom 的全局选择不再覆盖它）。
        // 详细信息与列表两种视图都聚合——用户实际使用列表视图，仅限 details 会让
        // 聚合在用户的默认视图里静默失效（1.56.5 教训：冒烟日志缺席暴露的问题）。
        // 历史教训：聚合分支曾被「非分组模式提前 return」闸拦住、GroupBy 空串默认值
        // 不匹配 "none"、以及 ShowFolderGroupDialog 强制把全局模式改成 custom——三者
        // 都会让聚合静默失效，故此分支必须放最前且不依赖 mode。
        var marksTop = MarkGroupsFor(_cwd);
        if (marksTop.Count > 0 && (_viewMode == "details" || _viewMode == "list") && _view.Count > 0)
        {
            // 按组分桶收集（一个成员只归首个包含它的组），组内按 InnerSort 排序，组间按 marksTop 列表顺序
            // （组头 ▲▼ 按钮重排该列表并持久化）。
            var buckets = new List<FileItem>[marksTop.Count];
            for (int g = 0; g < marksTop.Count; g++) buckets[g] = new List<FileItem>();
            var loose = new List<FileItem>();
            foreach (var it in _view)
            {
                int hit = -1;
                for (int g = 0; g < marksTop.Count; g++)
                {
                    if (MarkHit(marksTop[g], it)) { hit = g; break; }
                }
                if (hit >= 0)
                {
                    it.GroupKey = marksTop[hit].Name;
                    it.GroupRank = hit;
                    buckets[hit].Add(it);
                }
                else
                {
                    it.GroupKey = "散文件";
                    it.GroupRank = marksTop.Count;   // 散文件排所有标记组之后
                    loose.Add(it);
                }
            }

            _view = new List<FileItem>(_view.Count);
            for (int g = 0; g < marksTop.Count; g++)
            {
                SortFenceBucket(buckets[g], marksTop[g].InnerSort);
                _view.AddRange(buckets[g]);
            }
            _view.AddRange(loose);

            var mv = new ListCollectionView(_view);
            mv.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FileItem.GroupKey)));
            _grouped = mv;
            App.FolderLog("grouping: mark aggregation active, groups=" + marksTop.Count + " path=" + _cwd);
            return;
        }

        if (mode is not ("type" or "date" or "created" or "accessed" or "size" or "taken" or "rating"
            or "authors" or "tags" or "dimensions" or "duration" or "custom")) return;
        // 只有详细信息视图有组头；其它视图若强行分组只会打乱「文件夹优先」的顺序
        if (_viewMode != "details") return;
        if (_view.Count == 0) return;

        // 自定义分组：按当前文件夹的 CustomGroups 关键词规则映射（组间按 Sort，未分组排最后）
        if (mode == "custom")
        {
            var groups = CustomGroupsFor(_cwd);
            if (groups.Count == 0) return;   // 还没建组：不分组，等用户在对话框里创建

            foreach (var it in _view)
            {
                string name = it.Name;
                FolderCustomGroup? hit = null;
                foreach (var g in groups)
                {
                    foreach (var kw in g.Keywords)
                    {
                        if (kw.Length > 0 &&
                            name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        {
                            hit = g;
                            break;
                        }
                    }
                    if (hit != null) break;
                }
                if (hit != null)
                {
                    it.GroupKey = hit.Name;
                    it.GroupRank = hit.Sort;
                }
                else
                {
                    it.GroupKey = "未分组";
                    it.GroupRank = int.MaxValue;
                }
            }

            _view = _view.OrderBy(i => i.GroupRank).ToList();
            var gv = new ListCollectionView(_view);
            gv.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FileItem.GroupKey)));
            _grouped = gv;
            return;
        }

        foreach (var it in _view)
        {
            var (key, rank) = GroupOf(it, mode);
            it.GroupKey = key;
            it.GroupRank = rank;
        }

        // 日期 / 大小分组要按语义顺序排（今天 → 昨天 → …），OrderBy 稳定，组内仍保持原排序
        if (mode != "type")
            _view = _view.OrderBy(i => i.GroupRank).ToList();

        var view = new ListCollectionView(_view);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FileItem.GroupKey)));
        _grouped = view;
    }

    private static (string Key, int Rank) GroupOf(FileItem it, string mode)
    {
        if (mode == "type")
            return (it.IsDir ? "文件夹" : it.TypeText, 0);

        if (mode is "date" or "created" or "accessed")
        {
            var now = DateTime.Now;
            var d = mode == "created" ? it.Created : mode == "accessed" ? it.Accessed : it.Modified;
            if (d.Date == now.Date) return ("今天", 0);
            if (d.Date == now.Date.AddDays(-1)) return ("昨天", 1);
            if ((now.Date - d.Date).TotalDays < 7) return ("最近 7 天", 2);
            string label = $"{d.Year} 年 {d.Month} 月";
            if (d.Year == now.Year && d.Month == now.Month) return ("本月内", 3);
            if (d.Year == now.Year) return (label, 100 + d.Month);
            return (label, d.Year * 12 + d.Month);
        }

        if (mode == "taken")
        {
            if (it.TakenRaw == DateTime.MinValue) return ("无拍摄日期", 9999);
            var d = it.TakenRaw;
            return ($"{d.Year} 年 {d.Month} 月", d.Year * 12 + d.Month);
        }

        if (mode == "rating")
            return it.Rating > 0 ? ($"{it.Rating} 星", 5 - it.Rating) : ("未评级", 5);

        if (mode == "authors")
        {
            if (string.IsNullOrWhiteSpace(it.AuthorsText)) return ("无作者", 9999);
            char c = char.ToUpperInvariant(it.AuthorsText.Trim()[0]);
            return char.IsLetter(c) ? ($"以 {c} 开头", c) : ("其他", 900);
        }

        if (mode == "tags")
        {
            if (string.IsNullOrWhiteSpace(it.TagsText)) return ("无标签", 1);
            string first = it.TagsText.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            return (first.Length > 0 ? first : "无标签", 0);
        }

        if (mode == "dimensions")
        {
            if (it.PixelArea <= 0) return ("无尺寸", 5);
            if (it.PixelArea < 1_000_000) return ("小于 1 MP", 1);
            if (it.PixelArea < 4_000_000) return ("1 – 4 MP", 2);
            if (it.PixelArea < 8_000_000) return ("4 – 8 MP", 3);
            return ("8 MP 以上", 4);
        }

        if (mode == "duration")
        {
            if (it.DurationSeconds <= 0) return ("无时长", 5);
            if (it.DurationSeconds < 60) return ("1 分钟以内", 1);
            if (it.DurationSeconds < 300) return ("1 – 5 分钟", 2);
            if (it.DurationSeconds < 1200) return ("5 – 20 分钟", 3);
            return ("20 分钟以上", 4);
        }

        if (it.IsDir) return ("文件夹", 1000);
        if (it.Size == 0) return ("空文件", 0);
        if (it.Size < 1024 * 1024) return ("小（1 MB 以下）", 1);
        if (it.Size < 100L * 1024 * 1024) return ("中（1 – 100 MB）", 2);
        if (it.Size < 1024L * 1024 * 1024) return ("大（100 MB – 1 GB）", 3);
        return ("超大（1 GB 以上）", 4);
    }

    /// <summary>当前文件夹的自定义分组列表（无记录时返回空列表，不创建存储项）。</summary>
    internal List<FolderCustomGroup> CustomGroupsFor(string path)
    {
        if (_state.FolderViews.TryGetValue(StateStore.FolderKey(path), out var fv))
            return fv.CustomGroups;
        return new List<FolderCustomGroup>();
    }

    /// <summary>保存当前文件夹的自定义分组（创建 FolderView 记录；保留既有视图偏好）。</summary>
    internal void SaveCustomGroups(string path, List<FolderCustomGroup> groups)
    {
        string key = StateStore.FolderKey(path);
        if (!_state.FolderViews.TryGetValue(key, out var fv))
        {
            fv = new FolderView();
            _state.FolderViews[key] = fv;
        }
        fv.CustomGroups = groups;
        StateStore.Save(_state);
    }

    /// <summary>组名 → 组头色条颜色（先查标记分组，再查关键词自定义分组；未匹配返回中性色）。</summary>
    internal SolidColorBrush GroupColorOf(string groupName)
    {
        try
        {
            foreach (var g in MarkGroupsFor(_cwd))
            {
                if (string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase))
                {
                    var c = (Color)ColorConverter.ConvertFromString(g.Color);
                    var b = new SolidColorBrush(c);
                    b.Freeze();
                    return b;
                }
            }
            foreach (var g in CustomGroupsFor(_cwd))
            {
                if (string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase))
                {
                    var c = (Color)ColorConverter.ConvertFromString(g.Color);
                    var b = new SolidColorBrush(c);
                    b.Freeze();
                    return b;
                }
            }
        }
        catch { }
        var neutral = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8E));
        neutral.Freeze();
        return neutral;
    }

    /// <summary>当前文件夹的标记分组列表（过滤掉空成员组；无记录时返回空列表）。</summary>
    internal List<FolderMarkGroup> MarkGroupsFor(string path)
    {
        if (_state.FolderViews.TryGetValue(StateStore.FolderKey(path), out var fv))
            return fv.MarkGroups.Where(g => g.Members.Count > 0).ToList();
        return new List<FolderMarkGroup>();
    }

    /// <summary>保存当前文件夹的标记分组（剔除空成员组；保留既有视图偏好）。</summary>
    internal void SaveMarkGroups(string path, List<FolderMarkGroup> groups)
    {
        string key = StateStore.FolderKey(path);
        if (!_state.FolderViews.TryGetValue(key, out var fv))
        {
            fv = new FolderView();
            _state.FolderViews[key] = fv;
        }
        fv.MarkGroups = groups.Where(g => g.Members.Count > 0).ToList();
        StateStore.Save(_state);
    }

    /// <summary>
    /// 标记组成员命中：成员存 FullPath（精确到所在文件夹，不跨文件夹匹配）；
    /// 兼容旧数据（不含目录分隔符的成员按文件名匹配）。
    /// </summary>
    internal static bool MarkHit(FolderMarkGroup g, FileItem it)
    {
        foreach (var m in g.Members)
        {
            if (string.Equals(m, it.FullPath, StringComparison.OrdinalIgnoreCase)) return true;
            if (!m.Contains('\\') && !m.Contains('/') &&
                string.Equals(m, it.Name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>把标记分组着色到当前视图的项目上（Rebuild 时调用；同名项目归入首个包含它的组）。</summary>
    private void ApplyMarkGroups()
    {
        var marks = MarkGroupsFor(_cwd);
        if (marks.Count == 0)
        {
            foreach (var it in _view) { it.MarkName = ""; it.MarkBrush = Brushes.Transparent; it.MarkDotBrush = Brushes.Transparent; }
            return;
        }

        foreach (var it in _view)
        {
            it.MarkName = "";
            it.MarkBrush = Brushes.Transparent;
            it.MarkDotBrush = Brushes.Transparent;
            foreach (var g in marks)
            {
                if (MarkHit(g, it))
                {
                    it.MarkName = g.Name;
                    try
                    {
                        var c = (Color)ColorConverter.ConvertFromString(g.Color);
                        var soft = new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B)); // ~13% 透明背景
                        soft.Freeze();
                        var solid = new SolidColorBrush(c);
                        solid.Freeze();
                        it.MarkBrush = soft;
                        it.MarkDotBrush = solid;
                    }
                    catch { }
                    break;   // 只归第一个包含它的组
                }
            }
        }
    }

    /// <summary>围栏组内排序：空=保持用户原有排序（Arrange 结果），name=名称，size=大小，modified=修改日期。</summary>
    private static void SortFenceBucket(List<FileItem> list, string inner)
    {
        switch (inner)
        {
            case "name":
                list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                break;
            case "size":
                list.Sort((a, b) => a.Size.CompareTo(b.Size));
                break;
            case "modified":
                list.Sort((a, b) => a.Modified.CompareTo(b.Modified));
                break;
        }
    }

    /// <summary>围栏标签条按钮的可见性判断：组名属于当前文件夹的标记分组才显示（散文件/系统分组隐藏）。</summary>
    internal bool HasMarkGroupNamed(string name)
        => MarkGroupsFor(_cwd).Any(g => string.Equals(g.Name, name, StringComparison.Ordinal));

    /// <summary>从围栏按钮取所在组的名字（按钮 DataContext 继承 GroupItem 的 CollectionViewGroup）。</summary>
    private string? FenceGroupNameFromSender(object sender)
        => (sender as FrameworkElement)?.DataContext is System.Windows.Data.CollectionViewGroup cvg
            ? cvg.Name as string
            : null;

    // ---- 围栏组头拖拽排序 / 组内排序 / 解除分组 ----
    // 组头左侧 ≡ 把手：按住拖动整组重排（1.57.2）。拖到目标组标签条上半 = 插到其前，下半 = 插到其后。
    // 不能在整条标签条上拖——列表的框选（marquee）会在标签条按下时捕获鼠标打断拖拽。

    private string? _fenceDragName;
    private Point _fenceDragOrigin;
    private FenceDragGhostWindow? _fenceGhostWin;    // 整组快照幽灵：独立 Topmost 窗口，渲染一次后靠系统移动跟随（1.58.6）
    private FenceDragLineWindow? _fenceLineWin;      // 插入位置指示线：同上
    private GroupItem? _fenceDragSource;             // 被拖组的容器：幻影快照来源，拖拽期间降透明度表示"拿起"
    private DispatcherTimer? _fenceDragTimer;        // 幽灵跟随驱动：OLE 模态循环里逐帧取鼠标位置

    /// <summary>判定事件源是否在围栏组头标签条内（把手/⇅/✕/组名区）——列表框选与行拖拽必须避开。</summary>
    internal static bool IsSourceWithinFenceHeader(object? originalSource)
    {
        DependencyObject? d = originalSource as DependencyObject;
        while (d != null)
        {
            if (d is Border b && b.Name == "FenceHeader") return true;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void FenceGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        string? name = FenceGroupNameFromSender(sender);
        if (string.IsNullOrEmpty(name) || !HasMarkGroupNamed(name)) return;   // 散文件/系统分组无把手动作
        _fenceDragName = name;
        _fenceDragOrigin = e.GetPosition(null);
        _fenceDragSource = FindAncestor<GroupItem>((DependencyObject)sender);   // 幻影快照来源
        ((UIElement)sender).CaptureMouse();   // 光标离开把手后 MouseMove 仍送达（把手仅 ~20px 宽）
        App.FolderLog("grip down: " + name);
        e.Handled = true;
    }

    private void FenceGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_fenceDragName == null) return;
        var src = (UIElement)sender;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _fenceDragName = null;
            src.ReleaseMouseCapture();
            return;
        }
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _fenceDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _fenceDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        string name = _fenceDragName;
        _fenceDragName = null;
        src.ReleaseMouseCapture();
        App.FolderLog("grip drag start: " + name);
        try
        {
            StartFenceDragFx(name, _fenceDragSource);
            if (_fenceDragSource != null) _fenceDragSource.Opacity = 0.4;   // 原组变暗 = 已被拿起
            src.GiveFeedback += FenceGrip_GiveFeedback;
            try
            {
                DragDrop.DoDragDrop(src, new DataObject("FenceGroupName", name), DragDropEffects.Move);
                App.FolderLog("grip drag end: " + name);
            }
            finally
            {
                src.GiveFeedback -= FenceGrip_GiveFeedback;
                EndFenceDragFx();
            }
        }
        catch (Exception ex)
        {
            App.FolderLog("grip drag error: " + ex.Message);
        }
        e.Handled = true;
    }

    // ---- 拖拽动效：整组快照幽灵 + 插入指示线 = 独立 Topmost 透明窗口 ----
    // 为什么不用主窗口内的 Adorner：OLE 拖拽模态循环期间主窗口的 WPF 渲染更新不生效
    // （fx: created 证明动效层已创建，但画面不动）。独立窗口内容渲染一次后固定，
    // 跟随只靠系统级窗口移动（Left/Top 赋值 = SetWindowPos），与渲染层无关。

    private void StartFenceDragFx(string groupName, Visual? snapshot)
    {
        EndFenceDragFx();   // 幂等清理
        var mouse = Mouse.PrimaryDevice.GetPosition(null);          // 相对主窗口（DIP）
        double sx = Left + mouse.X, sy = Top + mouse.Y;             // 屏幕 DIP 坐标

        _fenceGhostWin = new FenceDragGhostWindow(groupName, GroupColorOf(groupName), snapshot);
        _fenceGhostWin.Show();
        _fenceGhostWin.MoveTo(sx, sy);
        App.FolderLog($"fx: ghost shown group={groupName} snapW={(snapshot as FrameworkElement)?.ActualWidth ?? 0} " +
                      $"snapH={(snapshot as FrameworkElement)?.ActualHeight ?? 0} at={sx:F0},{sy:F0}");

        // 跟随驱动三通道（互为备份，Left/Top 赋值幂等）：
        // ① GiveFeedback：OLE 协议层回调，每次鼠标移动必然触发（不依赖 Dispatcher）；
        // ② DragOver：拖到组头上时触发（已由 drop 日志证明模态循环内工作）；
        // ③ DispatcherTimer 33ms 兜底。
    }

    private void EndFenceDragFx()
    {
        _fenceDragTimer?.Stop();
        _fenceDragTimer = null;
        if (_fenceGhostWin != null) { _fenceGhostWin.Close(); _fenceGhostWin = null; }
        if (_fenceLineWin != null) { _fenceLineWin.Close(); _fenceLineWin = null; }
        if (_fenceDragSource != null) { _fenceDragSource.Opacity = 1.0; _fenceDragSource = null; }   // 归位
    }

    /// <summary>OLE 协议层回调：每次鼠标移动必然触发（不依赖 Dispatcher 队列），驱动幽灵窗口跟随。</summary>
    private void FenceGrip_GiveFeedback(object sender, GiveFeedbackEventArgs e)
    {
        if (_fenceGhostWin != null)
        {
            var m = Mouse.PrimaryDevice.GetPosition(null);
            _fenceGhostWin.MoveTo(Left + m.X, Top + m.Y);
        }
        e.UseDefaultCursors = true;
        e.Handled = true;
    }

    private void FenceHeader_DragOver(object sender, DragEventArgs e)
    {
        if (sender is UIElement u) u.Opacity = 1.0;
        bool valid = e.Data.GetDataPresent("FenceGroupName")
            && FenceGroupNameFromSender(sender) is string t
            && HasMarkGroupNamed(t);   // 只允许拖到标记分组的标签条上
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (valid && sender is UIElement u2) u2.Opacity = 0.75;   // 高亮可放置目标
        // 跟随兜底：DragOver 时同步幽灵位置（GiveFeedback 的备份通道）
        if (_fenceGhostWin != null)
        {
            var m2 = e.GetPosition(this);
            _fenceGhostWin.MoveTo(Left + m2.X, Top + m2.Y);
        }
        // 动效：目标组标签条上/下边缘画插入指示线（上半=之前，下半=之后）
        if (valid && sender is FrameworkElement fe)
        {
            try
            {
                var origin = fe.TransformToAncestor(this).Transform(new Point(0, 0));   // 主窗口 DIP 坐标
                bool below = e.GetPosition(fe).Y > fe.ActualHeight / 2;
                double y = below ? origin.Y + fe.ActualHeight + 1 : origin.Y - 2;
                if (_fenceLineWin == null)
                {
                    _fenceLineWin = new FenceDragLineWindow();
                    _fenceLineWin.Show();
                }
                _fenceLineWin.MoveTo(Left + origin.X - 4, Top + y, fe.ActualWidth + 8);
            }
            catch { }
        }
    }

    private void FenceHeader_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is UIElement u) u.Opacity = 1.0;
        _fenceLineWin?.Close();
        _fenceLineWin = null;
    }

    private void FenceHeader_Drop(object sender, DragEventArgs e)
    {
        if (sender is UIElement u) u.Opacity = 1.0;
        // 先收动效层（含恢复源组透明度）再 Rebuild：被拖组容器即将被重建
        EndFenceDragFx();
        e.Handled = true;
        if (!e.Data.GetDataPresent("FenceGroupName")) return;
        string? dragName = e.Data.GetData("FenceGroupName") as string;
        string? targetName = FenceGroupNameFromSender(sender);
        if (string.IsNullOrEmpty(dragName) || string.IsNullOrEmpty(targetName) || dragName == targetName) return;
        if (!HasMarkGroupNamed(dragName) || !HasMarkGroupNamed(targetName)) return;

        var marks = MarkGroupsFor(_cwd);
        var drag = marks.FirstOrDefault(x => x.Name == dragName);
        if (drag == null) return;
        marks.Remove(drag);
        int insert = marks.FindIndex(x => x.Name == targetName);
        if (insert < 0) return;
        bool dropBelow = e.GetPosition((IInputElement)sender).Y > ((FrameworkElement)sender).ActualHeight / 2;
        if (dropBelow) insert++;
        marks.Insert(insert, drag);
        SaveMarkGroups(_cwd, marks);
        Rebuild();
        App.FolderLog("grip drop: " + dragName + " -> " + targetName + (dropBelow ? " (after)" : " (before)"));
    }

    // ---- 组内排序悬停菜单：鼠标悬停 ⇅ 弹出排序方式列表（当前项打勾），点选即应用 ----

    private Popup? _sortMenu;
    private string? _sortMenuGroup;
    private DispatcherTimer? _sortMenuCloseTimer;

    private void FenceSortBtn_MouseEnter(object sender, MouseEventArgs e)
    {
        string? name = FenceGroupNameFromSender(sender);
        if (string.IsNullOrEmpty(name) || !HasMarkGroupNamed(name)) return;
        CloseSortMenu();
        _sortMenuGroup = name;
        var marks = MarkGroupsFor(_cwd);
        var g = marks.FirstOrDefault(x => x.Name == name);
        string current = g?.InnerSort ?? "";

        var panel = new StackPanel();
        foreach (var (mode, label) in new[] { ("", "默认（用户排序）"), ("name", "按名称"), ("size", "按大小"), ("modified", "按修改日期") })
        {
            string mode1 = mode;
            var item = new Button
            {
                Content = (current == mode ? "✓  " : "     ") + label,
                Tag = mode1,
                FontSize = 12,
                Padding = new Thickness(10, 5, 14, 5),
                Margin = new Thickness(1),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Foreground = (Brush)FindResource("TextBrush"),
                FontWeight = current == mode ? FontWeights.SemiBold : FontWeights.Normal,
            };
            item.MouseEnter += (s, _) => CancelSortClose();   // 从 ⇅ 移入菜单：取消关闭计时
            item.Click += (s, _) => { CloseSortMenu(); ApplyFenceInnerSort(name, mode1); };   // 先收菜单再 Rebuild
            panel.Children.Add(item);
        }

        var body = new Border
        {
            Background = (Brush)FindResource("Surface2Brush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Child = panel,
        };
        body.MouseLeave += (s, _) => ScheduleSortClose();

        _sortMenu = new Popup
        {
            PlacementTarget = (UIElement)sender,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = -4,
            StaysOpen = true,          // 靠 MouseLeave 定时关闭，避免 Popup 捕获干扰
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = body,
        };
        _sortMenu.IsOpen = true;
    }

    private void FenceSortBtn_MouseLeave(object sender, MouseEventArgs e) => ScheduleSortClose();

    private void ScheduleSortClose()
    {
        _sortMenuCloseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _sortMenuCloseTimer.Tick -= SortCloseTick;
        _sortMenuCloseTimer.Tick += SortCloseTick;
        _sortMenuCloseTimer.Stop();
        _sortMenuCloseTimer.Start();
    }

    private void SortCloseTick(object? sender, EventArgs e)
    {
        _sortMenuCloseTimer?.Stop();
        CloseSortMenu();
    }

    private void CancelSortClose() => _sortMenuCloseTimer?.Stop();

    private void CloseSortMenu()
    {
        if (_sortMenu != null) { _sortMenu.IsOpen = false; _sortMenu = null; }
        _sortMenuGroup = null;
        _sortMenuCloseTimer?.Stop();
    }

    private void ApplyFenceInnerSort(string groupName, string mode)
    {
        var marks = MarkGroupsFor(_cwd);
        var g = marks.FirstOrDefault(x => x.Name == groupName);
        if (g == null) return;
        g.InnerSort = mode;
        SaveMarkGroups(_cwd, marks);
        Rebuild();
        ShowToast("组内排序：" + mode switch
        {
            "name" => "名称", "size" => "大小", "modified" => "修改日期", _ => "默认（用户排序）",
        });
    }

    private void FenceGroupRemove_Click(object sender, RoutedEventArgs e)
    {
        string? name = FenceGroupNameFromSender(sender);
        if (string.IsNullOrEmpty(name)) return;
        var marks = MarkGroupsFor(_cwd);
        if (!marks.Any(x => x.Name == name)) return;
        marks.RemoveAll(x => x.Name == name);
        SaveMarkGroups(_cwd, marks);
        Rebuild();
        ShowToast($"已解除分组「{name}」，成员回到散文件");
    }

    /// <summary>打开「新建标记分组」对话框：命名 + 选色，返回组（取消返回 null）。</summary>
    internal FolderMarkGroup? NewMarkGroupDialog()
    {
        var dlg = new MarkGroupDialog();
        dlg.Owner = this;
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.GroupName))
        {
            return new FolderMarkGroup
            {
                Name = dlg.GroupName.Trim(),
                Color = dlg.GroupColor,
                Members = new List<string>(),
            };
        }
        return null;
    }

    /// <summary>把选中的项目加入/移出标记分组并持久化（成员按 FullPath 记录，不跨文件夹）。</summary>
    internal void AssignMarkGroup(string groupName, bool add)
    {
        var marks = MarkGroupsFor(_cwd);
        var g = marks.FirstOrDefault(m => string.Equals(m.Name, groupName, StringComparison.OrdinalIgnoreCase));
        if (g == null) return;
        bool changed = false;
        foreach (var p in SelectedItemsList())
        {
            if (add)
            {
                if (!g.Members.Contains(p.FullPath, StringComparer.OrdinalIgnoreCase))
                {
                    // 顺手清掉同名的旧式文件名成员（升级为 FullPath）
                    g.Members.RemoveAll(x => !x.Contains('\\') && !x.Contains('/') &&
                        string.Equals(x, p.Name, StringComparison.OrdinalIgnoreCase));
                    g.Members.Add(p.FullPath);
                    changed = true;
                }
            }
            else if (g.Members.RemoveAll(x =>
                string.Equals(x, p.FullPath, StringComparison.OrdinalIgnoreCase) ||
                (!x.Contains('\\') && !x.Contains('/') &&
                 string.Equals(x, p.Name, StringComparison.OrdinalIgnoreCase))) > 0)
            {
                changed = true;
            }
        }
        if (!changed) return;
        SaveMarkGroups(_cwd, marks);
        Rebuild();
        ShowToast(add ? $"已把 {SelectedItemsList().Count} 项加入「{groupName}」" : $"已从「{groupName}」移除");
    }

    private void RestoreSelection()
    {
        _syncingSelection = true;
        try
        {
            FileList.SelectedItems.Clear();
            IconList.SelectedItems.Clear();
            if (_rightFileList != null) _rightFileList.SelectedItems.Clear();
            if (_rightIconList != null) _rightIconList.SelectedItems.Clear();

            if (_selected.Count > 0)
            {
                foreach (var it in _view)
                    if (_selected.Contains(it.FullPath)) ActiveList.SelectedItems.Add(it);
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        UpdateStatus();
        UpdatePreview();
        UpdateBatchBar();
        SyncChecks();
    }

    private void UpdateHeaderTexts()
    {
        if (FileList.View is not GridView gv) return;

        string Arrow(string key, string title) =>
            _state.SortKey == key ? title + (_state.SortDesc ? "  ↓" : "  ↑") : title;

        foreach (var (key, title) in new[]
                 {
                     ("name", "名称"), ("modified", "修改日期"), ("created", "创建日期"),
                     ("accessed", "访问日期"), ("taken", "拍摄日期"), ("tags", "标签"),
                     ("rating", "评级"), ("dimensions", "尺寸"), ("duration", "时长"),
                     ("authors", "作者"), ("type", "类型"), ("size", "大小"),
                 })
        {
            if (_colByKey.TryGetValue(key, out var col)) col.Header = Arrow(key, title);
        }
    }

    private void UpdateNameColumn()
    {
        if (FileList.View is not GridView gv) return;
        if (!_colByKey.TryGetValue("name", out var nameCol)) return;
        if (FileList.ActualWidth < 100) return;   // 尚未完成布局，等 SizeChanged 再算

        var visibleFixed = ColumnOrder
            .Where(k => k != "name")
            .Where(k => _colByKey.TryGetValue(k, out var c) && gv.Columns.Contains(c))
            .ToList();

        double available = Math.Max(200, FileList.ActualWidth - 22);
        double fixedW = visibleFixed.Sum(k => _colByKey[k].Width);

        // 用「用户原本的列宽」判断是否需要压缩，保证重复调用时结果稳定（不会压一下又还原）
        double preferredFixed = visibleFixed.Sum(k =>
            _colPreferred.TryGetValue(k, out var w) ? w : _colByKey[k].Width);

        if (preferredFixed + 140 > available && visibleFixed.Count > 0)
        {
            // 窄面板（如 1080 宽双栏）下按比例压缩固定列，避免最右列被裁掉
            if (!_columnsCompressed)
            {
                _colPreferred.Clear();
                foreach (var k in visibleFixed) _colPreferred[k] = _colByKey[k].Width;
                _columnsCompressed = true;
                preferredFixed = visibleFixed.Sum(k => _colPreferred[k]);
            }

            double budget = Math.Max(120, available - 140);
            double scale = preferredFixed > 0 ? budget / preferredFixed : 1;

            foreach (var k in visibleFixed)
                _colByKey[k].Width = Math.Max(46, _colPreferred[k] * scale);

            fixedW = visibleFixed.Sum(k => _colByKey[k].Width);
        }
        else if (_columnsCompressed)
        {
            // 空间恢复后还原用户原本的列宽
            foreach (var k in visibleFixed)
                if (_colPreferred.TryGetValue(k, out var w)) _colByKey[k].Width = w;
            _colPreferred.Clear();
            _columnsCompressed = false;
            fixedW = visibleFixed.Sum(k => _colByKey[k].Width);
        }

        nameCol.Width = Math.Max(140, available - fixedW);
    }

    private void UpdateStatus()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0)
        {
            SelStatsText.Text = "";
        }
        else
        {
            int folders = sel.Count(i => i.IsDir);
            int files = sel.Count(i => !i.IsDir);
            int images = sel.Count(i => !i.IsDir && IsImageExt(i.Ext));
            int videos = sel.Count(i => !i.IsDir &&
                FilterVideoExts.Contains(i.Ext, StringComparer.OrdinalIgnoreCase));

            SelStatsText.Text =
                $"{sel.Count} 个项目，{folders} 个文件夹，{files} 个文件，{images} 个图片，{videos} 个视频";
        }

        BackBtn.IsEnabled = _hi > 0;
        FwdBtn.IsEnabled = _hi >= 0 && _hi < _history.Count - 1;
        UpBtn.IsEnabled = !IsRootPath(_cwd);
    }

    private void UpdateScopeSegments()
    {
        bool toolReady = ExternalSearch.IsConfigured(_state.SearchToolPath);

        // 工具被移除/路径失效时自动回到「本层」，避免搜索范围卡在不可用状态
        if (_state.SearchScope == "tool" && !toolReady)
        {
            _state.SearchScope = "folder";
            StateStore.Save(_state);
        }

        var map = new (Button Btn, string Key)[]
        {
            (ScopeBtnFolder, "folder"),
            (ScopeBtnDeep, "deep"),
            (ScopeBtnGlobal, "global"),
            (ScopeBtnTool, "tool"),
        };
        foreach (var (btn, key) in map)
            btn.Tag = _state.SearchScope == key ? "active" : null;

        ScopeBtnTool.Content = ExternalSearch.ToolDisplayName(_state.SearchToolPath);
        ScopeBtnTool.Opacity = toolReady ? 1 : 0.55;

        UpdateSearchHint();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        ActivatePaneBySender(sender);
        if (!ReferenceEquals(sender, ActiveList)) return;

        // 多选模式：列表选中只当键盘光标用，勾选集以复选框为准，不再被列表覆盖
        if (_state.MultiSelectMode)
        {
            UpdateStatus();
            UpdatePreview();
            return;
        }

        _selected.Clear();
        foreach (var it in ActiveList.SelectedItems.OfType<FileItem>()) _selected.Add(it.FullPath);

        UpdateStatus();
        UpdatePreview();
    }

    private List<FileItem> SelectedItemsList()
        => _view.Where(i => _selected.Contains(i.FullPath)).ToList();

    // ============================================================ 多选模式
    private void MultiBtn_Click(object sender, RoutedEventArgs e)
        => SetMultiSelectMode(!_state.MultiSelectMode);

    private void SetMultiSelectMode(bool on)
    {
        _state.MultiSelectMode = on;
        _multiAnchor = -1;
        _multiCursor = -1;

        MultiBtn.Foreground = (Brush)FindResource(on ? "AccentBrush" : "TextFaintBrush");
        MultiBtn.ToolTip = on ? "退出多选模式 (Ctrl+M)" : "多选模式 (Ctrl+M)：单击勾选，批量操作";
        BatchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateBatchBar();
        SyncChecks();
        ActiveList.Focus();
    }

    /// <summary>把复选框可见性与勾选状态同步到当前视图的所有条目。</summary>
    private void SyncChecks()
    {
        bool show = _state.MultiSelectMode;
        foreach (var it in _view)
        {
            it.ShowCheck = show;
            it.Check = _selected.Contains(it.FullPath);
        }
    }

    private void UpdateBatchBar()
        => BatchCountText.Text = $"已选 {_selected.Count} 项";

    // ---- 多选模式的 Shift 锚点与键盘光标（_view 索引）
    private int _multiAnchor = -1;
    private int _multiCursor = -1;

    /// <summary>把 [from, to] 范围的条目批量勾选/取消（多选模式的 Shift 范围挑选）。</summary>
    private void MultiCheckRange(int from, int to, bool check)
    {
        if (_view.Count == 0) return;
        int a = Math.Clamp(Math.Min(from, to), 0, _view.Count - 1);
        int b = Math.Clamp(Math.Max(from, to), 0, _view.Count - 1);
        for (int i = a; i <= b; i++)
        {
            var it = _view[i];
            if (check) { if (_selected.Add(it.FullPath)) it.Check = true; }
            else if (_selected.Remove(it.FullPath)) it.Check = false;
        }
        UpdateStatus();
        UpdatePreview();
        UpdateBatchBar();
    }

    /// <summary>多选模式下的方向键导航：移动光标，Shift+方向键从锚点扩展勾选。</summary>
    private void MultiMoveCursor(Key key)
    {
        if (_view.Count == 0) return;
        int idx = _multiCursor >= 0 && _multiCursor < _view.Count ? _multiCursor : 0;
        switch (key)
        {
            case Key.Up: idx = Math.Max(0, idx - 1); break;
            case Key.Down: idx = Math.Min(_view.Count - 1, idx + 1); break;
            case Key.Home: idx = 0; break;
            case Key.End: idx = _view.Count - 1; break;
            case Key.PageUp: idx = Math.Max(0, idx - 10); break;
            case Key.PageDown: idx = Math.Min(_view.Count - 1, idx + 10); break;
        }
        _multiCursor = idx;
        var it = _view[idx];
        if (ActiveList.SelectedItem != it) ActiveList.SelectedItem = it;
        ActiveList.ScrollIntoView(it);

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _multiAnchor >= 0 && _multiAnchor < _view.Count)
            MultiCheckRange(_multiAnchor, idx, true);
        else
            _multiAnchor = idx;
    }

    /// <summary>复选框勾选/取消 → 同步到选中集。</summary>
    private void Pick_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { DataContext: FileItem it })
        {
            if (it.Check) _selected.Add(it.FullPath);
            else _selected.Remove(it.FullPath);
            UpdateStatus();
            UpdatePreview();
            UpdateBatchBar();
        }
    }

    /// <summary>拦截复选框点击冒泡，避免改变 ListBox 选中状态。</summary>
    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void BatchCopy_Click(object sender, RoutedEventArgs e) => SetClipboard(cut: false);
    private void BatchCut_Click(object sender, RoutedEventArgs e) => SetClipboard(cut: true);
    private void BatchCopyTo_Click(object sender, RoutedEventArgs e) => CopyToFolder();
    private void BatchMoveTo_Click(object sender, RoutedEventArgs e) => MoveToFolder();
    private void BatchRename_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) { ShowToast("请先勾选要重命名的项目", true); return; }
        OpenBatchRename(sel);
    }
    private void BatchDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected();
    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        _multiAnchor = -1;
        _multiCursor = -1;
        SyncSelectionVisuals();
        SyncChecks();
    }

    // ============================================================ 打开
    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ActivatePaneBySender(sender);
        if (ItemOf(e.OriginalSource) is { } it)
        {
            e.Handled = true;
            OpenItem(it);
        }
    }

    /// <summary>压缩包操作是否交给外部程序（"builtin" / 空 = 使用内置）。</summary>
    private static bool IsExternalHandler(string? handler)
        => !string.IsNullOrWhiteSpace(handler) && handler != "builtin";

    private void OpenItem(FileItem item)
    {
        // Shell 命名空间条目：回收站双击 = 还原；其它（控制面板项）走系统动词打开
        if (ShellNamespaceService.IsShellPath(item.FullPath))
        {
            if (ShellNamespaceService.IsRecycleBin(item.FullPath))
            {
                string? rerr = ShellNamespaceService.RestoreRecycleItem(item.FullPath);
                if (rerr != null) ShowToast("还原失败：" + rerr, true);
                else
                {
                    ShowToast($"已还原「{item.Name}」");
                    _ = ReloadAsync(keepSelection: false);
                }
                return;
            }
            string? oerr = ShellNamespaceService.OpenItem(item.FullPath);
            if (oerr != null) ShowToast(oerr, true);
            return;
        }

        // 压缩包内条目：进子目录或解压后打开
        if (item.ZipPath.Length > 0) { OpenZipItem(item); return; }

        if (item.IsDir) { _ = NavigateAsync(item.FullPath); return; }

        // 记录最近打开的文件（私密空间 / WebDAV 的虚拟路径不记录）
        if (!VaultService.IsVirtualPath(item.FullPath) && !WebDavService.IsDavPath(item.FullPath))
            RememberRecentFile(item.FullPath);

        // 深度加密条目：解密到临时文件再交给系统打开
        string rp = RealPath(item);

        // 双击 zip：按设置决定用内置浏览还是外部程序打开
        if (item.Ext.Equals("zip", StringComparison.OrdinalIgnoreCase))
        {
            if (IsExternalHandler(_state.ArchiveOpenHandler))
            {
                string args = ArchiveRunner.BuildArgs(_state.ArchiveOpenArgs, rp);
                if (!ArchiveRunner.Run(_state.ArchiveOpenHandler, args, out var err))
                    ShowToast("调用打开程序失败：" + err, true);
                return;
            }
            OpenZip(rp);
            return;
        }

        string? err2 = FileSystemService.Open(rp);
        if (err2 != null) ShowToast("打开失败：" + err2, true);
    }

    /// <summary>深度加密私密空间或 WebDAV 的虚拟文件 → 解密/下载到临时文件；普通文件原样返回。</summary>
    private string RealPath(FileItem item)
    {
        if (VaultService.IsVirtualPath(item.FullPath)) return VaultService.ResolveToTemp(item.FullPath);
        if (WebDavService.IsDavPath(item.FullPath)) return WebDavService.ResolveToTemp(_state, item.FullPath);
        return item.FullPath;
    }

    private static readonly HashSet<string> ExecutableExts = new(StringComparer.OrdinalIgnoreCase)
    { "exe", "msi", "bat", "cmd", "com", "ps1", "scr" };

    private static bool IsExecutable(FileItem item)
        => !item.IsDir && ExecutableExts.Contains(item.Ext);

    private static FileItem? ItemOf(object originalSource)
    {
        var cur = originalSource as DependencyObject;
        while (cur != null)
        {
            if (cur is FrameworkElement { DataContext: FileItem fi }) return fi;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    // ============================================================ 键盘
    private void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ActivatePaneBySender(sender);

        if (_renaming != null && e.OriginalSource is TextBox)
        {
            if (e.Key == Key.Enter) { e.Handled = true; CommitRename(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; CommitRename(false); }
            return;
        }

        // 多选模式：方向键移动光标，Shift+方向键从锚点扩展勾选
        if (_state.MultiSelectMode
            && e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            e.Handled = true;
            MultiMoveCursor(e.Key);
            return;
        }

        // 其余快捷键统一由 OnWindowPreviewKeyDown 按用户配置分发；Enter 打开当前项
        if (e.Key == Key.Enter)
        {
            if (ActiveList.SelectedItem is FileItem sel)
            {
                e.Handled = true;
                OpenItem(sel);
            }
        }
    }
    /// <summary>
    /// 首字母定位在窗口层接住：列表不一定有键盘焦点（启动后、点过搜索框之后），
    /// 但只要不在输入框里打字，就应该能按首字母跳转。
    /// </summary>
    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (e.Handled) return;
        if (e.OriginalSource is TextBox) return;
        if (ActiveList.Items.Count == 0) return;

        List_PreviewTextInput(this, e);
    }

    // ============================================================ 行内重命名
    private void StartRename()
    {
        if (SelectedItemsList().Any(i => i.ZipPath.Length > 0))
        {
            ShowToast("压缩包内的条目不能重命名，请先解压", true);
            return;
        }
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;
        if (sel.Count > 1) { OpenBatchRename(sel); return; }

        var item = sel[0];
        _renaming = item;
        item.EditName = item.Name;
        item.IsEditing = true;

        ActiveList.ScrollIntoView(item);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            var container = ActiveList.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
            if (container == null) return;
            var tb = FindVisualChild<TextBox>(container);
            if (tb == null) return;
            tb.Focus();
            int dot = item.IsDir ? -1 : item.Name.LastIndexOf('.');
            tb.SelectAll();
            if (dot > 0) tb.Select(0, dot);
        }), DispatcherPriority.Input);
    }

    private async void CommitRename(bool apply)
    {
        var item = _renaming;
        _renaming = null;
        if (item == null) return;

        string newName = (item.EditName ?? "").Trim();
        item.IsEditing = false;

        if (!apply || newName.Length == 0 || newName == item.Name)
        {
            Rebuild();
            return;
        }

        var (ok, errors, renamed) = FileSystemService.RenameMany(new[] { (item.FullPath, newName) }, _state);
        if (ok == 0)
        {
            ShowToast(errors.Count > 0 ? errors[0] : "重命名失败", true);
            Rebuild();
            return;
        }
        PushUndo(new UndoRename { Pairs = renamed.Select(r => (r.from, r.to)).ToList() });

        await ReloadAsync(keepSelection: false);

        var moved = _view.FirstOrDefault(i => i.Name == newName);
        if (moved != null)
        {
            _selected.Clear();
            _selected.Add(moved.FullPath);
            RestoreSelection();
            ActiveList.ScrollIntoView(moved);
        }
    }

    // ============================================================ 鼠标 / 拖动
    private void List_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ActivatePaneBySender(sender);

        // 围栏组头（≡ 把手 / ⇅ / ✕ / 组名区）按下：交给组拖拽与组管理按钮处理，
        // 绝不能落入下面的框选分支——BeginMarquee 会捕获鼠标，把组拖拽打断（1.57.2）。
        if (IsSourceWithinFenceHeader(e.OriginalSource)) return;

        if (_renaming != null)
        {
            var hit = ItemOf(e.OriginalSource);
            if (hit != _renaming) CommitRename(true);
        }

        if (sender is not UIElement el) return;

        // 多选模式：单击条目 = 切换勾选；Ctrl+点击 = 挑选；Shift+点击 = 从锚点范围勾选
        if (_state.MultiSelectMode
            && ItemOf(e.OriginalSource) is { } mi
            && (e.OriginalSource is not DependencyObject srcC
                || FindAncestor<System.Windows.Controls.CheckBox>(srcC) == null))
        {
            int idx = _view.IndexOf(mi);
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (shift && _multiAnchor >= 0 && _multiAnchor < _view.Count && idx >= 0)
            {
                MultiCheckRange(_multiAnchor, idx, true);
                _multiCursor = idx;
                if (ActiveList.SelectedItem != mi) ActiveList.SelectedItem = mi;
            }
            else
            {
                mi.Check = !mi.Check;   // notify → Pick_Changed 同步选中集与批量条
                _multiAnchor = idx;
                _multiCursor = idx;
            }
            e.Handled = true;
            return;
        }

        // 空白处按下 → 开始框选（列头与滚动条要放行，否则排序会失效）
        if (ItemOf(e.OriginalSource) == null)
        {
            if (e.OriginalSource is DependencyObject src
                && (FindAncestor<GridViewColumnHeader>(src) != null
                    || FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(src) != null))
                return;

            BeginMarquee(el, e);
            e.Handled = true;
            return;
        }

        _dragOrigin = e.GetPosition(el);
        _mayDrag = true;
    }

    private void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_marquee)
        {
            UpdateMarquee(e);
            e.Handled = true;
            return;
        }

        if (!_mayDrag || e.LeftButton != MouseButtonState.Pressed) return;
        if (sender is not UIElement el) return;

        var p = e.GetPosition(el);
        if (Math.Abs(p.X - _dragOrigin.X) < 6 && Math.Abs(p.Y - _dragOrigin.Y) < 6) return;
        if (_renaming != null) return;

        if (SelectedItemsList().Any(i => i.ZipPath.Length > 0))
        {
            ShowToast("请先解压压缩包内的文件再拖动", true);
            return;
        }

        var paths = SelectedPaths();
        if (paths.Count == 0) return;

        // 深度加密条目：拖出去的是解密后的临时副本（外部程序读不了密文 blob）
        bool dragHasVault = paths.Any(VaultService.IsVirtualPath);
        if (dragHasVault)
        {
            try
            {
                paths = paths.Select(p => VaultService.IsVirtualPath(p)
                    ? VaultService.ResolveToTemp(p) : p).ToList();
            }
            catch (Exception ex)
            {
                ShowToast("解密失败：" + ex.Message, true);
                return;
            }
        }

        _mayDrag = false;
#if DEBUG
        DragLog($"start drag {paths.Count} item(s) from ({_dragOrigin.X:0},{_dragOrigin.Y:0})");
#endif
        var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
        var result = DragDrop.DoDragDrop(el, data,
            DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
#if DEBUG
        DragLog($"drag ended effect={result}");
#endif
    }

    private string? DropTargetFolder(UIElement? list, DragEventArgs e)
    {
        if (list == null) return null;
        var pos = e.GetPosition(list);
        var hit = list.InputHitTest(pos) as DependencyObject;
        var item = hit != null ? ItemOf(hit) : null;
        if (item is { IsDir: true }) return item.FullPath;
        return _cwd;
    }

    // ============================================================ 右键菜单
    private void List_PreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        ActivatePaneBySender(sender);
        if (sender is not ListBox list) return;

        // 列头右键 → 列的显示 / 宽度 / 分组
        if (e.OriginalSource is DependencyObject hdr
            && FindAncestor<GridViewColumnHeader>(hdr) != null)
        {
            list.ContextMenu = BuildColumnMenu();
            return;
        }

        var item = ItemOf(e.OriginalSource);
        if (item != null)
        {
            if (!list.SelectedItems.Contains(item))
            {
                list.SelectedItems.Clear();
                list.SelectedItems.Add(item);
                _selected.Clear();
                _selected.Add(item.FullPath);
                UpdateStatus();
                UpdatePreview();
            }

            // 文件/文件夹：弹自绘的 Win11 风格一级菜单，底部「显示更多选项」进原生传统菜单
            list.ContextMenu = null;
            e.Handled = true;
            var paths = SelectedPaths();
            _ = Dispatcher.BeginInvoke(new Action(() => ShowWin11Menu(paths, item)),
                DispatcherPriority.ContextIdle);
        }
        else
        {
            // 空白处：同样用 Win11 风格菜单
            list.ContextMenu = null;
            e.Handled = true;
            _ = Dispatcher.BeginInvoke(new Action(ShowWin11EmptyMenu),
                DispatcherPriority.ContextIdle);
        }
    }

    /// <summary>右键文件时弹自绘的 Win11 风格一级菜单。</summary>
    private void ShowWin11Menu(IReadOnlyList<string> paths, FileItem item)
    {
        Win11ContextMenu.Show(this, BuildWin11Icons(item), BuildWin11Items(item),
            () => ShowSystemMenuCore(paths));
    }

    /// <summary>右键空白处时弹自绘的 Win11 风格一级菜单。</summary>
    private void ShowWin11EmptyMenu()
    {
        Win11ContextMenu.Show(this, BuildWin11EmptyIcons(), BuildWin11EmptyItems(),
            () => ShowSystemMenuCore(new[] { _cwd }));
    }

    private bool FileMenuOn(string key) => !_state.HiddenFileMenuItems.Contains(key);
    private bool EmptyMenuOn(string key) => !_state.HiddenEmptyMenuItems.Contains(key);

    private List<Win11IconButton> BuildWin11Icons(FileItem item)
    {
        var list = new List<Win11IconButton>();
        if (FileMenuOn("open"))
            list.Add(new() { IconKey = item.IsDir ? "Ico.Folder" : "Ico.ArrowRight", Label = "打开", Action = () => OpenItem(item) });
        if (FileMenuOn("copy"))
            list.Add(new() { IconKey = "Ico.Copy", Label = "复制", Action = () => SetClipboard(false) });
        if (FileMenuOn("cut"))
            list.Add(new() { IconKey = "Ico.Cut", Label = "剪切", Action = () => SetClipboard(true) });
        if (FileMenuOn("rename"))
            list.Add(new() { IconKey = "Ico.Wand", Label = "重命名", Action = StartRename });
        if (FileMenuOn("delete"))
            list.Add(new() { IconKey = "Ico.Trash", Label = "删除", Danger = true, Action = DeleteSelected });
        return list;
    }

    private List<Win11MenuItem> BuildWin11Items(FileItem item)
    {
        int n = _selected.Count;
        bool multi = n > 1;
        // 置顶 / 置底作用于全部选中项（框选、Ctrl 多选、多选模式勾选都算）
        var pinItems = SelectedItemsList();
        if (pinItems.Count == 0) pinItems.Add(item);
        bool allTop = pinItems.All(x =>
            _pins?.Top.Contains(x.Name, StringComparer.OrdinalIgnoreCase) == true);
        bool allBottom = pinItems.All(x =>
            _pins?.Bottom.Contains(x.Name, StringComparer.OrdinalIgnoreCase) == true);

        var blocks = new List<List<Win11MenuItem>>();

        // 回收站条目：还原 / 打开原位置
        if (ShellNamespaceService.IsRecycleBin(item.FullPath))
        {
            blocks.Add(new List<Win11MenuItem>
            {
                new()
                {
                    IconKey = "Ico.Refresh", Label = "还原到原位置",
                    Action = () =>
                    {
                        string? rerr = ShellNamespaceService.RestoreRecycleItem(item.FullPath);
                        if (rerr != null) ShowToast("还原失败：" + rerr, true);
                        else { ShowToast($"已还原「{item.Name}」"); _ = ReloadAsync(keepSelection: false); }
                    },
                },
                new()
                {
                    IconKey = "Ico.Folder", Label = "打开原位置",
                    Action = () =>
                    {
                        string? origin = ShellNamespaceService.OriginalLocationOf(item.FullPath);
                        if (!string.IsNullOrWhiteSpace(origin) && Directory.Exists(origin))
                            _ = NavigateAsync(origin);
                        else ShowToast("找不到原位置（可能已删除或不在本机）", true);
                    },
                },
            });
            return blocks.SelectMany(b => b).ToList();
        }

        // 其它 Shell 命名空间（控制面板等）：只提供「打开」，避免文件操作落到虚拟路径上
        if (InShell)
        {
            blocks.Add(new List<Win11MenuItem>
            {
                new() { IconKey = "Ico.ArrowRight", Label = "打开", Action = () => OpenItem(item) },
            });
            return blocks.SelectMany(b => b).ToList();
        }

        var b1 = new List<Win11MenuItem>();
        if (FileMenuOn("openwith") && !item.IsDir)
            b1.Add(new Win11MenuItem { IconKey = "Ico.Info", Label = "打开方式…", Action = () => OpenWith(item) });
        if (FileMenuOn("opennewwindow") && item.IsDir)
            b1.Add(new Win11MenuItem { IconKey = "Ico.ArrowRight", Label = "在新窗口中打开", Action = () => OpenInNewWindow(item.FullPath) });
        if (b1.Count > 0) blocks.Add(b1);

        var b2 = new List<Win11MenuItem>();
        if (FileMenuOn("copyto"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Copy", Label = "复制到…", Action = CopyToFolder });
        if (FileMenuOn("moveto"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Cut", Label = "移动到…", Action = MoveToFolder });
        if (FileMenuOn("copypath"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Copy", Label = multi ? "复制路径（多项）" : "复制路径", Action = CopySelectedPaths });
        if (b2.Count > 0) blocks.Add(b2);

        // 标记分组：把选中项手动圈进彩色组（成员按 FullPath 记到本文件夹名下，不跨文件夹）
        var markBlock = new List<Win11MenuItem>();
        var curMarks = MarkGroupsFor(_cwd);
        var selItems = SelectedItemsList();
        // 选中项所在的组（全部成员都属于同一组时显示「移除」）
        var hitGroup = curMarks.FirstOrDefault(g =>
            selItems.All(i => MarkHit(g, i)));
        if (hitGroup != null)
        {
            markBlock.Add(new Win11MenuItem
            {
                IconKey = "Ico.Close",
                Label = $"从「{hitGroup.Name}」移除",
                Action = () => AssignMarkGroup(hitGroup.Name, add: false),
            });
        }
        foreach (var g in curMarks)
        {
            if (g == hitGroup) continue;
            markBlock.Add(new Win11MenuItem
            {
                IconKey = "Ico.Folder",
                Label = $"加入「{g.Name}」",
                Action = () => AssignMarkGroup(g.Name, add: true),
            });
        }
        markBlock.Add(new Win11MenuItem
        {
            IconKey = "Ico.Sort",
            Label = multi ? $"新建标记分组（{selItems.Count} 项）…" : "新建标记分组…",
            Action = () =>
            {
                var g = NewMarkGroupDialog();
                if (g == null) return;
                foreach (var i in selItems)
                    if (!g.Members.Contains(i.FullPath, StringComparer.OrdinalIgnoreCase))
                        g.Members.Add(i.FullPath);
                var marks = MarkGroupsFor(_cwd);
                marks.Add(g);
                SaveMarkGroups(_cwd, marks);
                Rebuild();
                ShowToast($"已创建标记分组「{g.Name}」（{g.Members.Count} 项）");
            },
        });
        if (markBlock.Count > 0) blocks.Add(markBlock);

        var b3 = new List<Win11MenuItem>();
        if (FileMenuOn("pin"))
        {
            b3.Add(new Win11MenuItem
            {
                IconKey = "Ico.Up",
                Label = allTop ? "取消置顶"
                    : pinItems.Count > 1 ? $"置顶 {pinItems.Count} 项" : "置顶显示",
                IconBrushKey = "PinTopInkBrush",
                Action = () => SetPins(pinItems, allTop ? PinState.None : PinState.Top),
            });
            b3.Add(new Win11MenuItem
            {
                IconKey = "Ico.Down",
                Label = allBottom ? "取消置底"
                    : pinItems.Count > 1 ? $"置底 {pinItems.Count} 项" : "置底显示",
                IconBrushKey = "PinBottomInkBrush",
                Action = () => SetPins(pinItems, allBottom ? PinState.None : PinState.Bottom),
            });
        }
        if (FileMenuOn("batchrename") && multi)
            b3.Add(new Win11MenuItem { IconKey = "Ico.Wand", Label = $"批量重命名 {n} 项…", Action = StartRename });
        if (FileMenuOn("folderlock") && !multi && item.IsDir && !VaultService.IsInside(item.FullPath))
        {
            if (FolderLockService.IsEffectiveLocked(item.FullPath))
                b3.Add(new Win11MenuItem
                {
                    IconKey = "Ico.Unlock",
                    Label = "解锁文件夹…",
                    Action = () => UnlockFolderInteractive(item.FullPath),
                });
            else if (FolderLockService.IsSessionUnlocked(item.FullPath))
                b3.Add(new Win11MenuItem
                {
                    IconKey = "Ico.Lock",
                    Label = "重新锁定文件夹",
                    Action = () => RelockFolder(item),
                });
            else if (!FolderLockService.IsSensitive(item.FullPath))
                b3.Add(new Win11MenuItem
                {
                    IconKey = "Ico.Lock",
                    Label = "锁定文件夹…",
                    Action = () => LockFolder(item),
                });
        }
        if (FileMenuOn("vault") && CanMoveIntoVault())
            b3.Add(new Win11MenuItem
            {
                IconKey = "Ico.Lock",
                Label = multi ? $"移入私密空间（{n} 项）" : "移入私密空间",
                Action = MoveIntoVault,
            });
        if (b3.Count > 0) blocks.Add(b3);

        var b4 = new List<Win11MenuItem>();
        if (FileMenuOn("compress"))
            b4.Add(new Win11MenuItem { IconKey = "Ico.Layers", Label = "压缩为 ZIP", Action = CompressToZip });
        if (FileMenuOn("extract") && !multi && !item.IsDir && item.Ext.Equals("zip", StringComparison.OrdinalIgnoreCase))
            b4.Add(new Win11MenuItem { IconKey = "Ico.Layers", Label = "解压到当前文件夹", Action = () => ExtractZip(item) });
        if (b4.Count > 0) blocks.Add(b4);

        var bp = PluginMenuItems("selection");
        if (bp.Count > 0) blocks.Add(bp);

        var b5 = new List<Win11MenuItem>();
        if (!multi && !item.IsDir && !InShell && item.ZipPath.Length == 0 && FileMenuOn("metadata"))
            b5.Add(new Win11MenuItem { IconKey = "Ico.Edit", Label = "编辑元数据…", Action = () => EditMetadata(item) });
        if (FileMenuOn("properties"))
            b5.Add(new Win11MenuItem { IconKey = "Ico.Info", Label = multi ? $"查看 {n} 项属性" : "属性", Action = ShowProperties });
        if (b5.Count > 0) blocks.Add(b5);

        var list = new List<Win11MenuItem>();
        for (int i = 0; i < blocks.Count; i++)
        {
            if (i > 0) list.Add(Win11MenuItem.Sep());
            list.AddRange(blocks[i]);
        }
        return list;
    }

    private List<Win11IconButton> BuildWin11EmptyIcons()
    {
        var list = new List<Win11IconButton>();
        if (EmptyMenuOn("newbtn"))
            list.Add(new() { IconKey = "Ico.FolderPlus", Label = "新建", Action = NewFolder });
        if (EmptyMenuOn("paste"))
            list.Add(new() { IconKey = "Ico.Paste", Label = "粘贴", Action = () => PasteInto(_cwd), Enabled = ClipboardHasFiles() });
        if (EmptyMenuOn("refresh"))
            list.Add(new() { IconKey = "Ico.Refresh", Label = "刷新", Action = () => _ = ReloadAsync() });
        return list;
    }

    private List<Win11MenuItem> BuildWin11EmptyItems()
    {
        var blocks = new List<List<Win11MenuItem>>();

        // 回收站内：提供清空与刷新（文件操作菜单不适用）
        if (ShellNamespaceService.IsRecycleBin(_cwd))
        {
            blocks.Add(new List<Win11MenuItem>
            {
                new()
                {
                    IconKey = "Ico.Trash", Label = "清空回收站", Danger = true,
                    Action = () =>
                    {
                        if (!ConfirmWindow.Ask(this, "清空回收站？",
                                "回收站里的所有项目都会被永久删除，无法还原。", "", "清空回收站", danger: true))
                            return;
                        string? err = ShellNamespaceService.EmptyRecycleBin(
                            new System.Windows.Interop.WindowInteropHelper(this).Handle);
                        if (err != null) ShowToast(err, true);
                        else { ShowToast("回收站已清空"); _ = ReloadAsync(keepSelection: false); }
                    },
                },
                new()
                {
                    IconKey = "Ico.Refresh", Label = "刷新",
                    Action = () => _ = ReloadAsync(keepSelection: false),
                },
            });
            return blocks.SelectMany(b => b).ToList();
        }

        // 其它 Shell 命名空间：只提供刷新
        if (InShell)
        {
            blocks.Add(new List<Win11MenuItem>
            {
                new()
                {
                    IconKey = "Ico.Refresh", Label = "刷新",
                    Action = () => _ = ReloadAsync(keepSelection: false),
                },
            });
            return blocks.SelectMany(b => b).ToList();
        }

        var b1 = new List<Win11MenuItem>();
        if (EmptyMenuOn("newfolder"))
            b1.Add(new Win11MenuItem { IconKey = "Ico.FolderPlus", Label = "新建文件夹", Action = NewFolder });
        if (EmptyMenuOn("newtext"))
        {
            foreach (var t in ShellNew.Types.Take(6))
            {
                var type = t;
                b1.Add(new Win11MenuItem
                {
                    IconKey = "Ico.Page",
                    Label = "新建 " + type.DisplayName,
                    Gesture = type.Extension,
                    Action = () => NewFileOfType(type),
                });
            }
        }
        if (EmptyMenuOn("paste"))
            b1.Add(new Win11MenuItem { IconKey = "Ico.Paste", Label = "粘贴", Action = () => PasteInto(_cwd), Enabled = ClipboardHasFiles() });
        if (EmptyMenuOn("undo"))
            b1.Add(new Win11MenuItem { IconKey = "Ico.Back", Label = "撤销", Action = UndoLast, Gesture = "Ctrl+Z", Enabled = _undo.Count > 0 });
        if (b1.Count > 0) blocks.Add(b1);

        var b2 = new List<Win11MenuItem>();
        if (EmptyMenuOn("refresh"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Refresh", Label = "刷新", Action = () => _ = ReloadAsync() });
        if (EmptyMenuOn("selectall"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Check", Label = "全选", Action = () => ActiveList.SelectAll() });
        if (EmptyMenuOn("invert"))
            b2.Add(new Win11MenuItem { IconKey = "Ico.Check", Label = "反向选择", Action = InvertSelection });
        if (b2.Count > 0) blocks.Add(b2);

        var b3 = new List<Win11MenuItem>();
        if (InZip && EmptyMenuOn("extractall"))
            b3.Add(new Win11MenuItem
            {
                IconKey = "Ico.Layers",
                Label = $"解压全部到「{Path.GetFileNameWithoutExtension(_zipPath)}」",
                Action = ExtractWholeZip,
            });
        if (EmptyMenuOn("favorite"))
            b3.Add(new Win11MenuItem { IconKey = "Ico.Star", Label = IsCurrentFavorite() ? "从收藏中移除" : "把当前文件夹加入收藏", Action = ToggleFavorite });
        if (EmptyMenuOn("reveal"))
            b3.Add(new Win11MenuItem { IconKey = "Ico.Folder", Label = "在资源管理器中显示", Action = () => FileSystemService.RevealInExplorer(_cwd) });
        if (EmptyMenuOn("properties"))
            b3.Add(new Win11MenuItem { IconKey = "Ico.Info", Label = "属性", Action = () => ShowNativeProperties(_cwd) });
        if (b3.Count > 0) blocks.Add(b3);

        var bp = PluginMenuItems("background");
        if (bp.Count > 0) blocks.Add(bp);

        var list = new List<Win11MenuItem>();
        for (int i = 0; i < blocks.Count; i++)
        {
            if (i > 0) list.Add(Win11MenuItem.Sep());
            list.AddRange(blocks[i]);
        }
        return list;
    }

    private ContextMenu NewMenu() => new()
    {
        PlacementTarget = ActiveList,
        Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
    };

    private MenuItem Mi(string header, string? iconKey, Action action, string? gesture = null,
        bool danger = false, bool enabled = true, string? iconBrush = null)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled };
        if (iconKey != null)
        {
            mi.Icon = new ShapePath
            {
                Data = (Geometry)FindResource(iconKey),
                Stretch = Stretch.Uniform,
                Width = 14,
                Height = 14,
                StrokeThickness = 1.6,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stroke = iconBrush != null ? (Brush)FindResource(iconBrush)
                    : danger ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("TextDimBrush"),
            };
        }
        if (danger) mi.Foreground = (Brush)FindResource("DangerBrush");
        mi.Click += (_, _) => action();
        return mi;
    }

    /// <summary>低频的「系统操作」收纳进一个子菜单，主菜单更短。</summary>
    private MenuItem MoreSubmenu(FileItem item, bool multi)
    {
        var sub = new MenuItem
        {
            Header = "更多",
            Icon = new ShapePath
            {
                Data = (Geometry)FindResource("Ico.Monitor"),
                Stretch = Stretch.Uniform,
                Width = 14,
                Height = 14,
                StrokeThickness = 1.6,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stroke = (Brush)FindResource("TextDimBrush"),
            },
        };

        sub.Items.Add(Mi("在资源管理器中显示", "Ico.Folder",
            () => FileSystemService.RevealInExplorer(item.FullPath)));
        if (!multi)
            sub.Items.Add(Mi("创建快捷方式", "Ico.ArrowRight", CreateShortcut));
        if (!multi && IsExecutable(item))
            sub.Items.Add(Mi("以管理员身份运行", "Ico.Monitor", () =>
            {
                if (!Native.RunAs(item.FullPath)) ShowToast("无法以管理员身份运行", true);
            }));
        if (!multi && item.Ext.Equals("exe", StringComparison.OrdinalIgnoreCase))
            sub.Items.Add(Mi("固定到开始菜单", "Ico.Pin", () =>
            {
                if (!Native.PinToStart(item.FullPath)) ShowToast("固定失败（可能已固定）", true);
            }));

        return sub;
    }

    // ============================================================ 系统右键菜单
    private void ShowSystemMenuForSelection()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        ShowSystemMenu(paths);
    }

    private void ShowSystemMenu(IReadOnlyList<string> paths)
    {
        // 关键：不能在 WPF 菜单项的 Click 事件里同步弹第二个模态菜单
        // （WPF ContextMenu 还没关闭，又进 Win32 菜单的消息循环，两个循环嵌套会导致卡死）。
        // 先捕获路径，延迟到菜单完全关闭、消息循环空闲后再弹。
        var captured = paths.ToList();
        _ = Dispatcher.BeginInvoke(new Action(() => ShowSystemMenuCore(captured)),
            DispatcherPriority.ContextIdle);
    }

    private void ShowSystemMenuCore(IReadOnlyList<string> paths)
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

        bool executed = SystemContextMenu.Show(helper.Handle, paths);
        if (executed) _ = ReloadAllAsync();   // 第三方扩展可能改动文件（解压/删除/改名等）
    }

    private ContextMenu BuildItemMenu(FileItem item)
    {
        if (item.ZipPath.Length > 0) return BuildZipEntryMenu(item);
        var menu = NewMenu();
        int n = _selected.Count;
        bool multi = n > 1;

        menu.Items.Add(Mi(item.IsDir ? "打开" : "打开（默认程序）",
            item.IsDir ? "Ico.Folder" : "Ico.ArrowRight", () => OpenItem(item)));
        if (!item.IsDir)
            menu.Items.Add(Mi("打开方式…", "Ico.Info", () => OpenWith(item)));
        if (item.IsDir)
            menu.Items.Add(Mi("在新窗口中打开", "Ico.ArrowRight", () => OpenInNewWindow(item.FullPath)));
        menu.Items.Add(Mi("系统菜单（含已安装软件）", "Ico.Monitor", ShowSystemMenuForSelection));
        menu.Items.Add(new Separator());

        menu.Items.Add(Mi(multi ? $"批量重命名 {n} 项…" : "重命名", "Ico.Wand", StartRename, "F2"));
        menu.Items.Add(Mi("复制", "Ico.Copy", () => SetClipboard(false), "Ctrl+C"));
        menu.Items.Add(Mi("剪切", "Ico.Cut", () => SetClipboard(true), "Ctrl+X"));
        menu.Items.Add(Mi("粘贴", "Ico.Paste", () => PasteInto(item.FullPath), "Ctrl+V",
            false, item.IsDir && ClipboardHasFiles()));
        menu.Items.Add(Mi(multi ? "复制路径（多项）" : "复制路径", "Ico.Copy", CopySelectedPaths));
        menu.Items.Add(Mi("复制到…", "Ico.Copy", CopyToFolder));
        menu.Items.Add(Mi("移动到…", "Ico.Cut", MoveToFolder));
        menu.Items.Add(new Separator());

        bool isTop = _pins?.Top.Contains(item.Name, StringComparer.OrdinalIgnoreCase) == true;
        bool isBottom = _pins?.Bottom.Contains(item.Name, StringComparer.OrdinalIgnoreCase) == true;

        menu.Items.Add(Mi(isTop ? "取消置顶" : "置顶显示", "Ico.Up",
            () => SetPin(item, isTop ? PinState.None : PinState.Top), iconBrush: "PinTopInkBrush"));
        menu.Items.Add(Mi(isBottom ? "取消置底" : "置底显示", "Ico.Down",
            () => SetPin(item, isBottom ? PinState.None : PinState.Bottom), iconBrush: "PinBottomInkBrush"));
        menu.Items.Add(new Separator());

        menu.Items.Add(Mi("压缩为 ZIP", "Ico.Layers", CompressToZip));
        if (!multi && !item.IsDir && item.Ext.Equals("zip", StringComparison.OrdinalIgnoreCase))
            menu.Items.Add(Mi("解压到当前文件夹", "Ico.Layers", () => ExtractZip(item)));
        menu.Items.Add(new Separator());

        menu.Items.Add(MoreSubmenu(item, multi));
        menu.Items.Add(Mi(multi ? $"查看 {n} 项属性" : "属性", "Ico.Info", ShowProperties, "Alt+Enter"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi(multi ? $"删除 {n} 项" : "删除", "Ico.Trash", DeleteSelected, "Del", danger: true));
        menu.Items.Add(Mi(multi ? $"永久删除 {n} 项" : "永久删除", "Ico.Trash", DeletePermanent, "Shift+Del", danger: true));

        return menu;
    }

    // ============================================================ 元数据编辑
    private async void EditMetadata(FileItem item)
    {
        string rp = RealPath(item);
        if (!System.IO.File.Exists(rp))
        {
            ShowToast("文件不存在或尚未就绪", true);
            return;
        }

        var meta = await ShellProps.ReadMetaAsync(rp);
        var dlg = new MetaEditWindow(
            rp,
            meta?.Title ?? "",
            meta?.Tags ?? "",
            meta?.Rating ?? 0) { Owner = this };

        if (dlg.ShowDialog() != true) return;

        item.MetaLoaded = false;
        ShowToast("元数据已保存");
        var fresh = await ShellProps.ReadMetaAsync(rp);
        if (fresh != null)
        {
            ApplyMeta(item, fresh);
            item.MetaLoaded = true;
        }
        StateStore.Save(_state);
    }

    // ============================================================ 属性
    private void ShowProperties()
    {
        var sel = SelectedItemsList();

        if (sel.Count == 0)
        {
            ShowNativeProperties(_cwd);
            return;
        }

        if (sel.Count == 1)
        {
            ShowNativeProperties(sel[0].FullPath);
            return;
        }

        // 多选：系统属性表不支持多个对象，给一个汇总
        var files = sel.Where(i => !i.IsDir).ToList();
        var dirs = sel.Where(i => i.IsDir).ToList();
        long size = files.Sum(f => f.Size);

        var exts = files.Select(f => f.Ext).Where(e => e.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string type = files.Count == 0
            ? "文件夹"
            : exts.Count == 1 ? IconCache.TypeName(false, exts[0]) : "多个类型";

        var parents = sel.Select(i => Path.GetDirectoryName(i.FullPath) ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string location = parents.Count == 1 ? parents[0] : "多个位置";

        string names = string.Join("\n", sel.Take(6).Select(i => i.Name));
        if (sel.Count > 6) names += $"\n…等 {sel.Count} 项";

        InfoWindow.Show(this, "属性", $"{sel.Count} 个项目", new (string, string)[]
        {
            ("类型", type),
            ("大小", $"{Format.Size(size)}  ·  {size:N0} 字节"),
            ("包含", $"{files.Count} 个文件，{dirs.Count} 个文件夹"),
            ("位置", location),
            ("项目", names),
        });
    }

    private void ShowNativeProperties(string path)
    {
        // 深度加密条目没有真实文件，原生属性框打不开
        if (VaultService.IsVirtualPath(path))
        {
            ShowToast("深度加密文件的详细信息见预览面板");
            return;
        }
        if (!Native.ShowProperties(this, path))
            ShowToast("无法打开属性对话框", true);
    }

    // ============================================================ 文件操作
    private List<string> SelectedPaths()
        => _view.Where(i => _selected.Contains(i.FullPath)).Select(i => i.FullPath).ToList();

    private void PasteInto(string dest)
    {
        if (InShell) { ShowToast("回收站等系统位置不支持粘贴", true); return; }
        if (!Directory.Exists(dest)) { ShowToast("目标不是文件夹", true); return; }

        var (paths, cut) = ReadClipboardFiles();
        if (paths.Count == 0) { ShowToast("剪贴板里没有文件", true); return; }

        // 同名冲突：替换 / 跳过 / 保留两者（本批全部适用）
        var policy = FileSystemService.ConflictAction.KeepBoth;
        var conflicts = FindConflicts(paths, dest);
        if (conflicts.Count > 0)
        {
            string detail = string.Join("\n", conflicts.Take(6).Select(p => Path.GetFileName(p.TrimEnd('\\'))));
            if (conflicts.Count > 6) detail += $"\n…等 {conflicts.Count} 项";

            var choice = ConfirmWindow.AskThree(this,
                "目标位置已有同名项目",
                $"{conflicts.Count} 项与「{FolderLabel(dest)}」中的现有项目同名，选择处理方式（本批全部适用）：",
                detail, "替换", "跳过", "保留两者");

            if (choice == ConfirmWindow.ConfirmChoice.None) return;   // 取消整个粘贴
            policy = choice == ConfirmWindow.ConfirmChoice.Ok
                ? FileSystemService.ConflictAction.Replace
                : choice == ConfirmWindow.ConfirmChoice.Middle
                    ? FileSystemService.ConflictAction.Skip
                    : FileSystemService.ConflictAction.KeepBoth;
        }

        EnqueueTransfer(paths, dest, cut, policy);
    }

    /// <summary>找出会与目标目录现有项目同名的源路径。</summary>
    private static List<string> FindConflicts(IEnumerable<string> paths, string dest)
    {
        var list = new List<string>();
        foreach (var p in paths)
        {
            string name = Path.GetFileName(p.TrimEnd('\\'));
            if (name.Length == 0) continue;
            string t = Path.Combine(dest, name);
            if (File.Exists(t) || Directory.Exists(t)) list.Add(p);
        }
        return list;
    }

    /// <summary>
    /// 统一的复制/移动入口：先检测同名冲突并询问策略（本批全部适用），
    /// 再交给后台队列执行（带进度与取消）。
    /// </summary>
    private void StartTransfer(List<string> paths, string dest, bool cut)
    {
        if (paths.Count == 0) return;
        if (!Directory.Exists(dest)) { ShowToast("目标不是文件夹", true); return; }

        var policy = FileSystemService.ConflictAction.KeepBoth;
        var conflicts = FindConflicts(paths, dest);
        if (conflicts.Count > 0)
        {
            string detail = string.Join("\n", conflicts.Take(6).Select(p => Path.GetFileName(p.TrimEnd('\\'))));
            if (conflicts.Count > 6) detail += $"\n…等 {conflicts.Count} 项";

            var choice = ConfirmWindow.AskThree(this,
                "目标位置已有同名项目",
                $"{conflicts.Count} 项与「{FolderLabel(dest)}」中的现有项目同名，选择处理方式（本批全部适用）：",
                detail, "替换", "跳过", "保留两者");

            if (choice == ConfirmWindow.ConfirmChoice.None) return;   // 取消整个操作
            policy = choice == ConfirmWindow.ConfirmChoice.Ok
                ? FileSystemService.ConflictAction.Replace
                : choice == ConfirmWindow.ConfirmChoice.Middle
                    ? FileSystemService.ConflictAction.Skip
                    : FileSystemService.ConflictAction.KeepBoth;
        }

        EnqueueTransfer(paths, dest, cut, policy);
    }

    /// <summary>把一批传输交给后台队列（不询问，直接按给定策略执行）。</summary>
    private void EnqueueTransfer(List<string> paths, string dest, bool cut,
        FileSystemService.ConflictAction policy)
    {
        string label = FolderLabel(dest);
        TransferCenter.Enqueue(this, new TransferCenter.Job
        {
            Paths = paths,
            Dest = dest,
            Cut = cut,
            State = _state,
            Conflict = policy,
            DestLabel = label,
            Completed = r => Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (r.Ok > 0)
                {
                    ShowToast(cut
                        ? $"已移动 {r.Ok} 项到「{label}」"
                        : $"已复制 {r.Ok} 项到「{label}」");
                    PushUndo(cut
                        ? new UndoMove { Pairs = r.Done.Select(d => (d.From, d.To)).ToList() }
                        : new UndoCreate { Label = "复制", Paths = r.Done.Select(d => d.To).ToList() });
                }
                if (r.Errors.Count > 0) ShowToast(r.Errors[0], true);
                await ReloadAllAsync();
            })),
        });
    }

    private void MoveFiles(IEnumerable<string> files, string dest)
        => StartTransfer(files.ToList(), dest, cut: true);

    private void DeleteSelected()
    {
        if (InShell) { ShowToast("回收站等系统位置请在系统资源管理器中操作", true); return; }
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;

        // 深度加密条目：永久删除（不进回收站——回收站会暴露原文件名）
        var vaultPaths = sel.Where(i => VaultService.IsVirtualPath(i.FullPath))
                            .Select(i => i.FullPath).ToList();
        if (vaultPaths.Count > 0)
        {
            string vDetail = string.Join("\n", vaultPaths.Take(6).Select(Path.GetFileName));
            if (vaultPaths.Count > 6) vDetail += $"\n…等 {vaultPaths.Count} 项";

            if (!ConfirmWindow.Ask(this, "从私密空间删除这些项目？",
                    "深度加密文件将永久删除，不会进回收站。", vDetail, "永久删除", danger: true))
                return;

            try { VaultService.DeleteVirtual(vaultPaths); }
            catch (Exception ex) { ShowToast("删除失败：" + ex.Message, true); return; }
            ShowToast($"已永久删除 {vaultPaths.Count} 项");

            sel = sel.Where(i => !VaultService.IsVirtualPath(i.FullPath)).ToList();
            if (sel.Count == 0) { _ = ReloadAsync(keepSelection: false); return; }
        }

        // WebDAV 远端条目：DELETE 永久删除
        var davPaths = sel.Where(i => WebDavService.IsDavPath(i.FullPath))
                          .Select(i => i.FullPath).ToList();
        if (davPaths.Count > 0)
        {
            string dDetail = string.Join("\n", davPaths.Take(6).Select(p => p.Substring(WebDavService.Scheme.Length)));
            if (davPaths.Count > 6) dDetail += $"\n…等 {davPaths.Count} 项";

            if (!ConfirmWindow.Ask(this, "从网盘删除这些项目？",
                    "将永久删除远端文件，不会进回收站。", dDetail, "永久删除", danger: true))
                return;

            try
            {
                foreach (var p in davPaths) WebDavService.Delete(_state, p);
            }
            catch (Exception ex)
            {
                ShowToast("删除失败：" + ex.Message, true);
                return;
            }
            ShowToast($"已永久删除 {davPaths.Count} 项");

            sel = sel.Where(i => !WebDavService.IsDavPath(i.FullPath)).ToList();
            if (sel.Count == 0) { _ = ReloadAsync(keepSelection: false); return; }
        }

        var safe = new List<string>();
        var blocked = new List<string>();
        foreach (var it in sel)
        {
            if (it.ZipPath.Length > 0) { blocked.Add(it.Name); continue; }
            string p = it.FullPath.TrimEnd('\\');
            if (p.Length <= 2 || IsRootPath(p)) { blocked.Add(it.Name); continue; }
            if (string.Equals(p, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    StringComparison.OrdinalIgnoreCase)) { blocked.Add(it.Name); continue; }
            if (string.Equals(p, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    StringComparison.OrdinalIgnoreCase)) { blocked.Add(it.Name); continue; }
            safe.Add(it.FullPath);
        }

        if (safe.Count == 0)
        {
            ShowToast("出于安全考虑，不能删除该位置", true);
            return;
        }

        string detail = string.Join("\n", safe.Take(6).Select(Path.GetFileName));
        if (safe.Count > 6) detail += $"\n…等 {safe.Count} 项";

        if (!ConfirmWindow.Ask(this, "删除这些项目？",
                "将移到回收站，之后可以随时还原。", detail, "移到回收站", danger: true))
            return;

        string? err = Native.Recycle(safe);
        if (err != null) { ShowToast(err, true); return; }

        PushUndo(new UndoDelete { Paths = safe.ToList() });
        ShowToast($"已移到回收站（{safe.Count} 项）· Ctrl+Z 可还原");
        if (blocked.Count > 0) ShowToast($"已跳过受保护的位置：{blocked[0]}", true);
        _ = ReloadAsync(keepSelection: false);
    }

    private async void NewFolder()
    {
        // 深度加密的私密空间根目录是加密仓库，不支持新建文件夹
        if (VaultService.IsVaultRoot(_cwd))
        {
            ShowToast("深度加密模式下不支持新建文件夹，请先把文件移入私密空间", true);
            return;
        }

        // WebDAV 远端：MKCOL
        if (WebDavService.IsDavPath(_cwd))
        {
            string davName = "新建文件夹";
            try
            {
                WebDavService.Mkdir(_state, _cwd, davName);
            }
            catch (Exception ex)
            {
                ShowToast("新建失败：" + ex.Message, true);
                return;
            }
            await ReloadAsync(keepSelection: false);
            ShowToast("已在网盘新建文件夹");
            return;
        }

        string name = "新建文件夹";
        int i = 2;
        while (Directory.Exists(Path.Combine(_cwd, name)) || File.Exists(Path.Combine(_cwd, name)))
            name = $"新建文件夹 ({i++})";

        string createdPath = Path.Combine(_cwd, name);
        try
        {
            Directory.CreateDirectory(createdPath);
        }
        catch (Exception ex)
        {
            ShowToast("新建失败：" + ex.Message, true);
            return;
        }
        PushUndo(new UndoCreate { Paths = new List<string> { createdPath } });

        await ReloadAsync(keepSelection: false);
        var created = _view.FirstOrDefault(x => x.Name == name);
        if (created != null)
        {
            _selected.Clear();
            _selected.Add(created.FullPath);
            RestoreSelection();
            ActiveList.ScrollIntoView(created);
            StartRename();
        }
    }

    private void SetPin(FileItem item, PinState target) => SetPins(new[] { item }, target);

    /// <summary>批量置顶 / 置底 / 取消固定：一次写入并只重建一次列表。</summary>
    private void SetPins(IReadOnlyCollection<FileItem> items, PinState target)
    {
        if (items.Count == 0) return;

        string key = StateStore.FolderKey(_cwd);
        if (!_state.Pins.TryGetValue(key, out var conf))
        {
            conf = new PinConfig();
            _state.Pins[key] = conf;
        }

        foreach (var item in items)
        {
            conf.Top.RemoveAll(n => string.Equals(n, item.Name, StringComparison.OrdinalIgnoreCase));
            conf.Bottom.RemoveAll(n => string.Equals(n, item.Name, StringComparison.OrdinalIgnoreCase));

            if (target == PinState.Top) conf.Top.Add(item.Name);
            else if (target == PinState.Bottom) conf.Bottom.Add(item.Name);
        }

        if (conf.IsEmpty) _state.Pins.Remove(key);
        StateStore.Save(_state);

        _pins = GetPins(_cwd);
        Rebuild();

        string action = target switch
        {
            PinState.Top => "已置顶",
            PinState.Bottom => "已置底",
            _ => "已取消固定",
        };
        ShowToast(items.Count == 1
            ? $"「{items.First().Name}」{action}"
            : $"{items.Count} 项{action}");
    }

    private bool IsCurrentFavorite()
        => _state.Favorites.Any(f => string.Equals(f.Path.TrimEnd('\\'), _cwd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    private void ToggleFavorite()
    {
        var existing = _state.Favorites.FirstOrDefault(
            f => string.Equals(f.Path.TrimEnd('\\'), _cwd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            _state.Favorites.Remove(existing);
            ShowToast("已从收藏移除");
        }
        else
        {
            _state.Favorites.Add(new FavoriteEntry
            {
                Name = Path.GetFileName(_cwd.TrimEnd('\\')) is { Length: > 0 } n ? n : _cwd,
                Path = _cwd,
            });
            ShowToast("已加入收藏");
        }

        StateStore.Save(_state);
        FavList.ItemsSource = null;
        FavList.ItemsSource = _state.Favorites;
        FavEmpty.Visibility = _state.Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ============================================================ 搜索
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_titleSearchSyncing && TitleSearchBox != null
            && !string.Equals(TitleSearchBox.Text, SearchBox.Text, StringComparison.Ordinal))
        {
            _titleSearchSyncing = true;
            try { TitleSearchBox.Text = SearchBox.Text; }
            finally { _titleSearchSyncing = false; }
        }

        UpdateSearchHint();
        _filter = SearchBox.Text.Trim();

        if (_state.SearchScope == "folder")
        {
            // 大目录边打字边全量重排会卡，稍等片刻再过滤；小目录保持即时
            if (_filter.Length == 0 || _all.Count <= 2500) { Rebuild(); return; }
            DebounceLocalFilter();
            return;
        }
        DebounceSearch();
    }

    /// <summary>标题栏快速搜索：与工具栏搜索框双向同步，过滤/深搜行为完全一致。</summary>
    private void TitleSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TitleSearchHint != null)
            TitleSearchHint.Visibility = string.IsNullOrEmpty(TitleSearchBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;

        if (_titleSearchSyncing) return;

        _titleSearchSyncing = true;
        try
        {
            SearchBox.Text = TitleSearchBox.Text;
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }
        finally { _titleSearchSyncing = false; }
    }

    private void TitleSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TitleSearchBox.Clear();
            ActiveList.Focus();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ActiveList.Focus();
        }
    }

    /// <summary>工具栏上的搜索范围分段按钮。</summary>
    private void ScopeSeg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.CommandParameter is string key) SetSearchScope(key);
    }

    // ============================================================ 搜索筛选 / 历史

    private static readonly string[] FilterImageExts = { "jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff", "heic", "raw" };
    private static readonly string[] FilterVideoExts = { "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "ts" };
    private static readonly string[] FilterAudioExts = { "mp3", "flac", "wav", "aac", "ogg", "m4a", "wma", "ape", "opus" };
    private static readonly string[] FilterDocExts =
    {
        "txt", "md", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv",
        "rtf", "odt", "ods", "odp", "epub", "json", "xml", "html", "htm", "log",
    };
    private static readonly string[] FilterArchiveExts = { "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso" };

    /// <summary>当前搜索结果是否满足类型 / 日期 / 大小筛选。</summary>
    private bool MatchSearchFilter(FileItem it)
    {
        switch (_state.SearchTypeFilter)
        {
            case "folder":
                if (!it.IsDir) return false;
                break;
            case "image":
                if (it.IsDir || !FilterImageExts.Contains(it.Ext, StringComparer.OrdinalIgnoreCase)) return false;
                break;
            case "video":
                if (it.IsDir || !FilterVideoExts.Contains(it.Ext, StringComparer.OrdinalIgnoreCase)) return false;
                break;
            case "audio":
                if (it.IsDir || !FilterAudioExts.Contains(it.Ext, StringComparer.OrdinalIgnoreCase)) return false;
                break;
            case "document":
                if (it.IsDir || !FilterDocExts.Contains(it.Ext, StringComparer.OrdinalIgnoreCase)) return false;
                break;
            case "archive":
                if (it.IsDir || !FilterArchiveExts.Contains(it.Ext, StringComparer.OrdinalIgnoreCase)) return false;
                break;
        }

        if (_state.SearchDateFilter is not ("any" or ""))
        {
            var now = DateTime.Now;
            bool ok = _state.SearchDateFilter switch
            {
                "today" => it.Modified.Date == now.Date,
                "7d" => (now - it.Modified).TotalDays <= 7,
                "30d" => (now - it.Modified).TotalDays <= 30,
                "year" => it.Modified.Year == now.Year,
                _ => true,
            };
            if (!ok) return false;
        }

        if (_state.SearchSizeFilter is not ("any" or "") && !it.IsDir)
        {
            bool ok = _state.SearchSizeFilter switch
            {
                "small" => it.Size < 1024L * 1024,
                "medium" => it.Size >= 1024L * 1024 && it.Size < 100L * 1024 * 1024,
                "large" => it.Size >= 100L * 1024 * 1024,
                _ => true,
            };
            if (!ok) return false;
        }

        return true;
    }

    private bool HasSearchFilter =>
        _state.SearchTypeFilter is not ("any" or "")
        || _state.SearchDateFilter is not ("any" or "")
        || _state.SearchSizeFilter is not ("any" or "");

    /// <summary>搜索框右侧按钮：筛选菜单 + 最近搜索。</summary>
    private void SearchFilter_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SearchFilterBtn, Placement = PlacementMode.Bottom };

        var typeMenu = new MenuItem { Header = "类型" };
        foreach (var (key, label) in new[]
                 {
                     ("any", "全部类型"), ("folder", "文件夹"), ("document", "文档"),
                     ("image", "图片"), ("video", "视频"), ("audio", "音频"), ("archive", "压缩包"),
                 })
        {
            string k = key;
            typeMenu.Items.Add(Mi((_state.SearchTypeFilter == k ? "●  " : "    ") + label, null,
                () => { _state.SearchTypeFilter = k; ApplySearchFilterChange(); }));
        }
        menu.Items.Add(typeMenu);

        var dateMenu = new MenuItem { Header = "修改日期" };
        foreach (var (key, label) in new[]
                 {
                     ("any", "不限"), ("today", "今天"), ("7d", "最近 7 天"),
                     ("30d", "最近 30 天"), ("year", "今年"),
                 })
        {
            string k = key;
            dateMenu.Items.Add(Mi((_state.SearchDateFilter == k ? "●  " : "    ") + label, null,
                () => { _state.SearchDateFilter = k; ApplySearchFilterChange(); }));
        }
        menu.Items.Add(dateMenu);

        var sizeMenu = new MenuItem { Header = "大小" };
        foreach (var (key, label) in new[]
                 {
                     ("any", "不限"), ("small", "小于 1 MB"),
                     ("medium", "1 – 100 MB"), ("large", "大于 100 MB"),
                 })
        {
            string k = key;
            sizeMenu.Items.Add(Mi((_state.SearchSizeFilter == k ? "●  " : "    ") + label, null,
                () => { _state.SearchSizeFilter = k; ApplySearchFilterChange(); }));
        }
        menu.Items.Add(sizeMenu);

        if (HasSearchFilter)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("清除全部筛选", "Ico.Close", () =>
            {
                _state.SearchTypeFilter = "any";
                _state.SearchDateFilter = "any";
                _state.SearchSizeFilter = "any";
                ApplySearchFilterChange();
            }));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("保存当前搜索", "Ico.Check", SaveCurrentSearch,
            enabled: SearchBox.Text.Trim().Length > 0 || HasSearchFilter));

        if (_state.SavedSearches.Count > 0)
        {
            var savedMenu = new MenuItem { Header = "已保存的搜索" };
            foreach (var entry in _state.SavedSearches)
            {
                var saved = entry;
                savedMenu.Items.Add(Mi(saved.Name, "Ico.Search", () => ApplySavedSearch(saved)));
            }
            savedMenu.Items.Add(new Separator());
            savedMenu.Items.Add(Mi("清空已保存搜索", "Ico.Trash", () =>
            {
                _state.SavedSearches.Clear();
                StateStore.Save(_state);
                ShowToast("已清空保存的搜索");
            }));
            menu.Items.Add(savedMenu);
        }

        if (_state.SearchHistory.Count > 0)
        {
            menu.Items.Add(new Separator());
            var histMenu = new MenuItem { Header = "最近搜索" };
            foreach (var q in _state.SearchHistory.Take(8))
            {
                string query = q;
                histMenu.Items.Add(Mi(query, "Ico.Search", () =>
                {
                    SearchBox.Text = query;
                    SearchBox.CaretIndex = query.Length;
                    SearchBox.Focus();
                }));
            }
            histMenu.Items.Add(new Separator());
            histMenu.Items.Add(Mi("清空搜索历史", "Ico.Trash", () =>
            {
                _state.SearchHistory.Clear();
                StateStore.Save(_state);
                ShowToast("搜索历史已清空");
            }));
            menu.Items.Add(histMenu);
        }

        menu.IsOpen = true;
    }

    /// <summary>把当前关键词与筛选条件保存为可重用的搜索。</summary>
    private void SaveCurrentSearch()
    {
        string query = SearchBox.Text.Trim();
        var saved = new SavedSearch
        {
            Name = BuildSavedSearchName(query),
            Query = query,
            Type = _state.SearchTypeFilter,
            Date = _state.SearchDateFilter,
            Size = _state.SearchSizeFilter,
            Scope = _state.SearchScope,
        };

        _state.SavedSearches.RemoveAll(s =>
            string.Equals(s.Query, saved.Query, StringComparison.OrdinalIgnoreCase)
            && s.Type == saved.Type && s.Date == saved.Date && s.Size == saved.Size
            && s.Scope == saved.Scope);
        _state.SavedSearches.Insert(0, saved);
        if (_state.SavedSearches.Count > 12)
            _state.SavedSearches.RemoveRange(12, _state.SavedSearches.Count - 12);

        StateStore.Save(_state);
        ShowToast($"已保存搜索：{saved.Name}");
    }

    private string BuildSavedSearchName(string query)
    {
        var parts = new List<string>();
        if (query.Length > 0) parts.Add($"“{query}”");
        parts.Add(_state.SearchTypeFilter switch
        {
            "folder" => "文件夹", "document" => "文档", "image" => "图片",
            "video" => "视频", "audio" => "音频", "archive" => "压缩包",
            _ => "全部类型",
        });
        parts.Add(_state.SearchDateFilter switch
        {
            "today" => "今天", "7d" => "7 天内", "30d" => "30 天内", "year" => "今年",
            _ => "不限日期",
        });
        parts.Add(_state.SearchSizeFilter switch
        {
            "small" => "<1MB", "medium" => "1-100MB", "large" => ">100MB",
            _ => "不限大小",
        });
        return string.Join(" · ", parts);
    }

    /// <summary>应用一条保存的搜索（恢复关键词、筛选与范围）。</summary>
    private void ApplySavedSearch(SavedSearch saved)
    {
        SearchBox.Text = saved.Query ?? "";
        SearchBox.CaretIndex = SearchBox.Text.Length;

        _state.SearchTypeFilter = saved.Type;
        _state.SearchDateFilter = saved.Date;
        _state.SearchSizeFilter = saved.Size;

        string scope = saved.Scope;
        if (scope == "tool" && !ExternalSearch.IsConfigured(_state.SearchToolPath)) scope = "folder";
        _state.SearchScope = scope is "deep" or "global" or "tool" ? scope : "folder";

        StateStore.Save(_state);
        UpdateScopeSegments();
        ApplyColumnState();
        UpdateSearchHint();

        _filter = SearchBox.Text.Trim();
        _deepResults = null;
        _deepTimer?.Stop();
        _filterTimer?.Stop();
        if (_state.SearchScope == "folder") Rebuild();
        else _ = RunSearch();

        SearchBox.Focus();
        ShowToast($"已应用搜索：{saved.Name}");
    }

    private void ApplySearchFilterChange()
    {
        StateStore.Save(_state);
        UpdateSearchHint();
        if (_deepMode) { _ = RunSearch(); return; }
        Rebuild();
    }

    /// <summary>把成功搜索过的关键词记入历史（去重、上限 20）。</summary>
    private void RememberSearch(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        _state.SearchHistory.RemoveAll(q => string.Equals(q, query, StringComparison.OrdinalIgnoreCase));
        _state.SearchHistory.Insert(0, query);
        if (_state.SearchHistory.Count > 20)
            _state.SearchHistory.RemoveRange(20, _state.SearchHistory.Count - 20);
    }

    private void SetSearchScope(string key)
    {
        if (key == "tool" && !ExternalSearch.IsConfigured(_state.SearchToolPath))
        {
            ShowToast("未配置外部搜索工具：设置 → 浏览 → 外部搜索工具（如 Everything 的 es.exe）", true);
            return;
        }

        _state.SearchScope = key;
        StateStore.Save(_state);

        UpdateScopeSegments();
        ApplyColumnState();       // 全盘 / 外部工具模式才显示「位置」列

        _deepTimer?.Stop();
        _filterTimer?.Stop();
        _searchCts?.Cancel();
        _deepResults = null;
        _filter = SearchBox.Text.Trim();

        if (key == "folder") { Rebuild(); return; }
        if (_filter.Length == 0) { Rebuild(); ShowToast("输入关键词后开始搜索"); return; }
        DebounceSearch();
    }

    private DispatcherTimer? _deepTimer;
    private DispatcherTimer? _filterTimer;
    private CancellationTokenSource? _searchCts;

    private void DebounceSearch()
    {
        _deepTimer?.Stop();
        _deepTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(_state.SearchScope == "tool" ? 450 : 360),
        };
        _deepTimer.Tick += (_, _) =>
        {
            _deepTimer?.Stop();
            _ = RunSearch();
        };
        _deepTimer.Start();
    }

    private void DebounceLocalFilter()
    {
        _filterTimer?.Stop();
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer?.Stop();
            Rebuild();
        };
        _filterTimer.Start();
    }

    private async Task RunSearch()
    {
        string q = SearchBox.Text.Trim();
        if (!_deepMode) return;

        if (q.Length == 0)
        {
            _searchCts?.Cancel();
            _deepResults = null;
            Rebuild();
            return;
        }

        _searchCts?.Cancel();      // 取消上一次搜索，避免旧结果覆盖新结果
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        LoadingChip.Visibility = Visibility.Visible;

        try
        {
            List<FileItem> res;
            var swSearch = System.Diagnostics.Stopwatch.StartNew();
            int limit = Math.Clamp(_state.SearchLimit, 10, 5000);

            if (_state.SearchScope == "tool")
            {
                if (!ExternalSearch.IsConfigured(_state.SearchToolPath))
                {
                    ShowToast("未配置外部搜索工具", true);
                    return;
                }

                try
                {
                    res = await Task.Run(() => ExternalSearch.Query(
                        _state.SearchToolPath, _state.SearchToolArgs, q, _cwd,
                        limit, Math.Clamp(_state.SearchTimeoutMs, 1000, 60000), cts.Token), cts.Token);
                    _deepResultsSource = ExternalSearch.ToolDisplayName(_state.SearchToolPath);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // 外部工具失败：按用户设置决定回退内部搜索还是直接报错
                    if (!_state.SearchFallback) throw;
                    ShowToast($"外部工具调用失败（{ex.Message}），已改用内部搜索", true);
                    res = await Task.Run(() => FileSystemService.Search(
                        _cwd, q, 3000, limit, cts.Token), cts.Token);
                    _deepResultsSource = "内部搜索";
                }
#if DEBUG
                DragLog($"tool search \"{q}\" -> {res.Count} 条 in {swSearch.ElapsedMilliseconds}ms");
#endif
            }
            else if (_state.SearchScope == "global")
            {
                var indexed = await Task.Run(() => GlobalSearch.Query(q, limit, cts.Token), cts.Token);
#if DEBUG
                DragLog($"global search \"{q}\" -> {(indexed == null ? "null(索引不可用)" : indexed.Count + " 条")} in {swSearch.ElapsedMilliseconds}ms");
#endif
                if (cts.IsCancellationRequested) return;

                if (indexed != null)
                {
                    res = indexed;
                    _deepResultsSource = "索引";
                }
                else
                {
                    ShowToast("系统搜索索引不可用，改为直接扫描（较慢）", true);
                    res = await Task.Run(() => GlobalSearch.ScanFallback(q, 8000, limit, cts.Token), cts.Token);
                    _deepResultsSource = "扫描";
                }
            }
            else
            {
                res = await Task.Run(() => FileSystemService.Search(_cwd, q, 3000, limit, cts.Token), cts.Token);
                _deepResultsSource = "子目录";
#if DEBUG
                DragLog($"deep search \"{q}\" -> {res.Count} 条 in {swSearch.ElapsedMilliseconds}ms");
#endif
            }

            if (cts.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;

            // 类型 / 修改日期 / 大小筛选 + 记录搜索历史
            if (HasSearchFilter) res = res.Where(MatchSearchFilter).ToList();
            RememberSearch(q);

            _deepResults = res;
            _filter = "";
            Rebuild();
            ShowToast(res.Count == 0
                ? $"没有找到「{q}」"
                : $"搜索（{_deepResultsSource}）：{res.Count} 个结果");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast("搜索失败：" + ex.Message, true); }
        finally
        {
            if (ReferenceEquals(_searchCts, cts)) LoadingChip.Visibility = Visibility.Collapsed;
        }
    }

    // ============================================================ 排序
    private void SortBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = SortBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        void AddSort(string key, string label)
        {
            string mark = _state.SortKey == key ? (_state.SortDesc ? "  ↓" : "  ↑") : "";
            menu.Items.Add(Mi(label + mark, "Ico.Sort", () =>
            {
                if (_state.SortKey == key) _state.SortDesc = !_state.SortDesc;
                else { _state.SortKey = key; _state.SortDesc = false; }
                StateStore.Save(_state);
                Rebuild();
            }));
        }

        AddSort("name", "名称");
        AddSort("modified", "修改日期");
        AddSort("created", "创建日期");
        AddSort("accessed", "访问日期");
        AddSort("type", "类型");
        AddSort("size", "大小");
        menu.Items.Add(new Separator());
        menu.Items.Add(ViewSubmenu());
        menu.Items.Add(Mi((_state.ShowHidden ? "✓  " : "") + "显示隐藏文件", "Ico.Info", () =>
        {
            _state.ShowHidden = !_state.ShowHidden;
            StateStore.Save(_state);
            _ = NavigateAsync(_cwd, push: false);
        }));
        menu.Items.Add(Mi((_state.ShowExtensions ? "✓  " : "") + "显示文件扩展名", "Ico.Page", () =>
        {
            _state.ShowExtensions = !_state.ShowExtensions;
            StateStore.Save(_state);
            _ = NavigateAsync(_cwd, push: false);
        }));
        menu.Items.Add(Mi((_state.ShowSuperHidden ? "✓  " : "") + "显示受保护的操作系统文件", "Ico.Shield", () =>
        {
            _state.ShowSuperHidden = !_state.ShowSuperHidden;
            StateStore.Save(_state);
            _ = NavigateAsync(_cwd, push: false);
        }));

        menu.IsOpen = true;
    }

    // ============================================================ 批量重命名
    private async void OpenBatchRename(List<FileItem> targets)
    {
        var dlg = new BatchRenameWindow(targets, _all.Select(i => i.Name)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            ShowToast($"已重命名 {dlg.RenamedCount} 项");
            if (dlg.RenamedPairs.Count > 0)
                PushUndo(new UndoRename { Pairs = dlg.RenamedPairs.ToList() });
            await ReloadAsync(keepSelection: false);
        }
    }

    // ============================================================ 提示
    private Border? _toast;
    private DispatcherTimer? _toastTimer;

    private void ShowToast(string message, bool error = false)
    {
        if (error) AddNotice(new AppNotice(DateTime.Now, "提示", message, message));
        if (Content is not Grid root) return;

        // 复用同一个 toast 边框：新提示直接替换旧的，右下角不会堆叠
        if (_toast == null)
        {
            _toast = new Border
            {
                Background = (Brush)FindResource("Surface2Brush"),
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 8, 14, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 58),
                Child = new TextBlock { FontSize = 12 },
            };
            _toast.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Opacity = 0.32,
                Color = Colors.Black,
            };
            root.Children.Add(_toast);
        }

        var text = (TextBlock)_toast.Child;
        text.Text = message;
        text.Foreground = error ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("TextBrush");
        _toast.Opacity = 1;
        _toast.BeginAnimation(OpacityProperty, null);   // 取消上一次的淡出动画

        // 成功提示短一些，错误提示稍长，保证能读完
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(error ? 2000 : 1400),
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            _toastTimer = null;

            var fade = new System.Windows.Media.Animation.DoubleAnimation(
                1, 0, TimeSpan.FromMilliseconds(200));
            fade.Completed += (_, _) =>
            {
                if (_toast != null) root.Children.Remove(_toast);
                _toast = null;
            };
            if (_toast != null) _toast.BeginAnimation(OpacityProperty, fade);
        };
        _toastTimer.Start();
    }

    // ============================================================ 通知状态面板（错误/重要事件实时入列）

    private readonly System.Collections.ObjectModel.ObservableCollection<NoticeRow> _notices = new();
    private int _unreadNotices;
    private Popup? _notifPopup;

    /// <summary>订阅全局异常/状态源（App.LogError、ShowToast(error)），调度到 UI 线程入列。</summary>
    private void InitNoticeCenter()
    {
        App.NoticePosted += n => Dispatcher.InvokeAsync(() => AddNotice(n));
    }

    private void AddNotice(AppNotice n)
    {
        var detail = n.Detail;
        _notices.Insert(0, new NoticeRow(
            n.Time.ToString("HH:mm:ss"),
            n.Message,
            n.Kind + (detail.Length > 0 ? " · 点击条目复制详情" : ""),
            detail,
            new CopyNoticeCommand(this, n.Detail)));
        if (_notices.Count > 200) _notices.RemoveAt(_notices.Count - 1);   // 只保留最近 200 条

        if (_notifPopup == null || !_notifPopup.IsOpen)
        {
            _unreadNotices++;
            NotifBadgeText.Text = _unreadNotices > 99 ? "99+" : _unreadNotices.ToString();
            NotifBadge.Visibility = Visibility.Visible;
        }
    }

    private void NotifBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_notifPopup != null && _notifPopup.IsOpen)
        {
            _notifPopup.IsOpen = false;
            _notifPopup = null;
            return;
        }

        _unreadNotices = 0;
        NotifBadge.Visibility = Visibility.Collapsed;

        var list = new ItemsControl { ItemsSource = _notices };
        list.ItemTemplate = (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <Border Background="Transparent" CornerRadius="6" Padding="10,7" Margin="1,0"
                        ToolTip="点击复制详情">
                    <Border.InputBindings>
                        <MouseBinding Gesture="LeftClick" Command="{Binding CopyCmd}" />
                    </Border.InputBindings>
                    <Border.Style>
                        <Style TargetType="Border">
                            <Style.Triggers>
                                <Trigger Property="IsMouseOver" Value="True">
                                    <Setter Property="Background" Value="{DynamicResource HoverBrush}" />
                                </Trigger>
                            </Style.Triggers>
                        </Style>
                    </Border.Style>
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto" />
                            <ColumnDefinition Width="*" />
                        </Grid.ColumnDefinitions>
                        <TextBlock Text="{Binding TimeText}" FontSize="10.5" Foreground="{DynamicResource TextFaintBrush}"
                                   Margin="0,0,10,0" VerticalAlignment="Top" />
                        <StackPanel Grid.Column="1">
                            <TextBlock Text="{Binding Title}" FontSize="12" TextWrapping="Wrap"
                                       Foreground="{DynamicResource TextBrush}" />
                            <TextBlock Text="{Binding KindText}" FontSize="10" Margin="0,3,0,0"
                                       Foreground="{DynamicResource TextFaintBrush}" />
                        </StackPanel>
                    </Grid>
                </Border>
            </DataTemplate>
            """);

        var scroll = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 330,
        };

        var clearBtn = new Button
        {
            Content = "清空",
            Style = (Style)FindResource("GhostButton"),
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5,
        };
        clearBtn.Click += (_, _) => { _notices.Clear(); };

        var logBtn = new Button
        {
            Content = "打开日志目录",
            Style = (Style)FindResource("GhostButton"),
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5,
            Margin = new Thickness(8, 0, 0, 0),
        };
        logBtn.Click += (_, _) =>
        {
            try
            {
                var log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff_error.log");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetTempPath());
                if (!System.IO.File.Exists(log)) System.IO.File.WriteAllText(log, "");
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + log + "\"");
            }
            catch (Exception ex) { ShowToast("打开日志目录失败：" + ex.Message, true); }
        };

        var closeBtn = new Button
        {
            Content = "关闭",
            Style = (Style)FindResource("GhostButton"),
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5,
            Margin = new Thickness(8, 0, 0, 0),
        };
        closeBtn.Click += (_, _) => { _notifPopup!.IsOpen = false; _notifPopup = null; };

        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(4, 0, 4, 8),
            Children = { clearBtn, logBtn, closeBtn },
        };

        var body = new StackPanel { Children = { head, scroll } };
        var border = new Border
        {
            Background = (Brush)FindResource("Surface2Brush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8),
            Width = 470,
            Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18, ShadowDepth = 2, Opacity = 0.35, Color = Colors.Black,
            },
        };

        _notifPopup = new Popup
        {
            PlacementTarget = NotifBtn,
            Placement = PlacementMode.Top,
            StaysOpen = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = border,
        };
        _notifPopup.IsOpen = true;
    }

    private sealed record NoticeRow(string TimeText, string Title, string KindText, string Detail, ICommand CopyCmd);

    /// <summary>点击通知条目复制详情到剪贴板。</summary>
    private sealed class CopyNoticeCommand(MainWindow owner, string text) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => !string.IsNullOrEmpty(text);
        public void Execute(object? parameter)
        {
            try { Clipboard.SetText(text); owner.ShowToast("已复制通知详情"); }
            catch { }
        }
    }

#if DEBUG
    internal static void DragLog(string msg)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff_drag.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
        }
        catch { }
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var fs = System.IO.File.OpenRead(path);
            fs.ReadByte();
            return true;
        }
        catch
        {
            return false;
        }
    }
#endif

    // ============================================================ 视觉树辅助
    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var cur = start;
        while (cur != null)
        {
            if (cur is T t) return t;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            var deeper = FindVisualChild<T>(child);
            if (deeper != null) return deeper;
        }
        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var d in FindVisualChildren<T>(child)) yield return d;
        }
    }
}
