using System.IO;
using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>
/// 把「打开文件夹」指向本程序：写入当前用户 HKCU 的 Folder / Directory 默认 open 命令。
/// 只影响文件夹（其他程序「打开文件夹 / 在资源管理器中打开」），不改文件关联，随时可恢复系统默认。
/// </summary>
public static class FolderOpenService
{
    private const string FolderCommand = @"Software\Classes\Folder\shell\open\command";
    private const string DirectoryCommand = @"Software\Classes\Directory\shell\open\command";
    private const string FolderVerbKey = @"Software\Classes\Folder\shell\open";
    private const string DirectoryVerbKey = @"Software\Classes\Directory\shell\open";
    private const string FolderShellKey = @"Software\Classes\Folder\shell";
    private const string DirectoryShellKey = @"Software\Classes\Directory\shell";

    // 「在资源管理器中打开 / 在新窗口打开 / 新标签页打开」走这些动词，open 不覆盖它们
    private const string FolderExploreVerbKey = @"Software\Classes\Folder\shell\explore";
    private const string FolderExploreCommand = @"Software\Classes\Folder\shell\explore\command";
    private const string FolderNewWindowVerbKey = @"Software\Classes\Folder\shell\opennewwindow";
    private const string FolderNewWindowCommand = @"Software\Classes\Folder\shell\opennewwindow\command";
    private const string FolderNewTabVerbKey = @"Software\Classes\Folder\shell\opennewtab";
    private const string FolderNewTabCommand = @"Software\Classes\Folder\shell\opennewtab\command";
    private const string FolderNewProcessVerbKey = @"Software\Classes\Folder\shell\opennewprocess";
    private const string FolderNewProcessCommand = @"Software\Classes\Folder\shell\opennewprocess\command";

    private const string BackupKey = @"Software\FileFlow\FolderOpenBackup";

    /// <summary>旧版 COM 委托的 CLSID（1.51.x 使用，1.52 起仅用于清理残留）。</summary>
    internal const string DelegateClsid = "{6F0B2C1A-7D3E-4A55-9B2C-8E1F4D6A9C31}";

    private const string DelegateClsidKey =
        @"Software\Classes\CLSID\6F0B2C1A-7D3E-4A55-9B2C-8E1F4D6A9C31";

    /// <summary>当前是否由本程序接管文件夹打开。</summary>
    public static bool IsEnabled()
    {
        string? command = ReadDefault(FolderCommand);
        return command != null
               && command.Contains("FileFlow", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 优先使用独立启动器 FileFlow.Launcher.exe（对应 Files.App.Launcher）；
    /// 找不到时退回主程序命令行模式。
    /// </summary>
    private static string? ResolveLauncher(string exePath)
    {
        string dir = Path.GetDirectoryName(exePath) ?? "";
        foreach (string candidate in new[]
                 {
                     Path.Combine(dir, "Launcher", "FileFlow.Launcher.exe"),
                     Path.Combine(dir, "FileFlow.Launcher.exe"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>已开启接管但注册表仍指向旧命令（COM 委托 / 主程序 launcher）时需要重写。</summary>
    internal static bool NeedsRefresh()
    {
        if (!IsEnabled()) return false;
        if (HasLegacyDelegate()) return true;

        string command = ReadDefault(FolderCommand) ?? "";
        return !command.Contains("FileFlow.Launcher.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>检测旧版 COM 委托注册是否仍在生效（启动时自动迁移为纯命令行接管）。</summary>
    internal static bool HasLegacyDelegate()
    {
        return string.Equals(ReadValue(FolderCommand, "DelegateExecute"), DelegateClsid,
                   StringComparison.OrdinalIgnoreCase)
               || string.Equals(ReadValue(DirectoryCommand, "DelegateExecute"), DelegateClsid,
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 清除旧版 COM 委托的全部注册（CLSID / LocalServer32 / DelegateExecute）。
    /// 纯命令行接管不依赖任何 COM 注册，这样 Explorer 在菜单构建与激活时
    /// 不会对委托对象做跨进程同步调用，消除了 15~20 秒等待超时的来源。
    /// </summary>
    internal static void RemoveLegacyDelegate()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(DelegateClsidKey, false); } catch { }

        foreach (string keyPath in new[]
                 {
                     FolderCommand, DirectoryCommand,
                     FolderExploreCommand, FolderNewWindowCommand,
                     FolderNewTabCommand, FolderNewProcessCommand,
                 })
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, true);
            if (key?.GetValue("DelegateExecute") is string value
                && string.Equals(value, DelegateClsid, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue("DelegateExecute", false);
        }
    }

    /// <summary>当前文件夹打开命令（用于设置页显示实际接管目标）。</summary>
    public static string CurrentCommandText() => ReadDefault(FolderCommand) ?? "";

    /// <summary>调试 / 开发构建不写入系统接管，避免污染当前用户的文件夹打开方式。</summary>
    internal static bool IsDevelopmentBuild =>
        AppContext.BaseDirectory.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
        || AppContext.BaseDirectory.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);

    /// <summary>开启 / 关闭。成功返回 null，失败返回错误文案。</summary>
    public static string? Apply(bool on, string exePath)
    {
        try
        {
            if (on)
            {
                if (IsDevelopmentBuild)
                    return "开发 / 调试版本不写入系统接管，请用安装版开启";

                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return "找不到程序路径，无法接管文件夹打开";

                using var backup = Registry.CurrentUser.CreateSubKey(BackupKey);
                BackupOriginals(backup);

                // 1.52.0：与 Files 完全一致的接管范围——只写 Folder\shell\open 与 explore
                // 两个动词，空 DelegateExecute 覆盖 HKLM 的系统委托。
                // 不写 Directory、opennewwindow/opennewtab/opennewprocess，
                // 避免扩大 Explorer 菜单构建时的动词/处理器枚举面。
                RemoveLegacyDelegate();
                CleanupExtraRegistrations();

                string? handler = ResolveLauncher(exePath);
                string command = handler != null
                    ? $"\"{handler}\" \"%1\""
                    : $"\"{exePath}\" --open-folder-launch \"%1\"";
                WriteDefault(FolderCommand, command);
                WriteDefault(FolderExploreCommand, command);

                // 动词键上不写 DelegateExecute；把历史残留恢复为原值
                RestoreValue(FolderVerbKey, "DelegateExecute", backup.GetValue("FolderDelegate") as string);
                RestoreValue(DirectoryVerbKey, "DelegateExecute", backup.GetValue("DirectoryDelegate") as string);
            }
            else
            {
                RemoveLegacyDelegate();

                using var backup = Registry.CurrentUser.OpenSubKey(BackupKey, true);
                Restore(FolderCommand, backup?.GetValue("Folder") as string);
                Restore(DirectoryCommand, backup?.GetValue("Directory") as string);

                // 先恢复 command 子键上的 DelegateExecute，再按原值恢复命令
                RestoreValue(FolderCommand, "DelegateExecute", backup?.GetValue("FolderCommandDelegate") as string);
                RestoreValue(DirectoryCommand, "DelegateExecute", backup?.GetValue("DirectoryCommandDelegate") as string);
                RestoreValue(FolderVerbKey, "DelegateExecute", backup?.GetValue("FolderDelegate") as string);
                RestoreValue(DirectoryVerbKey, "DelegateExecute", backup?.GetValue("DirectoryDelegate") as string);
                RestoreValue(FolderShellKey, null, backup?.GetValue("FolderVerb") as string);

                RestoreVerb(backup, "FolderExplore", FolderExploreCommand, FolderExploreVerbKey);
                RestoreVerb(backup, "FolderNewWindow", FolderNewWindowCommand, FolderNewWindowVerbKey);
                RestoreVerb(backup, "FolderNewTab", FolderNewTabCommand, FolderNewTabVerbKey);
                RestoreVerb(backup, "FolderNewProcess", FolderNewProcessCommand, FolderNewProcessVerbKey);

                if (backup != null)
                {
                    foreach (var name in new[]
                             {
                                 "Folder", "Directory", "FolderDelegate", "DirectoryDelegate",
                                 "FolderCommandDelegate", "DirectoryCommandDelegate", "FolderVerb",
                             })
                        backup.DeleteValue(name, false);
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            return "设置失败：" + ex.Message;
        }
    }

    /// <summary>第一次开启时备份系统原值；重复开启不覆盖备份。</summary>
    private static void BackupOriginals(RegistryKey backup)
    {
        if (backup.GetValue("Folder") == null)
            backup.SetValue("Folder", ReadDefault(FolderCommand) ?? "");
        if (backup.GetValue("Directory") == null)
            backup.SetValue("Directory", ReadDefault(DirectoryCommand) ?? "");
        if (backup.GetValue("FolderDelegate") == null)
            backup.SetValue("FolderDelegate", ReadValue(FolderVerbKey, "DelegateExecute") ?? "");
        if (backup.GetValue("DirectoryDelegate") == null)
            backup.SetValue("DirectoryDelegate", ReadValue(DirectoryVerbKey, "DelegateExecute") ?? "");
        // 系统把 open 的委托放在 command 子键上，必须单独备份
        if (backup.GetValue("FolderCommandDelegate") == null)
            backup.SetValue("FolderCommandDelegate", ReadValue(FolderCommand, "DelegateExecute") ?? "");
        if (backup.GetValue("DirectoryCommandDelegate") == null)
            backup.SetValue("DirectoryCommandDelegate", ReadValue(DirectoryCommand, "DelegateExecute") ?? "");
        if (backup.GetValue("FolderVerb") == null)
            backup.SetValue("FolderVerb", ReadValue(FolderShellKey, null) ?? "");

        BackupVerb(backup, "FolderExplore", FolderExploreVerbKey);
        BackupVerb(backup, "FolderNewWindow", FolderNewWindowVerbKey);
        BackupVerb(backup, "FolderNewTab", FolderNewTabVerbKey);
        BackupVerb(backup, "FolderNewProcess", FolderNewProcessVerbKey);
    }

    /// <summary>
    /// 1.52.0：把接管范围收敛到与 Files 一致（仅 Folder\shell\open 与 explore）。
    /// 清除旧版写入的 Directory 与其它 Folder 动词，缩小 Shell 的菜单枚举面。
    /// </summary>
    private static void CleanupExtraRegistrations()
    {
        RemoveIfOurs(DirectoryCommand, DirectoryVerbKey);
        RemoveIfOurs(FolderNewWindowCommand, FolderNewWindowVerbKey);
        RemoveIfOurs(FolderNewTabCommand, FolderNewTabVerbKey);
        RemoveIfOurs(FolderNewProcessCommand, FolderNewProcessVerbKey);
    }

    /// <summary>仅当该动词的命令指向本程序时才删除，不碰用户自己的关联。</summary>
    private static void RemoveIfOurs(string commandKey, string verbKey)
    {
        string? command = ReadDefault(commandKey);
        if (command == null || !command.Contains("FileFlow.exe", StringComparison.OrdinalIgnoreCase))
            return;

        try { Registry.CurrentUser.DeleteSubKeyTree(verbKey, false); } catch { }
    }

    /// <summary>备份一个文件夹动词的原始命令与 DelegateExecute（第一次开启时）。</summary>
    private static void BackupVerb(RegistryKey backup, string name, string verbKey)
    {
        string commandKey = verbKey + @"\command";
        if (backup.GetValue(name) == null)
            backup.SetValue(name, ReadDefault(commandKey) ?? "");

        string delegateName = name + "Delegate";
        if (backup.GetValue(delegateName) == null)
            backup.SetValue(delegateName, ReadValue(verbKey, "DelegateExecute") ?? "");

        string commandDelegateName = name + "CommandDelegate";
        if (backup.GetValue(commandDelegateName) == null)
            backup.SetValue(commandDelegateName, ReadValue(commandKey, "DelegateExecute") ?? "");
    }

    /// <summary>恢复一个文件夹动词的命令与 DelegateExecute。</summary>
    private static void RestoreVerb(RegistryKey? backup, string name, string commandKey, string verbKey)
    {
        Restore(commandKey, backup?.GetValue(name) as string);
        RestoreValue(verbKey, "DelegateExecute", backup?.GetValue(name + "Delegate") as string);
        RestoreValue(commandKey, "DelegateExecute", backup?.GetValue(name + "CommandDelegate") as string);
        backup?.DeleteValue(name, false);
        backup?.DeleteValue(name + "Delegate", false);
        backup?.DeleteValue(name + "CommandDelegate", false);
    }

    private static string? ReadDefault(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(null) as string;
    }

    private static string? ReadValue(string subKey, string? name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(name) as string;
    }

    private static void WriteValue(string subKey, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void RestoreValue(string subKey, string? name, string? original)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey, true);
        if (key == null) return;

        // 旧版委托 CLSID 绝不还原：它正是右键菜单卡顿的来源
        if (string.Equals(original, DelegateClsid, StringComparison.OrdinalIgnoreCase)) original = null;

        if (string.IsNullOrEmpty(original)) key.DeleteValue(name ?? "", false);
        else key.SetValue(name, original, RegistryValueKind.String);
    }

    private static void WriteDefault(string subKey, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey);
        key.SetValue(null, value, RegistryValueKind.String);

        // 关键（与 Files 一致）：写入「空 DelegateExecute」而不是删除它。
        // HKLM\SOFTWARE\Classes\Folder\shell\open\command 自带系统委托
        // {11dbb47c-a525-400b-9e80-a54615a090c0}；仅在 HKCU 删除该值不会覆盖
        // HKLM 的值，Shell 仍走系统委托（打开资源管理器）。空字符串才能覆盖它，
        // 让 Shell 执行我们写入的命令行。
        key.SetValue("DelegateExecute", "", RegistryValueKind.String);
    }

    private static void Restore(string subKey, string? original)
    {
        if (string.IsNullOrWhiteSpace(original))
        {
            // 原来没有覆盖：删掉本程序创建的键，恢复系统默认
            try { Registry.CurrentUser.DeleteSubKeyTree(subKey, false); } catch { }
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(subKey);
        key.SetValue(null, original, RegistryValueKind.String);
    }
}
