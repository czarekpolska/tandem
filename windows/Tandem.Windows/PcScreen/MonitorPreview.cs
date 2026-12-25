using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace Tandem.PcScreen;

/// <summary>Zmniejszone zdjęcie monitora do wyboru na iPhonie („który monitor pokazać”).</summary>
internal static class MonitorPreview
{
    private const int MaxSide = 960;

    /// <summary>JPEG albo null, gdy ekranu nie da się teraz sfotografować (blokada, pytanie administratora).</summary>
    public static byte[]? Take(MonitorInfo monitor)
    {
        DesktopCapture.SetThreadDpiAwarenessContext(-4); // prawdziwe piksele, jak w DesktopCapture
        try
        {
            using var full = new Bitmap(monitor.Width, monitor.Height, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(full))
                g.CopyFromScreen(monitor.Left, monitor.Top, 0, 0, full.Size, CopyPixelOperation.SourceCopy);
            double scale = Math.Min(1, MaxSide / (double)Math.Max(monitor.Width, monitor.Height));
            using var small = new Bitmap(Math.Max(1, (int)(monitor.Width * scale)), Math.Max(1, (int)(monitor.Height * scale)), PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(full, new Rectangle(0, 0, small.Width, small.Height));
            }
            using var stream = new MemoryStream();
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(Encoder.Quality, 78L);
            small.Save(stream, ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid), quality);
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or System.Runtime.InteropServices.ExternalException) { return null; }
    }
}
