using System.IO;
using System.Text;

namespace FileFlow.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 私密空间测试使用隔离目录，绝不触碰用户真实 Vault。
        Environment.SetEnvironmentVariable("FF_VAULT_ROOT", T.Dir("VaultRoot"));

        if (args.Any(a => a.Equals("--env", StringComparison.OrdinalIgnoreCase)))
            return ExternalSpotCheck.Run();

        if (args.Length >= 3 && args[0].Equals("--folder-dialog", StringComparison.OrdinalIgnoreCase))
            return FolderDialogHost.Run(args[1], args[2],
                args.Length > 3 && args[3].Equals("--custom", StringComparison.OrdinalIgnoreCase));

        if (args.Any(a => a.Equals("--rel", StringComparison.OrdinalIgnoreCase)))
            return ExtensionReliability.Run();

        if (args.Any(a => a.Equals("--verify-gaps", StringComparison.OrdinalIgnoreCase)))
            return GapVerify.Run();

        if (args.Any(a => a.Equals("--gaps", StringComparison.OrdinalIgnoreCase)))
            return GapProbe.Run();

        Console.WriteLine("=== 千奈资源管理喵 自动化测试 ===");
        Console.WriteLine($"仓库: {T.RepoRoot}");
        Console.WriteLine($"发布: {T.ReleaseExe}");
        Console.WriteLine($"临时: {T.TestRoot}");
        Console.WriteLine();

        try
        {
            Console.WriteLine("-- 安装 / 运行环境 --");
            EnvTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("-- 文件浏览 / 重命名 / 搜索 / 配置 / 性能 --");
            FileTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("-- 私密空间 / 文件夹锁 / 凭据 --");
            SecurityTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("-- 外部工具 / 文档 / 插件 / 预览 / 网络 --");
            IntegrationTests.RunAll();
        }
        finally
        {
            AppRunner.KillAllStarted();
            try
            {
                if (Directory.Exists(T.TestRoot)) Directory.Delete(T.TestRoot, recursive: true);
            }
            catch
            {
                // 被占用/权限保护时保留临时目录，便于排查
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== 汇总 ===");
        foreach (var group in T.Results.GroupBy(r => r.Category))
        {
            int pass = group.Count(r => r.Status == TestStatus.Pass);
            int fail = group.Count(r => r.Status == TestStatus.Fail);
            int warn = group.Count(r => r.Status == TestStatus.Warn);
            int skip = group.Count(r => r.Status == TestStatus.Skip);
            Console.WriteLine($"{group.Key,-10} 共 {group.Count(),3}  通过 {pass,3}  失败 {fail,2}  警告 {warn,2}  跳过 {skip,2}");
        }

        int total = T.Results.Count;
        int p = T.Results.Count(r => r.Status == TestStatus.Pass);
        int f = T.Results.Count(r => r.Status == TestStatus.Fail);
        int w = T.Results.Count(r => r.Status == TestStatus.Warn);
        int s = T.Results.Count(r => r.Status == TestStatus.Skip);
        Console.WriteLine($"合计 {total}  通过 {p}  失败 {f}  警告 {w}  跳过 {s}");

        T.SaveResults();
        return f == 0 ? 0 : 1;
    }
}
