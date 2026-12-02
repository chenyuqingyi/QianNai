using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileFlow.Models;

namespace FileFlow;

/// <summary>
/// 文件夹自定义分组编辑对话框：增删组、排序（上移/下移）、命名、选色、关键词规则。
/// 「确定」把结果带回主窗口（SaveCustomGroups 持久化到 state.json）。
/// </summary>
public partial class FolderGroupDialog : Window
{
    /// <summary>保存结果（确定时非空）。</summary>
    public List<FolderCustomGroup>? Result { get; private set; }

    private readonly List<FolderCustomGroup> _groups;
    private readonly Dictionary<FolderCustomGroup, bool> _dirty = new();   // 编辑过但未同步回列表
    private bool _loading;

    public FolderGroupDialog(string folderPath, List<FolderCustomGroup> groups)
    {
        InitializeComponent();
        Title = "自定义分组 — " + folderPath;
        // 深拷贝编辑副本：取消不落盘
        _groups = groups
            .OrderBy(g => g.Sort)
            .Select(g => new FolderCustomGroup
            {
                Name = g.Name,
                Color = g.Color,
                Sort = g.Sort,
                Keywords = new List<string>(g.Keywords),
            })
            .ToList();
        RefreshList();
        if (_groups.Count > 0) GroupList.SelectedIndex = 0;
    }

    // —— 列表刷新 ——
    private void RefreshList()
    {
        _loading = true;
        try
        {
            var selected = GroupList.SelectedItem as ListBoxItem;
            string? selName = (selected?.Tag as FolderCustomGroup)?.Name;

            GroupList.Items.Clear();
            foreach (var g in _groups)
            {
                var color = ParseColor(g.Color);
                var panel = new StackPanel { Orientation = Orientation.Horizontal };
                panel.Children.Add(new Border
                {
                    Width = 12,
                    Height = 12,
                    CornerRadius = new CornerRadius(3),
                    Margin = new Thickness(8, 0, 6, 0),
                    Background = new SolidColorBrush(color),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                panel.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(g.Name) ? "（未命名）" : g.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                panel.Children.Add(new TextBlock
                {
                    Text = "   " + string.Join(", ", g.Keywords),
                    Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8E)),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                GroupList.Items.Add(new ListBoxItem { Content = panel, Tag = g });
            }

            // 恢复选中
            for (int i = 0; i < GroupList.Items.Count; i++)
            {
                if (GroupList.Items[i] is ListBoxItem it && (it.Tag as FolderCustomGroup)?.Name == selName)
                {
                    GroupList.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _loading = false;
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool has = GroupList.SelectedItem is ListBoxItem;
        UpBtn.IsEnabled = has && GroupList.SelectedIndex > 0;
        DownBtn.IsEnabled = has && GroupList.SelectedIndex >= 0 && GroupList.SelectedIndex < GroupList.Items.Count - 1;
        DelBtn.IsEnabled = has;
        EditPane.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
    }

    private FolderCustomGroup? Selected()
        => (GroupList.SelectedItem as ListBoxItem)?.Tag as FolderCustomGroup;

    // —— 选中切换：把编辑面板切到选中组 ——
    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        var g = Selected();
        _loading = true;
        try
        {
            if (g != null)
            {
                NameBox.Text = g.Name;
                KeywordsBox.Text = string.Join(", ", g.Keywords);
            }
            else
            {
                NameBox.Text = "";
                KeywordsBox.Text = "";
            }
        }
        finally
        {
            _loading = false;
        }
    }

    // —— 编辑：Text 变化直接写回选中组（同时刷新列表行显示）——
    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        var g = Selected();
        if (g == null) return;
        g.Name = NameBox.Text;
        _dirty[g] = true;
        RefreshListKeepSelection();
    }

    private void KeywordsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        var g = Selected();
        if (g == null) return;
        g.Keywords = KeywordsBox.Text
            .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    private void Swatch_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var g = Selected();
        if (g == null) return;
        if (sender is Border b && b.Tag is string c) g.Color = c;
        RefreshListKeepSelection();
    }

    /// <summary>刷新列表但保持当前选中（编辑名称时避免抖动）。</summary>
    private void RefreshListKeepSelection()
    {
        int idx = GroupList.SelectedIndex;
        RefreshList();
        if (idx >= 0 && idx < GroupList.Items.Count) GroupList.SelectedIndex = idx;
    }

    // —— 增删 / 排序 ——
    private void AddBtn_Click(object sender, RoutedEventArgs e)
    {
        var g = new FolderCustomGroup
        {
            Name = "新分组 " + (_groups.Count + 1),
            Color = "#4CC2FF",
            Sort = _groups.Count == 0 ? 0 : _groups.Max(x => x.Sort) + 1,
            Keywords = new List<string>(),
        };
        _groups.Add(g);
        RefreshList();
        GroupList.SelectedIndex = GroupList.Items.Count - 1;
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void DelBtn_Click(object sender, RoutedEventArgs e)
    {
        var g = Selected();
        if (g == null) return;
        _groups.Remove(g);
        _dirty.Remove(g);
        RefreshList();
        if (GroupList.Items.Count > 0)
            GroupList.SelectedIndex = Math.Max(0, Math.Min(GroupList.SelectedIndex, GroupList.Items.Count - 1));
    }

    private void UpBtn_Click(object sender, RoutedEventArgs e)
    {
        int i = GroupList.SelectedIndex;
        if (i <= 0) return;
        (_groups[i - 1], _groups[i]) = (_groups[i], _groups[i - 1]);
        RefreshList();
        GroupList.SelectedIndex = i - 1;
    }

    private void DownBtn_Click(object sender, RoutedEventArgs e)
    {
        int i = GroupList.SelectedIndex;
        if (i < 0 || i >= _groups.Count - 1) return;
        (_groups[i + 1], _groups[i]) = (_groups[i], _groups[i + 1]);
        RefreshList();
        GroupList.SelectedIndex = i + 1;
    }

    // —— 确定 / 取消 ——
    private void OkBtn_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    protected override void OnClosed(EventArgs e)
    {
        // 窗口关闭（确定）时按列表顺序写回 Sort
        if (DialogResult == true)
        {
            for (int i = 0; i < _groups.Count; i++)
                _groups[i].Sort = i;
            // 过滤掉没有任何内容与规则的空组（未命名的组没有意义）
            Result = _groups
                .Where(g => !string.IsNullOrWhiteSpace(g.Name) || g.Keywords.Count > 0)
                .ToList();
        }
        base.OnClosed(e);
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return Color.FromRgb(0x4C, 0xC2, 0xFF);
        }
    }
}
