using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileFlow.Models;

public sealed class FavoriteEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary>稳定标识（WebDAV 条目的虚拟路径用）。旧配置为空，加载时自动补齐。</summary>
    public string Id { get; set; } = "";

    /// <summary>网络位置登录账号（仅云盘/NAS 条目使用，收藏留空）。</summary>
    public string User { get; set; } = "";
    /// <summary>DPAPI（当前用户）加密后的密码 Base64。空 = 未设置。</summary>
    public string EncryptedPassword { get; set; } = "";
}

public sealed class PinConfig
{
    public List<string> Top { get; set; } = new();
    public List<string> Bottom { get; set; } = new();

    [JsonIgnore]
    public bool IsEmpty => Top.Count == 0 && Bottom.Count == 0;
}

/// <summary>单个文件夹的视图偏好（资源管理器「应用到所有文件夹」的按目录版本）。</summary>
public sealed class FolderView
{
    public string View { get; set; } = "";
    public string SortKey { get; set; } = "";
    public bool SortDesc { get; set; }
    public string GroupBy { get; set; } = "";
    public int IconTile { get; set; }

    /// <summary>该文件夹的列宽（键同 ColumnWidths：modified / created / accessed / type / size / path）。</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = new();

    /// <summary>该文件夹的自定义分组（名称 / 颜色 / 排序 / 关键词规则），随 state.json 持久化。</summary>
    public List<FolderCustomGroup> CustomGroups { get; set; } = new();

    /// <summary>该文件夹的标记分组（手动圈选成员，行着色显示），随 state.json 持久化。</summary>
    public List<FolderMarkGroup> MarkGroups { get; set; } = new();
}

/// <summary>文件夹内的一个自定义分类组：名称匹配任一关键词的项目归入该组。</summary>
public sealed class FolderCustomGroup
{
    public string Name { get; set; } = "";
    /// <summary>组头色条颜色（#RRGGBB 或 #AARRGGBB）。</summary>
    public string Color { get; set; } = "#4CC2FF";
    /// <summary>组排序（升序显示，未分组始终排最后）。</summary>
    public int Sort { get; set; } = 0;
    /// <summary>关键词规则：项目名称包含任一关键词（忽略大小写）即归入本组。</summary>
    public List<string> Keywords { get; set; } = new();
}

/// <summary>文件夹内的一个标记分组：用户手动圈选若干项目（可不相邻），成员行按组色着色显示。</summary>
public sealed class FolderMarkGroup
{
    public string Name { get; set; } = "";
    /// <summary>组色（#RRGGBB），用于成员行背景与左缘色条。</summary>
    public string Color { get; set; } = "#F87454";
    /// <summary>成员（文件/文件夹名，相对本文件夹；跨会话持久化）。</summary>
    public List<string> Members { get; set; } = new();
    /// <summary>组内排序：空=用户原有排序，name=名称，size=大小，modified=修改日期（组头 ⇅ 按钮循环切换）。</summary>
    public string InnerSort { get; set; } = "";
}

/// <summary>用户保存的搜索（关键词 + 筛选条件 + 范围）。</summary>
public sealed class SavedSearch
{
    public string Name { get; set; } = "";
    public string Query { get; set; } = "";
    public string Type { get; set; } = "any";
    public string Date { get; set; } = "any";
    public string Size { get; set; } = "any";
    public string Scope { get; set; } = "folder";
}

public sealed class AppState
{
    public string Theme { get; set; } = "system";     // system | dark | light
    /// <summary>界面字体族。空 = 默认（Microsoft YaHei UI, Segoe UI）。</summary>
    public string FontFamily { get; set; } = "";
    public string View { get; set; } = "details";     // details | list | icons | tiles
    public string GroupBy { get; set; } = "none";      // none | type | date | size
    public bool ShowPreview { get; set; } = true;
    public double PreviewWidth { get; set; } = 312;
    public double IconTile { get; set; } = 96;
    public bool ShowHidden { get; set; }

    /// <summary>把任意图标尺寸吸附到资源管理器的四档：小 16 / 中 48 / 大 96 / 超大 256。</summary>
    public static double NormalizeIconTile(double value)
    {
        double[] tiers = { 16, 48, 96, 256 };
        double best = tiers[0];
        foreach (var t in tiers)
            if (Math.Abs(t - value) < Math.Abs(best - value)) best = t;
        return best;
    }
    /// <summary>搜索范围：folder（本层筛选）/ deep（含子目录）/ global（全盘索引）。</summary>
    public string SearchScope { get; set; } = "folder";
    public string SortKey { get; set; } = "name";
    public bool SortDesc { get; set; }

    /// <summary>列宽（键：modified / type / size），名称列始终自适应。</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = new();

    /// <summary>被隐藏的列（键同上）。</summary>
    public List<string> HiddenColumns { get; set; } = new();

    /// <summary>是否已把 v1.46 新增的元数据列默认设为隐藏（只迁移一次）。</summary>
    public bool MetaColumnsSeeded { get; set; }

    /// <summary>是否已完成「创建/访问日期列默认隐藏」的一次性迁移（只迁移一次）。</summary>
    public bool DefaultColumnsSeeded { get; set; }

    /// <summary>上次打开的标签页路径，下次启动恢复。</summary>
    public List<string> Tabs { get; set; } = new();

    public int ActiveTab { get; set; }
    public List<FavoriteEntry> Favorites { get; set; } = new();

    /// <summary>侧栏「云盘 / NAS」自定义网络位置（UNC 共享、映射盘符或任意本地路径）。</summary>
    public List<FavoriteEntry> NetworkLocations { get; set; } = new();

    /// <summary>随千奈启动自动运行内置 AList。</summary>
    public bool AListAutoStart { get; set; }

    /// <summary>内置 AList 下载镜像源，每行一条：含 {url} 占位符则替换，否则按前缀拼接。留空 = 仅 GitHub 直连。</summary>
    public string DownloadMirrors { get; set; } = "";

    /// <summary>多选模式：条目显示复选框，单击切换勾选，批量操作条常驻。会话级状态，不持久化（启动总是关闭）。</summary>
    [JsonIgnore]
    public bool MultiSelectMode { get; set; }

    /// <summary>是否在文件名里显示扩展名（资源管理器「文件扩展名」开关）。</summary>
    public bool ShowExtensions { get; set; } = true;

    /// <summary>是否显示受保护的操作系统文件（隐藏 + 系统属性）。默认显示，保持原有行为。</summary>
    public bool ShowSuperHidden { get; set; } = true;

    /// <summary>按文件夹记住视图 / 排序 / 分组 / 图标尺寸；键为规范化路径。</summary>
    public Dictionary<string, FolderView> FolderViews { get; set; } = new();

    /// <summary>最近访问过的文件夹（快速访问用，最新在前）。</summary>
    public List<string> RecentFolders { get; set; } = new();

    /// <summary>最近打开过的文件（快速访问用，最新在前）。</summary>
    public List<string> RecentFiles { get; set; } = new();

    /// <summary>是否在侧栏显示「最近访问」。</summary>
    public bool ShowRecent { get; set; } = true;

    /// <summary>最近访问最多保留的条数（文件夹 + 文件合计）。</summary>
    public int RecentLimit { get; set; } = 20;

    /// <summary>侧栏是否显示「常用位置」。</summary>
    public bool ShowQuickAccess { get; set; } = true;

    /// <summary>侧栏是否显示「私密空间」。</summary>
    public bool ShowVaultSection { get; set; } = true;

    /// <summary>侧栏是否显示「收藏」。</summary>
    public bool ShowFavoritesSection { get; set; } = true;

    /// <summary>侧栏是否显示「云盘 / NAS」。</summary>
    public bool ShowNetworkSection { get; set; } = true;

    /// <summary>侧栏是否显示「文件夹树」。</summary>
    public bool ShowFolderTreeSection { get; set; } = true;

    /// <summary>侧栏是否显示「系统位置」（回收站、控制面板）。</summary>
    public bool ShowSystemLocations { get; set; } = true;

    /// <summary>侧栏是否显示「此电脑」驱动器列表。</summary>
    public bool ShowDrivesSection { get; set; } = true;

    /// <summary>标题栏是否显示快速搜索框。</summary>
    public bool TitleBarSearch { get; set; } = true;

    /// <summary>标题栏是否显示主题切换按钮。</summary>
    public bool TitleBarTheme { get; set; } = true;

    /// <summary>标题栏是否显示设置按钮。</summary>
    public bool TitleBarSettings { get; set; } = true;

    /// <summary>登录 Windows 后自动启动本程序（写入 HKCU 启动项）。</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>由启动项拉起时最小化到任务栏，不抢焦点。</summary>
    public bool StartMinimized { get; set; }

    /// <summary>登录时替代 Windows 资源管理器作为系统外壳（HKLM\...\Winlogon\Shell，需管理员权限，下次登录生效）。</summary>
    public bool ReplaceExplorer { get; set; }

    /// <summary>进程优先级：normal 普通 | above 高于正常 | high 高。</summary>
    public string ProcessPriority { get; set; } = "above";

    /// <summary>自定义快捷键：动作 ID → 手势（如 "Ctrl+Shift+N"）；空字符串表示未绑定。</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    /// <summary>用户保存的搜索。</summary>
    public List<SavedSearch> SavedSearches { get; set; } = new();

    /// <summary>搜索历史（最新在前）。</summary>
    public List<string> SearchHistory { get; set; } = new();

    /// <summary>搜索筛选：类型（any / folder / document / image / video / audio / archive）。</summary>
    public string SearchTypeFilter { get; set; } = "any";

    /// <summary>搜索筛选：修改日期（any / today / 7d / 30d / year）。</summary>
    public string SearchDateFilter { get; set; } = "any";

    /// <summary>搜索筛选：大小（any / small / medium / large）。</summary>
    public string SearchSizeFilter { get; set; } = "any";

    public Dictionary<string, PinConfig> Pins { get; set; } = new();
    public string? LastPath { get; set; }
    public double WindowWidth { get; set; } = 1340;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// 压缩包操作使用的程序。值为 "builtin" 表示 FileFlow 内置，否则为外部程序路径。
    /// 打开 / 解压 / 压缩 三者可独立设置（例如：打开用内置、解压用 Bandizip）。
    /// </summary>
    public string ArchiveOpenHandler { get; set; } = "builtin";
    /// <summary>打开压缩包的参数模板。占位符：{archive}。</summary>
    public string ArchiveOpenArgs { get; set; } = "{archive}";

    public string ArchiveExtractHandler { get; set; } = "builtin";
    /// <summary>解压参数模板。占位符：{archive} {dest}。</summary>
    public string ArchiveExtractArgs { get; set; } = "{archive} {dest}";

    public string ArchiveCompressHandler { get; set; } = "builtin";
    /// <summary>压缩参数模板。占位符：{archive} {files}。</summary>
    public string ArchiveCompressArgs { get; set; } = "{archive} {files}";

    /// <summary>v1.12 的单开关配置，仅用于旧配置迁移，新版本不再写入。</summary>
    public string ArchiveToolPath { get; set; } = "";

    /// <summary>文件右键菜单里被隐藏的菜单项 key（见 MenuCatalog）。</summary>
    public List<string> HiddenFileMenuItems { get; set; } = new();

    /// <summary>空白右键菜单里被隐藏的菜单项 key（见 MenuCatalog）。</summary>
    public List<string> HiddenEmptyMenuItems { get; set; } = new();

    /// <summary>被用户停用的插件 id。未列出的插件默认启用。</summary>
    public List<string> DisabledPlugins { get; set; } = new();

    /// <summary>是否接管系统文件对话框（打开/保存/选择文件夹）。</summary>
    public bool TakeoverDialogs { get; set; }

    /// <summary>把「打开文件夹」指向本程序（注册当前用户的 Folder / Directory 打开命令）。</summary>
    /// <summary>是否接管「其他程序打开文件夹」。</summary>
    public bool FolderOpenHandler { get; set; }

    /// <summary>关闭主窗口时最小化到托盘（进程常驻，打开目录秒开）。托盘右键可真正退出。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>更新源：GitHub 仓库 owner/repo，或 latest.json 的完整 URL。空 = 不检查。</summary>
    public string UpdateSource { get; set; } = "";

    /// <summary>启动时每天自动检查一次更新。</summary>
    public bool UpdateCheckEnabled { get; set; } = true;

    /// <summary>发现新版本后自动下载、校验并静默安装（默认开启）。</summary>
    public bool AutoInstallUpdates { get; set; } = true;

    /// <summary>上次检查更新的 UTC 时间（同一天不重复检查）。</summary>
    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>启动时强制锁定私密空间（修复上次被强制结束遗留的解锁状态）。</summary>
    public bool VaultLockOnStart { get; set; } = true;

    /// <summary>私密空间闲置自动锁定时间（分钟）。1-720，默认 15。</summary>
    public int VaultIdleMinutes { get; set; } = 15;

    /// <summary>私密空间加密模式：shallow（浅层：隐藏+权限）/ deep（深度：AES 内容与文件名加密）。
    /// 空 = 尚未选择，首次创建私密空间时会弹出选择。</summary>
    public string VaultCryptoMode { get; set; } = "";

    /// <summary>侧栏「文件夹树」是否收起（用户手动折叠）。</summary>
    public bool TreeCollapsed { get; set; }

    /// <summary>外部搜索工具路径（如 Everything 的 es.exe）。空 = 未配置。</summary>
    public string SearchToolPath { get; set; } = "";

    /// <summary>外部搜索工具参数模板，占位符 {query} {folder} {limit}。</summary>
    public string SearchToolArgs { get; set; } = "-n {limit} -utf8 {query}";

    /// <summary>搜索结果上限（内部与外部搜索共用）。</summary>
    public int SearchLimit { get; set; } = 500;

    /// <summary>外部搜索工具超时（毫秒）。</summary>
    public int SearchTimeoutMs { get; set; } = 8000;

    /// <summary>外部工具调用失败时自动回退到内部搜索。</summary>
    public bool SearchFallback { get; set; } = true;
}

public static class StateStore
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow");

    private static readonly string File =
        Path.Combine(Dir, "state.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppState Load()
    {
        try
        {
            if (!System.IO.File.Exists(File)) return new AppState();
            string text = System.IO.File.ReadAllText(File);
            var state = JsonSerializer.Deserialize<AppState>(text, Json) ?? new AppState();

            // 旧版本的连续图标尺寸（88/112/144/180）吸附到新的四档
            state.IconTile = state.IconTile > 0 ? AppState.NormalizeIconTile(state.IconTile) : 96;

            // 迁移 v1.12 的单开关配置：一个外部程序 → 打开/解压/压缩 三项
            if (!string.IsNullOrWhiteSpace(state.ArchiveToolPath))
            {
                if (state.ArchiveOpenHandler == "builtin") state.ArchiveOpenHandler = state.ArchiveToolPath;
                if (state.ArchiveExtractHandler == "builtin") state.ArchiveExtractHandler = state.ArchiveToolPath;
                if (state.ArchiveCompressHandler == "builtin") state.ArchiveCompressHandler = state.ArchiveToolPath;
            }

            // WebDAV 条目需要稳定 Id；旧配置为空时补齐
            foreach (var loc in state.NetworkLocations)
            {
                if (string.IsNullOrEmpty(loc.Id))
                    loc.Id = Guid.NewGuid().ToString("N");
            }

            // 新增的「创建日期 / 访问日期」列默认隐藏，避免升级后表格突然变宽。
            // 必须用一次性标记：用户主动把所有列设为可见后，重启不能再被塞回隐藏项。
            if (!state.DefaultColumnsSeeded)
            {
                if (!state.MetaColumnsSeeded && state.HiddenColumns.Count == 0)
                {
                    state.HiddenColumns.Add("created");
                    state.HiddenColumns.Add("accessed");
                }
                state.DefaultColumnsSeeded = true;
            }

            // v1.46 新增的元数据列同样默认隐藏（老配置一次性补齐）
            if (!state.MetaColumnsSeeded)
            {
                foreach (var key in new[] { "taken", "tags", "rating", "dimensions", "duration", "authors" })
                    if (!state.HiddenColumns.Contains(key)) state.HiddenColumns.Add(key);
                state.MetaColumnsSeeded = true;
            }

            return state;
        }
        catch
        {
            return new AppState();
        }
    }

    public static void Save(AppState state)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = File + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
            System.IO.File.Move(tmp, File, overwrite: true);
        }
        catch
        {
            /* 状态保存失败不影响使用 */
        }
    }

    /// <summary>文件夹用于索引置顶记录的键。</summary>
    public static string FolderKey(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\').ToLowerInvariant(); }
        catch { return path.ToLowerInvariant(); }
    }
}
