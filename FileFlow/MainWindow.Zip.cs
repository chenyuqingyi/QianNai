using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow;

/// <summary>
/// 主窗口第七部分：压缩包内浏览。双击 zip 就地展开为虚拟目录，
/// 可进入子目录、双击文件解压后打开；后退键逐级返回、退到根再退出浏览。
/// </summary>
public partial class MainWindow
{
    private string _zipPath = "";     // 当前 zip 的真实路径（空 = 不在压缩包内）
    private string _zipInner = "";    // 包内当前目录（空 = 根）

    private bool InZip => _zipPath.Length > 0;

    private void OpenZip(string zipPath)
    {
        // 进入压缩包 = 离开当前目录，自动退出多选模式
        if (_state.MultiSelectMode) SetMultiSelectMode(false);
        _zipPath = zipPath;
        _zipInner = "";
        _ = ListZipAsync();
    }

    private void ExitZip()
    {
        string parent = Path.GetDirectoryName(_zipPath) ?? "";
        _zipPath = "";
        _zipInner = "";
        if (parent.Length > 0) _ = NavigateAsync(parent);
        else _ = ReloadAsync();
    }

    private async Task ListZipAsync()
    {
        string zip = _zipPath;
        string inner = _zipInner;
        LoadingChip.Visibility = Visibility.Visible;

        try
        {
            var items = await Task.Run(() => ZipEntries(zip, inner));
            _all = items;
            _pins = null;
            _filter = "";
            _deepResults = null;

            RefreshCrumbs();
            RefreshSidebarActive();
            Rebuild(focusFirst: true);
            UpdateStatus();
            UpdateTabStrip();
            UpdateWindowTitle();
        }
        catch (Exception ex)
        {
            ShowToast("无法打开压缩包：" + ex.Message, true);
            ExitZip();
        }
        finally
        {
            LoadingChip.Visibility = Visibility.Collapsed;
        }
    }

    private static List<FileItem> ZipEntries(string zipPath, string inner)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        string prefix = inner.Length == 0 ? "" : inner.TrimEnd('/') + "/";

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileItem>();

        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName;
            if (prefix.Length > 0)
            {
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                name = name.Substring(prefix.Length);
            }
            if (name.Length == 0) continue;

            if (name.Contains('/'))
            {
                string d = name.Substring(0, name.IndexOf('/'));
                if (d.Length > 0) dirs.Add(d);
            }
            else
            {
                files.Add(new FileItem
                {
                    Name = name,
                    FullPath = zipPath,
                    IsDir = false,
                    Size = entry.Length,
                    Modified = entry.LastWriteTime.Year < 1980 ? DateTime.MinValue : entry.LastWriteTime.LocalDateTime,
                    Ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant(),
                    ZipPath = zipPath,
                    ZipEntry = entry.FullName,
                });
            }
        }

        var result = new List<FileItem>();
        foreach (var d in dirs)
        {
            result.Add(new FileItem
            {
                Name = d,
                FullPath = zipPath,
                IsDir = true,
                ZipPath = zipPath,
                ZipEntry = prefix + d + "/",
            });
        }
        result.AddRange(files);

        return FileSystemService.Arrange(result, SortKey.Name, false, null);
    }

    private ContextMenu BuildZipEntryMenu(FileItem item)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi(item.IsDir ? "打开" : "打开（解压后）", "Ico.Folder", () => OpenZipItem(item)));
        menu.Items.Add(Mi("解压到当前文件夹", "Ico.Layers", ExtractSelectedZipEntries));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi($"解压全部到「{Path.GetFileNameWithoutExtension(_zipPath)}」", "Ico.Layers", ExtractWholeZip));
        return menu;
    }

    // ============================================================ 压缩包面包屑
    private void RefreshZipCrumbs()
    {
        var btnStyle = (Style)FindResource("GhostButton");
        var iconStyle = (Style)FindResource("IconPath");

        void Chevron()
        {
            CrumbPanel.Children.Add(new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("Ico.Chevron"),
                Style = iconStyle,
                Width = 10, Height = 10,
                Margin = new Thickness(1, 0, 1, 0),
                Opacity = 0.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        void Btn(string label, Action onClick, bool last)
        {
            var b = new Button
            {
                Content = label,
                Style = btnStyle,
                Height = 23,
                Padding = new Thickness(7, 0, 7, 0),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (last)
            {
                b.FontWeight = FontWeights.SemiBold;
                b.Foreground = (Brush)FindResource("TextBrush");
            }
            b.Click += (_, _) => onClick();
            CrumbPanel.Children.Add(b);
        }

        string parent = Path.GetDirectoryName(_zipPath) ?? "";
        string parentLabel = Path.GetFileName(parent) is { Length: > 0 } pn ? pn : parent;
        if (parentLabel.Length > 0)
        {
            Btn(parentLabel, ExitZip, false);
            Chevron();
        }

        Btn(Path.GetFileName(_zipPath), () => { _zipInner = ""; _ = ListZipAsync(); }, _zipInner.Length == 0);

        if (_zipInner.Length > 0)
        {
            var segs = _zipInner.Split('/');
            string acc = "";
            for (int i = 0; i < segs.Length; i++)
            {
                acc = i == 0 ? segs[0] : acc + "/" + segs[i];
                Chevron();
                string a = acc;
                bool last = i == segs.Length - 1;
                Btn(segs[i], () => { _zipInner = a; _ = ListZipAsync(); }, last);
            }
        }

        _ = Dispatcher.BeginInvoke(new Action(() => CrumbScroll.ScrollToRightEnd()),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>在压缩包内向上返回一级；已在根则退出浏览。</summary>
    private void ZipUp()
    {
        if (!InZip) return;
        if (_zipInner.Length == 0) { ExitZip(); return; }

        int i = _zipInner.LastIndexOf('/');
        _zipInner = i > 0 ? _zipInner.Substring(0, i) : "";
        _ = ListZipAsync();
    }

    private void OpenZipItem(FileItem item)
    {
        if (item.IsDir)
        {
            _zipInner = item.ZipEntry.TrimEnd('/');
            _ = ListZipAsync();
        }
        else
        {
            ExtractAndOpen(item);
        }
    }

    private void ExtractAndOpen(FileItem item)
    {
        try
        {
            using var zip = ZipFile.OpenRead(item.ZipPath);
            var entry = zip.GetEntry(item.ZipEntry);
            if (entry == null) { ShowToast("条目不存在", true); return; }

            string tmpDir = Path.Combine(Path.GetTempPath(), "FileFlow", Sanitize(Path.GetFileNameWithoutExtension(item.ZipPath)));
            Directory.CreateDirectory(tmpDir);
            string target = Path.Combine(tmpDir, item.Name);

            if (!File.Exists(target) || new FileInfo(target).Length != entry.Length)
                entry.ExtractToFile(target, overwrite: true);

            string? err = FileSystemService.Open(target);
            if (err != null) ShowToast("打开失败：" + err, true);
        }
        catch (Exception ex)
        {
            ShowToast("解压打开失败：" + ex.Message, true);
        }
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    // 解压选中条目到当前文件夹
    private void ExtractSelectedZipEntries()
    {
        var sel = SelectedItemsList();
        if (sel.Count == 0) return;

        try
        {
            using var zip = ZipFile.OpenRead(_zipPath);
            int ok = 0;
            foreach (var item in sel)
            {
                if (item.IsDir)
                {
                    string prefix = item.ZipEntry;
                    foreach (var e in zip.Entries)
                    {
                        if (!e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string rel = e.FullName.Substring(prefix.Length);
                        if (rel.Length == 0) continue;
                        string dest = Path.Combine(_cwd, rel.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? _cwd);
                        e.ExtractToFile(dest, overwrite: true);
                        ok++;
                    }
                }
                else
                {
                    var entry = zip.GetEntry(item.ZipEntry);
                    if (entry == null) continue;
                    string dest = Path.Combine(_cwd, item.Name);
                    entry.ExtractToFile(dest, overwrite: true);
                    ok++;
                }
            }

            ShowToast($"已解压 {ok} 项到当前文件夹");
            _ = ReloadAsync(keepSelection: false);
        }
        catch (Exception ex)
        {
            ShowToast("解压失败：" + ex.Message, true);
        }
    }

    // 解压整个压缩包到同级文件夹
    private void ExtractWholeZip()
    {
        if (!InZip) return;
        string dest = Path.Combine(Path.GetDirectoryName(_zipPath) ?? _cwd,
            Path.GetFileNameWithoutExtension(_zipPath));

        // 外部程序：先建目标目录，再按参数模板解压
        if (IsExternalHandler(_state.ArchiveExtractHandler))
        {
            try { Directory.CreateDirectory(dest); } catch { }
            string args = ArchiveRunner.BuildArgs(_state.ArchiveExtractArgs, _zipPath, dest);
            if (!ArchiveRunner.Run(_state.ArchiveExtractHandler, args, out var err))
            {
                ShowToast("调用解压程序失败：" + err, true);
                return;
            }
            ShowToast($"已调用外部程序解压到「{Path.GetFileName(dest)}」");
            ExitZip();
            return;
        }

        try
        {
            ZipFile.ExtractToDirectory(_zipPath, dest);
            ShowToast($"已解压到「{Path.GetFileName(dest)}」");
            ExitZip();
        }
        catch (Exception ex)
        {
            ShowToast("解压失败：" + ex.Message, true);
        }
    }
}
