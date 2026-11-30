using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;

namespace FileFlow.Services;

public enum TakeoverKind { File, Folder }

public sealed class TakeoverRequest
{
    public IntPtr Dialog { get; init; }
    public TakeoverKind Kind { get; init; }
    public string Title { get; init; } = "";

    /// <summary>原对话框的屏幕位置（物理像素），用于把接管窗口放到同一位置。</summary>
    public Rect Bounds { get; init; } = Rect.Empty;

    /// <summary>原对话框「文件名」框里已有的文字（另存为时常见）。</summary>
    public string InitialFileName { get; init; } = "";

    /// <summary>是否为「另存为 / 保存」对话框（由原对话框的默认按钮判断）。</summary>
    public bool IsSave { get; init; }

    /// <summary>可选的文件类型（取自原对话框的当前类型 + 所有文件）。</summary>
    public IReadOnlyList<string> FileTypes { get; init; } = Array.Empty<string>();

    /// <summary>原对话框当前所在的文件夹（读地址栏，失败为空）。</summary>
    public string InitialDirectory { get; init; } = "";

    /// <summary>原对话框是否允许一次选择多个文件（UIA 读取文件列表的 CanSelectMultiple）。</summary>
    public bool MultiSelect { get; init; }
}

/// <summary>
/// 系统文件对话框接管（窗口层面，不注入 DLL）。
/// 监听全系统窗口创建；识别到标准「打开 / 保存 / 选择文件夹」对话框时，
/// 先把它隐藏，交给本程序的独立选择窗口，选好路径后回填并确认。
/// 失败或取消时原对话框会原样显示，系统行为不受影响。
///
/// 所有会阻塞的跨进程操作（ShowWindow / SendMessage / UI Automation）都改成了
/// 异步或带超时的形式，绝不在界面线程上无限等待，避免来源程序卡住时带死本程序。
/// </summary>
public static class DialogTakeover
{
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    // 常见文件对话框的控件 id
    private const int CmbFileType = 1136;   // 文件类型下拉框
    private const int CmbFileName = 1148;   // 文件名组合框
    private const int EdtFileName = 1152;   // 传统样式的文件名编辑框

    private static readonly object Gate = new();
    private static IntPtr _hook;
    private static WinEventDelegate? _proc;      // 必须保留引用，否则被 GC 回收
    private static readonly HashSet<IntPtr> Seen = new();
    private static TakeoverRequest? _pending;
    private static int _uiaBusy;                 // UIA 兜底同一时刻只跑一个，卡住就不再排队

    public static bool Enabled { get; private set; }
    public static int HandledCount { get; private set; }
    public static string LastError { get; private set; } = "";

    /// <summary>识别到可接管对话框时触发（在 UI 线程）。</summary>
    public static event Action<TakeoverRequest>? Requested;

    public static void Start()
    {
        if (Enabled) return;
        Enabled = true;
        HandledCount = 0;
        LastError = "";
        _uiaBusy = 0;
        Seen.Clear();

        _proc = OnWinEvent;
        _hook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW,
            IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        if (_hook == IntPtr.Zero)
        {
            Enabled = false;
            LastError = "安装窗口监听失败（SetWinEventHook 返回空）";
        }
    }

    /// <summary>停止接管，并把当前被隐藏的对话框恢复成原生状态。</summary>
    public static void Stop()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }

        Cancel();
        _proc = null;
        Enabled = false;
        Seen.Clear();
    }

    /// <summary>用户选定了路径：回填到原对话框并确认。可能较慢，应在后台线程调用。</summary>
    /// <param name="acceptOverwrite">用户已确认覆盖时自动确认原生的「确认另存为」提示。</param>
    public static bool Complete(string path, bool acceptOverwrite = false)
    {
        TakeoverRequest? req;
        lock (Gate)
        {
            req = _pending;
            _pending = null;
        }

        if (req == null)
        {
            LastError = "没有待回填的对话框";
            return false;
        }

        if (!IsWindow(req.Dialog))
        {
            LastError = "原对话框已经关闭，无法回填";
            return false;
        }

        Log($"complete path='{path}' dialog={req.Dialog} title='{req.Title}'");

        if (SetFileName(req.Dialog, path))
        {
            PressConfirm(req.Dialog);

            // 另存为覆盖已存在文件时，原生会再弹「确认另存为」（实测约 2.5s 后出现）。
            // 用户已在接管窗口确认过覆盖，这里自动确认该提示并继续等主对话框关闭。
            int wait = req.IsSave ? 8000 : 2500;
            bool closed = WaitClosedOrAcceptOverwrite(req.Dialog, wait, acceptOverwrite, out bool restoreNative);
            if (closed) return MarkDone();
            if (restoreNative)
            {
                LastError = "文件已存在，已恢复原生对话框";
                ShowNative(req.Dialog);
                return false;
            }

            // 兜底 1：直接让对话框处理「确定」命令
            PostMessage(req.Dialog, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero);
            if (WaitClosed(req.Dialog, 1200))
                return MarkDone();

            // 兜底 2：UI Automation 点默认按钮（带超时，卡住就放弃）
            if (RunUiaWithTimeout(() => UiaInvokeDefault(req.Dialog), 1500)
                && WaitClosed(req.Dialog, 1200))
                return MarkDone();
        }

        Log("complete failed, restoring native");
        LastError = "回填失败，已恢复原生对话框";
        ShowNative(req.Dialog);
        return false;
    }

    /// <summary>取消本次接管：原对话框原样显示。</summary>
    public static void Cancel()
    {
        TakeoverRequest? req;
        lock (Gate)
        {
            req = _pending;
            _pending = null;
        }

        if (req != null && IsWindow(req.Dialog))
            ShowNative(req.Dialog);
    }

    /// <summary>
    /// 模拟原生「取消 / 关闭窗口」：让来源程序的对话框返回取消并销毁，
    /// 而不是把原生对话框还回去。
    /// </summary>
    public static void CancelDialog()
    {
        TakeoverRequest? req;
        lock (Gate)
        {
            req = _pending;
            _pending = null;
        }

        if (req == null || !IsWindow(req.Dialog)) return;

        PostMessage(req.Dialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Log($"cancel dialog hwnd={req.Dialog}");
    }

    /// <summary>当前是否有一个被隐藏、等待回填的对话框。</summary>
    public static bool HasPending
    {
        get { lock (Gate) return _pending != null; }
    }

    /// <summary>被接管的原对话框是否仍然存在（来源程序自己取消时会被销毁）。</summary>
    public static bool IsPendingDialogAlive
    {
        get
        {
            lock (Gate)
                return _pending != null && IsWindow(_pending.Dialog);
        }
    }

    private static bool MarkDone()
    {
        HandledCount++;
        LastError = "";
        return true;
    }

    // ============================================================ 监听

    private static void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd,
        int idObject, int idChild, uint threadId, uint time)
    {
        if (!Enabled || hwnd == IntPtr.Zero) return;
        if (idObject != 0 || idChild != 0) return;          // 只关心窗口本身
        if (HasPending) return;
        if (GetClassName(hwnd) != "#32770") return;         // 只有标准对话框才值得排队
        if (Seen.Contains(hwnd)) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        // 对话框刚创建时控件还没建好，交给重试循环再确认
        dispatcher.BeginInvoke(new Action(() => _ = TryTakeOverLoopAsync(hwnd)),
            DispatcherPriority.Normal);
    }

    private static async Task TryTakeOverLoopAsync(IntPtr hwnd)
    {
        for (int attempt = 0; attempt < 14; attempt++)
        {
            if (!Enabled || HasPending) return;
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd)) return;
            if (GetClassName(hwnd) != "#32770") return;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return;
            if (!CanTouch(pid)) return;                     // 对方提权而我们没有

            bool hasField = HasFileDialogField(hwnd);
            if (!hasField && HasDescendantClass(hwnd, "DirectUIHWND"))
            {
                // TaskDialog 等也有 DirectUIHWND，用 UIA 确认「文件名」字段确实存在
                bool confirmed = await Task.Run(
                    () => RunUiaWithTimeout(() => UiaConfirmFileNameField(hwnd), 1200));
                if (!confirmed)
                {
                    Seen.Add(hwnd);
                    return;
                }
                hasField = true;
            }

            if (!hasField)
            {
                // 控件可能还没建好（保存对话框常见），继续等，不要过早放弃
                await Task.Delay(150);
                continue;
            }

            string title = GetWindowTitle(hwnd);
            // 有些应用不设标题，但仍是标准文件对话框；接管窗口里用通用标题即可
            TakeOver(hwnd, title);
            return;
        }

        Seen.Add(hwnd);   // 一直没出现文件对话框特征，判定不是
    }

    private static void TakeOver(IntPtr hwnd, string title)
    {
        try
        {
            bool folder = DetectFolder(hwnd, title);
            if (string.IsNullOrWhiteSpace(title))
                title = folder ? "选择文件夹" : "打开";
            string initialName = ReadFileName(hwnd);
            string okText = ReadText(GetDlgItem(hwnd, IDOK));
            bool save = ContainsAny(okText, "保存", "存为", "Save");
            bool multi = !folder && !save && DetectMultiSelect(hwnd);

            // 原对话框的「文件类型」列表（隐藏后就跨进程读不到了，先读）
            var types = new List<string>();
            if (!folder)
            {
                string typeText = ReadFileTypeText(hwnd);
                types = ReadAllFileTypes(hwnd, typeText);
            }

            string initialDir = ReadAddressBar(hwnd);
            GetWindowRect(hwnd, out RECT rect);
            Log($"takeover hwnd={hwnd} title='{title}' folder={folder} save={save} multi={multi} ok='{okText}' initial='{initialName}' dir='{initialDir}' types='{string.Join("|", types)}'");

            var request = new TakeoverRequest
            {
                Dialog = hwnd,
                Kind = folder ? TakeoverKind.Folder : TakeoverKind.File,
                Title = title,
                Bounds = new Rect(rect.Left, rect.Top,
                    Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top)),
                InitialFileName = initialName,
                IsSave = save,
                MultiSelect = multi,
                FileTypes = types,
                InitialDirectory = initialDir,
            };

            // 没有订阅者（主窗口未准备好）时保持原生：绝不能把对话框藏了却没人显示接管窗口
            var handler = Requested;
            if (handler == null)
            {
                Log($"no subscriber, keep native hwnd={hwnd}");
                return;
            }

            lock (Gate)
            {
                if (_pending != null) return;   // 已有别的接管，这个保持原生
                _pending = request;
            }

            Seen.Add(hwnd);
            try
            {
                // 先让接管窗口出现在原对话框的位置，再把原对话框隐藏，
                // 避免中间出现「原生消失、接管窗口还没出来」的空白。
                handler(request);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }

            // 只有仍然由我们持有时才隐藏；窗口创建失败时 MainWindow 已取消接管，对话框应保持原生
            if (HasPending && IsWindow(hwnd))
                ShowWindowAsync(hwnd, SW_HIDE);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    /// <summary>打开文件对话框是否支持多选：读取文件列表的 SelectionPattern.CanSelectMultiple。</summary>
    private static bool DetectMultiSelect(IntPtr dlg)
    {
        bool multi = false;
        RunUiaWithTimeout(() =>
        {
            try
            {
                var root = AutomationElement.FromHandle(dlg);
                if (root == null) return false;

                var lists = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List));
                foreach (AutomationElement list in lists)
                {
                    try
                    {
                        if (list.TryGetCurrentPattern(SelectionPattern.Pattern, out object pattern)
                            && ((SelectionPattern)pattern).Current.CanSelectMultiple)
                        {
                            multi = true;
                            return true;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }, 900);
        return multi;
    }

    /// <summary>判断是「选择文件夹」还是「打开 / 保存」：标题与默认按钮文字最可靠，其次看控件。</summary>
    private static bool DetectFolder(IntPtr dlg, string title)
    {
        if (ContainsAny(title, "文件夹", "目录", "Folder", "Directory")) return true;
        if (ContainsAny(title, "打开", "保存", "存为", "Open", "Save")) return false;

        // 自定义标题时看默认按钮（「选择文件夹」/「打开」/「保存」）
        string okText = ReadText(GetDlgItem(dlg, IDOK));
        if (okText.Length > 0)
        {
            if (ContainsAny(okText, "文件夹", "目录", "Folder", "Directory")) return true;
            if (ContainsAny(okText, "打开", "保存", "存为", "Open", "Save")) return false;
        }

        IntPtr fileType = GetDlgItem(dlg, CmbFileType);
        IntPtr nameBox = GetDlgItem(dlg, CmbFileName);
        if (fileType == IntPtr.Zero && nameBox != IntPtr.Zero && !IsWindowVisible(nameBox))
            return true;      // 文件名框存在但被隐藏，是选择文件夹对话框
        return fileType == IntPtr.Zero;
    }

    private static bool ContainsAny(string text, params string[] words)
        => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static bool HasFileDialogField(IntPtr dlg)
    {
        if (GetDlgItem(dlg, CmbFileName) != IntPtr.Zero) return true;
        if (GetDlgItem(dlg, EdtFileName) != IntPtr.Zero) return true;
        if (GetDlgItem(dlg, CmbFileType) != IntPtr.Zero) return true;
        return HasDescendantClass(dlg, "ComboBoxEx32") || HasDescendantClass(dlg, "ComboBox");
    }

    /// <summary>对方进程权限比我们高时，跨进程操作会被 UIPI 拦截，直接放行不接管。</summary>
    private static bool CanTouch(uint pid)
    {
        IntPtr proc = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (proc == IntPtr.Zero) return false;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(proc, 0x0008 /*TOKEN_QUERY*/, out token)) return false;
            int size = sizeof(int);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 20 /*TokenElevation*/, buffer, size, out _)) return false;
                bool targetElevated = Marshal.ReadInt32(buffer) != 0;
                if (!targetElevated) return true;
                return IsSelfElevated();
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(proc);
        }
    }

    private static bool IsSelfElevated()
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out token)) return false;
            var buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!GetTokenInformation(token, 20, buffer, sizeof(int), out _)) return false;
                return Marshal.ReadInt32(buffer) != 0;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    // ============================================================ 回填

    private static bool SetFileName(IntPtr dlg, string path)
    {
        var candidates = FindFileNameCandidates(dlg);
        foreach (IntPtr c in candidates)
            Log($"candidate hwnd={c} width={Width(c)} text='{ReadText(c)}'");

        foreach (IntPtr edit in candidates)
        {
            bool sent = TrySetText(edit, path);
            string back = ReadText(edit);
            Log($"set hwnd={edit} sent={sent} back='{back}'");
            if (sent && (back.Length == 0 || back.Equals(path, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        // Win32 找不到编辑框时用 UIA（后台 STA 线程 + 超时，不会卡界面）
        bool ok = RunUiaWithTimeout(() => UiaSetFileName(dlg, path), 2500);
        Log("uia fallback=" + ok);
        return ok;
    }

    private static bool TrySetText(IntPtr h, string text)
    {
        try
        {
            IntPtr res = SendMessageTimeoutStr(h, WM_SETTEXT, IntPtr.Zero, text,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, 1500, out _);
            return res != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadText(IntPtr h)
    {
        if (h == IntPtr.Zero) return "";
        var sb = new StringBuilder(1024);
        try
        {
            IntPtr res = SendMessageTimeoutText(h, WM_GETTEXT, (IntPtr)sb.Capacity, sb,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, 300, out _);
            return res == IntPtr.Zero ? "" : sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 找文件名编辑框。不同版本/不同框架的对话框结构差别很大：
    /// 老式是 1152 编辑框，Vista 之后是 1148 组合框，
    /// 而 WinForms 的另存为对话框连 1148 都没有，只有 ComboBox + 内部 Edit(1001)。
    /// 这里把所有候选按宽度从大到小排好（文件名框最宽）。
    /// </summary>
    private static List<IntPtr> FindFileNameCandidates(IntPtr dlg)
    {
        var list = new List<IntPtr>();

        AddComboEdit(list, GetDlgItem(dlg, CmbFileName));
        IntPtr legacy = GetDlgItem(dlg, EdtFileName);
        if (legacy != IntPtr.Zero && GetClassName(legacy) == "Edit") list.Add(legacy);

        // 对话框已被隐藏，不能用 IsWindowVisible 过滤（父窗口隐藏会连带子窗口）；
        // 用控件样式区分：文件名框可编辑，文件类型框是只读的。
        CollectComboEdits(dlg, list, skipReadOnly: true);
        if (list.Count == 0) CollectComboEdits(dlg, list, skipReadOnly: false);

        if (list.Count == 0)
        {
            IntPtr edit = FindChildEdit(dlg);
            if (edit != IntPtr.Zero) list.Add(edit);
        }

        list.Sort((a, b) => Width(b).CompareTo(Width(a)));
        return list;
    }

    private static void CollectComboEdits(IntPtr dlg, List<IntPtr> list, bool skipReadOnly)
    {
        EnumChildWindows(dlg, (h, _) =>
        {
            if (GetClassName(h) != "Edit") return true;
            if (GetDlgCtrlID(h) != 1001) return true;   // 组合框内部的编辑框

            if (skipReadOnly)
            {
                int style = GetWindowLong32(h, GWL_STYLE);
                if ((style & ES_READONLY) != 0) return true;
            }

            if (!list.Contains(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);
    }

    private static void AddComboEdit(List<IntPtr> list, IntPtr combo)
    {
        if (combo == IntPtr.Zero) return;
        if (GetClassName(combo) == "Edit")
        {
            list.Add(combo);
            return;
        }

        IntPtr edit = FindWindowEx(combo, IntPtr.Zero, "Edit", null);
        if (edit == IntPtr.Zero)
        {
            IntPtr inner = FindWindowEx(combo, IntPtr.Zero, "ComboBox", null);
            if (inner != IntPtr.Zero)
                edit = FindWindowEx(inner, IntPtr.Zero, "Edit", null);
        }
        if (edit != IntPtr.Zero) list.Add(edit);
    }

    private static int Width(IntPtr h)
    {
        return GetWindowRect(h, out RECT rect) ? rect.Right - rect.Left : 0;
    }

    /// <summary>读取文件名框里已有的文字（先于隐藏读取，避免隐藏窗口读不到）。</summary>
    private static string ReadFileName(IntPtr dlg)
    {
        foreach (IntPtr edit in FindFileNameCandidates(dlg))
        {
            string text = ReadText(edit);
            if (text.Length > 0) return text;
        }
        return "";
    }

    /// <summary>
    /// 原对话框「文件类型」下拉框的当前文字。
    /// 该组合框没有子编辑框，借此与文件名组合框、地址栏组合框区分。
    /// </summary>
    private static string ReadFileTypeText(IntPtr dlg)
    {
        string found = "";
        EnumChildWindows(dlg, (h, _) =>
        {
            if (GetClassName(h) != "ComboBox") return true;
            if (HasChildEdit(h)) return true;

            string text = ReadText(h).Trim();
            if (text.Length == 0) return true;

            found = text;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static bool HasChildEdit(IntPtr combo)
    {
        bool has = false;
        EnumChildWindows(combo, (h, _) =>
        {
            if (GetClassName(h) != "Edit") return true;
            has = true;
            return false;
        }, IntPtr.Zero);
        return has;
    }

    /// <summary>
    /// 读取原对话框「文件类型 / 保存类型」下拉里的全部选项。
    /// 组合框本身不暴露项列表，但下拉列表窗口 ComboLBox 可以通过 MSAA 读到。
    /// </summary>
    private static List<string> ReadAllFileTypes(IntPtr dlg, string currentType)
    {
        var result = new List<string>();
        if (currentType.Length > 0) result.Add(currentType);

        GetWindowThreadProcessId(dlg, out uint pid);

        List<string>? matched = null;
        for (int attempt = 0; attempt < 4 && matched == null; attempt++)
        {
            var boxes = new List<IntPtr>();
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint p);
                if (p != pid) return true;
                if (GetClassName(h) != "ComboLBox") return true;
                boxes.Add(h);
                return true;
            }, IntPtr.Zero);

            if (boxes.Count == 0)
            {
                Thread.Sleep(120);      // 下拉列表可能还没建好
                continue;
            }

            Log($"type boxes={boxes.Count} attempt={attempt}");
            RunUiaWithTimeout(() =>
            {
                foreach (var box in boxes)
                {
                    var items = ReadAccessibleItems(box);
                    if (items.Count == 0) continue;

                    // 文件名历史 / 地址历史不是筛选器，用「当前类型」认领正确的那一个
                    if (currentType.Length > 0
                        && !items.Any(x => x.Equals(currentType, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    matched = items;
                    return true;
                }
                return false;
            }, 800);

            if (matched == null) Thread.Sleep(120);
        }

        if (matched != null)
        {
            foreach (var item in matched)
                if (!result.Contains(item, StringComparer.OrdinalIgnoreCase))
                    result.Add(item);
        }

        if (!result.Any(t => t.Contains("(*.*)"))) result.Add("所有文件 (*.*)");
        return result;
    }

    private static List<string> ReadAccessibleItems(IntPtr hwnd)
    {
        var items = new List<string>();
        try
        {
            Guid iid = AccessibleIid;
            int hr = AccessibleObjectFromWindow(hwnd, 0xFFFFFFFC /*OBJID_CLIENT*/, ref iid,
                out IAccessible? acc);
            if (hr != 0 || acc == null)
            {
                Log($"msaa hwnd={hwnd} hr={hr} acc={(acc == null ? "null" : "ok")}");
                return items;
            }

            int count = acc.accChildCount;
            Log($"msaa hwnd={hwnd} count={count}");
            for (int i = 1; i <= count; i++)
            {
                try
                {
                    string? name = acc[i];
                    if (!string.IsNullOrWhiteSpace(name)) items.Add(name.Trim());
                }
                catch (Exception ex)
                {
                    Log($"msaa item {i} err={ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"msaa hwnd={hwnd} ex={ex.Message}");
        }
        return items;
    }

    /// <summary>
    /// 读原对话框地址栏里的当前文件夹。地址工具栏的文字形如「地址: C:\Windows」，
    /// 从中取出盘符 / UNC 开头的路径。
    /// </summary>
    private static string ReadAddressBar(IntPtr dlg)
    {
        string found = "";
        EnumChildWindows(dlg, (h, _) =>
        {
            if (GetClassName(h) != "ToolbarWindow32") return true;
            if (GetDlgCtrlID(h) != 1001) return true;

            string text = ReadText(h);
            var match = Regex.Match(text, @"([A-Za-z]:\\[^""]*|\\\\[^""]+)");
            if (!match.Success) return true;

            string path = match.Groups[1].Value.Trim();
            if (path.Length == 0) return true;

            found = path;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static void PressConfirm(IntPtr dlg)
    {
        IntPtr ok = GetDlgItem(dlg, IDOK);
        Log($"press confirm ok={ok}");
        if (ok != IntPtr.Zero)
        {
            try
            {
                SendMessageTimeoutPtr(ok, BM_CLICK, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG | SMTO_BLOCK, 1200, out _);
                return;
            }
            catch { }
        }
        PostMessage(dlg, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero);
    }

    /// <summary>等对话框关闭（带超时）。调用方在后台线程。</summary>
    private static bool WaitClosed(IntPtr dlg, int timeoutMs)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            if (!IsWindow(dlg)) return true;
            Thread.Sleep(100);
            waited += 100;
        }
        return !IsWindow(dlg);
    }

    /// <summary>
    /// 等主对话框关闭；期间若出现原生「确认另存为」提示，则在用户已确认覆盖时自动点「是」。
    /// </summary>
    private static bool WaitClosedOrAcceptOverwrite(IntPtr dlg, int timeoutMs,
        bool acceptOverwrite, out bool restoreNative)
    {
        restoreNative = false;
        var checkedPrompts = new HashSet<IntPtr>();
        int waited = 0;

        while (waited < timeoutMs)
        {
            if (!IsWindow(dlg)) return true;

            IntPtr prompt = FindNewProcessDialog(dlg, checkedPrompts);
            if (prompt != IntPtr.Zero)
            {
                bool overwrite = IsOverwritePrompt(prompt);
                Log($"prompt hwnd={prompt} overwrite={overwrite} accept={acceptOverwrite}");

                if (overwrite)
                {
                    if (!acceptOverwrite)
                    {
                        // 用户还没确认覆盖：把原生提示交还给用户
                        restoreNative = true;
                        return false;
                    }

                    Log(AcceptOverwritePrompt(prompt)
                        ? "overwrite accepted"
                        : "overwrite accept failed");
                }
            }

            Thread.Sleep(100);
            waited += 100;
        }
        return !IsWindow(dlg);
    }

    /// <summary>找同一进程里新出现的顶层 #32770（排除主对话框）。</summary>
    private static IntPtr FindNewProcessDialog(IntPtr dlg, HashSet<IntPtr> seen)
    {
        GetWindowThreadProcessId(dlg, out uint pid);
        IntPtr found = IntPtr.Zero;

        EnumWindows((h, _) =>
        {
            if (h == dlg || seen.Contains(h)) return true;
            GetWindowThreadProcessId(h, out uint p);
            if (p != pid) return true;
            if (GetClassName(h) != "#32770") return true;
            if (!IsWindowVisible(h)) return true;
            found = h;
            return false;
        }, IntPtr.Zero);

        if (found != IntPtr.Zero) seen.Add(found);
        return found;
    }

    /// <summary>判断新弹出的窗口是否为「文件已存在，是否替换」确认框。</summary>
    private static bool IsOverwritePrompt(IntPtr hwnd)
    {
        string title = GetWindowTitle(hwnd);
        string text = title;
        bool hasYes = false;

        RunUiaWithTimeout(() =>
        {
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return false;

                var texts = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                foreach (AutomationElement e in texts)
                {
                    try { text += " " + (e.Current.Name ?? ""); } catch { }
                }

                var buttons = root.FindAll(TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane)));
                foreach (AutomationElement e in buttons)
                {
                    string id = "", name = "";
                    try { id = e.Current.AutomationId ?? ""; name = e.Current.Name ?? ""; } catch { }
                    if (id == "CommandButton_6"
                        || name.StartsWith("是")
                        || name.StartsWith("Yes", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("&Yes", StringComparison.OrdinalIgnoreCase))
                    {
                        hasYes = true;
                        break;
                    }
                }
                return hasYes;
            }
            catch { return false; }
        }, 900);

        if (!hasYes)
        {
            // 传统 MessageBox：是按钮是真实子窗口
            hasYes = ReadText(GetDlgItem(hwnd, IDYES)).Length > 0;
        }
        if (!hasYes) return false;

        if (ContainsAny(text, "已存在", "替换", "覆盖",
                "already exists", "replace", "overwrite"))
            return true;

        // 本地化的「确认另存为 / Confirm Save As」标题
        return ContainsAny(title, "确认", "Confirm")
               && ContainsAny(title, "另存", "Save");
    }

    /// <summary>自动点击覆盖提示的「是(Y)」：优先 UIA Invoke，DirectUI 按钮则临时置顶后用鼠标点击。</summary>
    private static bool AcceptOverwritePrompt(IntPtr prompt)
    {
        bool invoked = false;
        Point? clickPoint = null;

        RunUiaWithTimeout(() =>
        {
            try
            {
                var root = AutomationElement.FromHandle(prompt);
                if (root == null) return false;

                AutomationElement? btn = FindYesButton(root);
                if (btn == null) return false;

                if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                    invoked = true;
                    return true;
                }

                var rect = btn.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return false;
                clickPoint = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                return true;
            }
            catch { return false; }
        }, 1500);

        if (invoked) return true;
        if (clickPoint == null) return false;
        return ClickAt(clickPoint.Value, prompt);
    }

    private static AutomationElement? FindYesButton(AutomationElement root)
    {
        var byId = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CommandButton_6"));
        if (byId != null) return byId;

        var all = root.FindAll(TreeScope.Descendants,
            new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane)));
        foreach (AutomationElement e in all)
        {
            string name = "";
            try { name = e.Current.Name ?? ""; } catch { }
            if (name.StartsWith("是")
                || name.StartsWith("Yes", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("&Yes", StringComparison.OrdinalIgnoreCase))
                return e;
        }
        return null;
    }

    /// <summary>临时把提示提为 Topmost（接管窗口也是 Topmost，否则会挡住点击）后点击并还原鼠标。</summary>
    private static bool ClickAt(Point pt, IntPtr prompt)
    {
        bool hasOld = GetCursorPos(out POINT old);
        try
        {
            SetWindowPos(prompt, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            SetForegroundWindow(prompt);
            Thread.Sleep(80);
            SetCursorPos((int)pt.X, (int)pt.Y);
            Thread.Sleep(30);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(120);
            return true;
        }
        finally
        {
            if (hasOld) SetCursorPos(old.X, old.Y);
            if (IsWindow(prompt))
                SetWindowPos(prompt, HWND_NOTOPMOST, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private static void ShowNative(IntPtr dlg)
    {
        // 异步显示 + 前置：来源程序卡住也不会拖住本程序
        ShowWindowAsync(dlg, SW_SHOWNORMAL);
        SetForegroundWindow(dlg);
    }

    // ============================================================ UI Automation（后台 STA 线程）

    private static bool RunUiaWithTimeout(Func<bool> work, int timeoutMs)
    {
        if (Interlocked.CompareExchange(ref _uiaBusy, 1, 0) != 0)
            return false;   // 上一次 UIA 还卡着：直接走原生，绝不排队

        bool ok = false;
        var thread = new Thread(() =>
        {
            try { ok = work(); }
            catch { ok = false; }
        }) { IsBackground = true };

        try { thread.SetApartmentState(ApartmentState.STA); }
        catch { }

        try
        {
            thread.Start();
            if (!thread.Join(Math.Max(200, timeoutMs)))
            {
                // 超时：保留 _uiaBusy = 1，本次会话不再尝试 UIA，避免线程越积越多
                return false;
            }
        }
        catch
        {
            return false;
        }

        Volatile.Write(ref _uiaBusy, 0);
        return ok;
    }

    private static bool UiaConfirmFileNameField(IntPtr dlg)
    {
        try
        {
            var root = AutomationElement.FromHandle(dlg);
            if (root == null) return false;

            var byId = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "1148"));
            if (byId != null) return true;

            var edits = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            foreach (AutomationElement edit in edits)
            {
                string name = "";
                try { name = edit.Current.Name ?? ""; } catch { }
                if (name.StartsWith("文件名", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("File name", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool UiaSetFileName(IntPtr dlg, string path)
    {
        try
        {
            var root = AutomationElement.FromHandle(dlg);
            if (root == null) return false;

            AutomationElement? target = null;
            var byId = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "1148"));
            if (byId != null)
            {
                var child = byId.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                target = child ?? byId;
            }
            target ??= FindFirstEdit(root);
            if (target == null) return false;

            if (target.TryGetCurrentPattern(ValuePattern.Pattern, out object pattern))
            {
                ((ValuePattern)pattern).SetValue(path);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool UiaInvokeDefault(IntPtr dlg)
    {
        try
        {
            var root = AutomationElement.FromHandle(dlg);
            if (root == null) return false;
            var btn = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "1"));
            if (btn != null && btn.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
            {
                ((InvokePattern)pattern).Invoke();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static AutomationElement? FindFirstEdit(AutomationElement root)
    {
        var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        var all = root.FindAll(TreeScope.Descendants, cond);
        foreach (AutomationElement e in all)
        {
            try
            {
                if (e.Current.IsEnabled && e.Current.IsKeyboardFocusable) return e;
            }
            catch { }
        }
        return null;
    }

    // ============================================================ Win32

    private delegate void WinEventDelegate(IntPtr hook, uint evt, IntPtr hwnd,
        int idObject, int idChild, uint threadId, uint time);

    private delegate bool ChildEnumProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_SHOWNORMAL = 1;
    private const int IDOK = 1;
    private const int IDYES = 6;
    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_COMMAND = 0x0111;
    private const uint BM_CLICK = 0x00F5;
    private const uint SMTO_BLOCK = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int GWL_STYLE = -16;
    private const int ES_READONLY = 0x0800;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private static readonly Guid AccessibleIid = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    /// <summary>MSAA 的最小 IAccessible 定义（只用到子项数量与子项名称）。</summary>
    [ComImport]
    [Guid("618736E0-3C3D-11CF-810C-00AA00389B71")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IAccessible
    {
        [DispId(-5001)]
        int accChildCount { get; }

        // accName 是带索引的属性；声明成索引器才会以 PROPERTYGET 调用
        [DispId(-5003)]
        string this[object varChild] { [return: MarshalAs(UnmanagedType.BStr)] get; }
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint dwId, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? ppvObject);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod,
        WinEventDelegate proc, uint pid, uint tid, uint flags);

    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindowAsync(IntPtr h, int cmd);

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after,
        int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags,
        uint dx, uint dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dlg, int id);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, ChildEnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(ChildEnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutStr(IntPtr h, uint msg, IntPtr w,
        string l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutText(IntPtr h, uint msg, IntPtr w,
        StringBuilder l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutPtr(IntPtr h, uint msg, IntPtr w,
        IntPtr l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);

    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buffer, int len, out int needed);

    private static string GetClassName(IntPtr h)
    {
        var sb = new StringBuilder(128);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowTitle(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>诊断日志：仅在环境变量 FF_TAKEOVER_LOG=1 时写入 %TEMP%\ff_takeover.log。</summary>
    internal static void Log(string message)
    {
        if (Environment.GetEnvironmentVariable("FF_TAKEOVER_LOG") != "1") return;
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "ff_takeover.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}\r\n");
        }
        catch { }
    }

    /// <summary>在整棵子窗口树里找某个类名（Vista 之后的对话框层级更深）。</summary>
    private static bool HasDescendantClass(IntPtr parent, string cls)
    {
        bool found = false;
        EnumChildWindows(parent, (h, _) =>
        {
            if (found) return false;
            if (GetClassName(h) != cls) return true;
            found = true;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindChildEdit(IntPtr parent)
    {
        IntPtr combo = FindWindowEx(parent, IntPtr.Zero, "ComboBoxEx32", null);
        if (combo != IntPtr.Zero)
        {
            IntPtr inner = FindWindowEx(combo, IntPtr.Zero, "ComboBox", null);
            IntPtr edit = inner != IntPtr.Zero ? FindWindowEx(inner, IntPtr.Zero, "Edit", null) : IntPtr.Zero;
            if (edit != IntPtr.Zero) return edit;
        }
        return FindWindowEx(parent, IntPtr.Zero, "Edit", null);
    }
}
