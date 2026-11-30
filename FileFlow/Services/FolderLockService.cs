using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FileFlow.Services;

/// <summary>单个文件夹的锁记录：独立密码只存哈希，明文归档在私密空间的密码簿里。</summary>
public sealed class FolderLock
{
    public string Path { get; set; } = "";
    public string Salt { get; set; } = "";
    public int Iterations { get; set; } = 150000;
    public string Hash { get; set; } = "";
    public string CreatedAt { get; set; } = "";

    /// <summary>acl = 拒绝读取（默认）；hide = 仅隐藏，不修改权限。</summary>
    public string Mode { get; set; } = "acl";
}

/// <summary>
/// 文件夹锁：锁定时对目录加 ACL 拒绝读取（内容对系统其他程序不可见），
/// 解锁需要该文件夹自己的密码；密码明文记录在私密空间的「文件夹密码簿.txt」。
/// </summary>
public static class FolderLockService
{
    private static readonly string MetaPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow", "folder-locks.json");

    private static List<FolderLock>? _cache;
    private static readonly HashSet<string> SessionUnlocked = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<FolderLock> All
    {
        get { Load(); return _cache!; }
    }

    public static bool AnyUnlocked => SessionUnlocked.Count > 0;

    public static FolderLock? Find(string path)
    {
        string full = Normalize(path);
        Load();
        return _cache!.FirstOrDefault(l => string.Equals(l.Path, full, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsLockedPath(string path) => Find(path) != null;

    /// <summary>已上锁且本次会话还没解锁（用于徽标与菜单文案）。</summary>
    public static bool IsEffectiveLocked(string path)
        => IsLockedPath(path) && !SessionUnlocked.Contains(Normalize(path));

    public static bool IsSessionUnlocked(string path) => SessionUnlocked.Contains(Normalize(path));

    /// <summary>路径落在任意一个已上锁目录内部（含自身）。</summary>
    public static bool IsUnderLocked(string path)
    {
        string full = Normalize(path);
        foreach (var l in All)
        {
            if (full.Equals(l.Path, StringComparison.OrdinalIgnoreCase)) return true;
            if (full.StartsWith(l.Path + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>返回包含该路径的锁根目录；没有则返回 null。</summary>
    public static string? LockRootOf(string path)
    {
        string full = Normalize(path);
        foreach (var l in All)
        {
            if (full.Equals(l.Path, StringComparison.OrdinalIgnoreCase)) return l.Path;
            if (full.StartsWith(l.Path + "\\", StringComparison.OrdinalIgnoreCase)) return l.Path;
        }
        return null;
    }

    // ============================================================ 上锁 / 解锁

    public static void LockFolder(string path, string password, string mode = "acl")
    {
        string full = Normalize(path);
        Load();
        var list = _cache!;

        var entry = list.FirstOrDefault(l => string.Equals(l.Path, full, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new FolderLock { Path = full };
            list.Add(entry);
        }
        else
        {
            // 改密码或切换模式前，先按旧模式解除保护，避免旧 ACL 残留。
            ReleaseLock(entry);
        }

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        entry.Salt = Convert.ToBase64String(salt);
        entry.Hash = Convert.ToBase64String(Derive(password, salt, entry.Iterations));
        entry.CreatedAt = DateTime.Now.ToString("yyyy/MM/dd HH:mm");
        entry.Mode = mode == "hide" ? "hide" : "acl";

        Save();
        ApplyLock(entry);
        SessionUnlocked.Remove(full);
    }

    public static bool Verify(string path, string password)
    {
        var entry = Find(path);
        if (entry == null) return false;
        try
        {
            byte[] salt = Convert.FromBase64String(entry.Salt);
            byte[] expect = Convert.FromBase64String(entry.Hash);
            return CryptographicOperations.FixedTimeEquals(expect, Derive(password, salt, entry.Iterations));
        }
        catch
        {
            return false;
        }
    }

    public static bool UnlockFolder(string path, string password)
    {
        var entry = Find(path);
        if (entry == null || !Verify(path, password)) return false;

        ReleaseLock(entry);
        SessionUnlocked.Add(entry.Path);
        return true;
    }

    public static void Relock(string path)
    {
        var entry = Find(path);
        if (entry == null) return;

        ApplyLock(entry);
        SessionUnlocked.Remove(entry.Path);
    }

    /// <summary>彻底取消该文件夹的锁（移除拒绝项/隐藏属性与登记记录，保留文件）。</summary>
    public static void RemoveLock(string path)
    {
        var entry = Find(path);
        if (entry == null) return;

        // 不依赖当前记录的模式，清理两种保护，兼容模式切换留下的旧状态。
        try { VaultService.RemoveReadDeny(entry.Path); } catch { }
        try { SetHidden(entry.Path, false); } catch { }
        _cache!.RemoveAll(l => string.Equals(l.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
        SessionUnlocked.Remove(entry.Path);
        Save();
    }

    /// <summary>按锁的模式加锁：acl 拒绝读取，hide 只加隐藏属性。</summary>
    private static void ApplyLock(FolderLock entry)
    {
        if (entry.Mode == "hide") SetHidden(entry.Path, true);
        else VaultService.DenyRead(entry.Path);
    }

    /// <summary>按锁的模式解除：acl 移除拒绝项，hide 去掉隐藏属性。</summary>
    private static void ReleaseLock(FolderLock entry)
    {
        if (entry.Mode == "hide") SetHidden(entry.Path, false);
        else VaultService.RemoveReadDeny(entry.Path);
    }

    private static void SetHidden(string path, bool hidden)
    {
        if (!Directory.Exists(path)) return;

        var attrs = File.GetAttributes(path);
        attrs = hidden ? attrs | FileAttributes.Hidden : attrs & ~FileAttributes.Hidden;
        File.SetAttributes(path, attrs);
    }

    /// <summary>重新锁定本次会话解锁过的文件夹。</summary>
    public static void RelockUnlocked()
    {
        foreach (string path in SessionUnlocked.ToList())
        {
            try
            {
                var entry = Find(path);
                if (entry != null) ApplyLock(entry);
            }
            catch
            {
                // 目录已被删除/移动时忽略
            }
        }
        SessionUnlocked.Clear();
    }

    /// <summary>启动时把所有登记过的文件夹锁重新加上（修复上次强制退出留下的解锁状态）。</summary>
    public static void LockAll()
    {
        foreach (var entry in All)
        {
            try
            {
                if (Directory.Exists(entry.Path)) ApplyLock(entry);
            }
            catch
            {
                // 单个目录失败不影响其它
            }
        }
        SessionUnlocked.Clear();
    }

    // ============================================================ 安全边界

    /// <summary>拒绝锁定系统关键目录、盘根、用户目录本身，以及私密空间的上级目录。</summary>
    public static bool IsSensitive(string path)
    {
        string full;
        try { full = Normalize(path); } catch { return true; }

        string root = Path.GetPathRoot(full)?.TrimEnd('\\') ?? "";
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;

        string vault = Path.GetFullPath(VaultService.VaultPath).TrimEnd('\\');
        if (full.StartsWith(vault + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        if (vault.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)) return true;   // 私密空间的祖先

        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.Windows,
                     Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.ApplicationData,
                 })
        {
            string p = Environment.GetFolderPath(folder).TrimEnd('\\');
            if (p.Length > 0 && full.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // ============================================================ 存储

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd('\\');

    private static void Load()
    {
        if (_cache != null) return;
        try
        {
            _cache = File.Exists(MetaPath)
                ? JsonSerializer.Deserialize<List<FolderLock>>(File.ReadAllText(MetaPath)) ?? new List<FolderLock>()
                : new List<FolderLock>();
        }
        catch
        {
            _cache = new List<FolderLock>();
        }
    }

    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MetaPath)!);
        string tmp = MetaPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_cache, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, MetaPath, overwrite: true);
        try { File.SetAttributes(MetaPath, FileAttributes.Hidden); } catch { }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
}
