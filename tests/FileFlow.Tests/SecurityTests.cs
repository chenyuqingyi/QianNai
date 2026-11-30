using System.IO;
using System.Text;
using FileFlow.Services;

namespace FileFlow.Tests;

internal static class SecurityTests
{
    private static string VaultPath => VaultService.VaultPath;
    private static string VaultMeta => VaultService.MetaPath;
    private static string VaultTemp => VaultService.TempPath;

    private static string LockFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow", "folder-locks.json");

    public static void RunAll()
    {
        T.Run("VAULT-01", "私密空间", "浅层模式创建/密码校验/锁定时拒绝访问", ShallowCreate);
        T.Run("VAULT-02", "私密空间", "浅层解锁后属性与读写正常", ShallowUnlock);
        T.Run("VAULT-03", "私密空间", "浅层模式密码簿明文记录", ShallowBook);
        T.Run("VAULT-04", "私密空间", "锁定清理临时目录（含被占用文件）", TempCleanup);
        T.Run("VAULT-05", "私密空间", "深度模式文件内容与文件名加密", DeepEncrypt);
        T.Run("VAULT-06", "私密空间", "深度模式虚拟条目读取/重命名/删除", DeepVirtualOps);
        T.Run("VAULT-07", "私密空间", "深度模式锁定后索引持久化", DeepIndexPersist);
        T.Run("VAULT-08", "私密空间", "深度模式解密导出（复制/移动）", DeepDecryptOut);
        T.Run("VAULT-09", "私密空间", "深度模式密码簿加密存储", DeepBook);
        T.Run("VAULT-10", "私密空间", "深度转浅层后明文可读", ConvertDeepToShallow);
        T.Run("VAULT-11", "私密空间", "深度转浅层不残留加密索引文件", ConvertNoIndexResidue);
        T.Run("VAULT-12", "私密空间", "浅层转深度收编已有明文", ConvertShallowToDeep);
        T.Run("VAULT-13", "私密空间", "文件夹递归加密收纳", EncryptFolder);
        T.Run("VAULT-14", "私密空间", "路径边界 IsInside 判定", VaultInside);
        T.Run("VAULT-15", "私密空间", "深度模式错误密码无法解锁", DeepWrongPassword);

        T.Run("LOCK-01", "文件夹锁", "ACL 模式锁定时拒绝访问并显示锁徽标", LockAcl);
        T.Run("LOCK-02", "文件夹锁", "错误密码拒绝、正确密码解锁、重新锁定/彻底移除", LockLifecycle);
        T.Run("LOCK-03", "文件夹锁", "仅隐藏模式不改 ACL", LockHideMode);
        T.Run("LOCK-04", "文件夹锁", "子路径归属判定", LockContainment);
        T.Run("LOCK-05", "文件夹锁", "系统关键目录禁止加锁", LockSensitive);
        T.Run("LOCK-06", "文件夹锁", "LockAll 会重新锁定已解锁目录", LockAll);

        T.Run("DPAPI-01", "凭据保护", "DPAPI 加密/解密往返", DpapiRoundTrip);
        T.Run("DPAPI-02", "凭据保护", "篡改密文解密失败返回空", DpapiTampered);
        T.Run("DPAPI-03", "凭据保护", "空密码保持空", DpapiEmpty);
        T.Run("NET-01", "网络位置", "本地路径连通性探测成功", NetLocalOk);
        T.Run("NET-02", "网络位置", "不存在路径返回错误", NetMissing);
    }

    // ============================================================ 私密空间

    private static void ShallowCreate()
    {
        try
        {
            Fresh("shallow");
            Assert.True(VaultService.Created);
            Assert.True(VaultService.IsLocked);
            Assert.Equal("shallow", VaultService.Mode);
            Assert.True(VaultService.Verify("pw1234"));
            Assert.False(VaultService.Verify("wrong"));
            Assert.True(IsDenied(VaultPath), "锁定时私密空间应拒绝目录枚举");
        }
        finally { WipeVault(); }
    }

    private static void ShallowUnlock()
    {
        try
        {
            Fresh("shallow");
            Assert.False(VaultService.Unlock("wrong"));
            Assert.True(VaultService.IsLocked, "错误密码不应改变锁定状态");
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.False(VaultService.IsLocked);
            Assert.False(IsDenied(VaultPath), "解锁后应可访问");

            var attrs = File.GetAttributes(VaultPath);
            Assert.True((attrs & FileAttributes.Hidden) != 0, "应带隐藏属性");
            Assert.True((attrs & FileAttributes.System) != 0, "应带系统属性");

            string f = Path.Combine(VaultPath, "随手.txt");
            File.WriteAllText(f, "内容");
            Assert.Equal("内容", File.ReadAllText(f));
        }
        finally { WipeVault(); }
    }

    private static void ShallowBook()
    {
        try
        {
            Fresh("shallow");
            Assert.True(VaultService.Unlock("pw1234"));
            VaultService.WriteBookEntry(@"C:\资料\合同", "folder-pass", "设置");
            string book = Path.Combine(VaultPath, VaultService.BookFileName);
            Assert.True(File.Exists(book), "浅层模式密码簿应为明文文件");
            string text = File.ReadAllText(book);
            Assert.Contains(text, "folder-pass");
            Assert.Contains(text, @"C:\资料\合同");

            Assert.True(VaultService.Lock() >= 0);
            Assert.True(IsDenied(VaultPath), "锁定后密码簿应不可读");
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.Contains(File.ReadAllText(book), "folder-pass");
        }
        finally { WipeVault(); }
    }

    private static void TempCleanup()
    {
        try
        {
            Fresh("shallow");
            Assert.True(VaultService.Unlock("pw1234"));
            Directory.CreateDirectory(VaultTemp);
            string temp = Path.Combine(VaultTemp, "preview.tmp");
            File.WriteAllText(temp, "tmp");
            Assert.Equal(0, VaultService.Lock());
            Assert.False(File.Exists(temp), "锁定时应清理临时文件");

            Assert.True(VaultService.Unlock("pw1234"));
            Directory.CreateDirectory(VaultTemp);
            string busy = Path.Combine(VaultTemp, "busy.tmp");
            File.WriteAllText(busy, "busy");
            int leftover;
            using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                leftover = VaultService.Lock();
                Assert.True(leftover >= 1, "被占用文件应计入未能清理数量");
                Assert.True(File.Exists(busy), "被占用文件暂时保留");
            }
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.Equal(0, VaultService.Lock(), "占用解除后下一次锁定应清理干净");
            Assert.False(File.Exists(busy));
        }
        finally { WipeVault(); }
    }

    private static void DeepEncrypt()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.True(VaultService.DeepUnlocked);

            string src = T.Dir("deep_src");
            string secret = T.WriteFile(src, "绝密.txt", "机密内容ABC");
            int count = VaultService.EncryptIn(secret, deleteSource: true);
            Assert.Equal(1, count);
            Assert.False(File.Exists(secret), "移动语义应删除源文件");

            var files = Directory.GetFiles(VaultPath).Select(Path.GetFileName).ToList();
            Assert.True(files.Count >= 2, "应至少有密文 blob 和加密索引");
            foreach (string? name in files)
            {
                Assert.True(name != null && (name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || name == "index.enc"),
                    "出现非密文文件：" + name);
                if (name!.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    string raw = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(VaultPath, name)));
                    Assert.DoesNotContain(raw, "机密内容ABC");
                }
            }
            Assert.False(files.Contains("绝密.txt"), "物理目录不应出现原始文件名");
        }
        finally { WipeVault(); }
    }

    private static void DeepVirtualOps()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));

            string a = T.Dir("deep_a");
            string b = T.Dir("deep_b");
            string fa = T.WriteFile(a, "同名.txt", "AAA");
            string fb = T.WriteFile(b, "同名.txt", "BBB");
            VaultService.EncryptIn(fa, deleteSource: false);
            VaultService.EncryptIn(fb, deleteSource: false);
            Assert.True(File.Exists(fa) && File.Exists(fb), "复制语义应保留源文件");

            var names = VaultService.ListVirtual().Select(v => v.Name).ToList();
            Assert.True(names.Contains("同名.txt"), "虚拟列表缺少第一个文件");
            Assert.True(names.Contains("同名 (2).txt"), "重名应自动加 (2)");

            string vpath = Path.Combine(VaultPath, "同名.txt");
            Assert.True(VaultService.IsVirtualPath(vpath), "应识别为虚拟条目");
            string temp = VaultService.ResolveToTemp(vpath);
            Assert.Equal("AAA", File.ReadAllText(temp), "解密内容不一致");

            VaultService.RenameVirtual("同名.txt", "改名.txt");
            Assert.True(VaultService.ListVirtual().Any(v => v.Name == "改名.txt"));
            Assert.Throws<IOException>(() => VaultService.RenameVirtual("改名.txt", "同名 (2).txt"));

            int before = VaultService.ListVirtual().Count;
            VaultService.DeleteVirtual(new[] { Path.Combine(VaultPath, "改名.txt") });
            Assert.Equal(before - 1, VaultService.ListVirtual().Count);
        }
        finally { WipeVault(); }
    }

    private static void DeepIndexPersist()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            string src = T.Dir("deep_persist");
            VaultService.EncryptIn(T.WriteFile(src, "持久.txt", "持久内容"), deleteSource: true);

            Assert.True(VaultService.Lock() >= 0);
            Assert.False(VaultService.DeepUnlocked, "锁定时内存密钥应清空");
            Assert.True(VaultService.IsLocked);
            Assert.True(IsDenied(VaultPath));

            Assert.True(VaultService.Unlock("pw1234"));
            var names = VaultService.ListVirtual().Select(v => v.Name).ToList();
            Assert.True(names.Contains("持久.txt"), "重新解锁后索引应恢复");
            string temp = VaultService.ResolveToTemp(Path.Combine(VaultPath, "持久.txt"));
            Assert.Equal("持久内容", File.ReadAllText(temp));
        }
        finally { WipeVault(); }
    }

    private static void DeepDecryptOut()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            string src = T.Dir("decrypt_src");
            VaultService.EncryptIn(T.WriteFile(src, "导出.txt", "导出内容"), deleteSource: true);
            string vpath = Path.Combine(VaultPath, "导出.txt");

            string d1 = T.Dir("decrypt_copy");
            string out1 = VaultService.DecryptOut(vpath, d1, deleteSource: false);
            Assert.Equal("导出内容", File.ReadAllText(out1));
            Assert.True(VaultService.ListVirtual().Any(v => v.Name == "导出.txt"), "复制语义应保留虚拟条目");

            string d2 = T.Dir("decrypt_move");
            string out2 = VaultService.DecryptOut(vpath, d2, deleteSource: true);
            Assert.Equal("导出内容", File.ReadAllText(out2));
            Assert.False(VaultService.ListVirtual().Any(v => v.Name == "导出.txt"), "移动语义应删除虚拟条目");
        }
        finally { WipeVault(); }
    }

    private static void DeepBook()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            VaultService.WriteBookEntry(@"C:\资料\私密", "book-pass", "设置");

            Assert.False(File.Exists(Path.Combine(VaultPath, VaultService.BookFileName)),
                "深度模式密码簿不应以明文文件存在");
            Assert.True(VaultService.ListVirtual().Any(v => v.Name == VaultService.BookFileName),
                "密码簿应作为加密虚拟条目存在");
            Assert.Contains(VaultService.ReadBook() ?? "", "book-pass");
        }
        finally { WipeVault(); }
    }

    private static void ConvertDeepToShallow()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            string src = T.Dir("convert_ds");
            VaultService.EncryptIn(T.WriteFile(src, "转换.txt", "转换内容"), deleteSource: true);

            Assert.True(VaultService.ConvertMode("shallow"), "模式切换失败");
            Assert.Equal("shallow", VaultService.Mode);
            string plain = Path.Combine(VaultPath, "转换.txt");
            Assert.True(File.Exists(plain), "转浅层后应出现明文文件");
            Assert.Equal("转换内容", File.ReadAllText(plain));
            Assert.Equal(0, Directory.GetFiles(VaultPath, "*.bin").Length, "转浅层后不应残留密文 blob");
        }
        finally { WipeVault(); }
    }

    private static void ConvertNoIndexResidue()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            string src = T.Dir("convert_residue");
            VaultService.EncryptIn(T.WriteFile(src, "a.txt", "a"), deleteSource: true);
            Assert.True(VaultService.ConvertMode("shallow"));
            Assert.False(File.Exists(Path.Combine(VaultPath, "index.enc")),
                "深度转浅层后仍残留 index.enc 加密索引文件");
        }
        finally { WipeVault(); }
    }

    private static void ConvertShallowToDeep()
    {
        try
        {
            Fresh("shallow");
            Assert.True(VaultService.Unlock("pw1234"));
            File.WriteAllText(Path.Combine(VaultPath, "明文.txt"), "明文内容");

            Assert.True(VaultService.ConvertMode("deep"), "浅层转深度失败");
            int adopted = VaultService.AdoptPlaintext("pw1234");
            Assert.True(adopted >= 1, "应至少收编 1 个文件");
            Assert.Equal("deep", VaultService.Mode);
            Assert.True(VaultService.ListVirtual().Any(v => v.Name == "明文.txt"));
            Assert.False(File.Exists(Path.Combine(VaultPath, "明文.txt")), "收编后不应保留明文");
            string temp = VaultService.ResolveToTemp(Path.Combine(VaultPath, "明文.txt"));
            Assert.Equal("明文内容", File.ReadAllText(temp));

            Assert.True(VaultService.Lock() >= 0);
            Assert.True(VaultService.Unlock("pw1234"));
            Assert.True(VaultService.ListVirtual().Any(v => v.Name == "明文.txt"));
        }
        finally { WipeVault(); }
    }

    private static void EncryptFolder()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.Unlock("pw1234"));
            string src = T.Dir("folder_src");
            string tree = Directory.CreateDirectory(Path.Combine(src, "资料")).FullName;
            T.WriteFile(tree, "a.txt", "A");
            string nested = Directory.CreateDirectory(Path.Combine(tree, "nested")).FullName;
            T.WriteFile(nested, "b.txt", "B");

            int count = VaultService.EncryptIn(tree, deleteSource: true);
            Assert.Equal(2, count);
            Assert.False(Directory.Exists(tree), "移动语义应删除源目录");
            var names = VaultService.ListVirtual().Select(v => v.Name).ToList();
            Assert.True(names.Contains("a.txt") && names.Contains("b.txt"), "应递归收纳所有文件");
        }
        finally { WipeVault(); }
    }

    private static void VaultInside()
    {
        try
        {
            Fresh("shallow");
            Assert.True(VaultService.IsInside(VaultPath));
            Assert.True(VaultService.IsInside(Path.Combine(VaultPath, "sub", "x.txt")));
            Assert.False(VaultService.IsInside(Path.GetDirectoryName(VaultPath)));
            Assert.False(VaultService.IsInside(null));
        }
        finally { WipeVault(); }
    }

    private static void DeepWrongPassword()
    {
        try
        {
            Fresh("deep");
            Assert.True(VaultService.IsLocked);
            Assert.False(VaultService.Verify("wrong"));
            Assert.False(VaultService.Unlock("wrong"));
            Assert.True(VaultService.IsLocked);
            Assert.False(VaultService.DeepUnlocked);
        }
        finally { WipeVault(); }
    }

    // ============================================================ 文件夹锁

    private static void LockAcl()
    {
        string parent = T.Dir("lock_parent");
        string dir = Directory.CreateDirectory(Path.Combine(parent, "locked")).FullName;
        T.WriteFile(dir, "secret.txt", "s");
        using var backup = FileBackup.Take(LockFilePath);
        try
        {
            FolderLockService.LockFolder(dir, "pw", "acl");
            Assert.NotNull(FolderLockService.Find(dir));
            Assert.True(FolderLockService.IsEffectiveLocked(dir));
            Assert.True(FolderLockService.Verify(dir, "pw"));
            Assert.False(FolderLockService.Verify(dir, "wrong"));
            Assert.True(IsDenied(dir), "ACL 模式锁定时应拒绝目录枚举");
            Assert.True(IsFileDenied(Path.Combine(dir, "secret.txt")), "锁定时内部文件应不可读");

            var listed = FileSystemService.List(parent, false, CancellationToken.None);
            var item = listed.Single(i => i.Name == "locked");
            Assert.True(item.IsLocked, "列表中应显示锁徽标");
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            backup.Restore();
        }
        Assert.False(IsDenied(dir), "移除锁后应恢复访问");
    }

    private static void LockLifecycle()
    {
        string dir = Directory.CreateDirectory(Path.Combine(T.Dir("lock_life"), "vault")).FullName;
        T.WriteFile(dir, "a.txt", "A");
        using var backup = FileBackup.Take(LockFilePath);
        try
        {
            FolderLockService.LockFolder(dir, "pw", "acl");
            Assert.False(FolderLockService.UnlockFolder(dir, "wrong"));
            Assert.True(IsDenied(dir));
            Assert.True(FolderLockService.UnlockFolder(dir, "pw"));
            Assert.True(FolderLockService.IsSessionUnlocked(dir));
            Assert.False(IsDenied(dir));
            Assert.Equal("A", File.ReadAllText(Path.Combine(dir, "a.txt")));

            FolderLockService.Relock(dir);
            Assert.True(IsDenied(dir));
            Assert.False(FolderLockService.IsSessionUnlocked(dir));

            FolderLockService.RemoveLock(dir);
            Assert.True(FolderLockService.Find(dir) == null);
            Assert.False(IsDenied(dir));
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            backup.Restore();
        }
    }

    private static void LockHideMode()
    {
        string parent = T.Dir("lock_hide_parent");
        string dir = Directory.CreateDirectory(Path.Combine(parent, "hidden")).FullName;
        T.WriteFile(dir, "a.txt", "A");
        using var backup = FileBackup.Take(LockFilePath);
        try
        {
            FolderLockService.LockFolder(dir, "pw", "hide");
            var attrs = File.GetAttributes(dir);
            Assert.True((attrs & FileAttributes.Hidden) != 0, "仅隐藏模式应设置隐藏属性");
            Assert.False(IsDenied(dir), "仅隐藏模式不应修改 ACL");

            var listed = FileSystemService.List(parent, false, CancellationToken.None);
            Assert.True(listed.Any(i => i.Name == "hidden" && i.IsLocked),
                "仅隐藏的锁定文件夹应在列表中可见并可解锁");

            Assert.True(FolderLockService.UnlockFolder(dir, "pw"));
            attrs = File.GetAttributes(dir);
            Assert.True((attrs & FileAttributes.Hidden) == 0, "解锁后应移除隐藏属性");
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            backup.Restore();
        }
    }

    private static void LockContainment()
    {
        string dir = Directory.CreateDirectory(Path.Combine(T.Dir("lock_tree"), "root")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(dir, "sub", "deep")).FullName;
        using var backup = FileBackup.Take(LockFilePath);
        try
        {
            FolderLockService.LockFolder(dir, "pw", "hide");
            Assert.True(FolderLockService.IsUnderLocked(child), "子路径应判定为位于锁内");
            Assert.Equal(dir, FolderLockService.LockRootOf(child));
            Assert.True(FolderLockService.IsUnderLocked(dir));
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            backup.Restore();
        }
    }

    private static void LockSensitive()
    {
        Assert.True(FolderLockService.IsSensitive(@"C:\"), "盘根应禁止加锁");
        Assert.True(FolderLockService.IsSensitive(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "用户目录应禁止加锁");
        Assert.True(FolderLockService.IsSensitive(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), "LocalAppData 应禁止加锁");
        Assert.True(FolderLockService.IsSensitive(Path.Combine(VaultPath, "sub")), "私密空间内部应禁止加锁");
        Assert.True(FolderLockService.IsSensitive(Path.GetDirectoryName(VaultPath)!),
            "私密空间上级目录应禁止加锁");
        Assert.False(FolderLockService.IsSensitive(T.Dir("lock_normal")), "普通临时目录应允许加锁");
    }

    private static void LockAll()
    {
        string dir = Directory.CreateDirectory(Path.Combine(T.Dir("lock_all"), "d")).FullName;
        using var backup = FileBackup.Take(LockFilePath);
        try
        {
            FolderLockService.LockFolder(dir, "pw", "acl");
            Assert.True(FolderLockService.UnlockFolder(dir, "pw"));
            Assert.False(IsDenied(dir));
            FolderLockService.LockAll();
            Assert.True(IsDenied(dir), "LockAll 应重新锁定");
            Assert.False(FolderLockService.IsSessionUnlocked(dir));
        }
        finally
        {
            FolderLockService.RemoveLock(dir);
            backup.Restore();
        }
    }

    // ============================================================ 凭据与网络

    private static void DpapiRoundTrip()
    {
        string enc = NetConnectionService.Encrypt("P@ssw0rd 中文");
        Assert.True(enc.Length > 0);
        Assert.DoesNotContain(enc, "P@ssw0rd");
        Assert.Equal("P@ssw0rd 中文", NetConnectionService.Decrypt(enc));
    }

    private static void DpapiTampered()
    {
        string enc = NetConnectionService.Encrypt("secret");
        byte[] raw = Convert.FromBase64String(enc);
        raw[^1] ^= 0xFF;
        Assert.Equal("", NetConnectionService.Decrypt(Convert.ToBase64String(raw)));
        Assert.Equal("", NetConnectionService.Decrypt("not-base64!!"));
    }

    private static void DpapiEmpty()
    {
        Assert.Equal("", NetConnectionService.Encrypt(""));
        Assert.Equal("", NetConnectionService.Decrypt(""));
    }

    private static void NetLocalOk()
    {
        string dir = T.Dir("net_local");
        Assert.True(NetConnectionService.EnsureConnected(dir, null, null) == null);
    }

    private static void NetMissing()
    {
        string dir = Path.Combine(T.TestRoot, "不存在的网络路径_" + Guid.NewGuid());
        Assert.NotNull(NetConnectionService.EnsureConnected(dir, null, null));
    }

    // ============================================================ 工具

    private static void Fresh(string mode)
    {
        WipeVault();
        Directory.CreateDirectory(Path.GetDirectoryName(VaultPath)!);
        VaultService.Create("pw1234", mode);
    }

    private static void WipeVault()
    {
        try { VaultService.Lock(); } catch { }
        try { VaultService.Unlock(); } catch { }
        try
        {
            if (Directory.Exists(VaultPath)) Directory.Delete(VaultPath, recursive: true);
        }
        catch { }
        try
        {
            if (File.Exists(VaultMeta))
            {
                try { File.SetAttributes(VaultMeta, FileAttributes.Normal); } catch { }
                File.Delete(VaultMeta);
            }
            if (File.Exists(VaultMeta + ".tmp")) File.Delete(VaultMeta + ".tmp");
        }
        catch { }
        try
        {
            if (Directory.Exists(VaultTemp)) Directory.Delete(VaultTemp, recursive: true);
        }
        catch { }
    }

    private static bool IsDenied(string dir)
    {
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
            _ = e.MoveNext();
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsFileDenied(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            return false;
        }
        catch
        {
            return true;
        }
    }
}
