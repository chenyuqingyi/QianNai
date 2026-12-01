using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FileFlow.Services;

/// <summary>
/// 托盘常驻：关闭窗口后进程继续在系统托盘接收「打开目录」请求，
/// 下次打开直接进程内切换（零进程启动、零 Shell 启动反馈、零卡顿）。
/// 左键/双击托盘 = 显示主窗口；右键 = 菜单（显示 / 退出）。
/// </summary>
internal static class TrayIcon
{
    private const uint WM_TRAY = 0x8000 + 1;          // WM_APP+1：托盘回调消息
    private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04;
    private const uint NIM_ADD = 0x00, NIM_MODIFY = 0x01, NIM_DELETE = 0x02;
    private const uint WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;
    private const uint WM_NULL = 0x0000;
    private const uint MF_STRING = 0x0000, MF_SEPARATOR = 0x0800;
    private const int TPM_RIGHTBUTTON = 0x02, TPM_RETURNCMD = 0x100, TPM_NONOTIFY = 0x80;
    private const int MENU_SHOW = 1, MENU_EXIT = 2;

    private static IntPtr _hwnd;
    private static HwndSource? _source;
    private static IntPtr _hIcon;
    private static bool _installed;
    private static Action? _onShow;
    private static Action? _onExit;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    public static void Install(Window owner, Action onShow, Action onExit)
    {
        if (_installed || owner == null) return;
        try
        {
            _onShow = onShow;
            _onExit = onExit;

            _hwnd = new WindowInteropHelper(owner).EnsureHandle();
            _source = HwndSource.FromHwnd(_hwnd);
            _source?.AddHook(WndProc);

            _hIcon = ExtractIconW(Marshal.GetHINSTANCE(typeof(TrayIcon).Module),
                Environment.ProcessPath ?? "", 0);

            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != IntPtr.Zero ? NIF_ICON : 0),
                uCallbackMessage = WM_TRAY,
                hIcon = _hIcon,
                szTip = "千奈资源管理喵",
            };
            _installed = Shell_NotifyIconW(NIM_ADD, ref nid);
        }
        catch (Exception ex)
        {
            App.FolderLog("tray install error " + ex.Message);
        }
    }

    public static void Remove()
    {
        if (!_installed) return;
        try
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            if (_source != null) { _source.RemoveHook(WndProc); _source = null; }
            if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        }
        catch { }
        _installed = false;
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != (int)WM_TRAY || !_installed) return IntPtr.Zero;
        handled = true;
        switch (lParam.ToInt64() & 0xFFFF)
        {
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
                _onShow?.Invoke();
                break;
            case WM_RBUTTONUP:
                ShowMenu();
                break;
        }
        return IntPtr.Zero;
    }

    private static void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        AppendMenuW(menu, MF_STRING, MENU_SHOW, "显示千奈");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, MENU_EXIT, "退出");
        SetForegroundWindow(_hwnd);   // 让菜单在点击外部时自动消失
        GetCursorPos(out var pt);
        int id = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
            pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        if (id == MENU_SHOW) _onShow?.Invoke();
        else if (id == MENU_EXIT) _onExit?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string file, uint index);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, uint id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y,
        int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
}
