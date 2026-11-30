using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace FileFlow.Services;

/// <summary>
/// 外部压缩 / 解压程序的调用辅助：参数模板替换 + 启动。
/// 模板占位符：{archive}=压缩包路径，{dest}=目标目录，{files}=待压缩项（空格分隔，逐个加引号）。
/// </summary>
public static class ArchiveRunner
{
    public static string BuildArgs(string template, string archive,
        string? dest = null, IEnumerable<string>? files = null)
    {
        string s = template;
        s = s.Replace("{archive}", Quote(archive));
        if (dest != null) s = s.Replace("{dest}", Quote(dest));
        if (files != null) s = s.Replace("{files}", string.Join(" ", files.Select(Quote)));
        return s;
    }

    private static string Quote(string path) => $"\"{path}\"";

    /// <summary>启动外部程序。返回是否成功启动；失败时 error 含原因。</summary>
    public static bool Run(string toolPath, string args, out string? error)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = toolPath,
                Arguments = args,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(toolPath) ?? "",
            };
            Process.Start(psi);
            error = null;
            return true;
        }
        catch (System.Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
