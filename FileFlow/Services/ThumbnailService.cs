using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileFlow.Services;

/// <summary>
/// 缩略图服务：调用 Windows 的 IShellItemImageFactory 取真实缩略图
/// （图片、视频封面、PDF、Office 文档都由系统解码），后台线程 + 内存缓存。
/// </summary>
internal static class ThumbnailService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
        public SIZE(int c) { cx = c; cy = c; }
    }

    [Flags]
    private enum SIIGBF : uint
    {
        RESIZETOFIT = 0x00,
        BIGGERSIZEOK = 0x01,
        MEMORYONLY = 0x02,
        ICONONLY = 0x04,
        THUMBNAILONLY = 0x08,
        CACHEONLY = 0x10,
        CROPTOSQUARE = 0x20,
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    private const uint COINIT_MULTITHREADED = 0x0;

    // ---------------- 缓存 ----------------
    private const int CacheLimit = 700;
    private const int PreviewLimit = 40;

    // 除了条数，再按显存/内存占用设上限：256px 图标视图下 700 张约 180MB，必须按字节淘汰
    private const long GridBudget = 48L * 1024 * 1024;
    private const long PreviewBudget = 24L * 1024 * 1024;

    private static readonly ConcurrentDictionary<(string path, int size, bool icon), ImageSource> GridCache = new();
    private static readonly ConcurrentQueue<(string path, int size, bool icon)> GridOrder = new();
    private static readonly ConcurrentDictionary<(string path, int size, bool icon), ImageSource> PreviewCache = new();
    private static readonly ConcurrentQueue<(string path, int size, bool icon)> PreviewOrder = new();

    private static readonly object GridLock = new();
    private static readonly object PreviewLock = new();
    private static long _gridBytes;
    private static long _previewBytes;

    private static readonly ConcurrentDictionary<(string path, int size, bool icon), List<Action<ImageSource?>>> Waiting = new();

    // 后进先出：快速滚动时优先解码当前可见区域，避免旧请求排队拖慢画面
    private static readonly ConcurrentStack<((string path, int size, bool icon) key, string path, int size, bool icon)> Queue = new();
    private static readonly SemaphoreSlim QueueSignal = new(0);

    private static bool _started;
    private static readonly object StartLock = new();

    private static void EnsureStarted()
    {
        if (_started) return;
        lock (StartLock)
        {
            if (_started) return;
            _started = true;
            for (int i = 0; i < 3; i++)
            {
                var t = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "FileFlow-Thumb-" + i,
                    Priority = ThreadPriority.BelowNormal,
                };
                t.SetApartmentState(ApartmentState.MTA);
                t.Start();
            }
        }
    }

    private static void WorkerLoop()
    {
        try { CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED); } catch { }

        while (true)
        {
            try { QueueSignal.Wait(); } catch { return; }
            if (!Queue.TryPop(out var req)) continue;

            ImageSource? img = null;
            try { img = Extract(req.path, req.size, req.icon); }
            catch { img = null; }

            bool preview = req.size > 160;
            if (img != null) Store(req.key, img, preview);

            if (Waiting.TryRemove(req.key, out var callbacks))
            {
                List<Action<ImageSource?>> list;
                lock (callbacks) list = new List<Action<ImageSource?>>(callbacks);
                foreach (var cb in list)
                {
                    try { cb(img); } catch { }
                }
            }
        }
    }

    private static long EstimateBytes(ImageSource img)
        => img is BitmapSource bmp
            ? Math.Max(1, (long)bmp.PixelWidth * bmp.PixelHeight * 4)
            : 256 * 1024;

    private static void Store((string path, int size, bool icon) key, ImageSource img, bool preview)
    {
        long bytes = EstimateBytes(img);

        if (preview)
        {
            lock (PreviewLock)
            {
                if (PreviewCache.TryGetValue(key, out var prev)) _previewBytes -= EstimateBytes(prev);
                PreviewCache[key] = img;
                PreviewOrder.Enqueue(key);
                _previewBytes += bytes;

                while ((PreviewCache.Count > PreviewLimit || _previewBytes > PreviewBudget)
                       && PreviewOrder.TryDequeue(out var old))
                {
                    if (PreviewCache.TryRemove(old, out var removed))
                        _previewBytes -= EstimateBytes(removed);
                }
            }
        }
        else
        {
            lock (GridLock)
            {
                if (GridCache.TryGetValue(key, out var prev)) _gridBytes -= EstimateBytes(prev);
                GridCache[key] = img;
                GridOrder.Enqueue(key);
                _gridBytes += bytes;

                while ((GridCache.Count > CacheLimit || _gridBytes > GridBudget)
                       && GridOrder.TryDequeue(out var old))
                {
                    if (GridCache.TryRemove(old, out var removed))
                        _gridBytes -= EstimateBytes(removed);
                }
            }
        }
    }

    /// <summary>
    /// 异步取缩略图。没有缩略图（如 .exe/.txt）时返回 null，调用方回退到类型图标；
    /// allowIconFallback=true 时让 Shell 直接返回指定尺寸的文件类型图标（大图标视图用）。
    /// </summary>
    public static Task<ImageSource?> GetAsync(string path, int size, bool allowIconFallback = false)
    {
        var key = (path, size, allowIconFallback);
        bool preview = size > 160;

        var cache = preview ? PreviewCache : GridCache;
        if (cache.TryGetValue(key, out var hit)) return Task.FromResult<ImageSource?>(hit);

        EnsureStarted();

        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = Waiting.GetOrAdd(key, _ => new List<Action<ImageSource?>>());

        lock (list)
        {
            list.Add(src => tcs.TrySetResult(src));
            // 只在第一次排队，避免同一张图重复解码
            if (list.Count == 1)
            {
                Queue.Push((key, path, size, allowIconFallback));
                QueueSignal.Release();
            }
        }

        return tcs.Task;
    }

    public static void Clear()
    {
        lock (GridLock)
        {
            GridCache.Clear();
            while (GridOrder.TryDequeue(out _)) { }
            _gridBytes = 0;
        }
        lock (PreviewLock)
        {
            PreviewCache.Clear();
            while (PreviewOrder.TryDequeue(out _)) { }
            _previewBytes = 0;
        }
    }

    private static ImageSource? Extract(string path, int size, bool allowIconFallback)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (factory == null) return null;

            // 先只要真实缩略图（图片/视频/PDF/Office）
            int hr = factory.GetImage(new SIZE(size), SIIGBF.BIGGERSIZEOK | SIIGBF.THUMBNAILONLY, out hbmp);
            if (hr != 0 && hbmp != IntPtr.Zero)
            {
                DeleteObject(hbmp);
                hbmp = IntPtr.Zero;
            }

            // 大图标视图：没有缩略图时让 Shell 返回该尺寸的文件类型图标
            if ((hr != 0 || hbmp == IntPtr.Zero) && allowIconFallback)
                hr = factory.GetImage(new SIZE(size), SIIGBF.BIGGERSIZEOK, out hbmp);

            if (hr != 0 || hbmp == IntPtr.Zero) return null;

            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            if (factory != null) { try { Marshal.ReleaseComObject(factory); } catch { } }
        }
    }
}
