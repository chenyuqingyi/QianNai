using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileFlow.Models;
using FileFlow.Plugin;
using FileFlow.Services;
using Microsoft.Win32;

namespace FileFlow.Tests;

internal static class IntegrationTests
{
    private static readonly string CmdExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    public static void RunAll()
    {
        T.Run("EXT-01", "外部搜索", "参数模板占位符替换与引号", ExtBuildArgs);
        T.Run("EXT-02", "外部搜索", "无占位符自动追加关键词", ExtAppendQuery);
        T.Run("EXT-03", "外部搜索", "工具名显示与配置判定", ExtDisplay);
        T.Run("EXT-04", "外部搜索", "解析真实进程输出并去重/限量", ExtQuery);
        T.Run("EXT-05", "外部搜索", "非零退出码抛出可读错误", ExtBadExit);
        T.Run("EXT-06", "外部搜索", "超时终止并报错", ExtTimeout);

        T.Run("ARCH-01", "外部压缩", "参数模板替换", ArchBuildArgs);
        T.Run("ARCH-02", "外部压缩", "程序启动成功/失败返回", ArchRun);

        T.Run("REG-01", "右键菜单", "注册与移除 HKCU 右键菜单", RegistryInstall);

        T.Run("LNK-01", "快捷方式", "创建 .lnk 并解析目标", LinkCreate);
        T.Run("LNK-02", "快捷方式", "无效目标目录返回错误", LinkInvalid);

        T.Run("DOC-01", "文档提取", "docx 正文与表格提取", DocDocx);
        T.Run("DOC-02", "文档提取", "xlsx 共享字符串与内联字符串", DocXlsx);
        T.Run("DOC-03", "文档提取", "pptx 幻灯片文字提取", DocPptx);
        T.Run("DOC-04", "文档提取", "zip 条目列表", DocZip);
        T.Run("DOC-05", "文档提取", "损坏的 Office 文件返回错误", DocCorrupt);
        T.Run("DOC-06", "文档提取", "可提取扩展名判定", DocCanExtract);

        T.Run("PLUGIN-01", "插件", "发现外部程序插件并识别类型", PluginDiscover);
        T.Run("PLUGIN-02", "插件", "按右键位置与扩展名过滤命令", PluginFilter);
        T.Run("PLUGIN-03", "插件", "执行外部程序插件", PluginExecute);
        T.Run("PLUGIN-04", "插件", "坏插件/停用插件不影响宿主", PluginBroken);

        T.Run("THUMB-01", "缩略图", "PNG 生成系统缩略图", ThumbnailPng);

        T.Run("PDF-01", "PDF 预览", "最小 PDF 打开并渲染首页", PdfRender);

        T.Run("ALIST-01", "AList", "镜像源候选顺序与直连兜底", AlistCandidates);
        T.Run("ALIST-02", "AList", "空镜像源仅保留直连", AlistEmpty);

        T.Run("WEBDAV-01", "WebDAV", "虚拟路径识别", DavPath);
        T.Run("WEBDAV-02", "WebDAV", "虚拟路径解析到网络位置", DavResolve);
        T.Run("WEBDAV-03", "WebDAV", "HTTP/HTTPS 地址识别", DavHttp);

        T.Run("GLOBAL-01", "全盘搜索", "System.ItemUrl 还原真实路径", GlobalRealPath);
        T.Run("GLOBAL-02", "全盘搜索", "空关键词不访问索引", GlobalEmpty);
    }

    // ============================================================ 外部搜索

    private static void ExtBuildArgs()
    {
        string args = ExternalSearch.BuildArgs("-n {limit} -utf8 {query}", "a b", @"C:\某 目录", 50);
        Assert.Equal("-n 50 -utf8 \"a b\"", args);

        string raw = ExternalSearch.BuildArgs("{rawquery}", "a\"b", @"C:\x", 10);
        Assert.Equal("ab", raw);

        string folder = ExternalSearch.BuildArgs("{folder}", "kw", @"C:\某 目录", 10);
        Assert.Equal("\"C:\\某 目录\" \"kw\"", folder, "无 {query} 占位符时应自动追加关键词");
    }

    private static void ExtAppendQuery()
    {
        Assert.Equal("-n 5 \"关键词\"", ExternalSearch.BuildArgs("-n {limit}", "关键词", @"C:\x", 5));
        Assert.Equal("\"关键词\"", ExternalSearch.BuildArgs("", "关键词", @"C:\x", 5));
        Assert.Equal("\"关键词\"", ExternalSearch.BuildArgs("   ", "关键词", @"C:\x", 5));
    }

    private static void ExtDisplay()
    {
        Assert.Equal("Everything", ExternalSearch.ToolDisplayName(Path.Combine(T.TestRoot, "es.exe")));
        Assert.Equal("工具", ExternalSearch.ToolDisplayName(""));
        string longName = Path.Combine(T.TestRoot, "very-long-tool-name.exe");
        Assert.True(ExternalSearch.ToolDisplayName(longName).EndsWith("…"));
        Assert.False(ExternalSearch.IsConfigured(Path.Combine(T.TestRoot, "missing.exe")));
        Assert.True(ExternalSearch.IsConfigured(CmdExe));
    }

    private static void ExtQuery()
    {
        var result = ExternalSearch.Query(CmdExe,
            "/c echo C:\\Windows\\notepad.exe & echo C:\\Windows\\notepad.exe",
            "", T.TestRoot, 10, 10000, CancellationToken.None);
        Assert.Equal(1, result.Count, "相同路径应去重");
        Assert.Equal("notepad.exe", result[0].Name);
        Assert.True(result[0].FullPath.Equals(@"C:\Windows\notepad.exe", StringComparison.OrdinalIgnoreCase));

        var junk = ExternalSearch.Query(CmdExe, "/c echo not-a-path", "", T.TestRoot, 10, 10000,
            CancellationToken.None);
        Assert.Equal(0, junk.Count, "非完整路径应被忽略");

        var limited = ExternalSearch.Query(CmdExe,
            "/c echo C:\\Windows\\notepad.exe & echo C:\\Windows\\explorer.exe",
            "", T.TestRoot, 1, 10000, CancellationToken.None);
        Assert.Equal(1, limited.Count, "结果上限应生效");
    }

    private static void ExtBadExit()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ExternalSearch.Query(CmdExe, "/c exit 3", "", T.TestRoot, 10, 10000, CancellationToken.None));
    }

    private static void ExtTimeout()
    {
        Assert.Throws<TimeoutException>(() =>
            ExternalSearch.Query(CmdExe, "/c ping -n 8 127.0.0.1 >nul", "", T.TestRoot, 10, 300,
                CancellationToken.None));
    }

    // ============================================================ 压缩程序

    private static void ArchBuildArgs()
    {
        string args = ArchiveRunner.BuildArgs("x {archive} -o{dest} {files}",
            @"C:\a b.zip", @"D:\out dir", new[] { @"C:\a b\1.txt", @"C:\a b\2.txt" });
        Assert.Equal("x \"C:\\a b.zip\" -o\"D:\\out dir\" \"C:\\a b\\1.txt\" \"C:\\a b\\2.txt\"", args);

        string partial = ArchiveRunner.BuildArgs("{archive} {dest} {files}", @"C:\a.zip");
        Assert.Equal("\"C:\\a.zip\" {dest} {files}", partial);
    }

    private static void ArchRun()
    {
        Assert.True(ArchiveRunner.Run(CmdExe, "/c exit 0", out string? err), err ?? "");
        Assert.False(ArchiveRunner.Run(Path.Combine(T.TestRoot, "no-such-tool.exe"), "", out string? err2));
        Assert.True(err2 != null && err2.Length > 0);
    }

    // ============================================================ 右键菜单注册

    private static void RegistryInstall()
    {
        string[] keys =
        {
            @"Software\Classes\*\shell\FileFlow.MoveTo",
            @"Software\Classes\*\shell\FileFlow.CopyTo",
            @"Software\Classes\Directory\shell\FileFlow.MoveTo",
            @"Software\Classes\Directory\shell\FileFlow.CopyTo",
        };
        using var snap = RegSnapshot.Capture(keys);
        try
        {
            ContextMenuRegistry.Install();
            Assert.True(ContextMenuRegistry.IsInstalled());
            foreach (string k in keys)
            {
                using var key = Registry.CurrentUser.OpenSubKey(k);
                Assert.NotNull(key, "缺少注册项 " + k);
                string label = key!.GetValue(null)?.ToString() ?? "";
                Assert.True(label.Contains("到文件夹"), "菜单标题异常：" + label);
                using var cmd = key.OpenSubKey("command");
                string command = cmd?.GetValue(null)?.ToString() ?? "";
                Assert.Contains(command, "--");
                Assert.Contains(command, ContextMenuRegistry.ExePath);
            }

            ContextMenuRegistry.Uninstall();
            Assert.False(ContextMenuRegistry.IsInstalled());
            Assert.True(keys.All(k => Registry.CurrentUser.OpenSubKey(k) == null), "卸载后仍有残留注册项");
        }
        finally
        {
            ContextMenuRegistry.Uninstall();
            snap.Restore();
        }
    }

    // ============================================================ 快捷方式

    private static void LinkCreate()
    {
        string dir = T.Dir("lnk");
        string target = T.WriteFile(dir, "target.txt", "t");
        string link = Path.Combine(dir, "快捷方式.lnk");
        string? err = ShellLink.Create(target, link, "测试快捷方式");
        Assert.True(err == null, err ?? "");
        Assert.True(File.Exists(link));
        Assert.True(new FileInfo(link).Length > 0);

        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) Assert.Skip("系统未注册 WScript.Shell");
        dynamic shell = Activator.CreateInstance(type!)!;
        dynamic shortcut = shell.CreateShortcut(link);
        string resolved = (string)shortcut.TargetPath;
        Assert.Equal(target, resolved, "快捷方式目标不一致");
    }

    private static void LinkInvalid()
    {
        string dir = T.Dir("lnk_bad");
        string target = T.WriteFile(dir, "target.txt", "t");
        string link = Path.Combine(dir, "不存在的子目录", "bad.lnk");
        string? err = ShellLink.Create(target, link);
        Assert.NotNull(err);
    }

    // ============================================================ 文档提取

    private static void DocDocx()
    {
        string p = Path.Combine(T.Dir("docx"), "测试.docx");
        CreateZip(p,
            ("word/document.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
                <w:p><w:r><w:t>第一段中文</w:t></w:r></w:p>
                <w:tbl>
                  <w:tr><w:tc><w:p><w:r><w:t>A1</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>B1</w:t></w:r></w:p></w:tc></w:tr>
                  <w:tr><w:tc><w:p><w:r><w:t>A2</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>B2</w:t></w:r></w:p></w:tc></w:tr>
                </w:tbl>
                <w:p><w:r><w:t>结尾</w:t></w:r></w:p>
              </w:body>
            </w:document>
            """));

        var doc = DocumentText.Extract(p, "docx");
        Assert.True(doc.Error == null, doc.Error ?? "");
        Assert.Contains(doc.Text ?? "", "第一段中文");
        Assert.Contains(doc.Text ?? "", "A1");
        Assert.Contains(doc.Caption ?? "", "1 个表格");
    }

    private static void DocXlsx()
    {
        string p = Path.Combine(T.Dir("xlsx"), "测试.xlsx");
        CreateZip(p,
            ("xl/sharedStrings.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <si><t>苹果</t></si><si><t>香蕉</t></si>
            </sst>
            """),
            ("xl/worksheets/sheet1.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c></row>
                <row r="2"><c r="A2"><v>42</v></c><c r="B2" t="inlineStr"><is><t>直接文本</t></is></c></row>
              </sheetData>
            </worksheet>
            """));

        var doc = DocumentText.Extract(p, "xlsx");
        Assert.True(doc.Error == null, doc.Error ?? "");
        Assert.Contains(doc.Text ?? "", "苹果");
        Assert.Contains(doc.Text ?? "", "香蕉");
        Assert.Contains(doc.Text ?? "", "42");
        Assert.Contains(doc.Text ?? "", "直接文本");
        Assert.Contains(doc.Caption ?? "", "1 个工作表");
    }

    private static void DocPptx()
    {
        string p = Path.Combine(T.Dir("pptx"), "测试.pptx");
        CreateZip(p,
            ("ppt/slides/slide1.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
                   xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld><p:spTree><p:sp><p:txBody>
                <a:p><a:r><a:t>幻灯片标题</a:t></a:r></a:p>
                <a:p><a:r><a:t>第二行</a:t></a:r></a:p>
              </p:txBody></p:sp></p:spTree></p:cSld>
            </p:sld>
            """));

        var doc = DocumentText.Extract(p, "pptx");
        Assert.True(doc.Error == null, doc.Error ?? "");
        Assert.Contains(doc.Text ?? "", "幻灯片标题");
        Assert.Contains(doc.Text ?? "", "第二行");
        Assert.Contains(doc.Caption ?? "", "前 1 页");
    }

    private static void DocZip()
    {
        string dir = T.Dir("zip_src");
        T.WriteFile(dir, "a.txt", "aaaaaaaaaa");
        T.WriteFile(dir, "b.txt", "bbbbb");
        string zip = Path.Combine(T.Dir("zip_out"), "测试.zip");
        ZipFile.CreateFromDirectory(dir, zip);

        var doc = DocumentText.Extract(zip, "zip");
        Assert.True(doc.Error == null, doc.Error ?? "");
        Assert.Contains(doc.Text ?? "", "a.txt");
        Assert.Contains(doc.Text ?? "", "b.txt");
        Assert.Contains(doc.Caption ?? "", "共 2 项");
    }

    private static void DocCorrupt()
    {
        string p = Path.Combine(T.Dir("doc_bad"), "坏.docx");
        T.WriteFile(Path.GetDirectoryName(p)!, "坏.docx", "this is not a zip");
        var doc = DocumentText.Extract(p, "docx");
        Assert.NotNull(doc.Error);
        Assert.Contains(doc.Error ?? "", "不是有效的");
    }

    private static void DocCanExtract()
    {
        foreach (string ext in new[] { "docx", "docm", "xlsx", "xlsm", "pptx", "zip", "jar", "epub" })
            Assert.True(DocumentText.CanExtract(ext), "应支持 " + ext);
        foreach (string ext in new[] { "doc", "xls", "ppt", "pdf", "txt", "rar" })
            Assert.False(DocumentText.CanExtract(ext), "不应支持 " + ext);
    }

    // ============================================================ 插件

    private static string? _pluginRoot;

    private static void PluginDiscover()
    {
        string root = BuildPluginTree();
        PluginService.Root = root;
        PluginService.Host = new TestHost();
        PluginService.Reload(new AppState { DisabledPlugins = new List<string> { "bench.off" } });

        Assert.Equal(3, PluginService.Plugins.Count);
        var external = PluginService.Plugins.First(p => p.Manifest.Id == "bench.exec");
        Assert.True(external.IsExternal);
        Assert.True(external.Error == null, external.Error ?? "");
    }

    private static void PluginFilter()
    {
        string root = BuildPluginTree();
        PluginService.Root = root;
        PluginService.Host = new TestHost();
        PluginService.Reload(new AppState { DisabledPlugins = new List<string> { "bench.off" } });

        var txt = new PluginItem { Name = "a.txt", FullPath = Path.Combine(root, "a.txt"), Extension = ".txt" };
        var png = new PluginItem { Name = "b.png", FullPath = Path.Combine(root, "b.png"), Extension = ".png" };

        Assert.True(PluginService.Commands("selection", new[] { txt }).Any(c => c.Command.Id == "run"));
        Assert.False(PluginService.Commands("background", new[] { txt }).Any(c => c.Command.Id == "run"));
        Assert.False(PluginService.Commands("selection", new[] { png }).Any(c => c.Command.Id == "run"));
    }

    private static void PluginExecute()
    {
        string root = BuildPluginTree();
        string result = Path.Combine(root, "exec_result.txt");
        bool wrote = false;
        PluginService.Root = root;
        PluginService.Host = new TestHost();
        PluginService.Reload(new AppState());

        var entry = PluginService.Plugins.First(p => p.Manifest.Id == "bench.exec");
        PluginService.Execute(entry, entry.Manifest.Commands[0], PluginService.Host!);
        for (int i = 0; i < 50 && !wrote; i++)
        {
            Thread.Sleep(100);
            wrote = File.Exists(result);
        }
        Assert.True(wrote, "外部插件未产生输出文件");
        Assert.True(File.ReadAllText(result).Trim().Length > 0);
    }

    private static void PluginBroken()
    {
        string root = BuildPluginTree();
        PluginService.Root = root;
        PluginService.Host = new TestHost();
        PluginService.Reload(new AppState { DisabledPlugins = new List<string> { "bench.off" } });

        var broken = PluginService.Plugins.First(p => p.Manifest.Id == "bench.broken");
        Assert.NotNull(broken.Error, "缺失程序集应标记错误而不是崩溃");
        var off = PluginService.Plugins.First(p => p.Manifest.Id == "bench.off");
        Assert.False(off.Enabled, "禁用插件应标记为停用");
        Assert.True(PluginService.Commands("selection", Array.Empty<PluginItem>())
            .All(c => c.Entry.Manifest.Id != "bench.broken"), "坏插件不应出现在菜单中");
    }

    private static string BuildPluginTree()
    {
        if (_pluginRoot != null && Directory.Exists(_pluginRoot)) return _pluginRoot;

        string root = T.Dir("plugins");
        _pluginRoot = root;
        string exec = Directory.CreateDirectory(Path.Combine(root, "exec-plugin")).FullName;
        string broken = Directory.CreateDirectory(Path.Combine(root, "broken-managed")).FullName;
        string off = Directory.CreateDirectory(Path.Combine(root, "disabled-plugin")).FullName;
        string result = Path.Combine(root, "exec_result.txt");

        string execArgs = "/c echo {folder}> \"" + result + "\"";
        T.WriteFile(exec, "plugin.json", $$"""
        {
          "id": "bench.exec",
          "name": "外部程序插件",
          "exec": {
            "path": "C:\\Windows\\System32\\cmd.exe",
            "arguments": {{System.Text.Json.JsonSerializer.Serialize(execArgs)}}
          },
          "commands": [
            { "id": "run", "label": "外部程序命令", "contexts": ["selection"], "extensions": [".txt"] }
          ]
        }
        """);
        T.WriteFile(broken, "plugin.json", """
        {
          "id": "bench.broken",
          "name": "缺少程序集的插件",
          "entry": "Missing.dll",
          "commands": [ { "id": "x", "label": "坏插件命令" } ]
        }
        """);
        T.WriteFile(off, "plugin.json", """
        {
          "id": "bench.off",
          "name": "被禁用的插件",
          "exec": { "path": "C:\\Windows\\System32\\cmd.exe" },
          "commands": [ { "id": "y", "label": "禁用命令" } ]
        }
        """);
        return root;
    }

    // ============================================================ 缩略图 / PDF

    private static void ThumbnailPng()
    {
        string dir = T.Dir("thumb");
        string png = Path.Combine(dir, "sample.png");
        CreatePng(png, 96);

        Task<ImageSource?> task = ThumbnailService.GetAsync(png, 96, allowIconFallback: true);
        bool done = task.Wait(15000);
        Assert.True(done, "缩略图请求超时");
        var img = task.Result;
        if (img == null) Assert.Warn("当前系统 Shell 未返回 PNG 缩略图");
        Assert.True(img!.Width > 0 && img.Height > 0, "缩略图尺寸异常");
    }

    private static void PdfRender()
    {
        string dir = T.Dir("pdf");
        string pdf = Path.Combine(dir, "sample.pdf");
        WriteMinimalPdf(pdf);

        BitmapSource? bmp = null;
        string? openError = null;
        uint pages = 0;
        string? fatal = null;

        var task = Task.Run(async () =>
        {
            try
            {
                var (session, error) = await PdfSession.OpenAsync(pdf);
                openError = error;
                if (session == null) return;
                pages = session.PageCount;
                bmp = await session.RenderAsync(0, 400);
                session.Dispose();
            }
            catch (Exception ex)
            {
                fatal = ex.Message;
            }
        });
        Assert.True(task.Wait(30000), "PDF 渲染超时");

        if (fatal != null && (fatal.Contains("apartment", StringComparison.OrdinalIgnoreCase)
                              || fatal.Contains("COM", StringComparison.OrdinalIgnoreCase)))
            Assert.Skip("当前宿主不支持 WinRT PDF 渲染：" + fatal);

        Assert.True(fatal == null, fatal ?? "");
        Assert.True(openError == null, openError ?? "");
        Assert.Equal(1u, pages);
        Assert.NotNull(bmp, "PDF 首页未渲染出位图");
        Assert.True(bmp!.PixelWidth > 0 && bmp.PixelHeight > 0);
    }

    // ============================================================ AList / WebDAV

    private static void AlistCandidates()
    {
        var urls = AListService.BuildCandidates(new[]
        {
            "https://ghfast.top/",
            "",
            "https://mirror.example/{url}",
        });
        Assert.Equal(3, urls.Count, "两条有效镜像 + 直连兜底");
        Assert.Contains(urls[0], "ghfast.top/https://github.com/alist-org/alist");
        Assert.Contains(urls[1], "mirror.example/https://github.com/alist-org/alist");
        Assert.Equal(AListService.DownloadUrl, urls[^1]);
    }

    private static void AlistEmpty()
    {
        var urls = AListService.BuildCandidates(Array.Empty<string>());
        Assert.Equal(1, urls.Count);
        Assert.Equal(AListService.DownloadUrl, urls[0]);
    }

    private static void DavPath()
    {
        Assert.True(WebDavService.IsDavPath("wdv://abc/path"));
        Assert.True(WebDavService.IsDavPath("WDV://abc"));
        Assert.False(WebDavService.IsDavPath("http://127.0.0.1/dav"));
        Assert.False(WebDavService.IsDavPath(null));
    }

    private static void DavResolve()
    {
        var state = new AppState
        {
            NetworkLocations = new List<FavoriteEntry>
            {
                new() { Id = "abc", Name = "NAS", Path = "http://127.0.0.1:5244/dav" },
                new() { Id = "bad", Name = "本地", Path = @"C:\local" },
            },
        };
        var hit = WebDavService.Resolve("wdv://abc/sub/dir", state);
        Assert.NotNull(hit);
        Assert.Equal("NAS", hit!.Value.Loc.Name);
        Assert.Equal("sub/dir", hit.Value.SubPath);

        Assert.True(WebDavService.Resolve("wdv://unknown/x", state) == null);
        Assert.True(WebDavService.Resolve("wdv://bad/x", state) == null, "非 HTTP 地址不应解析为 WebDAV");
    }

    private static void DavHttp()
    {
        Assert.True(WebDavService.IsHttpUrl("https://example.com/dav"));
        Assert.True(WebDavService.IsHttpUrl("HTTP://example.com"));
        Assert.False(WebDavService.IsHttpUrl("ftp://example.com"));
        Assert.False(WebDavService.IsHttpUrl(@"C:\local"));
    }

    // ============================================================ 全盘搜索

    private static void GlobalRealPath()
    {
        string p = GlobalSearch.RealPath("file:C:/Users/%E4%B8%AD%E6%96%87/a%20b.txt", "");
        Assert.Equal(@"C:\Users\中文\a b.txt", p);
        Assert.Equal(@"D:\display\a.txt", GlobalSearch.RealPath("", @"D:\display\a.txt"));
    }

    private static void GlobalEmpty()
    {
        var r = GlobalSearch.Query("   ", 10, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(0, r!.Count);
    }

    // ============================================================ 工具

    private static void CreateZip(string path, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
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
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = 80;
                    pixels[i + 1] = 180;
                    pixels[i + 2] = 240;
                    pixels[i + 3] = 255;
                }
                bmp.WritePixels(new System.Windows.Int32Rect(0, 0, size, size), pixels, size * 4, 0);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(path);
                encoder.Save(fs);
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new AssertFailException("生成 PNG 失败：" + error.Message);
    }

    private static void WriteMinimalPdf(string path)
    {
        string stream = "BT /F1 24 Tf 20 100 Td (Hello FileFlow) Tj ET";
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };

        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        int xref = sb.Length;
        sb.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (int o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }

    private sealed class TestHost : IPluginHost
    {
        public string CurrentFolder => Path.GetTempPath();
        public IReadOnlyList<PluginItem> SelectedItems { get; } = Array.Empty<PluginItem>();
        public void Toast(string message) { }
        public void Refresh() { }
        public string? PickFolder(string title, string? startPath = null) => null;
        public bool Confirm(string message, string? title = null) => true;
    }
}
