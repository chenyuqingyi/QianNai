using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using FileFlow.Services;
using Microsoft.Win32;

namespace FileFlow;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\FileFlow.SingleInstance";
    private const string OpenPathPipe = "FileFlow.OpenPath.v1";
    private static Mutex? _instanceMutex;

    // 托盘图标只由持有单实例锁的进程安装（多开实例不装，避免重复/死图标）
    internal static bool TrayIconAllowed;

    // 关闭时立即让出「打开文件夹」接收权，避免旧进程清理期间吞掉新请求
    private static readonly List<NamedPipeServerStream> _openPathServers = new();
    private static readonly object _openPathServerLock = new();
    private static volatile bool _openPathServerStopping;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 旧注册表命令的兼容兜底：启动器职责已迁移到独立的 FileFlow.Launcher.exe
        //（隐藏窗 + IShellWindows 注册 + 短命消息泵，对应 Files.App.Launcher）。
        if (e.Args.Any(a => a.Equals("--open-folder-launch", StringComparison.OrdinalIgnoreCase)))
        {
            FolderLog($"launcher start args=[{string.Join(" ", e.Args)}]");
            string? spawnPath = e.Args.FirstOrDefault(a => !a.StartsWith("--"));
            if (!string.IsNullOrWhiteSpace(spawnPath)) SpawnFolderOpen(spawnPath);
            return;
        }

        // 命令行模式：--move-to / --copy-to / --install-context-menu / --uninstall-context-menu / --shell-replace
        // --autostart 是启动项的普通启动标记；--open-folder 是「其他程序打开文件夹」的调用标记，
        // 两者都不是命令行模式。
        bool autoStart = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        bool folderOpenLaunch = e.Args.Any(a => a.Equals("--open-folder", StringComparison.OrdinalIgnoreCase));
        if (!autoStart && !folderOpenLaunch && e.Args.Length > 0 && e.Args[0].StartsWith("--"))
        {
            HandleCommandLine(e.Args);
            Shutdown(Environment.ExitCode);
            return;
        }

        // 其他程序「打开文件夹」时会带路径启动本程序：已有实例就把路径转发过去。
        // 只有带 --open-folder 的调用才转发；用户手动启动（即使是带路径的第二个实例）保持独立多开。
        string? openPath = e.Args.FirstOrDefault(a => !a.StartsWith("--"));

        bool firstInstance = TryBecomeServer();
        FolderLog($"start args=[{string.Join(" ", e.Args)}] openPath={openPath ?? "-"} folderLaunch={folderOpenLaunch} server={firstInstance}");

        // 托盘图标只属于持有「打开文件夹」接收权的实例，多开实例不装（避免重复/死图标）
        TrayIconAllowed = firstInstance;

        if (folderOpenLaunch && !firstInstance && openPath != null)
        {
            if (TryForwardOpenPath(openPath, attempts: 14, timeoutMs: 200))
            {
                FolderLog("forward ok, exit second instance");
                Shutdown(0);
                return;
            }

            // 旧实例可能正在关闭：等它释放单实例锁后由本进程接管，避免这次打开丢失
            for (int i = 0; i < 40 && !firstInstance; i++)
            {
                if (TryBecomeServer(200))
                {
                    firstInstance = true;
                    FolderLog("took over server after previous instance exit");
                    break;
                }
                if (TryForwardOpenPath(openPath, attempts: 2, timeoutMs: 200))
                {
                    FolderLog("forward ok after wait, exit second instance");
                    Shutdown(0);
                    return;
                }
            }

            if (!firstInstance)
            {
                // 服务实例仍不可用：放弃本次请求，避免压力下叠加新的主窗口
                FolderLog("server exists but forward failed, drop request");
                Shutdown(0);
                return;
            }
        }

        // 全局异常状态落盘：任何未处理异常都写入 %TEMP%\ff_error.log（时间+类型+消息+完整堆栈），
        // 便于把"集合通知报错"这类只弹一次框的问题事后定位；弹窗只给摘要。
        DispatcherUnhandledException += (_, args) =>
        {
            LogError("dispatcher", args.Exception);
            MessageBox.Show("出了点小问题：\n\n" + args.Exception.Message +
                            "\n\n（详情已记录到 %TEMP%\\ff_error.log 与界面通知面板）",
                "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogError("task", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogError("appdomain" + (args.IsTerminating ? "(terminating)" : ""), ex);
        };

        // 正常启动：手动创建主窗口（App.xaml 不再使用 StartupUri，避免命令行模式误建窗口）
        var win = new MainWindow();
        MainWindow = win;

        // 先开始接收转发，再显示窗口：冷启动期间也能接住其他程序的打开请求
        if (firstInstance) StartOpenPathServer(win);
        win.Show();
        if (openPath != null) win.OpenPathFromShell(openPath);
    }

    /// <summary>异常/重要状态产生时触发（可能来自后台线程，订阅方需自行调度到 UI 线程）。</summary>
    public static event Action<AppNotice>? NoticePosted;

    /// <summary>异常状态落盘：%TEMP%\ff_error.log（追加；时间 + 来源 + 类型 + 消息 + 完整堆栈 + 内部异常），并推送界面通知中心。</summary>
    internal static void LogError(string source, Exception ex)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{source}] =====");
            for (var e = ex; e != null; e = e.InnerException)
            {
                sb.AppendLine($"{e.GetType().FullName}: {e.Message}");
                sb.AppendLine(e.StackTrace);
                sb.AppendLine();
            }
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ff_error.log"), sb.ToString());
            FolderLog("error logged: " + ex.GetType().Name + " " + ex.Message);
            NoticePosted?.Invoke(new AppNotice(DateTime.Now, source, ex.Message, sb.ToString()));
        }
        catch { /* 落盘失败不再抛出 */ }
    }

    /// <summary>启动器模式：已有实例就直接转发；没有实例才拉起 GUI，避免每次点击都新建进程。</summary>
    private static void SpawnFolderOpen(string path)
    {
        try
        {
            AllowSetForegroundWindow(-1);   // ASFW_ANY：允许窗口带到前台

            FolderLog($"launcher probe path={path}");
            // 零等待探测：有监听实例时立即转发，没有实例时立即转为拉起 GUI，不枚举进程
            if (TryForwardOpenPath(path, attempts: 1, timeoutMs: 0))
            {
                FolderLog("launcher forwarded to running instance");
                return;
            }

            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) return;

            FolderLog("launcher starting GUI");

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            };
            psi.ArgumentList.Add("--open-folder");
            psi.ArgumentList.Add(path);
            Process.Start(psi);
        }
        catch
        {
            // 启动失败时由外壳按失败处理，不影响已运行实例
        }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>
    /// 抢占「接收文件夹打开请求」的服务者身份：抢到才启动命名管道服务器。
    /// 用 WaitOne(0) 而不是构造函数的 initiallyOwned，前一个实例退出后
    /// 新实例仍能正确接管（否则会一直认为自己是第二个实例）。
    /// </summary>
    private static bool TryBecomeServer(int waitMs = 0)
    {
        try
        {
            _instanceMutex ??= new Mutex(false, InstanceMutexName);
            return waitMs <= 0 ? _instanceMutex.WaitOne(0) : _instanceMutex.WaitOne(waitMs);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 接收其他实例转发过来的「打开文件夹」路径。
    /// 使用多个并行等待位，压力测试时大量启动器同时连接也能立即被接收。
    /// </summary>
    private static void StartOpenPathServer(MainWindow win)
    {
        for (int i = 0; i < 8; i++)
            _ = Task.Run(() => AcceptOpenPathLoopAsync(win));
    }

    private static async Task AcceptOpenPathLoopAsync(MainWindow win)
    {
        while (!_openPathServerStopping)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(OpenPathPipe, PipeDirection.In, 32,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                lock (_openPathServerLock) _openPathServers.Add(server);
                await server.WaitForConnectionAsync();
                lock (_openPathServerLock) _openPathServers.Remove(server);
                if (_openPathServerStopping) { server.Dispose(); return; }

                _ = HandleOpenPathClientAsync(server, win);
                server = null;   // 所有权交给连接处理任务
            }
            catch (Exception ex)
            {
                FolderLog("server error " + ex.Message);
                if (server != null)
                {
                    lock (_openPathServerLock) _openPathServers.Remove(server);
                    server.Dispose();
                }
                if (_openPathServerStopping) return;
                await Task.Delay(200);
            }
        }
    }

    /// <summary>
    /// 程序开始关闭时调用：停止接收新请求并释放单实例锁，
    /// 让下一次「打开文件夹」立即由新进程接管，而不是被正在清理的旧进程吞掉。
    /// </summary>
    internal static void StopOpenPathServer()
    {
        _openPathServerStopping = true;

        lock (_openPathServerLock)
        {
            foreach (var server in _openPathServers)
            {
                try { server.Dispose(); } catch { }
            }
            _openPathServers.Clear();
        }

        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _instanceMutex = null;
        FolderLog("open path server stopped");
    }

    private static async Task HandleOpenPathClientAsync(NamedPipeServerStream server, MainWindow win)
    {
        try
        {
            using (server)
            using (var reader = new StreamReader(server, Encoding.UTF8))
            {
                string? line = await reader.ReadLineAsync();
                FolderLog($"server got {line}");
                if (!string.IsNullOrWhiteSpace(line))
                {
                    int seq = Interlocked.Increment(ref _openRequestSeq);
                    // 不等待 UI 线程：读取线程立即回到等待连接，UI 忙时也不会堵住后续请求
                    _ = win.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // 连续快速打开时只让最后一次生效，避免旧请求覆盖新请求
                        if (seq == Volatile.Read(ref _openRequestSeq))
                            win.OpenPathFromShell(line);
                    }), DispatcherPriority.Input);
                }
            }
        }
        catch (Exception ex)
        {
            FolderLog("server client error " + ex.Message);
        }
    }

    private static int _openRequestSeq;

    /// <summary>把路径发给已在运行的实例；没有实例或连接失败返回 false。</summary>
    private static bool TryForwardOpenPath(string path, int attempts = 8, int timeoutMs = 150)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", OpenPathPipe, PipeDirection.Out);
                // 第一次零等待：没有监听实例时立即失败，不拖慢冷启动
                client.Connect(attempt == 0 ? 0 : timeoutMs);
                using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
                writer.WriteLine(path);
                FolderLog($"forward attempt={attempt} path={path}");
                return true;
            }
            catch (Exception ex)
            {
                FolderLog($"forward attempt={attempt} failed {ex.Message}");
                if (attempt + 1 < attempts) Thread.Sleep(50);
            }
        }
        return false;
    }

    /// <summary>
    /// 文件夹打开链路诊断日志：默认写入 %TEMP%\ff_folder.log（超过 256KB 自动清空）。
    /// 设置 FF_FOLDER_LOG=0 可关闭。
    /// </summary>
    internal static void FolderLog(string message)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("FF_FOLDER_LOG"), "0",
                StringComparison.Ordinal)) return;
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "ff_folder.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) info.Delete();

            File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {message}\r\n");
        }
        catch { }
    }

    private static void HandleCommandLine(string[] args)
    {
        string mode = args[0];

        switch (mode)
        {
            case "--install-context-menu":
                ContextMenuRegistry.Install();
                MessageBox.Show(
                    "已注册到资源管理器右键菜单。\n\n右键文件或文件夹，即可看到：\n「移动到文件夹…」「复制到文件夹…」\n\n要移除请运行：FileFlow --uninstall-context-menu",
                    "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
                break;

            case "--uninstall-context-menu":
                ContextMenuRegistry.Uninstall();
                MessageBox.Show("已从资源管理器右键菜单移除。", "千奈资源管理喵",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                break;

            case "--shell-replace":
                bool enableShell = args.Length > 1
                                   && args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                string? shellError = ShellReplacementService.Apply(enableShell);
                if (shellError != null) ShellReplacementService.WriteError(shellError);
                Environment.ExitCode = shellError == null ? 0 : 1;
                break;

            case "--folder-open":
                bool enableFolderOpen = args.Length > 1
                                        && args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                string? folderError = FolderOpenService.Apply(
                    enableFolderOpen, Environment.ProcessPath ?? "");
                if (folderError != null)
                {
                    try
                    {
                        File.WriteAllText(
                            Path.Combine(Path.GetTempPath(), "ff_folder_open_error.txt"),
                            folderError, new UTF8Encoding(false));
                    }
                    catch { }
                }
                Environment.ExitCode = folderError == null ? 0 : 1;
                break;

            case "--move-to":
            case "--copy-to":
                var files = args.Skip(1)
                    .Where(p => File.Exists(p) || Directory.Exists(p))
                    .ToList();

                if (files.Count == 0)
                {
                    MessageBox.Show("没有找到可操作的文件。", "千奈资源管理喵");
                    break;
                }

                bool cut = mode == "--move-to";
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = cut ? "移动到文件夹" : "复制到文件夹",
                    Multiselect = false,
                };

                if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.FolderName))
                {
                    var (ok, errors, _) = FileSystemService.Transfer(files, dlg.FolderName, cut);
                    string label = Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
                    string msg = $"已{(cut ? "移动" : "复制")} {ok} 项到「{label}」";
                    if (errors.Count > 0) msg += "\n\n" + errors[0];
                    MessageBox.Show(msg, "千奈资源管理喵", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                break;
        }
    }

    public static bool SystemUsesDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch
        {
            /* 读不到就当作深色 */
        }
        return true;
    }

    /// <summary>整体替换第 0 个合并字典（主题刷子），其余样式通过 DynamicResource 自动跟随。</summary>
    public static void ApplyThemeResources(string resolved)
    {
        if (Current == null) return;
        var dict = new ResourceDictionary
        {
            Source = new Uri($"Styles/Theme.{(resolved == "light" ? "Light" : "Dark")}.xaml", UriKind.Relative),
        };
        var merged = Current.Resources.MergedDictionaries;
        if (merged.Count == 0) merged.Add(dict);
        else merged[0] = dict;
    }
}

/// <summary>界面通知中心的数据条目：一条错误/重要状态。</summary>
public sealed record AppNotice(DateTime Time, string Kind, string Message, string Detail);
