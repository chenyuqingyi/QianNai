using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileFlow;

/// <summary>新建标记分组的命名 + 选色小对话框。</summary>
public partial class MarkGroupDialog : Window
{
    public string GroupName => NameBox.Text.Trim();
    public string GroupColor { get; private set; } = "#F87454";

    public MarkGroupDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => { NameBox.Focus(); };
    }

    private void Swatch_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border b && b.Tag is string c)
        {
            GroupColor = c;
            // 高亮选中色板：把其它色板恢复原样（简单做法：提示文字显示当前色）
            Title = "新建标记分组 — " + c;
        }
    }

    private void OkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NameBox.Focus();
            return;
        }
        DialogResult = true;
    }
}
