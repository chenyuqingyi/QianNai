using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FileFlow.Models;
using FileFlow.Services;

namespace FileFlow;

/// <summary>
/// 主窗口第六部分：侧栏目录树。
/// 逐层懒加载——展开一个节点才去枚举它的子目录，避免启动时扫描整块盘。
/// </summary>
public partial class MainWindow
{
    private bool _treeSyncing;
    private bool _treeBuilt;

    private static readonly object TreePlaceholder = new();

    private void BuildTree()
    {
        if (FolderTree == null) return;

        FolderTree.Items.Clear();

        foreach (var d in _drives)
        {
            var item = MakeNode(d.Path, string.IsNullOrEmpty(d.Label) ? d.Letter : $"{d.Letter}  {d.Label}");
            FolderTree.Items.Add(item);
        }

        _treeBuilt = true;
    }

    private TreeViewItem MakeNode(string path, string label)
    {
        var item = new TreeViewItem
        {
            Header = label,
            Tag = path,
            ToolTip = path,
        };

        // 占位：让节点先出现展开箭头，真正展开时再枚举
        item.Items.Add(TreePlaceholder);
        item.Expanded += TreeItem_Expanded;
        return item;
    }

    private void TreeItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem item) return;
        FillNode(item);
    }

    private void FillNode(TreeViewItem item)
    {
        if (item.Items.Count != 1 || !ReferenceEquals(item.Items[0], TreePlaceholder)) return;

        item.Items.Clear();

        if (item.Tag is not string path) return;

        foreach (var dir in SubDirectories(path))
            item.Items.Add(MakeNode(dir, Path.GetFileName(dir)));
    }

    private static IEnumerable<string> SubDirectories(string path)
    {
        IEnumerable<string> raw;
        try
        {
            raw = Directory.EnumerateDirectories(path, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                RecurseSubdirectories = false,
            });
        }
        catch
        {
            return Array.Empty<string>();
        }

        try
        {
            return raw.OrderBy(p => Path.GetFileName(p), StringComparer.CurrentCultureIgnoreCase)
                .Take(400)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private void FolderTree_SelectedChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_treeSyncing) return;
        if (e.NewValue is not TreeViewItem item || item.Tag is not string path) return;

        // 点击当前文件夹的节点就不用再导航一次
        if (string.Equals(path.TrimEnd('\\'), _cwd.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;

        _ = NavigateAsync(path);
    }

    /// <summary>让目录树自动展开并选中当前路径。找不到就安静地什么都不做。</summary>
    private void RevealInTree(string path)
    {
        if (!_treeBuilt || FolderTree.Items.Count == 0) return;

        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return;

        TreeViewItem? node = FolderTree.Items.OfType<TreeViewItem>()
            .FirstOrDefault(t => string.Equals(t.Tag as string, root, StringComparison.OrdinalIgnoreCase));
        if (node == null) return;

        _treeSyncing = true;
        try
        {
            node.IsExpanded = true;

            string rest = path.Substring(root.Length).Trim('\\');
            if (rest.Length > 0)
            {
                string acc = root;
                foreach (var seg in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    acc = Path.Combine(acc, seg);
                    var child = node.Items.OfType<TreeViewItem>()
                        .FirstOrDefault(t => string.Equals(t.Tag as string, acc, StringComparison.OrdinalIgnoreCase));
                    if (child == null) break;

                    child.IsExpanded = true;
                    node = child;
                }
            }

            node.IsSelected = true;
            node.BringIntoView();
        }
        finally
        {
            _treeSyncing = false;
        }
    }
}
