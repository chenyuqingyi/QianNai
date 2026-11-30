using System.IO;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace FileFlow.Services;

/// <summary>
/// PDF 预览：使用 Windows 自带的 PDF 渲染引擎（Windows.Data.Pdf），
/// 不引入任何第三方库，逐页渲染成位图。
/// </summary>
internal sealed class PdfSession : IDisposable
{
    private readonly PdfDocument _doc;

    public uint PageCount { get; }

    private PdfSession(PdfDocument doc)
    {
        _doc = doc;
        PageCount = doc.PageCount;
    }

    /// <summary>从文件打开。失败返回 null 与错误说明。</summary>
    public static async Task<(PdfSession? session, string? error)> OpenAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (null, "文件不存在");
            if (info.Length > 200L * 1024 * 1024) return (null, "PDF 超过 200MB，暂不预览");
            if (info.Length == 0) return (null, "文件为空");

            byte[] bytes = await Task.Run(() => File.ReadAllBytes(path));

            var ras = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            ras.Seek(0);

            var doc = await PdfDocument.LoadFromStreamAsync(ras);
            if (doc == null || doc.PageCount == 0)
            {
                ras.Dispose();
                return (null, "无法解析这个 PDF");
            }
            return (new PdfSession(doc), null);
        }
        catch (Exception ex)
        {
            return (null, "PDF 打开失败：" + ex.Message);
        }
    }

    /// <summary>渲染指定页到指定宽度。</summary>
    public async Task<BitmapSource?> RenderAsync(int pageIndex, int targetWidth)
    {
        if (pageIndex < 0 || pageIndex >= PageCount) return null;

        using var page = _doc.GetPage((uint)pageIndex);
        double ratio = page.Size.Height / Math.Max(1.0, page.Size.Width);
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Clamp(targetWidth, 80, 2400),
            DestinationHeight = (uint)Math.Clamp(ratio * targetWidth, 80, 4000),
        };

        using var ras = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(ras, options);

        uint size = (uint)ras.Size;
        if (size == 0) return null;

        var reader = new DataReader(ras.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        reader.Dispose();

        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public void Dispose()
    {
        try
        {
            // WinRT 的 PdfDocument 只暴露 IClosable，未投影成 IDisposable，用反射释放底层句柄
            var closable = _doc.GetType().GetInterface("Windows.Foundation.IClosable");
            closable?.GetMethod("Close")?.Invoke(_doc, null);
        }
        catch { }
    }
}
