using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace FileFlow.Services;

/// <summary>
/// 弹出 Windows 原生右键菜单（含 7-Zip、WinRAR、杀毒、Git、SVN 等所有注册的 Shell 扩展）。
/// 通过 IContextMenu.QueryContextMenu + TrackPopupMenuEx + InvokeCommand 实现，
/// 与 Total Commander / Directory Opus 的做法一致。
/// </summary>
public static class SystemContextMenu
{
    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");

    private const uint CMF_NORMAL = 0x0000;
    private const uint CMF_EXTENDEDVERBS = 0x0100;   // 含"更多选项"扩展项
    private const uint CMF_CANRENAME = 0x0010;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const uint WM_NULL = 0x0000;

    /// <summary>要注入到原生菜单顶部的自定义项（纯文本，无图标）。</summary>
    public sealed record CustomMenuItem(string Label, Action Callback);

    /// <summary>
    /// 弹出系统右键菜单。返回是否执行了某个命令（用于决定是否刷新文件列表）。
    /// customItems 会插入到原生菜单最顶部，命令 ID 走 0x8000 以上的独立区间，不与原生项冲突。
    /// </summary>
    public static bool Show(IntPtr ownerHwnd, IReadOnlyList<string> paths,
        IReadOnlyList<CustomMenuItem>? customItems = null)
    {
        if (paths.Count == 0) return false;

        var clean = new List<string>();
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p)) clean.Add(p);
        if (clean.Count == 0) return false;

        try
        {
            return ShowCore(ownerHwnd, clean, customItems);
        }
        catch
        {
            return false;
        }
    }

    private static bool ShowCore(IntPtr ownerHwnd, IReadOnlyList<string> paths,
        IReadOnlyList<CustomMenuItem>? customItems)
    {
        // 1) 每个路径转绝对 PIDL，并绑定到父文件夹，取相对 PIDL
        var childPidls = new IntPtr[paths.Count];
        var absolutePidls = new List<IntPtr>(paths.Count);
        IShellFolder? parentFolder = null;

        for (int i = 0; i < paths.Count; i++)
        {
            IntPtr abs = ILCreateFromPath(paths[i]);
            if (abs == IntPtr.Zero) continue;
            absolutePidls.Add(abs);

            var iidShellFolder = IID_IShellFolder;
            int hr = SHBindToParent(abs, ref iidShellFolder, out var folder, out IntPtr child);
            if (hr != 0 || folder == null)
            {
                ILFree(abs);
                continue;
            }

            if (i == 0)
            {
                parentFolder = folder;
            }
            else if (parentFolder != null)
            {
                Marshal.ReleaseComObject(folder);
            }

            childPidls[i] = child;
        }

        if (parentFolder == null)
        {
            foreach (var p in absolutePidls) ILFree(p);
            return false;
        }

        // 2) 获取 IContextMenu
        int n = 0;
        var validChildren = new List<IntPtr>();
        for (int i = 0; i < childPidls.Length; i++)
            if (childPidls[i] != IntPtr.Zero) { validChildren.Add(childPidls[i]); n++; }

        if (n == 0)
        {
            Marshal.ReleaseComObject(parentFolder);
            foreach (var p in absolutePidls) ILFree(p);
            return false;
        }

        var iidContextMenu = IID_IContextMenu;
        int hrGet = parentFolder.GetUIObjectOf(ownerHwnd, (uint)n, validChildren.ToArray(),
            ref iidContextMenu, IntPtr.Zero, out IntPtr ctxMenuPtr);

        if (hrGet != 0 || ctxMenuPtr == IntPtr.Zero)
        {
            Marshal.ReleaseComObject(parentFolder);
            foreach (var p in absolutePidls) ILFree(p);
            // 注意：child PIDL 是绝对 PIDL 内部的一部分，随 absolutePidls 一起释放，不能单独 ILFree
            return false;
        }

        var ctxMenu = (IContextMenu)Marshal.GetObjectForIUnknown(ctxMenuPtr);
        Marshal.Release(ctxMenuPtr);   // RCW 已接管，释放原始指针引用，避免泄漏

        // 3) 构建弹出菜单
        IntPtr hmenu = CreatePopupMenu();
        if (hmenu == IntPtr.Zero)
        {
            Marshal.ReleaseComObject(ctxMenu);
            Marshal.ReleaseComObject(parentFolder);
            foreach (var p in absolutePidls) ILFree(p);
            // 注意：child PIDL 是绝对 PIDL 内部的一部分，随 absolutePidls 一起释放，不能单独 ILFree
            return false;
        }

        const uint idFirst = 1;
        uint result;
        try
        {
            result = ctxMenu.QueryContextMenu(hmenu, 0, idFirst, 0x7FFF,
                CMF_EXTENDEDVERBS | CMF_CANRENAME);
        }
        catch
        {
            DestroyMenu(hmenu);
            Marshal.ReleaseComObject(ctxMenu);
            Marshal.ReleaseComObject(parentFolder);
            foreach (var p in absolutePidls) ILFree(p);
            // 注意：child PIDL 是绝对 PIDL 内部的一部分，随 absolutePidls 一起释放，不能单独 ILFree
            return false;
        }

        if ((int)result <= 0)
        {
            DestroyMenu(hmenu);
            Marshal.ReleaseComObject(ctxMenu);
            Marshal.ReleaseComObject(parentFolder);
            foreach (var p in absolutePidls) ILFree(p);
            // 注意：child PIDL 是绝对 PIDL 内部的一部分，随 absolutePidls 一起释放，不能单独 ILFree
            return false;
        }

        // 3.5) 注入 FileFlow 自定义项到菜单顶部（命令 ID 用 0x8000 以上，与原生项 1..0x7FFF 不冲突）
        const uint customIdBase = 0x8000;
        var customCallbacks = new Dictionary<uint, Action>();
        if (customItems != null && customItems.Count > 0)
        {
            for (int i = 0; i < customItems.Count; i++)
            {
                uint cid = customIdBase + (uint)i;
                InsertMenu(hmenu, (uint)i, MF_BYPOSITION | MF_STRING, (UIntPtr)cid, customItems[i].Label);
                customCallbacks[cid] = customItems[i].Callback;
            }
            InsertMenu(hmenu, (uint)customItems.Count, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);
        }

        // 4) 在鼠标位置弹出
        GetCursorPos(out POINT pt);
        SetForegroundWindow(ownerHwnd);
        uint cmd = TrackPopupMenuEx(hmenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, ownerHwnd, IntPtr.Zero);
        PostMessage(ownerHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

        bool executed = false;

        // 5) 执行命令
        if (cmd != 0)
        {
            // 自定义项 → 直接回调；否则走 Shell InvokeCommand
            if (customCallbacks.TryGetValue(cmd, out var callback))
            {
                callback();
                executed = true;
            }
            else
            {
                int verbId = (int)cmd - (int)idFirst;
                var info = new CMINVOKECOMMANDINFO
                {
                    cbSize = Marshal.SizeOf(typeof(CMINVOKECOMMANDINFO)),
                    hwnd = ownerHwnd,
                    lpVerb = (IntPtr)verbId,
                    nShow = 1,   // SW_SHOWNORMAL
                };

                IntPtr pInfo = Marshal.AllocHGlobal(Marshal.SizeOf(info));
                try
                {
                    Marshal.StructureToPtr(info, pInfo, false);
                    ctxMenu.InvokeCommand(pInfo);
                    executed = true;
                }
                catch
                {
                    /* 命令执行失败（如用户取消），忽略 */
                }
                finally
                {
                    Marshal.FreeHGlobal(pInfo);
                }
            }
        }

        // 6) 清理
        DestroyMenu(hmenu);
        Marshal.ReleaseComObject(ctxMenu);
        Marshal.ReleaseComObject(parentFolder);
        foreach (var p in absolutePidls) ILFree(p);

        return executed;
    }

    // ============================================================ P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CMINVOKECOMMANDINFO
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, ref uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        void EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIDList);
        void BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        void BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        void CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        void CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        void GetAttributesOf(uint cidl, IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig]
        int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        void GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        void SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig]
        uint QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig]
        void InvokeCommand(IntPtr pici);
        [PreserveSig]
        void GetCommandString(uint idCmd, uint uType, IntPtr pReserved, [MarshalAs(UnmanagedType.LPStr)] StringBuilder pszName, uint cchMax);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPath(string pszPath);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IShellFolder ppv, out IntPtr ppidlLast);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool InsertMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    private const uint MF_BYPOSITION = 0x0400;
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
