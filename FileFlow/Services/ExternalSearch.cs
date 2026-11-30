using System.Diagnostics;
using System.IO;
using System.Text;
using FileFlow.Models;
using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>
/// 外部搜索工具（Everything 的 es.exe、或任何“每行输出一个完整路径”的命令行工具）。
/// 由用户指定路径与参数模板，FileFlow 负责调用、解析、清理并展示结果。
/// </summary>
public static class ExternalSearch
{
    public static bool IsConfigured(string? path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    /// <summary>工具栏上显示的名字：es.exe 显示 Everything，其它显示文件名（过长截断，避免挤压工具栏）。</summary>
    public static string ToolDisplayName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "工具";
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.Equals("es", StringComparison.OrdinalIgnoreCase)) name = "Everything";
        return name.Length > 12 ? name[..12] + "…" : name;
    }

    /// <summary>检测到的外部搜索工具（路径 + 推荐参数模板）。</summary>
    public sealed record SearchToolInfo(string Path, string Name, string Args);

    /// <summary>自动查找已知搜索工具（Everything es.exe、fd、ripgrep），按优先级返回第一个。</summary>
    public static SearchToolInfo? DetectTool()
    {
        // (exe 文件名, 显示名, 推荐参数模板)
        var known = new (string Exe, string Name, string Args)[]
        {
            ("es.exe", "Everything", "-n {limit} -utf8 {query}"),
            ("fd.exe", "fd", "--absolute-path --hidden --color never {query}"),
            ("rg.exe", "ripgrep", "--files --hidden --color never -g *{rawquery}*"),
        };

        var dirs = new List<string>();
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                 })
        {
            if (!string.IsNullOrEmpty(root))
            {
                dirs.Add(Path.Combine(root, "Everything"));
                dirs.Add(root);
            }
        }

        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var sub in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\Everything.exe",
                     })
            {
                try
                {
                    using var key = hive.OpenSubKey(sub);
                    if (key?.GetValue(null) is string exe && exe.Length > 0)
                        dirs.Add(Path.GetDirectoryName(exe) ?? "");
                }
                catch { }
            }
        }

        try
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries))
                dirs.Add(dir.Trim('"'));
        }
        catch { }

        foreach (var (exe, name, args) in known)
        {
            string? hit = dirs.Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);
            if (hit != null) return new SearchToolInfo(hit, name, args);
        }
        return null;
    }

    /// <summary>兼容旧调用：只找 Everything。</summary>
    public static string? DetectEverything() => DetectTool() is { } t && t.Name == "Everything" ? t.Path : null;

    /// <summary>执行一次搜索。失败抛出带可读信息的异常，由调用方显示。</summary>
    public static List<FileItem> Query(string exe, string argsTemplate, string query,
        string folder, int limit, int timeoutMs, CancellationToken ct)
    {
        if (!IsConfigured(exe)) throw new InvalidOperationException("未配置外部搜索工具");
        ct.ThrowIfCancellationRequested();

        string args = BuildArgs(argsTemplate, query, folder, limit);
        var psi = new ProcessStartInfo(exe)
        {
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动搜索工具");

        var lines = new List<string>(64);
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (lines) lines.Add(e.Data);
        };
        proc.BeginOutputReadLine();
        string stderr = "";
        var errTask = proc.StandardError.ReadToEndAsync();

        void KillProcess()
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }

        // 等待期间取消会立即结束工具及其子进程，而不是等到超时或自然退出。
        using var cancelRegistration = ct.Register(KillProcess);
        if (!proc.WaitForExit(timeoutMs))
        {
            KillProcess();
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"搜索工具超过 {(timeoutMs / 1000.0):0.#} 秒未返回");
        }
        proc.WaitForExit();      // 确保异步输出全部刷新
        ct.ThrowIfCancellationRequested();
        try { stderr = errTask.GetAwaiter().GetResult().Trim(); } catch { }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                $"搜索工具退出码 {proc.ExitCode}" + (stderr.Length > 0 ? "：" + FirstLine(stderr) : ""));

        var results = new List<FileItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        List<string> snapshot;
        lock (lines) snapshot = lines.ToList();

        foreach (string raw in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            if (results.Count >= limit) break;

            string path = raw.Trim().Trim('"');
            if (path.Length == 0 || !Path.IsPathFullyQualified(path)) continue;
            if (!seen.Add(path)) continue;

            bool isDir;
            try { isDir = (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
            catch { continue; }

            long size = 0;
            DateTime modified = DateTime.MinValue;
            try
            {
                if (isDir) modified = Directory.GetLastWriteTime(path);
                else
                {
                    var fi = new FileInfo(path);
                    size = fi.Length;
                    modified = fi.LastWriteTime;
                }
            }
            catch { }

            results.Add(new FileItem
            {
                Name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path,
                FullPath = path,
                IsDir = isDir,
                Size = size,
                Modified = modified,
                Ext = isDir ? "" : Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
            });
        }

        return results;
    }

    /// <summary>把模板里的 {query} / {rawquery} / {folder} / {limit} 替换成实际值；无 query 占位时自动追加。</summary>
    public static string BuildArgs(string template, string query, string folder, int limit)
    {
        string args = string.IsNullOrWhiteSpace(template) ? "{query}" : template;
        bool hasQuery = args.Contains("{query}", StringComparison.OrdinalIgnoreCase)
                     || args.Contains("{rawquery}", StringComparison.OrdinalIgnoreCase);

        args = args
            .Replace("{rawquery}", query.Replace("\"", ""), StringComparison.OrdinalIgnoreCase)
            .Replace("{query}", Quote(query), StringComparison.OrdinalIgnoreCase)
            .Replace("{folder}", Quote(folder), StringComparison.OrdinalIgnoreCase)
            .Replace("{limit}", limit.ToString(), StringComparison.OrdinalIgnoreCase);

        if (!hasQuery && query.Length > 0) args = args.TrimEnd() + " " + Quote(query);
        return args;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string FirstLine(string s)
    {
        int i = s.IndexOfAny(new[] { '\r', '\n' });
        return i < 0 ? s : s[..i];
    }
}
