using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using FileFlow.Models;
using FileFlow.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;

Console.WriteLine("=== 目录枚举性能（对比 Win32 原生扫描基线） ===");
Console.WriteLine($"{"目录",-40}{"条目",8}{"FileFlow",13}{"原生基线",12}");

string[] targets =
{
    @"C:\Windows\System32",
    @"C:\Windows",
    @"C:\Program Files",
    @"C:\Program Files (x86)",
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
};

// 预热
try { FileSystemService.List(@"C:\Windows", false, CancellationToken.None); } catch { }

foreach (var p in targets)
{
    if (!Directory.Exists(p)) continue;
    try
    {
        FileSystemService.List(p, false, CancellationToken.None); // 预热

        var sw = Stopwatch.StartNew();
        var items = FileSystemService.List(p, false, CancellationToken.None);
        sw.Stop();

        var (rawCount, rawMs) = NativeScan.Scan(p);
        Console.WriteLine($"{p,-40}{items.Count,8}{sw.Elapsed.TotalMilliseconds + " ms",13}{rawMs + " ms",12}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{p,-40}  失败: {ex.Message}");
    }
}

Console.WriteLine();
Console.WriteLine("=== 排序 50000 条 ===");
var fake = Enumerable.Range(0, 50000).Select(i => new FileItem
{
    Name = $"文件{i}.txt",
    FullPath = $@"C:\x\文件{i}.txt",
    IsDir = i % 10 == 0,
    Size = i * 1024L,
    Modified = DateTime.Now.AddMinutes(-i),
    Ext = "txt",
}).ToList();

var swSort = Stopwatch.StartNew();
var arranged = FileSystemService.Arrange(fake, SortKey.Name, false, null);
swSort.Stop();
Console.WriteLine($"按名称排序 50k 条：{swSort.Elapsed.TotalMilliseconds:0.0} ms，结果 {arranged.Count} 条");

Console.WriteLine();
Console.WriteLine("=== 功能自检 ===");
string tmp = Path.Combine(Path.GetTempPath(), "ff_test_" + Guid.NewGuid().ToString("N")[..6]);
Directory.CreateDirectory(tmp);

void Check(string label, bool pass, string extra = "")
    => Console.WriteLine($"[{(pass ? "通过" : "失败")}] {label} {extra}");

try
{
    for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(tmp, $"a{i}.txt"), "x");
    Directory.CreateDirectory(Path.Combine(tmp, "sub"));
    File.WriteAllText(Path.Combine(tmp, "sub", "inner.log"), "y");

    // 1) A<->B 互换
    var (ok1, err1, _) = FileSystemService.RenameMany(new[]
    {
        (Path.Combine(tmp, "a0.txt"), "a1.txt"),
        (Path.Combine(tmp, "a1.txt"), "a0.txt"),
    });
    bool swapFixed = File.Exists(Path.Combine(tmp, "a0.txt")) && File.Exists(Path.Combine(tmp, "a1.txt"));
    Check("互换重命名 a0<->a1", ok1 == 2 && swapFixed, $"(ok={ok1}, errors={err1.Count})");

    // 2) 非法名称
    var (ok2, err2, _) = FileSystemService.RenameMany(new[] { (Path.Combine(tmp, "a2.txt"), "bad:name.txt") });
    Check("拒绝非法名称", ok2 == 0 && err2.Count > 0, $"(ok={ok2})");

    // 3) 重名冲突
    var (ok3, err3, _) = FileSystemService.RenameMany(new[] { (Path.Combine(tmp, "a3.txt"), "a4.txt") });
    Check("拒绝覆盖已有文件", ok3 == 0 && err3.Count > 0, $"(ok={ok3})");

    // 4) 批量加序号
    var pairs = new List<(string, string)>();
    for (int i = 0; i < 5; i++) pairs.Add((Path.Combine(tmp, $"a{i}.txt"), $"文档_{i + 1:00}.txt"));
    var (ok4, err4, _) = FileSystemService.RenameMany(pairs);
    int renamed = Directory.GetFiles(tmp, "文档_*.txt").Length;
    Check("批量加序号", ok4 == 5 && renamed == 5, $"(ok={ok4}, 实际={renamed}, errors={err4.Count})");

    // 5) 唯一名
    string uniq = FileSystemService.UniqueName(tmp, "sub");
    Check("冲突自动改名", uniq == "sub (2)", $"-> \"{uniq}\"");

    // 6) 递归复制
    string dest = Path.Combine(tmp, "copy");
    Directory.CreateDirectory(dest);
    var (ok6, err6, _) = FileSystemService.Transfer(new[] { Path.Combine(tmp, "sub") }, dest, false);
    bool copied = File.Exists(Path.Combine(dest, "sub", "inner.log"));
    Check("递归复制目录", ok6 == 1 && copied, $"(ok={ok6}, errors={err6.Count})");

    // 8) 回收站
    string victim = Path.Combine(tmp, "trash_me.txt");
    File.WriteAllText(victim, "bye");
    string? recycleErr = Native.Recycle(new[] { victim });
    Check("删除进回收站", recycleErr == null && !File.Exists(victim), recycleErr ?? "");

    // 9) 隐藏文件
    string hiddenFile = Path.Combine(tmp, "secret.dat");
    File.WriteAllText(hiddenFile, "h");
    File.SetAttributes(hiddenFile, FileAttributes.Hidden);
    var noHidden = FileSystemService.List(tmp, false, CancellationToken.None);
    var withHidden = FileSystemService.List(tmp, true, CancellationToken.None);
    Check("隐藏文件过滤", noHidden.Count < withHidden.Count, $"({noHidden.Count} / {withHidden.Count})");

    // 10) 文件夹优先
    int dirsFirst = arranged.TakeWhile(i => i.IsDir).Count();
    Check("文件夹排在前面", dirsFirst == arranged.Count(i => i.IsDir), $"({dirsFirst} 个)");

    // 11) 拖放语义（判错会误移动用户文件，必须逐条验）
    //     路径用 Path.DirectorySeparatorChar 拼，避免不同环境下分隔符混用
    string bs = Path.DirectorySeparatorChar.ToString();
    string srcInC = "C:" + bs + "a" + bs + "x.txt";
    string destSameVolume = "C:" + bs + "b";
    string destOtherVolume = "D:" + bs + "b";
    string dirA = "C:" + bs + "a";
    string dirASub = dirA + bs + "sub";

    Check("同盘默认移动到新文件夹",
        DropLogic.Resolve(new[] { srcInC }, destSameVolume, DragDropKeyStates.None) == DragDropEffects.Move);
    Check("跨盘默认复制",
        DropLogic.Resolve(new[] { srcInC }, destOtherVolume, DragDropKeyStates.None) == DragDropEffects.Copy);
    Check("Ctrl 强制复制",
        DropLogic.Resolve(new[] { srcInC }, destSameVolume, DragDropKeyStates.ControlKey) == DragDropEffects.Copy);
    Check("Shift 强制移动（跨盘也是移动）",
        DropLogic.Resolve(new[] { srcInC }, destOtherVolume, DragDropKeyStates.ShiftKey) == DragDropEffects.Move);
    Check("Alt 建快捷方式",
        DropLogic.Resolve(new[] { srcInC }, destSameVolume, DragDropKeyStates.AltKey) == DragDropEffects.Link);
    Check("拒绝拖进自己的子目录",
        DropLogic.Resolve(new[] { dirA }, dirASub, DragDropKeyStates.None) == DragDropEffects.None);
    Check("拒绝拖回原文件夹",
        DropLogic.Resolve(new[] { srcInC }, dirA, DragDropKeyStates.None) == DragDropEffects.None);
    Check("拒绝拖到自身路径",
        DropLogic.Resolve(new[] { dirASub }, dirASub, DragDropKeyStates.None) == DragDropEffects.None);
}
finally
{
    try { Directory.Delete(tmp, true); } catch { }
}

// ---- 插件接口自检 ----
Console.WriteLine();
Console.WriteLine("=== 插件接口自检 ===");

var pluginTmp = Path.Combine(Path.GetTempPath(), "ff_plugin_" + Guid.NewGuid().ToString("N")[..6]);
string execDir = Path.Combine(pluginTmp, "exec-plugin");
string brokenDir = Path.Combine(pluginTmp, "broken-managed");
string offDir = Path.Combine(pluginTmp, "disabled-plugin");
Directory.CreateDirectory(execDir);
Directory.CreateDirectory(brokenDir);
Directory.CreateDirectory(offDir);

string execResult = Path.Combine(pluginTmp, "exec_ok.txt");
string execArgs = "/c echo {folder}> \"" + execResult + "\"";
File.WriteAllText(Path.Combine(execDir, "plugin.json"), $$"""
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
File.WriteAllText(Path.Combine(brokenDir, "plugin.json"), """
{
  "id": "bench.broken",
  "name": "缺少程序集的插件",
  "entry": "Missing.dll",
  "commands": [ { "id": "x", "label": "坏插件命令" } ]
}
""");
File.WriteAllText(Path.Combine(offDir, "plugin.json"), """
{
  "id": "bench.off",
  "name": "被禁用的插件",
  "exec": { "path": "C:\\Windows\\System32\\cmd.exe" },
  "commands": [ { "id": "y", "label": "禁用命令" } ]
}
""");

var pluginState = new AppState { DisabledPlugins = new List<string> { "bench.off" } };
PluginService.Root = pluginTmp;
PluginService.Host = new BenchHost();
PluginService.Reload(pluginState);

Check("发现 3 个插件", PluginService.Plugins.Count == 3, $"(实际 {PluginService.Plugins.Count})");

var execEntry = PluginService.Plugins.FirstOrDefault(p => p.Manifest.Id == "bench.exec");
Check("识别外部程序型插件", execEntry?.IsExternal == true && execEntry.Error == null,
    $"(id={execEntry?.Manifest.Id ?? "null"}, external={execEntry?.IsExternal}, err={execEntry?.Error ?? "-"})");

var brokenEntry = PluginService.Plugins.FirstOrDefault(p => p.Manifest.Id == "bench.broken");
Check("缺失程序集时报错而不是崩溃", brokenEntry?.Error != null, brokenEntry?.Error ?? "");

var offEntry = PluginService.Plugins.FirstOrDefault(p => p.Manifest.Id == "bench.off");
Check("禁用插件被标记为停用", offEntry is { Enabled: false }, "(Enabled=false)");

var txtItem = new FileFlow.Plugin.PluginItem
{
    Name = "a.txt", FullPath = Path.Combine(pluginTmp, "a.txt"), Extension = ".txt",
};
var pngItem = new FileFlow.Plugin.PluginItem
{
    Name = "b.png", FullPath = Path.Combine(pluginTmp, "b.png"), Extension = ".png",
};

bool inSelection = PluginService.Commands("selection", new[] { txtItem })
    .Any(c => c.Command.Id == "run");
bool notBackground = !PluginService.Commands("background", new[] { txtItem })
    .Any(c => c.Command.Id == "run");
bool extFiltered = !PluginService.Commands("selection", new[] { pngItem })
    .Any(c => c.Command.Id == "run");
Check("按右键位置过滤命令", inSelection && notBackground);
Check("按扩展名过滤命令", extFiltered);

if (execEntry != null)
{
    PluginService.Execute(execEntry, execEntry.Manifest.Commands[0], PluginService.Host!);
    for (int i = 0; i < 40 && !File.Exists(execResult); i++) Thread.Sleep(100);
    string text = File.Exists(execResult) ? File.ReadAllText(execResult).Trim() : "";
    Check("外部程序插件被成功调用", text.Length > 0, text.Length > 0 ? $"(写入 \"{text}\")" : "(无输出)");
}

try { Directory.Delete(pluginTmp, true); } catch { }

Console.WriteLine();
Console.WriteLine("完成。");

/// <summary>自检用的最小宿主实现。</summary>
internal sealed class BenchHost : FileFlow.Plugin.IPluginHost
{
    public string CurrentFolder => Path.GetTempPath();
    public IReadOnlyList<FileFlow.Plugin.PluginItem> SelectedItems { get; } = Array.Empty<FileFlow.Plugin.PluginItem>();
    public void Toast(string message) { }
    public void Refresh() { }
    public string? PickFolder(string title, string? startPath = null) => null;
    public bool Confirm(string message, string? title = null) => true;
}

internal static class NativeScan
{
    private static readonly IntPtr Invalid = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        public long ftCreationTime0, ftCreationTime1;
        public long ftLastAccessTime0, ftLastAccessTime1;
        public long ftLastWriteTime0, ftLastWriteTime1;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, ref WIN32_FIND_DATA lpFindFileData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileW(IntPtr hFindFile, ref WIN32_FIND_DATA lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);

    public static (int count, int ms) Scan(string dir)
    {
        var sw = Stopwatch.StartNew();
        int count = 0;
        var data = new WIN32_FIND_DATA();
        IntPtr h = FindFirstFileW(Path.Combine(dir, "*"), ref data);
        if (h != Invalid)
        {
            do
            {
                if (data.cFileName is not ("." or "..")) count++;
            } while (FindNextFileW(h, ref data));
            FindClose(h);
        }
        sw.Stop();
        return (count, (int)sw.Elapsed.TotalMilliseconds);
    }
}
