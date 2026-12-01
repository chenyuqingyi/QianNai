using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FileFlow.Models;
using FileFlow.Services;
using Microsoft.Win32;

namespace FileFlow.Views;

public partial class SettingsWindow : Window
{
    private readonly AppState _state;
    private readonly List<(CheckBox Box, string Key, bool IsFile)> _checks = new();
    private Action? _onSaved;
    private Action<string>? _onThemeChange;   // 主题即时切换回调

    // 云盘 / NAS 位置：编辑期间用临时副本，点「确定」才写回（取消不生效）
    private List<FavoriteEntry> _netLocs = new();

    // 三类压缩包操作当前选择的程序（"builtin" 或外部程序路径）
    private string _openHandler = "builtin";
    private string _extractHandler = "builtin";
    private string _compressHandler = "builtin";

    // 界面字体（空 = 默认）
    private string _fontFamily = "";

    private readonly List<DetectedTool> _detected = new();

    private sealed record DetectedTool(string Name, string Path, string OpenArgs, string ExtractArgs, string CompressArgs);

    // 常见解压软件：注册表 App Paths 键名 + 兜底路径 + 三类操作的默认参数
    private static readonly (string Name, string Exe, string[] Paths, string OpenArgs, string ExtractArgs, string CompressArgs)[] KnownTools =
    {
        ("Bandizip", "Bandizip.exe", new[]
        {
            @"C:\Program Files\Bandizip\Bandizip.exe",
            @"C:\Program Files (x86)\Bandizip\Bandizip.exe",
            @"D:\Bandizip\Bandizip.exe",
        }, "{archive}", "x -o:{dest} {archive}", "c -o:{archive} {files}"),
        ("7-Zip", "7z.exe", new[]
        {
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe",
        }, "{archive}", "x {archive} -o{dest}", "a {archive} {files}"),
        ("WinRAR", "WinRAR.exe", new[]
        {
            @"C:\Program Files\WinRAR\WinRAR.exe",
            @"C:\Program Files (x86)\WinRAR\WinRAR.exe",
        }, "{archive}", "x {archive} {dest}", "a {archive} {files}"),
    };

    public SettingsWindow(AppState state)
    {
        InitializeComponent();
        _state = state;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null) return;
            if (e.OriginalSource is DependencyObject d2 && FindAncestor<TextBox>(d2) != null) return;
            if (e.OriginalSource is DependencyObject d3 && FindAncestor<CheckBox>(d3) != null) return;
            try { DragMove(); } catch { }
        };

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        PreviewKeyDown += ShortcutCapture_PreviewKeyDown;

        LoadAllSettings();
        BuildShortcutRows();
    }

    // ============================================================ 快捷键自定义

    private string? _capturingShortcut;
    private readonly Dictionary<string, Button> _shortcutButtons = new();
    private readonly Dictionary<string, TextBlock> _shortcutWarnings = new();

    private void BuildShortcutRows()
    {
        if (ShortcutList == null) return;

        ShortcutList.Children.Clear();
        _shortcutButtons.Clear();
        _shortcutWarnings.Clear();

        string group = "";
        foreach (var action in ShortcutCatalog.All)
        {
            if (action.Group != group)
            {
                group = action.Group;
                ShortcutList.Children.Add(new TextBlock
                {
                    Text = group,
                    Style = (Style)FindResource("SectionLabel"),
                    Margin = new Thickness(0, 14, 0, 6),
                });
            }

            var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = action.Label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

            var warning = new TextBlock
            {
                Text = "已被其他程序占用，可能无法触发",
                FontSize = 10.5,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
            };
            warning.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

            var labelStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(label);
            labelStack.Children.Add(warning);
            Grid.SetColumn(labelStack, 0);
            row.Children.Add(labelStack);
            _shortcutWarnings[action.Id] = warning;

            var btn = new Button
            {
                Content = ShortcutCatalog.Display(ShortcutCatalog.Get(_state, action.Id)),
                Style = (Style)FindResource("SelectorButton"),
                Height = 28,
                MinWidth = 168,
                Tag = action.Id,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            btn.Click += ShortcutCapture_Click;
            Grid.SetColumn(btn, 1);
            row.Children.Add(btn);

            _shortcutButtons[action.Id] = btn;
            ShortcutList.Children.Add(row);
        }

        RefreshShortcutWarnings();
    }

    private void ShortcutCapture_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;

        _capturingShortcut = id;
        RefreshShortcutButtons();
        btn.Content = "请按下新快捷键…";
        btn.Focus();
    }

    private void RefreshShortcutButtons()
    {
        foreach (var (id, btn) in _shortcutButtons)
            btn.Content = ShortcutCatalog.Display(ShortcutCatalog.Get(_state, id));
    }

    /// <summary>检测当前绑定是否被其他程序注册为系统级热键，并在设置页标出。</summary>
    private void RefreshShortcutWarnings()
    {
        if (ShortcutConflictSummary == null) return;

        int occupied = 0;
        string firstOccupied = "";
        foreach (var action in ShortcutCatalog.All)
        {
            string gesture = ShortcutCatalog.Get(_state, action.Id);
            bool isOccupied = gesture.Length > 0 && HotkeyConflictService.IsOccupied(gesture);
            if (isOccupied)
            {
                occupied++;
                if (firstOccupied.Length == 0)
                    firstOccupied = $"{action.Label} {ShortcutCatalog.Display(gesture)}";
            }

            if (_shortcutWarnings.TryGetValue(action.Id, out var warning))
                warning.Visibility = isOccupied ? Visibility.Visible : Visibility.Collapsed;

            if (_shortcutButtons.TryGetValue(action.Id, out var btn))
                btn.ToolTip = isOccupied
                    ? "该组合已被其他程序注册为系统级热键，按下时可能不会进入本应用"
                    : null;
        }

        if (occupied > 0)
        {
            ShortcutConflictSummary.Text =
                $"检测到 {occupied} 个快捷键已被其他程序占用（如 {firstOccupied}），这些组合可能无法在应用内触发；仍可保存，建议改绑。";
            ShortcutConflictSummary.Visibility = Visibility.Visible;
        }
        else
        {
            ShortcutConflictSummary.Text = "";
            ShortcutConflictSummary.Visibility = Visibility.Collapsed;
        }
    }

    private void ShortcutCapture_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingShortcut == null) return;

        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            _capturingShortcut = null;
            RefreshShortcutButtons();
            return;
        }

        if (e.Key is Key.Back or Key.Delete)
        {
            ShortcutCatalog.Assign(_state, _capturingShortcut, "");
            _capturingShortcut = null;
            RefreshShortcutButtons();
            RefreshShortcutWarnings();
            return;
        }

        string gesture = GestureOfSettings(e);
        if (gesture.Length == 0) return;   // 只按了修饰键，继续等待

        ShortcutCatalog.Assign(_state, _capturingShortcut, gesture);
        _capturingShortcut = null;
        RefreshShortcutButtons();
        RefreshShortcutWarnings();
    }

    private static string GestureOfSettings(KeyEventArgs e)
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

    private void ShortcutsReset_Click(object sender, RoutedEventArgs e)
    {
        _state.Shortcuts.Clear();
        _capturingShortcut = null;
        RefreshShortcutButtons();
        RefreshShortcutWarnings();
    }

    // ============================================================ 主题切换（顶部三态）

    private void ThemeSeg_Click(object sender, RoutedEventArgs e)
    {
        string mode = sender == ThemeBtnLight ? "light"
            : sender == ThemeBtnDark ? "dark" : "system";
        UpdateThemeSeg(mode);
        _state.Theme = mode;
        StateStore.Save(_state);
        _onThemeChange?.Invoke(mode);
    }

    private void UpdateThemeSeg(string mode)
    {
        ThemeBtnLight.Tag = mode == "light" ? "active" : null;
        ThemeBtnDark.Tag = mode == "dark" ? "active" : null;
        ThemeBtnSystem.Tag = mode == "system" ? "active" : null;
    }

    // ============================================================ 分类导航

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        var map = new (Button Nav, StackPanel Page)[]
        {
            (NavAppearance, PageAppearance),
            (NavSidebar, PageSidebar),
            (NavStartup, PageStartup),
            (NavBrowse, PageBrowse),
            (NavShortcuts, PageShortcuts),
            (NavArchive, PageArchive),
            (NavExtensions, PageExtensions),
            (NavTakeover, PageTakeover),
            (NavNet, PageNet),
            (NavAbout, PageAbout),
        };

        foreach (var (nav, page) in map)
        {
            bool active = ReferenceEquals(nav, btn);
            nav.Tag = active ? "active" : null;
            if (active)
            {
                page.Visibility = Visibility.Visible;
                // 切换淡入（克制：180ms）
                page.Opacity = 0;
                var anim = new DoubleAnimation(1, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                };
                page.BeginAnimation(UIElement.OpacityProperty, anim);
            }
            else
            {
                page.Visibility = Visibility.Collapsed;
                page.Opacity = 1;
            }
        }
    }

    /// <summary>跳到指定分类页（0 外观与预览 / 1 侧栏 / 2 启动 / 3 浏览与搜索 / 4 快捷键 / 5 压缩解压 / 6 菜单与插件 / 7 系统集成 / 8 网络位置 / 9 关于更新）。</summary>
    public void GotoPage(int index)
    {
        var navs = new[] { NavAppearance, NavSidebar, NavStartup, NavBrowse, NavShortcuts, NavArchive, NavExtensions, NavTakeover, NavNet, NavAbout };
        if (index >= 0 && index < navs.Length)
            Nav_Click(navs[index], new RoutedEventArgs());
    }

    // ============================================================ 加载

    private void LoadAllSettings()
    {
        // 主题（顶部三态切换器，即时生效）
        UpdateThemeSeg(_state.Theme);

        // 关于 / 更新
        VersionText.Text = "当前版本 " + UpdateService.CurrentVersionText;
        UpdateSourceBox.Text = _state.UpdateSource ?? "";
        UpdateAutoCheck.IsChecked = _state.UpdateCheckEnabled;
        UpdateAutoInstallCheck.IsChecked = _state.AutoInstallUpdates;

        // 外观
        ViewList.IsChecked = _state.View == "list";
        ViewTiles.IsChecked = _state.View == "tiles";
        ViewIcons.IsChecked = _state.View == "icons";
        ViewDetails.IsChecked = _state.View is not ("list" or "icons" or "tiles");

        double tile = AppState.NormalizeIconTile(_state.IconTile);
        Tile16.IsChecked = Math.Abs(tile - 16) < 1;
        Tile48.IsChecked = Math.Abs(tile - 48) < 1;
        Tile96.IsChecked = Math.Abs(tile - 96) < 1;
        Tile256.IsChecked = Math.Abs(tile - 256) < 1;

        // 界面字体
        _fontFamily = _state.FontFamily ?? "";
        FontBtn.Content = FontLabel(_fontFamily);

        // 标题栏
        TitleBarSearchCheck.IsChecked = _state.TitleBarSearch;
        TitleBarThemeCheck.IsChecked = _state.TitleBarTheme;
        TitleBarSettingsCheck.IsChecked = _state.TitleBarSettings;

        // 启动
        AutoStartCheck.IsChecked = _state.AutoStart;
        StartMinimizedCheck.IsChecked = _state.StartMinimized;
        string priority = AutoStartService.NormalizePriority(_state.ProcessPriority);
        PriorityNormal.IsChecked = priority == "normal";
        PriorityHigh.IsChecked = priority == "high";
        PriorityAbove.IsChecked = priority == "above";

        // 系统外壳以注册表为准（可能被系统策略或其他工具改动过）
        bool shellReplaced = ShellReplacementService.IsFileFlowShell();
        ReplaceExplorerCheck.IsChecked = shellReplaced;
        ShellStatusText.Text = shellReplaced
            ? "当前外壳：千奈资源管理喵（下次登录时由本程序替代资源管理器启动）"
            : "当前外壳：Windows 资源管理器（explorer.exe）";

        // 浏览
        ShowHiddenCheck.IsChecked = _state.ShowHidden;
        ShowSuperHiddenCheck.IsChecked = _state.ShowSuperHidden;
        ShowExtensionsCheck.IsChecked = _state.ShowExtensions;
        ShowRecentCheck.IsChecked = _state.ShowRecent;
        VaultLockStartCheck.IsChecked = _state.VaultLockOnStart;

        // 侧栏
        ShowQuickAccessCheck.IsChecked = _state.ShowQuickAccess;
        ShowVaultCheck.IsChecked = _state.ShowVaultSection;
        ShowFavoritesCheck.IsChecked = _state.ShowFavoritesSection;
        ShowNetworkCheck.IsChecked = _state.ShowNetworkSection;
        ShowFolderTreeCheck.IsChecked = _state.ShowFolderTreeSection;
        ShowSystemCheck.IsChecked = _state.ShowSystemLocations;
        ShowDrivesCheck.IsChecked = _state.ShowDrivesSection;

        int recentLimit = Math.Clamp(_state.RecentLimit, 5, 100);
        RecentLimit5.IsChecked = recentLimit == 5;
        RecentLimit10.IsChecked = recentLimit == 10;
        RecentLimit20.IsChecked = recentLimit == 20;
        RecentLimit30.IsChecked = recentLimit == 30;
        RecentLimit50.IsChecked = recentLimit == 50;
        RecentLimit100.IsChecked = recentLimit == 100;
        if (recentLimit is not (5 or 10 or 20 or 30 or 50 or 100))
            RecentLimit20.IsChecked = true;

        int idle = Math.Clamp(_state.VaultIdleMinutes, 1, 720);
        VaultIdle5.IsChecked = idle <= 7;
        VaultIdle10.IsChecked = idle > 7 && idle <= 12;
        VaultIdle15.IsChecked = idle > 12 && idle <= 22;
        VaultIdle30.IsChecked = idle > 22 && idle <= 45;
        VaultIdle60.IsChecked = idle > 45 && idle <= 90;
        VaultIdle120.IsChecked = idle > 90;

        bool deep = VaultService.Created
            ? VaultService.Mode == "deep"
            : _state.VaultCryptoMode == "deep";
        VaultModeDeep.IsChecked = deep;
        VaultModeShallow.IsChecked = !deep;

        // 云盘 / NAS：编辑临时副本，确定时才写回
        _netLocs = _state.NetworkLocations.Select(f => new FavoriteEntry { Name = f.Name, Path = f.Path, Id = f.Id, User = f.User, EncryptedPassword = f.EncryptedPassword }).ToList();
        RefreshNetLocs();
        RefreshAListStatus();

        SortModified.IsChecked = _state.SortKey == "modified";
        SortType.IsChecked = _state.SortKey == "type";
        SortSize.IsChecked = _state.SortKey == "size";
        SortName.IsChecked = _state.SortKey is not ("modified" or "type" or "size");

        SortDescR.IsChecked = _state.SortDesc;
        SortAsc.IsChecked = !_state.SortDesc;

        GroupType.IsChecked = _state.GroupBy == "type";
        GroupDate.IsChecked = _state.GroupBy == "date";
        GroupSize.IsChecked = _state.GroupBy == "size";
        GroupNone.IsChecked = _state.GroupBy is not ("type" or "date" or "size");

        ScopeDeep.IsChecked = _state.SearchScope == "deep";
        ScopeGlobal.IsChecked = _state.SearchScope == "global";
        ScopeTool.IsChecked = _state.SearchScope == "tool";
        ScopeFolder.IsChecked = _state.SearchScope is not ("deep" or "global" or "tool");

        SearchToolBox.Text = _state.SearchToolPath;
        SearchToolArgsBox.Text = string.IsNullOrWhiteSpace(_state.SearchToolArgs)
            ? "-n {limit} -utf8 {query}" : _state.SearchToolArgs;
        SearchLimitBox.Text = _state.SearchLimit.ToString();
        SearchTimeoutBox.Text = (_state.SearchTimeoutMs / 1000.0).ToString("0.#");
        SearchFallbackCheck.IsChecked = _state.SearchFallback;

        // 预览
        ShowPreviewCheck.IsChecked = _state.ShowPreview;
        PreviewWidthBox.Text = ((int)_state.PreviewWidth).ToString();

        // 压缩 / 解压
        DetectTools();
        LoadArchiveConfig();

        // 右键菜单
        BuildMenuChecks();

        // 插件
        PluginRootText.Text = PluginService.Root;
        PluginSampleText.Text = PluginSampleJson;
        BuildPluginList();

        // 系统接管
        TakeoverCheck.IsChecked = _state.TakeoverDialogs;
        FolderOpenCheck.IsChecked = _state.FolderOpenHandler;
        CloseToTrayCheck.IsChecked = _state.CloseToTray;
        UpdateTakeoverStatus();
    }

    private void CloseToTrayCheck_Click(object sender, RoutedEventArgs e)
    {
        _state.CloseToTray = CloseToTrayCheck.IsChecked == true;
        StateStore.Save(_state);
    }

    private void FolderOpenCheck_Click(object sender, RoutedEventArgs e)
    {
        (Owner as MainWindow)?.ApplyFolderOpenHandler(FolderOpenCheck.IsChecked == true);
        FolderOpenCheck.IsChecked = _state.FolderOpenHandler;
        UpdateTakeoverStatus();
    }

    // ============================================================ 系统接管

    private void TakeoverCheck_Click(object sender, RoutedEventArgs e)
    {
        bool on = TakeoverCheck.IsChecked == true;
        (Owner as MainWindow)?.ApplyTakeover(on);
        UpdateTakeoverStatus();
    }

    private void TakeoverStop_Click(object sender, RoutedEventArgs e)
    {
        TakeoverCheck.IsChecked = false;
        (Owner as MainWindow)?.ApplyTakeover(false);
        UpdateTakeoverStatus();
    }

    private void UpdateTakeoverStatus()
    {
        var text = new System.Text.StringBuilder();
        text.Append(DialogTakeover.Enabled
            ? "已接管 · 系统文件对话框会转到本程序选择"
            : "未接管 · 使用系统原生对话框");

        if (DialogTakeover.Enabled)
            text.Append($"（本次已处理 {DialogTakeover.HandledCount} 个）");

        if (!string.IsNullOrWhiteSpace(DialogTakeover.LastError))
            text.Append("\n上次错误：").Append(DialogTakeover.LastError);

        TakeoverStatusText.Text = text.ToString();

        // 文件夹打开：显示注册表实际指向，便于发现残留或开发版误接管
        if (FolderOpenService.IsEnabled())
        {
            string cmd = FolderOpenService.CurrentCommandText();
            int exeEnd = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            string target = exeEnd > 0 ? cmd[..(exeEnd + 4)].Trim('"') : cmd;
            FolderOpenStatusText.Text = "当前已接管，打开程序：" + target;
        }
        else
        {
            FolderOpenStatusText.Text = "当前使用系统默认的文件夹打开方式";
        }
    }

    // ============================================================ 插件

    private const string PluginSampleJson = """
        {
          "id": "my-plugin",
          "name": "我的插件",
          "version": "1.0.0",
          "author": "",
          "description": "",
          "entry": "MyPlugin.dll",
          "commands": [
            {
              "id": "run",
              "label": "用我的插件处理",
              "contexts": ["selection"],
              "extensions": [".txt", ".md"]
            }
          ]
        }
        """;

    private void BuildPluginList()
    {
        PluginListHost.Children.Clear();
        var plugins = PluginService.Plugins;
        PluginEmptyText.Visibility = plugins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < plugins.Count; i++)
        {
            var p = plugins[i];
            var row = new StackPanel();

            var head = new DockPanel { LastChildFill = true };

            var toggle = new CheckBox
            {
                Content = "启用",
                Style = (Style)FindResource("Check"),
                IsChecked = p.Enabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
            };
            string id = p.Manifest.Id;
            toggle.Checked += (_, _) => SetPluginEnabled(id, true);
            toggle.Unchecked += (_, _) => SetPluginEnabled(id, false);
            DockPanel.SetDock(toggle, Dock.Right);
            head.Children.Add(toggle);

            head.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(p.Manifest.Version)
                    ? p.Title
                    : $"{p.Title}  {p.Manifest.Version}",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextBrush"),
            });
            row.Children.Add(head);

            string meta = string.Join(" · ", new[]
            {
                p.Manifest.Author,
                p.IsExternal ? "外部程序" : "托管插件",
                $"{p.Manifest.Commands.Count} 条命令",
            }.Where(s => !string.IsNullOrWhiteSpace(s)));
            row.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 10,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = (Brush)FindResource("TextFaintBrush"),
            });

            if (!string.IsNullOrWhiteSpace(p.Manifest.Description))
                row.Children.Add(new TextBlock
                {
                    Text = p.Manifest.Description,
                    FontSize = 10.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = (Brush)FindResource("TextDimBrush"),
                });

            if (!string.IsNullOrWhiteSpace(p.Error))
                row.Children.Add(new TextBlock
                {
                    Text = p.Error,
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = (Brush)FindResource("DangerBrush"),
                });

            row.Children.Add(new TextBlock
            {
                Text = p.Folder,
                FontSize = 9.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = (Brush)FindResource("TextFaintBrush"),
            });

            PluginListHost.Children.Add(row);
            if (i < plugins.Count - 1) PluginListHost.Children.Add(Separator());
        }
    }

    private void SetPluginEnabled(string id, bool enabled)
    {
        _state.DisabledPlugins ??= new List<string>();
        _state.DisabledPlugins.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (!enabled) _state.DisabledPlugins.Add(id);
    }

    private void OpenPluginFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(PluginService.Root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", $"\"{PluginService.Root}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开插件目录失败");
        }
    }

    private void ReloadPlugins_Click(object sender, RoutedEventArgs e)
    {
        PluginService.Reload(_state);
        BuildPluginList();
    }

    private void CopyPluginSample_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(PluginSampleJson); } catch { /* 剪贴板被占用时忽略 */ }
    }

    // ============================================================ 界面字体

    private static string FontLabel(string? family)
        => string.IsNullOrWhiteSpace(family) ? "默认" : family;

    private void FontBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = FontBtn,
            Placement = PlacementMode.Bottom,
            MinWidth = 210,
            MaxHeight = 360,
        };

        void Add(string label, string value)
        {
            var mi = new MenuItem
            {
                Header = (value == _fontFamily ? "●  " : "    ") + label,
                FontFamily = string.IsNullOrEmpty(value) ? null : new FontFamily(value),
            };
            mi.Click += (_, _) =>
            {
                _fontFamily = value;
                FontBtn.Content = FontLabel(value);
            };
            menu.Items.Add(mi);
        }

        Add("默认（微软雅黑 UI / Segoe UI）", "");
        menu.Items.Add(new Separator());

        // 列出系统已安装字体，跳过符号/无效字体
        foreach (var f in Fonts.SystemFontFamilies)
        {
            string name = f.Source;
            if (name.Length == 0 || name.StartsWith('/') || name.Contains("file:")) continue;
            // 用字体自身渲染，方便预览
            Add(name, name);
        }

        menu.IsOpen = true;
    }

    // ============================================================ 压缩 / 解压

    /// <summary>通过注册表 App Paths 解析程序实际路径（含非标准安装位置，如 D:\Bandizip）。</summary>
    private static string? ResolveAppPath(string exeName)
    {
        string[] roots =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths",
        };
        foreach (var root in roots)
        {
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using var key = hive.OpenSubKey(Path.Combine(root, exeName));
                    if (key?.GetValue(null) is string p && File.Exists(p)) return p;
                }
                catch { /* 忽略无权限/不存在的键 */ }
            }
        }
        return null;
    }

    private void DetectTools()
    {
        _detected.Clear();
        foreach (var tool in KnownTools)
        {
            string? path = ResolveAppPath(tool.Exe);
            if (path == null)
                foreach (var p in tool.Paths)
                    if (File.Exists(p)) { path = p; break; }
            if (path != null)
                _detected.Add(new DetectedTool(tool.Name, path, tool.OpenArgs, tool.ExtractArgs, tool.CompressArgs));
        }

        ArchiveHint.Text = _detected.Count > 0
            ? "已检测到：" + string.Join("、", _detected.Select(t => t.Name)) + "。点程序名可切换，或选「浏览其他程序…」手动指定。"
            : "未检测到常见解压软件，点程序名后选「浏览其他程序…」手动指定。";
    }

    private void LoadArchiveConfig()
    {
        _openHandler = NormalizeHandler(_state.ArchiveOpenHandler);
        _extractHandler = NormalizeHandler(_state.ArchiveExtractHandler);
        _compressHandler = NormalizeHandler(_state.ArchiveCompressHandler);

        SetHandlerButton(OpenHandlerBtn, _openHandler);
        SetHandlerButton(ExtractHandlerBtn, _extractHandler);
        SetHandlerButton(CompressHandlerBtn, _compressHandler);

        OpenArgsBox.Text = _state.ArchiveOpenArgs;
        ExtractArgsBox.Text = _state.ArchiveExtractArgs;
        CompressArgsBox.Text = _state.ArchiveCompressArgs;
    }

    private static string NormalizeHandler(string? handler)
        => string.IsNullOrWhiteSpace(handler) ? "builtin" : handler;

    private static string HandlerLabel(string handler)
    {
        if (NormalizeHandler(handler) == "builtin") return "内置 ZIP";
        string name = Path.GetFileNameWithoutExtension(handler);
        return name.Length > 0 ? name : handler;
    }

    /// <summary>把按钮内容渲染成「程序名 ▾」，明确告诉用户这是可切换的选择器。</summary>
    private static void SetHandlerButton(Button btn, string handler)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        sp.Children.Add(new TextBlock
        {
            Text = HandlerLabel(handler),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        sp.Children.Add(new System.Windows.Shapes.Path
        {
            Data = (Geometry)Application.Current.FindResource("Ico.Chevron"),
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)Application.Current.FindResource("TextFaintBrush"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(90),
        });
        btn.Content = sp;
    }

    private void OpenHandler_Click(object sender, RoutedEventArgs e)
        => ShowHandlerMenu(OpenHandlerBtn, _openHandler, h =>
        {
            _openHandler = h;
            OpenArgsBox.Text = ArgsForTool(h, t => t.OpenArgs, "{archive}");
        });

    private void ExtractHandler_Click(object sender, RoutedEventArgs e)
        => ShowHandlerMenu(ExtractHandlerBtn, _extractHandler, h =>
        {
            _extractHandler = h;
            ExtractArgsBox.Text = ArgsForTool(h, t => t.ExtractArgs, "{archive} {dest}");
        });

    private void CompressHandler_Click(object sender, RoutedEventArgs e)
        => ShowHandlerMenu(CompressHandlerBtn, _compressHandler, h =>
        {
            _compressHandler = h;
            CompressArgsBox.Text = ArgsForTool(h, t => t.CompressArgs, "{archive} {files}");
        });

    /// <summary>选择了已知程序就填它的预设参数；内置回默认值；手选程序保留当前参数。</summary>
    private string ArgsForTool(string handler, Func<DetectedTool, string> pick, string builtinDefault)
    {
        if (NormalizeHandler(handler) == "builtin") return builtinDefault;
        var tool = _detected.FirstOrDefault(t => string.Equals(t.Path, handler, StringComparison.OrdinalIgnoreCase));
        return tool?.Path != null ? pick(tool) : "";
    }

    private void ShowHandlerMenu(Button btn, string current, Action<string> apply)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom,
            MinWidth = 200,
        };

        void Add(string label, string value)
        {
            var mi = new MenuItem
            {
                Header = (value == current ? "●  " : "    ") + label,
            };
            mi.Click += (_, _) =>
            {
                apply(value);
                SetHandlerButton(btn, value);
            };
            menu.Items.Add(mi);
        }

        Add("内置 ZIP", "builtin");
        foreach (var t in _detected) Add(t.Name, t.Path);

        menu.Items.Add(new Separator());
        var browse = new MenuItem { Header = "浏览其他程序…" };
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择程序",
                Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) == true)
            {
                apply(dlg.FileName);
                SetHandlerButton(btn, dlg.FileName);
            }
        };
        menu.Items.Add(browse);

        menu.IsOpen = true;
    }

    // ============================================================ 外部搜索工具

    private void SearchToolDetect_Click(object sender, RoutedEventArgs e)
    {
        var tool = ExternalSearch.DetectTool();
        if (tool == null)
        {
            SearchToolStatus.Text = "未检测到已知搜索工具（Everything es.exe / fd / ripgrep）。可手动「浏览…」指定其它工具。";
            return;
        }
        SearchToolBox.Text = tool.Path;
        // 参数模板为空或仍是默认模板时，自动换成该工具的推荐参数
        string cur = SearchToolArgsBox.Text.Trim();
        if (cur.Length == 0 || cur.Contains("{limit}") || cur.StartsWith("-n "))
            SearchToolArgsBox.Text = tool.Args;
        SearchToolStatus.Text = $"已找到 {tool.Name}：{tool.Path}";
    }

    private void SearchToolBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择搜索工具",
            Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        SearchToolBox.Text = dlg.FileName;
        SearchToolStatus.Text = "";
    }

    private async void SearchToolTest_Click(object sender, RoutedEventArgs e)
    {
        string exe = SearchToolBox.Text.Trim();
        if (!ExternalSearch.IsConfigured(exe))
        {
            SearchToolStatus.Text = "请先指定有效的程序路径";
            return;
        }

        SearchToolStatus.Text = "正在测试…";
        try
        {
            var res = await Task.Run(() => ExternalSearch.Query(
                exe, SearchToolArgsBox.Text, "Windows",
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                20, 8000, CancellationToken.None));
            SearchToolStatus.Text = $"调用成功：返回 {res.Count} 条结果";
        }
        catch (Exception ex)
        {
            SearchToolStatus.Text = "调用失败：" + ex.Message;
        }
    }

    // ============================================================ 菜单勾选

    private void BuildMenuChecks()
    {
        FillMenuHost(FileMenuHost, MenuCatalog.FileItems, _state.HiddenFileMenuItems, isFile: true);
        FillMenuHost(EmptyMenuHost, MenuCatalog.EmptyItems, _state.HiddenEmptyMenuItems, isFile: false);
    }

    private void FillMenuHost(StackPanel host, IReadOnlyList<MenuCatalog.ItemDef> items,
        IReadOnlyList<string> hidden, bool isFile)
    {
        var groups = items.GroupBy(i => i.Group);
        bool first = true;
        foreach (var group in groups)
        {
            if (!first) host.Children.Add(Separator());
            first = false;

            host.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontSize = 10,
                Foreground = (Brush)FindResource("TextFaintBrush"),
                Margin = new Thickness(0, 0, 0, 4),
            });

            var wrap = new WrapPanel();
            foreach (var item in group)
            {
                var cb = new CheckBox
                {
                    Content = item.Label,
                    Style = (Style)FindResource("Check"),
                    IsChecked = !hidden.Contains(item.Key),
                    Margin = new Thickness(0, 0, 16, 6),
                    MinWidth = 96,
                };
                _checks.Add((cb, item.Key, isFile));
                wrap.Children.Add(cb);
            }
            host.Children.Add(wrap);
        }
    }

    private static Border Separator()
    {
        return new Border
        {
            Height = 1,
            Background = (Brush)System.Windows.Application.Current.FindResource("LineSoftBrush"),
            Margin = new Thickness(0, 8, 0, 8),
        };
    }

    // ============================================================ 云盘 / NAS 位置

    private void NetGuide_Click(object sender, RoutedEventArgs e)
    {
        WebDavGuideWindow.Show(this, NetPathBox.Text, NetUserBox.Text);
    }

    // ============================================================ 内置 AList

    private void RefreshAListStatus()
    {
        if (!AListService.IsInstalled)
            AListStatusText.Text = "状态：未安装。点「自动安装 / 更新」按镜像源列表依次尝试下载（约 40MB），"
                + "失败时可手动下载后点「导入 alist.exe」。";
        else if (AListService.IsManagedRunning)
            AListStatusText.Text = $"状态：运行中（端口 {AListService.Port}）。到「打开管理页」添加 / 授权网盘。";
        else
            AListStatusText.Text = "状态：已安装，未运行。点「启动」后到「打开管理页」添加 / 授权网盘。";

        AListStartBtn.IsEnabled = AListService.IsInstalled && !AListService.IsManagedRunning;
        AListStopBtn.IsEnabled = AListService.IsManagedRunning;
        AListAdminBtn.IsEnabled = AListService.IsManagedRunning
            || AListService.IsInstalled;   // 管理页也可能是外部实例在跑
        AListPwdText.Text = AListService.GetStoredPassword();
        AListAutoStartCheck.IsChecked = _state.AListAutoStart;
        AListMirrorBox.Text = string.IsNullOrWhiteSpace(_state.DownloadMirrors)
            ? AListService.DefaultMirrors : _state.DownloadMirrors;
    }

    private void AListInstall_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("将按镜像源列表依次尝试下载 AList（约 40MB），继续吗？",
                "千奈资源管理喵", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        // 以当前编辑框内容为准（即输入即生效）
        _state.DownloadMirrors = AListMirrorBox.Text;
        StateStore.Save(_state);

        Mouse.OverrideCursor = Cursors.Wait;
        AListInstallBtn.IsEnabled = false;
        string? err;
        try
        {
            var mirrors = AListMirrorBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            err = Task.Run(() => AListService.DownloadLatest(mirrors)).Result;
        }
        catch (Exception ex) { err = ex.Message; }
        finally { Mouse.OverrideCursor = null; AListInstallBtn.IsEnabled = true; }

        if (err != null)
            MessageBox.Show(err, "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            MessageBox.Show("安装完成，点「启动」即可运行。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
        RefreshAListStatus();
    }

    private void AListMirrorRestore_Click(object sender, RoutedEventArgs e)
    {
        AListMirrorBox.Text = AListService.DefaultMirrors;
    }

    private void AListImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 alist.exe",
            Filter = "alist.exe|alist.exe|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            AListService.ImportExe(dlg.FileName);
            MessageBox.Show("导入完成，点「启动」即可运行。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导入失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshAListStatus();
    }

    private async void AListStart_Click(object sender, RoutedEventArgs e)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        AListStartBtn.IsEnabled = false;
        (string? err, string pwd) result;
        try
        {
            result = await Task.Run(() => AListService.StartAsync());
        }
        catch (Exception ex)
        {
            result = (ex.Message, "");
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        if (result.err != null)
        {
            MessageBox.Show(result.err, "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            // 内置 AList 固定占用一个侧栏条目（编辑副本与全局配置同步），密码自动写入
            SyncBuiltinAList(result.pwd);
            MessageBox.Show("内置 AList 已启动，侧栏出现「内置 AList」条目。\n"
                + "第一次使用请先「打开管理页」添加 / 授权网盘。\n管理密码：" + result.pwd,
                "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        RefreshAListStatus();
    }

    private void AListStop_Click(object sender, RoutedEventArgs e)
    {
        AListService.StopManaged();
        RefreshAListStatus();
    }

    private void AListAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        _state.AListAutoStart = AListAutoStartCheck.IsChecked == true;
        StateStore.Save(_state);   // 立即生效，不依赖「确定」按钮
    }

    private void AListAdmin_Click(object sender, RoutedEventArgs e)
    {
        // 软件内 WebView2 打开（窗口里可一键切换浏览器）；运行时缺失时自动回退
        WebWindow.Show(this, AListService.AdminUrl, "AList 管理页");
    }

    private void AListCopyPwd_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(AListService.GetStoredPassword());
            MessageBox.Show("已复制", "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AListResetPwd_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("重新生成管理密码？旧密码将失效，需要同步更新千奈侧栏条目。",
                "千奈资源管理喵", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        string? err = AListService.ResetPassword(out string newPwd);
        if (err != null)
        {
            MessageBox.Show(err, "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            SyncBuiltinAList(newPwd);
        }
        RefreshAListStatus();
    }

    /// <summary>把内置 AList 条目同时写进编辑副本与全局配置，并刷新主窗口侧栏。</summary>
    private void SyncBuiltinAList(string pwd)
    {
        AListService.EnsureBuiltinLocation(_netLocs, pwd);
        AListService.EnsureBuiltinLocation(_state.NetworkLocations, pwd);
        RefreshNetLocs();
        RefreshNetworkLocationsOwner();
    }

    private void RefreshNetworkLocationsOwner()
    {
        (Owner as MainWindow)?.RefreshNetworkLocationsFromSettings();
    }

    private void RefreshNetLocs()
    {
        NetLocList.ItemsSource = null;
        NetLocList.ItemsSource = _netLocs;
    }

    /// <summary>选中列表条目时，把内容回填到输入框（密码解密显示）。编辑后用「保存修改」写回。</summary>
    private void NetLocList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NetLocList.SelectedItem is not FavoriteEntry loc) return;
        NetNameBox.Text = loc.Name;
        NetPathBox.Text = loc.Path;
        NetUserBox.Text = loc.User;
        NetPwdBox.Clear();
    }

    /// <summary>从输入框收集一个条目（密码加密）。update = 覆盖列表中选中项。</summary>
    private FavoriteEntry? CollectNetEntry(bool update)
    {
        string name = NetNameBox.Text.Trim();
        string path = NetPathBox.Text.Trim().TrimEnd('\\');
        string user = NetUserBox.Text.Trim();

        if (name.Length == 0 || path.Length == 0)
        {
            MessageBox.Show("请填写显示名称和路径。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var existing = update ? NetLocList.SelectedItem as FavoriteEntry : null;
        if (update && existing == null)
        {
            MessageBox.Show("请先在列表中选择要修改的条目。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        string pwd = NetPwdBox.Password;
        var entry = new FavoriteEntry
        {
            Name = name,
            Path = path,
            // 修改时必须沿用原 Id：WebDAV 虚拟路径 wdv://{Id}/… 与内置 AList 的固定 Id 都依赖它
            Id = existing?.Id is { Length: > 0 } keepId ? keepId : Guid.NewGuid().ToString("N"),
            User = user,
            // 密码框为空 = 沿用原密码；填了新值 = 重新加密
            EncryptedPassword = pwd.Length > 0
                ? NetConnectionService.Encrypt(pwd)
                : existing?.EncryptedPassword ?? "",
        };
        return entry;
    }

    private void NetAdd_Click(object sender, RoutedEventArgs e)
    {
        var entry = CollectNetEntry(update: false);
        if (entry == null) return;

        if (_netLocs.Any(f => string.Equals(f.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("该路径已在列表中（如需修改请选中后点「保存修改」）。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _netLocs.Add(entry);
        RefreshNetLocs();
        NetLocList.SelectedItem = entry;
        NetNameBox.Clear();
        NetPathBox.Clear();
        NetUserBox.Clear();
        NetPwdBox.Clear();
    }

    private void NetSave_Click(object sender, RoutedEventArgs e)
    {
        var entry = CollectNetEntry(update: true);
        if (entry == null) return;

        var sel = (FavoriteEntry)NetLocList.SelectedItem;
        int idx = _netLocs.IndexOf(sel);
        if (idx < 0) return;

        // 除自身外不允许与其他条目路径重复
        if (_netLocs.Any(f => !ReferenceEquals(f, sel)
            && string.Equals(f.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("该路径已在列表中。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _netLocs[idx] = entry;
        RefreshNetLocs();
        NetLocList.SelectedItem = entry;
        ShowSaved();
    }

    private void ShowSaved()
    {
        MessageBox.Show("已保存（点「确定」关闭设置后生效）。", "千奈资源管理喵",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void NetRemove_Click(object sender, RoutedEventArgs e)
    {
        if (NetLocList.SelectedItem is FavoriteEntry loc)
        {
            _netLocs.Remove(loc);
            RefreshNetLocs();
            NetNameBox.Clear();
            NetPathBox.Clear();
            NetUserBox.Clear();
            NetPwdBox.Clear();
        }
        else
        {
            MessageBox.Show("请先在列表中选择要删除的条目。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void NetBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择云盘 / NAS 目录",
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName))
        {
            NetPathBox.Text = dlg.FolderName;
            if (NetNameBox.Text.Trim().Length == 0)
                NetNameBox.Text = System.IO.Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
        }
    }

    private void NetTest_Click(object sender, RoutedEventArgs e)
    {
        // 优先测输入框里正在编辑的内容；没有输入时测列表选中项
        string path = NetPathBox.Text.Trim().TrimEnd('\\');
        string user = NetUserBox.Text.Trim();
        string encPwd = NetPwdBox.Password.Length > 0 ? NetConnectionService.Encrypt(NetPwdBox.Password) : "";

        if (path.Length == 0 && NetLocList.SelectedItem is FavoriteEntry sel)
        {
            path = sel.Path;
            user = sel.User;
            encPwd = sel.EncryptedPassword;
        }
        if (path.Length == 0)
        {
            MessageBox.Show("请先填写要测试的路径。", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Mouse.OverrideCursor = Cursors.Wait;
        string? err;
        try
        {
            if (WebDavService.IsHttpUrl(path))
            {
                // WebDAV：用当前输入的凭据构造临时条目做 PROPFIND 探测
                var probeLoc = new FavoriteEntry { Id = "probe", Path = path, User = user, EncryptedPassword = encPwd };
                if (encPwd.Length == 0
                    && NetLocList.SelectedItem is FavoriteEntry s
                    && string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase))
                    probeLoc.EncryptedPassword = s.EncryptedPassword;   // 密码框留空沿用原密码
                err = Task.Run(() => WebDavService.Probe(_state, probeLoc)).Result;
            }
            else
            {
                err = Task.Run(() => NetConnectionService.EnsureConnected(path, user, encPwd)).Result;
            }
        }
        catch (Exception ex)
        {
            err = ex.Message;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        MessageBox.Show(err == null ? $"连接正常：{path}" : $"连接失败：{err}",
            "千奈资源管理喵", MessageBoxButton.OK,
            err == null ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // ============================================================ 私密空间加密方式切换

    /// <summary>把已存在的私密空间在浅层 / 深度之间转换（需要先解锁）。</summary>
    private void ApplyVaultModeChange(string targetMode)
    {
        try
        {
            string password;

            if (VaultService.IsLocked)
            {
                var dlg = new VaultDialog(create: false, pwd => VaultService.Verify(pwd),
                    "解锁私密空间",
                    targetMode == "deep"
                        ? "切换到深度加密需要先解锁私密空间，请输入密码。"
                        : "切换回浅层保护需要先解锁私密空间，请输入密码。")
                { Owner = this };
                if (dlg.ShowDialog() != true)
                {
                    RevertVaultModeRadios();
                    return;
                }
                if (!VaultService.Unlock(dlg.Password))
                {
                    MessageBox.Show("密码不正确，加密方式未更改。", "千奈资源管理喵",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    RevertVaultModeRadios();
                    return;
                }
                password = dlg.Password;
            }
            else
            {
                // 已解锁：深度模式密钥在内存里；但浅→深要用密码派生新密钥，需要再问一次
                password = AskPasswordForConvert();
                if (password.Length == 0)
                {
                    RevertVaultModeRadios();
                    return;
                }
            }

            Cursor = Cursors.Wait;
            bool ok;
            if (targetMode == "deep")
            {
                ok = VaultService.ConvertMode("deep");
                if (ok)
                {
                    int n = VaultService.AdoptPlaintext(password);
                    _state.VaultCryptoMode = "deep";
                    MessageBox.Show($"已切换到深度加密，共加密 {n} 个文件。\n现在资源管理器里只能看到随机名称的加密数据。",
                        "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            else
            {
                ok = VaultService.ConvertMode("shallow");
                if (ok)
                {
                    _state.VaultCryptoMode = "shallow";
                    MessageBox.Show("已切换回浅层保护，所有文件已解密回普通文件。",
                        "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }

            if (!ok)
            {
                MessageBox.Show("加密方式切换失败，请重试。", "千奈资源管理喵",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                RevertVaultModeRadios();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("切换失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            RevertVaultModeRadios();
        }
        finally
        {
            Cursor = Cursors.Arrow;
        }
    }

    /// <summary>已解锁状态下再次确认密码（浅→深需要密码派生新密钥；深→浅直接回车即可）。</summary>
    private string AskPasswordForConvert()
    {
        var dlg = new VaultDialog(create: false, pwd => VaultService.Verify(pwd), "确认密码",
            "切换加密方式需要确认私密空间密码。")
        { Owner = this };
        if (dlg.ShowDialog() != true) return "";
        return VaultService.Verify(dlg.Password) ? dlg.Password : "";
    }

    private void RevertVaultModeRadios()
    {
        bool deep = VaultService.Created ? VaultService.Mode == "deep" : _state.VaultCryptoMode == "deep";
        VaultModeDeep.IsChecked = deep;
        VaultModeShallow.IsChecked = !deep;
    }

    // ============================================================ 保存

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        _state.RecentFolders.Clear();
        _state.RecentFiles.Clear();
        StateStore.Save(_state);
        MessageBox.Show(this, "已清空最近访问记录", "千奈资源管理喵",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        // 外观（主题由顶部切换器即时处理，这里只存视图与图标）
        _state.View = ViewList.IsChecked == true ? "list"
            : ViewTiles.IsChecked == true ? "tiles"
            : ViewIcons.IsChecked == true ? "icons" : "details";
        _state.IconTile = Tile16.IsChecked == true ? 16
            : Tile48.IsChecked == true ? 48
            : Tile256.IsChecked == true ? 256 : 96;
        _state.FontFamily = _fontFamily;

        // 浏览
        _state.ShowHidden = ShowHiddenCheck.IsChecked == true;
        _state.ShowSuperHidden = ShowSuperHiddenCheck.IsChecked == true;
        _state.ShowExtensions = ShowExtensionsCheck.IsChecked == true;
        _state.ShowRecent = ShowRecentCheck.IsChecked == true;

        // 侧栏
        _state.ShowQuickAccess = ShowQuickAccessCheck.IsChecked == true;
        _state.ShowVaultSection = ShowVaultCheck.IsChecked == true;
        _state.ShowFavoritesSection = ShowFavoritesCheck.IsChecked == true;
        _state.ShowNetworkSection = ShowNetworkCheck.IsChecked == true;
        _state.ShowFolderTreeSection = ShowFolderTreeCheck.IsChecked == true;
        _state.ShowSystemLocations = ShowSystemCheck.IsChecked == true;
        _state.ShowDrivesSection = ShowDrivesCheck.IsChecked == true;
        _state.RecentLimit = RecentLimit5.IsChecked == true ? 5
            : RecentLimit10.IsChecked == true ? 10
            : RecentLimit30.IsChecked == true ? 30
            : RecentLimit50.IsChecked == true ? 50
            : RecentLimit100.IsChecked == true ? 100
            : 20;

        // 标题栏
        _state.TitleBarSearch = TitleBarSearchCheck.IsChecked == true;
        _state.TitleBarTheme = TitleBarThemeCheck.IsChecked == true;
        _state.TitleBarSettings = TitleBarSettingsCheck.IsChecked == true;
        _state.VaultLockOnStart = VaultLockStartCheck.IsChecked == true;
        _state.VaultIdleMinutes = VaultIdle5.IsChecked == true ? 5
            : VaultIdle10.IsChecked == true ? 10
            : VaultIdle15.IsChecked == true ? 15
            : VaultIdle30.IsChecked == true ? 30
            : VaultIdle60.IsChecked == true ? 60 : 120;

        // 私密空间加密方式：已创建且与当前模式不同 → 立即转换
        string targetMode = VaultModeDeep.IsChecked == true ? "deep" : "shallow";
        if (VaultService.Created && VaultService.Mode != targetMode)
        {
            ApplyVaultModeChange(targetMode);
        }
        else
        {
            _state.VaultCryptoMode = targetMode;
        }

        // 云盘 / NAS：把编辑期间的临时副本写回
        _state.NetworkLocations = _netLocs.ToList();
        _state.SortKey = SortModified.IsChecked == true ? "modified"
            : SortType.IsChecked == true ? "type"
            : SortSize.IsChecked == true ? "size" : "name";
        _state.SortDesc = SortDescR.IsChecked == true;
        _state.GroupBy = GroupType.IsChecked == true ? "type"
            : GroupDate.IsChecked == true ? "date"
            : GroupSize.IsChecked == true ? "size" : "none";
        _state.SearchScope = ScopeDeep.IsChecked == true ? "deep"
            : ScopeGlobal.IsChecked == true ? "global"
            : ScopeTool.IsChecked == true ? "tool" : "folder";

        _state.SearchToolPath = SearchToolBox.Text.Trim();
        _state.SearchToolArgs = string.IsNullOrWhiteSpace(SearchToolArgsBox.Text)
            ? "-n {limit} -utf8 {query}" : SearchToolArgsBox.Text.Trim();
        _state.SearchLimit = int.TryParse(SearchLimitBox.Text.Trim(), out int sl)
            ? Math.Clamp(sl, 10, 5000) : 500;
        _state.SearchTimeoutMs = double.TryParse(SearchTimeoutBox.Text.Trim(), out double st)
            ? Math.Clamp((int)(st * 1000), 1000, 60000) : 8000;
        _state.SearchFallback = SearchFallbackCheck.IsChecked == true;

        // 预览
        _state.ShowPreview = ShowPreviewCheck.IsChecked == true;
        if (double.TryParse(PreviewWidthBox.Text, out double pw))
            _state.PreviewWidth = Math.Clamp(pw, 240, 900);

        // 内置 AList 自动启动（Changed 已即时保存）与镜像源：镜像框编辑后点「确定」也要落盘
        _state.AListAutoStart = AListAutoStartCheck.IsChecked == true;
        string mirrors = AListMirrorBox.Text.Trim();
        _state.DownloadMirrors = mirrors == AListService.DefaultMirrors.Trim() ? "" : mirrors;

        // 压缩 / 解压（三种操作独立）
        _state.ArchiveOpenHandler = _openHandler;
        _state.ArchiveOpenArgs = OpenArgsBox.Text.Trim();
        _state.ArchiveExtractHandler = _extractHandler;
        _state.ArchiveExtractArgs = ExtractArgsBox.Text.Trim();
        _state.ArchiveCompressHandler = _compressHandler;
        _state.ArchiveCompressArgs = CompressArgsBox.Text.Trim();
        _state.ArchiveToolPath = "";   // 迁移标记清空

        // 菜单项显示
        _state.HiddenFileMenuItems = _checks.Where(c => c.IsFile && c.Box.IsChecked != true).Select(c => c.Key).ToList();
        _state.HiddenEmptyMenuItems = _checks.Where(c => !c.IsFile && c.Box.IsChecked != true).Select(c => c.Key).ToList();

        // 系统接管（开关点选时已即时应用，这里保证一致）
        _state.TakeoverDialogs = TakeoverCheck.IsChecked == true;

        // 更新源
        _state.UpdateSource = UpdateSourceBox.Text.Trim();
        _state.UpdateCheckEnabled = UpdateAutoCheck.IsChecked == true;
        _state.AutoInstallUpdates = UpdateAutoInstallCheck.IsChecked == true;

        // 启动：登录启动项与进程优先级（优先级立即生效）
        _state.AutoStart = AutoStartCheck.IsChecked == true;
        _state.StartMinimized = StartMinimizedCheck.IsChecked == true;
        _state.ProcessPriority = PriorityHigh.IsChecked == true ? "high"
            : PriorityNormal.IsChecked == true ? "normal" : "above";
        string? autoStartError = AutoStartService.Apply(_state.AutoStart);
        string? priorityError = AutoStartService.ApplyPriority(_state.ProcessPriority);
        if (autoStartError != null || priorityError != null)
        {
            MessageBox.Show("启动设置未能完全应用：\n\n" + (autoStartError ?? priorityError),
                "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 替代资源管理器：勾选状态与注册表不一致时才请求提权写入（每次切换都会弹 UAC）
        bool wantShell = ReplaceExplorerCheck.IsChecked == true;
        bool isShell = ShellReplacementService.IsFileFlowShell();
        if (wantShell != isShell)
        {
            string? shellError = ShellReplacementService.RequestApply(wantShell);
            if (shellError != null)
            {
                MessageBox.Show("系统外壳未能修改：\n\n" + shellError, "千奈资源管理喵",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (wantShell)
            {
                MessageBox.Show(
                    "已写入系统外壳，下次登录 Windows 时生效：\n将直接启动千奈资源管理喵，不再启动资源管理器（没有任务栏 / 开始菜单 / 桌面图标）。\n\n" +
                    "如需恢复：在 设置 → 启动 中取消勾选；若桌面没有任务栏，可按 Ctrl+Shift+Esc 打开任务管理器，运行 explorer.exe 后再回到本页关闭。",
                    "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        _state.ReplaceExplorer = ShellReplacementService.IsFileFlowShell();

        StateStore.Save(_state);
        _onSaved?.Invoke();
        Close();
    }

    // ============================================================ 检查更新

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        string source = UpdateSourceBox.Text.Trim();
        if (source.Length == 0)
        {
            UpdateStatusText.Text = "请先填写 GitHub 仓库或 latest.json 地址";
            return;
        }

        _state.UpdateSource = source;
        _state.UpdateCheckEnabled = UpdateAutoCheck.IsChecked == true;
        _state.AutoInstallUpdates = UpdateAutoInstallCheck.IsChecked == true;
        StateStore.Save(_state);

        CheckUpdateBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在检查…";
        try
        {
            var info = await UpdateService.CheckAsync(source);
            if (info == null)
            {
                UpdateStatusText.Text = $"已是最新版本（{UpdateService.CurrentVersionText}）";
                return;
            }

            UpdateStatusText.Text = $"发现新版本 {info.Version}";

            // 手动检查始终先确认：更新会退出并重启程序，不能无声消失
            string notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : "\n\n" + info.Notes;
            var answer = MessageBox.Show(this,
                $"发现新版本 {info.Version}{notes}\n\n现在下载并安装吗？\n安装时程序会自动退出，完成后重新打开。",
                "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes)
            {
                UpdateStatusText.Text = $"发现新版本 {info.Version}，已取消安装";
                return;
            }

            UpdateStatusText.Text = "正在下载…";
            var progress = new Progress<double>(p =>
                UpdateStatusText.Text = $"正在下载… {p:P0}");
            if (_state.AutoInstallUpdates)
            {
                await UpdateService.DownloadAndInstallSilentlyAsync(info, progress);
                UpdateStatusText.Text = "安装程序已启动，程序将退出并自动重启…";
            }
            else
            {
                await UpdateService.DownloadAndRunAsync(info, progress);
                UpdateStatusText.Text = "安装包已打开，程序将退出…";
            }

            // 让用户看到最后状态再退出，交给安装程序完成更新
            await Task.Delay(1500);
            if (Application.Current.MainWindow is MainWindow main) main.ExitForUpdate = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    // ============================================================ 辅助

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var cur = start;
        while (cur != null)
        {
            if (cur is T t) return t;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    public static void Show(Window owner, AppState state, Action? onSaved = null,
        Action<string>? onThemeChange = null, int initialPage = -1)
    {
        var w = new SettingsWindow(state) { Owner = owner, _onSaved = onSaved, _onThemeChange = onThemeChange };
        if (initialPage >= 0) w.GotoPage(initialPage);
        w.ShowDialog();
    }
}
