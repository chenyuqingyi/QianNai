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
/// 用户视角是「千奈打开了文件夹」，代价是资源管理器窗口闪现约 0.3 秒。
///
/// 监听方式：SetWinEventHook(EVENT_OBJECT_SHOW ~ EVENT_OBJECT_NAMECHANGE) +
/// 100ms 轮询兜底，类名过滤（CabinetWClass）。NAMECHANGE（标题 = 导航完成）
/// 是"可接管瞬间"的精确信号，轮询兜底保证 hook 派发不可靠时接管仍生效。
/// 只接管能解析出本地文件系统路径的窗口；「此电脑」「回收站」等 shell
/// 命名空间位置保持原生资源管理器不动。
/// 已知边界（Windows 平台限制）：SHOpenFolderAndSelectItems（「打开文件所在位置」）
/// 在桌面已有 explorer 窗口时复用该窗口导航，不产生新窗口，无法接管。
/// </summary>
internal static class ExplorerWatchService
{
    private const uint EVENT_OBJECT_CREATE = 0x8000;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private const int OBJID_WINDOW = 0;
    private const uint WM_CLOSE = 0x0010;
    private const int DWMWA_CLOAK = 13;

    private const int PollIntervalMs = 100;     // 轮询兜底间隔（发现延迟均值 = 半个间隔）
    private const int RetryCooldownMs = 200;    // 一次接管尝试失败后的冷却（防重试风暴）
    private const int CloakTimeoutMs = 6000;    // cloak 超过该时长强制撤销（放行窗口必须可见）

    private static WinEventProc? _hookProc;
    private static IntPtr _hook;
    private static System.Threading.Timer? _pollTimer;
    private static System.Windows.Threading.Dispatcher? _dispatcher;
    private static Action<string>? _onOpenPath;
    private static readonly HashSet<long> _released = new();            // 永久放行（接管成功 / shell 命名空间 / 超时）
    private static readonly Dictionary<long, DateTime> _lastAttempt = new();
    private static readonly Dictionary<long, DateTime> _firstSeen = new();
    private static readonly HashSet<long> _inFlight = new();            // 正在执行 TakeOver 的窗口（并发去重）
    private static readonly Dictionary<long, DateTime> _cloaked = new(); // 已 cloak 的窗口（接管成功即关闭；放行时撤销）
    private static readonly object _lock = new();

    /// <summary>开始监听。onOpenPath 在 UI 线程上被调用（传文件夹路径）。</summary>
    internal static void Start(System.Windows.Threading.Dispatcher dispatcher, Action<string> onOpenPath)
    {
        Stop();
        lock (_lock)
        {
            _released.Clear();
            _lastAttempt.Clear();
            _firstSeen.Clear();
            _cloaked.Clear();
        }

        _dispatcher = dispatcher;
        _onOpenPath = onOpenPath;

        // 启动前已存在的资源管理器窗口永久放行：只接管监听开始之后新开的窗口，
        // 避免用户正在使用的窗口被误关。
        EnumWindows((hwnd, _) =>
        {
            var sb = new StringBuilder(256);
            if (GetClassName(hwnd, sb, 256) > 0)
            {
                string cls = sb.ToString();
                if (cls == "CabinetWClass" || cls == "ExploreWClass")
                    lock (_lock) _released.Add(hwnd.ToInt64());
            }
            return true;
        }, IntPtr.Zero);

        _hookProc = OnWinEvent;
        // CREATE：窗口刚创建尚未显示 → 立即 cloak（用户从第一帧就看不到 explorer）；
        // SHOW：新窗口出现；NAMECHANGE：标题变化（explorer 导航完成瞬间，路径此刻可读）
        _hook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);

        // WinEventHook 的派发并非总是可靠，轮询兜底保证接管一定生效。
        _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollIntervalMs, PollIntervalMs);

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
        // 撤销所有 cloak：放行窗口必须对用户可见
        lock (_lock)
        {
            foreach (long key in _cloaked.Keys) Uncloak(new IntPtr(key));
            _cloaked.Clear();
        }
        _dispatcher = null;
        _onOpenPath = null;
        App.FolderLog("watch: stopped");
    }

    /// <summary>节流判定：未永久放行、不在冷却期则认领一次尝试机会。</summary>
    private static bool TryClaim(long key)
    {
        lock (_lock)
        {
            if (_released.Contains(key)) return false;
            if (_inFlight.Contains(key)) return false;   // 已有接管流程在跑，不重复启动
            var now = DateTime.UtcNow;
            if (_lastAttempt.TryGetValue(key, out var last) &&
                (now - last).TotalMilliseconds < RetryCooldownMs) return false;
            _lastAttempt[key] = now;
            if (!_firstSeen.ContainsKey(key)) _firstSeen[key] = now;
            _inFlight.Add(key);
            return true;
        }
    }

    /// <summary>轮询兜底：枚举顶层窗口，发现资源管理器文件夹窗口就接管；同时兜底 cloak 与超时撤销。</summary>
    private static void PollTick()
    {
        try
        {
            var sb = new StringBuilder(256);
            EnumWindows((hwnd, _) =>
            {
                long key = hwnd.ToInt64();
                sb.Clear();
                if (GetClassName(hwnd, sb, 256) == 0 ||
                    (sb.ToString() != "CabinetWClass" && sb.ToString() != "ExploreWClass"))
                {
                    return true;
                }

                // cloak 超时保险：放行窗口超过 CloakTimeoutMs 强制恢复可见
                bool cloaked;
                DateTime cloakTime;
                lock (_lock) cloaked = _cloaked.TryGetValue(key, out cloakTime);
                if (cloaked && (DateTime.UtcNow - cloakTime).TotalMilliseconds > CloakTimeoutMs)
                {
                    Uncloak(hwnd);
                    lock (_lock) _cloaked.Remove(key);
                }

                // hook 丢失 CREATE 时兜底：已显示但未 cloak 的未放行窗口立即 cloak
                bool released;
                lock (_lock) released = _released.Contains(key);
                if (!released && !cloaked && IsWindowVisible(hwnd))
                {
                    Cloak(hwnd);
                    lock (_lock) _cloaked[key] = DateTime.UtcNow;
                }

                if (!TryClaim(key)) return true;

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
            var sb = new StringBuilder(256);
            if (GetClassName(hwnd, sb, 256) == 0 ||
                (sb.ToString() != "CabinetWClass" && sb.ToString() != "ExploreWClass"))
            {
                return;
            }

            if (evt == EVENT_OBJECT_CREATE)
            {
                // 窗口刚创建（尚未显示）：立即 cloak，让用户从第一帧就看不到 explorer。
                // 不在此认领接管——SHOW 事件随后到来时走正常接管流程。
                bool released;
                lock (_lock) released = _released.Contains(key);
                if (!released)
                {
                    Cloak(hwnd);
                    lock (_lock) _cloaked[key] = DateTime.UtcNow;
                }
                return;
            }

            if (!TryClaim(key)) return;

            App.FolderLog("watch: hook found explorer evt=0x" + evt.ToString("X") + " hwnd=0x" + key.ToString("X"));
            // 后台线程处理：等待窗口完成首次导航后读取路径
            System.Threading.ThreadPool.QueueUserWorkItem(_ => TakeOver(key));
        }
        catch
        {
            // hook 回调绝不能抛异常
        }
    }

    private static void Cloak(IntPtr hwnd)
    {
        try
        {
            int on = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref on, sizeof(int));
        }
        catch { }
    }

    private static void Uncloak(IntPtr hwnd)
    {
        try
        {
            int off = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref off, sizeof(int));
        }
        catch { }
    }

    private static void TakeOver(long hwndValue)
    {
        IntPtr hwnd = new IntPtr(hwndValue);
        try
        {
            // 等待 explorer 完成首次导航（路径就绪）；NAMECHANGE 触发时通常第一轮即成功
            string lastDiag = "";
            for (int waited = 0; waited < 1200; waited += 50)
            {
                // SHOW/NAMECHANGE/轮询可能同时认领同一窗口：已被并行流程接管则退出
                lock (_lock)
                {
                    if (_released.Contains(hwndValue)) return;
                }
                (string? path, bool resolved, string diag) = ReadWindowPath(hwnd);
                lastDiag = diag;
                if (!string.IsNullOrEmpty(path))
                {
                    App.FolderLog("watch: takeover hwnd=0x" + hwndValue.ToString("X") + " path=" + path);
                    var dispatcher = _dispatcher;
                    var open = _onOpenPath;
                    if (dispatcher != null && open != null)
                    {
                        dispatcher.BeginInvoke(new Action(() => open(path)));
                    }
                    lock (_lock) _released.Add(hwndValue);
                    lock (_lock) _cloaked.Remove(hwndValue);
                    // 立即关闭资源管理器窗口：窗口处于 cloaked 状态（用户从未看到它），
                    // 关闭无任何视觉痕迹
                    PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                if (resolved)
                {
                    // shell 命名空间（此电脑/回收站等）：立即永久放行并恢复窗口可见
                    lock (_lock)
                    {
                        _released.Add(hwndValue);
                        _cloaked.Remove(hwndValue);
                    }
                    Uncloak(hwnd);
                    App.FolderLog("watch: shell namespace, released hwnd=0x" + hwndValue.ToString("X") + " diag=" + lastDiag);
                    return;
                }
                System.Threading.Thread.Sleep(50);
            }
            // 始终拿不到文件系统路径：超时放行并恢复可见。
            lock (_lock)
            {
                _released.Add(hwndValue);
                _cloaked.Remove(hwndValue);
            }
            Uncloak(hwnd);
            App.FolderLog("watch: no filesystem path, keep explorer hwnd=0x" + hwndValue.ToString("X") + " diag=" + lastDiag);
        }
        catch (Exception ex)
        {
            App.FolderLog("watch: takeover error " + ex.Message);
        }
        finally
        {
            lock (_lock) _inFlight.Remove(hwndValue);
        }
    }

    /// <summary>
    /// 通过 IShellWindows 枚举找到 hwnd 对应的浏览器窗口并读取其本地路径。
    /// 返回 (path, resolved)：path 非空 = 接管；resolved = 已确定该窗口不是文件系统路径
    /// （立即放行）；否则未就绪，调用方继续等待。
    ///
    /// browser 对象的属性一律走 IDispatch 晚期绑定（InvokeMember，与系统脚本宿主一致），
    /// 不直调 IWebBrowserApp vtable：Win11 上 explorer 的 tab 对象 vtable 直调
    /// get_HWND 返回 0、get_LocationName 直接 AccessViolation（槽位语义已变化）。
    /// </summary>
    private static (string? Path, bool Resolved, string Diag) ReadWindowPath(IntPtr hwnd)
    {
        try
        {
            var shellWindows = (IShellWindows?)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!);
            if (shellWindows == null) return (null, false, "no ShellWindows");

            int countHr = shellWindows.get_Count(out int count);
            if (countHr < 0)   // FAILED 语义：S_FALSE 等成功码放行
            {
                App.FolderLog("watch: get_Count FAILED hr=0x" + countHr.ToString("X8"));
                return (null, false, "get_Count hr=0x" + countHr.ToString("X8"));
            }

            int matched = 0;
            int itemFails = 0;
            string lastSeenName = "";
            string lastSeenUrl = "";

            for (int i = 0; i < count; i++)
            {
                var index = VARIANT.FromInt32(i);
                int itemHr = shellWindows.Item(ref index, out IntPtr dispatch);
                if (itemHr != 0 || dispatch == IntPtr.Zero)
                {
                    itemFails++;
                    continue;
                }

                try
                {
                    object? browser = Marshal.GetObjectForIUnknown(dispatch);
                    if (browser == null) continue;

                    long hwndVal = 0;
                    object? hwndObj = InvokeDisp(browser, "HWND");
                    if (hwndObj is long l) hwndVal = l;
                    else if (hwndObj is int i32) hwndVal = i32;
                    else if (hwndObj is short s) hwndVal = s;

                    string? locName = InvokeDisp(browser, "LocationName") as string;
                    string? locUrl = InvokeDisp(browser, "LocationURL") as string;
                    lastSeenName = locName ?? "";
                    lastSeenUrl = locUrl ?? "";

                    bool match;
                    if (hwndVal != 0)
                    {
                        // 经典路径：get_HWND 返回有效顶层（或子）窗口句柄，
                        // 用 GetAncestor(GA_ROOT) 归一化后与目标顶层窗口比较
                        IntPtr root = GetAncestor(new IntPtr(hwndVal), GA_ROOT);
                        if (root == IntPtr.Zero) root = new IntPtr(hwndVal);
                        match = root == hwnd;
                    }
                    else if (!string.IsNullOrEmpty(locName))
                    {
                        // 备用：get_HWND 为 0 时按窗口标题匹配（顶层标题 = 当前文件夹显示名，
                        // Win11 形如「Windows - 文件资源管理器」）
                        string title = GetWindowText(hwnd);
                        match = string.Equals(title, locName, StringComparison.OrdinalIgnoreCase)
                            || title.StartsWith(locName + " - ", StringComparison.OrdinalIgnoreCase)
                            || title.StartsWith(locName + " (", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        match = false;
                    }

                    if (match)
                    {
                        matched++;
                        if (string.IsNullOrEmpty(locUrl))
                            return (null, false, "matched url-empty");   // 尚未导航完成：继续等待
                        if (locUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                        {
                            string path = Uri.UnescapeDataString(locUrl.Substring("file:///".Length))
                                .Replace('/', '\\');
                            return Directory.Exists(path) ? (path, true, "ok") : (null, true, "file-url-missing");
                        }
                        return (null, true, "ns-url " + locUrl);   // shell 命名空间等非文件路径：放行
                    }
                }
                finally
                {
                    Marshal.Release(dispatch);
                }
            }
            return (null, false, "count=" + count + " itemFails=" + itemFails
                + " matched=" + matched
                + " name=" + (lastSeenName.Length > 0 ? lastSeenName : "-")
                + " url=" + (lastSeenUrl.Length > 0 ? lastSeenUrl : "-")
                + " title=" + GetWindowText(hwnd));
        }
        catch (Exception ex)
        {
            App.FolderLog("watch: readpath error " + ex.Message);
        }
        return (null, false, "exception");
    }

    /// <summary>通过 IDispatch 晚期绑定读取 COM 对象属性（失败返回 null）。</summary>
    private static object? InvokeDisp(object target, string member)
    {
        try
        {
            return target.GetType().InvokeMember(member,
                System.Reflection.BindingFlags.GetProperty | System.Reflection.BindingFlags.InvokeMethod,
                null, target, Array.Empty<object>());
        }
        catch
        {
            return null;
        }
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const uint GA_ROOT = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    /// <summary>读取窗口标题（失败返回空串）。</summary>
    private static string GetWindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        return GetWindowTextW(hwnd, sb, 256) > 0 ? sb.ToString() : "";
    }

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

    // IShellWindows 方法槽位必须与 exdisp.h 真实 vtable 一致（Wine exdisp.idl 核对）：
    // get_Count → Item → _NewEnum → Register → RegisterPending → Revoke →
    // OnNavigate → OnActivated → FindWindowSW → OnCreated → ProcessAttachDetach。
    // 注意 FindWindowSW 在 OnActivated 之后（1.53.1 曾误排其位置导致 launcher 崩溃）。
    [PreserveSig] int get_Count(out int pCount);
    [PreserveSig] int Item(ref VARIANT index, out IntPtr ppid);
    [PreserveSig] int _NewEnum(out IntPtr ppunk);
    [PreserveSig] int Register(IntPtr punk, long hwnd, int swClass, out int plCookie);
    [PreserveSig] int RegisterPending(int lThreadId, IntPtr pvarloc, IntPtr pvarlocRoot, int swClass, out int plCookie);
    [PreserveSig] int Revoke(int lCookie);
    [PreserveSig] int OnNavigate(int lCookie, IntPtr pvarloc);
    [PreserveSig] int OnActivated(short fCookie, short fActive);
    [PreserveSig] int FindWindowSW(IntPtr pvarLoc, IntPtr pvarLocRoot, int swClass, out int phwnd,
        int swfwOptions, out IntPtr ppdispOut);
    [PreserveSig] int OnCreated(int lCookie, IntPtr punk);
}
