using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using FileFlow.Services;

namespace FileFlow.Tests;

/// <summary>
/// 发布前外部环境抽验：真实 SMB、OneDrive 占位、回收站、媒体元数据、
/// 可移动盘/AList 等环境探测。运行：--env
/// </summary>
internal static class ExternalSpotCheck
{
    private sealed record Item(string Id, string Name, string Status, string Detail, long Ms);
    private static readonly List<Item> Items = new();

    public static int Run()
    {
        Console.WriteLine("=== 发布前外部环境抽验 ===");
        Console.WriteLine();

        Check("ENV-SMB-01", "真实 SMB 映射/读取/断开", RealSmb);
        Check("ENV-SMB-02", "UNC 路径直接连接", UncConnect);
        Check("ENV-CLOUD-01", "合成 Offline 文件云占位标记", SyntheticCloudMarker);
        Check("ENV-CLOUD-02", "真实 OneDrive 目录与云占位样本", OneDriveSample);
        Check("ENV-RECYCLE-01", "真实回收站浏览（不清空）", RecycleBrowse);
        Check("ENV-MEDIA-01", "真实 WAV 元数据与时长", WavMeta);
        Check("ENV-ALIST-01", "内置 AList 安装状态", AListState);
        Check("ENV-REMOVABLE-01", "可移动盘/U 盘环境", RemovableState);

        int pass = Items.Count(i => i.Status == "通过");
        int fail = Items.Count(i => i.Status == "失败");
        int skip = Items.Count(i => i.Status == "跳过");
        int observe = Items.Count(i => i.Status == "观察");
        Console.WriteLine();
        Console.WriteLine($"抽验结果：通过 {pass}，失败 {fail}，跳过 {skip}，观察 {observe}");
        Save();
        try { if (Directory.Exists(T.TestRoot)) Directory.Delete(T.TestRoot, recursive: true); } catch { }
        return fail == 0 ? 0 : 1;
    }

    private static string RealSmb()
    {
        string? letter = NetConnectionService.FirstFreeDriveLetter();
        if (letter == null) throw new SkipException("没有空闲盘符");

        string? err = NetConnectionService.MapNetworkDrive(@"\\localhost\C$", letter, null, null);
        if (err != null)
            throw new AssertFailException($"服务映射失败：{err}（net use 手工映射成功，需检查服务凭据/标志）");

        try
        {
            Assert.True(Directory.Exists(letter + "\\"), "映射后盘符不可访问");
            Assert.True(Directory.Exists(Path.Combine(letter + "\\", "Windows")), "映射后看不到 Windows");
            Assert.True(File.Exists(Path.Combine(letter + "\\", "Windows", "win.ini")), "映射后无法读取 win.ini");
        }
        finally
        {
            NetConnectionService.UnmapNetworkDrive(letter);
        }

        Assert.False(Directory.Exists(letter + "\\"), "断开后盘符仍可访问");
        return $"{letter} → \\\\localhost\\C$ 映射、读取、断开均成功";
    }

    private static string UncConnect()
    {
        string? err = NetConnectionService.EnsureConnected(@"\\localhost\C$", null, null);
        if (err != null)
            throw new AssertFailException($"UNC 直连失败：{err}（net use 手工映射成功）");
        return @"\\localhost\C$ 直连成功";
    }

    private static string SyntheticCloudMarker()
    {
        string dir = T.Dir("env_cloud_synth");
        string cloud = T.WriteFile(dir, "cloud.txt", "cloud");
        string local = T.WriteFile(dir, "local.txt", "local");
        File.SetAttributes(cloud, File.GetAttributes(cloud) | FileAttributes.Offline);

        var items = FileSystemService.List(dir, false, CancellationToken.None);
        var c = items.First(i => i.Name == "cloud.txt");
        var l = items.First(i => i.Name == "local.txt");
        Assert.True(c.IsCloudPlaceholder, "Offline 文件未被识别为云占位");
        Assert.False(l.IsCloudPlaceholder, "普通文件被误标为云占位");
        return "Offline 文件显示“仅在线”，普通文件无标记";
    }

    private static string OneDriveSample()
    {
        string od = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive");
        if (!Directory.Exists(od)) throw new SkipException("无 OneDrive 目录");

        var items = FileSystemService.List(od, false, CancellationToken.None);
        Assert.True(items.Count > 0, "OneDrive 目录列表为空");
        var doc = items.FirstOrDefault(i => i.Name == "账号.docx");
        if (doc == null) return $"OneDrive 可列 {items.Count} 项；未找到 账号.docx 样本";
        return $"OneDrive 可列 {items.Count} 项；账号.docx IsCloudPlaceholder={doc.IsCloudPlaceholder}（属性仅 ReparsePoint/0B）";
    }

    private static string RecycleBrowse()
    {
        var items = ShellNamespaceService.List("shell:RecycleBinFolder");
        Assert.True(items.Count > 0, "回收站列表为空");
        return $"回收站可浏览，共 {items.Count} 项；未执行清空";
    }

    private static string WavMeta()
    {
        string dir = T.Dir("env_wav");
        string wav = Path.Combine(dir, "tone.wav");
        CreateWav(wav, 3);
        var meta = ShellProps.ReadMetaAsync(wav).GetAwaiter().GetResult();
        Assert.NotNull(meta, "WAV 元数据为空");
        Assert.True(meta!.DurationSeconds >= 2.5 && meta.DurationSeconds <= 3.5,
            $"WAV 时长异常：{meta.DurationSeconds}");
        return $"WAV 时长 {meta.DurationSeconds:F1}s，元数据读取正常";
    }

    private static string AListState()
    {
        if (!AListService.IsInstalled) throw new SkipException("AList 未安装，未执行真实启动/管理页抽验");
        return "AList 已安装（未启动服务）";
    }

    private static string RemovableState()
    {
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable).Select(d => d.Name).ToList();
        if (drives.Count == 0) throw new SkipException("当前机器无可移动盘，无法验证 U 盘系统菜单");
        return "可移动盘：" + string.Join(", ", drives);
    }

    private static void CreateWav(string path, int seconds)
    {
        const int sampleRate = 8000;
        const short channels = 1;
        const short bits = 16;
        int dataSize = sampleRate * seconds * channels * bits / 8;
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataSize);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write(channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * bits / 8);
        w.Write((short)(channels * bits / 8));
        w.Write(bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataSize);
        w.Write(new byte[dataSize]);
    }

    private static void Check(string id, string name, Func<string> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string detail = body();
            Items.Add(new Item(id, name, "通过", detail, sw.ElapsedMilliseconds));
            Console.WriteLine($"[通过] {id} {name} → {detail}");
        }
        catch (SkipException ex)
        {
            Items.Add(new Item(id, name, "跳过", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[跳过] {id} {name} → {ex.Message}");
        }
        catch (Exception ex)
        {
            Items.Add(new Item(id, name, "失败", ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"[失败] {id} {name} → {ex.Message}");
        }
    }

    private static void Save()
    {
        var payload = new
        {
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Version = "1.47.2",
            Summary = new
            {
                Total = Items.Count,
                Pass = Items.Count(i => i.Status == "通过"),
                Fail = Items.Count(i => i.Status == "失败"),
                Skip = Items.Count(i => i.Status == "跳过"),
                Observe = Items.Count(i => i.Status == "观察"),
            },
            Items,
        };
        File.WriteAllText(Path.Combine(T.ResultsDir, "external-spotcheck-results.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
    }
}
