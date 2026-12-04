using System.IO;
using System.Windows;
using FileFlow.Models;
using FileFlow.Services;
using FileFlow.Views;

namespace FileFlow;

/// <summary>系统文件对话框接管：开关与独立选择窗口。</summary>
public partial class MainWindow
{
    private TakeoverWindow? _takeoverWindow;

    /// <summary>设置里开关调用：立即生效并保存。</summary>
    internal void ApplyTakeover(bool on)
    {
        _state.TakeoverDialogs = on;
        StateStore.Save(_state);
        SyncTakeover();
    }

    /// <summary>按当前配置启动或停止接管（启动与设置变更时调用）。</summary>
    private void SyncTakeover()
    {
        if (_state.TakeoverDialogs) StartTakeover();
        else StopTakeover();

        // UI 调试演示入口：--dlg-demo 或 FF_DLG_DEMO=1 时直接弹出一个接管窗口（不回填，仅看界面）
        if (Environment.GetEnvironmentVariable("FF_DLG_DEMO") == "1"
            || Environment.GetCommandLineArgs().Any(a => a.Equals("--dlg-demo", StringComparison.OrdinalIgnoreCase)))
        {
            _ = Task.Delay(600).ContinueWith(_ => Dispatcher.InvokeAsync(() =>
                OnTakeoverRequested(new TakeoverRequest
                {
                    Kind = TakeoverKind.File,
                    Title = "打开",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                })));
        }
    }

    /// <summary>设置里开关调用：让其他程序「打开文件夹」时切到本程序。</summary>
    internal void ApplyFolderOpenHandler(bool on)
    {
        // 方案 B：接管不再写注册表，只启停资源管理器窗口监听；
        // 同时把历史注册表接管还原为系统默认。
        if (on)
        {
            _ = Task.Run(() =>
            {
                if (FolderOpenService.IsEnabled()) FolderOpenService.Apply(false, "");
            });
            ExplorerWatchService.Start(Dispatcher, OpenPathFromShell);
            _state.FolderOpenHandler = true;
            StateStore.Save(_state);
            ShowToast("已接管资源管理器：新开文件夹窗口将切换到本程序（窗口会短暂闪现）");
        }
        else
        {
            ExplorerWatchService.Stop();
            _ = Task.Run(() =>
            {
                if (FolderOpenService.IsEnabled()) FolderOpenService.Apply(false, "");
            });
            _state.FolderOpenHandler = false;
            StateStore.Save(_state);
            ShowToast("已恢复系统默认的文件夹打开方式");
        }
    }

    /// <summary>其他程序「打开文件夹」时调用：切到该目录并激活主窗口。</summary>
    public void OpenPathFromShell(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string target = path;
            if (File.Exists(target))
            {
                string? dir = Path.GetDirectoryName(target);
                if (string.IsNullOrEmpty(dir)) return;
                target = dir;
            }
            if (!Directory.Exists(target))
            {
                App.FolderLog($"open path invalid: {path}");
                return;
            }

            App.FolderLog($"open path target: {target}");

            // 启动尚未完成：交给 OnLoaded 作为起始目录，避免和恢复上次目录同时导航
            if (!_loaded)
            {
                _pendingShellOpen = target;
                return;
            }

            if (!IsVisible) Show();   // 托盘常驻：转发到隐藏窗口时先恢复
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            // 已经在目标目录时只激活窗口：压力测试下反复打开同一目录不再重复导航
            string current = _cwd.TrimEnd('\\');
            if (!string.Equals(current, target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                _ = NavigateAsync(target);
        }
        catch (Exception ex)
        {
            App.FolderLog("open path error: " + ex.Message);
        }
    }

    private void StartTakeover()
    {
        if (DialogTakeover.Enabled) return;

        DialogTakeover.Requested -= OnTakeoverRequested;
        DialogTakeover.Requested += OnTakeoverRequested;
        DialogTakeover.Start();

        if (!DialogTakeover.Enabled)
            ShowToast(DialogTakeover.LastError.Length > 0 ? DialogTakeover.LastError : "接管启动失败", true);
    }

    private void StopTakeover()
    {
        DialogTakeover.Requested -= OnTakeoverRequested;
        _takeoverWindow?.CloseForStop();   // 关闭开关时把原对话框恢复成原生，而不是取消它
        _takeoverWindow = null;
        DialogTakeover.Stop();
    }

    /// <summary>
    /// 弹出一个独立的选择窗口，不切换、不遮挡主界面。
    /// 一次只接管一个对话框，其余保持原生。
    /// </summary>
    private void OnTakeoverRequested(TakeoverRequest request)
    {
        if (_takeoverWindow != null)
        {
            DialogTakeover.Cancel();
            return;
        }

        TakeoverWindow window;
        try
        {
            window = new TakeoverWindow(request, _state);
        }
        catch (Exception ex)
        {
            DialogTakeover.Cancel();
            ShowToast("接管窗口创建失败：" + ex.Message, true);
            return;
        }

        _takeoverWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_takeoverWindow, window)) _takeoverWindow = null;
        };

        window.Show();
        window.Activate();
        try { window.Focus(); } catch { }
    }
}
