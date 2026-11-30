using System.IO;
using System.Runtime.InteropServices;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 常用 Shell 命名空间（回收站 / 控制面板 / 此电脑 / 网络）的浏览与操作。
/// 用 Shell.Application COM 枚举条目；回收站额外支持还原与清空。
/// 虚拟路径格式：shell:{nsPath}::{条目名}
/// </summary>
public static class ShellNamespaceService
{
    public const string Scheme = "shell:";
    public const string RecycleBin = "shell:RecycleBinFolder";
    public const string ControlPanel = "shell:ControlPanelFolder";
    public const string MyComputer = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    public const string Network = "shell:NetworkPlacesFolder";

    // Shell 命名空间内部 GUID（NameSpace() 接受 GUID 最可靠）
    private const string RecycleBinGuid = "::{645FF040-5081-101B-9F08-00AA002F954E}";
    private const string ControlPanelGuid = "::{26EE0668-A00A-44D7-9371-BEB064C98683}";
    private const string NetworkGuid = "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const uint SHERB_NOCONFIRMATION = 0x1;
    private const uint SHERB_NOPROGRESSUI = 0x2;
    private const uint SHERB_NOSOUND = 0x4;

    public static bool IsShellPath(string? path)
        => !string.IsNullOrEmpty(path)
           && (path.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("::", StringComparison.Ordinal));

    public static bool IsRecycleBin(string? path)
        => path != null && path.StartsWith(RecycleBin, StringComparison.OrdinalIgnoreCase);

    /// <summary>导航显示名（面包屑/标题用）。</summary>
    public static string DisplayName(string path)
    {
        if (IsRecycleBin(path)) return "回收站";
        if (path.StartsWith(ControlPanel, StringComparison.OrdinalIgnoreCase)) return "控制面板";
        if (path.StartsWith(Network, StringComparison.OrdinalIgnoreCase)) return "网络";
        if (path.StartsWith(MyComputer, StringComparison.OrdinalIgnoreCase)) return "此电脑";
        return path;
    }

    private static string ToNameSpaceArg(string path)
    {
        if (IsRecycleBin(path)) return RecycleBinGuid;
        if (path.StartsWith(ControlPanel, StringComparison.OrdinalIgnoreCase)) return ControlPanelGuid;
        if (path.StartsWith(Network, StringComparison.OrdinalIgnoreCase)) return NetworkGuid;
        return path;
    }

    private static object? CreateShell()
    {
        try
        {
            Type? t = Type.GetTypeFromProgID("Shell.Application");
            return t == null ? null : Activator.CreateInstance(t);
        }
        catch { return null; }
    }

    /// <summary>列出一个 shell 命名空间的内容。</summary>
    public static List<FileItem> List(string path)
    {
        var results = new List<FileItem>();
        dynamic? shell = CreateShell();
        if (shell == null) return results;

        try
        {
            dynamic? folder = shell.NameSpace(ToNameSpaceArg(path));
            if (folder == null) return results;

            dynamic items = folder.Items();
            int count = 0;
            try { count = items.Count; } catch { }

            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = items.Item(i); } catch { }
                if (item == null) continue;

                string name = "";
                bool isDir = false;
                long size = 0;
                DateTime modified = DateTime.MinValue;

                try { name = (string)item.Name; } catch { }
                if (name.Length == 0) continue;
                try { isDir = (bool)item.IsFolder; } catch { }
                try { size = Convert.ToInt64(item.Size); } catch { }
                try
                {
                    object md = item.ModifyDate;
                    modified = Convert.ToDateTime(md);
                }
                catch { }

                string ext = isDir ? "" : System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                string original = "";
                if (IsRecycleBin(path))
                {
                    try
                    {
                        object from = item.ExtendedProperty("System.Recycle.DeletedFrom");
                        if (from != null) original = from.ToString() ?? "";
                    }
                    catch { }
                    if (original.Length == 0)
                    {
                        try { original = Path.GetDirectoryName((string)item.Path) ?? ""; } catch { }
                    }
                }
                results.Add(new FileItem
                {
                    Name = name,
                    FullPath = $"{path}::{name}",
                    IsDir = isDir,
                    Size = size,
                    Modified = modified,
                    Ext = ext,
                    OriginalLocation = original,
                });
            }
        }
        catch { }
        finally
        {
            try { Marshal.ReleaseComObject(shell); } catch { }
        }
        return results;
    }

    /// <summary>打开 shell 命名空间里的一个条目（控制面板项等）。返回 null = 成功。</summary>
    public static string? OpenItem(string virtualPath)
    {
        if (!IsShellPath(virtualPath)) return "不是 Shell 项目";
        int sep = virtualPath.LastIndexOf("::", StringComparison.Ordinal);
        if (sep < 0) return "项目路径无效";
        string ns = virtualPath[..sep];
        string name = virtualPath[(sep + 2)..];

        dynamic? shell = CreateShell();
        if (shell == null) return "无法访问 Shell";
        try
        {
            dynamic? folder = shell.NameSpace(ToNameSpaceArg(ns));
            if (folder == null) return "无法打开该位置";
            dynamic items = folder.Items();
            int count = 0;
            try { count = items.Count; } catch { }
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = items.Item(i); } catch { }
                if (item == null) continue;
                string itemName = "";
                try { itemName = (string)item.Name; } catch { }
                if (!string.Equals(itemName, name, StringComparison.OrdinalIgnoreCase)) continue;

                try { item.InvokeVerb("open"); return null; }
                catch { }
                try { item.InvokeVerb("打开"); return null; }
                catch { }
                return "无法打开该项目";
            }
            return "未找到该项目";
        }
        catch (Exception ex) { return ex.Message; }
        finally { try { Marshal.ReleaseComObject(shell); } catch { } }
    }

    /// <summary>按原路径批量还原（撤销删除用）。返回成功项数。</summary>
    public static int RestoreByOriginalPath(IEnumerable<string> originalPaths)
    {
        var wanted = new HashSet<string>(
            originalPaths.Select(p => p.TrimEnd('\\')),
            StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return 0;

        dynamic? shell = CreateShell();
        if (shell == null) return 0;

        int restored = 0;
        try
        {
            dynamic? folder = shell.NameSpace(RecycleBinGuid);
            if (folder == null) return 0;

            dynamic items = folder.Items();
            int count = 0;
            try { count = items.Count; } catch { }

            // 先收集候选（ComObject 在遍历中调用动词最稳）
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = items.Item(i); } catch { }
                if (item == null) continue;

                string name = "";
                string origin = "";
                try { name = (string)item.Name; } catch { }
                try { origin = folder.GetDetailsOf(item, 1) as string ?? ""; } catch { }
                if (name.Length == 0) continue;

                // 原位置可能是目录，拼回完整路径比对
                string full = origin.Length > 0
                    ? System.IO.Path.Combine(origin.TrimEnd('\\'), name)
                    : name;
                if (!wanted.Contains(full)) continue;

                try
                {
                    dynamic verbs = item.Verbs();
                    int vc = 0;
                    try { vc = verbs.Count; } catch { }
                    bool done = false;
                    for (int v = 0; v < vc && !done; v++)
                    {
                        dynamic? verb = null;
                        try { verb = verbs.Item(v); } catch { }
                        if (verb == null) continue;
                        string label = "";
                        try { label = ((string)verb.Name).Replace("&", ""); } catch { }
                        if (label.Contains("还原", StringComparison.Ordinal)
                            || label.Contains("Restore", StringComparison.OrdinalIgnoreCase))
                        {
                            verb.DoIt();
                            done = true;
                        }
                    }
                    if (!done)
                    {
                        try { item.InvokeVerb("还原"); done = true; } catch { }
                    }
                    if (done) restored++;
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            try { Marshal.ReleaseComObject(shell); } catch { }
        }
        return restored;
    }

    /// <summary>还原回收站里的某一项（按显示名匹配）。返回 null = 成功。</summary>
    public static string? RestoreRecycleItem(string virtualPath)
    {
        if (!IsRecycleBin(virtualPath)) return "不是回收站项目";
        int sep = virtualPath.LastIndexOf("::", StringComparison.Ordinal);
        string name = sep >= 0 ? virtualPath[(sep + 2)..] : virtualPath;
        if (name.Length == 0) return "项目名为空";

        dynamic? shell = CreateShell();
        if (shell == null) return "无法访问 Shell";

        try
        {
            dynamic? folder = shell.NameSpace(RecycleBinGuid);
            if (folder == null) return "无法打开回收站";

            dynamic items = folder.Items();
            int count = 0;
            try { count = items.Count; } catch { }

            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = items.Item(i); } catch { }
                if (item == null) continue;

                string itemName = "";
                try { itemName = (string)item.Name; } catch { }
                if (!string.Equals(itemName, name, StringComparison.OrdinalIgnoreCase)) continue;

                // 不同语言的系统还原动词不同，遍历取含「还原/Restore」的一个
                try
                {
                    dynamic verbs = item.Verbs();
                    int vc = 0;
                    try { vc = verbs.Count; } catch { }
                    for (int v = 0; v < vc; v++)
                    {
                        dynamic? verb = null;
                        try { verb = verbs.Item(v); } catch { }
                        if (verb == null) continue;
                        string label = "";
                        try { label = ((string)verb.Name).Replace("&", ""); } catch { }
                        if (label.Contains("还原", StringComparison.Ordinal)
                            || label.Contains("Restore", StringComparison.OrdinalIgnoreCase))
                        {
                            verb.DoIt();
                            return null;
                        }
                    }
                }
                catch { }

                try { item.InvokeVerb("还原"); return null; } catch { }
                try { item.InvokeVerb("Restore"); return null; } catch { }
                return "系统未提供还原操作";
            }
            return "未在回收站中找到该项目";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            try { Marshal.ReleaseComObject(shell); } catch { }
        }
    }

    /// <summary>清空回收站（不弹系统确认框，由调用方先确认）。</summary>
    public static string? EmptyRecycleBin(IntPtr owner)
    {
        try
        {
            int hr = SHEmptyRecycleBin(owner, null,
                SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
            // S_OK / S_FALSE（本来就是空的）
            return hr is 0 or 1 ? null : $"清空失败（0x{hr:X8}）";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>打开回收站中的项目所在的原位置（失败返回 null）。</summary>
    public static string? OriginalLocationOf(string virtualPath)
    {
        if (!IsRecycleBin(virtualPath)) return null;
        int sep = virtualPath.LastIndexOf("::", StringComparison.Ordinal);
        string name = sep >= 0 ? virtualPath[(sep + 2)..] : virtualPath;

        dynamic? shell = CreateShell();
        if (shell == null) return null;
        try
        {
            dynamic? folder = shell.NameSpace(RecycleBinGuid);
            if (folder == null) return null;
            dynamic items = folder.Items();
            int count = 0;
            try { count = items.Count; } catch { }
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = items.Item(i); } catch { }
                if (item == null) continue;
                string itemName = "";
                try { itemName = (string)item.Name; } catch { }
                if (!string.Equals(itemName, name, StringComparison.OrdinalIgnoreCase)) continue;
                return folder.GetDetailsOf(item, 1) as string;
            }
        }
        catch { }
        finally { try { Marshal.ReleaseComObject(shell); } catch { } }
        return null;
    }
}
