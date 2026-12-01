using System.Collections.Concurrent;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileFlow.Services;

/// <summary>Win32 互操作：系统图标、类型名、自然排序、回收站、深色标题栏。</summary>
internal static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    internal const uint SHGFI_ICON = 0x100;
    internal const uint SHGFI_LARGEICON = 0x0;
    internal const uint SHGFI_SMALLICON = 0x1;
    internal const uint SHGFI_USEFILEATTRIBUTES = 0x10;
    internal const uint SHGFI_TYPENAME = 0x400;

    internal const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    internal const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    internal static extern IntPtr SHGetFileInfo(
        string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = false)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>与资源管理器一致的“自然排序”：file2 排在 file10 之前。</summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int StrCmpLogicalW(string psz1, string psz2);

    // ---------------- 回收站 ----------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    private const uint FO_DELETE = 3;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_SILENT = 0x0004;

    /// <summary>移到回收站（可还原）。成功返回 null，失败返回错误说明。</summary>
    public static string? Recycle(IEnumerable<string> paths) => DeleteCore(paths, allowUndo: true);

    /// <summary>永久删除（不进回收站，无法还原）。</summary>
    public static string? DeletePermanent(IEnumerable<string> paths) => DeleteCore(paths, allowUndo: false);

    private static string? DeleteCore(IEnumerable<string> paths, bool allowUndo)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (list.Length == 0) return null;

        string joined = string.Join('\0', list) + "\0\0";
        IntPtr pFrom = Marshal.StringToHGlobalUni(joined);
        try
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = IntPtr.Zero,
                fFlags = (ushort)((allowUndo ? FOF_ALLOWUNDO : 0)
                                  | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT),
            };
            int code = SHFileOperation(ref op);
            if (code != 0) return $"删除失败（代码 {code}）";
            if (op.fAnyOperationsAborted) return "操作被取消";
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    // ---------------- “打开方式”对话框 ----------------
    // 关键：SHOpenWithDialog 从 Win10 起会忽略 OAIF_ALLOW_REGISTRATION 等标志，弹不出「始终」按钮
    // （微软官方文档明确说明）。要弹带「始终 / 仅一次」的面板，必须用 openas 动词 + SEE_MASK_INVOKEIDLIST。
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;

    public static bool ShowOpenWith(Window owner, string path)
    {
        try
        {
            var helper = new WindowInteropHelper(owner);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                hwnd = helper.Handle,
                lpVerb = "openas",
                lpFile = path,
                nShow = 1, // SW_SHOWNORMAL
            };

            if (ShellExecuteEx(ref info)) return true;

            // 用户在对话框里点了「取消」不算失败（ERROR_CANCELLED = 1223）
            return Marshal.GetLastWin32Error() == 1223;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- 剪贴板（Win32 直接写，绕过 WPF 0.5 秒内部重试） ----------------
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint CF_HDROP = 15;

    /// <summary>
    /// 把一组路径写进系统剪贴板（CF_HDROP），返回 null 表示成功，否则返回错误信息。
    /// 用 Win32 API 直接写，避免 WPF Clipboard 在剪贴板被瞬时占用时内部阻塞约 0.5 秒导致 UI 卡顿；
    /// 这里用 10ms × 10 次短重试覆盖剪贴板管理器/输入法等造成的瞬时独占。
    /// </summary>
    public static string? SetClipboardFiles(IntPtr hwndOwner, string[] paths, bool cut)
    {
        IntPtr hDrop = IntPtr.Zero;
        IntPtr hEffect = IntPtr.Zero;

        try
        {
            // 1) 构造 CF_HDROP：DROPFILES 头(20 字节) + UTF-16 文件列表（\0 分隔，双 \0 结尾）
            var sb = new StringBuilder();
            foreach (var p in paths) sb.Append(p).Append('\0');
            sb.Append('\0');
            byte[] fileBytes = Encoding.Unicode.GetBytes(sb.ToString());
            int totalSize = 20 + fileBytes.Length;

            hDrop = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)totalSize);
            if (hDrop == IntPtr.Zero) return "内存分配失败";

            IntPtr pDrop = GlobalLock(hDrop);
            for (int i = 0; i < totalSize; i++) Marshal.WriteByte(pDrop, i, 0);
            Marshal.WriteInt32(pDrop, 0, 20);   // pFiles = 文件列表偏移
            Marshal.WriteInt32(pDrop, 16, 1);   // fWide = TRUE（宽字符）
            for (int i = 0; i < fileBytes.Length; i++) Marshal.WriteByte(pDrop, 20 + i, fileBytes[i]);
            GlobalUnlock(hDrop);

            // 2) 构造 Preferred DropEffect（DWORD：1 = 复制，2 = 移动）
            hEffect = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
            IntPtr pEffect = GlobalLock(hEffect);
            Marshal.WriteInt32(pEffect, 0, cut ? 2 : 1);
            GlobalUnlock(hEffect);

            uint cfEffect = RegisterClipboardFormat("Preferred DropEffect");

            // 3) 写入剪贴板，短重试
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(hwndOwner))
                {
                    try
                    {
                        EmptyClipboard();
                        SetClipboardData(CF_HDROP, hDrop);
                        SetClipboardData(cfEffect, hEffect);
                        // 成功后剪贴板拥有这两块内存，不能再释放
                        hDrop = IntPtr.Zero;
                        hEffect = IntPtr.Zero;
                        return null;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                System.Threading.Thread.Sleep(10);
            }

            return "剪贴板被其他程序占用";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (hDrop != IntPtr.Zero) GlobalFree(hDrop);
            if (hEffect != IntPtr.Zero) GlobalFree(hEffect);
        }
    }

    private const uint CF_UNICODETEXT = 13;

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    /// <summary>
    /// 退出前调用：仅当本进程窗口仍拥有剪贴板时清空它。
    /// 剪贴板 owner 是死窗口时，其他程序构建右键菜单（查询“粘贴”状态）
    /// 会等待 ~15-20 秒的 RPC 超时，表现为全系统右键卡死。
    /// 只动自己的所有权，不碰其他程序的剪贴板内容。
    /// </summary>
    public static void ClearClipboardIfOwner(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || GetClipboardOwner() != hwnd) return;
            for (int i = 0; i < 5; i++)
            {
                if (OpenClipboard(hwnd))
                {
                    try { EmptyClipboard(); } finally { CloseClipboard(); }
                    return;
                }
                System.Threading.Thread.Sleep(20);
            }
        }
        catch { /* 退出阶段尽力而为 */ }
    }

    /// <summary>把纯文本写进系统剪贴板（CF_UNICODETEXT），同样走 Win32 短重试，返回 null 表示成功。</summary>
    public static string? SetClipboardText(IntPtr hwndOwner, string text)
    {
        IntPtr hGlobal = IntPtr.Zero;
        try
        {
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
            if (hGlobal == IntPtr.Zero) return "内存分配失败";

            IntPtr p = GlobalLock(hGlobal);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            GlobalUnlock(hGlobal);

            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(hwndOwner))
                {
                    try
                    {
                        EmptyClipboard();
                        SetClipboardData(CF_UNICODETEXT, hGlobal);
                        hGlobal = IntPtr.Zero;   // 剪贴板拥有这块内存
                        return null;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                System.Threading.Thread.Sleep(10);
            }

            return "剪贴板被其他程序占用";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (hGlobal != IntPtr.Zero) GlobalFree(hGlobal);
        }
    }

    // ---------------- 深色标题栏 ----------------
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>
    /// 标题栏跟随应用主题：深/浅色模式 + 标题、文字、边框颜色。
    /// 不设置边框色时 Windows 会用系统强调色描边，和深色界面割裂。
    /// </summary>
    public static void UseDarkTitleBar(Window w, bool dark)
    {
        try
        {
            var helper = new WindowInteropHelper(w);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();
            IntPtr hwnd = helper.Handle;

            int value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref value, sizeof(int));

            // COLORREF = 0x00BBGGRR，与主题 BgBrush / TextBrush / LineBrush 对应
            int caption = dark ? unchecked((int)0x00191513) : unchecked((int)0x00F8F6F5);  // #131519 / #F5F6F8
            int text = dark ? unchecked((int)0x00F0EBE9) : unchecked((int)0x00261F1B);     // #E9EBF0 / #1B1F26
            int border = dark ? unchecked((int)0x0038302B) : unchecked((int)0x00ECE5E1);   // #2B3038 / #E1E5EC

            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));   // DWMWA_CAPTION_COLOR
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));      // DWMWA_TEXT_COLOR
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));    // DWMWA_BORDER_COLOR
        }
        catch
        {
            /* 旧系统忽略 */
        }
    }

    // ---------------- 圆角窗口（Windows 11） ----------------
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    /// <summary>
    /// 让窗口使用系统原生的圆角（Win11 22000+）；最大化 / 全屏时切回直角，
    /// 避免窗口贴满工作区后四角露出桌面。旧系统调用失败会自动忽略。
    /// </summary>
    public static void UseRoundedCorners(Window w, bool rounded)
    {
        try
        {
            var helper = new WindowInteropHelper(w);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

            int pref = rounded ? 2 : 1;   // DWMWCP_ROUND / DWMWCP_DONOTROUND
            DwmSetWindowAttribute(helper.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch
        {
            /* Windows 10 及更早系统忽略 */
        }
    }

    // ---------------- 自绘标题栏：最大化限制在工作区 ----------------
    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    /// <summary>
    /// 自绘标题栏 + WindowStyle=None 时，系统默认会把最大化窗口撑到显示器满屏（盖住任务栏、
    /// 四周各溢出约 8px）。这里把最大化尺寸约束到当前显示器工作区。
    /// </summary>
    public static void ConstrainMaximizeToWorkArea(Window w)
    {
        try
        {
            var helper = new WindowInteropHelper(w);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();
            if (HwndSource.FromHwnd(helper.Handle) is HwndSource src)
                src.AddHook(WorkAreaHook);
        }
        catch
        {
            /* 取不到句柄时忽略 */
        }
    }

    private static IntPtr WorkAreaHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        try
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
                mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
                mmi.ptMaxSize.X = info.rcWork.Right - info.rcWork.Left;
                mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcWork.Top;
                mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, mmi.ptMaxSize.X);
                mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, mmi.ptMaxSize.Y);
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
        }
        catch { }

        return IntPtr.Zero;
    }

    // ---------------- 系统属性对话框 ----------------
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType,
        string pszObjectName, string? pszPropertyPage);

    private const uint SHOP_FILEPATH = 0x2;

    /// <summary>打开 Windows 原生属性表（与资源管理器右键“属性”完全一致）。</summary>
    public static bool ShowProperties(Window owner, string path)
    {
        try
        {
            var helper = new WindowInteropHelper(owner);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();
            return SHObjectProperties(helper.Handle, SHOP_FILEPATH, path, null);
        }
        catch
        {
            return false;
        }
    }

    // ---------------- Shell 动词（以管理员身份运行 / 固定到开始菜单） ----------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string lpVerb;
        public string lpFile;
        public string lpParameters;
        public string lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    /// <summary>调用某个 shell 动词（runas / pintostartscreen / open 等）。</summary>
    public static bool InvokeVerb(string path, string verb)
    {
        try
        {
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = 0,
                lpVerb = verb,
                lpFile = path,
                nShow = 1, // SW_SHOWNORMAL
            };
            return ShellExecuteEx(ref info);
        }
        catch
        {
            return false;
        }
    }

    public static bool RunAs(string path) => InvokeVerb(path, "runas");

    public static bool PinToStart(string path) => InvokeVerb(path, "pintostartscreen");

    // ---------------- 文本解码（带系统代码页兜底，GBK 中文不乱码） ----------------
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte,
        [Out] char[]? lpWideCharStr, int cchWideChar);

    private const uint CP_ACP = 0;

    /// <summary>
    /// 系统真实 ANSI 代码页。app.manifest 里的 activeCodePage=UTF-8 会把进程的 CP_ACP
    /// 改成 65001，此时用 CP_ACP 回退会把 GBK 字节当 UTF-8 解成替换符；
    /// 直接读 NLS 注册表拿系统代码页（简体中文为 936），不受清单影响。
    /// </summary>
    private static readonly uint SystemAcp = ReadSystemAcp();

    private static uint ReadSystemAcp()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Nls\CodePage");
            if (key?.GetValue("ACP") is string s && uint.TryParse(s, out uint cp) && cp > 0)
                return cp;
        }
        catch
        {
            /* 读不到就退回 CP_ACP */
        }
        return CP_ACP;
    }

    /// <summary>解码字节；UTF-8 失败时回退到系统 ANSI 代码页（简体中文即 GBK）。</summary>
    public static string DecodeText(byte[] bytes, int count)
    {
        if (count <= 0) return "";

        // UTF-16 LE BOM（Windows 记事本保存中文的默认编码）
        if (count >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return System.Text.Encoding.Unicode.GetString(bytes, 2, count - 2);

        // UTF-16 BE BOM
        if (count >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, count - 2);

        // UTF-8 BOM
        if (count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return System.Text.Encoding.UTF8.GetString(bytes, 3, count - 3);

        // 先按 UTF-8 严格解码
        try
        {
            var strict = new System.Text.UTF8Encoding(false, true);
            return strict.GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException)
        {
            /* 不是合法 UTF-8，走系统代码页 */
        }

        try
        {
            int need = MultiByteToWideChar(SystemAcp, 0, bytes, count, null, 0);
            if (need <= 0) return System.Text.Encoding.UTF8.GetString(bytes, 0, count);
            var chars = new char[need];
            MultiByteToWideChar(SystemAcp, 0, bytes, count, chars, need);
            return new string(chars);
        }
        catch
        {
            return System.Text.Encoding.UTF8.GetString(bytes, 0, count);
        }
    }
}

/// <summary>按扩展名缓存系统图标与类型名称。一次目录枚举通常只有几十种扩展名。</summary>
internal static class IconCache
{
    private static readonly ConcurrentDictionary<string, ImageSource> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ImageSource Fallback = BuildFallback();

    private static ImageSource BuildFallback()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(46, 130, 140, 160)), null, new Rect(0, 0, 16, 16));
        }
        var bmp = new RenderTargetBitmap(16, 16, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }

    public static ImageSource Icon(bool isDir, string ext)
    {
        string key = isDir ? "dir" : (string.IsNullOrEmpty(ext) ? "file" : ext);
        return Icons.GetOrAdd(key, _ => Extract(isDir, ext));
    }

    public static string TypeName(bool isDir, string ext)
    {
        if (isDir) return "文件夹";
        if (string.IsNullOrEmpty(ext)) return "文件";
        return TypeNames.GetOrAdd(ext, k => QueryTypeName(k) ?? (k.ToUpperInvariant() + " 文件"));
    }

    private static string? QueryTypeName(string ext)
    {
        var shfi = new Native.SHFILEINFO();
        var res = Native.SHGetFileInfo("x." + ext, Native.FILE_ATTRIBUTE_NORMAL, ref shfi,
            (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_TYPENAME | Native.SHGFI_USEFILEATTRIBUTES);
        if (res == IntPtr.Zero) return null;
        return string.IsNullOrWhiteSpace(shfi.szTypeName) ? null : shfi.szTypeName;
    }

    private static ImageSource Extract(bool isDir, string ext)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            string path = isDir ? "folder" : "x." + ext;
            uint attr = isDir ? Native.FILE_ATTRIBUTE_DIRECTORY : Native.FILE_ATTRIBUTE_NORMAL;
            var shfi = new Native.SHFILEINFO();
            var res = Native.SHGetFileInfo(path, attr, ref shfi,
                (uint)Marshal.SizeOf<Native.SHFILEINFO>(),
                Native.SHGFI_ICON | Native.SHGFI_LARGEICON | Native.SHGFI_USEFILEATTRIBUTES);

            if (res == IntPtr.Zero || shfi.hIcon == IntPtr.Zero) return Fallback;
            hIcon = shfi.hIcon;

            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return Fallback;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) Native.DestroyIcon(hIcon);
        }
    }
}
