using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FileFlow.Tests;

/// <summary>
/// 测试辅助：弹出一个基于 IFileDialog（FOS_PICKFOLDERS）的「选择文件夹」对话框，
/// 用于验证系统对话框接管在文件夹模式下的识别与回填。只在测试进程里运行。
/// 传入 addCustomControl 时会给对话框追加一个可见复选框，模拟 Office 等应用的自定义控件。
/// </summary>
internal static class FolderDialogHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int BS_AUTOCHECKBOX = 0x00000003;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public int message;
        public IntPtr wParam;
        public IntPtr lParam;
        public int time;
        public int x;
        public int y;
    }

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    public static int Run(string title, string resultPath, bool addCustomControl)
    {
        int code = 0;
        var thread = new Thread(() =>
        {
            try
            {
                if (addCustomControl) AddCustomControlAsync(resultPath, title);

                var dialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = title,
                    Multiselect = false,
                };
                bool? ok = dialog.ShowDialog();
                string text = ok == true ? "OK|" + dialog.FolderName : "Cancel|";
                File.WriteAllText(resultPath, text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                File.WriteAllText(resultPath, "ERR|" + ex.Message, new UTF8Encoding(false));
                code = 1;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return code;
    }

    private static void AddCustomControlAsync(string markerPath, string title)
    {
        var worker = new Thread(() =>
        {
            for (int i = 0; i < 800; i++)
            {
                Thread.Sleep(15);
                IntPtr dialog = FindDialog((uint)Environment.ProcessId, title);
                if (dialog == IntPtr.Zero) continue;

                IntPtr check = CreateWindowExW(0, "Button", "保存缩略图",
                    WS_CHILD | WS_VISIBLE | BS_AUTOCHECKBOX,
                    24, 24, 150, 26, dialog, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

                if (check != IntPtr.Zero)
                {
                    File.WriteAllText(markerPath + ".marker", "added", new UTF8Encoding(false));

                    // 控件属于本线程，必须泵消息，接管方才能读到按钮文字
                    while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref msg);
                        DispatchMessage(ref msg);
                    }
                    return;
                }
            }
        })
        {
            IsBackground = true,
        };
        worker.Start();
    }

    private static IntPtr FindDialog(uint pid, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint p);
            if (p != pid || !IsWindowVisible(hwnd)) return true;

            var cls = new StringBuilder(64);
            GetClassNameW(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "#32770") return true;

            var text = new StringBuilder(256);
            GetWindowTextW(hwnd, text, text.Capacity);
            if (title.Length > 0 && !text.ToString().Contains(title, StringComparison.OrdinalIgnoreCase))
                return true;

            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
