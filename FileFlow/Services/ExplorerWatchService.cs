using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FileFlow.Services;

/// <summary>
/// 方案 B 资源管理器接管：不修改任何 Shell 注册表（消除右键菜单卡顿源头），
/// 而是监听新打开的资源管理器文件夹窗口，读取它的当前路径后：
///   1) 用千奈打开同一路径；
///   2) 关闭那个资源管理器窗口。
/// 用户视角是「千奈打开了文件夹」，代价是资源管理器窗口闪现约 0.3~0.6 秒。
///
/// 监听方式：SetWinEventHook(EVENT_OBJECT_SHOW) + 类名过滤（CabinetWClass），
/// 只接管能解析出本地文件系统路径的窗口；「此电脑」「回收站」等 shell
/// 命名空间位置保持原生资源管理器不动。
/// </summary>
internal static class ExplorerWatchService
{
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private const int OBJID_WINDOW = 0;
    private const uint WM_CLOSE = 0x0010;

    private static WinEventProc? _hookProc;
    private static IntPtr _hook;
    private static System.Threading.Timer? _pollTimer;
    private static System.Windows.Threading.Dispatcher? _dispatcher;
    private static Action<string>? _onOpenPath;
    private static readonly HashSet<long> _handled = new();
    private static readonly object _lock = new();

    /// <summary>开始监听。onOpenPath 在 UI 线程上被调用（传文件夹路径）。</summary>
    internal static void Start(System.Windows.Threading.Dispatcher dispatcher, Action<string> onOpenPath)
    {
        Stop();
        lock (_lock) _handled.Clear();

        _dispatcher = dispatcher;
        _onOpenPath = onOpenPath;

        // 启动前已存在的资源管理器窗口标记为已处理：只接管监听开始之后新开的窗口，
        // 避免用户正在使用的窗口被误关。
        EnumWindows((hwnd, _) =>
        {
            var sb = new StringBuilder(256);
            if (GetClassName(hwnd, sb, 256) > 0)
            {
                string cls = sb.ToString();
                if (cls == "CabinetWClass" || cls == "ExploreWClass")
                    lock (_lock) _handled.Add(hwnd.ToInt64());
            }
            return true;
        }, IntPtr.Zero);

        _hookProc = OnWinEvent;
        _hook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);

        // WinEventHook 的派发并非总是可靠（SHOW 事件时窗口可能仍不可见被过滤），
        // 轮询兜底保证接管一定生效：每 300ms 枚举一次顶层窗口，发现新 CabinetWClass 即接管。
        _pollTimer = new System.Threading.Timer(_ => PollTick(), null, 300, 300);

        App.FolderLog("watch: started hook=0x" + _hook.ToString("X"));
    }

    internal static void Stop()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
        _dispatcher = null;
        _onOpenPath = null;
        App.FolderLog("watch: stopped");
    }

    /// <summary>轮询兜底：枚举顶层窗口，发现未处理过的资源管理器文件夹窗口就接管。</summary>
    private static void PollTick()
    {
        try
        {
            var sb = new StringBuilder(256);
            EnumWindows((hwnd, _) =>
            {
                long key = hwnd.ToInt64();
                bool isNew;
                lock (_lock) isNew = _handled.Add(key);
                if (!isNew) return true;

                sb.Clear();
                if (GetClassName(hwnd, sb, 256) == 0 ||
                    (sb.ToString() != "CabinetWClass" && sb.ToString() != "ExploreWClass"))
                {
                    return true;
                }

                App.FolderLog("watch: poll found explorer hwnd=0x" + key.ToString("X"));
                System.Threading.ThreadPool.QueueUserWorkItem(_ => TakeOver(key));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 轮询绝不能抛异常
        }
    }

    private static void OnWinEvent(IntPtr hHook, uint evt, IntPtr hwnd, int idObject, int idChild,
        uint threadId, uint eventTime)
    {
        try
        {
            if (idObject != OBJID_WINDOW || idChild != 0) return;
            if (hwnd == IntPtr.Zero) return;

            long key = hwnd.ToInt64();
            bool isNew;
            lock (_lock) isNew = _handled.Add(key);
            if (!isNew) return;

            var sb = new StringBuilder(256);
            if (GetClassName(hwnd, sb, 256) == 0 ||
                (sb.ToString() != "CabinetWClass" && sb.ToString() != "ExploreWClass"))
            {
                return;
            }

            App.FolderLog("watch: hook found explorer hwnd=0x" + key.ToString("X"));
            // 后台线程处理：等待窗口完成首次导航后读取路径
            System.Threading.ThreadPool.QueueUserWorkItem(_ => TakeOver(key));
        }
        catch
        {
            // hook 回调绝不能抛异常
        }
    }

    private static void TakeOver(long hwndValue)
    {
        IntPtr hwnd = new IntPtr(hwndValue);
        try
        {
            // 等待 explorer 完成首次导航（路径就绪）
            for (int waited = 0; waited < 1200; waited += 100)
            {
                string? path = ReadWindowPath(hwnd);
                if (!string.IsNullOrEmpty(path))
                {
                    App.FolderLog("watch: takeover hwnd=0x" + hwndValue.ToString("X") + " path=" + path);
                    var dispatcher = _dispatcher;
                    var open = _onOpenPath;
                    if (dispatcher != null && open != null)
                    {
                        dispatcher.BeginInvoke(new Action(() => open(path)));
                    }
                    // 让千奈窗口先出现，再关掉资源管理器窗口，减少视觉跳变
                    System.Threading.Thread.Sleep(150);
                    PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                System.Threading.Thread.Sleep(100);
            }
            // 始终拿不到文件系统路径（shell 命名空间）：放行，保留原生窗口
            lock (_lock) _handled.Remove(hwndValue);
            App.FolderLog("watch: no filesystem path, keep explorer hwnd=0x" + hwndValue.ToString("X"));
        }
        catch (Exception ex)
        {
            App.FolderLog("watch: takeover error " + ex.Message);
        }
    }

    /// <summary>通过 IShellWindows 枚举找到 hwnd 对应的浏览器窗口并读取其本地路径。</summary>
    private static string? ReadWindowPath(IntPtr hwnd)
    {
        try
        {
            var shellWindows = (IShellWindows?)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!);
            if (shellWindows == null) return null;

            Guid webBrowserAppIid = new("0002DF05-0000-0000-C000-000000000046");
            if (shellWindows.get_Count(out int count) != 0) return null;

            for (int i = 0; i < count; i++)
            {
                var index = VARIANT.FromInt32(i);
                if (shellWindows.Item(ref index, out IntPtr dispatch) != 0 || dispatch == IntPtr.Zero)
                    continue;

                IntPtr browserPtr = IntPtr.Zero;
                try
                {
                    if (Marshal.QueryInterface(dispatch, ref webBrowserAppIid, out browserPtr) == 0)
                    {
                        var browser = (IWebBrowserAppFull)Marshal.GetObjectForIUnknown(browserPtr);
                        if (browser.get_HWND(out IntPtr windowHandle) == 0 && windowHandle == hwnd)
                        {
                            if (browser.get_LocationURL(out IntPtr urlBstr) == 0 && urlBstr != IntPtr.Zero)
                            {
                                string url = Marshal.PtrToStringBSTR(urlBstr) ?? "";
                                Marshal.FreeBSTR(urlBstr);
                                if (url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                                {
                                    string path = Uri.UnescapeDataString(url.Substring("file:///".Length))
                                        .Replace('/', '\\');
                                    if (Directory.Exists(path)) return path;
                                }
                                return null;   // shell 命名空间等非文件路径：放行
                            }
                        }
                    }
                }
                finally
                {
                    if (browserPtr != IntPtr.Zero) Marshal.Release(browserPtr);
                    Marshal.Release(dispatch);
                }
            }
        }
        catch (Exception ex)
        {
            App.FolderLog("watch: readpath error " + ex.Message);
        }
        return null;
    }

    // —— Win32 / COM ——
    private delegate void WinEventProc(IntPtr hHook, uint evt, IntPtr hwnd, int idObject, int idChild,
        uint threadId, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc pfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
}

// —— 读取资源管理器窗口路径所需的 COM 接口（槽位顺序与 exdisp.h 严格一致）——

[StructLayout(LayoutKind.Sequential)]
internal struct VARIANT
{
    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public int lVal;
    public int lValHigh;

    public static VARIANT FromInt32(int value) => new()
    {
        vt = 3 /* VT_I4 */,
        lVal = value,
    };
}

[ComVisible(true), ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellWindows
{
    // IDispatch 槽位（占位，不调用）
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
    [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
    [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
        IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

    [PreserveSig] int FindWindowSW(IntPtr pvarLoc, IntPtr pvarLocRoot, int swClass, out int phwnd,
        int swfwOptions, out IntPtr ppdispOut);
    [PreserveSig] int Item(ref VARIANT index, out IntPtr ppid);
    [PreserveSig] int _NewEnum(out IntPtr ppunk);
    [PreserveSig] int Register(IntPtr punk, int hwnd, int swClass, out int plCookie);
    [PreserveSig] int RegisterPending(int lThreadId, IntPtr pvarloc, IntPtr pvarlocRoot, int swClass, out int plCookie);
    [PreserveSig] int Revoke(int lCookie);
    [PreserveSig] int OnNavigate(int lCookie, IntPtr pvarloc);
    [PreserveSig] int OnActivated(int lCookie, bool fActive);
    [PreserveSig] int OnCreated(int lCookie, IntPtr punk);
    [PreserveSig] int get_Count(out int pCount);
}

/// <summary>扁平声明 IWebBrowserApp 的完整 vtable（IDispatch + IWebBrowser + IWebBrowserApp）。</summary>
[ComVisible(true), ComImport, Guid("0002DF05-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IWebBrowserAppFull
{
    // IDispatch
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
    [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
    [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
        IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);
    // IWebBrowser
    [PreserveSig] int GoBack();
    [PreserveSig] int GoForward();
    [PreserveSig] int GoHome();
    [PreserveSig] int GoSearch();
    [PreserveSig] int Navigate(IntPtr url, IntPtr flags, IntPtr targetFrameName, IntPtr postData, IntPtr headers);
    [PreserveSig] int Refresh();
    [PreserveSig] int Refresh2(IntPtr level);
    [PreserveSig] int Stop();
    [PreserveSig] int get_Application(out IntPtr ppDisp);
    [PreserveSig] int get_Parent(out IntPtr ppDisp);
    [PreserveSig] int get_Container(out IntPtr ppDisp);
    [PreserveSig] int get_Document(out IntPtr ppDisp);
    [PreserveSig] int get_TopLevelContainer(out short pBool);
    [PreserveSig] int get_Type(out IntPtr type);
    [PreserveSig] int get_Left(out int value);
    [PreserveSig] int put_Left(int value);
    [PreserveSig] int get_Top(out int value);
    [PreserveSig] int put_Top(int value);
    [PreserveSig] int get_Width(out int value);
    [PreserveSig] int put_Width(int value);
    [PreserveSig] int get_Height(out int value);
    [PreserveSig] int put_Height(int value);
    [PreserveSig] int get_LocationName(out IntPtr locationName);
    [PreserveSig] int get_LocationURL(out IntPtr locationUrl);
    [PreserveSig] int get_Busy(out short pBool);
    // IWebBrowserApp
    [PreserveSig] int Quit();
    [PreserveSig] int ClientToWindow(ref int width, ref int height);
    [PreserveSig] int PutProperty(IntPtr property, IntPtr value);
    [PreserveSig] int GetProperty(IntPtr property, IntPtr value);
    [PreserveSig] int get_Name(out IntPtr name);
    [PreserveSig] int get_HWND(out IntPtr hwnd);
    [PreserveSig] int get_FullName(out IntPtr fullName);
    [PreserveSig] int get_Path(out IntPtr path);
    [PreserveSig] int get_Visible(out short value);
    [PreserveSig] int put_Visible(short value);
    [PreserveSig] int get_StatusBar(out short value);
    [PreserveSig] int put_StatusBar(short value);
    [PreserveSig] int get_StatusText(out IntPtr statusText);
    [PreserveSig] int put_StatusText(IntPtr statusText);
    [PreserveSig] int get_ToolBar(out int value);
    [PreserveSig] int put_ToolBar(int value);
    [PreserveSig] int get_MenuBar(out short value);
    [PreserveSig] int put_MenuBar(short value);
    [PreserveSig] int get_FullScreen(out short value);
    [PreserveSig] int put_FullScreen(short value);
}
