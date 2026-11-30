using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Xml.Linq;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 通用 WebDAV 客户端：覆盖 AList（桥接百度/阿里/夸克等几十种网盘）、
/// 坚果云、Nextcloud、群晖 WebDAV 等所有支持 WebDAV 协议的服务。
/// 应用内用虚拟路径 wdv://{条目Id}/{远端子路径} 表示，物理 HTTP 交互都在本类完成。
/// </summary>
public static class WebDavService
{
    public const string Scheme = "wdv://";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            // AList 等自建服务常见自签名证书；本地工具选择信任
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        });
        h.Timeout = TimeSpan.FromSeconds(20);
        // User-Agent 版本号跟随程序集版本，避免写死
        string ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0";
        h.DefaultRequestHeaders.UserAgent.ParseAdd("QianNai-FileFlow/" + ver);
        return h;
    }

    // ============================================================ 虚拟路径解析

    public static bool IsDavPath(string? path)
        => !string.IsNullOrEmpty(path) && path.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 wdv:// 虚拟路径。找不到对应配置条目时返回 null。</summary>
    public static (FavoriteEntry Loc, string SubPath)? Resolve(string virtualPath, AppState state)
    {
        if (!IsDavPath(virtualPath)) return null;

        string rest = virtualPath.Substring(Scheme.Length);
        int sep = rest.IndexOf('/');
        string id = sep > 0 ? rest.Substring(0, sep) : rest;
        string sub = sep > 0 ? rest.Substring(sep + 1) : "";

        var loc = state.NetworkLocations.FirstOrDefault(f => f.Id == id);
        if (loc == null || !IsHttp(loc.Path)) return null;
        return (loc, sub);
    }

    private static bool IsHttp(string p)
        => p.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || p.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>配置路径是否是 WebDAV 地址（http/https）。</summary>
    public static bool IsHttpUrl(string p) => IsHttp(p);

    /// <summary>远端子路径 → 完整 URL（逐段 URL 编码）。</summary>
    private static string BuildUrl(FavoriteEntry loc, string sub)
    {
        string basePart = loc.Path.TrimEnd('/');
        if (string.IsNullOrEmpty(sub)) return basePart;

        var sb = new StringBuilder(basePart);
        foreach (var seg in sub.Split('/', StringSplitOptions.RemoveEmptyEntries))
            sb.Append('/').Append(Uri.EscapeDataString(seg));
        return sb.ToString();
    }

    private static void ApplyAuth(HttpRequestMessage req, FavoriteEntry loc)
    {
        if (string.IsNullOrEmpty(loc.User))
        {
            // 未填账号：也允许密码框里直接粘贴 AList token 的用法（无用户名时仅 basic "":token）
            string pwd = NetConnectionService.Decrypt(loc.EncryptedPassword);
            if (pwd.Length > 0)
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($":{pwd}")));
            return;
        }

        string pass = NetConnectionService.Decrypt(loc.EncryptedPassword);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{loc.User}:{pass}")));
    }

    // ============================================================ 列目录（PROPFIND）

    /// <summary>列出目录内容。sub 为空 = 根目录。出错抛异常由调用方提示。</summary>
    public static List<FileItem> List(AppState state, string virtualPath)
    {
        var r = Resolve(virtualPath, state) ?? throw new DirectoryNotFoundException("找不到对应的 WebDAV 配置");
        return ListCore(state, r.Loc, r.SubPath, virtualPath);
    }

    private static List<FileItem> ListCore(AppState state, FavoriteEntry loc, string sub, string virtualPath)
    {
        string url = BuildUrl(loc, sub);
        using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), url);
        ApplyAuth(req, loc);
        req.Headers.Add("Depth", "1");
        req.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<D:propfind xmlns:D=\"DAV:\"><D:prop><D:displayname/><D:resourcetype/>" +
            "<D:getcontentlength/><D:getlastmodified/></D:prop></D:propfind>",
            Encoding.UTF8, "application/xml");

        using var resp = Http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
            throw new IOException($"WebDAV 服务返回 {(int)resp.StatusCode} {resp.ReasonPhrase}");

        string xml = resp.Content.ReadAsStringAsync().Result;
        return ParseMultistatus(state, loc, sub, virtualPath, xml);
    }

    private static List<FileItem> ParseMultistatus(
        AppState state, FavoriteEntry loc, string sub, string virtualPath, string xml)
    {
        var list = new List<FileItem>();
        XDocument doc;
        try
        {
            // 容错：服务端可能不带命名空间前缀或大小写不同，宽松解析
            doc = XDocument.Parse(xml);
        }
        catch
        {
            throw new IOException("WebDAV 返回内容无法解析");
        }

        // 找 multistatus 下的所有 response 节点（不挑命名空间）
        var responses = doc.Descendants().Where(e => e.Name.LocalName == "response").ToList();

        // PROPFIND Depth:1 的第一条是目录自身——目录条目且名字与父目录相同时剔除
        string selfName = virtualPath.TrimEnd('/').Substring(
            virtualPath.TrimEnd('/').LastIndexOf('/') + 1);

        foreach (var res in responses)
        {
            var hrefEl = res.Descendants().FirstOrDefault(e => e.Name.LocalName == "href");
            if (hrefEl?.Value == null) continue;

            bool isDir = res.Descendants().Any(e => e.Name.LocalName == "collection");

            long size = 0;
            var lenEl = res.Descendants().FirstOrDefault(e => e.Name.LocalName == "getcontentlength");
            long.TryParse(lenEl?.Value, out size);

            DateTime modified = DateTime.Now;
            var modEl = res.Descendants().FirstOrDefault(e => e.Name.LocalName == "getlastmodified");
            if (DateTime.TryParse(modEl?.Value, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var m))
                modified = m;

            // href 可能是完整 URL 或服务器相对路径，取末段作为名字
            string href = hrefEl.Value.TrimEnd('/');
            string rawName = Uri.UnescapeDataString(
                href.Substring(href.LastIndexOf('/') + 1));

            if (rawName.Length == 0) continue;
            if (isDir && string.Equals(rawName, selfName, StringComparison.OrdinalIgnoreCase))
                continue;   // 目录自身

            string childVPath = virtualPath.TrimEnd('/') + "/" + rawName;
            string ext = isDir ? "" : Path.GetExtension(rawName).TrimStart('.').ToLowerInvariant();

            list.Add(new FileItem
            {
                Name = rawName,
                FullPath = childVPath,
                IsDir = isDir,
                Size = size,
                Modified = modified.ToLocalTime(),
                Ext = ext,
            });
        }
        return list;
    }

    // ============================================================ 下载 / 上传 / 增删改

    private static readonly string TempRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileFlow", "WebDavTemp");

    /// <summary>下载到临时文件（打开 / 预览用）。返回临时文件路径。</summary>
    public static string ResolveToTemp(AppState state, string virtualPath)
    {
        var r = Resolve(virtualPath, state) ?? throw new FileNotFoundException(null, virtualPath);
        string url = BuildUrl(r.Loc, r.SubPath);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, r.Loc);
        using var resp = Http.SendAsync(req).Result;
        resp.EnsureSuccessStatusCode();

        Directory.CreateDirectory(TempRoot);
        string dir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, Path.GetFileName(virtualPath));

        using var fs = File.Create(temp);
        resp.Content.CopyToAsync(fs).Wait();
        return temp;
    }

    /// <summary>上传本地文件到 WebDAV（PUT）。destVPath 是目标虚拟路径（含文件名）。</summary>
    public static void Upload(AppState state, string srcPath, string destVPath)
    {
        var r = Resolve(destVPath, state) ?? throw new DirectoryNotFoundException("找不到对应的 WebDAV 配置");
        string url = BuildUrl(r.Loc, r.SubPath);

        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StreamContent(File.OpenRead(srcPath)),
        };
        ApplyAuth(req, r.Loc);
        using var resp = Http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 201)
            throw new IOException($"上传失败：{(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    /// <summary>下载远端文件到目标目录（GET）。返回实际目标路径。</summary>
    public static string DownloadTo(AppState state, string virtualPath, string destDir, bool deleteSource)
    {
        var r = Resolve(virtualPath, state) ?? throw new FileNotFoundException(null, virtualPath);
        string name = Path.GetFileName(virtualPath);
        string dest = Path.Combine(destDir, name);
        if (File.Exists(dest))
            dest = Path.Combine(destDir,
                Path.GetFileNameWithoutExtension(name) + $" ({Guid.NewGuid():N})" + Path.GetExtension(name));

        string url = BuildUrl(r.Loc, r.SubPath);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, r.Loc);
        using var resp = Http.SendAsync(req).Result;
        resp.EnsureSuccessStatusCode();

        using var fs = File.Create(dest);
        resp.Content.CopyToAsync(fs).Wait();

        if (deleteSource) Delete(state, virtualPath);
        return dest;
    }

    public static void Mkdir(AppState state, string parentVPath, string name)
    {
        var r = Resolve(parentVPath.TrimEnd('/') + "/" + name, state)
            ?? throw new DirectoryNotFoundException("找不到对应的 WebDAV 配置");
        string url = BuildUrl(r.Loc, r.SubPath);

        using var req = new HttpRequestMessage(new HttpMethod("MKCOL"), url);
        ApplyAuth(req, r.Loc);
        using var resp = Http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 201)
            throw new IOException($"新建目录失败：{(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    public static void Delete(AppState state, string virtualPath)
    {
        var r = Resolve(virtualPath, state) ?? throw new FileNotFoundException(null, virtualPath);
        string url = BuildUrl(r.Loc, r.SubPath);

        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        ApplyAuth(req, r.Loc);
        using var resp = Http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 204)
            throw new IOException($"删除失败：{(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    public static void Rename(AppState state, string virtualPath, string newName)
    {
        var r = Resolve(virtualPath, state) ?? throw new FileNotFoundException(null, virtualPath);
        string url = BuildUrl(r.Loc, r.SubPath);

        // 新路径 = 同父目录下的新名字
        string parentSub = r.SubPath.Contains('/')
            ? r.SubPath.Substring(0, r.SubPath.LastIndexOf('/'))
            : "";
        string newUrl = BuildUrl(r.Loc, parentSub) + "/" + Uri.EscapeDataString(newName);

        using var req = new HttpRequestMessage(new HttpMethod("MOVE"), url);
        ApplyAuth(req, r.Loc);
        req.Headers.Add("Destination", newUrl);
        req.Headers.Add("Overwrite", "F");
        using var resp = Http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 201 && (int)resp.StatusCode != 204)
            throw new IOException($"重命名失败：{(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    /// <summary>探测连通性（PROPFIND 根目录）。返回 null = 成功，否则错误描述。</summary>
    public static string? Probe(AppState state, FavoriteEntry loc)
    {
        try
        {
            // 直接用传入的条目（含待测凭据），不查配置表
            ListCore(state, loc, "", Scheme + loc.Id);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>清理下载临时目录（应用退出时调用）。</summary>
    public static void CleanupTemp()
    {
        try
        {
            if (!Directory.Exists(TempRoot)) return;
            Directory.Delete(TempRoot, recursive: true);
        }
        catch { }
    }
}
