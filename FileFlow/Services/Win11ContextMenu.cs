using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FileFlow.Services;

/// <summary>顶部一排图标按钮（Win11 一级菜单的「剪切/复制/重命名/删除」那排）。</summary>
public sealed class Win11IconButton
{
    public string IconKey = "";
    public string Label = "";
    public Action? Action;
    public bool Enabled = true;
    public bool Danger = false;
    public string? IconBrushKey;
}

/// <summary>竖排菜单项。Separator=true 表示一条分隔线。</summary>
public sealed class Win11MenuItem
{
    public bool Separator = false;
    public string? IconKey;
    public string Label = "";
    public Action? Action;
    public bool Enabled = true;
    public bool Danger = false;
    public string? Gesture;
    public string? IconBrushKey;

    public static Win11MenuItem Sep() => new() { Separator = true };
}

/// <summary>
/// 自绘的 Win11 风格一级右键菜单：圆角 + 阴影 + 顶部图标按钮行 + 竖排项 + 「显示更多选项」。
/// 「显示更多选项」走回调，由调用方延迟弹 Windows 原生传统菜单（含第三方扩展）。
/// 注意：Win11 的现代一级菜单没有公开 API 可在第三方进程弹出，本类只是「模拟」其观感。
/// </summary>
public static class Win11ContextMenu
{
    private static Popup? _current;
    private static Window? _owner;

    public static void Show(Window owner,
        IReadOnlyList<Win11IconButton>? icons,
        IReadOnlyList<Win11MenuItem>? items,
        Action? moreOptions = null)
    {
        CloseCurrent();
        _owner = owner;

        // 鼠标屏幕坐标（物理像素）→ DIP（每监视器 DPI 感知下两者不同）
        GetCursorPos(out var pt);
        var src = PresentationSource.FromVisual(owner);
        var dpi = src?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var dip = dpi.Transform(new Point(pt.X, pt.Y));

        var panel = BuildPanel(owner, icons, items, moreOptions);

        var popup = new Popup
        {
            Placement = PlacementMode.AbsolutePoint,
            HorizontalOffset = dip.X,
            VerticalOffset = dip.Y,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = panel,
        };

        _current = popup;

        popup.Opened += (_, _) => FlipToFit(popup, dip);

        panel.LostMouseCapture += (_, _) => CloseCurrent();

        panel.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { CloseCurrent(); e.Handled = true; }
        };

        popup.IsOpen = true;
    }

    public static void CloseCurrent()
    {
        var popup = _current;
        _current = null;
        if (popup == null) return;

        popup.IsOpen = false;
        popup.Child = null;

        try { _owner?.Activate(); } catch { /* 窗口可能已关闭 */ }
        _owner = null;
    }

    // ============================================================ 构建

    private static Border BuildPanel(Window owner,
        IReadOnlyList<Win11IconButton>? icons,
        IReadOnlyList<Win11MenuItem>? items,
        Action? moreOptions)
    {
        var shell = new Border
        {
            Background = owner.FindResource("Surface2Brush") as Brush,
            BorderBrush = owner.FindResource("LineBrush") as Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MinWidth = 232,
            Padding = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        shell.Effect = new DropShadowEffect
        {
            BlurRadius = 22,
            ShadowDepth = 5,
            Opacity = 0.4,
            Color = Colors.Black,
        };

        var stack = new StackPanel();

        if (icons != null && icons.Count > 0)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 2),
            };
            foreach (var ic in icons) row.Children.Add(MakeIconButton(owner, ic));
            stack.Children.Add(row);
            stack.Children.Add(SeparatorLine(owner, 3));
        }

        if (items != null)
        {
            foreach (var it in items)
            {
                if (it.Separator) stack.Children.Add(SeparatorLine(owner, 4));
                else stack.Children.Add(MakeItem(owner, it));
            }
        }

        if (moreOptions != null)
        {
            stack.Children.Add(SeparatorLine(owner, 5));
            stack.Children.Add(MakeMoreOptions(owner, moreOptions));
        }

        shell.Child = stack;

        // 外层 Border 提供阴影渲染空间，并承载焦点/鼠标捕获
        var outer = new Border
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(16),
            Focusable = true,
            Child = shell,
        };
        return outer;
    }

    private static Button MakeIconButton(Window owner, Win11IconButton spec)
    {
        var b = new Button
        {
            Width = 64,
            Height = 58,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            IsEnabled = spec.Enabled,
            Template = HoverTemplate(new CornerRadius(4)),
        };

        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(Icon(owner, spec.IconKey, 20, spec.Danger ? "DangerBrush" : spec.IconBrushKey));
        sp.Children.Add(new TextBlock
        {
            Text = spec.Label,
            FontSize = 11,
            Foreground = spec.Danger
                ? (Brush)owner.FindResource("DangerBrush")
                : (Brush)owner.FindResource("TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        b.Content = sp;

        b.Click += (_, _) => { CloseCurrent(); spec.Action?.Invoke(); };
        return b;
    }

    private static Button MakeItem(Window owner, Win11MenuItem it)
    {
        var ink = it.Danger ? (Brush)owner.FindResource("DangerBrush") : (Brush)owner.FindResource("TextBrush");

        var b = new Button
        {
            Height = 34,
            MinWidth = 220,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            IsEnabled = it.Enabled,
            Template = HoverTemplate(new CornerRadius(5)),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0, 10, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (it.IconKey != null)
        {
            var icon = Icon(owner, it.IconKey, 16, it.Danger ? "DangerBrush" : it.IconBrushKey);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }

        var txt = new TextBlock
        {
            Text = it.Label,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ink,
        };
        Grid.SetColumn(txt, 1);
        grid.Children.Add(txt);

        if (!string.IsNullOrEmpty(it.Gesture))
        {
            var g = new TextBlock
            {
                Text = it.Gesture,
                FontSize = 11,
                Foreground = (Brush)owner.FindResource("TextFaintBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0),
            };
            Grid.SetColumn(g, 2);
            grid.Children.Add(g);
        }

        b.Content = grid;
        b.Click += (_, _) => { CloseCurrent(); it.Action?.Invoke(); };
        return b;
    }

    private static Button MakeMoreOptions(Window owner, Action action)
    {
        var b = new Button
        {
            Height = 36,
            MinWidth = 220,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Template = HoverTemplate(new CornerRadius(5)),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0, 10, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var chevron = Icon(owner, "Ico.Chevron", 15, null);
        // 绕中心旋转（默认绕左上角会把图形甩出布局框，导致箭头错位）
        chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        chevron.RenderTransform = new RotateTransform(90);   // 向右箭头 → 向下，表示「展开」
        Grid.SetColumn(chevron, 0);
        grid.Children.Add(chevron);

        var txt = new TextBlock
        {
            Text = "显示更多选项",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)owner.FindResource("TextBrush"),
        };
        Grid.SetColumn(txt, 1);
        grid.Children.Add(txt);

        b.Content = grid;

        // 必须先等自绘菜单完全关闭，再进 Win32 菜单的消息循环，否则两个模态循环嵌套会卡死
        b.Click += (_, _) =>
        {
            CloseCurrent();
            owner.Dispatcher.BeginInvoke(action, DispatcherPriority.ContextIdle);
        };
        return b;
    }

    private static Path Icon(Window owner, string key, double size, string? brushKey)
    {
        return new Path
        {
            Data = (Geometry)owner.FindResource(key),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stroke = brushKey != null
                ? (Brush)owner.FindResource(brushKey)
                : (Brush)owner.FindResource("TextDimBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Border SeparatorLine(Window owner, double marginTop)
    {
        return new Border
        {
            Height = 1,
            Background = (Brush)owner.FindResource("LineSoftBrush"),
            Margin = new Thickness(7, marginTop, 7, marginTop),
        };
    }

    private static ControlTemplate HoverTemplate(CornerRadius radius)
    {
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, radius);
        bd.SetBinding(Border.BackgroundProperty, TemplatedBinding(Control.BackgroundProperty));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty,
            TemplatedBinding(Control.HorizontalContentAlignmentProperty));
        cp.SetBinding(ContentPresenter.VerticalAlignmentProperty,
            TemplatedBinding(Control.VerticalContentAlignmentProperty));
        bd.AppendChild(cp);

        var ct = new ControlTemplate(typeof(Button)) { VisualTree = bd };

        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverBrush"), "bd"));
        ct.Triggers.Add(over);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("ActiveBrush"), "bd"));
        ct.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        ct.Triggers.Add(disabled);

        return ct;
    }

    private static Binding TemplatedBinding(DependencyProperty property)
    {
        return new Binding
        {
            Path = new PropertyPath(property),
            RelativeSource = RelativeSource.TemplatedParent,
        };
    }

    // ============================================================ 定位

    /// <summary>菜单超出屏幕底部/右侧时，翻转到内侧，保证完整可见。</summary>
    private static void FlipToFit(Popup popup, Point dip)
    {
        if (popup.Child is not FrameworkElement fe) return;

        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        double w = fe.ActualWidth;
        double h = fe.ActualHeight;

        if (dip.Y + h + 8 > screen.Bottom)
            popup.VerticalOffset = Math.Max(screen.Top + 8, screen.Bottom - h - 8);

        if (dip.X + w + 8 > screen.Right)
            popup.HorizontalOffset = Math.Max(screen.Left + 8, screen.Right - w - 8);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
