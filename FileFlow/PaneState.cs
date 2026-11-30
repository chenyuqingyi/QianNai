using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using FileFlow.Models;

namespace FileFlow;

/// <summary>
/// 一个「文件面板」的全部状态（左栏或右栏各自独立一份）。
/// 单栏模式下只用 Left，双栏模式左右各一份，切换活动面板就是换一个对象引用。
/// </summary>
public sealed class PaneState
{
    public string Cwd { get; set; } = "";
    public List<FileItem> All { get; set; } = new();
    public List<FileItem> View { get; set; } = new();
    public List<string> History { get; } = new();
    public int Hi { get; set; } = -1;
    public PinConfig? Pins { get; set; }
    public HashSet<string> Selected { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Filter { get; set; } = "";
    public List<FileItem>? DeepResults { get; set; }

    /// <summary>本会话是否已经列举过内容。从配置恢复的标签只有路径，切过去时要补加载。</summary>
    public bool Loaded { get; set; }

    /// <summary>分组视图（启用分组时才有）。必须跟面板走，否则切回来会串。</summary>
    public ICollectionView? Grouped { get; set; }

    /// <summary>面板标题（面包屑外的简短名），用于双栏时区分左右。</summary>
    public string Title
    {
        get
        {
            string p = Cwd.TrimEnd('\\');
            if (p.Length == 0) return "新标签页";
            if (p.Length <= 2) return p;                       // C:
            string name = Path.GetFileName(p);
            return name.Length > 0 ? name : p;
        }
    }
}
