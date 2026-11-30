using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FileFlow.Services;

/// <summary>
/// 开机自启动与进程优先级。
/// 自启动写当前用户的 HKCU\...\Run（不需要管理员权限），值始终指向当前运行的 exe，
/// 换目录 / 重装后启动一次即可自愈。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FileFlow";

    /// <summary>调试 / 测试构建不写入启动项，避免把开发目录写进用户的开机启动。</summary>
    private static bool IsDevelopmentBuild =>
        AppContext.BaseDirectory.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
        || AppContext.BaseDirectory.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);

    public static string? Apply(bool enabled)
    {
        // Debug / bin 下的测试运行绝不能覆盖用户真正的启动项
        if (enabled && IsDevelopmentBuild) return null;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key == null) return "无法打开当前用户的启动项注册表";

            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return "无法获取程序路径";
                // --autostart：仅该入口在“启动后最小化”开启时才最小化，手动双击不受影响
                string desired = $"\"{exe}\" --autostart";
                // 值未变化时不重复写入，减少启动阶段的注册表变更通知
                if (!string.Equals(key.GetValue(ValueName) as string, desired, StringComparison.Ordinal))
                    key.SetValue(ValueName, desired);
            }
            else if (key.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>把配置值规范到 normal / above / high 三档。</summary>
    public static string NormalizePriority(string? value) => value switch
    {
        "normal" => "normal",
        "high" => "high",
        _ => "above",
    };

    /// <summary>应用进程优先级。High 仍低于实时优先级，不会抢占系统关键线程。</summary>
    public static string? ApplyPriority(string? value)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = NormalizePriority(value) switch
            {
                "high" => ProcessPriorityClass.High,
                "normal" => ProcessPriorityClass.Normal,
                _ => ProcessPriorityClass.AboveNormal,
            };
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
