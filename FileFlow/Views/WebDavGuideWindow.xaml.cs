using System.IO;
using System.Windows;
using System.Windows.Input;

namespace FileFlow.Views;

/// <summary>
/// AList / WebDAV 接入向导：分步骤指导 + 根据当前填写内容生成 WebDAV 配置模板。
/// 模板可复制或另存为 .txt。
/// </summary>
public partial class WebDavGuideWindow : Window
{
    /// <param name="path">设置页当前填写的地址（可空）</param>
    /// <param name="user">当前填写的账号（可空）</param>
    public WebDavGuideWindow(string path, string user)
    {
        InitializeComponent();
        GuideText.Text = Build(path, user);

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindButton(d)) return;
            try { DragMove(); } catch { }
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static void Show(Window owner, string path, string user)
    {
        new WebDavGuideWindow(path, user) { Owner = owner }.ShowDialog();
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

    // ============================================================ 模板生成

    private static string Build(string path, string user)
    {
        // 用户已经填了 WebDAV 地址就带进模板，否则用 AList 默认值
        bool hasPath = path.TrimStart().StartsWith("http", StringComparison.OrdinalIgnoreCase);
        string davUrl = hasPath ? path.Trim() : "http://127.0.0.1:5244/dav/baidu";
        string account = string.IsNullOrWhiteSpace(user) ? "admin" : user.Trim();

        return $"""
            ==================== 前置：两种接入方式 ====================

            【方式一 · 内置 AList（推荐，免手动配置）】
            千奈 → 设置 → 网盘 / 云盘 → 内置 AList：
            点「自动安装 / 更新」→「启动」→「打开管理页」完成授权即可，
            侧栏会自动出现「内置 AList」条目，管理密码自动生成并同步。

            【方式二 · 自行运行 AList】见下面步骤。

            ==================== 第一步：获取并启动 AList ====================

            1. GitHub 搜索 alist（下载 Releases 里的 alist-windows-amd64.zip）
            2. 解压到任意目录，在该目录打开命令行，执行：
                   alist admin set 你的管理员密码
               （设置登录密码，记下来）
            3. 启动服务：
                   alist server
               默认监听 http://127.0.0.1:5244（窗口保持打开）

            ==================== 第二步：授权你的网盘 ====================

            1. 浏览器打开 http://127.0.0.1:5244/@manage
            2. 账号 admin，密码 = 第一步设置的密码
            3. 左侧「存储」→「添加存储」→ 驱动选「百度网盘」
            4. 保存后按页面提示扫码 / 登录授权
            5. 记下你填写的「挂载路径」，例如 /baidu
               （阿里云盘、夸克、123 盘等同样方式添加，一个存储一个挂载路径）

            ==================== 第三步：千奈接入 ====================

            设置 → 网盘 / 云盘，按下面填写：

              名称 : 我的百度网盘（随意）
              地址 : {davUrl}
              账号 : {account}
              密码 : 第一步设置的 AList 管理员密码

            填完点「测试连接」→ 显示连接正常后点「添加」，
            侧栏就会出现云朵图标，点进去就能浏览和传输网盘文件。

            ==================== 我的配置模板 ====================

              [千奈 WebDAV 配置]
              地址 = {davUrl}
              账号 = {account}
              密码 = （填写你的 AList 管理员密码，不会明文保存在本模板）
              挂载路径参考 = /baidu（百度网盘） /aliyun（阿里云盘） /quark（夸克）

            ==================== 常见问题 ====================

            Q: 测试连接失败？
               A: 确认 alist server 窗口开着；端口改过的话地址要跟着改。
            Q: 能浏览但下载很慢？
               A: 百度网盘非会员限速，与千奈无关；会员或使用 AList 代理可改善。
            Q: 授权时扫码失败？
               A: 百度账号需在手机 App 里确认；重新打开存储设置里的授权链接再试。
            """;
    }

    // ============================================================ 按钮

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(GuideText.Text);
            MessageBox.Show("已复制到剪贴板", "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存 AList 配置模板",
            Filter = "文本文件 (*.txt)|*.txt",
            FileName = "AList配置模板.txt",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllText(dlg.FileName, GuideText.Text, new System.Text.UTF8Encoding(true));
            MessageBox.Show("已保存到：\n" + dlg.FileName, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存失败：" + ex.Message, "千奈资源管理喵",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
