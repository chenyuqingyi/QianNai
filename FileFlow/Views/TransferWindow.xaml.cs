using System.Windows;
using System.Windows.Input;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow.Views;

/// <summary>复制/移动进度窗口：显示当前项、字节进度、速度，可取消或转后台。</summary>
public partial class TransferWindow : Window
{
    public event Action? CancelRequested;
    public event Action? PauseToggled;

    private bool _cancelRequested;
    private bool _paused;
    private bool _allowClose;

    public TransferWindow()
    {
        InitializeComponent();
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && InsideButton(d)) return;
            try { DragMove(); } catch { }
        };
        // 传输进行中不允许通过标题/系统关闭绕过取消逻辑
        Closing += (_, e) =>
        {
            if (!_allowClose) e.Cancel = true;
        };
    }

    private static bool InsideButton(DependencyObject d)
    {
        DependencyObject? cur = d;
        while (cur != null)
        {
            if (cur is System.Windows.Controls.Button) return true;
            cur = cur is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    public void Begin(bool cut, int queueCount)
    {
        _cancelRequested = false;
        _paused = false;
        _allowClose = false;
        CancelBtn.IsEnabled = true;
        CancelBtn.Content = "取消";
        PauseBtn.Content = "暂停";
        PauseBtn.IsEnabled = true;
        PauseBtn.Visibility = Visibility.Visible;
        ErrBox.Visibility = Visibility.Collapsed;
        ErrBox.Text = "";
        CloseBtn.Content = "后台运行";
        TitleText.Text = cut ? "正在移动" : "正在复制";
        Bar.Value = 0;
        ProgressText.Text = "准备中…";
        QueueText.Text = queueCount > 0 ? $"队列还有 {queueCount} 项" : "";
    }

    public void Report(FileSystemService.TransferProgress p)
    {
        CurrentText.Text = p.CurrentItem.Length > 0 ? p.CurrentItem : "";
        double pct = p.TotalBytes > 0
            ? Math.Clamp(p.DoneBytes * 100.0 / p.TotalBytes, 0, 100)
            : (p.TotalItems > 0 ? p.DoneItems * 100.0 / p.TotalItems : 0);
        Bar.IsIndeterminate = false;
        Bar.Value = pct;

        string size = $"{Format.Size(p.DoneBytes)} / {Format.Size(p.TotalBytes)}";
        string speed = p.BytesPerSecond > 1024 ? $" · {Format.Size((long)p.BytesPerSecond)}/s" : "";
        string eta = "";
        if (p.BytesPerSecond > 1024 && p.TotalBytes > p.DoneBytes)
        {
            double remain = (p.TotalBytes - p.DoneBytes) / p.BytesPerSecond;
            if (remain < 3600) eta = $" · 剩余 {(int)remain / 60:00}:{(int)remain % 60:00}";
        }
        ProgressText.Text = $"{p.DoneItems}/{p.TotalItems} 项 · {size}{speed}{eta}";
    }

    public void SetQueue(int count)
        => QueueText.Text = count > 0 ? $"队列还有 {count} 项" : "";

    public void Finish(string message, bool cancelable, IReadOnlyList<string>? errors = null)
    {
        _allowClose = true;
        _paused = false;
        Bar.IsIndeterminate = false;
        Bar.Value = 100;
        CurrentText.Text = message;
        CancelBtn.IsEnabled = false;
        PauseBtn.Visibility = Visibility.Collapsed;
        CloseBtn.Content = "关闭";
        if (!cancelable) CancelBtn.Visibility = Visibility.Collapsed;

        if (errors is { Count: > 0 })
        {
            ErrBox.Text = "失败项：" + string.Join("\n", errors.Take(8))
                          + (errors.Count > 8 ? $"\n…等 {errors.Count} 项" : "");
            ErrBox.Visibility = Visibility.Visible;
        }
    }

    /// <summary>退出程序时强制关闭（绕过“传输中禁止关闭”的保护）。</summary>
    public void ForceClose()
    {
        _allowClose = true;
        try { Close(); } catch { }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (!CancelBtn.IsEnabled) return;
        _paused = !_paused;
        PauseBtn.Content = _paused ? "继续" : "暂停";
        CurrentText.Text = _paused ? "已暂停（当前文件写完后停止）" : "继续传输…";
        PauseToggled?.Invoke();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cancelRequested) return;
        _cancelRequested = true;
        CancelBtn.IsEnabled = false;
        CancelBtn.Content = "正在取消…";
        CurrentText.Text = "正在取消，等待当前文件写完…";
        CancelRequested?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (CancelBtn.IsEnabled)
        {
            // 后台运行：窗口隐藏，任务继续
            Hide();
            return;
        }
        _allowClose = true;
        Close();
    }
}
