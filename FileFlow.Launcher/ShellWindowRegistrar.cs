using System;
using System.Runtime.InteropServices;

namespace FileFlow.Launcher;

/// <summary>
/// 移植 Files 项目的 OpenInFolder（files-community/Files，MIT License）：
/// 把启动器的隐藏窗口伪注册为 IShellWindows 的浏览器窗口
/// （RegisterPending → Register → OnNavigate），让「打开文件所在位置」背后的
/// SHOpenFolderAndSelectItems 能立即探测到目标并投递选中项，而不是等待超时。
///
/// 槽位顺序与 exdisp.h 严格一致（get_Count 必须在最前）：
/// 1.52.1 曾把 get_Count 声明在末尾，导致 RegisterPending/Register/OnNavigate
/// 全部落到错误方法上，"hr=0 成功"实为假象——伪注册从未真正生效。
/// </summary>
internal static class ShellWindowRegistrar
{
    private static readonly Guid ShellWindowsClsid = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private const int SWC_BROWSER = 1;

    private static ShellWindowShim? _shim;
    private static IShellWindows? _shellWindows;
    private static int _pendingCookie;
    private static int _windowCookie;
    private static bool _registered;
    private static IntPtr _pidlVariant;
    private static IntPtr _emptyVariant;
    private static IntPtr _pidl;

    /// <summary>注册为指定文件夹的 shell 浏览器窗口；失败返回 false（不影响打开流程）。</summary>
    internal static bool Register(IntPtr hwnd, string folderPath)
    {
        try
        {
            if (SHParseDisplayName(folderPath, IntPtr.Zero, out _pidl, 0, out _) != 0 || _pidl == IntPtr.Zero)
            {
                Program.Log("shim: SHParseDisplayName failed");
                return false;
            }

            int size = ILGetSize(_pidl);
            _pidlVariant = Marshal.AllocHGlobal(32);
            _emptyVariant = Marshal.AllocHGlobal(32);
            ZeroMemory(_pidlVariant, 32);
            ZeroMemory(_emptyVariant, 32);

            int hr = InitVariantFromBuffer(_pidl, (uint)size, _pidlVariant);
            if (hr != 0)
            {
                Program.Log("shim: InitVariantFromBuffer 0x" + hr.ToString("X8"));
                return false;
            }

            _shim = new ShellWindowShim(hwnd, folderPath, _pidl);
            Type? clsidType = Type.GetTypeFromCLSID(ShellWindowsClsid, true);
            _shellWindows = (IShellWindows)Activator.CreateInstance(clsidType!)!;

            // 槽位自证：get_Count 应返回合理的窗口集合数
            int cntHr = _shellWindows.get_Count(out int swCount);
            Program.Log("shim: get_Count hr=0x" + cntHr.ToString("X8") + " count=" + swCount);

            Program.Log("shim: step1 creating dispatch");
            // punk 传 IDispatch 接口指针（与 Files 的 static_cast<IDispatch*>(this) 一致）
            IntPtr dispatch = Marshal.GetComInterfaceForObject(_shim, typeof(IDispatchNative));
            Program.Log("shim: step2 dispatch ok");
            try
            {
                // 与 Files 的 NotifyShellOfNavigation 顺序一致：
                // RegisterPending → Register → OnNavigate
                hr = _shellWindows.RegisterPending((int)GetCurrentThreadId(), _pidlVariant, _emptyVariant,
                    SWC_BROWSER, out _pendingCookie);
                // HRESULT 判断用 FAILED()（<0）：S_FALSE(1) 是合法返回，照 Files 的 RETURN_IF_FAILED 放行
                Program.Log("shim: RegisterPending hr=0x" + hr.ToString("X8") + " cookie=" + _pendingCookie);
                if (hr < 0) return false;

                hr = _shellWindows.Register(dispatch, (long)hwnd, SWC_BROWSER, out _windowCookie);
                Program.Log("shim: Register hr=0x" + hr.ToString("X8") + " cookie=" + _windowCookie);
                if (hr < 0)
                {
                    // 兜底：Register 失败时用 pending cookie 通知导航
                    int hr2 = _shellWindows.OnNavigate(_pendingCookie, _pidlVariant);
                    Program.Log("shim: OnNavigate(pending) hr=0x" + hr2.ToString("X8"));
                    _registered = hr2 >= 0;
                    return _registered;
                }

                hr = _shellWindows.OnNavigate(_windowCookie, _pidlVariant);
                Program.Log("shim: OnNavigate hr=0x" + hr.ToString("X8"));
                _registered = hr >= 0;
                return _registered;
            }
            finally
            {
                Marshal.Release(dispatch);
            }
        }
        catch (Exception ex)
        {
            Program.Log("shim: register exception " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    /// <summary>撤销 shell window 注册并释放资源。</summary>
    internal static void Revoke()
    {
        try
        {
            if (_shellWindows != null)
            {
                if (_registered) _shellWindows.Revoke(_windowCookie);
                if (_pendingCookie != 0 && _pendingCookie != _windowCookie) _shellWindows.Revoke(_pendingCookie);
                Program.Log("shim: revoked");
            }
        }
        catch (Exception ex) { Program.Log("shim: revoke exception " + ex.Message); }
        finally
        {
            _registered = false;
            _shellWindows = null;
            _shim = null;
            if (_pidlVariant != IntPtr.Zero) { VariantClear(_pidlVariant); Marshal.FreeHGlobal(_pidlVariant); _pidlVariant = IntPtr.Zero; }
            if (_emptyVariant != IntPtr.Zero) { VariantClear(_emptyVariant); Marshal.FreeHGlobal(_emptyVariant); _emptyVariant = IntPtr.Zero; }
            if (_pidl != IntPtr.Zero) { CoTaskMemFree(_pidl); _pidl = IntPtr.Zero; }
        }
    }

    /// <summary>「打开文件所在位置」场景下用户选中的项目路径（未选中为空）。</summary>
    internal static string GetResult() => _shim?.GetResult() ?? "";

    private static void ZeroMemory(IntPtr p, int size)
    {
        for (int i = 0; i < size; i += 8) Marshal.WriteInt64(p, i, 0);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int ILGetSize(IntPtr pidl);

    [DllImport("propsys.dll")]
    private static extern int InitVariantFromBuffer(IntPtr pv, uint cb, IntPtr pvar);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr pvarg);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}

// —— COM 接口声明（vtable 与系统头文件顺序一致，全部 PreserveSig 便于记录 HRESULT）——

[ComVisible(true), ComImport, Guid("00020400-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDispatchNative
{
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
    [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
    [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
        IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);
}

/// <summary>
/// IShellWindows：方法槽位必须与 exdisp.h 真实 vtable 一致（已用 Wine exdisp.idl 精确核对）：
/// get_Count → Item → _NewEnum → Register → RegisterPending → Revoke → OnNavigate →
/// OnActivated → FindWindowSW → OnCreated → ProcessAttachDetach。
/// 注意 FindWindowSW 在 OnActivated 之后、Register 在 FindWindowSW 之前——
/// 1.52.1 与初版 1.53.1 曾把 FindWindowSW 误排在 Register 前面，导致
/// RegisterPending 实际调到 Revoke（返回 S_FALSE + cookie=0）、Register 实际调到
/// RegisterPending（hwnd 被当 VARIANT* 解引用 → AccessViolation）。
/// </summary>
[ComVisible(true), ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellWindows
{
    [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
    [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);
    [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
        IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

    [PreserveSig] int get_Count(out int pCount);
    [PreserveSig] int Item(ref VARIANT index, out IntPtr ppid);
    [PreserveSig] int _NewEnum(out IntPtr ppunk);
    [PreserveSig] int Register(IntPtr punk, long hwnd, int swClass, out int plCookie);
    [PreserveSig] int RegisterPending(int lThreadId, IntPtr pvarloc, IntPtr pvarlocRoot, int swClass, out int plCookie);
    [PreserveSig] int Revoke(int lCookie);
    [PreserveSig] int OnNavigate(int lCookie, IntPtr pvarloc);
    [PreserveSig] int OnActivated(short lCookie, short fActive);
    [PreserveSig] int FindWindowSW(IntPtr pvarLoc, IntPtr pvarLocRoot, int swClass, out int phwnd,
        int swfwOptions, out IntPtr ppdispOut);
    [PreserveSig] int OnCreated(int lCookie, IntPtr punk);
}

[StructLayout(LayoutKind.Sequential)]
public struct VARIANT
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

[ComVisible(true), ComImport, Guid("EAB22AC1-30C1-11CF-A7EB-0000C05BAE0B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
public interface IWebBrowser : IDispatchNative
{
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
}

[ComVisible(true), ComImport, Guid("0002DF05-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
public interface IWebBrowserApp : IWebBrowser
{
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

[ComVisible(true), ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IServiceProviderNative
{
    [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
}

[ComVisible(true), ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleWindowNative
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp(int fEnterMode);
}

[ComVisible(true), ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellViewNative : IOleWindowNative
{
    [PreserveSig] int TranslateAccelerator(IntPtr pmsg);
    [PreserveSig] int EnableModeless(int fEnable);
    [PreserveSig] int UIActivate(uint uState);
    [PreserveSig] int Refresh();
    [PreserveSig] int CreateViewWindow(IntPtr psvPrevious, IntPtr pfs, IntPtr psb, IntPtr prcView, out IntPtr phWnd);
    [PreserveSig] int DestroyViewWindow();
    [PreserveSig] int GetCurrentInfo(IntPtr pfs);
    [PreserveSig] int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam);
    [PreserveSig] int SaveViewState();
    [PreserveSig] int SelectItem(IntPtr pidlItem, uint uFlags);
    [PreserveSig] int GetItemObject(uint uItem, ref Guid riid, out IntPtr ppv);
}

/// <summary>
/// 伪 shell 浏览器窗口（对照 Files 的 OpenInFolder）：实现
/// IUnknown / IDispatch / IWebBrowserApp / IServiceProvider / IOleWindow / IShellView
/// 的最小行为；「打开文件所在位置」的选中项经 IShellView::SelectItem 投递，
/// 其余一律 E_NOTIMPL。
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ShellWindowShim : IWebBrowserApp, IServiceProviderNative, IShellViewNative
{
    private const uint WM_CLOSE = 0x0010;
    private const uint SVSI_SELECT = 0x1;
    private const uint SVSI_FOCUSED = 0x2;
    private const uint SVSI_ENSUREVISIBLE = 0x10;
    private const uint SVSI_EDIT = 0x20;

    private readonly IntPtr _hwnd;
    private readonly string _folderPath;
    private readonly IntPtr _folderPidl;
    private string _selectedItem = "";

    internal ShellWindowShim(IntPtr hwnd, string folderPath, IntPtr folderPidl)
    {
        _hwnd = hwnd;
        _folderPath = folderPath;
        _folderPidl = folderPidl;
    }

    internal string GetResult() => _selectedItem;

    // —— IDispatch ——
    public int GetTypeInfoCount(out uint pctinfo) { pctinfo = 0; return 0; }
    public int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo) { ppTInfo = IntPtr.Zero; return unchecked((int)0x80004003); }
    public int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId) { return unchecked((int)0x80020006); }
    public int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
        IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr) { return unchecked((int)0x80020003); }

    // —— IWebBrowser ——
    public int GoBack() => ENotImpl;
    public int GoForward() => ENotImpl;
    public int GoHome() => ENotImpl;
    public int GoSearch() => ENotImpl;
    public int Navigate(IntPtr url, IntPtr flags, IntPtr targetFrameName, IntPtr postData, IntPtr headers) => ENotImpl;
    public int Refresh() => 0;
    public int Refresh2(IntPtr level) => 0;
    public int Stop() => 0;
    public int get_Application(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return ENotImpl; }
    public int get_Parent(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return ENotImpl; }
    public int get_Container(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return ENotImpl; }
    public int get_Document(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return ENotImpl; }
    public int get_TopLevelContainer(out short pBool) { pBool = 1; return 0; }
    public int get_Type(out IntPtr type) { type = Marshal.StringToBSTR("千奈资源管理喵"); return 0; }
    public int get_Left(out int value) { value = 0; return 0; }
    public int put_Left(int value) => 0;
    public int get_Top(out int value) { value = 0; return 0; }
    public int put_Top(int value) => 0;
    public int get_Width(out int value) { value = 0; return 0; }
    public int put_Width(int value) => 0;
    public int get_Height(out int value) { value = 0; return 0; }
    public int put_Height(int value) => 0;
    public int get_LocationName(out IntPtr locationName) { locationName = Marshal.StringToBSTR(_folderPath); return 0; }
    public int get_LocationURL(out IntPtr locationUrl) { locationUrl = Marshal.StringToBSTR(_folderPath); return 0; }
    public int get_Busy(out short pBool) { pBool = 0; return 0; }

    // —— IWebBrowserApp ——
    public int Quit()
    {
        // Shell 请求关闭伪窗口（与 Files 的 OpenInFolder::Quit 一致）
        PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        return 0;
    }
    public int ClientToWindow(ref int width, ref int height) => 0;
    public int PutProperty(IntPtr property, IntPtr value) => ENotImpl;
    public int GetProperty(IntPtr property, IntPtr value) { value = IntPtr.Zero; return ENotImpl; }
    public int get_Name(out IntPtr name) { name = Marshal.StringToBSTR("千奈资源管理喵"); return 0; }
    public int get_HWND(out IntPtr hwnd) { hwnd = _hwnd; return 0; }
    public int get_FullName(out IntPtr fullName) { fullName = IntPtr.Zero; return ENotImpl; }
    public int get_Path(out IntPtr path) { path = IntPtr.Zero; return ENotImpl; }
    public int get_Visible(out short value) { value = 0; return 0; }
    public int put_Visible(short value) => 0;
    public int get_StatusBar(out short value) { value = 0; return 0; }
    public int put_StatusBar(short value) => 0;
    public int get_StatusText(out IntPtr statusText) { statusText = IntPtr.Zero; return ENotImpl; }
    public int put_StatusText(IntPtr statusText) => 0;
    public int get_ToolBar(out int value) { value = 0; return 0; }
    public int put_ToolBar(int value) => 0;
    public int get_MenuBar(out short value) { value = 0; return 0; }
    public int put_MenuBar(short value) => 0;
    public int get_FullScreen(out short value) { value = 0; return 0; }
    public int put_FullScreen(short value) => 0;

    // —— IServiceProvider（照 Files 的 OpenInFolder::QueryService：转发为 QueryInterface）——
    public int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject)
    {
        IntPtr unk = Marshal.GetIUnknownForObject(this);
        try
        {
            return Marshal.QueryInterface(unk, ref riid, out ppvObject);
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    // —— IOleWindow ——
    public int GetWindow(out IntPtr phwnd) { phwnd = _hwnd; return _hwnd != IntPtr.Zero ? 0 : unchecked((int)0x80004005); }
    public int ContextSensitiveHelp(int fEnterMode) => ENotImpl;

    // —— IShellView（Refresh 与 IWebBrowser::Refresh 同签名，共用上面的一份实现）——
    public int TranslateAccelerator(IntPtr pmsg) => ENotImpl;
    public int EnableModeless(int fEnable) => 0;
    public int UIActivate(uint uState) => 0;
    public int CreateViewWindow(IntPtr psvPrevious, IntPtr pfs, IntPtr psb, IntPtr prcView, out IntPtr phWnd) { phWnd = IntPtr.Zero; return ENotImpl; }
    public int DestroyViewWindow() => 0;
    public int GetCurrentInfo(IntPtr pfs) { pfs = IntPtr.Zero; return 0; }
    public int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam) => ENotImpl;
    public int SaveViewState() => 0;

    public int SelectItem(IntPtr pidlItem, uint uFlags)
    {
        // 与 Files 的 OpenInFolder::SelectItem 一致：只响应显式选择
        if (pidlItem == IntPtr.Zero || (uFlags & (SVSI_SELECT | SVSI_FOCUSED | SVSI_ENSUREVISIBLE | SVSI_EDIT)) == 0)
            return 0;

        Program.Log("shim: SelectItem flags=0x" + uFlags.ToString("X"));
        string? item = GetSelectedItem(pidlItem);
        if (!string.IsNullOrEmpty(item))
        {
            _selectedItem = item;
            Program.Log("shim: selected item " + item);
            // 选中即完成：关闭伪窗口，让主泵退出并转发给主程序
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        return 0;
    }
    public int GetItemObject(uint uItem, ref Guid riid, out IntPtr ppv) { ppv = IntPtr.Zero; return unchecked((int)0x80004002); }

    /// <summary>ILCombine(文件夹 PIDL, 子项 PIDL) → SHCreateItemFromIDList → 桌面绝对解析名。</summary>
    private string? GetSelectedItem(IntPtr pidlItem)
    {
        try
        {
            if (_folderPidl == IntPtr.Zero) return null;
            IntPtr absolute = ILCombine(_folderPidl, pidlItem);
            if (absolute == IntPtr.Zero) return null;
            try
            {
                Guid shellItemIid = new("43826D1E-E718-42EE-BC55-A1E261C37BFE"); // IID_IShellItem
                if (SHCreateItemFromIDList(absolute, shellItemIid, out IntPtr item) != 0 || item == IntPtr.Zero)
                    return null;
                try
                {
                    var shellItem = (IShellItemMin)Marshal.GetObjectForIUnknown(item);
                    // SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000
                    if (shellItem.GetDisplayName(0x80028000, out IntPtr psz) == 0 && psz != IntPtr.Zero)
                    {
                        string name = Marshal.PtrToStringUni(psz) ?? "";
                        Marshal.FreeCoTaskMem(psz);
                        return name.Length > 0 ? name : null;
                    }
                }
                finally
                {
                    Marshal.Release(item);
                }
            }
            finally
            {
                CoTaskMemFree(absolute);
            }
        }
        catch (Exception ex)
        {
            Program.Log("shim: GetSelectedItem exception " + ex.Message);
        }
        return null;
    }

    private const int ENotImpl = unchecked((int)0x80004001);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(IntPtr pidl, Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}

/// <summary>IShellItem 的最小调用封装（GetDisplayName）。</summary>
[ComVisible(true), ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemMin
{
    [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetParent(out IntPtr ppsi);
    [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
    [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
    [PreserveSig] int Compare(IntPtr psi, uint hint);
}
