using System.Runtime.InteropServices;
using System.Windows.Input;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 检测某个手势是否已被其他程序注册为系统级热键。
/// 只把 Win32 1409（ERROR_HOTKEY_ALREADY_REGISTERED）视为“已占用”，
/// 其余失败（如保留键、无法解析）不误报。
/// </summary>
public static class HotkeyConflictService
{
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;

    private static int _probeId = 0x3F00;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>判断手势是否已被其他程序占用；空手势或无法解析时返回 false。</summary>
    public static bool IsOccupied(string? gesture)
    {
        if (!TryParse(gesture, out uint modifiers, out uint virtualKey)) return false;

        int id = Interlocked.Increment(ref _probeId);
        bool registered = RegisterHotKey(IntPtr.Zero, id, modifiers, virtualKey);
        if (registered)
        {
            UnregisterHotKey(IntPtr.Zero, id);
            return false;
        }

        return Marshal.GetLastWin32Error() == ErrorHotkeyAlreadyRegistered;
    }

    private static bool TryParse(string? gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        string normalized = ShortcutCatalog.Normalize(gesture);
        if (normalized.Length == 0) return false;

        Key key = Key.None;
        foreach (string part in normalized.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": modifiers |= ModControl; break;
                case "shift": modifiers |= ModShift; break;
                case "alt": modifiers |= ModAlt; break;
                case "win": modifiers |= ModWin; break;
                default:
                    if (!Enum.TryParse(part, ignoreCase: true, out key) || key == Key.None)
                        return false;
                    break;
            }
        }

        if (key == Key.None) return false;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return false;

        virtualKey = (uint)vk;
        return true;
    }
}
