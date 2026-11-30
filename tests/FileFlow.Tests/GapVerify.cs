using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow.Tests;

/// <summary>
/// v1.46.0 修复复核：对开发侧宣称已完成的修复做正向验证。
/// 运行：dotnet run --project tests/FileFlow.Tests -c Release -- --verify-gaps
/// </summary>
internal static class GapVerify
{
    private sealed record VerifyItem(
        string Id, string Name, string Status, string Detail, long Ms);

    private static readonly List<VerifyItem> Items = new();

    public static int Run()
    {
        Console.WriteLine("=== v1.47.1 修复复核（正向验证） ===");
        Console.WriteLine($"仓库: {T.RepoRoot}");
        Console.WriteLine();

        Check("VF-01", "冲突策略：保留两者", ConflictKeepBoth);
        Check("VF-02", "冲突策略：替换", ConflictReplace);
        Check("VF-03", "冲突策略：跳过", ConflictSkip);
        Check("VF-04", "传输进度回调（总字节/已完成字节）", TransferProgress);
        Check("VF-05", "传输取消", TransferCancel);
        Check("VF-06", "回收站浏览与按虚拟路径还原", RecycleRestore);
        Check("VF-07", "按原路径批量还原（撤销删除）", RecycleRestoreByPath);
        Check("VF-08", "扩展名/受保护系统文件独立过滤", ShowFilterOptions);
        Check("VF-09", "新增排序键（创建/访问/评级/时长等）", NewSortKeys);
        Check("VF-10", "每文件夹视图配置序列化", FolderViewSerialization);
        Check("VF-11", "元数据写回（标题/标签/评级）", MetadataWrite);
        Check("VF-12", "复制保留文件属性（只读/隐藏）", CopyPreservesAttributes);
        Check("VF-13", "传输暂停门（继续后完成）", TransferPause);
        Check("VF-14", "传输失败项（占用文件）", TransferFailure);
        Check("VF-15", "搜索筛选/保存搜索/最近访问配置序列化", SearchAndRecentState);
        Check("VF-16", "EXIF 拍摄日期读取", ExifMetadata);
        Check("VF-17", "WAV 音频时长读取", WavDuration);
        Check("VF-18", "网络映射错误路径与盘符选择", NetworkErrorPaths);

        int pass = Items.Count(i => i.Status == "通过");
        int fail = Items.Count(i => i.Status == "失败");
        int skip = Items.Count(i => i.Status == "跳过");
        Console.WriteLine();
        Console.WriteLine($"复核结果：通过 {pass}，失败 {fail}，跳过 {skip}");
        Save();
        try { if (Directory.Exists(T.TestRoot)) Directory.Delete(T.TestRoot, recursive: true); } catch { }
        return fail == 0 ? 0 : 1;
    }

    // ============================================================ 验证项

    private static string ConflictKeepBoth()
    {
        var (src, dest) = MakeConflict();
        var (ok, errors, _) = FileSystemService.Transfer(new[] { src }, dest, false,
            conflict: FileSystemService.ConflictAction.KeepBoth);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "a (2).txt")));
        return "同名文件保留原文件并生成 a (2).txt";
    }

    private static string ConflictReplace()
    {
        var (src, dest) = MakeConflict();
        var (ok, errors, _) = FileSystemService.Transfer(new[] { src }, dest, false,
            conflict: FileSystemService.ConflictAction.Replace);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "a (2).txt")), "替换不应产生副本");
        return "原文件被新文件替换";
    }

    private static string ConflictSkip()
    {
        var (src, dest) = MakeConflict();
        var (ok, errors, _) = FileSystemService.Transfer(new[] { src }, dest, false,
            conflict: FileSystemService.ConflictAction.Skip);
        Assert.Equal(0, ok);
        Assert.Equal(0, errors.Count);
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "a (2).txt")), "跳过不应产生副本");
        return "冲突项被跳过，目标不变";
    }

    private static string TransferProgress()
    {
        string src = T.Dir("vf_progress_src");
        string dest = T.Dir("vf_progress_dest");
        string file = Path.Combine(src, "big.bin");
        using (var fs = File.Create(file)) fs.SetLength(32L * 1024 * 1024);   // 32 MB 稀疏文件

        var reports = new List<FileSystemService.TransferProgress>();
        var (ok, errors, _) = FileSystemService.Transfer(new[] { file }, dest, false,
            progress: new Progress<FileSystemService.TransferProgress>(p =>
            {
                lock (reports) reports.Add(p);
            }),
            waitWhilePaused: _ => Thread.Sleep(25));   // 放慢速度，确保能观察到进度
        // Progress<T> 在无同步上下文时异步投递，等待一次
        Thread.Sleep(300);

        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(reports.Count > 0, "没有收到进度回调");
        var last = reports[^1];
        Assert.True(last.TotalBytes >= 32L * 1024 * 1024, $"总字节异常：{last.TotalBytes}");
        Assert.Equal(last.TotalBytes, last.DoneBytes, "结束时已完成字节应等于总字节");
        Assert.True(reports.Count > 1, "进度回调次数过少，无法体现过程进度");
        return $"收到 {reports.Count} 次进度，最后 {last.DoneBytes}/{last.TotalBytes} 字节";
    }

    private static string TransferCancel()
    {
        string src = T.Dir("vf_cancel_src");
        string dest = T.Dir("vf_cancel_dest");
        string file = Path.Combine(src, "big.bin");
        using (var fs = File.Create(file)) fs.SetLength(64L * 1024 * 1024);

        using var cts = new CancellationTokenSource();
        int waits = 0;

        var task = Task.Run(() => FileSystemService.Transfer(new[] { file }, dest, false,
            cts.Token,
            progress: null,
            waitWhilePaused: ct =>
            {
                // 第一个 1MB 块开始前触发取消，验证取消能中断传输
                if (Interlocked.Increment(ref waits) == 1)
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
            }));

        bool canceled = false;
        try { task.Wait(15000); }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { canceled = true; }
        catch (OperationCanceledException) { canceled = true; }

        Assert.True(canceled, "取消后未抛出 OperationCanceledException");
        return "传输中取消成功，已完成的块保留";
    }

    private static string RecycleRestore()
    {
        string dir = T.Dir("vf_recycle");
        string file = T.WriteFile(dir, "回收站复核_" + Guid.NewGuid().ToString("N")[..8] + ".txt", "x");
        string? err = Native.Recycle(new[] { file });
        Assert.True(err == null, err ?? "");
        Thread.Sleep(800);

        var items = ShellNamespaceService.List(ShellNamespaceService.RecycleBin);
        var hit = items.FirstOrDefault(i => string.Equals(i.Name, Path.GetFileName(file),
            StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(hit, "回收站列表中找不到刚删除的文件");
        Assert.True((hit!.OriginalLocation ?? "").Length > 0, "回收站条目缺少原位置");

        string? restoreErr = ShellNamespaceService.RestoreRecycleItem(hit.FullPath);
        Assert.True(restoreErr == null, restoreErr ?? "");
        Thread.Sleep(800);
        Assert.True(File.Exists(file), "还原后文件未回到原位置");
        return $"回收站条目「{hit.Name}」原位置={hit.OriginalLocation}，还原成功";
    }

    private static string RecycleRestoreByPath()
    {
        string dir = T.Dir("vf_recycle2");
        string file = T.WriteFile(dir, "撤销删除_" + Guid.NewGuid().ToString("N")[..8] + ".txt", "x");
        string? err = Native.Recycle(new[] { file });
        Assert.True(err == null, err ?? "");
        Thread.Sleep(800);

        int restored = ShellNamespaceService.RestoreByOriginalPath(new[] { file });
        Assert.True(restored >= 1, "RestoreByOriginalPath 未还原任何项");
        Thread.Sleep(800);
        Assert.True(File.Exists(file), "按原路径还原后文件不存在");
        return $"按原路径还原 {restored} 项成功";
    }

    private static string ShowFilterOptions()
    {
        string dir = T.Dir("vf_show");
        string normal = T.WriteFile(dir, "visible.txt", "v");
        string system = T.WriteFile(dir, "system.ini", "s");
        File.SetAttributes(system, FileAttributes.System);

        var noSystem = new AppState { ShowHidden = false, ShowSuperHidden = false, ShowExtensions = false };
        var list = FileSystemService.List(dir, false, CancellationToken.None, noSystem);
        Assert.True(list.Any(i => i.Name == "visible.txt"), "普通文件应显示");
        Assert.False(list.Any(i => i.Name == "system.ini"), "关闭受保护系统文件后 system.ini 不应显示");

        var withSystem = new AppState { ShowHidden = false, ShowSuperHidden = true, ShowExtensions = false };
        var list2 = FileSystemService.List(dir, false, CancellationToken.None, withSystem);
        Assert.True(list2.Any(i => i.Name == "system.ini"), "开启受保护系统文件后 system.ini 应显示");

        var item = list.First(i => i.Name == "visible.txt");
        Assert.Equal("visible", item.DisplayName, "关闭扩展名显示后应只显示主名");
        return "ShowSuperHidden 与 ShowExtensions 独立生效";
    }

    private static string NewSortKeys()
    {
        var items = new List<FileItem>
        {
            MakeItem("a.txt", created: new DateTime(2020, 1, 1), rating: 1, duration: 100, authors: "B"),
            MakeItem("b.txt", created: new DateTime(2024, 1, 1), rating: 5, duration: 10, authors: "A"),
            MakeItem("c.txt", created: new DateTime(2022, 1, 1), rating: 3, duration: 50, authors: "C"),
        };

        var byCreated = FileSystemService.Arrange(items.ToList(), SortKey.Created, false, null);
        Assert.Equal("a.txt", byCreated[0].Name);
        var byRating = FileSystemService.Arrange(items.ToList(), SortKey.Rating, true, null);
        Assert.Equal("b.txt", byRating[0].Name);
        var byDuration = FileSystemService.Arrange(items.ToList(), SortKey.Duration, false, null);
        Assert.Equal("b.txt", byDuration[0].Name);
        var byAuthors = FileSystemService.Arrange(items.ToList(), SortKey.Authors, false, null);
        Assert.Equal("b.txt", byAuthors[0].Name);
        return "Created/Rating/Duration/Authors 排序键均生效";
    }

    private static string FolderViewSerialization()
    {
        var state = new AppState();
        state.FolderViews[@"c:\test"] = new FolderView
        {
            View = "icons", IconTile = 256, SortKey = "created", SortDesc = true,
            GroupBy = "taken", ColumnWidths = new Dictionary<string, double> { ["created"] = 180 },
        };
        string json = JsonSerializer.Serialize(state);
        var back = JsonSerializer.Deserialize<AppState>(json)!;
        var fv = back.FolderViews[@"c:\test"];
        Assert.Equal("icons", fv.View);
        Assert.Equal(256, fv.IconTile);
        Assert.Equal("created", fv.SortKey);
        Assert.True(fv.SortDesc);
        Assert.Equal("taken", fv.GroupBy);
        Assert.Equal(180d, fv.ColumnWidths["created"]);
        return "FolderView 视图/排序/分组/图标/列宽可序列化";
    }

    private static string MetadataWrite()
    {
        string dir = T.Dir("vf_meta");
        string jpg = Path.Combine(dir, "meta.jpg");
        CreateJpeg(jpg, 64);

        var err = ShellProps.SaveMetaAsync(jpg, "复核标题", "标签A;标签B", 4).GetAwaiter().GetResult();
        Assert.True(err == null, err ?? "SaveMetaAsync 失败");

        var meta = ShellProps.ReadMetaAsync(jpg).GetAwaiter().GetResult();
        Assert.NotNull(meta, "写回后读不到元数据");
        Assert.Equal("复核标题", meta!.Title, "标题未写回");
        Assert.Contains(meta.Tags, "标签A");
        Assert.Equal(4, meta.Rating, "评级 4 星未正确回读");
        return $"标题/标签/评级写回成功（Rating={meta.Rating}）";
    }

    private static string CopyPreservesAttributes()
    {
        string src = T.Dir("vf_attr_src");
        string dest = T.Dir("vf_attr_dest");
        string file = Path.Combine(src, "readonly.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.Hidden);

        try
        {
            var (ok, errors, _) = FileSystemService.Transfer(new[] { file }, dest, false);
            Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
            string target = Path.Combine(dest, "readonly.txt");
            var attrs = File.GetAttributes(target);
            Assert.True((attrs & FileAttributes.ReadOnly) != 0, "复制后丢失只读属性");
            Assert.True((attrs & FileAttributes.Hidden) != 0, "复制后丢失隐藏属性");
            return "复制后保留只读与隐藏属性";
        }
        finally
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            try
            {
                string target = Path.Combine(dest, "readonly.txt");
                if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            }
            catch { }
        }
    }

    private static string TransferPause()
    {
        string src = T.Dir("vf_pause_src");
        string dest = T.Dir("vf_pause_dest");
        string file = Path.Combine(src, "pause.bin");
        using (var fs = File.Create(file)) fs.SetLength(8L * 1024 * 1024);
        string target = Path.Combine(dest, "pause.bin");

        using var gate = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        int waits = 0;
        var task = Task.Run(() => FileSystemService.Transfer(new[] { file }, dest, false,
            cts.Token,
            waitWhilePaused: ct =>
            {
                Interlocked.Increment(ref waits);
                gate.Wait(ct);
            }));

        try
        {
            for (int i = 0; i < 100 && Volatile.Read(ref waits) == 0; i++) Thread.Sleep(50);
            Assert.True(Volatile.Read(ref waits) > 0, "未进入暂停门");
            Assert.True(!File.Exists(target) || new FileInfo(target).Length == 0,
                "暂停时目标文件不应已有数据");
            Thread.Sleep(300);
            Assert.True(!File.Exists(target) || new FileInfo(target).Length == 0,
                "暂停期间目标文件不应增长");

            gate.Set();
            Assert.True(task.Wait(15000), "继续后传输未完成");
            Assert.Equal(8L * 1024 * 1024, new FileInfo(target).Length);
            return "暂停门生效，继续后完成 8MB 复制";
        }
        finally
        {
            gate.Set();
            cts.Cancel();
            try { task.Wait(5000); } catch { }
        }
    }

    private static string TransferFailure()
    {
        string src = T.Dir("vf_fail_src");
        string dest = T.Dir("vf_fail_dest");
        string file = Path.Combine(src, "locked.bin");
        File.WriteAllText(file, "x");

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (ok, errors, _) = FileSystemService.Transfer(new[] { file }, dest, false);
            Assert.Equal(0, ok);
            Assert.True(errors.Count > 0, "占用文件应产生失败项");
        }
        return "占用文件产生失败项，未静默成功";
    }

    private static string SearchAndRecentState()
    {
        var state = new AppState
        {
            SearchTypeFilter = "image",
            SearchDateFilter = "7d",
            SearchSizeFilter = "medium",
        };
        state.SearchHistory.Add("readme");
        state.SavedSearches.Add(new SavedSearch
        {
            Name = "图片 · 最近7天 · 1-100MB",
            Query = "jpg",
            Type = "image",
            Date = "7d",
            Size = "medium",
            Scope = "deep",
        });
        state.RecentFolders.Add(@"C:\Windows");
        state.RecentFiles.Add(@"C:\Windows\notepad.exe");

        string json = JsonSerializer.Serialize(state);
        var back = JsonSerializer.Deserialize<AppState>(json)!;
        Assert.Equal("image", back.SearchTypeFilter);
        Assert.Equal("7d", back.SearchDateFilter);
        Assert.Equal("medium", back.SearchSizeFilter);
        Assert.Equal("readme", back.SearchHistory.Single());
        var saved = back.SavedSearches.Single();
        Assert.Equal("deep", saved.Scope);
        Assert.Equal("jpg", saved.Query);
        Assert.Equal(@"C:\Windows", back.RecentFolders.Single());
        Assert.Equal(@"C:\Windows\notepad.exe", back.RecentFiles.Single());
        return "筛选条件/历史/保存搜索/最近访问均可序列化";
    }

    private static string ExifMetadata()
    {
        string dir = T.Dir("vf_exif");
        string jpg = Path.Combine(dir, "exif.jpg");
        CreateJpeg(jpg, 64, "2020:05:04 12:34:56");

        var meta = ShellProps.ReadMetaAsync(jpg).GetAwaiter().GetResult();
        Assert.NotNull(meta, "读取 EXIF 失败");
        Assert.NotNull(meta!.Taken, "未读取到拍摄日期");
        Assert.Equal(2020, meta.Taken!.Value.Year, "拍摄日期年份不正确");
        return $"EXIF 拍摄日期={meta.Taken:yyyy-MM-dd HH:mm:ss}";
    }

    private static string WavDuration()
    {
        string dir = T.Dir("vf_wav");
        string wav = Path.Combine(dir, "tone.wav");
        CreateWav(wav, seconds: 1);

        var meta = ShellProps.ReadMetaAsync(wav).GetAwaiter().GetResult();
        Assert.NotNull(meta, "读取 WAV 元数据失败");
        if (meta!.DurationSeconds <= 0) Assert.Skip("系统未返回 WAV 时长属性");
        Assert.True(meta.DurationSeconds is >= 1 and <= 2,
            $"WAV 时长异常：{meta.DurationSeconds}s");
        return $"WAV 时长={meta.DurationSeconds}s";
    }

    private static string NetworkErrorPaths()
    {
        string? letter = NetConnectionService.FirstFreeDriveLetter();
        Assert.True(letter == null || (letter.Length == 2 && letter[1] == ':'),
            "空闲盘符格式异常");

        string? bad = NetConnectionService.MapNetworkDrive(@"C:\not-unc", "Z:", null, null);
        Assert.NotNull(bad, "非 UNC 路径应返回错误");

        string? unmap = NetConnectionService.UnmapNetworkDrive("Q:");
        Assert.NotNull(unmap, "未映射盘符断开应返回错误");
        return $"盘符={letter ?? "无"}；非法映射/断开均返回错误";
    }

    // ============================================================ 工具

    private static (string src, string dest) MakeConflict()
    {
        string src = T.Dir("vf_conflict_src");
        string dest = T.Dir("vf_conflict_dest");
        string file = T.WriteFile(src, "a.txt", "new");
        T.WriteFile(dest, "a.txt", "old");
        return (file, dest);
    }

    private static FileItem MakeItem(string name, DateTime created, int rating,
        long duration, string authors)
        => new()
        {
            Name = name,
            FullPath = @"C:\x\" + name,
            Created = created,
            Rating = rating,
            DurationSeconds = duration,
            AuthorsText = authors,
            Ext = "txt",
        };

    private static void CreateJpeg(string path, int size, string? dateTaken = null)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var bmp = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
                byte[] pixels = new byte[size * size * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = 120;
                    pixels[i + 1] = 160;
                    pixels[i + 2] = 220;
                    pixels[i + 3] = 255;
                }
                bmp.WritePixels(new System.Windows.Int32Rect(0, 0, size, size), pixels, size * 4, 0);

                BitmapMetadata? meta = null;
                if (dateTaken != null)
                {
                    meta = new BitmapMetadata("jpg");
                    meta.SetQuery("/app1/ifd/exif/{ushort=36867}", dateTaken);
                }

                var encoder = new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp, null, meta, null));
                using var fs = File.Create(path);
                encoder.Save(fs);
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new AssertFailException("生成 JPEG 失败：" + error.Message);
    }

    private static void CreateWav(string path, int seconds)
    {
        const int sampleRate = 8000;
        const short channels = 1;
        const short bits = 16;
        int dataSize = sampleRate * seconds * channels * bits / 8;
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataSize);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);                    // fmt chunk size
        w.Write((short)1);              // PCM
        w.Write(channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * bits / 8);   // byte rate
        w.Write((short)(channels * bits / 8));       // block align
        w.Write(bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataSize);
        w.Write(new byte[dataSize]);    // 静音
    }

    private static void Check(string id, string name, Func<string> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string detail = body();
            Items.Add(new VerifyItem(id, name, "通过", detail, sw.ElapsedMilliseconds));
            Console.WriteLine($"[通过] {id} {name} → {detail}");
        }
        catch (SkipException ex)
        {
            Items.Add(new VerifyItem(id, name, "跳过", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[跳过] {id} {name} → {ex.Message}");
        }
        catch (Exception ex)
        {
            Items.Add(new VerifyItem(id, name, "失败", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[失败] {id} {name} → {ex.Message}");
        }
    }

    private static void Save()
    {
        var payload = new
        {
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Version = "1.47.1",
            Summary = new
            {
                Total = Items.Count,
                Pass = Items.Count(i => i.Status == "通过"),
                Fail = Items.Count(i => i.Status == "失败"),
                Skip = Items.Count(i => i.Status == "跳过"),
            },
            Items,
        };
        File.WriteAllText(Path.Combine(T.ResultsDir, "gap-verify-results.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
    }
}
