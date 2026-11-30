using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace FileFlow.Services;

/// <summary>
/// 私密空间：目录始终隐藏（隐藏 + 系统属性），加密码校验；
/// 锁定时用 ACL 显式拒绝当前用户读取，解锁时移除该拒绝项。
/// 浅层模式（shallow）：只做隐藏 + ACL，这是「防误看」级别。
/// 深度模式（deep）：文件内容用 AES-256-GCM 加密、文件名藏进加密索引，
/// 解锁后资源管理器里也只能看到随机名的密文 blob，无法使用。
/// </summary>
public static class VaultService
{
    /// <summary>测试/调试用根目录覆盖（FF_VAULT_ROOT），把私密空间整体挪到指定目录。</summary>
    private static string BaseDir(string leaf)
    {
        string? over = Environment.GetEnvironmentVariable("FF_VAULT_ROOT");
        if (!string.IsNullOrWhiteSpace(over)) return Path.Combine(over, leaf);
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileFlow", leaf);
    }

    private static string MetaDir()
    {
        string? over = Environment.GetEnvironmentVariable("FF_VAULT_ROOT");
        if (!string.IsNullOrWhiteSpace(over)) return over;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow");
    }

    public static string VaultPath { get; } = BaseDir("Vault");

    public static string MetaPath { get; } = Path.Combine(MetaDir(), "vault.json");

    /// <summary>深度模式解密出的临时文件目录（锁定 / 退出时清空）。</summary>
    public static string TempPath { get; } = BaseDir("VaultTemp");

    /// <summary>目录或配置任一存在即视为已创建。</summary>
    public static bool Created => File.Exists(MetaPath) || Directory.Exists(VaultPath);

    public static bool IsLocked => ReadMeta()?.Locked ?? true;

    /// <summary>当前加密模式（仅已创建时有意义）。</summary>
    public static string Mode => ReadMeta()?.Mode is "deep" ? "deep" : "shallow";

    /// <summary>深度模式是否已解锁（密钥在内存中）。</summary>
    public static bool DeepUnlocked => _fileKey != null && _index != null;

    private sealed class Meta
    {
        public int Version { get; set; } = 1;
        public string Salt { get; set; } = "";
        public int Iterations { get; set; } = 150000;
        public string Hash { get; set; } = "";
        public bool Locked { get; set; } = true;
        public string Mode { get; set; } = "shallow";
        /// <summary>深度模式的文件密钥 KDF 盐（Base64）。</summary>
        public string FileSalt { get; set; } = "";
    }

    private sealed class VaultEntry
    {
        public string Name { get; set; } = "";
        public string Blob { get; set; } = "";
        public long Size { get; set; }
        public DateTime Modified { get; set; }
    }

    // 深度模式的运行时状态：密钥与索引只在解锁期间存在于内存
    private static byte[]? _fileKey;
    private static Dictionary<string, VaultEntry>? _index;   // key = 原名（忽略大小写）
    private static readonly string BlobExt = ".bin";

    // ============================================================ 创建 / 校验 / 解锁

    public static void Create(string password, string mode = "shallow")
    {
        if (Created) throw new InvalidOperationException("私密空间已存在");

        Directory.CreateDirectory(VaultPath);
        SetHidden();

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var meta = new Meta
        {
            Salt = Convert.ToBase64String(salt),
            Hash = Convert.ToBase64String(Derive(password, salt, 150000)),
            Locked = true,
            Mode = mode == "deep" ? "deep" : "shallow",
            FileSalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
        };
        WriteMeta(meta);

        ApplyDeny();       // 先锁上，确认 ACL 可用；失败会抛出，由调用方提示
    }

    public static bool Verify(string password)
    {
        var meta = ReadMeta();
        if (meta == null) return false;
        try
        {
            byte[] salt = Convert.FromBase64String(meta.Salt);
            byte[] expect = Convert.FromBase64String(meta.Hash);
            byte[] actual = Derive(password, salt, meta.Iterations);
            return CryptographicOperations.FixedTimeEquals(expect, actual);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>直接移除读取限制（密码已校验或应用退出时的补偿清理）。</summary>
    public static void Unlock()
    {
        RemoveDeny();
        var meta = ReadMeta();
        if (meta != null && meta.Locked)
        {
            meta.Locked = false;
            WriteMeta(meta);
        }
    }

    /// <summary>校验密码并解锁。深度模式同时派生文件密钥并加载加密索引。</summary>
    public static bool Unlock(string password)
    {
        var meta = ReadMeta();
        if (meta == null || !VerifyWithMeta(meta, password)) return false;

        if (meta.Mode != "deep")
        {
            Unlock();
            return true;
        }

        byte[]? key = null;
        try
        {
            byte[] salt = Convert.FromBase64String(meta.FileSalt);
            key = Rfc2898DeriveBytes.Pbkdf2(password, salt, meta.Iterations, HashAlgorithmName.SHA256, 32);

            // 读取索引必须暂时解除 ACL；只有索引完整加载后才写入解锁状态。
            RemoveDeny();
            if (_fileKey != null) CryptographicOperations.ZeroMemory(_fileKey);
            _fileKey = key;
            LoadIndex();
            meta.Locked = false;
            WriteMeta(meta);
            return true;
        }
        catch
        {
            // 解锁失败必须 fail-closed，且不能留下密钥、部分索引或临时明文。
            if (_fileKey != null) CryptographicOperations.ZeroMemory(_fileKey);
            if (key != null && !ReferenceEquals(key, _fileKey)) CryptographicOperations.ZeroMemory(key);
            _fileKey = null;
            _index = null;
            CleanupTemp();
            try
            {
                SetHidden();
                ApplyDeny();
            }
            finally
            {
                meta.Locked = true;
                WriteMeta(meta);
            }
            throw;
        }
    }

    private static bool VerifyWithMeta(Meta meta, string password)
    {
        try
        {
            byte[] salt = Convert.FromBase64String(meta.Salt);
            byte[] expect = Convert.FromBase64String(meta.Hash);
            byte[] actual = Derive(password, salt, meta.Iterations);
            return CryptographicOperations.FixedTimeEquals(expect, actual);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 锁定私密空间。深度模式写回加密索引、清零内存密钥并清理临时解密副本。
    /// 返回未能删除（仍被其他程序占用）的临时副本数量——这些副本仍留在磁盘上。
    /// 注意：清零的只是内存中的密钥，磁盘上的密文 blob 与加密索引原样保留。
    /// </summary>
    public static int Lock()
    {
        // 深度模式：写回加密索引、清掉内存密钥
        if (_fileKey != null)
        {
            try { SaveIndex(); } catch { }
            CryptographicOperations.ZeroMemory(_fileKey);
            _fileKey = null;
            _index = null;
        }

        // 每次锁定都尝试清理临时解密目录（包括上次异常退出留下的残留）
        int leftover = CleanupTemp();

        if (!Directory.Exists(VaultPath)) Directory.CreateDirectory(VaultPath);
        SetHidden();
        ApplyDeny();

        var meta = ReadMeta();
        if (meta != null && !meta.Locked)
        {
            meta.Locked = true;
            WriteMeta(meta);
        }

        return leftover;
    }

    /// <summary>应用退出时的补偿清理：清空临时解密目录。</summary>
    public static void CleanupOnExit()
    {
        try { if (_fileKey != null) SaveIndex(); } catch { }
        CleanupTemp();
    }

    public static bool IsInside(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); } catch { return false; }
        string root = Path.GetFullPath(VaultPath);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
               || full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================ ACL

    private static SecurityIdentifier CurrentSid =>
        WindowsIdentity.GetCurrent().User ?? new SecurityIdentifier(WellKnownSidType.WorldSid, null);

    private static void ApplyDeny()
    {
        DenyRead(VaultPath, includeAttributes: true);
    }

    private static void RemoveDeny()
    {
        RemoveReadDeny(VaultPath);
    }

    /// <summary>对目录加「拒绝读取」，并向下继承。只拒绝读取类权限，保留 WRITE_DAC，应用才能自己解除。</summary>
    internal static void DenyRead(string path, bool includeAttributes = false)
    {
        var dir = new DirectoryInfo(path);
        var sec = dir.GetAccessControl(AccessControlSections.Access);
        var sid = CurrentSid;

        // 先清掉同 SID 的旧拒绝项，保证可重复调用
        foreach (FileSystemAccessRule r in sec.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            if (r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(sid))
                sec.RemoveAccessRuleSpecific(r);
        }

        var rights = FileSystemRights.ListDirectory | FileSystemRights.ReadData;
        if (includeAttributes)
            rights |= FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes;

        sec.AddAccessRule(new FileSystemAccessRule(
            sid,
            rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Deny));

        dir.SetAccessControl(sec);
    }

    /// <summary>移除本应用给目录加的拒绝项（只动当前用户 SID 的显式拒绝）。</summary>
    internal static void RemoveReadDeny(string path)
    {
        if (!Directory.Exists(path)) return;

        var dir = new DirectoryInfo(path);
        var sec = dir.GetAccessControl(AccessControlSections.Access);
        var sid = CurrentSid;

        var rules = new List<FileSystemAccessRule>();
        foreach (FileSystemAccessRule r in sec.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            if (r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(sid))
                rules.Add(r);
        }

        foreach (var r in rules) sec.RemoveAccessRuleSpecific(r);
        if (rules.Count > 0) dir.SetAccessControl(sec);
    }

    private static void SetHidden()
    {
        try
        {
            File.SetAttributes(VaultPath, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
        }
        catch
        {
            // 属性设置失败不影响密码与 ACL 保护
        }
    }

    // ============================================================ 密码簿

    public const string BookFileName = "文件夹密码簿.txt";

    /// <summary>
    /// 把单个文件夹的密码明文追加进私密空间的密码簿（不存在则自动创建）。
    /// 调用前必须先解锁私密空间（写入路径受 ACL 保护）。
    /// </summary>
    public static void WriteBookEntry(string folderPath, string password, string action)
    {
        Directory.CreateDirectory(VaultPath);
        string stamp = DateTime.Now.ToString("yyyy/MM/dd HH:mm");

        string line = $"{stamp}\t{action}\t{folderPath}\t{password}";

        // 深度模式：密码簿也是加密条目；浅层模式：普通明文 txt
        if (Mode == "deep" && DeepUnlocked)
        {
            var sb = new System.Text.StringBuilder();
            string? existing = ReadBook();
            if (existing != null)
            {
                sb.Append(existing.TrimEnd());
                sb.AppendLine();
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine("FileFlow 文件夹密码簿（自动生成）");
                sb.AppendLine("说明：这里明文记录你为单个文件夹设置的密码。只需记住私密空间密码，解锁后打开本文件即可找回。");
                sb.AppendLine();
                sb.AppendLine("时间\t操作\t文件夹\t密码");
            }
            sb.AppendLine(line);
            WriteBook(sb.ToString());
            return;
        }

        string book = Path.Combine(VaultPath, BookFileName);

        var sb2 = new System.Text.StringBuilder();
        if (File.Exists(book))
        {
            sb2.Append(File.ReadAllText(book).TrimEnd());
            sb2.AppendLine();
        }
        else
        {
            sb2.AppendLine("FileFlow 文件夹密码簿（自动生成）");
            sb2.AppendLine("说明：这里明文记录你为单个文件夹设置的密码。只需记住私密空间密码，解锁后打开本文件即可找回。");
            sb2.AppendLine();
            sb2.AppendLine("时间\t操作\t文件夹\t密码");
        }

        sb2.AppendLine(line);
        File.WriteAllText(book, sb2.ToString(), new System.Text.UTF8Encoding(true));
    }

    // ============================================================ 元数据

    private static Meta? ReadMeta()
    {
        try
        {
            if (!File.Exists(MetaPath)) return null;
            return JsonSerializer.Deserialize<Meta>(File.ReadAllText(MetaPath));
        }
        catch
        {
            return null;
        }
    }

    private static void WriteMeta(Meta meta)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MetaPath)!);
        string tmp = MetaPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, MetaPath, overwrite: true);
        try { File.SetAttributes(MetaPath, FileAttributes.Hidden); } catch { }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    // ============================================================ 深度加密模式

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Magic = [0x46, 0x46, 0x56, 0x45];   // "FFVE"

    /// <summary>路径是否是深度模式的私密空间根目录（应用内显示虚拟文件列表）。</summary>
    public static bool IsVaultRoot(string? path)
    {
        if (string.IsNullOrEmpty(path) || Mode != "deep" || IsLocked || !DeepUnlocked) return false;
        try { return Path.GetFullPath(path.TrimEnd('\\')).Equals(
            Path.GetFullPath(VaultPath.TrimEnd('\\')), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>路径是否是深度模式的虚拟文件（VaultPath\原名）。</summary>
    public static bool IsVirtualPath(string? path)
    {
        if (path == null) return false;
        if (!IsVaultRoot(Path.GetDirectoryName(path))) return false;
        string name = Path.GetFileName(path);
        return _index!.ContainsKey(name);
    }

    /// <summary>深度模式虚拟条目列表（应用内文件列表用）。</summary>
    public static List<Models.FileItem> ListVirtual()
    {
        var list = new List<Models.FileItem>();
        if (_index == null) return list;

        foreach (var e in _index.Values)
        {
            list.Add(new Models.FileItem
            {
                Name = e.Name,
                FullPath = Path.Combine(VaultPath, e.Name),
                IsDir = false,
                Size = e.Size,
                Modified = e.Modified,
                Ext = Path.GetExtension(e.Name).TrimStart('.').ToLowerInvariant(),
            });
        }
        return list;
    }

    /// <summary>
    /// 把文件（或文件夹，递归平铺其中的文件）加密收进私密空间。
    /// deleteSource=true（移动）删除原文件；false（复制）保留原文件。返回实际收纳的文件数。
    /// </summary>
    public static int EncryptIn(string srcPath, bool deleteSource = true)
    {
        EnsureUnlockedDeep();

        int count = 0;
        if (Directory.Exists(srcPath))
        {
            foreach (var f in Directory.EnumerateFiles(srcPath, "*", SearchOption.AllDirectories))
            {
                if (EncryptFileIn(f, deleteSource)) count++;
            }
            if (deleteSource)
            {
                try { Directory.Delete(srcPath, recursive: true); } catch { }
            }
        }
        else if (File.Exists(srcPath))
        {
            if (EncryptFileIn(srcPath, deleteSource)) count++;
        }
        SaveIndex();
        return count;
    }

    private static bool EncryptFileIn(string srcPath, bool deleteSource)
    {
        try
        {
            string name = Path.GetFileName(srcPath);
            if (_index!.ContainsKey(name))
                name = UniqueEntryName(name);

            string blobName = Guid.NewGuid().ToString("N") + BlobExt;
            byte[] plain = File.ReadAllBytes(srcPath);
            File.WriteAllBytes(Path.Combine(VaultPath, blobName), EncryptBytes(plain));

            var fi = new FileInfo(srcPath);
            _index[name] = new VaultEntry
            {
                Name = name,
                Blob = blobName,
                Size = plain.Length,
                Modified = fi.LastWriteTime,
            };

            if (deleteSource) File.Delete(srcPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string UniqueEntryName(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (!_index!.ContainsKey(candidate)) return candidate;
        }
    }

    /// <summary>把虚拟条目解密输出到目标目录。deleteSource=true（移动语义）时删除 blob。返回实际目标路径。</summary>
    public static string DecryptOut(string virtualPath, string destDir, bool deleteSource)
    {
        EnsureUnlockedDeep();
        var e = EntryOf(virtualPath);

        string dest = Path.Combine(destDir, e.Name);
        if (File.Exists(dest))
            dest = Path.Combine(destDir, UniqueEntryName(e.Name));

        File.WriteAllBytes(dest, DecryptBlob(e.Blob));

        if (deleteSource)
        {
            DeleteEntry(e);
            SaveIndex();
        }
        return dest;
    }

    /// <summary>解密到临时文件（打开 / 预览用）。锁定或退出时清空。</summary>
    public static string ResolveToTemp(string virtualPath)
    {
        EnsureUnlockedDeep();
        var e = EntryOf(virtualPath);

        Directory.CreateDirectory(TempPath);
        string dir = Path.Combine(TempPath, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, e.Name);
        File.WriteAllBytes(temp, DecryptBlob(e.Blob));
        return temp;
    }

    public static void RenameVirtual(string oldName, string newName)
    {
        EnsureUnlockedDeep();
        if (!_index!.TryGetValue(oldName, out var e))
            throw new FileNotFoundException(null, oldName);
        if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase) && _index.ContainsKey(newName))
            throw new IOException("已存在同名文件");

        _index.Remove(oldName);
        e.Name = newName;
        _index[newName] = e;
        SaveIndex();
    }

    /// <summary>永久删除虚拟条目（不进回收站——回收站会暴露原文件名）。</summary>
    public static void DeleteVirtual(IEnumerable<string> virtualPaths)
    {
        EnsureUnlockedDeep();
        foreach (var p in virtualPaths)
        {
            try { DeleteEntry(EntryOf(p)); } catch { }
        }
        SaveIndex();
    }

    /// <summary>深度模式下的密码簿：读出当前内容（明文，调用方追加后再写回）。</summary>
    public static string? ReadBook()
    {
        if (_index == null || !_index.TryGetValue(BookFileName, out var e)) return null;
        return System.Text.Encoding.UTF8.GetString(DecryptBlob(e.Blob));
    }

    /// <summary>深度模式下的密码簿：整篇写回并重新加密。</summary>
    public static void WriteBook(string content)
    {
        EnsureUnlockedDeep();
        if (_index!.TryGetValue(BookFileName, out var e))
        {
            byte[] plain = System.Text.Encoding.UTF8.GetBytes(content);
            File.WriteAllBytes(Path.Combine(VaultPath, e.Blob), EncryptBytes(plain));
            e.Size = plain.Length;
            e.Modified = DateTime.Now;
        }
        else
        {
            string blobName = Guid.NewGuid().ToString("N") + BlobExt;
            byte[] plain = System.Text.Encoding.UTF8.GetBytes(content);
            File.WriteAllBytes(Path.Combine(VaultPath, blobName), EncryptBytes(plain));
            _index[BookFileName] = new VaultEntry
            {
                Name = BookFileName,
                Blob = blobName,
                Size = plain.Length,
                Modified = DateTime.Now,
            };
        }
        SaveIndex();
    }

    /// <summary>切换加密模式（必须在解锁状态调用）。返回是否成功。</summary>
    public static bool ConvertMode(string targetMode)
    {
        string mode = targetMode == "deep" ? "deep" : "shallow";
        var meta = ReadMeta();
        if (meta == null || meta.Locked || meta.Mode == mode) return false;

        try
        {
            if (mode == "deep")
            {
                // 浅层 → 深度：为已有文件生成密钥与索引，逐一加密
                meta.FileSalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                meta.Mode = "deep";
                WriteMeta(meta);
                // 调用方随后会用当前密码调用 DeriveKeyForConvert 派生密钥
            }
            else
            {
                // 深度 → 浅层：需要密钥在内存中（已解锁），把所有条目解密回明文文件
                if (_fileKey == null || _index == null) return false;
                foreach (var e in _index.Values.ToList())
                {
                    string dest = Path.Combine(VaultPath, e.Name);
                    if (File.Exists(dest)) continue;
                    File.WriteAllBytes(dest, DecryptBlob(e.Blob));
                    try { File.Delete(Path.Combine(VaultPath, e.Blob)); } catch { }
                }
                _index.Clear();
                CryptographicOperations.ZeroMemory(_fileKey);
                _fileKey = null;
                meta.Mode = "shallow";
                meta.FileSalt = "";   // 浅层不再需要文件密钥盐
                WriteMeta(meta);
                // 删除加密索引，避免浅层模式残留 index.enc
                try { if (File.Exists(IndexPath)) File.Delete(IndexPath); } catch { }
                SetHidden();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>切换到深度模式后，用密码派生密钥并把 vault 现有明文文件全部收编。</summary>
    public static int AdoptPlaintext(string password)
    {
        var meta = ReadMeta();
        if (meta == null || meta.Mode != "deep") return 0;

        byte[] salt = Convert.FromBase64String(meta.FileSalt);
        _fileKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, meta.Iterations, HashAlgorithmName.SHA256, 32);
        _index = new Dictionary<string, VaultEntry>(StringComparer.OrdinalIgnoreCase);

        int count = 0;
        foreach (var f in Directory.EnumerateFiles(VaultPath).Where(p => !p.EndsWith(BlobExt, StringComparison.OrdinalIgnoreCase)))
        {
            if (EncryptFileIn(f, deleteSource: true)) count++;
        }
        SaveIndex();
        return count;
    }

    // ------------------------------------------------------------ 内部实现

    private static void EnsureUnlockedDeep()
    {
        if (_fileKey == null || _index == null)
            throw new InvalidOperationException("私密空间未解锁");
    }

    private static VaultEntry EntryOf(string virtualPath)
    {
        string name = Path.GetFileName(virtualPath);
        if (_index == null || !_index.TryGetValue(name, out var e))
            throw new FileNotFoundException(null, name);
        return e;
    }

    private static void DeleteEntry(VaultEntry e)
    {
        try { File.Delete(Path.Combine(VaultPath, e.Blob)); } catch { }
        _index!.Remove(e.Name);
    }

    private static string IndexPath => Path.Combine(VaultPath, "index.enc");

    private static void LoadIndex()
    {
        _index = new Dictionary<string, VaultEntry>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(IndexPath)) return;

        try
        {
            byte[] plain = DecryptBytes(File.ReadAllBytes(IndexPath));
            var entries = JsonSerializer.Deserialize<List<VaultEntry>>(plain) ?? new();
            foreach (var e in entries) _index[e.Name] = e;
        }
        catch
        {
            throw new InvalidOperationException("加密索引损坏或密码已变更");
        }
    }

    private static void SaveIndex()
    {
        if (_fileKey == null || _index == null) return;
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(_index.Values.ToList());
        string tmp = IndexPath + ".tmp";
        File.WriteAllBytes(tmp, EncryptBytes(plain));
        File.Move(tmp, IndexPath, overwrite: true);
    }

    /// <summary>blob 封装：Magic(4) + Nonce(12) + 密文 + Tag(16)。</summary>
    private static byte[] EncryptBytes(byte[] plain)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[TagSize];

        using var aes = new AesGcm(_fileKey!, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);

        byte[] outBuf = new byte[Magic.Length + NonceSize + plain.Length + TagSize];
        Buffer.BlockCopy(Magic, 0, outBuf, 0, Magic.Length);
        Buffer.BlockCopy(nonce, 0, outBuf, Magic.Length, NonceSize);
        Buffer.BlockCopy(cipher, 0, outBuf, Magic.Length + NonceSize, plain.Length);
        Buffer.BlockCopy(tag, 0, outBuf, Magic.Length + NonceSize + plain.Length, TagSize);
        return outBuf;
    }

    private static byte[] DecryptBytes(byte[] data)
    {
        if (data.Length < Magic.Length + NonceSize + TagSize || !data.AsSpan(0, 4).SequenceEqual(Magic))
            throw new InvalidDataException("不是有效的加密数据");

        int bodyLen = data.Length - Magic.Length - NonceSize - TagSize;
        byte[] plain = new byte[bodyLen];

        using var aes = new AesGcm(_fileKey!, TagSize);
        aes.Decrypt(
            data.AsSpan(Magic.Length, NonceSize),
            data.AsSpan(Magic.Length + NonceSize, bodyLen),
            data.AsSpan(data.Length - TagSize, TagSize),
            plain);
        return plain;
    }

    private static byte[] DecryptBlob(string blobName)
        => DecryptBytes(File.ReadAllBytes(Path.Combine(VaultPath, blobName)));

    /// <summary>删除临时解密目录。返回仍被占用、没能删除的文件数。</summary>
    private static int CleanupTemp()
    {
        try
        {
            if (!Directory.Exists(TempPath)) return 0;

            int leftover = 0;
            foreach (var f in Directory.EnumerateFiles(TempPath, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); }
                catch { leftover++; }   // 被其他程序打开中，留给下次清理
            }
            try { Directory.Delete(TempPath, recursive: true); } catch { }
            return leftover;
        }
        catch
        {
            return 0;
        }
    }
}
