using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 内置 AList sidecar：下载 / 导入 alist.exe，拉起 server 子进程并管理生命周期，
/// 自动生成管理员密码（DPAPI 落盘），并维护侧栏的「内置 AList」WebDAV 条目。
/// 应用退出时随主进程一并结束。
/// </summary>
public static class AListService
{
    public const string BuiltinLocId = "builtin-alist";
    public const int DefaultPort = 5244;
    public const string DownloadUrl =
        "https://github.com/alist-org/alist/releases/latest/download/alist-windows-amd64.zip";

    /// <summary>默认镜像源（国内常用 GitHub 加速）。用户可在设置里修改 / 清空。</summary>
    public const string DefaultMirrors =
        "https://ghfast.top/\nhttps://gh-proxy.com/\nhttps://ghproxy.net/";

    private static readonly string BaseDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileFlow", "alist");

    private static string ExePath => Path.Combine(BaseDir, "alist.exe");
    private static string DataDir => Path.Combine(BaseDir, "data");
    private static string PwdFile => Path.Combine(BaseDir, "adminpwd.enc");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly HttpClient DownloadHttp = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static Process? _proc;

    public static int Port { get; private set; } = DefaultPort;
    public static bool IsInstalled => File.Exists(ExePath);
    public static bool IsManagedRunning => _proc is { HasExited: false };
    public static string ExeDir => BaseDir;

    // ============================================================ 安装

    /// <summary>
    /// 按镜像源列表依次尝试下载最新版并解出 alist.exe。
    /// mirrors 每行一条：含 {url} 占位符则替换，否则按前缀拼接；GitHub 直连永远作为最后兜底。
    /// 返回 null = 成功，否则错误描述（附最后一个源的失败原因）。
    /// </summary>
    public static string? DownloadLatest(IEnumerable<string> mirrors)
    {
        var candidates = BuildCandidates(mirrors);
        string lastErr = "未知错误";

        foreach (var url in candidates)
        {
            string zip = Path.Combine(Path.GetTempPath(), "alist-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                Directory.CreateDirectory(BaseDir);

                using (var resp = DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).Result)
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastErr = $"[{HostOf(url)}] HTTP {(int)resp.StatusCode}";
                        continue;
                    }

                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    using var fs = File.Create(zip);
                    resp.Content.CopyToAsync(fs, cts.Token).Wait(cts.Token);
                }

                // 校验确实是有效 zip 且包含 alist.exe（防镜像返回错误页）
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        e.FullName.Equals("alist.exe", StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException("压缩包里没有找到 alist.exe");
                    entry.ExtractToFile(ExePath, overwrite: true);
                }
                File.Delete(zip);
                return null;
            }
            catch (Exception ex)
            {
                lastErr = $"[{HostOf(url)}] {ex.Message}";
                try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            }
        }

        return "所有下载源均失败，最后原因 → " + lastErr
            + "。可稍后重试，或手动下载后点「导入 alist.exe」。";
    }

    /// <summary>镜像行 → 候选 URL（镜像优先，直连兜底）。</summary>
    public static List<string> BuildCandidates(IEnumerable<string> mirrors)
    {
        var candidates = new List<string>();
        foreach (var m in mirrors)
        {
            string t = m.Trim();
            if (t.Length == 0) continue;
            candidates.Add(t.Contains("{url}", StringComparison.OrdinalIgnoreCase)
                ? t.Replace("{url}", DownloadUrl)
                : t.TrimEnd('/') + "/" + DownloadUrl);
        }
        candidates.Add(DownloadUrl);   // 直连兜底
        return candidates;
    }

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    /// <summary>用户手动下载了 alist.exe，复制到托管目录。</summary>
    public static void ImportExe(string src)
    {
        Directory.CreateDirectory(BaseDir);
        File.Copy(src, ExePath, overwrite: true);
    }

    // ============================================================ 启动 / 停止

    /// <summary>
    /// 启动内置 AList。返回 (错误描述 or null, 管理员密码)。
    /// 若 5244 端口已有 AList 在跑（例如用户自己启动的），直接复用。
    /// </summary>
    public static async Task<(string? Err, string Password)> StartAsync()
    {
        if (!IsInstalled) return ("alist.exe 未安装", "");

        // 已有实例在 5244 端口响应 → 复用
        if (await PingAsync(DefaultPort))
        {
            Port = DefaultPort;
            return (null, GetStoredPassword());
        }

        string password = GetStoredPassword();
        bool firstRun = !File.Exists(PwdFile) || password.Length == 0;
        if (firstRun)
        {
            password = NewPassword();
        }

        _proc = Process.Start(new ProcessStartInfo(ExePath, $"server --data \"{DataDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = BaseDir,
        });
        if (_proc == null) return ("无法启动 alist 进程", password);

        // 等服务就绪（最多 15 秒）
        bool up = false;
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(500);
            if (_proc.HasExited) break;
            if (await PingAsync(DefaultPort)) { up = true; break; }
        }

        if (!up)
        {
            string detail = _proc.HasExited ? $"进程已退出（code {_proc.ExitCode}）" : "服务未响应";
            StopManaged();
            return ($"启动失败：{detail}（可能 5244 端口被占用，或缺 Visual C++ 运行库）", password);
        }

        // 首次运行：设置管理员密码
        if (firstRun)
        {
            string output = RunAList($"admin set {password}");
            if (!output.Contains("successfully", StringComparison.OrdinalIgnoreCase)
                && !output.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                // 不阻断：密码设置失败时提示用户去管理页看日志
            }
            StorePassword(password);
        }

        return (null, password);
    }

    /// <summary>重新生成管理员密码（需已启动）。</summary>
    public static string? ResetPassword(out string newPassword)
    {
        newPassword = NewPassword();
        if (IsManagedRunning || PingAsync(Port).Result)
        {
            string output = RunAList($"admin set {newPassword}");
            if (output.Contains("failed", StringComparison.OrdinalIgnoreCase))
                return "设置失败：" + FirstLine(output);
        }
        StorePassword(newPassword);
        return null;
    }

    public static string GetStoredPassword() => NetConnectionService.Decrypt(
        File.Exists(PwdFile) ? File.ReadAllText(PwdFile) : "");

    private static void StorePassword(string pwd)
    {
        Directory.CreateDirectory(BaseDir);
        File.WriteAllText(PwdFile, NetConnectionService.Encrypt(pwd));
    }

    private static string NewPassword()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(6))
            .Replace('+', 'a').Replace('/', 'b');   // 8 位易读密码

    /// <summary>停止本应用托管的 alist 进程（不影响外部启动的实例）。</summary>
    public static void StopManaged()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true); } catch { }
        _proc = null;
    }

    // ============================================================ 管理页 / 内置条目

    public static string AdminUrl => $"http://127.0.0.1:{Port}/@manage";

    /// <summary>把内置 AList 写成侧栏 WebDAV 条目（Id 固定，重复调用会更新）。</summary>
    public static void EnsureBuiltinLocation(List<FavoriteEntry> locations, string password)
    {
        var loc = locations.FirstOrDefault(f => f.Id == BuiltinLocId);
        if (loc == null)
        {
            loc = new FavoriteEntry { Id = BuiltinLocId, Name = "内置 AList" };
            locations.Add(loc);
        }
        loc.Path = $"http://127.0.0.1:{Port}/dav";
        loc.User = "admin";
        loc.EncryptedPassword = NetConnectionService.Encrypt(password);
    }

    // ============================================================ 内部

    private static async Task<bool> PingAsync(int port)
    {
        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{port}/ping");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string RunAList(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(ExePath, $"{args} --data \"{DataDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "无法启动 alist";
            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(15000);
            return output.Trim();
        }
        catch (Exception ex)
        {
            return "failed: " + ex.Message;
        }
    }

    private static string FirstLine(string s) => s.Split('\n')[0].Trim();
}
