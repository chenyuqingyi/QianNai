using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FileFlow.Tests;

internal static class EnvTests
{
    private static readonly string[] ContextMenuKeys =
    {
        @"Software\Classes\*\shell\FileFlow.MoveTo",
        @"Software\Classes\*\shell\FileFlow.CopyTo",
        @"Software\Classes\Directory\shell\FileFlow.MoveTo",
        @"Software\Classes\Directory\shell\FileFlow.CopyTo",
    };

    public static void RunAll()
    {
        T.Run("ENV-01", "安装与环境", "发布目录与版本元数据完整", ReleaseMetadata);
        T.Run("ENV-02", "安装与环境", "自包含运行时文件齐全（无需安装 .NET）", SelfContained);
        T.Run("ENV-03", "安装与环境", "主程序为 x64 PE 且进程 64 位", PeArchitecture);
        T.Run("ENV-04", "安装与环境", "系统版本与应用程序清单（DPI/长路径/UTF-8）", ManifestAndOs);
        T.Run("ENV-05", "安装与环境", "用户配置目录可读写", ConfigWritable);
        T.Run("ENV-06", "安装与环境", "无 .NET 环境的命令行启动（未知参数快速退出）", CleanEnvCli);
        T.Run("ENV-07", "安装与环境", "图形界面启动冒烟（窗口/标题/尺寸/响应/内存/截图）", UiSmoke);
        T.Run("ENV-08", "安装与环境", "关闭时持久化标签页与窗口状态", StatePersist);
        T.Run("ENV-09", "安装与环境", "正常运行不写入安装目录", InstallDirImmutable);
        T.Run("ENV-10", "安装与环境", "多实例并行运行互不影响", MultiInstance);
        T.Run("ENV-11", "安装与环境", "含空格与中文的安装路径可正常启动", ChinesePath);
        T.Run("ENV-12", "安装与环境", "state.json 损坏时回退默认配置并正常启动", CorruptedState);
        T.Run("ENV-13", "安装与环境", "默认启动不写入右键菜单注册表", NoRegistryWrites);
        T.Run("ENV-14", "安装与环境", "无 .NET 环境下图形界面同样可启动", CleanEnvUi);
        T.Run("ENV-15", "安装与环境", "命令行模式不修改用户标签页/上次路径", CliPreservesState);
    }

    private static void ReleaseMetadata()
    {
        Assert.True(File.Exists(T.ReleaseExe), "release\\FileFlow.exe 不存在");
        var vi = FileVersionInfo.GetVersionInfo(T.ReleaseExe);
        Assert.Equal("千奈资源管理喵", vi.ProductName?.Trim());
        Assert.Contains(vi.FileDescription ?? "", "千奈资源管理喵");

        string csproj = File.ReadAllText(Path.Combine(T.RepoRoot, "FileFlow", "FileFlow.csproj"));
        var m = System.Text.RegularExpressions.Regex.Match(csproj, @"<Version>([^<]+)</Version>");
        Assert.True(m.Success, "csproj 中没有 Version 字段");
        Assert.Equal(m.Groups[1].Value.Trim(), vi.ProductVersion?.Trim(), "csproj 与 exe 版本应一致");
    }

    private static void SelfContained()
    {
        string[] required =
        {
            "FileFlow.dll", "FileFlow.Plugin.dll", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll",
            "PresentationFramework.dll", "WindowsBase.dll", "System.Private.CoreLib.dll",
            "WebView2Loader.dll", "Microsoft.Windows.SDK.NET.dll", "UIAutomationClient.dll",
        };
        var missing = required.Where(f => !File.Exists(Path.Combine(T.ReleaseDir, f))).ToList();
        Assert.True(missing.Count == 0, "缺少: " + string.Join(", ", missing));

        string runtime = Path.Combine(T.ReleaseDir, "FileFlow.runtimeconfig.json");
        Assert.True(File.Exists(runtime), "缺少 runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(runtime));
        var frameworks = doc.RootElement.GetProperty("runtimeOptions").GetProperty("includedFrameworks");
        var names = frameworks.EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.True(names.Contains("Microsoft.NETCore.App"), "未包含 NETCore.App");
        Assert.True(names.Contains("Microsoft.WindowsDesktop.App"), "未包含 WindowsDesktop.App");
        Assert.True(File.Exists(Path.Combine(T.ReleaseDir, "FileFlow.deps.json")), "缺少 deps.json");
    }

    private static void PeArchitecture()
    {
        using var fs = File.OpenRead(T.ReleaseExe);
        using var br = new BinaryReader(fs);
        fs.Position = 0x3C;
        int peOffset = br.ReadInt32();
        fs.Position = peOffset;
        Assert.Equal(0x00004550, br.ReadInt32(), "PE 签名不正确");
        ushort machine = br.ReadUInt16();
        Assert.Equal((ushort)0x8664, machine, "主程序不是 x64");
        Assert.True(Environment.Is64BitProcess, "测试进程不是 64 位");
    }

    private static void ManifestAndOs()
    {
        Assert.True(Environment.OSVersion.Version.Build >= 17763, "系统版本低于 Windows 10 1809");

        string manifest = File.ReadAllText(Path.Combine(T.RepoRoot, "FileFlow", "app.manifest"));
        Assert.Contains(manifest, "PerMonitorV2");
        Assert.Contains(manifest, "longPathAware");
        Assert.Contains(manifest, "activeCodePage");
        Assert.Contains(manifest, "UTF-8");
        Assert.Contains(manifest, "supportedOS");
    }

    private static void ConfigWritable()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow");
        Directory.CreateDirectory(dir);
        string probe = Path.Combine(dir, ".ff_test_probe");
        File.WriteAllText(probe, "ok");
        Assert.Equal("ok", File.ReadAllText(probe));
        File.Delete(probe);
    }

    private static void CleanEnvCli()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string emptyRoot = T.Dir("empty_dotnet");
        var psi = new ProcessStartInfo(T.ReleaseExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = T.ReleaseDir,
        };
        psi.ArgumentList.Add("--ff-test-noop");
        psi.Environment["DOTNET_ROOT"] = emptyRoot;
        psi.Environment["DOTNET_ROOT(x86)"] = emptyRoot;
        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        psi.Environment["PATH"] = @"C:\Windows\System32;C:\Windows";
        psi.Environment["FF_VAULT_ROOT"] = Path.Combine(T.TestRoot, "VaultRoot");

        var p = Process.Start(psi) ?? throw new AssertFailException("无法启动");
        Assert.True(p.WaitForExit(20000), "命令行模式 20 秒未退出");
        Assert.Equal(0, p.ExitCode, "命令行模式退出码非 0");
    }

    private static void UiSmoke()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string dir = T.Dir("UI_冒烟_路径");
        T.WriteFile(dir, "示例.txt", "hello");

        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir);
            Assert.Contains(s.Title, "千奈资源管理喵", "窗口标题");
            Assert.Contains(s.Title, Path.GetFileName(dir), "标题应包含当前文件夹名");
            Assert.True(s.Width >= 600 && s.Height >= 400, $"窗口尺寸异常 {s.Width}x{s.Height}");
            Assert.True(s.Process.Responding, "窗口无响应");
            Assert.True(s.Process.WorkingSet64 < 700L * 1024 * 1024,
                $"内存占用过高：{s.Process.WorkingSet64 / 1024 / 1024} MB");
            Assert.True(s.StartupMs < 20000, $"启动耗时 {s.StartupMs} ms");

            string shot = Path.Combine(T.ShotDir, "ENV-07-ui-smoke.png");
            string shotResult = AppRunner.Capture(s, shot);
            Assert.True(File.Exists(shot) && new FileInfo(shot).Length > 1024,
                "截图未生成或内容过小：" + shotResult);
        }
        finally
        {
            closeErr = s?.Close();
        }

        Assert.True(closeErr == null, closeErr ?? "");
        Assert.True(s!.Process.HasExited, "进程未退出");
        Assert.Equal(0, s.Process.ExitCode, "正常关闭退出码应为 0");
    }

    private static void StatePersist()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string dir = T.Dir("UI_状态_持久化");
        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir);
        }
        finally
        {
            closeErr = s?.Close();
        }

        Assert.True(closeErr == null, closeErr ?? "");
        Assert.True(File.Exists(T.StatePath), "state.json 未生成");

        using var doc = JsonDocument.Parse(File.ReadAllText(T.StatePath));
        var root = doc.RootElement;
        var tabs = root.GetProperty("Tabs").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.True(tabs.Any(t => string.Equals(t, dir, StringComparison.OrdinalIgnoreCase)),
            "Tabs 未包含测试目录：" + string.Join(" | ", tabs));
        Assert.True(root.GetProperty("WindowWidth").GetDouble() > 0);
        Assert.True(root.GetProperty("WindowHeight").GetDouble() > 0);
        Assert.False(File.Exists(T.StatePath + ".tmp"), "残留 state.json.tmp");
    }

    private static void InstallDirImmutable()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        var before = DirSnapshot.Capture(T.ReleaseDir);
        string dir = T.Dir("UI_安装目录");
        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir);
        }
        finally
        {
            closeErr = s?.Close();
        }
        Assert.True(closeErr == null, closeErr ?? "");

        var after = DirSnapshot.Capture(T.ReleaseDir);
        string? diff = before.Diff(after);
        Assert.True(diff == null, "安装目录被写入：" + diff);
    }

    private static void MultiInstance()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string a = T.Dir("UI_实例A");
        string b = T.Dir("UI_实例B");
        UiSession? sa = null;
        UiSession? sb = null;
        string? errA = null;
        string? errB = null;
        try
        {
            sa = AppRunner.Launch(T.ReleaseExe, a);
            sb = AppRunner.Launch(T.ReleaseExe, b);
            Assert.True(sa.Process.Id != sb.Process.Id, "两个实例应使用不同进程");
            Assert.Contains(sa.Title, Path.GetFileName(a));
            Assert.Contains(sb.Title, Path.GetFileName(b));
        }
        finally
        {
            errA = sa?.Close();
            errB = sb?.Close();
        }

        Assert.True(errA == null, errA ?? "");
        Assert.True(errB == null, errB ?? "");
        Assert.True(sa!.Process.HasExited && sb!.Process.HasExited, "实例未全部退出");
    }

    private static void ChinesePath()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string link = Path.Combine(T.TestRoot, "千奈 安装 路径 测试");
        try
        {
            int code = RunCmd("/c", "mklink", "/J", link, T.ReleaseDir);
            if (code != 0) Assert.Skip("当前系统不允许创建目录联接（mklink /J 失败）");

            string exe = Path.Combine(link, "FileFlow.exe");
            Assert.True(File.Exists(exe), "联接路径下找不到 exe");

            string dir = T.Dir("UI_中文路径");
            UiSession? s = null;
            string? closeErr = null;
            try
            {
                s = AppRunner.Launch(exe, dir);
                Assert.Contains(s.Title, "千奈资源管理喵");
                Assert.True(s.Process.Responding);
            }
            finally
            {
                closeErr = s?.Close();
            }
            Assert.True(closeErr == null, closeErr ?? "");
            Assert.Equal(0, s!.Process.ExitCode);
        }
        finally
        {
            if (Directory.Exists(link)) RunCmd("/c", "rmdir", link);
        }

        Assert.True(File.Exists(T.ReleaseExe), "清理联接后 release 主程序不应受影响");
    }

    private static void CorruptedState()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(T.StatePath)!);
        File.WriteAllText(T.StatePath, "{ this is not valid json", new UTF8Encoding(false));

        string dir = T.Dir("UI_坏配置");
        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir);
            Assert.Contains(s.Title, "千奈资源管理喵");
            Assert.True(s.Process.Responding);
        }
        finally
        {
            closeErr = s?.Close();
        }

        Assert.True(closeErr == null, closeErr ?? "");
        Assert.Equal(0, s!.Process.ExitCode, "坏配置下退出码应为 0");
        using var doc = JsonDocument.Parse(File.ReadAllText(T.StatePath));
        Assert.True(doc.RootElement.TryGetProperty("Tabs", out _), "坏配置恢复后应写出合法 state.json");
    }

    private static void NoRegistryWrites()
    {
        if (ContextMenuKeys.Any(k => Registry.CurrentUser.OpenSubKey(k) != null))
            Assert.Skip("当前用户已安装右键菜单，跳过以免破坏既有状态");

        using var stateBackup = FileBackup.Take(T.StatePath);
        using var snap = RegSnapshot.Capture(ContextMenuKeys);
        string dir = T.Dir("UI_注册表");
        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir);
        }
        finally
        {
            closeErr = s?.Close();
        }
        Assert.True(closeErr == null, closeErr ?? "");

        var hit = ContextMenuKeys.Where(k => Registry.CurrentUser.OpenSubKey(k) != null).ToList();
        Assert.True(hit.Count == 0, "默认启动写入了右键菜单注册表：" + string.Join(", ", hit));
    }

    private static void CleanEnvUi()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        string emptyRoot = T.Dir("empty_dotnet_ui");
        string dir = T.Dir("UI_无NET环境");

        UiSession? s = null;
        string? closeErr = null;
        try
        {
            s = AppRunner.Launch(T.ReleaseExe, dir, psi =>
            {
                psi.Environment["DOTNET_ROOT"] = emptyRoot;
                psi.Environment["DOTNET_ROOT(x86)"] = emptyRoot;
                psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                psi.Environment["PATH"] = @"C:\Windows\System32;C:\Windows";
            });
            Assert.Contains(s.Title, "千奈资源管理喵");
            Assert.True(s.Process.Responding);
        }
        finally
        {
            closeErr = s?.Close();
        }

        Assert.True(closeErr == null, closeErr ?? "");
        Assert.Equal(0, s!.Process.ExitCode);
    }

    private static void CliPreservesState()
    {
        using var stateBackup = FileBackup.Take(T.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(T.StatePath)!);
        string baseline = $$"""
        {
          "Theme": "light",
          "Tabs": [ {{JsonSerializer.Serialize(T.TestRoot)}} ],
          "LastPath": {{JsonSerializer.Serialize(T.TestRoot)}}
        }
        """;
        File.WriteAllText(T.StatePath, baseline, new UTF8Encoding(false));

        var psi = new ProcessStartInfo(T.ReleaseExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = T.ReleaseDir,
        };
        psi.ArgumentList.Add("--ff-test-noop");
        psi.Environment["FF_VAULT_ROOT"] = Path.Combine(T.TestRoot, "VaultRoot");
        using var p = Process.Start(psi);
        Assert.NotNull(p, "无法启动命令行模式");
        Assert.True(p!.WaitForExit(20000), "命令行模式 20 秒未退出");
        Assert.Equal(0, p.ExitCode);

        using var doc = JsonDocument.Parse(File.ReadAllText(T.StatePath));
        var root = doc.RootElement;
        var tabs = root.TryGetProperty("Tabs", out var tabsEl)
            ? tabsEl.EnumerateArray().Select(x => x.GetString()).ToList()
            : new List<string?>();
        string last = root.TryGetProperty("LastPath", out var lastEl) ? lastEl.GetString() ?? "" : "";
        Assert.True(tabs.Any(t => string.Equals(t, T.TestRoot, StringComparison.OrdinalIgnoreCase)),
            "命令行模式清空了 Tabs（原有标签页丢失）");
        Assert.Equal(T.TestRoot, last, "命令行模式清空了 LastPath");
    }

    private static int RunCmd(params string[] args)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return -1;
        p.WaitForExit(10000);
        return p.HasExited ? p.ExitCode : -1;
    }
}
