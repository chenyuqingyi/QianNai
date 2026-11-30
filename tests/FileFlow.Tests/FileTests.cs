using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using FileFlow.Models;
using FileFlow.Services;
using Microsoft.Win32;

namespace FileFlow.Tests;

internal static class FileTests
{
    public static void RunAll()
    {
        T.Run("FS-01", "文件浏览", "枚举文件/文件夹、大小与扩展名", ListBasic);
        T.Run("FS-02", "文件浏览", "隐藏文件与隐藏文件夹过滤", ListHidden);
        T.Run("FS-03", "文件浏览", "不存在的目录抛出明确异常", ListMissing);
        T.Run("FS-04", "文件浏览", "超长路径（>260）枚举", ListLongPath);
        T.Run("FS-05", "文件浏览", "中文/Emoji/特殊字符文件名", ListUnicode);
        T.Run("FS-06", "文件浏览", "自然排序 file2 在 file10 之前", ArrangeNatural);
        T.Run("FS-07", "文件浏览", "文件夹优先排序", ArrangeFoldersFirst);
        T.Run("FS-08", "文件浏览", "置顶/置底排序", ArrangePins);
        T.Run("FS-09", "文件浏览", "降序排序", ArrangeDesc);
        T.Run("FS-10", "文件浏览", "按大小/修改时间/类型排序", ArrangeOtherKeys);
        T.Run("FS-11", "文件浏览", "驱动器列表信息完整", Drives);
        T.Run("FS-12", "文件浏览", "快速访问路径存在且去重", QuickAccess);
        T.Run("FS-13", "文件浏览", "递归统计文件夹大小", FolderSize);

        T.Run("NAME-01", "命名校验", "合法名称通过", NameValid);
        T.Run("NAME-02", "命名校验", "非法字符拒绝", NameInvalidChars);
        T.Run("NAME-03", "命名校验", "Windows 保留名拒绝", NameReserved);
        T.Run("NAME-04", "命名校验", "空名/点/尾随点空格/超长拒绝", NameBoundary);
        T.Run("NAME-05", "命名校验", "无冲突时保持原名", UniqueNoConflict);
        T.Run("NAME-06", "命名校验", "冲突自动递增 (2)/(3)", UniqueIncrement);
        T.Run("NAME-07", "命名校验", "文件夹冲突自动改名", UniqueFolder);

        T.Run("REN-01", "批量重命名", "A<->B 互换不互相覆盖", RenameSwap);
        T.Run("REN-02", "批量重命名", "批量追加序号", RenameSequence);
        T.Run("REN-03", "批量重命名", "非法名称整批拒绝且不落盘", RenameInvalidAtomic);
        T.Run("REN-04", "批量重命名", "目标已存在时回滚", RenameConflictRollback);
        T.Run("REN-05", "批量重命名", "文件夹重命名保留内容", RenameDirectory);
        T.Run("REN-06", "批量重命名", "源不存在时报错不崩溃", RenameMissing);
        T.Run("REN-07", "批量重命名", "仅大小写改名应更新显示大小写", RenameCaseOnly);
        T.Run("REN-08", "批量重命名", "首尾空格按规则修剪", RenameTrim);
        T.Run("REN-09", "批量重命名", "同批多个目标重名时单项回滚", RenameDuplicateTargets);
        T.Run("REN-10", "批量重命名", "文件被占用时报错且文件完好", RenameLockedFile);
        T.Run("REN-11", "批量重命名", "中文名称重命名", RenameUnicode);

        T.Run("COPY-01", "复制移动", "复制文件保留源文件", CopyFile);
        T.Run("COPY-02", "复制移动", "移动文件删除源文件", MoveFile);
        T.Run("COPY-03", "复制移动", "递归复制目录", CopyDirectory);
        T.Run("COPY-04", "复制移动", "目标重名自动加 (2) 且不覆盖", CopyConflict);
        T.Run("COPY-05", "复制移动", "同目录剪切为空操作", MoveSameFolder);
        T.Run("COPY-06", "复制移动", "禁止移动到自身子目录", MoveIntoOwnSubdir);
        T.Run("COPY-07", "复制移动", "源不存在返回错误", CopyMissingSource);
        T.Run("COPY-08", "复制移动", "目标不是文件夹返回错误", CopyBadDest);
        T.Run("COPY-09", "复制移动", "移动目录", MoveDirectory);
        T.Run("COPY-10", "复制移动", "取消令牌立即中止", CopyCancelled);
        T.Run("COPY-11", "复制移动", "多项部分成功部分报错", CopyPartial);
        T.Run("COPY-12", "复制移动", "零字节文件复制", CopyZeroByte);

        T.Run("SEARCH-01", "搜索", "当前层匹配", SearchRoot);
        T.Run("SEARCH-02", "搜索", "递归子目录匹配", SearchNested);
        T.Run("SEARCH-03", "搜索", "大小写不敏感", SearchCaseInsensitive);
        T.Run("SEARCH-04", "搜索", "结果上限生效", SearchLimit);
        T.Run("SEARCH-05", "搜索", "隐藏文件可命中、隐藏目录不递归", SearchHidden);
        T.Run("SEARCH-06", "搜索", "无结果返回空集合", SearchNoMatch);
        T.Run("SEARCH-07", "搜索", "时间预算不足时只返回当前层", SearchBudget);
        T.Run("SEARCH-08", "搜索", "已取消令牌抛出取消异常", SearchCancelled);

        T.Run("DROP-01", "拖放语义", "空来源/空目标返回 None", DropEmpty);
        T.Run("DROP-02", "拖放语义", "禁止拖到自身或子目录", DropSelf);
        T.Run("DROP-03", "拖放语义", "拖回原文件夹返回 None", DropSameFolder);
        T.Run("DROP-04", "拖放语义", "同盘默认移动", DropSameVolume);
        T.Run("DROP-05", "拖放语义", "跨盘默认复制", DropCrossVolume);
        T.Run("DROP-06", "拖放语义", "Ctrl 强制复制 / Shift 强制移动", DropModifiers);
        T.Run("DROP-07", "拖放语义", "Alt 创建快捷方式", DropAlt);
        T.Run("DROP-08", "拖放语义", "多来源跨盘时复制", DropMultiVolume);
        T.Run("DROP-09", "拖放语义", "正斜杠路径归一化", DropSlashes);

        T.Run("NATIVE-01", "系统集成", "删除进回收站", RecycleFile);
        T.Run("NATIVE-02", "系统集成", "Shift+Delete 永久删除目录", PermanentDelete);
        T.Run("NATIVE-03", "系统集成", "UTF-8 文本解码", DecodeUtf8);
        T.Run("NATIVE-04", "系统集成", "GBK 文本解码", DecodeGbk);
        T.Run("NATIVE-05", "系统集成", "UTF-8 BOM 解码", DecodeUtf8Bom);
        T.Run("NATIVE-06", "系统集成", "UTF-16 LE BOM 解码", DecodeUtf16);
        T.Run("NATIVE-07", "系统集成", "自然排序 API", LogicalCompare);
        T.Run("NATIVE-08", "系统集成", "系统图标与类型名", IconAndType);

        T.Run("FORMAT-01", "格式化", "文件大小单位换算", FormatSize);
        T.Run("FORMAT-02", "格式化", "日期显示（今天/昨天/跨年）", FormatDate);

        T.Run("STATE-01", "配置状态", "默认配置值", StateDefaults);
        T.Run("STATE-02", "配置状态", "图标尺寸吸附四档", StateIconTiers);
        T.Run("STATE-03", "配置状态", "多选模式不持久化", StateMultiSelect);
        T.Run("STATE-04", "配置状态", "配置损坏回退默认", StateCorrupted);
        T.Run("STATE-05", "配置状态", "旧配置迁移（图标/压缩程序/网络位置 Id）", StateMigration);
        T.Run("STATE-06", "配置状态", "保存/读取往返一致", StateRoundTrip);
        T.Run("STATE-07", "配置状态", "文件夹键归一化", StateFolderKey);

        T.Run("PERF-01", "性能", "枚举 System32（预热后 < 2s）", PerfList);
        T.Run("PERF-02", "性能", "排序 5 万条 < 2s", PerfSort);
        T.Run("PERF-03", "性能", "1200 文件递归搜索限时限量", PerfSearch);
        T.Run("PERF-04", "性能", "文件夹大小统计限时", PerfFolderSize);
    }

    // ============================================================ 文件浏览

    private static void ListBasic()
    {
        string dir = T.Dir("list_basic");
        T.WriteFile(dir, "a.txt", "12345");
        T.WriteFile(dir, "b.PNG", "x");
        string sub = Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName;

        var items = FileSystemService.List(dir, false, CancellationToken.None);
        Assert.Equal(3, items.Count);
        var a = items.Single(i => i.Name == "a.txt");
        Assert.False(a.IsDir);
        Assert.Equal(5L, a.Size);
        Assert.Equal("txt", a.Ext);
        var b = items.Single(i => i.Name == "b.PNG");
        Assert.Equal("png", b.Ext, "扩展名应统一小写");
        Assert.True(items.Single(i => i.Name == "sub").IsDir);
        Assert.True(Directory.Exists(sub));
    }

    private static void ListHidden()
    {
        string dir = T.Dir("list_hidden");
        T.WriteFile(dir, "visible.txt", "v");
        string hidden = T.WriteFile(dir, "hidden.txt", "h");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        string hiddenDir = Directory.CreateDirectory(Path.Combine(dir, "hidden_dir")).FullName;
        File.SetAttributes(hiddenDir, FileAttributes.Directory | FileAttributes.Hidden);

        var normal = FileSystemService.List(dir, false, CancellationToken.None);
        var all = FileSystemService.List(dir, true, CancellationToken.None);
        Assert.Equal(1, normal.Count, "关闭显示隐藏时应只看到 1 项");
        Assert.Equal(3, all.Count, "开启显示隐藏后应看到 3 项");
        Assert.True(all.Single(i => i.Name == "hidden.txt").Hidden);
    }

    private static void ListMissing()
    {
        Assert.Throws<DirectoryNotFoundException>(() =>
            FileSystemService.List(Path.Combine(T.TestRoot, "不存在的目录_" + Guid.NewGuid()), false,
                CancellationToken.None));
    }

    private static void ListLongPath()
    {
        string cur = T.Dir("long_path");
        try
        {
            for (int i = 0; i < 10; i++)
                cur = Path.Combine(cur, "很长的目录名称_" + new string('长', 20) + "_" + i);
            Directory.CreateDirectory(cur);
            string file = T.WriteFile(cur, "deep.txt", "deep");
            Assert.True(file.Length > 260, "测试路径应超过 260 字符，实际 " + file.Length);

            var items = FileSystemService.List(cur, false, CancellationToken.None);
            Assert.Equal(1, items.Count);
            Assert.Equal("deep.txt", items[0].Name);
        }
        catch (PathTooLongException)
        {
            Assert.Skip("测试宿主未启用长路径支持");
        }
        catch (IOException ex) when (ex.Message.Contains("too long", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("测试宿主未启用长路径支持");
        }
    }

    private static void ListUnicode()
    {
        string dir = T.Dir("unicode");
        string[] names = { "中文 名称.txt", "emoji_😀.txt", "hash#%&.txt" };
        foreach (string n in names) T.WriteFile(dir, n, n);

        var items = FileSystemService.List(dir, false, CancellationToken.None);
        foreach (string n in names)
            Assert.True(items.Any(i => i.Name == n), "未列出 " + n);

        string dest = T.Dir("unicode_copy");
        var (ok, errors, _) = FileSystemService.Transfer(
            new[] { Path.Combine(dir, names[0]) }, dest, false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(File.Exists(Path.Combine(dest, names[0])));
    }

    private static void ArrangeNatural()
    {
        var items = new List<FileItem> { Make("file10.txt"), Make("file2.txt"), Make("file1.txt") };
        var sorted = FileSystemService.Arrange(items, SortKey.Name, false, null);
        Assert.Equal("file1.txt", sorted[0].Name);
        Assert.Equal("file2.txt", sorted[1].Name);
        Assert.Equal("file10.txt", sorted[2].Name);
    }

    private static void ArrangeFoldersFirst()
    {
        var items = new List<FileItem> { Make("aaa.txt"), Make("zzz", isDir: true), Make("bbb.txt") };
        var sorted = FileSystemService.Arrange(items, SortKey.Name, false, null);
        Assert.True(sorted[0].IsDir, "文件夹应排在最前");
        Assert.Equal("zzz", sorted[0].Name);
    }

    private static void ArrangePins()
    {
        var items = new List<FileItem>
        {
            Make("a.txt"), Make("b.txt"), Make("c.txt"), Make("d.txt"),
        };
        var pins = new PinConfig { Top = new List<string> { "c.txt" }, Bottom = new List<string> { "a.txt" } };
        var sorted = FileSystemService.Arrange(items, SortKey.Name, false, pins);
        Assert.Equal("c.txt", sorted[0].Name);
        Assert.Equal("a.txt", sorted[^1].Name);
        Assert.Equal(PinState.Top, sorted[0].Pin);
        Assert.Equal(PinState.Bottom, sorted[^1].Pin);
    }

    private static void ArrangeDesc()
    {
        var items = new List<FileItem> { Make("a.txt"), Make("b.txt"), Make("c.txt") };
        var sorted = FileSystemService.Arrange(items, SortKey.Name, true, null);
        Assert.Equal("c.txt", sorted[0].Name);
        Assert.Equal("a.txt", sorted[2].Name);
    }

    private static void ArrangeOtherKeys()
    {
        var items = new List<FileItem>
        {
            Make("big.txt", size: 300, mod: new DateTime(2020, 1, 1), ext: "txt"),
            Make("small.txt", size: 10, mod: new DateTime(2024, 1, 1), ext: "txt"),
            Make("mid.png", size: 100, mod: new DateTime(2022, 1, 1), ext: "png"),
        };

        var bySize = FileSystemService.Arrange(items.ToList(), SortKey.Size, false, null);
        Assert.Equal("small.txt", bySize[0].Name);
        Assert.Equal("big.txt", bySize[^1].Name);

        var byDate = FileSystemService.Arrange(items.ToList(), SortKey.Modified, false, null);
        Assert.Equal("big.txt", byDate[0].Name);
        Assert.Equal("small.txt", byDate[^1].Name);

        var byType = FileSystemService.Arrange(items.ToList(), SortKey.Type, false, null);
        Assert.Equal("png", byType[0].Ext);
        Assert.Equal("txt", byType[^1].Ext);
    }

    private static void Drives()
    {
        var drives = FileSystemService.Drives();
        Assert.True(drives.Count > 0, "未枚举到任何驱动器");
        foreach (var d in drives)
        {
            Assert.True(d.Path.Length >= 2, "盘符路径异常：" + d.Path);
            Assert.True(d.FreeText.Length > 0, "缺少可用空间文本");
            Assert.True(d.TotalText.Length > 0, "缺少总容量文本");
            Assert.True(d.UsedPercent is >= 0 and <= 100, "使用率越界：" + d.UsedPercent);
        }
    }

    private static void QuickAccess()
    {
        var list = FileSystemService.QuickAccess();
        Assert.True(list.Count > 0, "快速访问为空");
        Assert.Equal("主文件夹", list[0].Name);
        foreach (var q in list)
            Assert.True(Directory.Exists(q.Path), "快速访问路径不存在：" + q.Path);
        Assert.Equal(list.Count, list.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private static void FolderSize()
    {
        string dir = T.Dir("folder_size");
        T.WriteFile(dir, "a.bin", new string('a', 100));
        string sub = Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName;
        T.WriteFile(sub, "b.bin", new string('b', 200));

        long size = FileSystemService.FolderSize(dir, 5000, out int count);
        Assert.Equal(300L, size);
        Assert.Equal(2, count);
    }

    // ============================================================ 命名

    private static void NameValid()
    {
        Assert.True(FileSystemService.ValidateName("正常 名称-1.txt") == null);
        Assert.True(FileSystemService.ValidateName("a") == null);
        Assert.True(FileSystemService.ValidateName("CONSOLE") == null);
    }

    private static void NameInvalidChars()
    {
        foreach (char c in "\\/:*?\"<>|")
            Assert.NotNull(FileSystemService.ValidateName("a" + c + "b.txt"), "应拒绝字符 " + c);
        Assert.NotNull(FileSystemService.ValidateName("a\u0001b.txt"), "应拒绝控制字符");
    }

    private static void NameReserved()
    {
        foreach (string n in new[] { "CON", "con.txt", "PRN", "AUX.log", "NUL", "COM1", "com9.txt", "LPT1" })
            Assert.NotNull(FileSystemService.ValidateName(n), "应拒绝保留名 " + n);
    }

    private static void NameBoundary()
    {
        Assert.NotNull(FileSystemService.ValidateName(""));
        Assert.NotNull(FileSystemService.ValidateName("   "));
        Assert.NotNull(FileSystemService.ValidateName("."));
        Assert.NotNull(FileSystemService.ValidateName(".."));
        Assert.NotNull(FileSystemService.ValidateName("a."));
        Assert.NotNull(FileSystemService.ValidateName("a "));
        Assert.NotNull(FileSystemService.ValidateName(new string('a', 256)));
        Assert.True(FileSystemService.ValidateName(new string('a', 255)) == null);
    }

    private static void UniqueNoConflict()
    {
        string dir = T.Dir("unique_ok");
        Assert.Equal("新文件.txt", FileSystemService.UniqueName(dir, "新文件.txt"));
    }

    private static void UniqueIncrement()
    {
        string dir = T.Dir("unique_conflict");
        T.WriteFile(dir, "a.txt", "1");
        Assert.Equal("a (2).txt", FileSystemService.UniqueName(dir, "a.txt"));
        T.WriteFile(dir, "a (2).txt", "2");
        Assert.Equal("a (3).txt", FileSystemService.UniqueName(dir, "a.txt"));
    }

    private static void UniqueFolder()
    {
        string dir = T.Dir("unique_folder");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        Assert.Equal("sub (2)", FileSystemService.UniqueName(dir, "sub"));
    }

    // ============================================================ 重命名

    private static void RenameSwap()
    {
        string dir = T.Dir("rename_swap");
        string a = T.WriteFile(dir, "a0.txt", "zero");
        string b = T.WriteFile(dir, "a1.txt", "one");

        var (ok, errors, _) = FileSystemService.RenameMany(new[]
        {
            (a, "a1.txt"),
            (b, "a0.txt"),
        });

        Assert.Equal(2, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal(0, errors.Count);
        Assert.Equal("one", File.ReadAllText(Path.Combine(dir, "a0.txt")));
        Assert.Equal("zero", File.ReadAllText(Path.Combine(dir, "a1.txt")));
    }

    private static void RenameSequence()
    {
        string dir = T.Dir("rename_seq");
        var pairs = new List<(string, string)>();
        for (int i = 0; i < 5; i++)
            pairs.Add((T.WriteFile(dir, $"a{i}.txt", i.ToString()), $"文档_{i + 1:00}.txt"));

        var (ok, errors, _) = FileSystemService.RenameMany(pairs);
        Assert.Equal(5, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal(5, Directory.GetFiles(dir, "文档_*.txt").Length);
    }

    private static void RenameInvalidAtomic()
    {
        string dir = T.Dir("rename_invalid");
        string a = T.WriteFile(dir, "a.txt", "a");
        string b = T.WriteFile(dir, "b.txt", "b");

        var (ok, errors, _) = FileSystemService.RenameMany(new[]
        {
            (a, "ok.txt"),
            (b, "bad:name.txt"),
        });

        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
        Assert.True(File.Exists(a) && File.Exists(b), "整批校验失败时不应落盘");
    }

    private static void RenameConflictRollback()
    {
        string dir = T.Dir("rename_conflict");
        string a = T.WriteFile(dir, "a.txt", "a");
        T.WriteFile(dir, "exists.txt", "old");

        var (ok, errors, _) = FileSystemService.RenameMany(new[] { (a, "exists.txt") });
        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
        Assert.True(File.Exists(a), "冲突时应回滚原文件");
        Assert.Equal("old", File.ReadAllText(Path.Combine(dir, "exists.txt")));
    }

    private static void RenameDirectory()
    {
        string dir = T.Dir("rename_dir");
        string sub = Directory.CreateDirectory(Path.Combine(dir, "olddir")).FullName;
        T.WriteFile(sub, "inside.txt", "inside");

        var (ok, errors, _) = FileSystemService.RenameMany(new[] { (sub, "新目录") });
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal("inside", File.ReadAllText(Path.Combine(dir, "新目录", "inside.txt")));
    }

    private static void RenameMissing()
    {
        string dir = T.Dir("rename_missing");
        var (ok, errors, _) = FileSystemService.RenameMany(new[]
        {
            (Path.Combine(dir, "不存在.txt"), "新名.txt"),
        });
        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
    }

    private static void RenameCaseOnly()
    {
        string dir = T.Dir("rename_case");
        string p = T.WriteFile(dir, "case.txt", "x");

        var (ok, errors, _) = FileSystemService.RenameMany(new[] { (p, "CASE.txt") });
        string actual = Directory.GetFiles(dir).Select(Path.GetFileName).Single()!;
        Assert.Equal("CASE.txt", actual,
            $"仅大小写改名未生效（ok={ok}, errors={errors.Count}），实际文件名仍是 {actual}");
    }

    private static void RenameTrim()
    {
        string dir = T.Dir("rename_trim");
        string p = T.WriteFile(dir, "trim.txt", "x");
        var (ok, errors, _) = FileSystemService.RenameMany(new[] { (p, "  trimmed.txt") });
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(File.Exists(Path.Combine(dir, "trimmed.txt")));
    }

    private static void RenameDuplicateTargets()
    {
        string dir = T.Dir("rename_dup_target");
        string x = T.WriteFile(dir, "x.txt", "x");
        string y = T.WriteFile(dir, "y.txt", "y");

        var (ok, errors, _) = FileSystemService.RenameMany(new[]
        {
            (x, "same.txt"),
            (y, "same.txt"),
        });

        Assert.Equal(1, ok, "应有一个成功");
        Assert.Equal(1, errors.Count, "应有一个冲突");
        Assert.True(File.Exists(Path.Combine(dir, "same.txt")));
        Assert.True(File.Exists(x) ^ File.Exists(y), "冲突项应回滚为原文件名");
    }

    private static void RenameLockedFile()
    {
        string dir = T.Dir("rename_locked");
        string p = T.WriteFile(dir, "locked.txt", "content");
        using (File.Open(p, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (ok, errors, _) = FileSystemService.RenameMany(new[] { (p, "renamed.txt") });
            Assert.Equal(0, ok);
            Assert.True(errors.Count > 0);
        }
        Assert.Equal("content", File.ReadAllText(p));
    }

    private static void RenameUnicode()
    {
        string dir = T.Dir("rename_unicode");
        string p = T.WriteFile(dir, "old.txt", "x");
        var (ok, errors, _) = FileSystemService.RenameMany(new[] { (p, "新名字 中文.txt") });
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(File.Exists(Path.Combine(dir, "新名字 中文.txt")));
    }

    // ============================================================ 复制移动

    private static void CopyFile()
    {
        string src = T.Dir("copy_src");
        string dest = T.Dir("copy_dest");
        string f = T.WriteFile(src, "a.txt", "hello");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, dest, false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.True(File.Exists(f), "复制应保留源文件");
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "a.txt")));
    }

    private static void MoveFile()
    {
        string src = T.Dir("move_src");
        string dest = T.Dir("move_dest");
        string f = T.WriteFile(src, "a.txt", "hello");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, dest, true);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.False(File.Exists(f), "移动应删除源文件");
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "a.txt")));
    }

    private static void CopyDirectory()
    {
        string src = T.Dir("copy_dir_src");
        string dest = T.Dir("copy_dir_dest");
        string root = Directory.CreateDirectory(Path.Combine(src, "tree")).FullName;
        T.WriteFile(root, "a.txt", "a");
        string nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        T.WriteFile(nested, "b.txt", "b");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { root }, dest, false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal("a", File.ReadAllText(Path.Combine(dest, "tree", "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(dest, "tree", "nested", "b.txt")));
        Assert.True(File.Exists(Path.Combine(root, "a.txt")), "复制应保留源目录");
    }

    private static void CopyConflict()
    {
        string src = T.Dir("copy_conflict_src");
        string dest = T.Dir("copy_conflict_dest");
        string f = T.WriteFile(src, "a.txt", "new");
        T.WriteFile(dest, "a.txt", "old");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, dest, false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "a.txt")), "原文件不应被覆盖");
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "a (2).txt")));
    }

    private static void MoveSameFolder()
    {
        string dir = T.Dir("move_same");
        string f = T.WriteFile(dir, "a.txt", "x");
        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, dir, true);
        Assert.Equal(0, ok);
        Assert.Equal(0, errors.Count);
        Assert.True(File.Exists(f));
    }

    private static void MoveIntoOwnSubdir()
    {
        string parent = T.Dir("move_subdir");
        string src = Directory.CreateDirectory(Path.Combine(parent, "src")).FullName;
        string sub = Directory.CreateDirectory(Path.Combine(src, "sub")).FullName;

        var (ok, errors, _) = FileSystemService.Transfer(new[] { src }, sub, true);
        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
        Assert.True(Directory.Exists(src));
    }

    private static void CopyMissingSource()
    {
        string dest = T.Dir("copy_missing_dest");
        var (ok, errors, _) = FileSystemService.Transfer(
            new[] { Path.Combine(T.TestRoot, "不存在_" + Guid.NewGuid() + ".txt") }, dest, false);
        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
    }

    private static void CopyBadDest()
    {
        string src = T.Dir("copy_baddest_src");
        string f = T.WriteFile(src, "a.txt", "a");
        string destFile = T.WriteFile(src, "dest.txt", "not a folder");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, destFile, false);
        Assert.Equal(0, ok);
        Assert.True(errors.Count > 0);
    }

    private static void MoveDirectory()
    {
        string src = T.Dir("move_dir_src");
        string dest = T.Dir("move_dir_dest");
        string d = Directory.CreateDirectory(Path.Combine(src, "d")).FullName;
        T.WriteFile(d, "x.txt", "x");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { d }, dest, true);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.False(Directory.Exists(d));
        Assert.Equal("x", File.ReadAllText(Path.Combine(dest, "d", "x.txt")));
    }

    private static void CopyCancelled()
    {
        string src = T.Dir("copy_cancel_src");
        string dest = T.Dir("copy_cancel_dest");
        string f = T.WriteFile(src, "a.txt", "a");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FileSystemService.Transfer(new[] { f }, dest, false, cts.Token));
    }

    private static void CopyPartial()
    {
        string src = T.Dir("copy_partial_src");
        string dest = T.Dir("copy_partial_dest");
        string f = T.WriteFile(src, "a.txt", "a");
        string missing = Path.Combine(src, "missing.txt");

        var (ok, errors, _) = FileSystemService.Transfer(new[] { f, missing }, dest, false);
        Assert.Equal(1, ok);
        Assert.Equal(1, errors.Count);
        Assert.True(File.Exists(Path.Combine(dest, "a.txt")));
    }

    private static void CopyZeroByte()
    {
        string src = T.Dir("copy_zero_src");
        string dest = T.Dir("copy_zero_dest");
        string f = T.WriteFile(src, "empty.bin", "");
        var (ok, errors, _) = FileSystemService.Transfer(new[] { f }, dest, false);
        Assert.Equal(1, ok, errors.Count > 0 ? errors[0] : "");
        Assert.Equal(0L, new FileInfo(Path.Combine(dest, "empty.bin")).Length);
    }

    // ============================================================ 搜索

    private static string BuildSearchTree()
    {
        string root = T.Dir("search_root");
        T.WriteFile(root, "report.txt", "r");
        T.WriteFile(root, "hidden_report.txt", "h");
        string hidden = Path.Combine(root, "hidden_report.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        string sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        T.WriteFile(sub, "report2.txt", "r2");
        string deep = Directory.CreateDirectory(Path.Combine(sub, "deep")).FullName;
        T.WriteFile(deep, "report3.txt", "r3");
        string secret = Directory.CreateDirectory(Path.Combine(root, "secret", ".hidden")).FullName;
        File.SetAttributes(secret, FileAttributes.Directory | FileAttributes.Hidden);
        T.WriteFile(secret, "report4.txt", "r4");
        return root;
    }

    private static void SearchRoot()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "report.txt", 3000, 100, CancellationToken.None);
        Assert.True(r.Any(x => x.Name == "report.txt"));
    }

    private static void SearchNested()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "report3", 3000, 100, CancellationToken.None);
        Assert.True(r.Any(x => x.Name == "report3.txt"), "未找到深层文件");
    }

    private static void SearchCaseInsensitive()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "REPORT2", 3000, 100, CancellationToken.None);
        Assert.True(r.Any(x => x.Name == "report2.txt"));
    }

    private static void SearchLimit()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "report", 3000, 2, CancellationToken.None);
        Assert.True(r.Count <= 2, "结果数超过上限：" + r.Count);
    }

    private static void SearchHidden()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "report", 3000, 100, CancellationToken.None);
        Assert.Equal(4, r.Count, "应命中隐藏文件但跳过隐藏目录，实际 " + r.Count);
        Assert.True(r.Any(x => x.Name == "hidden_report.txt"), "隐藏文件应可命中");
        Assert.False(r.Any(x => x.Name == "report4.txt"), "隐藏目录不应递归");
    }

    private static void SearchNoMatch()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "绝对不存在的关键词_" + Guid.NewGuid(), 3000, 100,
            CancellationToken.None);
        Assert.Equal(0, r.Count);
    }

    private static void SearchBudget()
    {
        string root = BuildSearchTree();
        var r = FileSystemService.Search(root, "report", -1, 100, CancellationToken.None);
        Assert.True(r.All(x => x.Name is "report.txt" or "hidden_report.txt"),
            "预算耗尽时应只返回当前层结果");
    }

    private static void SearchCancelled()
    {
        string root = BuildSearchTree();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FileSystemService.Search(root, "report", 3000, 100, cts.Token));
    }

    // ============================================================ 拖放

    private static void DropEmpty()
    {
        Assert.Equal(DragDropEffects.None,
            DropLogic.Resolve(Array.Empty<string>(), @"C:\dest", false, false, false));
        Assert.Equal(DragDropEffects.None,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, "   ", false, false, false));
    }

    private static void DropSelf()
    {
        Assert.Equal(DragDropEffects.None,
            DropLogic.Resolve(new[] { @"C:\a" }, @"C:\a\sub", false, false, false));
        Assert.Equal(DragDropEffects.None,
            DropLogic.Resolve(new[] { @"C:\a\sub" }, @"C:\a\sub", false, false, false));
    }

    private static void DropSameFolder()
    {
        Assert.Equal(DragDropEffects.None,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"C:\a", false, false, false));
    }

    private static void DropSameVolume()
    {
        Assert.Equal(DragDropEffects.Move,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"C:\b", false, false, false));
    }

    private static void DropCrossVolume()
    {
        Assert.Equal(DragDropEffects.Copy,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"D:\b", false, false, false));
    }

    private static void DropModifiers()
    {
        Assert.Equal(DragDropEffects.Copy,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"C:\b", true, false, false));
        Assert.Equal(DragDropEffects.Move,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"D:\b", false, true, false));
        Assert.Equal(DragDropEffects.Copy,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"C:\b", true, true, false),
            "Ctrl 与 Shift 同时按下时应以复制为准");
    }

    private static void DropAlt()
    {
        Assert.Equal(DragDropEffects.Link,
            DropLogic.Resolve(new[] { @"C:\a\x.txt" }, @"D:\b", false, false, true));
    }

    private static void DropMultiVolume()
    {
        Assert.Equal(DragDropEffects.Copy,
            DropLogic.Resolve(new[] { @"C:\a\x.txt", @"D:\a\y.txt" }, @"E:\b", false, false, false));
    }

    private static void DropSlashes()
    {
        Assert.Equal(DragDropEffects.Move,
            DropLogic.Resolve(new[] { "C:/a/x.txt" }, @"C:\b", false, false, false));
    }

    // ============================================================ 系统集成

    private static void RecycleFile()
    {
        string dir = T.Dir("recycle");
        string f = T.WriteFile(dir, "trash_me.txt", "bye");
        string? err = Native.Recycle(new[] { f });
        Assert.True(err == null, err ?? "");
        Assert.False(File.Exists(f), "文件应已进入回收站");
    }

    private static void PermanentDelete()
    {
        string dir = T.Dir("permanent");
        string sub = Directory.CreateDirectory(Path.Combine(dir, "tree")).FullName;
        T.WriteFile(sub, "a.txt", "a");
        string? err = Native.DeletePermanent(new[] { sub });
        Assert.True(err == null, err ?? "");
        Assert.False(Directory.Exists(sub));
    }

    private static void DecodeUtf8()
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes("中文 UTF-8 内容");
        string text = Native.DecodeText(bytes, bytes.Length);
        Assert.Equal("中文 UTF-8 内容", text);
    }

    private static void DecodeGbk()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Nls\CodePage");
        string acp = key?.GetValue("ACP")?.ToString() ?? "936";
        if (acp != "936") Assert.Skip("当前系统 ACP=" + acp + "，非 GBK 环境");

        byte[] bytes = Encoding.GetEncoding(936).GetBytes("中文 GBK 内容");
        string text = Native.DecodeText(bytes, bytes.Length);
        Assert.Equal("中文 GBK 内容", text);
    }

    private static void DecodeUtf8Bom()
    {
        byte[] payload = new UTF8Encoding(false).GetBytes("带 BOM");
        byte[] bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(payload).ToArray();
        Assert.Equal("带 BOM", Native.DecodeText(bytes, bytes.Length));
    }

    private static void DecodeUtf16()
    {
        byte[] payload = Encoding.Unicode.GetBytes("UTF-16 中文");
        byte[] bytes = new byte[] { 0xFF, 0xFE }.Concat(payload).ToArray();
        Assert.Equal("UTF-16 中文", Native.DecodeText(bytes, bytes.Length));
    }

    private static void LogicalCompare()
    {
        Assert.True(Native.StrCmpLogicalW("a2.txt", "a10.txt") < 0);
        Assert.True(Native.StrCmpLogicalW("a.txt", "b.txt") < 0);
        Assert.Equal(0, Native.StrCmpLogicalW("same", "same"));
    }

    private static void IconAndType()
    {
        ImageSource? icon = null;
        string type = "";
        RunSta(() =>
        {
            icon = IconCache.Icon(false, "txt");
            type = IconCache.TypeName(false, "txt");
        });
        Assert.NotNull(icon, "系统图标不应为 null");
        Assert.True(icon!.Width > 0 && icon.Height > 0, "系统图标尺寸异常");
        Assert.True(type.Length > 0, "类型名不应为空");
    }

    // ============================================================ 格式化

    private static void FormatSize()
    {
        Assert.Equal("0 B", Format.Size(0));
        Assert.Equal("1023 B", Format.Size(1023));
        Assert.Equal("1 KB", Format.Size(1024));
        Assert.Equal("1.5 KB", Format.Size(1536));
        Assert.Equal("1 MB", Format.Size(1024 * 1024));
    }

    private static void FormatDate()
    {
        var now = DateTime.Now;
        Assert.Contains(Format.Date(now), "今天");
        Assert.Contains(Format.Date(now.AddDays(-1)), "昨天");
        var old = new DateTime(now.Year - 2, 3, 4, 5, 6, 7);
        Assert.Equal(old.ToString("yyyy/MM/dd"), Format.Date(old));
        Assert.Equal(old.ToString("yyyy/MM/dd HH:mm:ss"), Format.FullDate(old));
    }

    // ============================================================ 配置

    private static void StateDefaults()
    {
        var s = new AppState();
        Assert.Equal("system", s.Theme);
        Assert.Equal("details", s.View);
        Assert.True(s.ShowPreview);
        Assert.Equal(312d, s.PreviewWidth);
        Assert.Equal(15, s.VaultIdleMinutes);
        Assert.True(s.VaultLockOnStart);
        Assert.Equal(500, s.SearchLimit);
        Assert.Equal(8000, s.SearchTimeoutMs);
        Assert.True(s.SearchFallback);
        Assert.Equal("", s.VaultCryptoMode);
        Assert.False(s.MultiSelectMode);
    }

    private static void StateIconTiers()
    {
        Assert.Equal(16d, AppState.NormalizeIconTile(16));
        Assert.Equal(48d, AppState.NormalizeIconTile(48));
        Assert.Equal(96d, AppState.NormalizeIconTile(96));
        Assert.Equal(256d, AppState.NormalizeIconTile(256));
        Assert.Equal(96d, AppState.NormalizeIconTile(88));
        Assert.Equal(96d, AppState.NormalizeIconTile(112));
        Assert.Equal(256d, AppState.NormalizeIconTile(180));
    }

    private static void StateMultiSelect()
    {
        string json = JsonSerializer.Serialize(new AppState { MultiSelectMode = true });
        Assert.DoesNotContain(json, "MultiSelectMode");
    }

    private static void StateCorrupted()
    {
        using var backup = FileBackup.Take(T.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(T.StatePath)!);
        File.WriteAllText(T.StatePath, "not-json", new UTF8Encoding(false));

        var s = StateStore.Load();
        Assert.Equal("system", s.Theme);
        Assert.Equal("details", s.View);
    }

    private static void StateMigration()
    {
        using var backup = FileBackup.Take(T.StatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(T.StatePath)!);
        File.WriteAllText(T.StatePath, """
        {
          "IconTile": 112,
          "ArchiveToolPath": "C:\\Tools\\7z.exe",
          "NetworkLocations": [ { "Name": "NAS", "Path": "\\\\nas\\share" } ]
        }
        """, new UTF8Encoding(false));

        var s = StateStore.Load();
        Assert.Equal(96d, s.IconTile);
        Assert.Equal("C:\\Tools\\7z.exe", s.ArchiveOpenHandler);
        Assert.Equal("C:\\Tools\\7z.exe", s.ArchiveExtractHandler);
        Assert.Equal("C:\\Tools\\7z.exe", s.ArchiveCompressHandler);
        Assert.True(s.NetworkLocations.Count == 1);
        Assert.True(s.NetworkLocations[0].Id.Length > 0, "旧网络位置应补齐稳定 Id");
    }

    private static void StateRoundTrip()
    {
        using var backup = FileBackup.Take(T.StatePath);
        var s = new AppState
        {
            Theme = "light",
            Tabs = new List<string> { @"C:\测试" },
            SearchLimit = 123,
            WindowWidth = 999,
        };
        StateStore.Save(s);

        var loaded = StateStore.Load();
        Assert.Equal("light", loaded.Theme);
        Assert.Equal(123, loaded.SearchLimit);
        Assert.Equal(999d, loaded.WindowWidth);
        Assert.Equal(@"C:\测试", loaded.Tabs.Single());
    }

    private static void StateFolderKey()
    {
        string a = StateStore.FolderKey(@"C:\Temp\");
        string b = StateStore.FolderKey(@"c:\temp");
        Assert.Equal(a, b);
    }

    // ============================================================ 性能

    private static void PerfList()
    {
        string p = @"C:\Windows\System32";
        if (!Directory.Exists(p)) Assert.Skip("System32 不存在");

        FileSystemService.List(p, false, CancellationToken.None);
        var sw = Stopwatch.StartNew();
        var items = FileSystemService.List(p, false, CancellationToken.None);
        sw.Stop();
        Assert.True(items.Count > 1000, "条目数异常：" + items.Count);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"枚举耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static void PerfSort()
    {
        var list = Enumerable.Range(0, 50000).Select(i => new FileItem
        {
            Name = $"文件{i}.txt",
            FullPath = $@"C:\x\文件{i}.txt",
            IsDir = i % 10 == 0,
            Size = i * 1024L,
            Modified = DateTime.Now.AddMinutes(-i),
            Ext = "txt",
        }).ToList();

        var sw = Stopwatch.StartNew();
        var sorted = FileSystemService.Arrange(list, SortKey.Name, false, null);
        sw.Stop();
        Assert.Equal(50000, sorted.Count);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"排序耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static void PerfSearch()
    {
        string root = T.Dir("perf_search");
        for (int i = 0; i < 1200; i++)
            File.WriteAllText(Path.Combine(root, $"条目_{i:0000}.txt"), "x");

        var sw = Stopwatch.StartNew();
        var result = FileSystemService.Search(root, "条目_", 3000, 200, CancellationToken.None);
        sw.Stop();
        Assert.Equal(200, result.Count);
        Assert.True(sw.ElapsedMilliseconds < 6000, $"搜索耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static void PerfFolderSize()
    {
        string dir = T.Dir("perf_size");
        for (int i = 0; i < 300; i++)
            File.WriteAllBytes(Path.Combine(dir, $"f{i}.bin"), new byte[1024]);

        var sw = Stopwatch.StartNew();
        long total = FileSystemService.FolderSize(dir, 1500, out int count);
        sw.Stop();
        Assert.Equal(300, count);
        Assert.Equal(300L * 1024, total);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"统计耗时 {sw.ElapsedMilliseconds} ms");
    }

    // ============================================================ 工具

    private static FileItem Make(string name, bool isDir = false, long size = 0,
        DateTime? mod = null, string ext = "txt")
        => new()
        {
            Name = name,
            FullPath = @"C:\x\" + name,
            IsDir = isDir,
            Size = size,
            Modified = mod ?? new DateTime(2023, 1, 1),
            Ext = isDir ? "" : ext,
        };

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new AssertFailException("STA 线程异常：" + error.Message);
    }
}
