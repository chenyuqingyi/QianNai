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

    /// <summary>当前是否由本程序接管文件夹打开。</summary>
    public static bool IsEnabled()
    {
        string? command = ReadDefault(FolderCommand);
        return command != null
               && command.Contains("FileFlow.exe", StringComparison.OrdinalIgnoreCase);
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

                // 第一次开启时备份系统原值；重复开启不覆盖备份
                using (var backup = Registry.CurrentUser.CreateSubKey(BackupKey))
                {
                    if (backup.GetValue("Folder") == null)
                        backup.SetValue("Folder", ReadDefault(FolderCommand) ?? "");
                    if (backup.GetValue("Directory") == null)
                        backup.SetValue("Directory", ReadDefault(DirectoryCommand) ?? "");
                    if (backup.GetValue("FolderDelegate") == null)
                        backup.SetValue("FolderDelegate", ReadValue(FolderVerbKey, "DelegateExecute") ?? "");
                    if (backup.GetValue("DirectoryDelegate") == null)
                        backup.SetValue("DirectoryDelegate", ReadValue(DirectoryVerbKey, "DelegateExecute") ?? "");
                    if (backup.GetValue("FolderVerb") == null)
                        backup.SetValue("FolderVerb", ReadValue(FolderShellKey, null) ?? "");

                    BackupVerb(backup, "FolderExplore", FolderExploreVerbKey);
                    BackupVerb(backup, "FolderNewWindow", FolderNewWindowVerbKey);
                    BackupVerb(backup, "FolderNewTab", FolderNewTabVerbKey);
                    BackupVerb(backup, "FolderNewProcess", FolderNewProcessVerbKey);
                }

                // --open-folder-launch 是极短命的启动器：拉起真正的 --open-folder 进程后立即退出，
                // 避免调用方（如 Electron 的 shell.openPath）等待 GUI 进程导致约 10s 超时。
                string command = $"\"{exePath}\" --open-folder-launch \"%1\"";
                WriteDefault(FolderCommand, command);
                WriteDefault(DirectoryCommand, command);
                WriteDefault(FolderExploreCommand, command);
                WriteDefault(FolderNewWindowCommand, command);
                WriteDefault(FolderNewTabCommand, command);
                WriteDefault(FolderNewProcessCommand, command);

                // explore / opennewwindow 等的 DelegateExecute 在 command 子键上，
                // 必须显式写空字符串才能遮住 HKLM 的 COM 委托（删除值无效）。
                WriteValue(FolderCommand, "DelegateExecute", "");
                WriteValue(DirectoryCommand, "DelegateExecute", "");
                WriteValue(FolderExploreCommand, "DelegateExecute", "");
                WriteValue(FolderNewWindowCommand, "DelegateExecute", "");
                WriteValue(FolderNewTabCommand, "DelegateExecute", "");
                WriteValue(FolderNewProcessCommand, "DelegateExecute", "");

                // 系统这些动词都带 DelegateExecute（交给资源管理器），
                // 必须用空值覆盖这个 COM 委托，命令才会生效。
                WriteValue(FolderVerbKey, "DelegateExecute", "");
                WriteValue(DirectoryVerbKey, "DelegateExecute", "");
                WriteValue(FolderExploreVerbKey, "DelegateExecute", "");
                WriteValue(FolderNewWindowVerbKey, "DelegateExecute", "");
                WriteValue(FolderNewTabVerbKey, "DelegateExecute", "");
                WriteValue(FolderNewProcessVerbKey, "DelegateExecute", "");
                WriteDefault(FolderShellKey, "open");
            }
            else
            {
                using var backup = Registry.CurrentUser.OpenSubKey(BackupKey, true);
                Restore(FolderCommand, backup?.GetValue("Folder") as string);
                Restore(DirectoryCommand, backup?.GetValue("Directory") as string);
                RestoreValue(FolderVerbKey, "DelegateExecute", backup?.GetValue("FolderDelegate") as string);
                RestoreValue(DirectoryVerbKey, "DelegateExecute", backup?.GetValue("DirectoryDelegate") as string);
                RestoreValue(FolderShellKey, null, backup?.GetValue("FolderVerb") as string);
                RestoreVerb(backup, "FolderExplore", FolderExploreCommand, FolderExploreVerbKey);
                RestoreVerb(backup, "FolderNewWindow", FolderNewWindowCommand, FolderNewWindowVerbKey);
                RestoreVerb(backup, "FolderNewTab", FolderNewTabCommand, FolderNewTabVerbKey);
                RestoreVerb(backup, "FolderNewProcess", FolderNewProcessCommand, FolderNewProcessVerbKey);
                backup?.DeleteValue("Folder", false);
                backup?.DeleteValue("Directory", false);
                backup?.DeleteValue("FolderDelegate", false);
                backup?.DeleteValue("DirectoryDelegate", false);
                backup?.DeleteValue("FolderVerb", false);
            }

            return null;
        }
        catch (Exception ex)
        {
            return "设置失败：" + ex.Message;
        }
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

        if (string.IsNullOrEmpty(original)) key.DeleteValue(name ?? "", false);
        else key.SetValue(name, original, RegistryValueKind.String);
    }

    private static void WriteDefault(string subKey, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey);
        key.SetValue(null, value, RegistryValueKind.String);
        key.DeleteValue("DelegateExecute", false);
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
