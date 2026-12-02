using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using FileFlow.Services;

namespace FileFlow.Models;

public enum PinState { None, Top, Bottom }

public enum SortKey { Name, Modified, Type, Size, Created, Accessed, Taken, Tags, Rating, Dimensions, Duration, Authors }

public sealed class FileItem : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDir { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }

    /// <summary>创建时间（资源管理器「创建日期」列）。</summary>
    public DateTime Created { get; init; }

    /// <summary>最后访问时间。</summary>
    public DateTime Accessed { get; init; }

    /// <summary>是否在名称里显示扩展名（设置项：显示文件扩展名）。</summary>
    public bool ShowExt { get; init; } = true;

    /// <summary>OneDrive 等云文件的「仅在线 / 占位」状态。</summary>
    public bool IsCloudPlaceholder { get; init; }

    /// <summary>云状态标签（界面显示用，非云文件为空）。</summary>
    public string CloudText => IsCloudPlaceholder ? "仅在线" : "";

    /// <summary>界面显示用名称：按扩展名开关决定是否带后缀。</summary>
    public string DisplayName => ShowExt || IsDir || Ext.Length == 0
        ? Name
        : Path.GetFileNameWithoutExtension(Name);

    public string Ext { get; init; } = "";
    public bool Hidden { get; init; }

    /// <summary>非空表示这是压缩包（zip）内的条目。</summary>
    public string ZipPath { get; init; } = "";

    /// <summary>该文件夹被单独上锁（且本次会话尚未解锁）。</summary>
    public bool IsLocked { get; init; }

    /// <summary>包内相对路径（含文件名；目录以 / 结尾）。</summary>
    public string ZipEntry { get; init; } = "";

    private PinState _pin;
    public PinState Pin
    {
        get => _pin;
        set
        {
            if (_pin == value) return;
            _pin = value;
            Raise(nameof(Pin));
            Raise(nameof(IsPinned));
        }
    }

    private bool _isEditing;
    public bool IsEditing
    {
        get => _isEditing;
        set { if (_isEditing == value) return; _isEditing = value; Raise(nameof(IsEditing)); }
    }

    private bool _check;
    /// <summary>多选模式的勾选状态。</summary>
    public bool Check
    {
        get => _check;
        set { if (_check == value) return; _check = value; Raise(nameof(Check)); }
    }

    private bool _showCheck;
    /// <summary>是否显示多选复选框（由多选模式开关控制）。</summary>
    public bool ShowCheck
    {
        get => _showCheck;
        set { if (_showCheck == value) return; _showCheck = value; Raise(nameof(ShowCheck)); }
    }

    /// <summary>分组标题（启用分组时由 Rebuild 统一赋值，避免每次绑定都算一遍）。</summary>
    public string GroupKey { get; set; } = "";

    /// <summary>分组的排序权重，保证「今天/昨天」这类分组不会乱序。</summary>
    public int GroupRank { get; set; }

    /// <summary>标记分组：所属组名（Rebuild 时统一赋值；空 = 未标记）。</summary>
    public string MarkName { get; set; } = "";

    /// <summary>标记分组：所属组色（画刷，行背景与色条绑定用）。</summary>
    public Brush MarkBrush { get; set; } = Brushes.Transparent;

    /// <summary>标记分组：组色的非透明版本（名称色点绑定用）。</summary>
    public Brush MarkDotBrush { get; set; } = Brushes.Transparent;

    /// <summary>是否属于某个标记分组（行样式触发用）。</summary>
    public bool Marked => MarkName.Length > 0;

    private string _editName = "";
    public string EditName
    {
        get => _editName;
        set { if (_editName == value) return; _editName = value; Raise(nameof(EditName)); }
    }

    public bool IsPinned => _pin != PinState.None;

    public ImageSource Icon => IconCache.Icon(IsDir, Ext);
    public string TypeText => IconCache.TypeName(IsDir, Ext);
    public string SizeText => IsDir ? "" : Format.Size(Size);
    public string ModifiedText => Format.Date(Modified);

    /// <summary>创建日期（列显示）。</summary>
    public string CreatedText => Created > DateTime.MinValue ? Format.Date(Created) : "";

    /// <summary>访问日期（列显示）。</summary>
    public string AccessedText => Accessed > DateTime.MinValue ? Format.Date(Accessed) : "";

    // ---- 媒体 / 文档元数据列（后台异步读取，读取完成后通过属性通知刷新界面）
    private string _dateTakenText = "";
    public string DateTakenText
    {
        get => _dateTakenText;
        set { if (_dateTakenText == value) return; _dateTakenText = value; Raise(); }
    }

    private string _tagsText = "";
    public string TagsText
    {
        get => _tagsText;
        set { if (_tagsText == value) return; _tagsText = value; Raise(); }
    }

    private int _rating;
    /// <summary>评级星级（0 = 未评级，1-5）。</summary>
    public int Rating
    {
        get => _rating;
        set { if (_rating == value) return; _rating = value; Raise(); Raise(nameof(RatingText)); }
    }

    public string RatingText => _rating > 0 ? new string('★', _rating) : "";

    private string _dimensionsText = "";
    public string DimensionsText
    {
        get => _dimensionsText;
        set { if (_dimensionsText == value) return; _dimensionsText = value; Raise(); }
    }

    private string _durationText = "";
    public string DurationText
    {
        get => _durationText;
        set { if (_durationText == value) return; _durationText = value; Raise(); }
    }

    private string _authorsText = "";
    public string AuthorsText
    {
        get => _authorsText;
        set { if (_authorsText == value) return; _authorsText = value; Raise(); }
    }

    /// <summary>拍摄时间原始值（排序用）。</summary>
    public DateTime TakenRaw { get; set; } = DateTime.MinValue;

    /// <summary>时长秒数（排序用）。</summary>
    public long DurationSeconds { get; set; }

    /// <summary>像素面积 = 宽 × 高（排序用）。</summary>
    public int PixelArea { get; set; }

    /// <summary>元数据是否已尝试读取（避免重复查询）。</summary>
    public bool MetaLoaded { get; set; }

    /// <summary>回收站等 Shell 项目的原始位置（普通文件为空）。</summary>
    public string OriginalLocation { get; init; } = "";

    /// <summary>所在文件夹（全盘搜索结果里用来标明位置）。</summary>
    public string ParentText => OriginalLocation.Length > 0
        ? OriginalLocation
        : Path.GetDirectoryName(FullPath) ?? "";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Format
{
    public static string Size(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.#} {units[i]}";
    }

    public static string Date(DateTime t)
    {
        var now = DateTime.Now;
        string hm = t.ToString("HH:mm");
        if (t.Date == now.Date) return "今天 " + hm;
        if (t.Date == now.Date.AddDays(-1)) return "昨天 " + hm;
        if (t.Year == now.Year) return t.ToString("MM/dd ") + hm;
        return t.ToString("yyyy/MM/dd");
    }

    public static string FullDate(DateTime t) => t.ToString("yyyy/MM/dd HH:mm:ss");
}
