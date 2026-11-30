using System.Data.OleDb;
using System.IO;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 全盘搜索：直接查 Windows 自带的搜索索引（SystemIndex），不自己建索引。
/// 好处是零内存开销、结果即时；代价是依赖系统索引服务，没有索引的位置搜不到。
/// </summary>
public static class GlobalSearch
{
    private const string ConnectionString =
        "Provider=Search.CollatorDSO;Extended Properties=\"Application=Windows\"";

    public static bool IndexUnavailable { get; private set; }

    /// <summary>固定硬盘的 SCOPE 条件，避免搜到网络位置和回收站。</summary>
    private static string ScopeClause()
    {
        var roots = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                roots.Add($"SCOPE='file:{d.RootDirectory.FullName.Replace('\\', '/')}'");
            }
        }
        catch
        {
            /* 拿不到就退化成不限范围 */
        }

        return roots.Count == 0 ? "" : " AND (" + string.Join(" OR ", roots) + ")";
    }

    /// <summary>在系统索引里按文件名搜索。失败返回 null，调用方据此走兜底方案。</summary>
    public static List<FileItem>? Query(string keyword, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return new List<FileItem>();
        if (IndexUnavailable) return null;

        try
        {
            using var conn = new OleDbConnection(ConnectionString);
            conn.Open();

            // Search.CollatorDSO 不支持命令参数（ICommandWithParameters），只能内联；
            // 关键词已经过 Escape 处理，这里不存在注入面（也不是 SQL Server）。
            // 注意：System.ItemPathDisplay 是「本地化显示路径」（中文系统上 C://Users 会变成 C://用户），
            // 拿它去 File.Exists 一定失败。真实路径要从 System.ItemUrl 解析。
            string sql =
                $"SELECT TOP {Math.Clamp(limit, 1, 2000)} System.ItemUrl, System.ItemPathDisplay, " +
                "System.Size, System.DateModified " +
                "FROM SYSTEMINDEX " +
                $"WHERE System.FileName LIKE '%{Escape(keyword)}%'" + ScopeClause();

            using var cmd = new OleDbCommand(sql, conn);

            var list = new List<FileItem>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read() && !ct.IsCancellationRequested)
            {
                if (reader.IsDBNull(0)) continue;

                string path = RealPath(reader.GetString(0),
                                       reader.IsDBNull(1) ? "" : reader.GetString(1));
                if (string.IsNullOrWhiteSpace(path)) continue;

                // 索引可能过期：一次 GetAttributes 同时判断存在性与类型，比 Exists+Exists 少一半 IO
                FileAttributes attrs;
                try { attrs = File.GetAttributes(path); }
                catch { continue; }
                bool isDir = (attrs & FileAttributes.Directory) != 0;

                long size = reader.IsDBNull(2) ? 0 : ToLong(reader.GetValue(2));
                DateTime modified = reader.IsDBNull(3) ? DateTime.MinValue : ToDate(reader.GetValue(3));

                list.Add(new FileItem
                {
                    Name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path,
                    FullPath = path,
                    IsDir = isDir,
                    Size = size,
                    Modified = modified,
                    Ext = isDir ? "" : Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
                });
            }

            return list;
        }
        catch (Exception ex)
        {
#if DEBUG
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ff_drag.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} GlobalSearch error: {ex.GetType().Name}: {ex.Message}\n");
            }
            catch { }
#else
            _ = ex;
#endif
            // 索引服务被关掉、provider 缺失、语法不被接受……都走兜底
            IndexUnavailable = true;
            return null;
        }
    }

#if DEBUG
    /// <summary>排查用：逐条试不同查询写法，输出各自命中数。</summary>
    public static string Diagnose(string kw)
    {
        var sb = new System.Text.StringBuilder();
        string scoped = ScopeClause();
        (string Name, string Sql)[] cases =
        {
            ("无scope+FileName LIKE", $"SELECT TOP 5 System.ItemPathDisplay FROM SYSTEMINDEX WHERE System.FileName LIKE '%{kw}%'"),
            ("无scope+ItemNameDisplay LIKE", $"SELECT TOP 5 System.ItemPathDisplay FROM SYSTEMINDEX WHERE System.ItemNameDisplay LIKE '%{kw}%'"),
            ("有scope+FileName LIKE", $"SELECT TOP 5 System.ItemPathDisplay FROM SYSTEMINDEX WHERE System.FileName LIKE '%{kw}%'" + scoped),
            ("有scope+CONTAINS(FileName)", $"SELECT TOP 5 System.ItemPathDisplay FROM SYSTEMINDEX WHERE CONTAINS(System.FileName,'\"{kw}\"')" + scoped),
            ("仅scope无关键词", "SELECT TOP 5 System.ItemPathDisplay FROM SYSTEMINDEX WHERE 1=1" + scoped),
            ("全列+ORDER BY+TOP500", $"SELECT TOP 500 System.ItemPathDisplay, System.ItemNameDisplay, System.Size, System.DateModified, System.FileAttributes FROM SYSTEMINDEX WHERE System.FileName LIKE '%{kw}%'" + scoped + " ORDER BY System.ItemPathDisplay"),
            ("全列+无ORDER+TOP500", $"SELECT TOP 500 System.ItemPathDisplay, System.ItemNameDisplay, System.Size, System.DateModified, System.FileAttributes FROM SYSTEMINDEX WHERE System.FileName LIKE '%{kw}%'" + scoped),
            ("单列+ORDER BY+TOP500", $"SELECT TOP 500 System.ItemPathDisplay FROM SYSTEMINDEX WHERE System.FileName LIKE '%{kw}%'" + scoped + " ORDER BY System.ItemPathDisplay"),
        };

        foreach (var (name, sql) in cases)
        {
            try
            {
                using var conn = new OleDbConnection(ConnectionString);
                conn.Open();
                using var cmd = new OleDbCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                int n = 0;
                string first = "";
                while (reader.Read()) { n++; if (n == 1 && !reader.IsDBNull(0)) first = reader.GetString(0); }
                sb.AppendLine($"[{name}] {n} 条 {first}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"[{name}] 异常: {ex.Message}");
            }
        }

        sb.AppendLine("scope = " + (scoped.Length == 0 ? "(空)" : scoped));

        // 真正走 Query()，分别在当前线程与线程池线程各跑一次
        try
        {
            var sync = Query(kw, 500, CancellationToken.None);
            sb.AppendLine($"[Query() 同步] {(sync == null ? "null" : sync.Count + " 条")}");
        }
        catch (Exception ex) { sb.AppendLine("[Query() 同步] 异常: " + ex.Message); }

        try
        {
            var bg = Task.Run(() => Query(kw, 500, CancellationToken.None)).GetAwaiter().GetResult();
            sb.AppendLine($"[Query() 线程池] {(bg == null ? "null" : bg.Count + " 条")}");
        }
        catch (Exception ex) { sb.AppendLine("[Query() 线程池] 异常: " + ex.Message); }

        return sb.ToString();
    }
#endif

    /// <summary>把 SYSTEMINDEX 的 ItemUrl（file:C:/a/b.txt）还原成真实路径。</summary>
    internal static string RealPath(string url, string fallbackDisplay)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            string p = url;
            if (p.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) p = p.Substring(5);
            p = p.Replace('/', '\\');
            try { p = Uri.UnescapeDataString(p); } catch { }
            if (p.Length >= 2 && p[1] == ':') return p;
        }
        return fallbackDisplay;
    }

    private static string Escape(string s) => s.Replace("'", "''").Replace("[", "[[]");

    private static long ToLong(object v)
    {
        try { return Convert.ToInt64(v); } catch { return 0; }
    }

    private static DateTime ToDate(object v)
    {
        try { return Convert.ToDateTime(v); } catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// 兜底：系统索引不可用时，直接扫固定硬盘（限时 + 限量）。
    /// 慢，但至少能搜到东西，并且在界面上会说清楚这是「扫描」不是「索引」。
    /// </summary>
    public static List<FileItem> ScanFallback(string keyword, int budgetMs, int limit, CancellationToken ct)
    {
        var results = new List<FileItem>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System,
                RecurseSubdirectories = true,
                MaxRecursionDepth = 24,
            };

            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(drive.RootDirectory.FullName, "*", options))
                {
                    if (ct.IsCancellationRequested) return results;
                    if (sw.ElapsedMilliseconds > budgetMs || results.Count >= limit) return results;

                    string name = Path.GetFileName(path);
                    if (name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    bool isDir = Directory.Exists(path);
                    var info = isDir ? null : new FileInfo(path);
                    results.Add(new FileItem
                    {
                        Name = name,
                        FullPath = path,
                        IsDir = isDir,
                        Size = info?.Length ?? 0,
                        Modified = info?.LastWriteTime ?? DateTime.MinValue,
                        Ext = isDir ? "" : Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
                    });
                }
            }
            catch
            {
                /* 单个盘失败不影响其它盘 */
            }
        }

        return results;
    }
}
