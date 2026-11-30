using System.IO;
using FileFlow.Plugin;
using FileFlow.Services;
using FileFlow.Views;

namespace FileFlow;

/// <summary>插件宿主：把主窗口能力暴露给插件，并把插件命令接进右键菜单。</summary>
public partial class MainWindow
{
    private PluginHostImpl? _pluginHost;
    private IPluginHost PluginHost => _pluginHost ??= new PluginHostImpl(this);

    /// <summary>启动或设置变更后重新扫描插件目录。插件出错不影响主程序。</summary>
    private void ReloadPlugins()
    {
        try
        {
            PluginService.Host = PluginHost;
            PluginService.Reload(_state);
        }
        catch { /* 插件目录异常时静默降级 */ }
    }

    /// <summary>把当前上下文中可用的插件命令转成右键菜单项。</summary>
    private List<Win11MenuItem> PluginMenuItems(string context)
    {
        var items = new List<Win11MenuItem>();
        foreach (var (entry, command) in PluginService.Commands(context, PluginSelection()))
        {
            var e = entry;
            var c = command;
            items.Add(new Win11MenuItem
            {
                IconKey = "Ico.Plug",
                Label = c.Label,
                Action = () => PluginService.Execute(e, c, PluginHost),
            });
        }
        return items;
    }

    /// <summary>把当前选中项转成插件可见的只读快照（压缩包内的虚拟项跳过）。</summary>
    private IReadOnlyList<PluginItem> PluginSelection()
    {
        var list = new List<PluginItem>();
        foreach (var item in SelectedItemsList())
        {
            if (item.ZipPath.Length > 0) continue;
            list.Add(new PluginItem
            {
                FullPath = item.FullPath,
                Name = item.Name,
                IsFolder = item.IsDir,
                Size = item.Size,
                Modified = item.Modified,
                Extension = item.IsDir ? "" : item.Ext.ToLowerInvariant(),
            });
        }
        return list;
    }

    private string? PickFolderForPlugin(string title, string? startPath)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            InitialDirectory = Directory.Exists(startPath) ? startPath!
                : Directory.Exists(_cwd) ? _cwd : "",
        };
        if (dlg.ShowDialog(this) != true) return null;
        return Directory.Exists(dlg.FolderName) ? dlg.FolderName : null;
    }

    /// <summary>IPluginHost 实现：所有跨线程调用都切回 UI 线程。</summary>
    private sealed class PluginHostImpl : IPluginHost
    {
        private readonly MainWindow _w;
        public PluginHostImpl(MainWindow w) => _w = w;

        public string CurrentFolder => _w.Dispatcher.Invoke(() => _w._cwd);

        public IReadOnlyList<PluginItem> SelectedItems =>
            _w.Dispatcher.Invoke(_w.PluginSelection);

        public void Toast(string message) =>
            _w.Dispatcher.BeginInvoke(new Action(() => _w.ShowToast(message)));

        public void Refresh() =>
            _w.Dispatcher.BeginInvoke(new Action(() => _ = _w.ReloadAsync()));

        public string? PickFolder(string title, string? startPath = null) =>
            _w.Dispatcher.Invoke(() => _w.PickFolderForPlugin(title, startPath));

        public bool Confirm(string message, string? title = null) =>
            _w.Dispatcher.Invoke(() => ConfirmWindow.Ask(_w, title ?? "确认", message));
    }
}
