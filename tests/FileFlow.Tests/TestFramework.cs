using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace FileFlow.Tests;

internal enum TestStatus { Pass, Fail, Warn, Skip }

internal sealed record TestResult(
    string Id, string Category, string Name, TestStatus Status, string Detail, long Ms);

internal sealed class AssertFailException(string message) : Exception(message);
internal sealed class SkipException(string message) : Exception(message);
internal sealed class WarnException(string message) : Exception(message);

internal static class Assert
{
    public static void True(bool condition, string message = "条件不成立")
    {
        if (!condition) throw new AssertFailException(message);
    }

    public static void False(bool condition, string message = "条件应为 false")
    {
        if (condition) throw new AssertFailException(message);
    }

    public static void Equal<T>(T expected, T actual, string? note = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertFailException($"期望={expected}，实际={actual}" + (note == null ? "" : $"（{note}）"));
    }

    public static void NotNull(object? value, string message = "期望非 null")
    {
        if (value is null) throw new AssertFailException(message);
    }

    public static void Contains(string text, string part, string? note = null)
    {
        if (!text.Contains(part, StringComparison.OrdinalIgnoreCase))
            throw new AssertFailException($"未包含「{part}」" + (note == null ? "" : $"（{note}）"));
    }

    public static void DoesNotContain(string text, string part, string? note = null)
    {
        if (text.Contains(part, StringComparison.OrdinalIgnoreCase))
            throw new AssertFailException($"不应包含「{part}」" + (note == null ? "" : $"（{note}）"));
    }

    public static void Throws<T>(Action action, string? note = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new AssertFailException(
                $"抛出了 {ex.GetType().Name} 而不是 {typeof(T).Name}：{ex.Message}");
        }

        throw new AssertFailException($"未抛出 {typeof(T).Name}" + (note == null ? "" : $"（{note}）"));
    }

    public static void Skip(string reason) => throw new SkipException(reason);
    public static void Warn(string reason) => throw new WarnException(reason);
}

internal static class T
{
    public static readonly string RepoRoot = FindRepoRoot();
    public static readonly string TestRoot = Path.Combine(
        Path.GetTempPath(), "FileFlowTests",
        DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Environment.ProcessId);
    public static readonly string ResultsDir = Path.Combine(RepoRoot, "tests", "results");
    public static readonly string ShotDir = Path.Combine(ResultsDir, "screenshots");

    public static string ReleaseDir => Path.Combine(RepoRoot, "release");
    public static string ReleaseExe => Path.Combine(ReleaseDir, "FileFlow.exe");
    public static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow", "state.json");

    public static readonly List<TestResult> Results = new();

    static T()
    {
        Directory.CreateDirectory(TestRoot);
        Directory.CreateDirectory(ResultsDir);
        Directory.CreateDirectory(ShotDir);
    }

    public static string Dir(string prefix)
    {
        string p = Path.Combine(TestRoot, prefix + "_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(p);
        return p;
    }

    public static string WriteFile(string dir, string name, string content,
        Encoding? encoding = null)
    {
        string p = Path.Combine(dir, name);
        File.WriteAllText(p, content, encoding ?? new UTF8Encoding(false));
        return p;
    }

    public static void Run(string id, string category, string name, Action body)
    {
        var sw = Stopwatch.StartNew();
        TestStatus status;
        string detail;
        try
        {
            body();
            status = TestStatus.Pass;
            detail = "";
        }
        catch (SkipException ex)
        {
            status = TestStatus.Skip;
            detail = ex.Message;
        }
        catch (WarnException ex)
        {
            status = TestStatus.Warn;
            detail = ex.Message;
        }
        catch (AssertFailException ex)
        {
            status = TestStatus.Fail;
            detail = ex.Message;
        }
        catch (Exception ex)
        {
            status = TestStatus.Fail;
            detail = ex.GetType().Name + "：" + ex.Message;
        }
        sw.Stop();

        var result = new TestResult(id, category, name, status, detail, sw.ElapsedMilliseconds);
        Results.Add(result);

        string tag = status switch
        {
            TestStatus.Pass => "PASS",
            TestStatus.Fail => "FAIL",
            TestStatus.Warn => "WARN",
            _ => "SKIP",
        };
        Console.WriteLine($"[{tag}] {id,-10} {name} ({sw.ElapsedMilliseconds} ms)" +
                          (detail.Length > 0 ? $"  → {detail}" : ""));
    }

    public static void SaveResults()
    {
        var payload = new
        {
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Machine = Environment.MachineName,
            User = Environment.UserName,
            Os = Environment.OSVersion.VersionString,
            Dotnet = Environment.Version.ToString(),
            Release = ReleaseExe,
            Results = Results.Select(r => new
            {
                r.Id, r.Category, r.Name,
                Status = r.Status.ToString(),
                r.Detail, r.Ms,
            }),
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() },
        });
        string path = Path.Combine(ResultsDir, "functional-results.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        Console.WriteLine($"结果已写入 {path}");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FileFlow", "FileFlow.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录（FileFlow/FileFlow.csproj）");
    }
}

/// <summary>文件内容备份，测试写入真实配置目录时用于恢复现场。</summary>
internal sealed class FileBackup : IDisposable
{
    private readonly string _path;
    private readonly bool _existed;
    private readonly byte[]? _bytes;
    private readonly FileAttributes _attrs;
    private bool _restored;

    private FileBackup(string path)
    {
        _path = path;
        _existed = File.Exists(path);
        if (_existed)
        {
            _attrs = File.GetAttributes(path);
            _bytes = File.ReadAllBytes(path);
        }
    }

    public static FileBackup Take(string path) => new(path);

    public void Dispose() => Restore();

    public void Restore()
    {
        if (_restored) return;
        _restored = true;
        try
        {
            if (_existed)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(_path, _bytes!);
                try { File.SetAttributes(_path, _attrs); } catch { }
            }
            else
            {
                if (File.Exists(_path))
                {
                    try { File.SetAttributes(_path, FileAttributes.Normal); } catch { }
                    File.Delete(_path);
                }
            }

            string tmp = _path + ".tmp";
            if (File.Exists(tmp))
            {
                try { File.SetAttributes(tmp, FileAttributes.Normal); } catch { }
                try { File.Delete(tmp); } catch { }
            }
        }
        catch
        {
            // 恢复现场失败不掩盖测试结果
        }
    }
}

/// <summary>注册表键快照，用于验证右键菜单注册后恢复原状。</summary>
internal sealed class RegSnapshot : IDisposable
{
    private sealed class Node
    {
        public bool Existed;
        public Dictionary<string, (object? Data, RegistryValueKind Kind)> Values = new();
        public Dictionary<string, Node> Subs = new();
    }

    private readonly Dictionary<string, Node> _roots = new();
    private bool _restored;

    public static RegSnapshot Capture(params string[] paths)
    {
        var snap = new RegSnapshot();
        foreach (string p in paths) snap._roots[p] = CaptureNode(p);
        return snap;
    }

    private static Node CaptureNode(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        if (key == null) return new Node { Existed = false };

        var node = new Node { Existed = true };
        foreach (string name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            node.Values[name] = (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), kind);
        }
        foreach (string sub in key.GetSubKeyNames())
            node.Subs[sub] = CaptureNode(path + "\\" + sub);
        return node;
    }

    public void Restore()
    {
        if (_restored) return;
        _restored = true;
        foreach (var (path, node) in _roots)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); } catch { }
            if (node.Existed) RestoreNode(path, node);
        }
    }

    private static void RestoreNode(string path, Node node)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path, true);
        foreach (var (name, (data, kind)) in node.Values)
        {
            if (kind == RegistryValueKind.Unknown || data == null) continue;
            key.SetValue(name, data, kind);
        }
        foreach (var (sub, child) in node.Subs)
            RestoreNode(path + "\\" + sub, child);
    }

    public void Dispose() => Restore();
}

/// <summary>目录快照，用于验证程序不会写入安装目录。</summary>
internal sealed class DirSnapshot
{
    private readonly Dictionary<string, (long Length, long Ticks)> _files = new();
    private readonly HashSet<string> _dirs = new();

    public static DirSnapshot Capture(string root)
    {
        var snap = new DirSnapshot();
        foreach (string d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            snap._dirs.Add(Path.GetRelativePath(root, d));
        foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(f);
            snap._files[Path.GetRelativePath(root, f)] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
        }
        return snap;
    }

    public string? Diff(DirSnapshot after)
    {
        var added = after._files.Keys.Except(_files.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var removed = _files.Keys.Except(after._files.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = new List<string>();
        foreach (var (path, info) in _files)
            if (after._files.TryGetValue(path, out var now) && now != info)
                changed.Add(path);
        var dirsAdded = after._dirs.Except(_dirs, StringComparer.OrdinalIgnoreCase).ToList();

        if (added.Count == 0 && removed.Count == 0 && changed.Count == 0 && dirsAdded.Count == 0)
            return null;

        var sb = new StringBuilder();
        if (added.Count > 0) sb.Append("新增文件: ").Append(string.Join(", ", added.Take(5))).Append("; ");
        if (removed.Count > 0) sb.Append("缺失文件: ").Append(string.Join(", ", removed.Take(5))).Append("; ");
        if (changed.Count > 0) sb.Append("被修改: ").Append(string.Join(", ", changed.Take(5))).Append("; ");
        if (dirsAdded.Count > 0) sb.Append("新增目录: ").Append(string.Join(", ", dirsAdded.Take(5))).Append("; ");
        return sb.ToString();
    }
}

internal sealed class UiSession : IDisposable
{
    public required Process Process { get; init; }
    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public long StartupMs { get; init; }
    public bool Closed { get; private set; }

    public string? Close()
    {
        if (Closed) return null;
        Closed = true;
        if (Process.HasExited) return null;

        try { Process.CloseMainWindow(); } catch { }
        if (!Process.WaitForExit(15000))
        {
            try { Process.Kill(entireProcessTree: true); } catch { }
            Process.WaitForExit(5000);
            return "主窗口 15 秒内未关闭，已强制结束进程";
        }
        return null;
    }

    public void Dispose() => Close();
}

internal static class AppRunner
{
    public static readonly List<Process> Started = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    public static UiSession Launch(string exe, string folder,
        Action<ProcessStartInfo>? configure = null, int timeoutMs = 25000)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        psi.Environment["FF_VAULT_ROOT"] = Path.Combine(T.TestRoot, "VaultRoot");
        psi.ArgumentList.Add(folder);
        configure?.Invoke(psi);

        var proc = Process.Start(psi) ?? throw new AssertFailException("无法启动进程");
        Started.Add(proc);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            proc.Refresh();
            if (proc.HasExited)
                throw new AssertFailException($"进程提前退出，退出码 {proc.ExitCode}");
            if (proc.MainWindowHandle != IntPtr.Zero) break;
            Thread.Sleep(100);
        }

        if (proc.MainWindowHandle == IntPtr.Zero)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new AssertFailException($"{timeoutMs} ms 内未找到主窗口");
        }

        long startup = sw.ElapsedMilliseconds;
        Thread.Sleep(800);
        proc.Refresh();

        var rect = new RECT();
        GetWindowRect(proc.MainWindowHandle, out rect);
        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;

        return new UiSession
        {
            Process = proc,
            Hwnd = proc.MainWindowHandle,
            Title = proc.MainWindowTitle,
            Width = w,
            Height = h,
            StartupMs = startup,
        };
    }

    public static string Capture(UiSession session, string outPath)
    {
        int w = Math.Max(1, session.Width);
        int h = Math.Max(1, session.Height);
        using var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(255, 32, 34, 40));
        IntPtr hdc = g.GetHdc();
        bool ok = PrintWindow(session.Hwnd, hdc, 2);
        g.ReleaseHdc(hdc);
        bmp.Save(outPath, ImageFormat.Png);
        return ok ? outPath : "PrintWindow 返回 false（截图可能为空）";
    }

    public static void KillAllStarted()
    {
        foreach (var p in Started)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
