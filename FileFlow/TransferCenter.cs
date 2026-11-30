using System.Windows;
using FileFlow.Models;
using FileFlow.Services;
using FileFlow.Views;

namespace FileFlow;

/// <summary>
/// 复制/移动任务队列：串行执行、复用单个进度窗口、支持取消。
/// 主窗口把批量操作交给它，UI 线程不再被大文件阻塞。
/// </summary>
public static class TransferCenter
{
    public sealed class Job
    {
        public required List<string> Paths { get; init; }
        public required string Dest { get; init; }
        public required bool Cut { get; init; }
        public required AppState State { get; init; }
        public FileSystemService.ConflictAction Conflict { get; init; } = FileSystemService.ConflictAction.KeepBoth;
        public required string DestLabel { get; init; }
        public Action<TransferResult>? Completed { get; init; }
    }

    public sealed record TransferResult(
        int Ok, List<string> Errors, List<(string From, string To)> Done, bool Canceled);

    private static readonly Queue<Job> Pending = new();
    private static readonly ManualResetEventSlim PauseGate = new(true);
    private static CancellationTokenSource? _currentCts;
    private static TransferWindow? _window;
    private static Window? _owner;
    private static bool _running;

    /// <summary>当前是否有传输任务（含排队）。关闭窗口前用于提示。</summary>
    public static bool IsRunning => _running || Pending.Count > 0;

    /// <summary>把一批传输加入队列；窗口归属主窗口。</summary>
    public static void Enqueue(Window owner, Job job)
    {
        _owner = owner;
        Pending.Enqueue(job);
        if (_running)
        {
            _window?.SetQueue(Pending.Count);
            return;
        }
        _ = RunNextAsync();
    }

    private static async Task RunNextAsync()
    {
        _running = true;
        try
        {
            while (Pending.Count > 0)
            {
                var job = Pending.Dequeue();
                await RunJobAsync(job);
            }
        }
        finally
        {
            _running = false;
            _window?.SetQueue(0);
        }
    }

    private static async Task RunJobAsync(Job job)
    {
        var win = EnsureWindow();
        PauseGate.Set();
        win.Begin(job.Cut, Pending.Count);
        win.Report(new FileSystemService.TransferProgress("", 0, job.Paths.Count, 0, 0, 0));

        var cts = new CancellationTokenSource();
        _currentCts = cts;
        void OnCancel() => cts.Cancel();
        void OnPauseToggle()
        {
            if (PauseGate.IsSet) PauseGate.Reset();
            else PauseGate.Set();
        }
        win.CancelRequested -= OnCancel;
        win.CancelRequested += OnCancel;
        win.PauseToggled -= OnPauseToggle;
        win.PauseToggled += OnPauseToggle;

        var progress = new Progress<FileSystemService.TransferProgress>(p => win.Report(p));
        TransferResult result;
        try
        {
            var (ok, errors, done) = await Task.Run(() => FileSystemService.Transfer(
                job.Paths, job.Dest, job.Cut, cts.Token, job.State, job.Conflict, progress,
                ct => PauseGate.Wait(ct)));
            result = new TransferResult(ok, errors, done, false);

            string verb = job.Cut ? "移动" : "复制";
            string msg = ok > 0
                ? $"已完成：{verb} {ok} 项到「{job.DestLabel}」"
                : "没有项目被处理";
            if (errors.Count > 0) msg += $" · {errors.Count} 项失败";
            win.Finish(msg, cancelable: false, errors);
        }
        catch (OperationCanceledException)
        {
            result = new TransferResult(0, new List<string>(), new List<(string, string)>(), true);
            string partial = job.Cut ? "移动" : "复制";
            win.Finish($"已取消（已完成的{partial}项目保留在目标位置）", cancelable: false);
        }
        catch (Exception ex)
        {
            result = new TransferResult(0, new List<string> { ex.Message }, new List<(string, string)>(), false);
            win.Finish("传输失败：" + ex.Message, cancelable: false);
        }
        finally
        {
            win.CancelRequested -= OnCancel;
            win.PauseToggled -= OnPauseToggle;
            PauseGate.Set();
            if (ReferenceEquals(_currentCts, cts)) _currentCts = null;
            cts.Dispose();
        }

        try { job.Completed?.Invoke(result); } catch { }
    }

    private static TransferWindow EnsureWindow()
    {
        if (_window == null || !_window.IsLoaded)
        {
            _window = new TransferWindow();
            if (_owner != null) _window.Owner = _owner;
        }
        if (!_window.IsVisible) _window.Show();
        else _window.Activate();
        return _window;
    }

    /// <summary>主窗口关闭前调用：取消当前任务、清空队列并关闭进度窗，避免留下半文件。</summary>
    public static void Shutdown()
    {
        Pending.Clear();
        try { _currentCts?.Cancel(); } catch { }
        if (_window != null)
        {
            try { _window.ForceClose(); } catch { }
            _window = null;
        }
    }
}
