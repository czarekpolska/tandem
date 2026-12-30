using System.IO;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Tandem;

/// <summary>Jedna tapeta ekranu blokady razem ze swoim zegarem (jak na iPhonie: każda pamięta własny wygląd).</summary>
public sealed class LockScreen
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Własne zdjęcie: nazwa pliku w <see cref="LockScreens.Folder"/>; null = tapeta wbudowana.</summary>
    public string? File { get; set; }
    /// <summary>Krój: inter, nunito, serif albo oswald.</summary>
    public string Font { get; set; } = "inter";
    public int Weight { get; set; } = 600;
    /// <summary>Wysokość cyfr, 1–2,6.</summary>
    public double Tall { get; set; } = 1;
    public bool Glass { get; set; }
    /// <summary>Suwak Liquid Glass: 0 = przezroczyste, 100 = mleczne.</summary>
    public int Clear { get; set; } = 35;
    public string Color { get; set; } = "#FFFFFF";
    /// <summary>Odcień: 0 = biały, 50 = wybrany kolor, 100 = ciemny.</summary>
    public int Tone { get; set; } = 50;
    /// <summary>Kolor dobrany z tapety.</summary>
    public bool Auto { get; set; }
    /// <summary>Kadr zdjęcia: 0–100 i powiększenie 1–3.</summary>
    public double X { get; set; } = 50;
    public double Y { get; set; } = 50;
    public double Zoom { get; set; } = 1;

    [JsonIgnore] public bool Own => File is not null;

    public LockScreen Copy() => (LockScreen)MemberwiseClone();

    public void CopyFrom(LockScreen o)
    {
        (Font, Weight, Tall, Glass, Clear) = (o.Font, o.Weight, o.Tall, o.Glass, o.Clear);
        (Color, Tone, Auto, X, Y, Zoom) = (o.Color, o.Tone, o.Auto, o.X, o.Y, o.Zoom);
    }

    /// <summary>Kolor zegara po suwaku odcienia.</summary>
    [JsonIgnore]
    public Color Ink
    {
        get
        {
            var color = Parse(Color);
            return Tone <= 50 ? Mix(Colors.White, color, Tone / 50.0) : Mix(color, System.Windows.Media.Color.FromRgb(0x0B, 0x0B, 0x0D), (Tone - 50) / 50.0 * 0.75);
        }
    }

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { return Colors.White; }
    }

    public static Color Mix(Color a, Color b, double t) => System.Windows.Media.Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}

/// <summary>Wszystkie tapety, wybrana i zapis. Telefon po lewej i strona „Ekran blokady” patrzą na ten sam obiekt.</summary>
public sealed class LockScreens
{
    public static string Folder => Path.Combine(Config.Folder, "wallpapers");

    private static readonly LockScreen[] BuiltIn =
    [
        new() { Id = "ocean", Name = "Ocean", Glass = true, Tall = 1.35 },
        new() { Id = "grafit", Name = "Grafit" },
        new() { Id = "zar", Name = "Żar", Font = "serif", Weight = 500 },
        new() { Id = "laguna", Name = "Laguna", Font = "nunito", Weight = 800, Glass = true, Clear = 70 },
        new() { Id = "wino", Name = "Wino", Glass = true, Color = "#FF8FB0", Clear = 55, Tall = 1.6 },
        new() { Id = "piasek", Name = "Piasek", Font = "oswald", Weight = 500, Tall = 1.5 },
    ];

    private readonly Config _config;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(600) };

    public List<LockScreen> Items => _config.LockScreens;
    public LockScreen Current { get; private set; }
    public int Index => Items.IndexOf(Current);

    /// <summary>Zmienił się wygląd bieżącej tapety (suwak, kolor, kadr).</summary>
    public event Action? Edited;
    /// <summary>Wybrano inną tapetę albo zmieniła się lista.</summary>
    public event Action? Changed;

    public LockScreens(Config config)
    {
        _config = config;
        Items.RemoveAll(s => s.Own ? !File.Exists(Path.Combine(Folder, s.File!)) : BuiltIn.All(b => b.Id != s.Id));
        foreach (var b in BuiltIn)
            if (Items.All(s => s.Id != b.Id)) Items.Add(b.Copy());
        Current = Items.FirstOrDefault(s => s.Id == config.LockScreenId) ?? Items.First(s => s.Id == "ocean");
        _save.Tick += (_, _) => { _save.Stop(); _config.Save(); };
    }

    public void Select(int index)
    {
        if (index < 0 || index >= Items.Count || Items[index] == Current) return;
        Current = Items[index];
        _config.LockScreenId = Current.Id;
        SaveSoon();
        Changed?.Invoke();
    }

    public void Edit(Action<LockScreen> change)
    {
        change(Current);
        SaveSoon();
        Edited?.Invoke();
    }

    /// <summary>Kopiuje zdjęcie do danych Tandem (oryginał można potem usunąć) i wybiera je. Null = udało się, inaczej powód.</summary>
    public string? Add(string path)
    {
        BitmapSource image;
        try { image = LockImages.Load(path); }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or UnauthorizedAccessException
                                       or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return "Nie umiem otworzyć tego zdjęcia";
        }
        var item = new LockScreen { Id = Guid.NewGuid().ToString("N"), Name = "Twoja tapeta", Glass = true };
        item.File = item.Id + ".jpg";
        try
        {
            Directory.CreateDirectory(Folder);
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(Folder, item.File));
            encoder.Save(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Nie udało się zapisać tapety"; }
        Items.Insert(0, item);
        Current = item;
        _config.LockScreenId = item.Id;
        SaveSoon();
        Changed?.Invoke();
        return null;
    }

    public void Remove()
    {
        if (!Current.Own) return;
        var old = Current;
        int index = Index;
        Items.Remove(old);
        LockImages.Forget(old);
        try { File.Delete(Path.Combine(Folder, old.File!)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* zostanie nieużywany plik */ }
        Current = Items[Math.Min(index, Items.Count - 1)];
        _config.LockScreenId = Current.Id;
        SaveSoon();
        Changed?.Invoke();
    }

    private void SaveSoon()
    {
        _save.Stop();
        _save.Start();
    }
}

/// <summary>Zdjęcia tapet i ich rozmyte wersje (to one widać przez szkło).</summary>
internal static class LockImages
{
    private static readonly Dictionary<string, BitmapSource> Full = [];
    private static readonly Dictionary<(string, int, int), BitmapSource> Blurs = [];

    public static BitmapSource Get(LockScreen screen)
    {
        if (Full.TryGetValue(screen.Id, out var image)) return image;
        try
        {
            image = screen.File is { } file
                ? Load(Path.Combine(LockScreens.Folder, file))
                : Frozen(new BitmapImage(new Uri($"pack://application:,,,/Assets/Wallpapers/{screen.Id}.jpg")));
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException
                                       or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            image = BitmapSource.Create(1, 2, 96, 96, PixelFormats.Bgr32, null, new byte[8], 4); // uszkodzony plik: czarna tapeta
        }
        return Full[screen.Id] = image;
    }

    public static void Forget(LockScreen screen)
    {
        Full.Remove(screen.Id);
        foreach (var key in Blurs.Keys.Where(k => k.Item1 == screen.Id).ToList()) Blurs.Remove(key);
    }

    /// <summary>Zdjęcie obrócone tak, jak je zrobiono, najwyżej 1600 px (telefon na ekranie i tak jest mały).</summary>
    public static BitmapSource Load(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource image = decoder.Frames[0];
        int turn = 0;
        try
        {
            turn = (image.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") switch { (ushort)3 => 180, (ushort)6 => 90, (ushort)8 => 270, _ => 0 };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException) { /* PNG i HEIC nie mają tego pola */ }
        double scale = Math.Min(1, 1600.0 / Math.Max(image.PixelWidth, image.PixelHeight));
        var transform = new TransformGroup { Children = { new ScaleTransform(scale, scale), new RotateTransform(turn) } };
        image = new TransformedBitmap(image, transform);
        return Frozen(new CachedBitmap(new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
    }

    /// <summary>Tapeta rozmyta (sigma w jednostkach ekranu telefonu, czyli 222 na szerokość) i rozjaśniona w procentach.</summary>
    public static BitmapSource Blurred(LockScreen screen, double sigma, int brightness)
    {
        var key = (screen.Id, (int)Math.Round(sigma * 4), brightness);
        if (Blurs.TryGetValue(key, out var done)) return done;
        if (Blurs.Count > 60) Blurs.Clear(); // ciągnięcie suwaka robi ich dużo
        var source = Get(screen);
        const int width = 240;
        double k = (double)width / source.PixelWidth;
        var small = new FormatConvertedBitmap(new TransformedBitmap(source, new ScaleTransform(k, k)), PixelFormats.Bgr32, null, 0);
        int w = small.PixelWidth, h = small.PixelHeight;
        var pixels = new byte[w * h * 4];
        small.CopyPixels(pixels, w * 4, 0);
        var shown = LockPaint.Picture(screen, LockPaint.Bounds);
        int radius = (int)Math.Round(sigma * w / shown.Width * 1.0);
        if (radius > 0)
        {
            var other = new byte[pixels.Length];
            for (int pass = 0; pass < 3; pass++) // trzy proste rozmycia dają prawie to samo co Gauss
            {
                BoxBlur(pixels, other, w, h, radius, horizontal: true);
                BoxBlur(other, pixels, w, h, radius, horizontal: false);
            }
        }
        double gain = brightness / 100.0, lift = gain > 1 ? 12 : 0;
        for (int i = 0; i < pixels.Length; i++)
            if (i % 4 != 3) pixels[i] = (byte)Math.Clamp(pixels[i] * gain + lift, 0, 255);
        return Blurs[key] = Frozen(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4));
    }

    private static void BoxBlur(byte[] from, byte[] to, int w, int h, int r, bool horizontal)
    {
        int lines = horizontal ? h : w, length = horizontal ? w : h, step = horizontal ? 4 : w * 4, next = horizontal ? w * 4 : 4;
        Parallel.For(0, lines, line =>
        {
            int start = line * next;
            for (int c = 0; c < 3; c++)
            {
                int sum = 0;
                for (int i = -r; i <= r; i++) sum += from[start + Math.Clamp(i, 0, length - 1) * step + c];
                for (int i = 0; i < length; i++)
                {
                    to[start + i * step + c] = (byte)(sum / (2 * r + 1));
                    sum += from[start + Math.Min(i + r + 1, length - 1) * step + c] - from[start + Math.Max(i - r, 0) * step + c];
                }
            }
        });
    }

    /// <summary>Najżywszy kolor tapety, rozjaśniony tak, żeby zegar był czytelny.</summary>
    public static Color Accent(LockScreen screen)
    {
        var source = Get(screen);
        var tiny = new FormatConvertedBitmap(new TransformedBitmap(source, new ScaleTransform(24.0 / source.PixelWidth, 24.0 / source.PixelHeight)), PixelFormats.Bgr32, null, 0);
        var pixels = new byte[tiny.PixelWidth * tiny.PixelHeight * 4];
        tiny.CopyPixels(pixels, tiny.PixelWidth * 4, 0);
        double best = -1;
        var color = Colors.White;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])), min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
            double score = (max - min) * (double)max;
            if (score <= best || max == 0) continue;
            best = score;
            color = Color.FromRgb((byte)(pixels[i + 2] * 255 / max), (byte)(pixels[i + 1] * 255 / max), (byte)(pixels[i] * 255 / max));
        }
        return LockScreen.Mix(color, Colors.White, 0.35);
    }

    private static BitmapSource Frozen(BitmapSource image)
    {
        if (image.CanFreeze) image.Freeze();
        return image;
    }
}
