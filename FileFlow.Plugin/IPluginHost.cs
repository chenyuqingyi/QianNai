namespace FileFlow.Plugin;

/// <summary>插件看到的文件条目（只读快照）。</summary>
public sealed class PluginItem
{
    public string FullPath { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }

    /// <summary>小写扩展名，带点（如 ".txt"）。文件夹为空串。</summary>
    public string Extension { get; init; } = "";
}

/// <summary>
/// 宿主提供给插件的能力。实现可能被后台线程调用，
/// 所有方法内部会自动切回 UI 线程，插件无需自己 Dispatcher。
/// </summary>
public interface IPluginHost
{
    /// <summary>当前浏览的文件夹。</summary>
    string CurrentFolder { get; }

    /// <summary>当前选中的文件/文件夹快照。</summary>
    IReadOnlyList<PluginItem> SelectedItems { get; }

    /// <summary>在窗口底部显示一条提示。</summary>
    void Toast(string message);

    /// <summary>刷新当前文件夹列表（插件改动了磁盘之后调用）。</summary>
    void Refresh();

    /// <summary>弹出系统文件夹选择框，取消返回 null。</summary>
    string? PickFolder(string title, string? startPath = null);

    /// <summary>弹出确认框。</summary>
    bool Confirm(string message, string? title = null);
}

/// <summary>
/// 插件入口。一个程序集只需一个实现，宿主会自动查找并实例化。
/// </summary>
public interface IFileFlowPlugin
{
    /// <summary>加载时调用一次。可在这里缓存 host、做初始化。</summary>
    void Initialize(IPluginHost host);

    /// <summary>用户点击插件命令时调用。commandId 来自 plugin.json 的 commands[].id。</summary>
    void Execute(string commandId, IPluginHost host);
}
