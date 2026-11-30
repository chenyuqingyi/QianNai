using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace FileFlow.Views;

/// <summary>
/// 软件内嵌网页窗口（WebView2）：用于 AList 管理页等场景，
/// 不依赖系统浏览器；运行时缺失时自动回退到浏览器打开。
/// </summary>
public partial class WebWindow : Window
{
    private readonly string _url;

    public WebWindow(string url, string title)
    {
        InitializeComponent();
        _url = url;
        Title = title;
        TitleText.Text = title;

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static void Show(Window owner, string url, string title)
    {
        new WebWindow(url, title) { Owner = owner }.ShowDialog();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string userDataFolder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FileFlow", "WebView2");

            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(
                userDataFolder: userDataFolder);
            await Web.EnsureCoreWebView2Async(env);

            Web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Web.CoreWebView2.DocumentTitleChanged += (_, _) =>
            {
                string t = Web.CoreWebView2.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(t))
                {
                    TitleText.Text = t;
                    Title = t;
                }
            };
            Web.CoreWebView2.NavigationCompleted += (_, _) =>
                StatusText.Visibility = Visibility.Collapsed;

            Web.Source = new Uri(_url);
        }
        catch
        {
            // WebView2 运行时缺失（Win10 早期版本）→ 回退到系统浏览器
            StatusText.Text = "WebView2 运行时不可用，正在用浏览器打开…";
            StatusText.Foreground = (Brush)FindResource("TextBrush");
            try
            {
                Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true });
            }
            catch { }
            Close();
        }
    }

    private void TitleBar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindButton(d)) return;
        try { DragMove(); } catch { }
    }

    private static bool FindButton(DependencyObject d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Button) return true;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void BrowserOpen_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开浏览器失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
