using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Miniaturki plików od Windowsa (te same co w Eksploratorze – zdjęcia, HEIC, filmy, PDF; dla innych plików ikona).
/// Liczone w jednym tle-wątku STA (tego wymaga powłoka), wynik zamrożony – można go pokazać w dowolnym oknie.
/// </summary>
public static class ShellThumbnails
{
    private static readonly BlockingCollection<(string Path, int Size, TaskCompletionSource<ImageSource?> Done)> Queue = new();
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    static ShellThumbnails()
    {
        var thread = new Thread(() =>
        {
            foreach (var (path, size, done) in Queue.GetConsumingEnumerable())
            {
                try { done.SetResult(Load(path, size)); }
                catch { done.SetResult(null); }
            }
        }) { IsBackground = true, Name = "Tandem thumbnails" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Miniaturka (null, gdy pliku już nie ma). Wynik jest pamiętany dla ścieżki i daty zmiany pliku.</summary>
    public static Task<ImageSource?> GetAsync(string path, int size = 96)
    {
        if (!File.Exists(path)) return Task.FromResult<ImageSource?>(null);
        var key = $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{size}";
        return Cache.GetOrAdd(key, _ =>
        {
            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Queue.Add((path, size, tcs));
            return tcs.Task;
        });
    }

    /// <summary>Miniaturka jako JPEG (dla iPhone'a – zakładka Aktywność). Null, gdy pliku nie ma.</summary>
    public static async Task<byte[]?> GetJpegAsync(string path, int size)
    {
        if (await GetAsync(path, size) is not BitmapSource source) return null;
        // WPF rysuje tylko na wątku STA – kodowanie na wątku okna (miniaturka jest mała).
        return await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => EncodeJpeg(source));
    }

    private static byte[] EncodeJpeg(BitmapSource source)
    {
        // Przezroczystość (ikony) na białym tle – JPEG jej nie ma.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, source.PixelWidth, source.PixelHeight));
            dc.DrawImage(source, new System.Windows.Rect(0, 0, source.PixelWidth, source.PixelHeight));
        }
        var target = new RenderTargetBitmap(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static ImageSource? Load(string path, int size)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) != 0 || factory is null) return null;
        try
        {
            // Najpierw prawdziwa miniaturka, a gdy jej nie ma (np. .zip) – ikona pliku.
            if (factory.GetImage(new SIZE(size, size), SIIGBF.ThumbnailOnly | SIIGBF.BiggerSizeOk, out var hbitmap) != 0
                && factory.GetImage(new SIZE(size, size), SIIGBF.IconOnly | SIIGBF.BiggerSizeOk, out hbitmap) != 0)
                return null;
            try { return ToBitmapSource(hbitmap); }
            finally { DeleteObject(hbitmap); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    /// <summary>HBITMAP (32 bpp, przezroczystość wstępnie przemnożona) → BitmapSource bez utraty kanału alfa.</summary>
    private static BitmapSource? ToBitmapSource(IntPtr hbitmap)
    {
        if (GetObject(hbitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0) return null;
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight), stride = w * 4;
        var pixels = new byte[stride * h];
        var info = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, // ujemna = od góry
            biPlanes = 1, biBitCount = 32,
        };
        var hdc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(hdc, hbitmap, 0, (uint)h, pixels, ref info, 0) == 0) return null;
        }
        finally { ReleaseDC(IntPtr.Zero, hdc); }

        // Niektóre miniaturki (JPG) nie mają alfy – same zera oznaczałyby niewidzialny obraz.
        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { anyAlpha = true; break; }
        var format = PixelFormats.Pbgra32;
        if (!anyAlpha) format = PixelFormats.Bgr32;

        var bmp = BitmapSource.Create(w, h, 96, 96, format, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    // ---------------------------------------------------------------- Win32

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE(int cx, int cy) { public int cx = cx; public int cy = cy; }

    [Flags]
    private enum SIIGBF { ResizeToFit = 0, BiggerSizeOk = 1, MemoryOnly = 2, IconOnly = 4, ThumbnailOnly = 8, InCacheOnly = 16 }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
}
