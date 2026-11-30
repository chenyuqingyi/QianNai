using System.IO;
using System.Windows;
using FileFlow.Services;

namespace FileFlow.Views;

/// <summary>编辑单个文件的常用元数据（标题 / 标签 / 评级）。</summary>
public partial class MetaEditWindow : Window
{
    private readonly string _path;

    public MetaEditWindow(string path, string title, string tags, int stars)
    {
        InitializeComponent();
        _path = path;
        FileNameText.Text = Path.GetFileName(path);
        MetaTitle.Text = title;
        MetaTags.Text = tags;
        MetaRating.SelectedIndex = Math.Clamp(stars, 0, 5);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveBtn.IsEnabled = false;
        ErrText.Visibility = Visibility.Collapsed;

        string? err = await ShellProps.SaveMetaAsync(
            _path, MetaTitle.Text.Trim(), MetaTags.Text.Trim(), MetaRating.SelectedIndex);

        if (err != null)
        {
            ErrText.Text = "保存失败：" + err;
            ErrText.Visibility = Visibility.Visible;
            SaveBtn.IsEnabled = true;
            return;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
