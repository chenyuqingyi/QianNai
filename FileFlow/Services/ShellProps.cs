using Windows.Storage;

namespace FileFlow.Services;

/// <summary>
/// 读取文件元数据（图片尺寸、视频时长/码率、音频采样率、文档作者等）。
/// 用 Windows SDK 的 StorageFile.Properties.RetrievePropertiesAsync，纯托管实现，
/// 避免 IPropertyStore 的 P/Invoke（在 64 位上容易访问冲突）。
/// </summary>
public static class ShellProps
{
    private static readonly string[] Keys =
    {
        "System.Image.Dimensions",
        "System.Photo.DateTaken",
        "System.Photo.CameraManufacturer",
        "System.Photo.CameraModel",
        "System.Media.Duration",
        "System.Audio.EncodingBitrate",
        "System.Audio.SampleRate",
        "System.Video.FrameWidth",
        "System.Video.FrameHeight",
        "System.Video.TotalBitrate",
        "System.Author",
        "System.Title",
        "System.Subject",
        "System.Keywords",
        "System.Comment",
        "System.Copyright",
        "System.Music.AlbumTitle",
        "System.Music.Artist",
        "System.Music.Genre",
        "System.FileOwner",
    };

    private static readonly (string Key, string Label)[] Mapping =
    {
        ("System.Image.Dimensions", "尺寸"),
        ("System.Photo.DateTaken", "拍摄日期"),
        ("System.Photo.CameraManufacturer", "相机制造商"),
        ("System.Photo.CameraModel", "相机型号"),
        ("System.Media.Duration", "时长"),
        ("System.Audio.EncodingBitrate", "音频码率"),
        ("System.Audio.SampleRate", "采样率"),
        ("System.Video.FrameWidth", "视频宽度"),
        ("System.Video.FrameHeight", "视频高度"),
        ("System.Video.TotalBitrate", "总码率"),
        ("System.Author", "作者"),
        ("System.Title", "标题"),
        ("System.Subject", "主题"),
        ("System.Keywords", "关键字"),
        ("System.Comment", "备注"),
        ("System.Copyright", "版权"),
        ("System.Music.AlbumTitle", "唱片集"),
        ("System.Music.Artist", "艺术家"),
        ("System.Music.Genre", "流派"),
        ("System.FileOwner", "所有者"),
    };

    public static async Task<List<(string Label, string Value)>> ReadAsync(string path)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(path)) return result;

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var props = await file.Properties.RetrievePropertiesAsync(Keys);

            foreach (var (key, label) in Mapping)
            {
                if (!props.TryGetValue(key, out var value) || value == null) continue;
                string text = Format(key, value);
                if (!string.IsNullOrWhiteSpace(text))
                    result.Add((label, text));
            }
        }
        catch
        {
            /* 取不到就空着 */
        }

        return result;
    }

    // ============================================================ 列元数据（拍摄日期 / 标签 / 评级 / 尺寸 / 时长 / 作者）

    private static readonly string[] MetaKeys =
    {
        "System.Title",
        "System.Photo.DateTaken",
        "System.Keywords",
        "System.Rating",
        "System.Image.Dimensions",
        "System.Video.FrameWidth",
        "System.Video.FrameHeight",
        "System.Media.Duration",
        "System.Author",
        "System.Music.Artist",
    };

    /// <summary>一次读取详情列需要的元数据（读不到时字段为空）。</summary>
    public sealed record FileMeta(
        string Title, DateTime? Taken, string Tags, int Rating, string Dimensions,
        long DurationSeconds, string Authors, int PixelArea);

    public static async Task<FileMeta?> ReadMetaAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var props = await file.Properties.RetrievePropertiesAsync(MetaKeys);

            DateTime? taken = null;
            if (props.TryGetValue("System.Photo.DateTaken", out var tv))
            {
                if (tv is DateTimeOffset dto) taken = dto.LocalDateTime;
                else if (tv is DateTime dt) taken = dt;
            }

            string tags = Join(props, "System.Keywords");

            int rating = 0;
            if (props.TryGetValue("System.Rating", out var rv) && rv is uint ru && ru > 0)
                rating = Math.Min(5, (int)Math.Ceiling(ru / 20.0));

            string dims = "";
            if (props.TryGetValue("System.Image.Dimensions", out var dv) && dv is string ds)
                dims = CleanText(ds);

            int w = ToInt(props, "System.Video.FrameWidth");
            int h = ToInt(props, "System.Video.FrameHeight");
            int area = 0;
            if (w > 0 && h > 0)
            {
                if (dims.Length == 0) dims = $"{w} × {h}";
                area = w * h;
            }
            else if (dims.Length > 0)
            {
                area = ParseArea(dims);
            }

            long seconds = 0;
            if (props.TryGetValue("System.Media.Duration", out var dur) && dur is ulong u)
                seconds = (long)(u / 10_000_000UL);

            string authors = Join(props, "System.Author");
            if (authors.Length == 0) authors = Join(props, "System.Music.Artist");

            string title = Join(props, "System.Title");
            return new FileMeta(title, taken, tags, rating, dims, seconds, authors, area);
        }
        catch
        {
            return null;
        }
    }

    private static string Join(IDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var value) || value == null) return "";
        if (value is string[] arr) return string.Join("; ", arr);
        return value.ToString() ?? "";
    }

    /// <summary>去掉属性值里的方向控制符（尺寸字符串常带 LTR/RTL 标记）。</summary>
    private static string CleanText(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsControl(c) || c is '\u202A' or '\u202B' or '\u202C' or '\u200E' or '\u200F')
                continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static int ToInt(IDictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var value) || value == null) return 0;
        try { return Convert.ToInt32(value); } catch { return 0; }
    }

    private static int ParseArea(string dims)
    {
        try
        {
            var parts = dims.Split(new[] { '×', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2
                && int.TryParse(parts[0].Trim(), out int w)
                && int.TryParse(parts[1].Trim(), out int h))
                return w * h;
        }
        catch { }
        return 0;
    }

    /// <summary>秒 → 显示文本（mm:ss / h:mm:ss）。</summary>
    public static string FormatSeconds(long seconds)
    {
        if (seconds <= 0) return "";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    /// <summary>写回标题 / 标签 / 评级（1-5 星，0 = 未评级）。成功返回 null。</summary>
    public static async Task<string?> SaveMetaAsync(string path, string title, string tags, int stars)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var props = new Dictionary<string, object>
            {
                ["System.Title"] = title ?? "",
                ["System.Keywords"] = string.IsNullOrWhiteSpace(tags)
                    ? Array.Empty<string>()
                    : tags.Split(new[] { ';', ',', '，', '；' },
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                // Windows 评级范围 0-99：1 星=1、2 星=25、3 星=50、4 星=75、5 星=99
                ["System.Rating"] = (uint)(stars <= 0 ? 0 : stars >= 5 ? 99 : (stars - 1) * 25 + 1),
            };
            await file.Properties.SavePropertiesAsync(props);
            return null;
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            if (string.IsNullOrWhiteSpace(msg))
                msg = $"系统拒绝了写入（0x{ex.HResult:X8}），该文件类型可能不支持元数据编辑";
            return msg;
        }
    }

    private static string Format(string key, object value)
    {
        try
        {
            switch (value)
            {
                case string s:
                    return s;
                case string[] arr when arr.Length > 0:
                    return string.Join("; ", arr);
                case ulong u when key == "System.Media.Duration":
                    return FormatDuration(u);
                case ulong u:
                    return u.ToString();
                case uint u:
                    return u.ToString();
                case int i:
                    return i.ToString();
                case double d:
                    return d.ToString("0.##");
                case DateTimeOffset dto:
                    return dto.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
                case System.DateTime dt:
                    return dt.ToString("yyyy/MM/dd HH:mm");
                default:
                    return value.ToString() ?? "";
            }
        }
        catch
        {
            return "";
        }
    }

    private static string FormatDuration(ulong hundredNs)
    {
        var ts = TimeSpan.FromTicks((long)hundredNs);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }
}
