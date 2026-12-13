using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Zamienia zdjęcia HEIC/HEIF z iPhone'a na JPG przez WIC (kodek "Rozszerzenia obrazów HEIF" z Microsoft Store).
/// Gdy kodeka brak albo coś pójdzie nie tak – zostawia oryginał.
/// </summary>
public static class HeicConverter
{
    public static bool IsHeic(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif";

    /// <summary>Zwraca ścieżkę JPG (oryginał usunięty) albo null, gdy konwersja się nie udała.</summary>
    public static Task<string?> ConvertAsync(string path)
    {
        var tcs = new TaskCompletionSource<string?>();
        // Klasy WPF Imaging najlepiej działają na wątku STA.
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(Convert(path)); }
            catch { tcs.SetResult(null); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static string? Convert(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path) + ".jpg";
        var (target, part) = FileNames.ReserveUnique(folder, name);
        var partPath = target + FileNames.PartSuffix;
        try
        {
            BitmapSource image;
            ushort orientation = 1;
            using (var input = File.OpenRead(path))
            {
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                try
                {
                    if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("System.Photo.Orientation") is ushort o)
                        orientation = o;
                }
                catch { /* brak metadanych – bez obrotu */ }
                image = ApplyOrientation(frame, orientation);
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (part) encoder.Save(part);
            File.Move(partPath, target);

            var created = File.GetCreationTime(path);
            var modified = File.GetLastWriteTime(path);
            File.SetCreationTime(target, created);
            File.SetLastWriteTime(target, modified);
            File.Delete(path);
            return target;
        }
        catch
        {
            try { part.Dispose(); File.Delete(partPath); } catch { }
            return null;
        }
    }

    /// <summary>EXIF Orientation: 3 = 180°, 6 = 90° w prawo, 8 = 90° w lewo (lustrzane odbicia pomijamy).</summary>
    private static BitmapSource ApplyOrientation(BitmapSource source, ushort orientation)
    {
        double angle = orientation switch { 3 or 4 => 180, 6 or 5 => 90, 8 or 7 => 270, _ => 0 };
        if (angle == 0) return source;
        var rotated = new TransformedBitmap(source, new RotateTransform(angle));
        rotated.Freeze();
        return rotated;
    }
}
