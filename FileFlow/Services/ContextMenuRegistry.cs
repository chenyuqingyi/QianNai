using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>
/// 把 FileFlow 的「复制到 / 移动到」注册进 Windows 资源管理器右键菜单。
/// 写到 HKCU\Software\Classes（当前用户），不需要管理员权限。
/// 置顶/置底是 FileFlow 列表内特有的概念，资源管理器没有对应语义，不注册。
/// </summary>
public static class ContextMenuRegistry
{
    private const string MoveKey = @"Software\Classes\*\shell\FileFlow.MoveTo";
    private const string CopyKey = @"Software\Classes\*\shell\FileFlow.CopyTo";
    private const string DirMoveKey = @"Software\Classes\Directory\shell\FileFlow.MoveTo";
    private const string DirCopyKey = @"Software\Classes\Directory\shell\FileFlow.CopyTo";

    public static string ExePath
        => Environment.ProcessPath
        ?? System.IO.Path.Combine(AppContext.BaseDirectory, "FileFlow.exe");

    private static void Write(string keyPath, string label, string args, string icon)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, true);
        key.SetValue("", label);
        key.SetValue("Icon", $"\"{icon}\",0");
        key.SetValue("MultiSelectModel", "Player");
        using var cmd = key.CreateSubKey("command", true);
        cmd.SetValue("", $"\"{ExePath}\" {args}");
    }

    public static void Install()
    {
        Write(MoveKey, "移动到文件夹…", "--move-to \"%*\"", ExePath);
        Write(CopyKey, "复制到文件夹…", "--copy-to \"%*\"", ExePath);
        Write(DirMoveKey, "移动到文件夹…", "--move-to \"%1\"", ExePath);
        Write(DirCopyKey, "复制到文件夹…", "--copy-to \"%1\"", ExePath);
    }

    public static void Uninstall()
    {
        foreach (var k in new[] { MoveKey, CopyKey, DirMoveKey, DirCopyKey })
            Registry.CurrentUser.DeleteSubKeyTree(k, throwOnMissingSubKey: false);
    }

    public static bool IsInstalled()
        => Registry.CurrentUser.OpenSubKey(MoveKey) != null;
}
