using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FileFlow.Views;

/// <summary>设置密码 / 解锁私密空间的输入框。创建模式多一个确认框。</summary>
public partial class VaultDialog : Window
{
    private readonly bool _create;
    private readonly Func<string, bool>? _verify;

    public string Password { get; private set; } = "";

    /// <summary>「仅隐藏」模式（只在文件夹锁里出现）。</summary>
    public bool HideOnly => HideOnlyCheck.IsChecked == true;

    /// <summary>首次创建时选择的保护方式：shallow / deep。</summary>
    public string CryptoMode => ModeDeep.IsChecked == true ? "deep" : "shallow";

    public VaultDialog(bool create, Func<string, bool>? verify = null,
        string? title = null, string? desc = null, string? warn = null, bool showHideOnly = false,
        bool cryptoMode = false)
    {
        InitializeComponent();
        _create = create;
        _verify = verify;

        if (showHideOnly) HideOnlyCheck.Visibility = Visibility.Visible;
        if (cryptoMode) ModePanel.Visibility = Visibility.Visible;

        if (create)
        {
            Title = title ?? "设置私密空间密码";
            TitleText.Text = title ?? "设置私密空间密码";
            DescText.Text = desc ?? "私密空间是一个隐藏文件夹：锁定后本机其他程序无法读取其中的内容。";
            ConfirmPanel.Visibility = Visibility.Visible;
            WarnText.Visibility = Visibility.Visible;
            if (warn != null) WarnText.Text = warn;
        }
        else
        {
            Title = title ?? "解锁私密空间";
            TitleText.Text = title ?? "解锁私密空间";
            DescText.Text = desc ?? "输入密码后可浏览、修改私密空间中的文件。";
            if (warn != null)
            {
                WarnText.Text = warn;
                WarnText.Visibility = Visibility.Visible;
            }
        }

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null) return;
            try { DragMove(); } catch { }
        };

        KeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; Close(); } };
        Loaded += (_, _) => Pwd.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string pwd = Pwd.Password;
        ErrorText.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(pwd))
        {
            Fail("请输入密码");
            return;
        }

        if (_create)
        {
            if (pwd.Length < 4)
            {
                Fail("密码至少 4 位");
                return;
            }
            if (pwd != Pwd2.Password)
            {
                Fail("两次输入的密码不一致");
                Pwd2.Clear();
                Pwd2.Focus();
                return;
            }
        }
        else if (_verify != null && !_verify(pwd))
        {
            Fail("密码不正确");
            Pwd.Clear();
            Pwd.Focus();
            return;
        }

        Password = pwd;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Ok_Click(sender, e);
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var cur = start;
        while (cur != null)
        {
            if (cur is T t) return t;
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
        }
        return null;
    }
}
