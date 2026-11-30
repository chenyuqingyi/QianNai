using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow.Views;

public sealed class PreviewRow
{
    public required FileItem Item { get; init; }
    public string OldName { get; init; } = "";
    public string NewName { get; set; } = "";
    public string Error { get; set; } = "";
    public bool HasError => !string.IsNullOrEmpty(Error);
}

public partial class BatchRenameWindow : Window
{
    private readonly List<FileItem> _targets;
    private readonly HashSet<string> _existing;
    private List<PreviewRow> _rows = new();

    public int RenamedCount { get; private set; }

    /// <summary>供主窗口记录撤销。</summary>
    public List<(string From, string To)> RenamedPairs { get; } = new();

    public BatchRenameWindow(List<FileItem> targets, IEnumerable<string> existingNames)
    {
        InitializeComponent();
        _targets = targets;
        _existing = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);

        SubText.Text = $"已选 {targets.Count} 个项目 · 拖动右侧预览行可调整编号顺序";

        HeaderDrag.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); } catch { }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) DialogResult = false;
        };

        foreach (var el in new FrameworkElement[]
                 {
                     CustomCheck, CustomBox,
                     ReplaceCheck, IndexCheck, AffixCheck, CaseRuleCheck, ExtCheck,
                     FindBox, ReplaceBox, RegexCheck, CaseCheck,
                     StartBox, StepBox, DigitsBox, PosAfter, PosBefore, SepBox,
                     PrefixBox, SuffixBox, UpperRadio, LowerRadio, TitleRadio, ExtBox,
                 })
            Hook(el);

        // 自定义名称 = 整体重命名，自动打开序号参数（编号按预览面板顺序）
        CustomCheck.Checked += (_, _) => IndexCheck.IsChecked = true;

        // 预览行拖拽排序：编号跟随面板从上到下的顺序
        PreviewList.PreviewMouseLeftButtonDown += PreviewList_DragDown;
        PreviewList.PreviewMouseMove += PreviewList_DragMove;
        PreviewList.DragOver += PreviewList_DragOver;
        PreviewList.Drop += PreviewList_Drop;

        Loaded += (_, _) =>
        {
            UpdatePreviewColumns();
            Recompute();
            FindBox.Focus();

#if DEBUG
            if (Environment.GetEnvironmentVariable("FF_DEV_RENAME") == "2")
            {
                ReplaceCheck.IsChecked = true;
                IndexCheck.IsChecked = true;
                FindBox.Text = "Android";
                ReplaceBox.Text = "安卓";
                PrefixBox.Text = "";
            }

            if (Environment.GetEnvironmentVariable("FF_DEV_RENAME") == "3")
            {
                CustomCheck.IsChecked = true;
                CustomBox.Text = "猫咪照片";
            }
#endif
        };

        PreviewList.SizeChanged += (_, _) => UpdatePreviewColumns();
    }

    private void UpdatePreviewColumns()
    {
        if (PreviewList.View is not GridView gv || gv.Columns.Count < 2) return;
        double avail = PreviewList.ActualWidth - 26;
        if (avail < 160) return;
        gv.Columns[0].Width = Math.Max(120, avail * 0.46);
        gv.Columns[1].Width = Math.Max(140, avail * 0.54);
    }

    private void Hook(FrameworkElement el)
    {
        switch (el)
        {
            case TextBox tb:
                tb.TextChanged += (_, _) => Recompute();
                break;
            case CheckBox cb:
                cb.Checked += (_, _) => Recompute();
                cb.Unchecked += (_, _) => Recompute();
                break;
            case RadioButton rb:
                rb.Checked += (_, _) => Recompute();
                break;
        }
    }

    private static int ParseInt(TextBox box, int fallback)
        => int.TryParse(box.Text.Trim(), out int v) ? v : fallback;

    // --------------------------------------------- 预览行拖拽排序（编号跟随面板顺序）
    private Point _dragStartPos;
    private PreviewRow? _dragRow;

    private ListViewItem? ContainerFromPoint(Point pos)
    {
        if (PreviewList.InputHitTest(pos) is not DependencyObject dep) return null;
        while (dep is not ListViewItem && dep != null)
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        return dep as ListViewItem;
    }

    private void PreviewList_DragDown(object sender, MouseButtonEventArgs e)
    {
        _dragRow = null;
        if (_rows.Count < 2) return;
        _dragRow = ContainerFromPoint(e.GetPosition(PreviewList))?.DataContext as PreviewRow;
        _dragStartPos = e.GetPosition(PreviewList);
    }

    private void PreviewList_DragMove(object sender, MouseEventArgs e)
    {
        if (_dragRow == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _dragRow = null; return; }

        var pos = e.GetPosition(PreviewList);
        if (Math.Abs(pos.X - _dragStartPos.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPos.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var row = _dragRow;
        _dragRow = null;   // 只启动一次拖拽
        try { DragDrop.DoDragDrop(PreviewList, new DataObject("ff-rename-row", row), DragDropEffects.Move); }
        catch { }
    }

    private void PreviewList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("ff-rename-row") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PreviewList_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData("ff-rename-row") is not PreviewRow src) return;

        var container = ContainerFromPoint(e.GetPosition(PreviewList));
        if (container?.DataContext is not PreviewRow tgt || ReferenceEquals(src, tgt)) return;

        bool after = e.GetPosition(container).Y > container.ActualHeight / 2;

        _targets.Remove(src.Item);
        int idx = _targets.IndexOf(tgt.Item);
        if (idx >= 0) _targets.Insert(after ? idx + 1 : idx, src.Item);
        else _targets.Add(src.Item);

        Recompute();
    }

    // ---------------------------------------------------------- 预览计算
    private void Recompute()
    {
        string? regexError = null;
        Regex? re = null;

        bool customOn = CustomCheck.IsChecked == true;
        string customName = CustomBox.Text.Trim();

        // 自定义名称模式下整体替换原名，替换 / 大小写 / 前后缀不参与
        ReplaceCheck.IsEnabled = !customOn;
        FindBox.IsEnabled = ReplaceBox.IsEnabled = !customOn;
        RegexCheck.IsEnabled = CaseCheck.IsEnabled = !customOn;
        CaseRuleCheck.IsEnabled = !customOn;
        UpperRadio.IsEnabled = LowerRadio.IsEnabled = TitleRadio.IsEnabled = !customOn;
        AffixCheck.IsEnabled = !customOn;
        PrefixBox.IsEnabled = SuffixBox.IsEnabled = !customOn;

        if (ReplaceCheck.IsChecked == true && FindBox.Text.Length > 0 && RegexCheck.IsChecked == true)
        {
            try
            {
                var opt = RegexOptions.None;
                if (CaseCheck.IsChecked != true) opt |= RegexOptions.IgnoreCase;
                re = new Regex(FindBox.Text, opt);
            }
            catch
            {
                regexError = "正则表达式有误";
            }
        }

        bool useReplace = ReplaceCheck.IsChecked == true && FindBox.Text.Length > 0;
        bool caseSensitive = CaseCheck.IsChecked == true;
        int start = ParseInt(StartBox, 1);
        int step = ParseInt(StepBox, 1);
        int digits = Math.Clamp(ParseInt(DigitsBox, 2), 1, 6);
        bool indexOn = IndexCheck.IsChecked == true;
        string sep = SepBox.Text;
        bool posBefore = PosBefore.IsChecked == true;

        var rows = new List<PreviewRow>(_targets.Count);

        for (int i = 0; i < _targets.Count; i++)
        {
            var it = _targets[i];
            string name = it.Name;
            string stem = name;
            string ext = "";

            if (!it.IsDir)
            {
                int dot = name.LastIndexOf('.');
                if (dot > 0)
                {
                    stem = name[..dot];
                    ext = name[dot..];
                }
            }

            if (customOn && customName.Length > 0)
            {
                // 自定义名称：整体覆盖原文件名，序号在下方统一追加
                stem = customName;
            }
            else
            {
                if (useReplace && regexError == null)
                {
                    if (re != null) stem = re.Replace(stem, ReplaceBox.Text);
                    else stem = ReplaceLiteral(stem, FindBox.Text, ReplaceBox.Text, caseSensitive);
                }

                if (CaseRuleCheck.IsChecked == true)
                {
                    if (UpperRadio.IsChecked == true) stem = stem.ToUpperInvariant();
                    else if (LowerRadio.IsChecked == true) stem = stem.ToLowerInvariant();
                    else stem = Regex.Replace(stem, @"(^|[\s\-_（(.])(\p{L})",
                        m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
                }

                if (AffixCheck.IsChecked == true) stem = PrefixBox.Text + stem + SuffixBox.Text;
            }

            if (indexOn)
            {
                string num = (start + i * step).ToString().PadLeft(digits, '0');
                stem = posBefore ? num + sep + stem : stem + sep + num;
            }

            if (ExtCheck.IsChecked == true && !it.IsDir)
            {
                string e = ExtBox.Text.Trim().TrimStart('.');
                if (e.Length > 0) ext = "." + e;
            }

            string newName = stem + ext;
            string? err = Validate(newName, stem);
            rows.Add(new PreviewRow
            {
                Item = it,
                OldName = name,
                NewName = newName,
                Error = err ?? "",
            });
        }

        // 组内重名
        var seen = new Dictionary<string, PreviewRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (r.HasError) continue;
            if (seen.TryGetValue(r.NewName, out var prev))
            {
                r.Error = "与其他项重名";
                if (!prev.HasError) prev.Error = "与其他项重名";
            }
            else
            {
                seen[r.NewName] = r;
            }
        }

        // 与磁盘上已有文件冲突
        var oldNames = new HashSet<string>(rows.Select(r => r.OldName), StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (r.HasError) continue;
            if (string.Equals(r.NewName, r.OldName, StringComparison.OrdinalIgnoreCase)) continue;
            if (_existing.Contains(r.NewName) && !oldNames.Contains(r.NewName))
                r.Error = "已存在同名项";
        }

        _rows = rows;
        PreviewList.ItemsSource = null;
        PreviewList.ItemsSource = rows;

        int errCount = rows.Count(r => r.HasError);
        int changeCount = rows.Count(r => !r.HasError && !string.Equals(r.NewName, r.OldName, StringComparison.Ordinal));

        if (regexError != null)
        {
            NoteText.Text = regexError;
            NoteText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
        else if (errCount > 0)
        {
            NoteText.Text = $"{errCount} 项存在冲突，请调整规则后再执行";
            NoteText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
        else if (changeCount == 0)
        {
            NoteText.Text = "当前规则不会改变任何名称";
            NoteText.Foreground = (System.Windows.Media.Brush)FindResource("TextFaintBrush");
        }
        else
        {
            NoteText.Text = $"{changeCount} 项将被重命名";
            NoteText.Foreground = (System.Windows.Media.Brush)FindResource("TextFaintBrush");
        }

        ApplyBtn.IsEnabled = regexError == null && errCount == 0 && changeCount > 0;
    }

    private static string? Validate(string newName, string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return "名称为空";
        if (newName.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return "含非法字符";
        if (newName.Length > 255) return "名称过长";
        if (newName.EndsWith(' ') || newName.EndsWith('.')) return "结尾非法";
        if (Regex.IsMatch(newName, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase))
            return "保留名称";
        return null;
    }

    private static string ReplaceLiteral(string source, string find, string replace, bool caseSensitive)
    {
        if (find.Length == 0) return source;
        if (caseSensitive) return source.Replace(find, replace);

        var sb = new System.Text.StringBuilder();
        int i = 0;
        string lower = source.ToLowerInvariant();
        string findLower = find.ToLowerInvariant();

        while (true)
        {
            int at = lower.IndexOf(findLower, i, StringComparison.Ordinal);
            if (at < 0)
            {
                sb.Append(source, i, source.Length - i);
                break;
            }
            sb.Append(source, i, at - i);
            sb.Append(replace);
            i = at + find.Length;
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------- 执行
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var pairs = _rows
            .Where(r => !r.HasError && !string.Equals(r.NewName, r.OldName, StringComparison.Ordinal))
            .Select(r => (r.Item.FullPath, r.NewName))
            .ToList();

        if (pairs.Count == 0) { DialogResult = false; return; }

        var (ok, errors, renamed) = FileSystemService.RenameMany(pairs);
        RenamedCount = ok;
        RenamedPairs.AddRange(renamed);

        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                string.Join("\n", errors.Take(8)) + (errors.Count > 8 ? $"\n…共 {errors.Count} 项失败" : ""),
                "部分项目未能重命名", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        DialogResult = ok > 0;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
