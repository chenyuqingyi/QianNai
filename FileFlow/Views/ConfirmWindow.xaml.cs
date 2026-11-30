using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace FileFlow.Views;

public partial class ConfirmWindow : Window
{
    /// <summary>AskChoice 的结果：Ok=主按钮，Middle=附加按钮，None=取消。</summary>
    public enum ConfirmChoice { None, Ok, Middle, Extra }

    private ConfirmChoice _choice = ConfirmChoice.None;

    public ConfirmWindow()
    {
        InitializeComponent();
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInsideButton(d)) return;
            try { DragMove(); } catch { }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _choice = ConfirmChoice.None; DialogResult = false; }
            else if (e.Key == Key.Enter) { _choice = ConfirmChoice.Ok; DialogResult = true; }
        };
    }

    private static bool IsInsideButton(DependencyObject d)
    {
        var cur = d;
        while (cur != null)
        {
            if (cur is System.Windows.Controls.Button) return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) { _choice = ConfirmChoice.None; DialogResult = false; }
    private void Ok_Click(object sender, RoutedEventArgs e) { _choice = ConfirmChoice.Ok; DialogResult = true; }
    private void Middle_Click(object sender, RoutedEventArgs e) { _choice = ConfirmChoice.Middle; DialogResult = true; }
    private void Extra_Click(object sender, RoutedEventArgs e) { _choice = ConfirmChoice.Extra; DialogResult = true; }

    public static bool Ask(Window owner, string title, string message, string detail = "",
        string okLabel = "确定", bool danger = false)
    {
        var w = new ConfirmWindow { Owner = owner };
        w.TitleText.Text = title;
        w.MessageText.Text = message;
        if (string.IsNullOrWhiteSpace(detail))
        {
            w.DetailHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            w.DetailText.Text = detail;
        }

        w.OkBtn.Content = okLabel;
        w.CancelBtn.Content = danger ? "取消" : "关闭";

        if (danger)
        {
            w.OkBtn.Background = (Brush)w.FindResource("DangerBrush");
        }

        w.OkBtn.Focus();
        return w.ShowDialog() == true;
    }

    /// <summary>三按钮选择框：okLabel 为主按钮（回车），middleLabel 为附加按钮，取消返回 None。</summary>
    public static ConfirmChoice AskChoice(Window owner, string title, string message,
        string detail, string okLabel, string middleLabel, bool danger = false)
    {
        var w = new ConfirmWindow { Owner = owner, Title = title };
        w.TitleText.Text = title;
        w.MessageText.Text = message;
        if (string.IsNullOrWhiteSpace(detail))
            w.DetailHost.Visibility = Visibility.Collapsed;
        else
            w.DetailText.Text = detail;

        w.OkBtn.Content = okLabel;
        w.MiddleBtn.Content = middleLabel;
        w.MiddleBtn.Visibility = Visibility.Visible;
        w.CancelBtn.Content = "取消";

        if (danger)
        {
            w.OkBtn.Background = (Brush)w.FindResource("DangerBrush");
        }

        w.OkBtn.Focus();
        if (w.ShowDialog() == true) return w._choice;
        return ConfirmChoice.None;
    }

    /// <summary>三选一（如文件冲突：替换 / 跳过 / 保留两者），取消返回 None。</summary>
    public static ConfirmChoice AskThree(Window owner, string title, string message, string detail,
        string okLabel, string middleLabel, string extraLabel)
    {
        var w = new ConfirmWindow { Owner = owner, Title = title };
        w.TitleText.Text = title;
        w.MessageText.Text = message;
        if (string.IsNullOrWhiteSpace(detail))
            w.DetailHost.Visibility = Visibility.Collapsed;
        else
            w.DetailText.Text = detail;

        w.OkBtn.Content = okLabel;
        w.MiddleBtn.Content = middleLabel;
        w.MiddleBtn.Visibility = Visibility.Visible;
        w.ExtraBtn.Content = extraLabel;
        w.ExtraBtn.Visibility = Visibility.Visible;
        w.CancelBtn.Content = "取消";

        w.OkBtn.Focus();
        if (w.ShowDialog() == true) return w._choice;
        return ConfirmChoice.None;
    }
}
