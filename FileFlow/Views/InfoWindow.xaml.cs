using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileFlow.Views;

/// <summary>通用信息面板：多选属性汇总等场景。</summary>
public partial class InfoWindow : Window
{
    public InfoWindow()
    {
        InitializeComponent();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null) return;
            try { DragMove(); } catch { }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.Enter) Close();
        };
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var cur = start;
        while (cur != null)
        {
            if (cur is T t) return t;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public static void Show(Window owner, string title, string subtitle,
        IEnumerable<(string Label, string Value)> rows)
    {
        var w = new InfoWindow { Owner = owner };
        w.TitleText.Text = title;
        w.SubText.Text = subtitle;

        foreach (var (label, value) in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lab = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                Foreground = (Brush)w.FindResource("TextFaintBrush"),
                VerticalAlignment = VerticalAlignment.Top,
            };
            var val = new TextBlock
            {
                Text = value,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)w.FindResource("TextBrush"),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(val, 1);

            grid.Children.Add(lab);
            grid.Children.Add(val);
            w.RowsHost.Children.Add(grid);
        }

        w.ShowDialog();
    }
}
