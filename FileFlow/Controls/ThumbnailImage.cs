using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileFlow.Services;

namespace FileFlow.Controls;

/// <summary>
/// 异步缩略图控件：先显示类型图标顶着，缩略图解码完成后替换。
/// 容器被复用到别的文件时会丢弃过期结果。
/// </summary>
public class ThumbnailImage : Image
{
    public static readonly DependencyProperty SourcePathProperty = DependencyProperty.Register(
        nameof(SourcePath), typeof(string), typeof(ThumbnailImage),
        new PropertyMetadata(null, OnInputChanged));

    public static readonly DependencyProperty RequestSizeProperty = DependencyProperty.Register(
        nameof(RequestSize), typeof(int), typeof(ThumbnailImage),
        new PropertyMetadata(96, OnInputChanged));

    public static readonly DependencyProperty FallbackProperty = DependencyProperty.Register(
        nameof(Fallback), typeof(ImageSource), typeof(ThumbnailImage),
        new PropertyMetadata(null, OnFallbackChanged));

    public static readonly DependencyProperty IsFolderProperty = DependencyProperty.Register(
        nameof(IsFolder), typeof(bool), typeof(ThumbnailImage),
        new PropertyMetadata(false, OnInputChanged));

    public static readonly DependencyProperty ShowThumbnailProperty = DependencyProperty.Register(
        nameof(ShowThumbnail), typeof(bool), typeof(ThumbnailImage),
        new PropertyMetadata(true, OnInputChanged));

    public string? SourcePath
    {
        get => (string?)GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    public int RequestSize
    {
        get => (int)GetValue(RequestSizeProperty);
        set => SetValue(RequestSizeProperty, value);
    }

    public ImageSource? Fallback
    {
        get => (ImageSource?)GetValue(FallbackProperty);
        set => SetValue(FallbackProperty, value);
    }

    public bool IsFolder
    {
        get => (bool)GetValue(IsFolderProperty);
        set => SetValue(IsFolderProperty, value);
    }

    public bool ShowThumbnail
    {
        get => (bool)GetValue(ShowThumbnailProperty);
        set => SetValue(ShowThumbnailProperty, value);
    }

    private int _token;

    public ThumbnailImage()
    {
        Stretch = Stretch.Uniform;
        StretchDirection = StretchDirection.DownOnly;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    private static void OnFallbackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctl = (ThumbnailImage)d;
        if (ctl.Source == null) ctl.Source = (ImageSource?)e.NewValue;
    }

    private static void OnInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ThumbnailImage)d).Reload();

    private async void Reload()
    {
        int token = ++_token;
        Source = Fallback;

        if (!ShowThumbnail) return;

        string? path = SourcePath;
        if (string.IsNullOrEmpty(path)) return;

        ImageSource? img;
        try
        {
            // 网格卡片（≤256）没有缩略图时回退到该尺寸的 Shell 文件图标；预览（384）保持原行为
            img = await ThumbnailService.GetAsync(path, RequestSize, allowIconFallback: RequestSize <= 256);
        }
        catch
        {
            return;
        }

        if (token != _token) return;      // 容器已被复用，丢弃过期结果
        if (img == null) return;          // 没有缩略图，保留类型图标
        Source = img;
    }
}
