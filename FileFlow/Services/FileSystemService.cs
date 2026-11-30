using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using FileFlow.Models;
using Microsoft.Win32;

namespace FileFlow.Services;

public sealed class DriveVm
{
    public string Path { get; set; } = "";
    public string Letter { get; set; } = "";
    public string Label { get; set; } = "";
    public double UsedPercent { get; set; }
    public string FreeText { get; set; } = "";
    public string TotalText { get; set; } = "";
    public bool IsSystem { get; set; }
    public bool IsLowSpace => UsedPercent > 90;
}

public sealed class QuickVm
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "";
    public System.Windows.Media.Geometry? Icon { get; set; }
}

public static class FileSystemService
{
    private static readonly EnumerationOptions ListOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0,
    };

    // ---------------------------------------------------------------- 枚举
    public static List<FileItem> List(string path, bool showHidden, CancellationToken ct, AppState? state = null)
    {
        // WebDAV 虚拟目录：PROPFIND 远端列目录
        if (WebDavService.IsDavPath(path)) return WebDavService.List(state ?? StateStore.Load(), path);

        // 深度加密的私密空间根目录：列出解密索引里的虚拟条目，而不是物理 blob
        if (VaultService.IsVaultRoot(path)) return VaultService.ListVirtual();

        // Shell 命名空间（回收站 / 控制面板 / 此电脑 / 网络）
        if (ShellNamespaceService.IsShellPath(path)) return ShellNamespaceService.List(path);

        var di = new DirectoryInfo(path);
        if (!di.Exists) throw new DirectoryNotFoundException(path);

        var items = new List<FileItem>(256);
        bool showSuper = state?.ShowSuperHidden ?? true;
        bool showExt = state?.ShowExtensions ?? true;
        foreach (var info in di.EnumerateFileSystemInfos("*", ListOptions))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                bool isHidden = (info.Attributes & FileAttributes.Hidden) != 0;
                bool isSystem = (info.Attributes & FileAttributes.System) != 0;
                bool hidden = isHidden || isSystem;

                // 「仅隐藏」模式的锁：即使没开显示隐藏文件，也要列出来，否则用户没地方解锁
                bool locked = isDir && FolderLockService.IsEffectiveLocked(info.FullName);
                if (!locked)
                {
                    // 受保护的操作系统文件与普通隐藏文件分开控制（与资源管理器一致）
                    if (isSystem && !showSuper) continue;
                    if (isHidden && !showHidden) continue;
                }

                long size = 0;
                if (!isDir && info is FileInfo fi) size = fi.Length;

                // 云文件（OneDrive 等）：Offline / RECALL_ON_DATA_ACCESS 表示内容不在本地
                const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;
                bool cloudOnly = !isDir
                    && ((info.Attributes & FileAttributes.Offline) != 0
                        || (info.Attributes & recallOnDataAccess) != 0);

                items.Add(new FileItem
                {
                    Name = info.Name,
                    FullPath = info.FullName,
                    IsDir = isDir,
                    Size = size,
                    Modified = info.LastWriteTime,
                    Created = info.CreationTime,
                    Accessed = info.LastAccessTime,
                    ShowExt = showExt,
                    IsCloudPlaceholder = cloudOnly,
                    Ext = isDir ? "" : Path.GetExtension(info.Name).TrimStart('.').ToLowerInvariant(),
                    Hidden = hidden,
                    IsLocked = locked,
                });
            }
            catch
            {
                // 单个条目异常（权限/符号链接）跳过，不能让整个目录列举失败
            }
        }
        return items;
    }

    // ---------------------------------------------------------------- 排序
    public static List<FileItem> Arrange(List<FileItem> source, SortKey key, bool desc, PinConfig? pins)
    {
        var top = new List<FileItem>();
        var mid = new List<FileItem>();
        var bottom = new List<FileItem>();

        var topSet = new HashSet<string>(pins?.Top ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var bottomSet = new HashSet<string>(pins?.Bottom ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var it in source)
        {
            if (topSet.Contains(it.Name)) { it.Pin = PinState.Top; top.Add(it); }
            else if (bottomSet.Contains(it.Name)) { it.Pin = PinState.Bottom; bottom.Add(it); }
            else { it.Pin = PinState.None; mid.Add(it); }
        }

        var cmpGroup = new Comparison<FileItem>((a, b) =>
        {
            int r = Compare(a, b, key);
            if (r == 0 && key != SortKey.Name) r = Native.StrCmpLogicalW(a.Name, b.Name);
            if (desc) r = -r;
            // 文件夹优先
            if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
            return r;
        });

        var cmpPinned = new Comparison<FileItem>((a, b) =>
        {
            int r = Compare(a, b, key);
            if (r == 0 && key != SortKey.Name) r = Native.StrCmpLogicalW(a.Name, b.Name);
            return desc ? -r : r;
        });

        mid.Sort(cmpGroup);
        top.Sort(cmpPinned);
        bottom.Sort(cmpPinned);

        var result = new List<FileItem>(top.Count + mid.Count + bottom.Count);
        result.AddRange(top);
        result.AddRange(mid);
        result.AddRange(bottom);
        return result;
    }

    private static int Compare(FileItem a, FileItem b, SortKey key) => key switch
    {
        SortKey.Name => Native.StrCmpLogicalW(a.Name, b.Name),
        SortKey.Modified => a.Modified.CompareTo(b.Modified),
        SortKey.Created => a.Created.CompareTo(b.Created),
        SortKey.Accessed => a.Accessed.CompareTo(b.Accessed),
        SortKey.Taken => a.TakenRaw.CompareTo(b.TakenRaw),
        SortKey.Tags => string.Compare(a.TagsText, b.TagsText, StringComparison.OrdinalIgnoreCase),
        SortKey.Rating => a.Rating.CompareTo(b.Rating),
        SortKey.Dimensions => a.PixelArea.CompareTo(b.PixelArea),
        SortKey.Duration => a.DurationSeconds.CompareTo(b.DurationSeconds),
        SortKey.Authors => string.Compare(a.AuthorsText, b.AuthorsText, StringComparison.OrdinalIgnoreCase),
        SortKey.Size => (a.IsDir ? -1L : a.Size).CompareTo(b.IsDir ? -1L : b.Size),
        SortKey.Type => string.Compare(a.IsDir ? "" : a.Ext, b.IsDir ? "" : b.Ext, StringComparison.OrdinalIgnoreCase),
        _ => 0,
    };

    // ---------------------------------------------------------------- 驱动器 / 快速访问
    public static List<DriveVm> Drives()
    {
        var list = new List<DriveVm>();
        string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").ToUpperInvariant();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    // 网络驱动器不读容量/卷标：离线或慢链路时 IsReady 会让启动侧栏和系统 Shell 一起卡住
                    if (d.DriveType == DriveType.Network)
                    {
                        list.Add(new DriveVm
                        {
                            Path = d.Name,
                            Letter = d.Name.Substring(0, 1),
                            Label = TypeLabel(DriveType.Network),
                            UsedPercent = 0,
                            FreeText = "网络位置",
                            TotalText = "",
                            IsSystem = false,
                        });
                        continue;
                    }

                    if (!d.IsReady) continue;
                    if (d.DriveType is DriveType.NoRootDirectory or DriveType.Unknown) continue;

                    long total = d.TotalSize;
                    long free = d.TotalFreeSpace;
                    double used = total > 0 ? (total - free) * 100.0 / total : 0;

                    list.Add(new DriveVm
                    {
                        Path = d.Name,
                        Letter = d.Name.Substring(0, 1),
                        Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? TypeLabel(d.DriveType) : d.VolumeLabel,
                        UsedPercent = Math.Clamp(used, 0, 100),
                        FreeText = Format.Size(free) + " 可用",
                        TotalText = "共 " + Format.Size(total),
                        IsSystem = d.Name.StartsWith(sys, StringComparison.OrdinalIgnoreCase),
                    });
                }
                catch
                {
                    /* 跳过无法读取的盘 */
                }
            }
        }
        catch
        {
            /* 忽略 */
        }
        return list;
    }

    private static string TypeLabel(DriveType t) => t switch
    {
        DriveType.Removable => "可移动磁盘",
        DriveType.Fixed => "本地磁盘",
        DriveType.Network => "网络驱动器",
        DriveType.CDRom => "光盘驱动器",
        DriveType.Ram => "虚拟磁盘",
        _ => "磁盘",
    };

    public static List<QuickVm> QuickAccess()
    {
        var list = new List<QuickVm>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        list.Add(new QuickVm { Name = "主文件夹", Path = home, Kind = "home" });

        var known = new (string Label, string RegName, string Fallback)[]
        {
            ("桌面", "Desktop", "Desktop"),
            ("下载", "{374DE290-123F-4565-9164-39C4925E467B}", "Downloads"),
            ("文档", "Personal", "Documents"),
            ("图片", "My Pictures", "Pictures"),
            ("音乐", "My Music", "Music"),
            ("视频", "My Video", "Videos"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { home };

        string? shellKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
        RegistryKey? key = null;
        try { key = Registry.CurrentUser.OpenSubKey(shellKey); } catch { }

        foreach (var (label, reg, fb) in known)
        {
            string path = "";
            try
            {
                if (key?.GetValue(reg) is string raw && !string.IsNullOrWhiteSpace(raw))
                    path = Environment.ExpandEnvironmentVariables(raw);
            }
            catch { }

            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                path = Path.Combine(home, fb);

            if (!Directory.Exists(path)) continue;
            if (!seen.Add(path)) continue;
            list.Add(new QuickVm { Name = label, Path = path, Kind = "quick" });
        }

        key?.Dispose();
        return list;
    }

    // ---------------------------------------------------------------- 名称校验
    private static readonly Regex InvalidChars = new(@"[\\/:*?""<>|\x00-\x1f]", RegexOptions.Compiled);
    private static readonly Regex Reserved = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "名称不能为空";
        if (name is "." or "..") return "名称无效";
        if (InvalidChars.IsMatch(name)) return "不能包含 \\ / : * ? \" < > |";
        if (Reserved.IsMatch(name)) return "Windows 保留名称";
        if (name.EndsWith(' ') || name.EndsWith('.')) return "不能以空格或点结尾";
        if (name.Length > 255) return "名称过长";
        return null;
    }

    public static string UniqueName(string dir, string name)
    {
        string target = Path.Combine(dir, name);
        if (!File.Exists(target) && !Directory.Exists(target)) return name;

        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        int brace = stem.LastIndexOf(" (", StringComparison.Ordinal);
        if (brace > 0 && stem.EndsWith(')')) stem = stem[..brace];

        for (int i = 2; i < 10000; i++)
        {
            string cand = $"{stem} ({i}){ext}";
            string p = Path.Combine(dir, cand);
            if (!File.Exists(p) && !Directory.Exists(p)) return cand;
        }
        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }

    // ---------------------------------------------------------------- 重命名
    /// <summary>两阶段重命名，避免 A↔B 互换时的连锁冲突。</summary>
    public static (int ok, List<string> errors, List<(string from, string to)> done) RenameMany(
        IEnumerable<(string Path, string NewName)> pairs, AppState? state = null)
    {
        var errors = new List<string>();
        var done = new List<(string, string)>();
        var staged = new List<(string src, string tmp, string dst)>();

        var list = pairs.ToList();

        // 先整体校验
        foreach (var (p, n) in list)
        {
            string? err = ValidateName(n);
            if (err != null) errors.Add($"{Path.GetFileName(p)}：{err}");
        }
        if (errors.Count > 0) return (0, errors, done);

        // 远端 / 加密条目串行处理；本地文件走并行两阶段改名（tmp 名唯一，无冲突）
        var gate = new object();
        var localPairs = new List<(string p, string n)>();

        foreach (var (p, n) in list)
        {
            string trimmed = n.Trim();

            // WebDAV 远端条目：走 MOVE
            if (WebDavService.IsDavPath(p))
            {
                try
                {
                    WebDavService.Rename(state ?? StateStore.Load(), p, trimmed);
                    string wdir = Path.GetDirectoryName(p) ?? "";
                    done.Add((p, Path.Combine(wdir, trimmed)));
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(p)}：{ex.Message}");
                }
                continue;
            }

            // 深度加密的私密空间条目：改名走加密索引，物理 blob 名不变
            if (VaultService.IsVirtualPath(p))
            {
                try
                {
                    VaultService.RenameVirtual(Path.GetFileName(p), trimmed);
                    string vdir = Path.GetDirectoryName(p) ?? "";
                    done.Add((p, Path.Combine(vdir, trimmed)));
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(p)}：{ex.Message}");
                }
                continue;
            }

            localPairs.Add((p, trimmed));
        }

        // 阶段 1：并行搬到唯一临时名
        Parallel.ForEach(localPairs, item =>
        {
            try
            {
                string dir = Path.GetDirectoryName(item.p) ?? "";
                string dst = Path.Combine(dir, item.n);
                // 只有完全同名才跳过；仅大小写不同（case.txt → CASE.txt）必须走临时名两阶段改名
                if (string.Equals(item.p, dst, StringComparison.Ordinal)) return;

                string tmp = Path.Combine(dir, $".fftmp_{Guid.NewGuid():N}");
                if (Directory.Exists(item.p)) Directory.Move(item.p, tmp);
                else File.Move(item.p, tmp);
                lock (gate) staged.Add((item.p, tmp, dst));
            }
            catch (Exception ex)
            {
                lock (gate) errors.Add($"{Path.GetFileName(item.p)}：{ex.Message}");
            }
        });

        // 阶段 2：并行提交；失败回滚
        Parallel.ForEach(staged.ToList(), item =>
        {
            try
            {
                if (File.Exists(item.dst) || Directory.Exists(item.dst))
                    throw new IOException("目标名称已存在");
                if (Directory.Exists(item.tmp)) Directory.Move(item.tmp, item.dst);
                else File.Move(item.tmp, item.dst);
                lock (gate) done.Add((item.src, item.dst));
            }
            catch (Exception ex)
            {
                lock (gate) errors.Add($"{Path.GetFileName(item.src)}：{ex.Message}");
                try
                {
                    if (Directory.Exists(item.tmp)) Directory.Move(item.tmp, item.src);
                    else File.Move(item.tmp, item.src);
                }
                catch { }
            }
        });

        return (done.Count, errors, done);
    }

    // ---------------------------------------------------------------- 复制 / 移动

    /// <summary>同名冲突的处理方式。</summary>
    public enum ConflictAction { KeepBoth, Replace, Skip }

    /// <summary>传输进度快照（按字节 + 条目双维度）。</summary>
    public sealed record TransferProgress(
        string CurrentItem, int DoneItems, int TotalItems,
        long DoneBytes, long TotalBytes, double BytesPerSecond);

    public static (int ok, List<string> errors, List<(string from, string to)> done) Transfer(
        IEnumerable<string> paths, string dest, bool cut, CancellationToken ct = default, AppState? state = null,
        ConflictAction conflict = ConflictAction.KeepBoth, IProgress<TransferProgress>? progress = null,
        Action<CancellationToken>? waitWhilePaused = null)
    {
        var errors = new List<string>();
        var done = new List<(string, string)>();
        int ok = 0;
        var items = paths.ToList();
        if (!Directory.Exists(dest) && !WebDavService.IsDavPath(dest))
            return (0, new List<string> { "目标不是文件夹" }, done);

        // 进度总量：条目数 + 可统计的本地文件字节数（远端/加密条目只计条目数）
        long totalBytes = 0;
        foreach (var p in items)
        {
            try
            {
                if (Directory.Exists(p)) totalBytes += DirectorySize(p);
                else if (File.Exists(p)) totalBytes += new FileInfo(p).Length;
            }
            catch { }
        }
        long doneBytes = 0;
        var sw = Stopwatch.StartNew();
        double lastMs = 0;
        void Report(string cur, int doneItems)
        {
            if (progress == null) return;
            double ms = sw.Elapsed.TotalMilliseconds;
            if (ms - lastMs < 80 && doneItems < items.Count) return;   // 节流，末次必报
            lastMs = ms;
            double speed = ms > 200 ? doneBytes / (ms / 1000.0) : 0;
            progress.Report(new TransferProgress(cur, doneItems, items.Count, doneBytes, totalBytes, speed));
        }

        int index = 0;
        foreach (var src in items)
        {
            ct.ThrowIfCancellationRequested();
            waitWhilePaused?.Invoke(ct);
            index++;
            string itemName = Path.GetFileName(src.TrimEnd('\\'));
            Report(itemName, index - 1);
            try
            {
                // 上传到 WebDAV：移动语义 = 上传后删本地；复制语义 = 保留
                if (WebDavService.IsDavPath(dest))
                {
                    if (Directory.Exists(src))
                    {
                        errors.Add($"{Path.GetFileName(src)}：暂不支持上传整个文件夹");
                        continue;
                    }
                    WebDavService.Upload(state ?? StateStore.Load(),
                        src, dest.TrimEnd('/') + "/" + Path.GetFileName(src));
                    if (cut) File.Delete(src);
                    done.Add((src, dest.TrimEnd('/') + "/" + Path.GetFileName(src)));
                    ok++;
                    continue;
                }

                // 从 WebDAV 下载：移动语义 = 下载后删除远端；复制语义 = 保留
                if (WebDavService.IsDavPath(src))
                {
                    string out3 = WebDavService.DownloadTo(state ?? StateStore.Load(), src, dest, deleteSource: cut);
                    done.Add((src, out3));
                    ok++;
                    continue;
                }

                // 移入深度加密的私密空间：内容 AES 加密、文件名进加密索引。
                // 移动语义删除原文件，复制语义保留
                if (VaultService.IsVaultRoot(dest))
                {
                    VaultService.EncryptIn(src, deleteSource: cut);
                    done.Add((src, VaultService.VaultPath));
                    ok++;
                    continue;
                }

                // 从深度加密的私密空间移出：解密到目标，移动语义时删除 blob
                if (VaultService.IsVirtualPath(src))
                {
                    string out2 = VaultService.DecryptOut(src, dest, deleteSource: cut);
                    done.Add((src, out2));
                    ok++;
                    continue;
                }

                if (!File.Exists(src) && !Directory.Exists(src))
                {
                    errors.Add($"{Path.GetFileName(src)}：源文件不存在");
                    continue;
                }

                bool isDir = Directory.Exists(src);
                string srcDir = Path.GetDirectoryName(src)?.TrimEnd('\\') ?? "";

                if (cut && string.Equals(srcDir, dest.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;

                if (isDir && (dest + "\\").StartsWith(src.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{Path.GetFileName(src)}：不能移动到自己的子目录");
                    continue;
                }

                // 冲突处理：保留两者（默认，自动改名）/ 替换 / 跳过
                string plainName = Path.GetFileName(src.TrimEnd('\\'));
                string directTarget = Path.Combine(dest, plainName);
                bool conflictHit = File.Exists(directTarget) || Directory.Exists(directTarget);
                string target;
                if (conflictHit)
                {
                    if (conflict == ConflictAction.Skip) continue;
                    if (conflict == ConflictAction.Replace)
                    {
                        try
                        {
                            ClearReadOnly(directTarget);
                            if (Directory.Exists(directTarget)) Directory.Delete(directTarget, recursive: true);
                            else File.Delete(directTarget);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{plainName}：无法替换（{ex.Message}）");
                            continue;
                        }
                        target = directTarget;
                    }
                    else
                    {
                        target = Path.Combine(dest, UniqueName(dest, plainName));
                    }
                }
                else
                {
                    target = directTarget;
                }

                if (cut)
                {
                    long sizeBefore = isDir ? DirectorySize(src) : FileSizeOf(src);
                    if (isDir) Directory.Move(src, target);
                    else File.Move(src, target);
                    doneBytes += sizeBefore;
                }
                else
                {
                    if (isDir)
                    {
                        CopyDirectory(src, target, ct, n => { doneBytes += n; Report(itemName, index - 1); },
                            waitWhilePaused);
                    }
                    else
                    {
                        CopyFileWithProgress(src, target, ct, n => { doneBytes += n; Report(itemName, index - 1); },
                            waitWhilePaused);
                    }
                }
                done.Add((src, target));
                ok++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(src)}：{ex.Message}");
            }
        }
        Report("", items.Count);
        return (ok, errors, done);
    }

    private static long DirectorySize(string dir)
    {
        long sum = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return sum;
    }

    private static long FileSizeOf(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; } catch { return 0; }
    }

    /// <summary>删除/替换只读文件前先去掉只读属性（复制会保留源属性，目标可能是只读的）。</summary>
    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    /// <summary>按块复制文件并回报字节数（大文件也能显示进度、响应取消与暂停）。</summary>
    private static void CopyFileWithProgress(string src, string dst, CancellationToken ct, Action<long> onBytes,
        Action<CancellationToken>? waitWhilePaused = null)
    {
        const int bufferSize = 1024 * 1024;
        var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize);
        var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize);
        bool canceled = false;
        try
        {
            var buffer = new byte[bufferSize];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                waitWhilePaused?.Invoke(ct);
                int read = input.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                output.Write(buffer, 0, read);
                onBytes(read);
            }
            // 先时间后属性：只读属性最后设置，避免影响时间写入
            try { File.SetLastWriteTime(dst, File.GetLastWriteTime(src)); } catch { }
            try { File.SetAttributes(dst, File.GetAttributes(src) & ~FileAttributes.Directory); } catch { }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            throw;
        }
        finally
        {
            input.Dispose();
            output.Dispose();
            // 取消时删除写了一半的目标文件，避免留下无法解释的半文件
            if (canceled)
            {
                try { File.Delete(dst); } catch { }
            }
        }
    }

    private static void CopyDirectory(string src, string dst, CancellationToken ct)
        => CopyDirectory(src, dst, ct, null);

    private static void CopyDirectory(string src, string dst, CancellationToken ct, Action<long>? onBytes,
        Action<CancellationToken>? waitWhilePaused = null)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            ct.ThrowIfCancellationRequested();
            waitWhilePaused?.Invoke(ct);
            string target = Path.Combine(dst, Path.GetFileName(file));
            if (onBytes == null)
            {
                File.Copy(file, target, false);
                try { File.SetAttributes(target, File.GetAttributes(file) & ~FileAttributes.Directory); } catch { }
            }
            else
            {
                CopyFileWithProgress(file, target, ct, onBytes, waitWhilePaused);
            }
        }
        foreach (var dir in Directory.EnumerateDirectories(src))
        {
            ct.ThrowIfCancellationRequested();
            waitWhilePaused?.Invoke(ct);
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)), ct, onBytes, waitWhilePaused);
        }
        // 目录属性（隐藏等）同样保留
        try { File.SetAttributes(dst, File.GetAttributes(src)); } catch { }
    }

    // ---------------------------------------------------------------- 搜索
    public static List<FileItem> Search(string root, string query, int budgetMs, int limit, CancellationToken ct)
    {
        var results = new List<FileItem>();

        // WebDAV 与深度加密根目录没有可搜索的本地结构
        if (WebDavService.IsDavPath(root) || VaultService.IsVaultRoot(root)) return results;

        var sw = Stopwatch.StartNew();

        // 根目录单趟枚举：匹配文件 + 收集顶层子目录
        var topDirs = new List<string>();
        try
        {
            foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", ListOptions))
            {
                bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                bool hidden = (info.Attributes & FileAttributes.Hidden) != 0;

                if (info.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new FileItem
                    {
                        Name = info.Name,
                        FullPath = info.FullName,
                        IsDir = isDir,
                        Size = !isDir && info is FileInfo fi ? fi.Length : 0,
                        Modified = info.LastWriteTime,
                        Ext = isDir ? "" : Path.GetExtension(info.Name).TrimStart('.').ToLowerInvariant(),
                        Hidden = hidden,
                    });
                }

                if (isDir && !hidden) topDirs.Add(info.FullName);
                if (results.Count >= limit) break;
            }
        }
        catch { }

        if (results.Count >= limit || sw.ElapsedMilliseconds > budgetMs || topDirs.Count == 0)
            return results;

        // 顶层子目录并行遍历（多核加速；共享时间预算与结果上限）
        var bag = new System.Collections.Concurrent.ConcurrentBag<FileItem>();
        int matched = results.Count;
        var parallel = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 2, 8),
        };

        void Walk(string dir)
        {
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds > budgetMs || Volatile.Read(ref matched) >= limit) return;

                string cur = stack.Pop();
                try
                {
                    foreach (var info in new DirectoryInfo(cur).EnumerateFileSystemInfos("*", ListOptions))
                    {
                        if (sw.ElapsedMilliseconds > budgetMs || Volatile.Read(ref matched) >= limit) return;
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                            bool hidden = (info.Attributes & FileAttributes.Hidden) != 0;

                            if (info.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                            {
                                bag.Add(new FileItem
                                {
                                    Name = info.Name,
                                    FullPath = info.FullName,
                                    IsDir = isDir,
                                    Size = !isDir && info is FileInfo fi ? fi.Length : 0,
                                    Modified = info.LastWriteTime,
                                    Ext = isDir ? "" : Path.GetExtension(info.Name).TrimStart('.').ToLowerInvariant(),
                                    Hidden = hidden,
                                });
                                Interlocked.Increment(ref matched);
                            }

                            if (isDir && !hidden) stack.Push(info.FullName);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        try
        {
            Parallel.ForEach(topDirs, parallel, Walk);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(i => i is OperationCanceledException))
        {
            ct.ThrowIfCancellationRequested();
        }

        results.AddRange(bag);
        return results;
    }

    // ---------------------------------------------------------------- 打开
    public static string? Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public static string? RevealInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public static long FolderSize(string path, int budgetMs, out int fileCount)
    {
        var sw = Stopwatch.StartNew();
        long total = 0;
        fileCount = 0;
        var stack = new Stack<string>();
        stack.Push(path);
        while (stack.Count > 0 && sw.ElapsedMilliseconds < budgetMs)
        {
            string cur = stack.Pop();
            try
            {
                var di = new DirectoryInfo(cur);
                foreach (var info in di.EnumerateFileSystemInfos("*", ListOptions))
                {
                    if (sw.ElapsedMilliseconds > budgetMs) break;
                    try
                    {
                        if ((info.Attributes & FileAttributes.Directory) != 0) stack.Push(info.FullName);
                        else if (info is FileInfo fi) { total += fi.Length; fileCount++; }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return total;
    }
}
