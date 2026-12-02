using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace FileFlow.Launcher;

/// <summary>
/// 独立的文件夹打开启动器（对应 Files 项目的 Files.App.Launcher）：
///   1) 先尝试把路径转发给已在运行的千奈实例（命名管道，零等待）；
///   2) 创建 0×0、DWM 遮蔽的隐藏消息窗口，并注册为 IShellWindows 浏览器窗口
///      （Files OpenInFolder 机制，供 SHOpenFolderAndSelectItems 探测）；
///   3) 500ms 后若未转发成功则拉起主程序；
///   4) 保持消息泵约 12 秒后撤销注册退出，进程短命，不加载 WPF。
/// </summary>
internal static class Program
{
    private const string PipeName = "FileFlow.OpenPath.v1";
    private const uint WM_TIMER = 0x0113;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const int DWMWA_CLOAK = 13;
    private const int ID_LAUNCH = 1;
    private const int ID_EXIT = 2;

    private static WndProcDelegate? _wndProc;

    [DllImport("user32.dll")]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        string? path = ParsePath(args);
        if (path == null) return 0;

        Log("launcher start args=[" + string.Join(" ", args) + "]");

        // 千奈已卸载时自愈（与 Files 的 FilesLauncher 一致）：提示用户并恢复系统默认，
        // 避免注册表指向不存在的启动器后 Shell 反复探测产生卡顿残留。
        string mainExe = ResolveMainExe();
        if (mainExe == null)
        {
            Log("launcher: main exe missing, restoring shell default");
            RestoreShellDefault();
            MessageBoxW(IntPtr.Zero, "千奈资源管理喵已卸载，已恢复系统默认的文件夹打开方式。",
                "千奈资源管理喵", 0);
            RunFileExplorer(path);
            return 0;
        }

        bool forwarded = TryForward(path);
        Log(forwarded ? "launcher forwarded to running instance" : "launcher forward failed, will start GUI");

        IntPtr hwnd = CreateHiddenWindow();
        if (hwnd == IntPtr.Zero)
        {
            Log("launcher window creation failed");
            if (!forwarded) SpawnMain(path);
            return 0;
        }

        // 注册伪 shell 浏览器窗口（Files OpenInFolder 机制的移植）。
        // ⚠ 默认关闭：伪窗口的 IDispatch 被 SHOpenFolderAndSelectItems 命中后，
        //   Shell 对 .NET CCW 代理的操作会让调用方进程 AV（C++ 实现无此问题）。
        //   设 FF_PSEUDO_REGISTER=1 可启用实验。
        if (string.Equals(Environment.GetEnvironmentVariable("FF_PSEUDO_REGISTER"), "1",
                StringComparison.OrdinalIgnoreCase))
        {
            ShellWindowRegistrar.Register(hwnd, path);
            Log("launcher hidden window ready (pseudo-register ON)");
        }
        else
        {
            Log("launcher hidden window ready (pseudo-register off)");
        }

        SetTimer(hwnd, new IntPtr(ID_LAUNCH), 500, IntPtr.Zero);
        SetTimer(hwnd, new IntPtr(ID_EXIT), 12000, IntPtr.Zero);

        bool launched = forwarded;
        MSG msg;
        while (GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_TIMER)
            {
                if (msg.wParam == new IntPtr(ID_LAUNCH))
                {
                    if (!launched)
                    {
                        SpawnMain(path);
                        launched = true;
                    }
                    continue;
                }
                if (msg.wParam == new IntPtr(ID_EXIT))
                {
                    PostQuitMessage(0);
                    continue;
                }
            }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        ShellWindowRegistrar.Revoke();

        // 「打开文件所在位置」的选中项：Shell 经 IShellView::SelectItem 投递到伪窗口，
        // 打开其所在文件夹（选中态由主程序后续版本处理）
        string item = ShellWindowRegistrar.GetResult();
        if (!string.IsNullOrEmpty(item) && !forwarded)
        {
            Log("launcher: forwarding selected item " + item);
            SpawnMain(item);
        }

        Log("launcher exit");
        return 0;
    }

    /// <summary>定位主程序 exe；不存在返回 null（视为已卸载）。</summary>
    private static string? ResolveMainExe()
    {
        foreach (string candidate in new[]
                 {
                     Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "FileFlow.exe")),
                     Path.Combine(AppContext.BaseDirectory, "FileFlow.exe"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>删除 HKCU 的文件夹打开接管（回落系统默认），独立于主程序运行。</summary>
    private static void RestoreShellDefault()
    {
        try
        {
            foreach (string key in new[]
                     {
                         @"Software\Classes\Folder\shell\open",
                         @"Software\Classes\Folder\shell\explore",
                         @"Software\Classes\Directory\shell\open",
                         @"Software\Classes\Directory\shell\explore",
                     })
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(key, false); Log("restore: deleted " + key); }
                catch (Exception ex) { Log("restore: " + key + " " + ex.Message); }
            }
        }
        catch (Exception ex)
        {
            Log("restore: exception " + ex.Message);
        }
    }

    private static void RunFileExplorer(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true,
                Arguments = "\"" + path + "\"",
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log("restore: explorer start failed " + ex.Message);
        }
    }

    /// <summary>取第一个非选项参数作为文件夹路径（兼容 --open-folder-launch 旧格式）。</summary>
    private static string? ParsePath(string[] args)
    {
        foreach (string arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("--")) continue;
            if (Directory.Exists(arg)) return arg;
        }
        return null;
    }

    private static bool TryForward(string path)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(0);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SpawnMain(string path)
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string exe = Path.GetFullPath(Path.Combine(baseDir, "..", "FileFlow.exe"));
            if (!File.Exists(exe)) exe = Path.Combine(baseDir, "FileFlow.exe");
            if (!File.Exists(exe))
            {
                Log("launcher main exe not found");
                return;
            }

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                Arguments = "--open-folder \"" + path + "\"",
            };
            Process.Start(psi);
            Log("launcher started GUI " + exe);
        }
        catch (Exception ex)
        {
            Log("launcher spawn failed " + ex.Message);
        }
    }

    private static IntPtr CreateHiddenWindow()
    {
        try
        {
            _wndProc = (hWnd, msg, wParam, lParam) => DefWindowProcW(hWnd, msg, wParam, lParam);

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW)),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                // 单文件发布下 Marshal.GetHINSTANCE 会返回 -1，必须用模块句柄
                hInstance = GetModuleHandleW(null),
                lpszClassName = "FileFlow.Launcher",
            };
            RegisterClassExW(ref wc);

            IntPtr hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                "FileFlow.Launcher", "千奈启动窗口",
                WS_POPUP | WS_VISIBLE,
                -32000, -32000, 1, 1,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            if (hwnd == IntPtr.Zero) return IntPtr.Zero;

            int cloak = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
            return hwnd;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>启动链路诊断日志：%TEMP%\ff_folder.log（超过 256KB 自动清空）。</summary>
    internal static void Log(string message)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "ff_folder.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) info.Delete();
            File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} [{GetCurrentProcessId()}] {message}\r\n");
        }
        catch { }
    }

    // —— Win32 ——
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string? lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();
}
