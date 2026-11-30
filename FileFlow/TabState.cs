using System.IO;

namespace FileFlow;

/// <summary>
/// 一个标签页的全部状态。标签页 = 一个「会话」，里面最多两个文件面板（左/右）。
/// 单栏模式只用 Left；双栏模式左右各一份，ActivePane 标记当前活动面板。
/// 切换标签就是换一个对象，不需要在切走时手工保存、切回时手工还原。
/// </summary>
public sealed class TabState
{
    public PaneState Left { get; } = new();
    public PaneState Right { get; } = new();

    /// <summary>0 = 左面板，1 = 右面板（双栏模式下才有意义）。</summary>
    public int ActivePane { get; set; }

    public PaneState Active => ActivePane == 0 ? Left : Right;

    public string Title => Active.Title;

    // ---- 便捷转发：让「新建/恢复标签」这类代码仍能写 new TabState { Cwd = ... }，
    //      默认作用在左面板（ActivePane == 0）。
    public string Cwd { get => Active.Cwd; set => Active.Cwd = value; }
    public bool Loaded { get => Active.Loaded; set => Active.Loaded = value; }
}
