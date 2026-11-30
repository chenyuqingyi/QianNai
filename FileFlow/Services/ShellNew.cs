using System.IO;
using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>「新建」菜单里的一种文件类型。数据源是注册表 ShellNew，和资源管理器同源。</summary>
public sealed class ShellNewType
{
    public string Extension = "";          // 含点，如 ".txt"
    public string DisplayName = "";        // 系统类型名，如 "文本文档"
    public string? TemplatePath;           // ShellNew\FileName
    public byte[]? Data;                   // ShellNew\Data（没有模板文件时写入的初始字节）
}

public static class ShellNew
{
    private static List<ShellNewType>? _cache;

    /// <summary>常见类型优先，其余按显示名排序。</summary>
    private static readonly string[] Preferred =
        { ".txt", ".docx", ".xlsx", ".pptx", ".rtf", ".zip", ".bmp", ".md" };

    public static List<ShellNewType> Types => _cache ??= Enumerate();

    private static List<ShellNewType> Enumerate()
    {
        var found = new List<ShellNewType>();
        try
        {
            using var root = Registry.ClassesRoot;
            foreach (string ext in root.GetSubKeyNames())
            {
                if (ext.Length < 2 || ext[0] != '.') continue;
                if (ext.Contains("shellnew", StringComparison.OrdinalIgnoreCase)) continue;   // WPS 一类注册的伪扩展名
                if (ext.Equals(".library-ms", StringComparison.OrdinalIgnoreCase)) continue; // 「库」是快捷方式，不该出现在新建菜单

                using var key = root.OpenSubKey(ext + "\\ShellNew");
                if (key == null) continue;

                var item = new ShellNewType { Extension = ext };
                bool ok = false;

                if (key.GetValue("FileName") is string file && file.Length > 0)
                {
                    item.TemplatePath = Environment.ExpandEnvironmentVariables(file);
                    ok = File.Exists(item.TemplatePath);
                }
                else if (key.GetValue("Data") is byte[] data && data.Length > 0)
                {
                    item.Data = data;
                    ok = true;
                }
                else if (key.GetValue("NullFile") != null)
                {
                    ok = true;
                }

                if (!ok) continue;

                item.DisplayName = IconCache.TypeName(false, ext.TrimStart('.'));
                // 系统里没有注册类型名时 TypeName 会退化成「EXT 文件」，这种不放进菜单
                if (item.DisplayName.Equals(ext.ToUpperInvariant() + " 文件", StringComparison.OrdinalIgnoreCase))
                    continue;

                found.Add(item);
            }
        }
        catch
        {
            // 注册表不可读时退化为内置的文本文档
        }

        // 文本文档是必备项：精简系统可能没有注册 .txt\ShellNew（资源管理器同样会缺）
        if (!found.Any(t => t.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)))
            found.Add(new ShellNewType { Extension = ".txt", DisplayName = IconCache.TypeName(false, "txt") });

        return found
            .OrderBy(t =>
            {
                int i = Array.IndexOf(Preferred, t.Extension.ToLowerInvariant());
                return i < 0 ? 1000 : i;
            })
            .ThenBy(t => t.DisplayName, StringComparer.CurrentCulture)
            .DistinctBy(t => t.DisplayName)       // 同一类型只留一个扩展名（如 .jpg/.jpeg）
            .ToList();
    }
}
