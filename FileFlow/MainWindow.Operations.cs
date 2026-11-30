using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FileFlow.Models;
using FileFlow.Services;
using FileFlow.Views;

namespace FileFlow;

/// <summary>主窗口的第二部分：撤销栈、系统剪贴板、框选、以及资源管理器的常规操作。</summary>
public partial class MainWindow
{
    // ============================================================ 撤销 / 重做
    private readonly List<IUndoAction> _undo = new();
    private readonly List<IUndoAction> _redo = new();

    private interface IUndoAction
    {
        string Label { get; }
        /// <summary>是否支持重做（复制/解压等没有源信息的操作不支持）。</summary>
        bool CanRedo { get; }
        void Undo();
        void Redo();
    }

    private sealed class UndoRename : IUndoAction
    {
        public string Label => "重命名";
        public bool CanRedo => true;
        public List<(string Old, string New)> Pairs { get; init; } = new();

        public void Undo()
        {
            var back = Pairs.Select(p => (p.New, Path.GetFileName(p.Old))).ToList();
            FileSystemService.RenameMany(back);
        }

        public void Redo()
        {
            var again = Pairs.Select(p => (p.Old, Path.GetFileName(p.New))).ToList();
            FileSystemService.RenameMany(again);
        }
    }

    private sealed class UndoMove : IUndoAction
    {
        public string Label => "移动";
        public bool CanRedo => true;
        public List<(string From, string To)> Pairs { get; init; } = new();

        public void Undo()
        {
            foreach (var (from, to) in Pairs)
            {
                try
                {
                    string? destDir = Path.GetDirectoryName(from);
                    if (destDir == null) continue;
                    string target = Path.Combine(destDir, Path.GetFileName(to));
                    if (!File.Exists(target) && !Directory.Exists(target))
                    {
                        if (Directory.Exists(to)) Directory.Move(to, target);
                        else if (File.Exists(to)) File.Move(to, target);
                    }
                }
                catch { }
            }
        }

        public void Redo()
        {
            foreach (var (from, to) in Pairs)
            {
                try
                {
                    string? destDir = Path.GetDirectoryName(to);
                    if (destDir == null) continue;
                    if (!Directory.Exists(destDir) && !File.Exists(destDir)) continue;
                    if (Directory.Exists(from)) Directory.Move(from, to);
                    else if (File.Exists(from)) File.Move(from, to);
                }
                catch { }
            }
        }
    }

    private sealed class UndoCreate : IUndoAction
    {
        public string Label { get; init; } = "新建";
        public bool CanRedo => false;
        public List<string> Paths { get; init; } = new();

        public void Undo() => Native.Recycle(Paths);
        public void Redo() { }
    }

    /// <summary>删除到回收站：撤销 = 从回收站按原路径还原。</summary>
    private sealed class UndoDelete : IUndoAction
    {
        public string Label => "删除";
        public bool CanRedo => true;
        public List<string> Paths { get; init; } = new();

        public void Undo() => ShellNamespaceService.RestoreByOriginalPath(Paths);
        public void Redo() => Native.Recycle(Paths);
    }

    private void PushUndo(IUndoAction action)
    {
        _undo.Add(action);
        if (_undo.Count > 50) _undo.RemoveAt(0);
        _redo.Clear();   // 新操作让重做链失效
    }

    private async void UndoLast()
    {
        if (_undo.Count == 0) { ShowToast("没有可以撤销的操作"); return; }

        var action = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);

        try { await Task.Run(action.Undo); }
        catch (Exception ex) { ShowToast("撤销失败：" + ex.Message, true); return; }

        if (action.CanRedo) _redo.Add(action);
        ShowToast($"已撤销：{action.Label}");
        await ReloadAsync(keepSelection: false);
    }

    private async void RedoLast()
    {
        if (_redo.Count == 0) { ShowToast("没有可以重做的操作"); return; }

        var action = _redo[^1];
        try { await Task.Run(action.Redo); }
        catch (Exception ex) { ShowToast("重做失败：" + ex.Message, true); return; }

        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(action);
        ShowToast($"已重做：{action.Label}");
        await ReloadAsync(keepSelection: false);
    }

    // ============================================================ 系统剪贴板
    private static (List<string> Paths, bool Cut) ReadClipboardFiles()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return (new(), false);
            if (data.GetData(DataFormats.FileDrop) is not string[] arr) return (new(), false);

            bool cut = false;
            if (data.GetDataPresent("Preferred DropEffect"))
            {
                object fx = data.GetData("Preferred DropEffect");
                // 该值可能以流 / 字节数组 / 整数任一形式返回，都按 DWORD(1=复制,2=移动) 解析
                if (fx is MemoryStream ms2)
                {
                    var buf = new byte[4];
                    ms2.Position = 0;
                    if (ms2.Read(buf, 0, 4) == 4) cut = BitConverter.ToInt32(buf, 0) == 2;
                }
                else if (fx is byte[] bytes && bytes.Length >= 4)
                {
                    cut = BitConverter.ToInt32(bytes, 0) == 2;
                }
                else if (fx is int i)
                {
                    cut = i == 2;
                }
            }

            return (arr.Where(p => !string.IsNullOrWhiteSpace(p)).ToList(), cut);
        }
        catch
        {
            return (new(), false);
        }
    }

    private static bool ClipboardHasFiles()
    {
        try { return Clipboard.ContainsFileDropList(); }
        catch { return false; }
    }

    /// <summary>把路径写进系统剪贴板（CF_HDROP），资源管理器也能粘贴。</summary>
    private void SetClipboard(bool cut)
    {
        if (SelectedItemsList().Any(i => i.ZipPath.Length > 0))
        {
            ShowToast("请先解压压缩包内的文件再复制/剪切", true);
            return;
        }
        var paths = SelectedPaths();
        if (paths.Count == 0) return;

        // 深度加密条目：先解密出临时副本再放剪贴板（外部程序无法读取密文 blob）
        bool hasVault = paths.Any(VaultService.IsVirtualPath);
        if (hasVault)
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

        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

        // 私密空间条目按复制处理：外部粘贴的是临时副本，原文件不动
        string? err = Native.SetClipboardFiles(helper.Handle, paths.ToArray(), cut && !hasVault);
        if (err != null)
        {
            ShowToast("复制失败：" + err, true);
            return;
        }

        ShowToast(hasVault
            ? $"已复制 {paths.Count} 项的解密副本（私密空间原文件保留）"
            : cut ? $"已剪切 {paths.Count} 项" : $"已复制 {paths.Count} 项");
    }

    // ============================================================ 侧栏右键
    private void Sidebar_RightDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        var btn = FindAncestor<Button>(src);
        if (btn?.CommandParameter is not string path || path.Length == 0) return;

        bool isFav = _state.Favorites.Any(f =>
            string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        btn.ContextMenu = BuildSidebarMenu(path, isFav);
    }

    private ContextMenu BuildSidebarMenu(string path, bool isFavorite)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Mi("打开", "Ico.Folder", () => _ = NavigateAsync(path)));
        menu.Items.Add(Mi("在新窗口中打开", "Ico.ArrowRight", () => OpenInNewWindow(path)));

        // 驱动器：弹系统原生菜单，复用格式化、弹出、BitLocker、优化驱动器、检查磁盘等维护项
        bool isDrive = path.Length is 2 or 3 && path[1] == ':' && IsRootPath(path);
        if (isDrive)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("系统菜单（格式化 / 弹出 / BitLocker / 优化 / 检查磁盘）", "Ico.Drive",
                () => ShowDriveSystemMenu(path)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("复制路径", "Ico.Copy", () => CopyText(path)));

        // 云盘 / NAS 自定义条目：映射为网络驱动器 / 移除
        bool isNetLoc = _state.NetworkLocations.Any(f =>
            string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (isNetLoc)
        {
            var loc = _state.NetworkLocations.First(f =>
                string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

            // UNC 共享可以映射成盘符，映射后所有程序都能像本地盘一样访问
            if (path.StartsWith("\\\\"))
            {
                string? letter = NetConnectionService.FirstFreeDriveLetter();
                menu.Items.Add(Mi(letter != null ? $"映射网络驱动器（{letter}）" : "映射网络驱动器（无可用盘符）",
                    "Ico.Drive", () => MapNetworkDriveFor(loc), enabled: letter != null));
            }
            menu.Items.Add(Mi("从侧栏移除", "Ico.Trash", () => RemoveNetworkLocation(path)));
        }

        // 任意已映射的网络盘（不一定在自定义 NAS 列表里）都可断开
        if (isDrive && NetConnectionService.IsMappedDrive(path))
        {
            menu.Items.Add(Mi("断开网络驱动器", "Ico.Close", () => UnmapNetworkDrive(path)));
        }

        if (isFavorite)
            menu.Items.Add(Mi("从收藏中移除", "Ico.Star", () => ToggleFavoritePath(path)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("属性", "Ico.Info", () => ShowNativeProperties(path)));
        return menu;
    }

    /// <summary>驱动器的系统原生菜单（格式化 / 弹出 / BitLocker / 优化 / 检查磁盘都由系统提供）。</summary>
    private void ShowDriveSystemMenu(string driveRoot)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!SystemContextMenu.Show(hwnd, new[] { driveRoot }))
            ShowToast("该系统位置没有可用的原生菜单项", true);
    }

    /// <summary>把 NAS 条目映射成网络驱动器并加入侧栏。</summary>
    private void MapNetworkDriveFor(FavoriteEntry loc)
    {
        string? letter = NetConnectionService.FirstFreeDriveLetter();
        if (letter == null) { ShowToast("没有可用的盘符", true); return; }

        Mouse.OverrideCursor = Cursors.Wait;
        string? err;
        try
        {
            err = NetConnectionService.MapNetworkDrive(loc.Path, letter, loc.User, loc.EncryptedPassword);
        }
        finally { Mouse.OverrideCursor = null; }

        if (err != null) { ShowToast("映射失败：" + err, true); return; }

        ShowToast($"已映射为 {letter}");
        _ = ReloadDrivesAndNavigate(letter + "\\");
    }

    /// <summary>断开映射的驱动器并刷新侧栏。</summary>
    private void UnmapNetworkDrive(string driveRoot)
    {
        string letter = driveRoot.TrimEnd('\\');
        if (!ConfirmWindow.Ask(this, $"断开网络驱动器 {letter}？",
                "断开后该盘符会从侧栏消失，正在使用其中的文件可能中断。", "", "断开"))
            return;

        string? err = NetConnectionService.UnmapNetworkDrive(letter);
        if (err != null) { ShowToast(err, true); return; }
        ShowToast($"已断开 {letter}");
        _ = RefreshDrivesAsync();
    }

    private async Task ReloadDrivesAndNavigate(string path)
    {
        await RefreshDrivesAsync();
        await NavigateAsync(path);
    }

    private void RemoveNetworkLocation(string path)
    {
        var loc = _state.NetworkLocations.FirstOrDefault(f =>
            string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (loc == null) return;

        _state.NetworkLocations.Remove(loc);
        StateStore.Save(_state);
        RefreshNetworkLocations();
        ShowToast($"已从侧栏移除「{loc.Name}」");
    }

    private void OpenInNewWindow(string path)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) { ShowToast("无法定位程序位置", true); return; }
            Process.Start(new ProcessStartInfo(exe, $"\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            ShowToast("打开新窗口失败：" + ex.Message, true);
        }
    }

    private void ToggleFavoritePath(string path)
    {
        var existing = _state.Favorites.FirstOrDefault(f =>
            string.Equals(f.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            _state.Favorites.Remove(existing);
            ShowToast("已从收藏移除");
        }
        else
        {
            _state.Favorites.Add(new FavoriteEntry
            {
                Name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path,
                Path = path,
            });
            ShowToast("已加入收藏");
        }

        StateStore.Save(_state);
        FavList.ItemsSource = null;
        FavList.ItemsSource = _state.Favorites;
        FavEmpty.Visibility = _state.Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSidebarActive();
    }

    // ============================================================ 常规操作
    private void CopyText(string text)
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

        string? err = Native.SetClipboardText(helper.Handle, text);
        if (err != null)
        {
            ShowToast("复制失败：" + err, true);
            return;
        }
        ShowToast("已复制到剪贴板");
    }

    private void CopySelectedPaths()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) { CopyText(_cwd); return; }
        CopyText(string.Join(Environment.NewLine, sel.Select(i => i.FullPath)));
    }

    private void OpenWith(FileItem item)
    {
        if (!Native.ShowOpenWith(this, RealPath(item)))
            ShowToast("无法打开“打开方式”对话框", true);
    }

    private void DeletePermanent()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;

        var safe = new List<string>();
        foreach (var it in sel)
        {
            if (it.ZipPath.Length > 0) continue;
            string p = it.FullPath.TrimEnd('\\');
            if (p.Length <= 2 || IsRootPath(p)) continue;
            if (string.Equals(p, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(p, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    StringComparison.OrdinalIgnoreCase)) continue;
            safe.Add(it.FullPath);
        }

        if (safe.Count == 0) { ShowToast("出于安全考虑，不能删除该位置", true); return; }

        string detail = string.Join("\n", safe.Take(6).Select(Path.GetFileName));
        if (safe.Count > 6) detail += $"\n…等 {safe.Count} 项";

        if (!ConfirmWindow.Ask(this, "永久删除这些项目？",
                "不会进回收站，删除后无法还原。", detail, "永久删除", danger: true))
            return;

        string? err = Native.DeletePermanent(safe);
        if (err != null) { ShowToast(err, true); return; }

        ShowToast($"已永久删除 {safe.Count} 项");
        _ = ReloadAsync(keepSelection: false);
    }

    private void CreateShortcut()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;

        // 深度加密条目没有真实文件路径，快捷方式指向临时副本没有意义
        if (sel.Any(i => VaultService.IsVirtualPath(i.FullPath)))
        {
            ShowToast("深度加密文件不支持创建快捷方式", true);
            return;
        }

        int ok = 0;
        foreach (var item in sel)
        {
            string dir = Path.GetDirectoryName(item.FullPath) ?? _cwd;
            string stem = Path.GetFileNameWithoutExtension(item.Name);
            string name = FileSystemService.UniqueName(dir, stem + " - 快捷方式.lnk");
            if (ShellLink.Create(item.FullPath, Path.Combine(dir, name)) == null) ok++;
        }

        if (ok == 0) { ShowToast("创建快捷方式失败", true); return; }
        ShowToast($"已创建 {ok} 个快捷方式");
        _ = ReloadAsync(keepSelection: false);
    }

    private void CompressToZip()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;

        // 深度加密的私密空间根目录：zip 会以明文落在 blob 旁边，禁止
        if (VaultService.IsVaultRoot(_cwd))
        {
            ShowToast("深度加密模式下请先把文件移出私密空间再压缩", true);
            return;
        }

        string baseName = sel.Count == 1
            ? Path.GetFileNameWithoutExtension(sel[0].Name)
            : (Path.GetFileName(_cwd.TrimEnd('\\')) is { Length: > 0 } n ? n : "压缩文件");

        string zipName = FileSystemService.UniqueName(_cwd, baseName + ".zip");
        string zipPath = Path.Combine(_cwd, zipName);

        // 深度加密条目 → 解密临时副本再压缩
        var resolved = sel.Select(i => RealPath(i)).ToList();

        // 外部程序：按参数模板压缩（输出扩展名 .zip，程序据扩展名决定格式）
        if (IsExternalHandler(_state.ArchiveCompressHandler))
        {
            string args = ArchiveRunner.BuildArgs(_state.ArchiveCompressArgs, zipPath,
                null, resolved);
            if (!ArchiveRunner.Run(_state.ArchiveCompressHandler, args, out var err))
            {
                ShowToast("调用压缩程序失败：" + err, true);
                return;
            }
            ShowToast($"已调用外部程序压缩为 {zipName}");
            _ = ReloadAsync(keepSelection: false);
            return;
        }

        try
        {
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var item in sel)
                AddToZip(zip, RealPath(item), Path.GetFileName(item.FullPath.TrimEnd('\\')));
        }
        catch (Exception ex)
        {
            ShowToast("压缩失败：" + ex.Message, true);
            try { File.Delete(zipPath); } catch { }
            return;
        }

        ShowToast($"已压缩 {sel.Count} 项为 {zipName}");
        PushUndo(new UndoCreate { Label = "压缩", Paths = new List<string> { zipPath } });
        _ = ReloadAsync(keepSelection: false);
    }

    private static void AddToZip(ZipArchive zip, string path, string entryName)
    {
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path))
            {
                try { zip.CreateEntryFromFile(file, entryName + "/" + Path.GetFileName(file)); }
                catch { }
            }
            foreach (var sub in Directory.EnumerateDirectories(path))
                AddToZip(zip, sub, entryName + "/" + Path.GetFileName(sub));
        }
        else if (File.Exists(path))
        {
            zip.CreateEntryFromFile(path, entryName);
        }
    }

    private void ExtractZip(FileItem item)
    {
        // 深度加密的私密空间根目录：解压会把明文文件落在 blob 旁边，禁止
        if (VaultService.IsVaultRoot(_cwd))
        {
            ShowToast("深度加密模式下请先把文件移出私密空间再解压", true);
            return;
        }

        string destName = Path.GetFileNameWithoutExtension(item.Name);
        string dest = Path.Combine(_cwd, FileSystemService.UniqueName(_cwd, destName));

        // 虚拟加密条目 → 解密到临时文件再解压
        string zipPath = RealPath(item);

        // 外部程序：先建目标目录，再按参数模板解压
        if (IsExternalHandler(_state.ArchiveExtractHandler))
        {
            try { Directory.CreateDirectory(dest); } catch { }
            string args = ArchiveRunner.BuildArgs(_state.ArchiveExtractArgs, zipPath, dest);
            if (!ArchiveRunner.Run(_state.ArchiveExtractHandler, args, out var err))
            {
                ShowToast("调用解压程序失败：" + err, true);
                return;
            }
            ShowToast($"已调用外部程序解压到「{Path.GetFileName(dest)}」");
            _ = ReloadAsync(keepSelection: false);
            return;
        }

        try
        {
            ZipFile.ExtractToDirectory(zipPath, dest);
        }
        catch (Exception ex)
        {
            ShowToast("解压失败：" + ex.Message, true);
            return;
        }

        ShowToast("已解压到「" + Path.GetFileName(dest) + "」");
        PushUndo(new UndoCreate { Label = "解压", Paths = new List<string> { dest } });
        _ = ReloadAsync(keepSelection: false);
    }

    private async void NewFileOfType(ShellNewType type)
    {
        // 深度加密的私密空间根目录是加密仓库，不支持新建文件
        if (VaultService.IsVaultRoot(_cwd))
        {
            ShowToast("深度加密模式下不支持新建文件，请先把文件移入私密空间", true);
            return;
        }

        string baseName = "新建 " + type.DisplayName;
        string name = baseName + type.Extension;
        int i = 2;
        while (File.Exists(Path.Combine(_cwd, name)) || Directory.Exists(Path.Combine(_cwd, name)))
            name = $"{baseName} ({i++}){type.Extension}";

        string path = Path.Combine(_cwd, name);
        try
        {
            if (type.TemplatePath != null) File.Copy(type.TemplatePath, path, overwrite: false);
            else File.WriteAllBytes(path, type.Data ?? Array.Empty<byte>());
        }
        catch (Exception ex)
        {
            ShowToast("新建失败：" + ex.Message, true);
            return;
        }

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

    // ============================================================ 复制到 / 移动到（任选文件夹）
    private void CopyToFolder()
    {
        if (PickDestinationFolder("复制到…", out string dest))
            CopyFiles(SelectedPaths(), dest);
    }

    private void MoveToFolder()
    {
        if (PickDestinationFolder("移动到…", out string dest))
            MoveFiles(SelectedPaths(), dest);
    }

    /// <summary>弹系统文件夹选择框，返回所选目标目录。取消或选不到则返回 false。</summary>
    private bool PickDestinationFolder(string title, out string dest)
    {
        dest = "";
        if (SelectedItemsList().Count == 0) return false;

        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            InitialDirectory = Directory.Exists(_cwd) ? _cwd : "",
        };

        if (dlg.ShowDialog(this) != true) return false;

        string chosen = dlg.FolderName;
        if (string.IsNullOrEmpty(chosen) || !Directory.Exists(chosen))
        {
            ShowToast("未选择有效文件夹", true);
            return false;
        }

        dest = chosen;
        return true;
    }

    // ============================================================ 框选
    private bool _marquee;
    private Point _marqueeOrigin;
    private HashSet<string> _marqueeBase = new(StringComparer.OrdinalIgnoreCase);

    private void BeginMarquee(UIElement source, MouseButtonEventArgs e)
    {
        _marquee = true;
        _marqueeOrigin = e.GetPosition(MarqueeLayer);
        _marqueeBase = (Keyboard.Modifiers & ModifierKeys.Control) != 0
            ? new HashSet<string>(_selected, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 框选改变选择方式，旧的 Shift 锚点/键盘光标作废，避免后续 Shift+点击用过期索引
        _multiAnchor = -1;
        _multiCursor = -1;

        Canvas.SetLeft(MarqueeRect, _marqueeOrigin.X);
        Canvas.SetTop(MarqueeRect, _marqueeOrigin.Y);
        MarqueeRect.Width = 0;
        MarqueeRect.Height = 0;
        MarqueeRect.Visibility = Visibility.Visible;

        _selected.Clear();
        SyncSelectionVisuals();

        source.CaptureMouse();
    }

    private void UpdateMarquee(MouseEventArgs e)
    {
        var p = e.GetPosition(MarqueeLayer);
        double x = Math.Min(p.X, _marqueeOrigin.X);
        double y = Math.Min(p.Y, _marqueeOrigin.Y);
        double w = Math.Abs(p.X - _marqueeOrigin.X);
        double h = Math.Abs(p.Y - _marqueeOrigin.Y);

        Canvas.SetLeft(MarqueeRect, x);
        Canvas.SetTop(MarqueeRect, y);
        MarqueeRect.Width = w;
        MarqueeRect.Height = h;

        var rect = new Rect(x, y, w, h);
        var now = new HashSet<string>(_marqueeBase, StringComparer.OrdinalIgnoreCase);

        var host = MarqueeLayer.Parent as FrameworkElement;
        if (host != null)
        {
            foreach (var container in FindVisualChildren<ListBoxItem>(ActiveList))
            {
                if (container.DataContext is not FileItem fi) continue;
                if (container.ActualWidth <= 0) continue;

                Rect bounds;
                try
                {
                    bounds = container.TransformToAncestor(host)
                        .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
                }
                catch { continue; }

                if (rect.IntersectsWith(bounds)) now.Add(fi.FullPath);
            }
        }

        if (now.SetEquals(_selected)) return;

        _selected.Clear();
        foreach (var s in now) _selected.Add(s);
        SyncSelectionVisuals();
    }

    private void List_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_marquee) return;

        _marquee = false;
        MarqueeRect.Visibility = Visibility.Collapsed;
        if (sender is UIElement el && el.IsMouseCaptured) el.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SyncSelectionVisuals()
    {
        _syncingSelection = true;
        try
        {
            ActiveList.SelectedItems.Clear();
            foreach (var it in _view)
                if (_selected.Contains(it.FullPath)) ActiveList.SelectedItems.Add(it);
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
}
