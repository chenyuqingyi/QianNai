using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow.Tests;

/// <summary>
/// 功能缺失探测：验证“作为文件管理器应有的能力”是否具备。
/// 运行方式：dotnet run --project tests/FileFlow.Tests -c Release -- --gaps
/// 结果写入 tests/results/gap-results.json。
/// </summary>
internal static class GapProbe
{
    private sealed record Gap(
        string Id, string Area, string Title, string Severity, string Status, string Evidence);

    private static readonly List<Gap> Items = new();
    private static string _source = "";

    public static int Run()
    {
        Console.WriteLine("=== 功能缺失探测（文件管理器应有能力） ===");
        Console.WriteLine($"仓库: {T.RepoRoot}");
        Console.WriteLine();

        _source = LoadSource();

        Probe("GAP-01", "文件操作", "同名冲突没有替换/跳过/保留两者选择", "P1", ProbeConflict);
        Probe("GAP-02", "文件操作", "复制/移动同步执行，无进度、取消与任务队列", "P1", ProbeProgress);
        Probe("GAP-03", "文件操作", "删除操作不可撤销（Ctrl+Z 不能恢复删除）", "P2", ProbeUndoDelete);
        Probe("GAP-04", "文件操作", "只有撤销，没有重做（Ctrl+Y）", "P3", ProbeRedo);
        Probe("GAP-05", "回收站", "不能浏览/还原/清空回收站", "P1", ProbeRecycleBin);
        Probe("GAP-06", "导航", "不支持 shell 命名空间（回收站/控制面板/此电脑/网络）", "P2", ProbeShellNamespace);
        Probe("GAP-07", "视图", "视图与排序只按全局记忆，不按文件夹记忆", "P2", ProbePerFolderView);
        Probe("GAP-08", "视图", "没有“显示文件扩展名/受保护的操作系统文件”开关", "P2", ProbeShowOptions);
        Probe("GAP-09", "视图", "列/排序/分组维度不足（缺创建日期、访问日期、标签、评级等）", "P2", ProbeColumns);
        Probe("GAP-10", "搜索", "只有文件名搜索，无类型/日期/大小筛选与搜索历史", "P2", ProbeSearchFilters);
        Probe("GAP-11", "网络", "不能映射/断开网络驱动器或添加网络位置", "P2", ProbeMapDrive);
        Probe("GAP-12", "驱动器", "驱动器右键没有格式化/弹出/BitLocker/优化等维护操作", "P2", ProbeDriveOps);
        Probe("GAP-13", "标签页", "没有复制标签、恢复关闭的标签", "P3", ProbeTabs);
        Probe("GAP-14", "窗口", "没有全屏 F11", "P3", ProbeFullScreen);
        Probe("GAP-15", "预览", "音频/视频只能看缩略图与元信息，不能播放", "P3", ProbeMediaPreview);
        Probe("GAP-16", "云文件", "没有 OneDrive/云文件同步状态与图标叠加", "P2", ProbeCloudStatus);
        Probe("GAP-17", "元数据", "详细信息窗格只读，不能写回标签/评分等元数据", "P3", ProbeMetadataWrite);
        Probe("GAP-18", "快速访问", "快速访问只有固定文件夹，无最近使用/常用文件夹", "P3", ProbeQuickAccess);
        Probe("GAP-19", "地址栏", "路径输入无自动补全、历史下拉与建议", "P3", ProbePathAutocomplete);
        Probe("GAP-20", "列宽", "只有名称列自适应，无双击列头自适应/全部自动调整", "P3", ProbeColumnAutoFit);

        Save();
        int confirmed = Items.Count(i => i.Status == "已确认缺失");
        int review = Items.Count - confirmed;
        Console.WriteLine();
        Console.WriteLine($"已确认缺失 {confirmed} 项；需复核 {review} 项");
        Console.WriteLine($"结果已写入 {Path.Combine(T.ResultsDir, "gap-results.json")}");

        try { if (Directory.Exists(T.TestRoot)) Directory.Delete(T.TestRoot, recursive: true); } catch { }
        return 0;
    }

    // ============================================================ 探测项

    private static string ProbeConflict()
    {
        string src = T.Dir("gap_conflict_src");
        string dest = T.Dir("gap_conflict_dest");
        string file = T.WriteFile(src, "a.txt", "new");
        T.WriteFile(dest, "a.txt", "old");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { file }, dest, cut: false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(File.Exists(Path.Combine(dest, "a (2).txt")), "未按预期自动改名");
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.DoesNotContain(Method("private void PasteInto(string dest)"), "ConfirmWindow.Ask");
        return "同名文件被静默改名为 a (2).txt；粘贴路径无冲突询问，未提供替换/跳过/保留两者";
    }

    private static string ProbeProgress()
    {
        var names = typeof(FileSystemService).GetMethod("Transfer")!
            .GetParameters().Select(p => p.Name ?? "").ToList();
        Assert.False(names.Any(n => n.Contains("progress", StringComparison.OrdinalIgnoreCase)
                                    || n.Contains("callback", StringComparison.OrdinalIgnoreCase)),
            "Transfer 意外暴露了进度回调");

        string paste = Method("private void PasteInto(string dest)");
        Assert.Contains(paste, "FileSystemService.Transfer(paths, dest, cut, state: _state)");
        Assert.DoesNotContain(paste, "CancellationToken");
        return "Transfer 无进度参数；PasteInto 同步调用且未传取消令牌，大文件/大量文件期间 UI 线程被占用，无任务队列/暂停";
    }

    private static string ProbeUndoDelete()
    {
        string delete = Method("private void DeleteSelected()");
        Assert.DoesNotContain(delete, "PushUndo");
        Assert.DoesNotContain(_source, "UndoDelete");
        return "回收站删除与永久删除均未写入撤销栈，Ctrl+Z 不能恢复被删除项";
    }

    private static string ProbeRedo()
    {
        Assert.DoesNotContain(_source, "Redo");
        Assert.DoesNotContain(_source, "Ctrl+Y");
        return "只有 _undo 撤销栈，没有重做栈与 Ctrl+Y";
    }

    private static string ProbeRecycleBin()
    {
        Assert.True(ListThrows("shell:RecycleBinFolder"), "shell:RecycleBinFolder 意外可列目录");
        Assert.DoesNotContain(_source, "SHEmptyRecycleBin");
        Assert.DoesNotContain(_source, "RecycleBinView");
        return "无法进入 shell:RecycleBinFolder；没有回收站浏览、还原、清空入口";
    }

    private static string ProbeShellNamespace()
    {
        Assert.True(ListThrows("shell:ControlPanelFolder"), "控制面板意外可列目录");
        Assert.True(ListThrows("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"), "此电脑命名空间意外可列目录");
        return "导航只接受文件系统路径；回收站、控制面板、此电脑、网络等 shell 命名空间均无法打开";
    }

    private static string ProbePerFolderView()
    {
        var props = typeof(AppState).GetProperties().Select(p => p.Name).ToList();
        Assert.False(props.Any(p => p.Contains("FolderView", StringComparison.OrdinalIgnoreCase)
                                    || p.Contains("PerFolder", StringComparison.OrdinalIgnoreCase)),
            "AppState 意外包含每文件夹视图配置");
        Assert.True(props.Contains("View") && props.Contains("SortKey") && props.Contains("IconTile"));
        return "View/SortKey/IconTile 为全局配置；仅置顶记录按文件夹保存，无按文件夹记忆视图/排序/列宽";
    }

    private static string ProbeShowOptions()
    {
        var props = typeof(AppState).GetProperties().Select(p => p.Name).ToList();
        Assert.True(props.Contains("ShowHidden"));
        Assert.False(props.Any(p => p.Contains("Extension", StringComparison.OrdinalIgnoreCase)
                                    || p.Contains("Protected", StringComparison.OrdinalIgnoreCase)
                                    || p.Contains("SuperHidden", StringComparison.OrdinalIgnoreCase)),
            "AppState 意外包含扩展名/受保护文件开关");
        Assert.DoesNotContain(_source, "ShowExtensions");
        Assert.DoesNotContain(_source, "ShowSuperHidden");
        return "只有“显示隐藏文件”一个开关；隐藏与系统文件被合并处理，无扩展名显示/受保护系统文件独立选项";
    }

    private static string ProbeColumns()
    {
        var sorts = Enum.GetNames<SortKey>();
        Assert.Equal(4, sorts.Length);
        Assert.True(sorts.Contains("Name") && sorts.Contains("Modified")
                    && sorts.Contains("Type") && sorts.Contains("Size"));

        string xaml = Read("MainWindow.xaml");
        Assert.Contains(xaml, "Header=\"名称\"");
        Assert.Contains(xaml, "Header=\"修改日期\"");
        Assert.Contains(xaml, "Header=\"类型\"");
        Assert.Contains(xaml, "Header=\"大小\"");
        Assert.DoesNotContain(xaml, "Header=\"创建日期\"");
        Assert.DoesNotContain(xaml, "Header=\"访问日期\"");
        Assert.DoesNotContain(xaml, "Header=\"标签\"");
        Assert.DoesNotContain(_source, "\"created\"");
        Assert.DoesNotContain(_source, "\"accessed\"");
        return "排序枚举仅 Name/Modified/Type/Size；列仅名称/修改日期/类型/大小（搜索结果另有位置）；分组仅类型/修改日期/大小";
    }

    private static string ProbeSearchFilters()
    {
        var pars = typeof(FileSystemService).GetMethod("Search")!
            .GetParameters().Select(p => p.Name ?? "").ToList();
        Assert.Equal(5, pars.Count);
        Assert.True(pars.Contains("query") && pars.Contains("limit"));
        Assert.False(pars.Any(p => p.Contains("filter", StringComparison.OrdinalIgnoreCase)
                                   || p.Contains("date", StringComparison.OrdinalIgnoreCase)
                                   || p.Contains("size", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(_source, "SearchHistory");
        Assert.DoesNotContain(_source, "SavedSearch");
        return "内部搜索只有 query/budget/limit；无按类型/修改日期/大小筛选，无搜索历史、保存搜索与高级查询语法";
    }

    private static string ProbeMapDrive()
    {
        Assert.DoesNotContain(_source, "WNetAddConnection");
        Assert.DoesNotContain(_source, "WNetCancelConnection");
        Assert.DoesNotContain(_source, "MapNetworkDrive");
        Assert.DoesNotContain(_source, "映射网络驱动器");
        Assert.DoesNotContain(_source, "断开网络驱动器");
        return "只列出已映射盘符并用 net use 建立已有凭据；支持自定义云盘/NAS 条目，但无映射/断开网络驱动器与系统网络位置 UI";
    }

    private static string ProbeDriveOps()
    {
        Assert.DoesNotContain(_source, "格式化");
        Assert.DoesNotContain(_source, "BitLocker");
        Assert.DoesNotContain(_source, "优化驱动器");
        Assert.DoesNotContain(_source, "检查磁盘");
        string menu = Method("private ContextMenu BuildSidebarMenu(string path, bool isFavorite)");
        Assert.Contains(menu, "打开");
        Assert.DoesNotContain(menu, "系统菜单");
        return "驱动器侧栏右键仅打开/新窗口/复制路径/属性；无格式化、弹出、BitLocker、优化、检查磁盘，也无驱动器原生系统菜单";
    }

    private static string ProbeTabs()
    {
        Assert.DoesNotContain(_source, "DuplicateTab");
        Assert.DoesNotContain(_source, "ReopenTab");
        Assert.DoesNotContain(_source, "ClosedTab");
        Assert.DoesNotContain(_source, "复制标签");
        Assert.DoesNotContain(_source, "恢复关闭");
        return "标签仅新建/关闭/切换（中键关闭）；无复制标签、恢复关闭的标签、标签右键菜单";
    }

    private static string ProbeFullScreen()
    {
        Assert.DoesNotContain(_source, "FullScreen");
        Assert.DoesNotContain(_source, "Key.F11");
        return "无 F11 全屏/沉浸模式快捷键";
    }

    private static string ProbeMediaPreview()
    {
        Assert.DoesNotContain(_source, "MediaElement");
        Assert.DoesNotContain(_source, "MediaPlayer");
        return "预览面板对视频/音频只显示系统缩略图与元信息，不能播放，也没有播放控件";
    }

    private static string ProbeCloudStatus()
    {
        Assert.DoesNotContain(_source, "OneDrive");
        Assert.DoesNotContain(_source, "IconOverlay");
        Assert.DoesNotContain(_source, "SHGetIconOverlay");
        Assert.DoesNotContain(_source, "IsCloud");
        return "文件图标来自系统文件类型图标/缩略图，未读取云文件状态，不显示 OneDrive 同步/占位/仅在线等覆盖图标";
    }

    private static string ProbeMetadataWrite()
    {
        Assert.Contains(_source, "RetrievePropertiesAsync");
        Assert.DoesNotContain(_source, "SetPropertiesAsync");
        Assert.DoesNotContain(_source, "SaveProperties");
        return "详细信息窗格只做 RetrievePropertiesAsync 读取；不能写回标签、评分、标题等元数据";
    }

    private static string ProbeQuickAccess()
    {
        var names = FileSystemService.QuickAccess().Select(q => q.Name).ToList();
        Assert.False(names.Any(n => n.Contains("最近") || n.Contains("常用")));
        var props = typeof(AppState).GetProperties().Select(p => p.Name).ToList();
        Assert.False(props.Any(p => p.Contains("Recent", StringComparison.OrdinalIgnoreCase)));
        return "快速访问为固定已知文件夹（主文件夹/桌面/下载/文档/图片/音乐/视频）+ 手动收藏；无最近文件/常用文件夹";
    }

    private static string ProbePathAutocomplete()
    {
        string handler = Method("private void PathBox_KeyDown(object sender, KeyEventArgs e)");
        Assert.Contains(handler, "Key.Enter");
        Assert.Contains(handler, "Key.Escape");
        Assert.DoesNotContain(_source, "AutoComplete");
        Assert.DoesNotContain(_source, "Suggestion");
        Assert.DoesNotContain(_source, "路径历史");
        return "路径输入只处理 Enter/Esc；无自动补全、历史下拉、路径建议";
    }

    private static string ProbeColumnAutoFit()
    {
        Assert.Contains(_source, "UpdateNameColumn");
        Assert.DoesNotContain(_source, "AutoFit");
        Assert.DoesNotContain(_source, "自动适应所有列");
        return "仅名称列随窗口自适应；修改日期/类型/大小需手动拖宽，无双击列头分隔线自动适应内容";
    }

    // ============================================================ 工具

    private static void Probe(string id, string area, string title, string severity, Func<string> body)
    {
        try
        {
            string evidence = body();
            Items.Add(new Gap(id, area, title, severity, "已确认缺失", evidence));
            Console.WriteLine($"[缺失] {id} {title}");
            Console.WriteLine($"       {evidence}");
        }
        catch (Exception ex)
        {
            Items.Add(new Gap(id, area, title, severity, "未复现/需复核", ex.Message));
            Console.WriteLine($"[复核] {id} {title} → {ex.Message}");
        }
    }

    private static string LoadSource()
    {
        string root = Path.Combine(T.RepoRoot, "FileFlow");
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(p =>
            {
                string rel = Path.GetRelativePath(root, p);
                var seg = rel.Split(Path.DirectorySeparatorChar);
                if (seg.Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                                 || s.Equals("obj", StringComparison.OrdinalIgnoreCase)
                                 || s.Equals("release", StringComparison.OrdinalIgnoreCase)))
                    return false;
                return p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                       || p.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);
            });
        return string.Join("\n", files.Select(File.ReadAllText));
    }

    private static string Read(string fileName)
    {
        string root = Path.Combine(T.RepoRoot, "FileFlow");
        var hit = Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories)
            .FirstOrDefault(p => !p.Contains("\\bin\\") && !p.Contains("\\obj\\")
                                 && !p.Contains("\\release\\"));
        Assert.NotNull(hit, "找不到源文件 " + fileName);
        return File.ReadAllText(hit!);
    }

    private static string Method(string signature)
    {
        int i = _source.IndexOf(signature, StringComparison.Ordinal);
        if (i < 0) throw new AssertFailException("未找到方法：" + signature);
        int next = _source.IndexOf("\n    private ", i + signature.Length, StringComparison.Ordinal);
        if (next < 0) next = _source.Length;
        return _source[i..next];
    }

    private static bool ListThrows(string path)
    {
        try
        {
            FileSystemService.List(path, false, CancellationToken.None);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void Save()
    {
        var payload = new
        {
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Machine = Environment.MachineName,
            User = Environment.UserName,
            Os = Environment.OSVersion.VersionString,
            Version = "1.42.0",
            Summary = new
            {
                Total = Items.Count,
                Confirmed = Items.Count(i => i.Status == "已确认缺失"),
                Review = Items.Count(i => i.Status != "已确认缺失"),
            },
            Probes = Items,
        };
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(Path.Combine(T.ResultsDir, "gap-results.json"), json, new UTF8Encoding(false));
    }
}
