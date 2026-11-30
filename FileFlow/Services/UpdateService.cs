using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace FileFlow.Services;

public sealed record UpdateInfo(
    string Version,
    string Notes,
    string DownloadUrl,
    string Sha256,
    string FileName);

/// <summary>
/// 程序内更新检查：读取 GitHub Releases 的 latest.json，比较版本；
/// 下载安装包时强制校验 SHA256，校验通过后才启动安装程序。
/// </summary>
public static class UpdateService
{
    private const string ManifestName = "latest.json";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v ?? new Version(0, 0);
        }
    }

    public static string CurrentVersionText
    {
        get
        {
            var v = CurrentVersion;
            return v.Revision > 0
                ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
                : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>
    /// 检查更新。source 支持 "owner/repo" 或 latest.json 的完整 URL。
    /// 返回 null 表示已是最新版本。
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(string source, CancellationToken ct = default)
    {
        string manifestUrl = NormalizeManifestUrl(source);
        if (manifestUrl.Length == 0)
            throw new InvalidOperationException("请填写 GitHub 仓库（owner/repo）或 latest.json 的完整地址");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FileFlow/" + CurrentVersionText);

        string json = await http.GetStringAsync(manifestUrl, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string versionText = root.TryGetProperty("version", out var vEl)
            ? (vEl.GetString() ?? "").Trim().TrimStart('v', 'V') : "";
        if (!TryParseVersion(versionText, out var latest))
            throw new InvalidDataException("latest.json 的 version 无效");

        if (!TryParseVersion(CurrentVersionText, out var current))
            current = new Version(0, 0);
        if (latest <= current)
            return null;

        string notes = root.TryGetProperty("notes", out var nEl)
            ? (nEl.GetString() ?? "").Trim() : "";
        string file = root.TryGetProperty("file", out var fEl)
            ? (fEl.GetString() ?? "").Trim() : "";
        string explicitUrl = root.TryGetProperty("url", out var uEl)
            ? (uEl.GetString() ?? "").Trim() : "";
        string sha = root.TryGetProperty("sha256", out var sEl)
            ? (sEl.GetString() ?? "").Trim() : "";

        string downloadUrl = ResolveDownloadUrl(source, manifestUrl, file, explicitUrl);
        if (downloadUrl.Length == 0)
            throw new InvalidDataException("latest.json 缺少 url 或 file");

        return new UpdateInfo(versionText, notes, downloadUrl, sha, file);
    }

    /// <summary>下载安装包并校验 SHA256；通过后打开普通安装程序。调用方负责退出程序。</summary>
    public static async Task DownloadAndRunAsync(UpdateInfo info, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string dest = await DownloadAsync(info, progress, ct);
        Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true });
    }

    /// <summary>下载校验后静默安装；安装完成由安装包重新启动程序。</summary>
    public static async Task DownloadAndInstallSilentlyAsync(UpdateInfo info,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string dest = await DownloadAsync(info, progress, ct);
        string log = Path.Combine(Path.GetTempPath(), "FileFlow-Update", "install.log");
        Process.Start(new ProcessStartInfo(dest)
        {
            UseShellExecute = true,
            Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=\"{log}\"",
        });
    }

    private static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress,
        CancellationToken ct)
    {
        string expected = NormalizeHash(info.Sha256);
        if (expected.Length != 64)
            throw new InvalidOperationException("latest.json 缺少有效的 sha256，已拒绝自动下载");

        string fileName = Path.GetFileName(info.FileName);
        if (fileName.Length == 0)
            fileName = "千奈资源管理喵-Setup.exe";
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包不是 exe 安装程序");

        string dir = Path.Combine(Path.GetTempPath(), "FileFlow-Update");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, fileName);
        string part = dest + ".part";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FileFlow/" + CurrentVersionText);
        using var resp = await http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long total = resp.Content.Headers.ContentLength ?? -1;
        long read = 0;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var src = await resp.Content.ReadAsStreamAsync(ct))
        using (var dst = File.Create(part))
        {
            byte[] buffer = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                hasher.AppendData(buffer, 0, n);
                read += n;
                if (total > 0)
                    progress?.Report((double)read / total);
            }
            string hash = Convert.ToHexString(hasher.GetHashAndReset());
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                dst.Close();
                try { File.Delete(part); } catch { }
                throw new InvalidDataException("安装包 SHA256 校验失败，已删除下载文件");
            }
        }

        if (File.Exists(dest)) File.Delete(dest);
        File.Move(part, dest);
        progress?.Report(1);
        return dest;
    }

    private static string NormalizeManifestUrl(string source)
    {
        string s = (source ?? "").Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return s;
        if (IsRepo(s))
            return $"https://github.com/{s}/releases/latest/download/{ManifestName}";
        return "";
    }

    private static string ResolveDownloadUrl(string source, string manifestUrl, string file, string explicitUrl)
    {
        if (explicitUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || explicitUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return explicitUrl;

        string s = (source ?? "").Trim();
        if (file.Length > 0 && IsRepo(s))
            return $"https://github.com/{s}/releases/latest/download/{Uri.EscapeDataString(file)}";

        if (file.Length > 0 && explicitUrl.Length == 0)
        {
            try { return new Uri(new Uri(manifestUrl), file).ToString(); }
            catch { }
        }
        return explicitUrl;
    }

    private static bool IsRepo(string s)
    {
        if (s.Length == 0 || s.Contains(' ')) return false;
        int slash = s.IndexOf('/');
        return slash > 0 && slash == s.LastIndexOf('/') && slash < s.Length - 1;
    }

    private static bool TryParseVersion(string text, out Version version)
    {
        string s = (text ?? "").Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return Version.TryParse(s, out version!);
    }

    private static string NormalizeHash(string hash) =>
        (hash ?? "").Trim().Replace(" ", "").Replace(":", "");
}
