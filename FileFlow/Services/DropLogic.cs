using System.IO;
using System.Windows;

namespace FileFlow.Services;

/// <summary>
/// 拖放语义判定。抽成独立类是为了能脱离 UI 单元测试——
/// 这段逻辑一旦判错，用户的文件会被意外移动而不是复制，属于必须验证的部分。
/// </summary>
public static class DropLogic
{
    /// <summary>统一分隔符并去掉尾部斜杠：从不同来源拿到的路径可能混用 / 和 \。</summary>
    private static string Norm(string path) => path.Replace('/', '\\').TrimEnd('\\');

    public static bool IsSameOrInside(string candidate, string source)
    {
        string a = Norm(candidate);
        string b = Norm(source);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
               || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 按修饰键 + 是否同盘决定效果。
    /// Alt → 快捷方式；Ctrl → 复制；Shift → 移动；默认同盘移动、跨盘复制（与资源管理器一致）。
    /// </summary>
    public static DragDropEffects Resolve(IReadOnlyList<string> sources, string dest,
        bool ctrl, bool shift, bool alt)
    {
        if (sources.Count == 0) return DragDropEffects.None;
        if (string.IsNullOrWhiteSpace(dest)) return DragDropEffects.None;

        string target = Norm(dest);

        // 拖进自己、自己的子目录 → 不允许
        foreach (var s in sources)
            if (IsSameOrInside(target, s)) return DragDropEffects.None;

        // 原本就在这个文件夹里 → 没有意义
        bool allHere = sources.All(s => string.Equals(
            Norm(Path.GetDirectoryName(Norm(s)) ?? ""), target, StringComparison.OrdinalIgnoreCase));
        if (allHere) return DragDropEffects.None;

        if (alt) return DragDropEffects.Link;
        if (ctrl) return DragDropEffects.Copy;
        if (shift) return DragDropEffects.Move;

        string destRoot = Path.GetPathRoot(target) ?? "";
        bool sameVolume = sources.All(s =>
            string.Equals(Path.GetPathRoot(Norm(s)) ?? "", destRoot, StringComparison.OrdinalIgnoreCase));
        return sameVolume ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    public static DragDropEffects Resolve(IReadOnlyList<string> sources, string dest, DragDropKeyStates keys)
        => Resolve(sources, dest,
            (keys & DragDropKeyStates.ControlKey) != 0,
            (keys & DragDropKeyStates.ShiftKey) != 0,
            (keys & DragDropKeyStates.AltKey) != 0);
}
