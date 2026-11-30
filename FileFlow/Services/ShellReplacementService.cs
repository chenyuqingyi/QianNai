using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>
/// 替代 Windows 资源管理器作为系统外壳：写入
/// HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\Shell。
/// 需要管理员权限，因此实际写入由一个短命的提权实例（--shell-replace on/off）完成。
/// </summary>
public static class ShellReplacementService
{
    private const string WinlogonKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string ErrorFile = "ff_shell_replace_error.txt";

    /// <summary>读取当前系统外壳命令（默认 explorer.exe）。</summary>
    public static string ReadShell()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(WinlogonKeyPath);
            return key?.GetValue("Shell") as string ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>当前系统外壳是否正指向本程序（按完整路径比较）。</summary>
    public static bool IsFileFlowShell()
    {
        string shell = ReadShell().Trim().Trim('"');
        string exe = Environment.ProcessPath ?? "";
        if (shell.Length == 0 || exe.Length == 0) return false;

        try
        {
            return string.Equals(Path.GetFullPath(shell), Path.GetFullPath(exe),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsExplorerShell()
        => ReadShell().Contains("explorer.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>在提权实例内执行：写入 / 恢复 Winlogon Shell。</summary>
    public static string? Apply(bool enabled)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(WinlogonKeyPath, writable: true);
            if (key == null) return "无法打开 Winlogon 注册表（需要管理员权限）";

            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return "无法获取程序路径";
                key.SetValue("Shell", $"\"{exe}\"", RegistryValueKind.String);
            }
            else
            {
                key.SetValue("Shell", "explorer.exe", RegistryValueKind.String);
            }

            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "没有修改系统外壳的权限（需要管理员授权）";
        }
        catch (System.Security.SecurityException)
        {
            return "没有修改系统外壳的权限（需要管理员授权）";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 从普通权限的界面进程发起 UAC 提权，等待写入完成并校验结果。
    /// 关闭接管时，若当前没有 Explorer 进程，会以当前用户身份重新拉起 explorer.exe。
    /// </summary>
    public static string? RequestApply(bool enabled)
    {
        string exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0) return "无法获取程序路径";

        string errorPath = Path.Combine(Path.GetTempPath(), ErrorFile);
        try { File.Delete(errorPath); } catch { /* 忽略 */ }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = enabled ? "--shell-replace on" : "--shell-replace off",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var process = Process.Start(psi);
            if (process == null) return "无法启动提权进程";
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                string detail = "";
                try { if (File.Exists(errorPath)) detail = File.ReadAllText(errorPath).Trim(); }
                catch { /* 忽略 */ }
                return detail.Length > 0 ? detail : "写入系统外壳失败（错误码 " + process.ExitCode + "）";
            }

            if (!enabled)
            {
                StartExplorerIfNeeded();
                return IsExplorerShell() ? null : "系统外壳未恢复，请稍后重试";
            }

            return IsFileFlowShell() ? null : "系统外壳未更新（可能被安全软件拦截）";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "已取消管理员授权";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>提权实例失败时把原因写回临时文件，供界面进程显示。</summary>
    public static void WriteError(string message)
    {
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), ErrorFile), message); }
        catch { /* 忽略 */ }
    }

    private static void StartExplorerIfNeeded()
    {
        try
        {
            if (Process.GetProcessesByName("explorer").Length > 0) return;
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
        }
        catch
        {
            /* 恢复失败不阻断 */
        }
    }
}
