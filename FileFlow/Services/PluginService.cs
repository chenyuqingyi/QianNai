using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using FileFlow.Models;
using FileFlow.Plugin;

namespace FileFlow.Services;

/// <summary>plugin.json 里的一条命令。</summary>
public sealed class PluginCommandSpec
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>selection（右键选中项） / background（右键空白处）。省略则两者都显示。</summary>
    public List<string> Contexts { get; set; } = new();

    /// <summary>限定扩展名（带点，小写）。留空表示不限。多个选中项只要有一个匹配就显示。</summary>
    public List<string> Extensions { get; set; } = new();
}

/// <summary>外部程序型插件：不写代码，直接调 exe。</summary>
public sealed class PluginExecSpec
{
    public string Path { get; set; } = "";

    /// <summary>参数模板：{folder} 当前目录，{paths} 选中项（带引号，空格分隔）。</summary>
    public string Arguments { get; set; } = "{paths}";
}

public sealed class PluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>托管插件程序集文件名（相对插件目录）。外部程序型插件留空。</summary>
    public string Entry { get; set; } = "";

    /// <summary>外部程序型插件的配置。与 Entry 二选一。</summary>
    public PluginExecSpec? Exec { get; set; }

    public List<PluginCommandSpec> Commands { get; set; } = new();
}

/// <summary>已发现的插件。</summary>
public sealed class PluginEntry
{
    public PluginManifest Manifest { get; init; } = new();
    public string Folder { get; init; } = "";
    public IFileFlowPlugin? Instance { get; set; }
    public string? Error { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsExternal => Manifest.Exec != null;

    public string Title => string.IsNullOrWhiteSpace(Manifest.Name) ? Path.GetFileName(Folder) : Manifest.Name;
}

/// <summary>
/// 插件发现、加载与执行。
/// 插件目录：%APPDATA%\FileFlow\plugins\&lt;任意子目录&gt;\plugin.json，
/// 以及程序目录下的 plugins（便携版）。
/// </summary>
public static class PluginService
{
    private static readonly List<PluginEntry> Entries = new();

    public static IReadOnlyList<PluginEntry> Plugins => Entries;

    /// <summary>宿主实现，由主窗口启动时注入。设置页「重新加载」也依赖它。</summary>
    public static IPluginHost? Host { get; set; }

    public static string Root { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileFlow", "plugins");

    private static string PortableRoot => Path.Combine(AppContext.BaseDirectory, "plugins");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>重新扫描并加载全部插件。禁用项只解析清单，不实例化。</summary>
    public static void Reload(AppState state)
    {
        if (Host is not { } host) return;

        Entries.Clear();
        Directory.CreateDirectory(Root);

        var disabled = new HashSet<string>(
            state.DisabledPlugins ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string root in new[] { PortableRoot, Root })
        {
            if (!Directory.Exists(root)) continue;

            string[] folders;
            try { folders = Directory.GetDirectories(root); }
            catch { continue; }

            foreach (string folder in folders)
            {
                string manifestPath = Path.Combine(folder, "plugin.json");
                if (!File.Exists(manifestPath)) continue;

                PluginManifest? manifest;
                try
                {
                    manifest = JsonSerializer.Deserialize<PluginManifest>(
                        File.ReadAllText(manifestPath), Json);
                }
                catch (Exception ex)
                {
                    Entries.Add(new PluginEntry
                    {
                        Folder = folder,
                        Manifest = new PluginManifest { Id = folder, Name = Path.GetFileName(folder) },
                        Error = "plugin.json 解析失败：" + ex.Message,
                    });
                    continue;
                }

                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Id))
                {
                    Entries.Add(new PluginEntry
                    {
                        Folder = folder,
                        Manifest = new PluginManifest { Id = folder, Name = Path.GetFileName(folder) },
                        Error = "plugin.json 缺少 id 字段",
                    });
                    continue;
                }

                if (!seen.Add(manifest.Id)) continue;   // 同 id 只取第一个

                var entry = new PluginEntry
                {
                    Folder = folder,
                    Manifest = manifest,
                    Enabled = !disabled.Contains(manifest.Id),
                };

                if (entry.Enabled && !entry.IsExternal)
                {
                    try { entry.Instance = LoadManaged(entry, host); }
                    catch (Exception ex) { entry.Error = "加载失败：" + ex.Message; }
                }

                Entries.Add(entry);
            }
        }
    }

    private static IFileFlowPlugin LoadManaged(PluginEntry entry, IPluginHost host)
    {
        string assemblyPath = Path.Combine(entry.Folder, entry.Manifest.Entry);
        if (string.IsNullOrWhiteSpace(entry.Manifest.Entry))
            throw new InvalidOperationException("没有 entry，也没有 exec");
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException("找不到插件程序集", entry.Manifest.Entry);

        var context = new PluginLoadContext(assemblyPath);
        var assembly = context.LoadFromAssemblyPath(assemblyPath);

        Type? type;
        try
        {
            type = assembly.GetTypes().FirstOrDefault(
                t => typeof(IFileFlowPlugin).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);
        }
        catch (ReflectionTypeLoadException ex)
        {
            throw new InvalidOperationException(
                "读取类型失败：" + ex.LoaderExceptions.FirstOrDefault()?.Message, ex);
        }

        if (type == null)
            throw new InvalidOperationException("程序集里没有实现 IFileFlowPlugin 的类型");

        var plugin = (IFileFlowPlugin)Activator.CreateInstance(type)!;
        plugin.Initialize(host);
        return plugin;
    }

    /// <summary>按右键位置与选中项筛选出可用命令。</summary>
    public static List<(PluginEntry Entry, PluginCommandSpec Command)> Commands(
        string context, IReadOnlyList<PluginItem> selection)
    {
        var result = new List<(PluginEntry, PluginCommandSpec)>();

        foreach (var entry in Entries)
        {
            if (!entry.Enabled || entry.Error != null) continue;
            if (!entry.IsExternal && entry.Instance == null) continue;

            foreach (var cmd in entry.Manifest.Commands)
            {
                if (string.IsNullOrWhiteSpace(cmd.Label)) continue;

                if (cmd.Contexts.Count > 0 &&
                    !cmd.Contexts.Any(c => string.Equals(c, context, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (context == "selection" && cmd.Extensions.Count > 0)
                {
                    bool match = selection.Any(item =>
                        !item.IsFolder &&
                        cmd.Extensions.Any(ext => string.Equals(
                            NormalizeExt(ext), item.Extension, StringComparison.OrdinalIgnoreCase)));
                    if (!match) continue;
                }

                result.Add((entry, cmd));
            }
        }

        return result;
    }

    private static string NormalizeExt(string ext)
    {
        ext = (ext ?? "").Trim().ToLowerInvariant();
        return ext.Length == 0 || ext.StartsWith('.') ? ext : "." + ext;
    }

    /// <summary>后台执行插件命令，异常统一转成提示，不影响主程序。</summary>
    public static void Execute(PluginEntry entry, PluginCommandSpec command, IPluginHost host)
    {
        if (entry.IsExternal)
        {
            RunExternal(entry, host);
            return;
        }

        Task.Run(() =>
        {
            try
            {
                entry.Instance?.Execute(command.Id, host);
            }
            catch (Exception ex)
            {
                host.Toast($"插件「{entry.Title}」执行失败：{ex.Message}");
            }
        });
    }

    private static void RunExternal(PluginEntry entry, IPluginHost host)
    {
        var exec = entry.Manifest.Exec!;
        try
        {
            string exe = ResolveExecutable(exec.Path, entry.Folder);
            if (!File.Exists(exe))
            {
                host.Toast($"插件「{entry.Title}」找不到程序：{exec.Path}");
                return;
            }

            var items = host.SelectedItems;
            string paths = string.Join(" ", items.Select(i => Quote(i.FullPath)));
            string args = (exec.Arguments ?? "{paths}")
                .Replace("{paths}", paths)
                .Replace("{folder}", Quote(host.CurrentFolder))
                .Replace("{names}", string.Join(" ", items.Select(i => Quote(i.Name))));

            var psi = new ProcessStartInfo(exe)
            {
                Arguments = args,
                UseShellExecute = true,
                WorkingDirectory = Directory.Exists(host.CurrentFolder)
                    ? host.CurrentFolder
                    : entry.Folder,
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            host.Toast($"插件「{entry.Title}」启动失败：{ex.Message}");
        }
    }

    private static string ResolveExecutable(string path, string pluginFolder)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (Path.IsPathRooted(path)) return path;
        return Path.Combine(pluginFolder, path);
    }

    private static string Quote(string value) => "\"" + (value ?? "").Replace("\"", "\\\"") + "\"";

    /// <summary>插件目录里可放依赖 dll；FileFlow.Plugin 用宿主已加载的那一份，保证类型一致。</summary>
    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginPath) : base("FileFlowPlugin:" + pluginPath)
            => _resolver = new AssemblyDependencyResolver(pluginPath);

        protected override Assembly? Load(AssemblyName name)
        {
            if (string.Equals(name.Name, "FileFlow.Plugin", StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.Equals(name.Name, "FileFlow", StringComparison.OrdinalIgnoreCase))
                return null;

            string? path = _resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
