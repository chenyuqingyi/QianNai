using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileFlow.Models;
using FileFlow.Services;
using Microsoft.Win32;

namespace FileFlow.Views;

/// <summary>
/// 系统文件对话框的独立接管窗口：不切换主界面，外观与操作尽量贴近原生
/// 「打开 / 保存 / 选择文件夹」对话框。用户确认后把路径回填给原对话框；
/// 取消或关闭时原对话框原样恢复。
/// </summary>
public partial class TakeoverWindow : Window
{
    private readonly TakeoverRequest _req;
    private readonly AppState _state;
    private List<FileItem> _items = new();                      // 当前展示的列表（整表替换，避免逐条刷新）
    private readonly List<FileItem> _allItems = new();          // 未按文件类型过滤的完整列表
    private readonly List<(Button Btn, string Path)> _navButtons = new();
    private readonly List<string> _types = new();               // 文件类型选项（原对话框当前类型 + 所有文件）
    private readonly List<MenuItem> _typeMenuItems = new();
    private readonly DispatcherTimer _alive;
    private readonly bool _folderMode;
    private readonly bool _isSave;
    private readonly bool _multiSelect;
    private readonly bool _showHidden;

    private string _cwd = "";
    private bool _busy;
    private bool _completed;          // 已回填或已恢复原生，关闭时不再重复取消
    private int _navGeneration;
    private CancellationTokenSource? _loadCts;
    private int _selectedTypeIndex;
    private string _lastTypeExt = "";

    private static string _lastDir = "";   // 跨对话框记住上次位置（原生对话框也会记住）

    public TakeoverWindow(TakeoverRequest request, AppState state)
    {
        InitializeComponent();

        _req = request;
        _state = state;
        _folderMode = request.Kind == TakeoverKind.Folder;
        _showHidden = state.ShowHidden || ExplorerShowsHidden();

        _isSave = request.IsSave
                  || request.Title.Contains("保存") || request.Title.Contains("存为")
                  || request.Title.Contains("Save", StringComparison.OrdinalIgnoreCase);
        _multiSelect = request.MultiSelect && !_isSave && !_folderMode;
        FileList.SelectionMode = _multiSelect ? SelectionMode.Extended : SelectionMode.Single;
        string confirmLabel = _folderMode ? "选择文件夹" : _isSave ? "保存" : "打开";
        ConfirmBtn.Content = confirmLabel;

        string title = string.IsNullOrWhiteSpace(request.Title) ? "选择文件" : request.Title;
        TitleText.Text = title;
        Title = title;

        FileNameGroup.Visibility = _folderMode ? Visibility.Collapsed : Visibility.Visible;

        _types.AddRange(request.FileTypes);
        if (_folderMode || _types.Count == 0)
        {
            FileTypeGroup.Visibility = Visibility.Collapsed;
        }
        else
        {
            _selectedTypeIndex = 0;
            _lastTypeExt = PrimaryExtension(_types[0]);
            FileTypeText.Text = _types[0];
            BuildFileTypeMenu();
        }

        if (!string.IsNullOrWhiteSpace(request.InitialFileName))
        {
            FileNameBox.Text = request.InitialFileName;
            FileNameBox.SelectAll();
        }

        FileList.ItemsSource = _items;        BuildQuickNav();
        PlaceNearDialog(request.Bounds);

        SourceInitialized += (_, _) => Native.UseRoundedCorners(this, true);
        Loaded += OnLoaded;

        _alive = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _alive.Tick += (_, _) =>
        {
            if (_busy || _completed) return;
            if (DialogTakeover.IsPendingDialogAlive) return;

            // 原对话框已被来源程序关闭（例如对方自己取消了），本窗口跟着关掉
            _completed = true;
            DialogTakeover.Cancel();   // 清掉待回填请求，避免后续对话框一直被判定为「已接管」
            Close();
        };
        Closed += (_, _) => _alive.Stop();

        SetStatus(_folderMode
            ? "双击进入文件夹，选中后点「选择文件夹」"
            : "双击进入文件夹；选中文件后点「" + confirmLabel + "」"
              + (_multiSelect ? "，Ctrl / Shift 可多选" : ""));
    }

    // ============================================================ 初始化

    private void PlaceNearDialog(Rect bounds)
    {
        // 与原生对话框出现在同一位置，减少视觉跳变
        if (bounds.IsEmpty || bounds.Width < 320 || bounds.Height < 240)
            return;

        try
        {
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi <= 0) dpi = 1;

            double w = Math.Max(MinWidth, bounds.Width / dpi);
            double h = Math.Max(MinHeight, bounds.Height / dpi);

            // 不和主屏差太远，避免出现在不可见区域
            w = Math.Min(w, SystemParameters.PrimaryScreenWidth - 40);
            h = Math.Min(h, SystemParameters.PrimaryScreenHeight - 40);

            double left = Math.Max(bounds.Left / dpi, -32000);
            double top = Math.Max(bounds.Top / dpi, -32000);

            Width = Math.Max(MinWidth, w);
            Height = Math.Max(MinHeight, h);
            Left = left;
            Top = top;
        }
        catch
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _alive.Start();
        await NavigateAsync(ResolveInitialDir());

        if (!_folderMode && FileNameBox.Text.Length > 0)
        {
            FileNameBox.Focus();
            int dot = FileNameBox.Text.LastIndexOf('.');
            FileNameBox.Select(0, dot > 0 ? dot : FileNameBox.Text.Length);
        }
        else
        {
            FileList.Focus();
        }
    }

    private string ResolveInitialDir()
    {
        // 优先跟随原对话框当前所在的文件夹
        try
        {
            if (!string.IsNullOrWhiteSpace(_req.InitialDirectory)
                && Directory.Exists(_req.InitialDirectory))
                return _req.InitialDirectory;
        }
        catch { }

        try
        {
            string name = _req.InitialFileName.Trim().Trim('"');
            if (name.Length > 0)
            {
                if (Directory.Exists(name)) return name;
                if (Path.IsPathRooted(name))
                {
                    string? dir = Path.GetDirectoryName(name);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
        }
        catch { }

        if (_lastDir.Length > 0 && Directory.Exists(_lastDir)) return _lastDir;

        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.UserProfile,
                 })
        {
            string p = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
        }
        return Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
    }

    private void BuildQuickNav()
    {
        QuickPanel.Children.Clear();
        _navButtons.Clear();

        foreach (var place in FileSystemService.QuickAccess())
            AddNavButton(place.Name, place.Path);

        QuickPanel.Children.Add(new TextBlock
        {
            Text = "此电脑",
            Style = (Style)FindResource("SectionLabel"),
            Margin = new Thickness(8, 14, 0, 5),
        });

        foreach (var drive in FileSystemService.Drives())
            AddNavButton($"{drive.Letter}:  {drive.Label}", drive.Path);
    }

    private void AddNavButton(string label, string path)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = label,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
            Style = (Style)FindResource("SideItemButton"),
            Height = 32,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 0, 10, 0),
            ToolTip = path,
        };
        btn.Tag = path;
        btn.Click += (_, _) => _ = NavigateAsync(path);

        _navButtons.Add((btn, path));
        QuickPanel.Children.Add(btn);
    }

    private void RefreshNavHighlight()
    {
        foreach (var (btn, path) in _navButtons)
        {
            bool active = string.Equals(
                path.TrimEnd('\\'), _cwd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            btn.Tag = active ? "active" : path;
        }
    }

    // ============================================================ 浏览

    private async Task NavigateAsync(string? rawPath, string? selectName = null)
    {
        string? path = NormalizePath(rawPath);
        if (path == null)
        {
            SetStatus("路径无效", true);
            return;
        }
        if (!Directory.Exists(path))
        {
            SetStatus("文件夹不存在：" + path, true);
            return;
        }

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        int gen = ++_navGeneration;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 列举 + 过滤 + 排序全部放到后台，界面线程只做一次整表替换
            var view = await Task.Run(() =>
            {
                var listed = FileSystemService.List(path, _showHidden, cts.Token, _state);
                if (_folderMode) listed = listed.Where(i => i.IsDir).ToList();
                return FileSystemService.Arrange(listed, SortKey.Name, false, null);
            }, cts.Token);

            if (cts.IsCancellationRequested || gen != _navGeneration) return;

            DialogTakeover.Log($"nav '{path}' {sw.ElapsedMilliseconds}ms items={view.Count}");

            _allItems.Clear();
            _allItems.AddRange(view);
            ApplyFilter();

            _cwd = path;
            _lastDir = path;
            AddressBox.Text = path;

            try { UpBtn.IsEnabled = Directory.GetParent(path) != null; }
            catch { UpBtn.IsEnabled = false; }

            if (!string.IsNullOrEmpty(selectName)) SelectByName(selectName);
            RefreshNavHighlight();
            FileList.Focus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            EmptyText.Text = "无法打开：" + ex.Message;
            EmptyText.Visibility = Visibility.Visible;
        }
    }

    private void SelectByName(string name)
    {
        foreach (var item in _items)
        {
            if (!string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            FileList.SelectedItem = item;
            FileList.ScrollIntoView(item);
            return;
        }
    }

    private string? NormalizePath(string? raw)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')).Trim();
            if (p.Length == 0) return null;
            if (!Path.IsPathRooted(p))
            {
                string baseDir = _cwd.Length > 0 ? _cwd : ResolveInitialDir();
                p = Path.Combine(baseDir, p);
            }
            return Path.GetFullPath(p);
        }
        catch
        {
            return null;
        }
    }

    private void GoUp()
    {
        try
        {
            var parent = Directory.GetParent(_cwd);
            if (parent == null) return;
            string child = Path.GetFileName(_cwd.TrimEnd('\\'));
            _ = NavigateAsync(parent.FullName, child.Length > 0 ? child : null);
        }
        catch { }
    }

    // ============================================================ 文件类型

    private void BuildFileTypeMenu()
    {
        var menu = new ContextMenu();
        _typeMenuItems.Clear();

        for (int i = 0; i < _types.Count; i++)
        {
            int index = i;
            var item = new MenuItem { Header = _types[i] };
            item.Click += (_, _) => SelectFileType(index);
            _typeMenuItems.Add(item);
            menu.Items.Add(item);
        }

        FileTypeBtn.ContextMenu = menu;
        UpdateTypeMenuMarks();
    }

    private void UpdateTypeMenuMarks()
    {
        for (int i = 0; i < _typeMenuItems.Count; i++)
            _typeMenuItems[i].FontWeight = i == _selectedTypeIndex
                ? FontWeights.SemiBold
                : FontWeights.Normal;
    }

    private void FileTypeBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogTakeover.Log("type button clicked, menu=" + (FileTypeBtn.ContextMenu == null ? "null" : "ok"));
        if (FileTypeBtn.ContextMenu is not { } menu) return;
        menu.PlacementTarget = FileTypeBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SelectFileType(int index)
    {
        if (index < 0 || index >= _types.Count || index == _selectedTypeIndex) return;

        DialogTakeover.Log($"select type index={index} label='{_types[index]}'");

        _selectedTypeIndex = index;
        FileTypeText.Text = _types[index];
        UpdateTypeMenuMarks();

        string newExt = PrimaryExtension(_types[index]);
        if (_isSave) UpdateSaveExtension(newExt);
        else _lastTypeExt = newExt;

        ApplyFilter();
        FileNameBox.Focus();
    }

    /// <summary>另存为时切换类型，按原生习惯同步文件名里的扩展名。</summary>
    private void UpdateSaveExtension(string newExt)
    {
        string oldExt = _lastTypeExt;
        _lastTypeExt = newExt;

        string name = FileNameBox.Text.Trim();
        if (name.Length == 0 || newExt.Length == 0) return;

        if (oldExt.Length > 0 && name.EndsWith(oldExt, StringComparison.OrdinalIgnoreCase))
        {
            FileNameBox.Text = name[..^oldExt.Length] + newExt;
            return;
        }
        if (Path.GetExtension(name).Length == 0) FileNameBox.Text = name + newExt;
    }

    /// <summary>按当前文件类型过滤列表（文件夹始终显示，与原生一致）。</summary>
    private void ApplyFilter()
    {
        var patterns = _types.Count > 0 ? PatternsOf(_types[_selectedTypeIndex]) : Array.Empty<string>();
        bool all = patterns.Length == 0 || patterns.Any(p => p is "*.*" or "*");

        var view = new List<FileItem>(_allItems.Count);
        foreach (var item in _allItems)
        {
            if (item.IsDir || all || MatchesPattern(item.Name, patterns))
                view.Add(item);
        }

        // 整表替换：避免逐条 CollectionChanged 造成大目录下的卡顿
        _items = view;
        FileList.ItemsSource = view;

        bool onlyFolders = _allItems.Count > 0 && _allItems.All(i => i.IsDir);
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _folderMode
            ? "此文件夹下没有子文件夹"
            : _allItems.Count == 0 ? "此文件夹为空"
            : onlyFolders ? "此文件夹下没有文件"
            : "没有符合当前文件类型的项目";
    }

    private static string[] PatternsOf(string label)
    {
        int open = label.LastIndexOf('(');
        int close = label.LastIndexOf(')');
        if (open < 0 || close <= open + 1) return Array.Empty<string>();

        string inside = label[(open + 1)..close];
        return inside
            .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();
    }

    /// <summary>类型标签里的第一个具体扩展名（"文本文档 (*.txt)" → ".txt"）。</summary>
    private static string PrimaryExtension(string label)
    {
        foreach (var pattern in PatternsOf(label))
        {
            if (pattern is "*.*" or "*") continue;
            string ext = pattern.TrimStart('*');
            if (ext.StartsWith(".", StringComparison.Ordinal) && ext.Length > 1) return ext;
        }
        return "";
    }

    private static bool MatchesPattern(string fileName, string[] patterns)
    {
        string ext = Path.GetExtension(fileName);
        if (ext.Length == 0) return false;

        foreach (var pattern in patterns)
        {
            if (pattern is "*.*" or "*") return true;
            string suffix = pattern.TrimStart('*');
            if (suffix.Length > 0 && ext.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ============================================================ 确认 / 取消

    private async Task ConfirmAsync()
    {
        if (_busy) return;

        string path;
        bool acceptOverwrite = false;
        if (_folderMode)
        {
            path = FileList.SelectedItem is FileItem { IsDir: true } selected
                ? selected.FullPath
                : _cwd;
        }
        else
        {
            var picked = _multiSelect
                ? FileList.SelectedItems.Cast<FileItem>()
                    .Where(x => !x.IsDir).Select(x => x.FullPath).ToList()
                : new List<string>();
            string typed = FileNameBox.Text.Trim().Trim('"');

            if (_multiSelect && picked.Count > 1)
            {
                // 原生多选返回格式：空格分隔的带引号完整路径
                path = string.Join(" ", picked.Select(p => "\"" + p + "\""));
            }
            else
            {
                if (typed.Length == 0)
                {
                    if (FileList.SelectedItem is not FileItem item)
                    {
                        SetStatus("请选择或输入文件", true);
                        return;
                    }
                    typed = item.IsDir ? item.FullPath : item.Name;
                }

                // 输入的是已存在的文件夹时，和原生一样先进入该文件夹
                try
                {
                    if (Directory.Exists(typed))
                    {
                        await NavigateAsync(typed);
                        return;
                    }
                    if (Directory.Exists(Path.Combine(_cwd, typed)))
                    {
                        await NavigateAsync(Path.Combine(_cwd, typed));
                        return;
                    }
                }
                catch { }

                path = NormalizePath(typed) ?? typed;

                // 另存为：按所选文件类型补全扩展名（原生保存类型的行为）
                if (_isSave && Path.GetExtension(path).Length == 0)
                {
                    string ext = _types.Count > 0 ? PrimaryExtension(_types[_selectedTypeIndex]) : "";
                    if (ext.Length > 0) path += ext;
                }
            }

            if (_isSave)
            {
                if (File.Exists(path))
                {
                    // 原生另存为会先问「是否替换」；接管窗口里先确认，确认后自动响应原生提示
                    var answer = MessageBox.Show(this,
                        $"「{Path.GetFileName(path)}」已存在。\n要替换它吗？",
                        "确认另存为", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes)
                    {
                        SetStatus("已取消覆盖");
                        return;
                    }
                }
                acceptOverwrite = true;
            }
        }

        if (_folderMode && !Directory.Exists(path))
        {
            SetStatus("文件夹不存在", true);
            return;
        }
        if (path.Length == 0) return;

        _busy = true;
        ConfirmBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        ConfirmBtn.Content = "正在回填…";
        SetStatus("正在回填到原对话框…");

        // 跨进程回填放在后台线程，界面绝不阻塞
        bool ok = await Task.Run(() => DialogTakeover.Complete(path, acceptOverwrite));
        _busy = false;

        if (ok)
        {
            _completed = true;
            Close();
            return;
        }

        _completed = true;
        string error = DialogTakeover.LastError.Length > 0
            ? DialogTakeover.LastError
            : "回填失败";
        MessageBox.Show(this, error + "\n\n已恢复系统原生对话框。", "千奈资源管理喵",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        Close();
    }

    private void CancelAndClose()
    {
        if (_busy) return;
        _completed = true;
        DialogTakeover.CancelDialog();   // 与原生一致：取消即让来源程序收到取消
        Close();
    }

    /// <summary>关闭接管开关时使用：不取消来源程序的对话框，交给 DialogTakeover.Stop 恢复原生。</summary>
    internal void CloseForStop()
    {
        _completed = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy && !_completed)
        {
            e.Cancel = true;
            return;
        }
        if (!_completed)
        {
            _completed = true;
            DialogTakeover.CancelDialog();
        }
        base.OnClosing(e);
    }

    private static bool ExplorerShowsHidden()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            if (key?.GetValue("Hidden") is int value) return value == 1;
        }
        catch
        {
            // 读不到就按「不显示」
        }
        return false;
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = error
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("TextFaintBrush");
    }

    // ============================================================ 事件

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelAndClose();
            return;
        }
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            _ = NavigateAsync(_cwd);
        }
    }

    private void FileList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (FileList.SelectedItem is FileItem { IsDir: true } dir)
            {
                _ = NavigateAsync(dir.FullPath);
                return;
            }
            if (!_folderMode) _ = ConfirmAsync();
            return;
        }

        if (e.Key == Key.Back || (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            e.Handled = true;
            GoUp();
        }
    }

    private void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileList.SelectedItem is not FileItem item) return;
        if (item.IsDir)
        {
            _ = NavigateAsync(item.FullPath);
            return;
        }
        if (!_folderMode) _ = ConfirmAsync();
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_folderMode) return;

        if (_multiSelect)
        {
            var files = FileList.SelectedItems.Cast<FileItem>()
                .Where(x => !x.IsDir).ToList();
            FileNameBox.Text = files.Count switch
            {
                0 => "",
                1 => files[0].Name,
                _ => string.Join(" ", files.Select(f => "\"" + f.Name + "\"")),
            };
        }
        else if (FileList.SelectedItem is FileItem { IsDir: false } file)
        {
            FileNameBox.Text = file.Name;
        }

        UpdatePreview();
    }

    // ============================================================ 预览面板（图片 + 滚轮缩放 + 双击复位）

    private static readonly HashSet<string> PreviewExts = new(StringComparer.OrdinalIgnoreCase)
    { "png", "jpg", "jpeg", "bmp", "gif", "tif", "tiff", "ico", "webp" };

    private CancellationTokenSource? _pvCts;
    private double _pvFitW, _pvFitH;   // 初始适配视口的尺寸（双击复位目标）

    private void SetPreviewEmpty(string text)
    {
        PreviewEmpty.Text = text;
        PreviewEmpty.Visibility = Visibility.Visible;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
    }

    /// <summary>按当前选中项刷新预览面板（图片异步加载到内存解码，避免锁定文件）。</summary>
    private void UpdatePreview()
    {
        _pvCts?.Cancel();
        PreviewName.Text = "";
        PreviewScroll.ScrollToVerticalOffset(0);
        PreviewScroll.ScrollToHorizontalOffset(0);

        if (FileList.SelectedItem is not FileItem { IsDir: false } f)
        {
            SetPreviewEmpty("选中文件可预览\n\n滚轮缩放 · 双击复位");
            return;
        }

        PreviewName.Text = f.Name;
        var ext = Path.GetExtension(f.Name).TrimStart('.');
        if (!PreviewExts.Contains(ext))
        {
            SetPreviewEmpty("该类型没有预览");
            return;
        }

        PreviewEmpty.Visibility = Visibility.Visible;
        PreviewEmpty.Text = "加载中…";
        var cts = _pvCts = new CancellationTokenSource();
        var path = f.FullPath;

        _ = Task.Run(async () =>
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);   // 复制到内存：对话框场景文件可能被占用，不能锁
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_completed || cts.IsCancellationRequested) return;
                    SetPreviewEmpty("预览加载失败：" + ex.Message);
                });
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (_completed || cts.IsCancellationRequested) return;
                try
                {
                    var bmp = new BitmapImage();
                    using var ms = new MemoryStream(bytes);
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();

                    double vw = PreviewScroll.ViewportWidth > 10 ? PreviewScroll.ViewportWidth : 190;
                    double vh = PreviewScroll.ViewportHeight > 10 ? PreviewScroll.ViewportHeight : 300;
                    double fit = Math.Min(Math.Min(vw / bmp.PixelWidth, vh / bmp.PixelHeight), 1.0);   // 小图不放大
                    PreviewImage.Source = bmp;
                    PreviewImage.Width = _pvFitW = Math.Max(20, bmp.PixelWidth * fit);
                    PreviewImage.Height = _pvFitH = Math.Max(20, bmp.PixelHeight * fit);
                    PreviewImage.Visibility = Visibility.Visible;
                    PreviewEmpty.Visibility = Visibility.Collapsed;
                    PreviewScroll.ScrollToVerticalOffset(0);
                    PreviewScroll.ScrollToHorizontalOffset(0);
                }
                catch
                {
                    SetPreviewEmpty("预览加载失败");
                }
            });
        }, cts.Token);
    }

    /// <summary>滚轮缩放预览图（40px~8000px 布局级缩放，可滚动查看放大细节）。</summary>
    private void PreviewImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImage.Source == null) return;
        e.Handled = true;
        double factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        double nw = Math.Clamp(PreviewImage.Width * factor, 40, 8000);
        double ratio = nw / PreviewImage.Width;
        PreviewImage.Width = nw;
        PreviewImage.Height = PreviewImage.Height * ratio;
    }

    /// <summary>双击预览图复位到初始适配尺寸。</summary>
    private void PreviewImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && PreviewImage.Source != null)
        {
            e.Handled = true;
            PreviewImage.Width = _pvFitW;
            PreviewImage.Height = _pvFitH;
            PreviewScroll.ScrollToVerticalOffset(0);
            PreviewScroll.ScrollToHorizontalOffset(0);
        }
    }

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = NavigateAsync(AddressBox.Text);
    }

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = NavigateAsync(_cwd);

    /// <summary>在当前目录新建文件夹（命名与主窗口一致：新建文件夹 → 递增后缀），完成后刷新并选中。</summary>
    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_cwd) || !Directory.Exists(_cwd))
        {
            SetStatus("当前位置不支持新建文件夹", true);
            return;
        }

        string name = "新建文件夹";
        int i = 2;
        while (Directory.Exists(Path.Combine(_cwd, name)))
            name = $"新建文件夹 ({i++})";

        try
        {
            Directory.CreateDirectory(Path.Combine(_cwd, name));
        }
        catch (Exception ex)
        {
            SetStatus("新建失败：" + ex.Message, true);
            return;
        }

        await NavigateAsync(_cwd, name);
        SetStatus($"已新建文件夹「{name}」");
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => _ = ConfirmAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelAndClose();

    private void Close_Click(object sender, RoutedEventArgs e) => CancelAndClose();

    private void FileNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = ConfirmAsync();
    }
}
