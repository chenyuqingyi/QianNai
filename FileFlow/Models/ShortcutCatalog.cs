namespace FileFlow.Models;

/// <summary>一个可自定义的快捷键动作。</summary>
public sealed record ShortcutAction(string Id, string Label, string Default, string Group);

/// <summary>
/// 快捷键目录：原生资源管理器常用键位 + 本应用扩展键位。
/// 只负责手势字符串的存取、规范化和展示，不依赖 WPF，方便测试工程链接。
/// </summary>
public static class ShortcutCatalog
{
    public static readonly ShortcutAction[] All =
    {
        // 文件
        new("copy", "复制", "Ctrl+C", "文件"),
        new("cut", "剪切", "Ctrl+X", "文件"),
        new("paste", "粘贴", "Ctrl+V", "文件"),
        new("delete", "删除（回收站）", "Delete", "文件"),
        new("deletePermanent", "永久删除", "Shift+Delete", "文件"),
        new("rename", "重命名", "F2", "文件"),
        new("properties", "属性", "Alt+Enter", "文件"),
        new("newFolder", "新建文件夹", "Ctrl+Shift+N", "文件"),

        // 编辑 / 选择
        new("selectAll", "全选", "Ctrl+A", "编辑"),
        new("invertSelection", "反选", "Ctrl+Shift+I", "编辑"),
        new("undo", "撤销", "Ctrl+Z", "编辑"),
        new("redo", "重做", "Ctrl+Y", "编辑"),

        // 导航
        new("back", "后退", "Alt+Left", "导航"),
        new("forward", "前进", "Alt+Right", "导航"),
        new("up", "上一级", "Alt+Up", "导航"),
        new("refresh", "刷新", "F5", "导航"),
        new("addressBar", "聚焦地址栏", "Ctrl+L", "导航"),
        new("search", "聚焦搜索", "Ctrl+F", "导航"),

        // 视图
        new("preview", "预览面板", "Ctrl+P", "视图"),
        new("viewDetails", "详细信息视图", "Ctrl+1", "视图"),
        new("viewList", "列表视图", "Ctrl+2", "视图"),
        new("viewIcons", "图标视图", "Ctrl+3", "视图"),
        new("viewTiles", "平铺视图", "Ctrl+4", "视图"),
        new("fullscreen", "全屏", "F11", "视图"),
        new("dualPane", "双栏模式", "Ctrl+Shift+D", "视图"),
        new("multiSelect", "多选模式", "Ctrl+M", "视图"),
        new("zoomIn", "放大图标", "Ctrl+OemPlus", "视图"),
        new("zoomOut", "缩小图标", "Ctrl+OemMinus", "视图"),
        new("zoomReset", "重置图标大小", "Ctrl+D0", "视图"),

        // 标签页
        new("newTab", "新建标签页", "Ctrl+T", "标签页"),
        new("closeTab", "关闭标签页", "Ctrl+W", "标签页"),
        new("nextTab", "下一个标签页", "Ctrl+Tab", "标签页"),
        new("prevTab", "上一个标签页", "Ctrl+Shift+Tab", "标签页"),

        // 应用
        new("settings", "打开设置", "Ctrl+OemComma", "应用"),
    };

    public static ShortcutAction? Find(string id)
        => All.FirstOrDefault(a => a.Id == id);

    /// <summary>取当前生效手势；未自定义时用默认值，空字符串表示用户已清除绑定。</summary>
    public static string Get(AppState state, string id)
    {
        if (state.Shortcuts != null && state.Shortcuts.TryGetValue(id, out var custom))
            return Normalize(custom);
        return Normalize(Find(id)?.Default ?? "");
    }

    /// <summary>设置手势并清除其他动作上的同一手势，避免冲突。传空 = 取消绑定。</summary>
    public static void Assign(AppState state, string id, string gesture)
    {
        state.Shortcuts ??= new Dictionary<string, string>();
        string normalized = Normalize(gesture);
        state.Shortcuts[id] = normalized;

        if (normalized.Length == 0) return;
        foreach (var other in All)
        {
            if (other.Id == id) continue;
            if (string.Equals(Get(state, other.Id), normalized, StringComparison.OrdinalIgnoreCase))
                state.Shortcuts[other.Id] = "";
        }
    }

    /// <summary>规范化手势顺序：Ctrl+Shift+Alt+Win+Key。</summary>
    public static string Normalize(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "";

        bool ctrl = false, shift = false, alt = false, win = false;
        string key = "";
        foreach (string raw in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": ctrl = true; break;
                case "shift": shift = true; break;
                case "alt": alt = true; break;
                case "win": case "windows": win = true; break;
                default: key = raw; break;
            }
        }

        if (key.Length == 0) return "";
        if (key == "Add") key = "OemPlus";
        if (key == "Subtract") key = "OemMinus";
        if (key == "=") key = "OemPlus";
        if (key == "-") key = "OemMinus";
        if (key == ",") key = "OemComma";
        // 主键盘数字：用户写 Ctrl+1，运行时 WPF 给出 Ctrl+D1
        if (key.Length == 1 && key[0] >= '0' && key[0] <= '9')
            key = "D" + key;

        var parts = new List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (shift) parts.Add("Shift");
        if (alt) parts.Add("Alt");
        if (win) parts.Add("Win");
        parts.Add(key);
        return string.Join("+", parts);
    }

    /// <summary>用于界面展示的手势文本。</summary>
    public static string Display(string? gesture)
    {
        string g = Normalize(gesture);
        if (g.Length == 0) return "未设置";

        string[] parts = g.Split('+');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i] switch
            {
                "OemPlus" => "=",
                "OemMinus" => "-",
                "OemComma" => ",",
                "D0" => "0",
                "D1" => "1",
                "D2" => "2",
                "D3" => "3",
                "D4" => "4",
                "D5" => "5",
                "D6" => "6",
                "D7" => "7",
                "D8" => "8",
                "D9" => "9",
                "Back" => "Backspace",
                _ => parts[i],
            };
        }
        return string.Join(" + ", parts);
    }
}
