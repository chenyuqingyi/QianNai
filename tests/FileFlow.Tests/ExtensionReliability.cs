using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileFlow.Models;
using FileFlow.Plugin;
using FileFlow.Services;

namespace FileFlow.Tests;

/// <summary>
/// 资源管理器之外的扩展功能可靠性测试：批量重命名、双栏不可服务层测、
/// 私密空间、文件夹锁、外部搜索、文档/PDF 预览、插件、缩略图。
/// 运行：dotnet run --project tests/FileFlow.Tests -c Release -- --rel
/// </summary>
internal static class ExtensionReliability
{
    private sealed record RelItem(string Id, string Name, string Status, string Detail, long Ms);
    private static readonly List<RelItem> Items = new();

    public static int Run()
    {
        Console.WriteLine("=== 扩展功能可靠性测试 ===");
        Console.WriteLine($"仓库: {T.RepoRoot}");
        Console.WriteLine();

        Check("REL-01", "批量重命名 1000 文件 + 30 文件循环互换", BatchRenameStress);
        Check("REL-02", "私密空间 100 文件/重名/中文 + 锁定解锁", VaultManyFiles);
        Check("REL-03", "私密空间 20 次锁定/解锁循环", VaultCycles);
        Check("REL-04", "私密空间 64MB 文件加解密完整性", VaultLargeFile);
        Check("REL-05", "私密空间深度/浅层模式循环转换", VaultModeCycles);
        Check("REL-06", "私密空间索引损坏后的错误处理", VaultCorruptIndex);
        Check("REL-07", "加密目录含被占用文件的数据安全", VaultLockedFileInFolder);
        Check("REL-08", "文件夹锁 20 次 ACL 循环 + 中文/空格/嵌套", FolderLockCycles);
        Check("REL-09", "外部搜索大输出解析 + 取消响应", ExternalSearchLargeAndCancel);
        Check("REL-10", "文档截断/损坏 + PDF 错误路径", PreviewRobustness);
        Check("REL-11", "插件 20 个混合清单稳定性", PluginStress);
        Check("REL-12", "40 个缩略图混合请求不挂起", ThumbnailBatch);

        int pass = Items.Count(i => i.Status == "通过");
        int fail = Items.Count(i => i.Status == "失败");
        int skip = Items.Count(i => i.Status == "跳过");
        Console.WriteLine();
        Console.WriteLine($"可靠性结果：通过 {pass}，失败 {fail}，跳过 {skip}");
        Save();
        try { if (Directory.Exists(T.TestRoot)) Directory.Delete(T.TestRoot, recursive: true); } catch { }
        return fail == 0 ? 0 : 1;
    }

    // ============================================================ 批量重命名

    private static string BatchRenameStress()
    {
        string dir = T.Dir("rel_rename");
        var pairs = new List<(string, string)>();
        for (int i = 0; i < 1000; i++)
            pairs.Add((T.WriteFile(dir, $"src_{i:0000}.txt", i.ToString()), $"输出_{i + 1:0000}.txt"));

        var sw = Stopwatch.StartNew();
        var (ok, errors, _) = FileSystemService.RenameMany(pairs);
        sw.Stop();
        Assert.Equal(1000, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal(1000, Directory.GetFiles(dir, "输出_*.txt").Length);
        Assert.True(sw.ElapsedMilliseconds < 10000, $"1000 文件改名耗时 {sw.ElapsedMilliseconds} ms");

        // 30 文件循环互换：A0→A1, A1→A2 ... A29→A0
        string cycle = T.Dir("rel_cycle");
        for (int i = 0; i < 30; i++) T.WriteFile(cycle, $"A{i}.txt", $"v{i}");
        var cyclePairs = new List<(string, string)>();
        for (int i = 0; i < 30; i++)
            cyclePairs.Add((Path.Combine(cycle, $"A{i}.txt"), $"A{(i + 1) % 30}.txt"));
        var (ok2, err2, _) = FileSystemService.RenameMany(cyclePairs);
        Assert.Equal(30, ok2, err2.Count > 0 ? err2[0] : "");
        for (int i = 0; i < 30; i++)
            Assert.Equal($"v{(i + 29) % 30}", File.ReadAllText(Path.Combine(cycle, $"A{i}.txt")));
        return $"1000 文件批量改名 {sw.ElapsedMilliseconds} ms；30 文件循环互换内容正确";
    }

    // ============================================================ 私密空间

    private static string VaultManyFiles()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_vault_src");
            string a = T.Dir("rel_vault_a");
            string b = T.Dir("rel_vault_b");
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < 50; i++)
            {
                string name = $"文件_{i:00}.txt";
                string content = $"内容_{i}";
                expected[name] = content;
                VaultService.EncryptIn(T.WriteFile(src, name, content), deleteSource: false);
            }
            // 同名文件：应自动改名为 (2)、(3)
            string dup = "重名.txt";
            VaultService.EncryptIn(T.WriteFile(a, dup, "A"), false);
            VaultService.EncryptIn(T.WriteFile(b, dup, "B"), false);
            expected["重名.txt"] = "A";
            expected["重名 (2).txt"] = "B";

            var names = VaultService.ListVirtual().Select(v => v.Name).ToList();
            foreach (string key in expected.Keys)
                Assert.True(names.Contains(key), "缺少虚拟条目 " + key);

            foreach (var (name, content) in expected)
            {
                string temp = VaultService.ResolveToTemp(Path.Combine(VaultService.VaultPath, name));
                Assert.Equal(content, File.ReadAllText(temp));
            }

            Assert.True(VaultService.Lock() >= 0);
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.Equal(expected.Count, VaultService.ListVirtual().Count);
            return $"100+ 条目（含中文/重名）加密、锁定、解锁、解密内容一致";
        }
        finally { WipeVault(); }
    }

    private static string VaultCycles()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_vault_cycle_src");
            VaultService.EncryptIn(T.WriteFile(src, "cycle.txt", "cycle"), true);

            for (int i = 0; i < 20; i++)
            {
                int leftover = VaultService.Lock();
                Assert.True(VaultService.IsLocked);
                Assert.True(IsDenied(VaultService.VaultPath), $"第 {i + 1} 次锁定后仍可访问");
                Assert.True(VaultService.Unlock("pw1234"), $"第 {i + 1} 次解锁失败");
                Assert.False(IsDenied(VaultService.VaultPath));
                Assert.True(VaultService.ListVirtual().Any(v => v.Name == "cycle.txt"));
            }
            if (Directory.Exists(VaultService.TempPath))
                Assert.Equal(0, Directory.GetFiles(VaultService.TempPath, "*", SearchOption.AllDirectories).Length);
            return "20 次锁定/解锁后索引完整、ACL 正确、临时目录为空";
        }
        finally { WipeVault(); }
    }

    private static string VaultLargeFile()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_large_src");
            string file = Path.Combine(src, "large.bin");
            byte[] data = new byte[64 * 1024 * 1024];
            new Random(20261123).NextBytes(data);
            File.WriteAllBytes(file, data);
            string before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

            int count = VaultService.EncryptIn(file, deleteSource: true);
            Assert.Equal(1, count);
            Assert.False(File.Exists(file));
            string temp = VaultService.ResolveToTemp(Path.Combine(VaultService.VaultPath, "large.bin"));
            byte[] decrypted = File.ReadAllBytes(temp);
            string after = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(decrypted));
            Assert.Equal(before, after, "64MB 解密后 SHA256 不一致");
            return "64MB 文件 AES-GCM 加解密 SHA256 一致";
        }
        finally { WipeVault(); }
    }

    private static string VaultModeCycles()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_mode_src");
            for (int i = 0; i < 20; i++)
                VaultService.EncryptIn(T.WriteFile(src, $"m{i}.txt", $"value{i}"), true);

            for (int round = 0; round < 2; round++)
            {
                Assert.True(VaultService.ConvertMode("shallow"), $"第 {round + 1} 轮转浅层失败");
                Assert.Equal("shallow", VaultService.Mode);
                for (int i = 0; i < 20; i++)
                    Assert.Equal($"value{i}", File.ReadAllText(Path.Combine(VaultService.VaultPath, $"m{i}.txt")));
                Assert.False(File.Exists(Path.Combine(VaultService.VaultPath, "index.enc")), "转浅层后残留 index.enc");

                Assert.True(VaultService.ConvertMode("deep"), "转回深度失败");
                int adopted = VaultService.AdoptPlaintext("pw1234");
                Assert.True(adopted >= 20, "收编文件数不足");
                for (int i = 0; i < 20; i++)
                    Assert.True(VaultService.ListVirtual().Any(v => v.Name == $"m{i}.txt"));
            }
            return "深度↔浅层 2 轮转换，20 个文件内容/名称保持";
        }
        finally { WipeVault(); }
    }

    private static string VaultCorruptIndex()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_corrupt_src");
            VaultService.EncryptIn(T.WriteFile(src, "secret.txt", "secret"), true);
            Assert.True(VaultService.Lock() >= 0);

            // 锁定时目录 ACL 会拒绝读取，先解除 ACL 才能拿到索引文件
            VaultService.Unlock();
            string index = Path.Combine(VaultService.VaultPath, "index.enc");
            Assert.True(File.Exists(index), "缺少 index.enc");
            File.WriteAllBytes(index, Encoding.UTF8.GetBytes("corrupted-index"));
            VaultService.Lock();   // 重新锁定，模拟下次启动解锁损坏索引

            bool threw = false;
            try { VaultService.Unlock("pw1234"); }
            catch { threw = true; }

            // 可靠性要求：索引损坏应明确报错，且不能把私密空间留在“已解锁但不可用”状态
            Assert.True(threw, "索引损坏未抛出可识别错误");
            Assert.True(VaultService.IsLocked, "索引损坏后私密空间处于未锁定状态，存在暴露风险");
            return "索引损坏时抛出错误且保持锁定";
        }
        finally { WipeVault(); }
    }

    private static string VaultLockedFileInFolder()
    {
        try
        {
            FreshDeep();
            string src = T.Dir("rel_locked_dir_src");
            string tree = Directory.CreateDirectory(Path.Combine(src, "资料")).FullName;
            string free = T.WriteFile(tree, "free.txt", "free");
            string locked = T.WriteFile(tree, "locked.txt", "locked");

            int count;
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                count = VaultService.EncryptIn(tree, deleteSource: true);
            }

            // 被占用文件必须仍在源目录，不能被误删；已加密文件必须能在私密空间找到
            bool lockedPreserved = File.Exists(locked);
            bool freeInVault = VaultService.ListVirtual().Any(v => v.Name == "free.txt");
            Assert.True(lockedPreserved || freeInVault, "目录加密失败时源文件/私密空间均无该文件");
            Assert.True(lockedPreserved, "被占用文件在目录加密过程中丢失");
            Assert.True(freeInVault, "可加密文件未被收进私密空间");
            return $"目录含占用文件时：收编 {count} 个，占用文件保留";
        }
        finally { WipeVault(); }
    }

    // ============================================================ 文件夹锁

    private static string FolderLockCycles()
    {
        string baseDir = T.Dir("rel_lock 中文 路径");
        string dir = Directory.CreateDirectory(Path.Combine(baseDir, "子目录")).FullName;
        T.WriteFile(dir, "secret.txt", "x");
        using var backup = FileBackup.Take(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow", "folder-locks.json"));
        try
        {
            for (int i = 0; i < 20; i++)
            {
                FolderLockService.LockFolder(dir, "pw", "acl");
                Assert.True(IsDenied(dir), $"第 {i + 1} 次锁定未拒绝访问");
                Assert.True(FolderLockService.UnlockFolder(dir, "pw"), $"第 {i + 1} 次解锁失败");
                Assert.False(IsDenied(dir), $"第 {i + 1} 次解锁后仍拒绝访问");
                FolderLockService.Relock(dir);
            }

            string child = Directory.CreateDirectory(Path.Combine(dir, "子子目录")).FullName;
            FolderLockService.LockFolder(dir, "pw", "hide");
            Assert.True(FolderLockService.IsUnderLocked(child));
            Assert.Equal(dir, FolderLockService.LockRootOf(child));
            FolderLockService.RemoveLock(dir);
            Assert.False(IsDenied(dir), "RemoveLock 后仍拒绝访问（ACL 锁切到隐藏模式后残留 deny）");
            return "20 次 ACL 锁定/解锁/重锁稳定；中文/空格/嵌套路径判定正确";
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            try { VaultService.RemoveReadDeny(dir); } catch { }
            try { File.SetAttributes(dir, File.GetAttributes(dir) & ~FileAttributes.Hidden); } catch { }
            backup.Restore();
        }
    }

    // ============================================================ 外部搜索

    private static string ExternalSearchLargeAndCancel()
    {
        string dir = T.Dir("rel_search");
        string script = Path.Combine(dir, "many.cmd");
        File.WriteAllText(script,
            "@echo off\r\nfor /L %%i in (1,1,5000) do @echo C:\\Windows\\notepad.exe\r\n");
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var sw = Stopwatch.StartNew();
        var result = ExternalSearch.Query(cmd, $"/c \"{script}\"", "", dir, 100, 15000, CancellationToken.None);
        sw.Stop();
        Assert.Equal(1, result.Count, "5000 行重复路径应去重为 1 条");
        Assert.True(sw.ElapsedMilliseconds < 15000, $"大输出解析耗时 {sw.ElapsedMilliseconds} ms");

        // 取消响应：外部进程运行中取消，Query 不应等满超时
        using var cts = new CancellationTokenSource();
        var task = Task.Run(() => ExternalSearch.Query(cmd, "/c ping -n 6 127.0.0.1", "",
            dir, 10, 15000, cts.Token));
        Thread.Sleep(250);
        var cancelSw = Stopwatch.StartNew();
        cts.Cancel();
        bool canceled = false;
        try { task.Wait(15000); }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { canceled = true; }
        catch (OperationCanceledException) { canceled = true; }
        cancelSw.Stop();
        Assert.True(canceled, "取消后未抛出取消异常");
        Assert.True(cancelSw.ElapsedMilliseconds < 2500, $"取消后等待 {cancelSw.ElapsedMilliseconds} ms，未及时终止外部进程");
        return $"5000 行去重耗时 {sw.ElapsedMilliseconds} ms；取消响应 {cancelSw.ElapsedMilliseconds} ms";
    }

    // ============================================================ 文档 / PDF

    private static string PreviewRobustness()
    {
        string dir = T.Dir("rel_docs");

        // 大 docx：4000 段，应截断到 30000 字符左右且不挂起
        string docx = Path.Combine(dir, "large.docx");
        var sb = new StringBuilder();
        sb.Append("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>");
        for (int i = 0; i < 4000; i++)
            sb.Append($"<w:p><w:r><w:t>第{i}段内容测试文本</w:t></w:r></w:p>");
        sb.Append("</w:body></w:document>");
        CreateZip(docx, ("word/document.xml", sb.ToString()));
        var sw = Stopwatch.StartNew();
        var doc = DocumentText.Extract(docx, "docx");
        sw.Stop();
        Assert.True(doc.Error == null, doc.Error ?? "");
        Assert.True((doc.Text ?? "").Length <= 31000, "大 docx 未截断");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"大 docx 提取耗时 {sw.ElapsedMilliseconds} ms");

        // 损坏的 docx/xlsx/pptx/zip 返回错误而不抛异常
        foreach (string ext in new[] { "docx", "xlsx", "pptx", "zip" })
        {
            string bad = T.WriteFile(dir, "bad." + ext, "not a zip");
            var r = DocumentText.Extract(bad, ext);
            Assert.NotNull(r.Error, "损坏文件未返回错误：" + ext);
        }

        // PDF 错误路径：空文件、随机字节、>200MB 直接拒绝
        string empty = T.WriteFile(dir, "empty.pdf", "");
        var p1 = PdfSession.OpenAsync(empty).GetAwaiter().GetResult();
        Assert.True(p1.session == null && p1.error != null, "空 PDF 未返回错误");

        string corrupt = Path.Combine(dir, "corrupt.pdf");
        File.WriteAllBytes(corrupt, new byte[1024]);
        var p2 = PdfSession.OpenAsync(corrupt).GetAwaiter().GetResult();
        Assert.True(p2.session == null && p2.error != null, "损坏 PDF 未返回错误");

        string huge = Path.Combine(dir, "huge.pdf");
        using (var fs = File.Create(huge)) fs.SetLength(201L * 1024 * 1024);
        var p3 = PdfSession.OpenAsync(huge).GetAwaiter().GetResult();
        Assert.True(p3.session == null && p3.error != null, "超大 PDF 未拒绝");
        return "大 docx 截断；损坏 docx/xlsx/pptx/zip 与空/损坏/超大 PDF 均安全返回错误";
    }

    // ============================================================ 插件

    private static string PluginStress()
    {
        string root = T.Dir("rel_plugins");
        for (int i = 0; i < 15; i++)
        {
            string d = Directory.CreateDirectory(Path.Combine(root, $"p{i}")).FullName;
            T.WriteFile(d, "plugin.json", $$"""
            {
              "id": "rel.p{{i}}",
              "name": "插件{{i}}",
              "exec": { "path": "C:\\Windows\\System32\\cmd.exe", "arguments": "/c exit 0" },
              "commands": [ { "id": "run", "label": "运行{{i}}", "extensions": [".txt"] } ]
            }
            """);
        }
        string badJson = Directory.CreateDirectory(Path.Combine(root, "badjson")).FullName;
        T.WriteFile(badJson, "plugin.json", "{ bad json");
        string noId = Directory.CreateDirectory(Path.Combine(root, "noid")).FullName;
        T.WriteFile(noId, "plugin.json", "{ \"name\": \"无 id\", \"exec\": { \"path\": \"cmd.exe\" } }");
        string missing = Directory.CreateDirectory(Path.Combine(root, "missingexe")).FullName;
        T.WriteFile(missing, "plugin.json", """
        { "id": "rel.missing", "name": "缺失程序", "exec": { "path": "Z:\\nope.exe" }, "commands": [ { "id": "x", "label": "x" } ] }
        """);
        // 重复 id
        string dup = Directory.CreateDirectory(Path.Combine(root, "dup")).FullName;
        T.WriteFile(dup, "plugin.json", """
        { "id": "rel.p0", "name": "重复", "exec": { "path": "cmd.exe" }, "commands": [ { "id": "dup", "label": "dup" } ] }
        """);

        PluginService.Root = root;
        var host = new RelHost();
        PluginService.Host = host;
        var sw = Stopwatch.StartNew();
        PluginService.Reload(new AppState());
        sw.Stop();

        Assert.True(PluginService.Plugins.Count >= 18, "插件发现数量不足");
        var missingEntry = PluginService.Plugins.FirstOrDefault(p => p.Manifest.Id == "rel.missing");
        Assert.NotNull(missingEntry, "缺失程序插件未发现");
        Assert.True(missingEntry!.IsExternal, "缺失程序插件类型错误");
        Assert.True(missingEntry.Error == null, "外部程序插件不应在加载阶段报错");
        PluginService.Execute(missingEntry, missingEntry.Manifest.Commands[0], host);
        Assert.True(host.Toasts.Any(t => t.Contains("找不到程序") || t.Contains("启动失败")),
            "执行缺失程序未产生可读提示");
        Assert.True(PluginService.Plugins.Any(p => p.Manifest.Id == "rel.p0"), "有效插件未加载");
        var txt = new PluginItem { Name = "a.txt", FullPath = Path.Combine(root, "a.txt"), Extension = ".txt" };
        int cmdCount = PluginService.Commands("selection", new[] { txt }).Count(c => c.Command.Id == "run");
        // 重复 id 只取第一个；若 dup 目录先被枚举，rel.p0 的有效 run 命令会被替换，故允许 14 条
        Assert.True(cmdCount >= 14, $"有效命令数不足：{cmdCount}，插件数={PluginService.Plugins.Count}");
        Assert.Equal(1, PluginService.Plugins.Count(p => p.Manifest.Id == "rel.p0"), "重复 id 应只加载一次");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"插件加载耗时 {sw.ElapsedMilliseconds} ms");
        return $"18+ 插件混合清单（坏 JSON/缺 id/重复/缺失程序）加载稳定，缺失程序执行有提示，耗时 {sw.ElapsedMilliseconds} ms";
    }

    // ============================================================ 缩略图

    private static string ThumbnailBatch()
    {
        string dir = T.Dir("rel_thumbs");
        var files = new List<string>();
        for (int i = 0; i < 20; i++)
        {
            string png = Path.Combine(dir, $"img{i}.png");
            CreatePng(png, 48);
            files.Add(png);
        }
        for (int i = 0; i < 10; i++)
        {
            string bad = Path.Combine(dir, $"bad{i}.png");
            File.WriteAllText(bad, "not png");
            files.Add(bad);
        }
        for (int i = 0; i < 10; i++) files.Add(Path.Combine(dir, $"missing{i}.png"));

        var tasks = files.Select(f => ThumbnailService.GetAsync(f, 96, allowIconFallback: true)).ToList();
        var all = Task.WhenAll(tasks);
        Assert.True(all.Wait(20000), "缩略图批量请求超时");
        int okCount = tasks.Count(t => t.IsCompletedSuccessfully && t.Result != null);
        Assert.True(okCount >= 20, $"有效图片缩略图数量不足：{okCount}");
        return $"40 个混合缩略图请求全部完成，返回非空 {okCount} 个";
    }

    // ============================================================ 工具

    private static void Check(string id, string name, Func<string> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string detail = body();
            Items.Add(new RelItem(id, name, "通过", detail, sw.ElapsedMilliseconds));
            Console.WriteLine($"[通过] {id} {name} → {detail}");
        }
        catch (SkipException ex)
        {
            Items.Add(new RelItem(id, name, "跳过", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[跳过] {id} {name} → {ex.Message}");
        }
        catch (Exception ex)
        {
            Items.Add(new RelItem(id, name, "失败", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[失败] {id} {name} → {ex.Message}");
        }
    }

    private static void FreshDeep()
    {
        WipeVault();
        Directory.CreateDirectory(Path.GetDirectoryName(VaultService.VaultPath)!);
        VaultService.Create("pw1234", "deep");
        Assert.True(VaultService.Unlock("pw1234"), "深度私密空间解锁失败");
    }

    private static void WipeVault()
    {
        try { VaultService.Lock(); } catch { }
        try { VaultService.Unlock(); } catch { }
        try { if (Directory.Exists(VaultService.VaultPath)) Directory.Delete(VaultService.VaultPath, true); } catch { }
        try
        {
            if (File.Exists(VaultService.MetaPath))
            {
                File.SetAttributes(VaultService.MetaPath, FileAttributes.Normal);
                File.Delete(VaultService.MetaPath);
            }
        }
        catch { }
        try { if (Directory.Exists(VaultService.TempPath)) Directory.Delete(VaultService.TempPath, true); } catch { }
    }

    private static bool IsDenied(string dir)
    {
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
            _ = e.MoveNext();
            return false;
        }
        catch { return true; }
    }

    private static void CreateZip(string path, params (string Name, string Content)[] entries)
    {
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var e = zip.CreateEntry(name);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(content);
        }
    }

    private static void CreatePng(string path, int size)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var bmp = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
                byte[] pixels = new byte[size * size * 4];
                for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 90; pixels[i + 1] = 160; pixels[i + 2] = 220; pixels[i + 3] = 255; }
                bmp.WritePixels(new System.Windows.Int32Rect(0, 0, size, size), pixels, size * 4, 0);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(path);
                enc.Save(fs);
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new AssertFailException("生成 PNG 失败：" + error.Message);
    }

    private sealed class RelHost : IPluginHost
    {
        public List<string> Toasts { get; } = new();
        public string CurrentFolder => Path.GetTempPath();
        public IReadOnlyList<PluginItem> SelectedItems { get; } = Array.Empty<PluginItem>();
        public void Toast(string message) => Toasts.Add(message);
        public void Refresh() { }
        public string? PickFolder(string title, string? startPath = null) => null;
        public bool Confirm(string message, string? title = null) => true;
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
        File.WriteAllText(Path.Combine(T.ResultsDir, "extension-reliability-results.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
    }
}
