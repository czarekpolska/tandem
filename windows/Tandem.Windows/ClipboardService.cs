using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Jeden wpis schowka udostępniany telefonowi. Id zmienia się przy każdej nowej kopii.
/// Kind = "text" albo "image" (wtedy obraz PNG leży w <see cref="ImagePath"/>, a Text jest pusty).
/// </summary>
public record ClipboardItem(string Id, string Text, string Source, DateTimeOffset UpdatedAt, string Kind = "text")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ImagePath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Hash { get; init; }
}

/// <summary>
/// Śledzi schowek Windowsa (tekst i obrazy) i ustawia go, gdy telefon coś przyśle.
/// Wszystkie metody muszą być wołane z wątku UI (schowek Windowsa tego wymaga).
/// </summary>
public sealed class ClipboardService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    /// <summary>Większych obrazów nie zapisujemy (np. zrzut 8K z przezroczystością).</summary>
    private const long MaxImageBytes = 25L * 1024 * 1024;

    // Formaty, którymi menedżery haseł (Bitwarden, 1Password, KeePass...) oznaczają poufne wpisy.
    private static readonly string[] PrivateFormats =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore",
    ];

    private readonly HwndSource _window;
    private volatile ClipboardItem? _current;
    /// <summary>Do kiedy ignorować zmianę obrazu w schowku – sami go wstawiliśmy (Windows koduje go po swojemu, hash się nie zgodzi).</summary>
    private long _ignoreImageUntil;

    /// <summary>Ostatnia zmiana schowka, której nie udostępniamy (hasło, pliki) – ją też trzeba uszanować.</summary>
    private DateTimeOffset _privateAt = DateTimeOffset.MinValue;

    /// <summary>Najnowsza rzecz skopiowana na PC lub przysłana z telefonu (to pobiera iPhone).</summary>
    public ClipboardItem? Current => _current;

    /// <summary>Telefon przysłał tekst albo obraz (już w historii; w schowku Windowsa, jeśli applied).</summary>
    public event Action<ClipboardItem, bool>? ReceivedFromPhone;

    /// <summary>Na PC skopiowano nowy tekst albo obraz (bez haseł z menedżerów haseł).</summary>
    public event Action<ClipboardItem>? CopiedOnPc;

    public ClipboardService()
    {
        // Niewidzialne okno "tylko na wiadomości" - przez nie Windows mówi nam o zmianach schowka.
        var parameters = new HwndSourceParameters("TandemClipboard")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);
        AddClipboardFormatListener(_window.Handle);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE) OnClipboardChanged();
        return IntPtr.Zero;
    }

    private void OnClipboardChanged()
    {
        string? text = null;
        BitmapSource? image = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (PrivateFormats.Any(Clipboard.ContainsData)) // hasło - nie udostępniamy
                {
                    _privateAt = DateTimeOffset.Now;
                    return;
                }
                if (Clipboard.ContainsText()) text = Clipboard.GetText();
                // Skopiowany plik w Eksploratorze też ma obraz (ikonę) – bierzemy obraz tylko bez listy plików.
                else if (Clipboard.ContainsImage() && !Clipboard.ContainsFileDropList()) image = Clipboard.GetImage();
                else
                {
                    if (Clipboard.ContainsFileDropList()) _privateAt = DateTimeOffset.Now;
                    return;
                }
                break;
            }
            catch (COMException)
            {
                Thread.Sleep(40); // inny program trzyma schowek - próbujemy jeszcze raz
            }
        }

        if (!string.IsNullOrEmpty(text))
        {
            if (_current is { Kind: "text" } c && c.Text == text) return; // to samo (np. tekst, który właśnie przyszedł z telefonu)
            var item = new ClipboardItem(NewId(), text, "pc", DateTimeOffset.Now);
            _current = item;
            CopiedOnPc?.Invoke(item);
            return;
        }

        if (image is null) return;
        var png = EncodePng(image);
        if (png is null || png.Length > MaxImageBytes) return;
        var hash = Convert.ToHexString(SHA256.HashData(png));
        if (Environment.TickCount64 < _ignoreImageUntil || (_current is { Kind: "image" } ci && ci.Hash == hash)) return;
        var id = NewId();
        var path = SaveImage(id, png);
        if (path is null) return;
        var imageItem = new ClipboardItem(id, "", "pc", DateTimeOffset.Now, "image") { ImagePath = path, Hash = hash };
        _current = imageItem;
        CopiedOnPc?.Invoke(imageItem);
    }

    /// <summary>Wstawia tekst do schowka Windowsa (np. „Kopiuj” w historii). Nasłuch potraktuje to jak zwykłą kopię na PC.</summary>
    public static void Copy(string text)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { Clipboard.SetDataObject(text, copy: true); return; }
            catch (COMException) when (attempt < 10) { Thread.Sleep(50); }
        }
    }

    /// <summary>Wstawia obraz z pliku do schowka Windowsa. False, gdy pliku nie ma.</summary>
    public bool CopyImage(string path)
    {
        var image = LoadImage(path);
        if (image is null) return false;
        SetImage(image);
        return true;
    }

    /// <summary>
    /// Czy rzecz skopiowana na iPhonie o tej godzinie jest nowsza niż wszystko, co skopiowano na PC.
    /// Telefon mógł ją zapamiętać dużo wcześniej, gdy nie było połączenia.
    /// </summary>
    public bool IsNewest(DateTimeOffset at) => at >= _privateAt && (_current is null || at >= _current.UpdatedAt);

    /// <summary>Po uruchomieniu Tandem: ostatnia rzecz z historii, żeby iPhone dostał ją także po restarcie komputera.</summary>
    public void Restore(ClipboardEntry? entry)
    {
        if (entry is null || _current is not null) return;
        _current = new ClipboardItem(entry.Id, entry.Text, entry.Source, entry.At, entry.Kind) { ImagePath = entry.ImagePath, Hash = entry.Hash };
    }

    /// <summary>„Wyślij do schowka iPhone'a” bez połączenia: wpis staje się najnowszy i iPhone weźmie go, gdy się połączy.</summary>
    public void Offer(ClipboardEntry entry)
    {
        var item = new ClipboardItem(NewId(), entry.Text, "pc", DateTimeOffset.Now, entry.Kind) { ImagePath = entry.ImagePath, Hash = entry.Hash };
        _current = item;
        CopiedOnPc?.Invoke(item);
    }

    /// <summary>Tekst z telefonu: do historii zawsze, do schowka Windowsa, gdy apply. at = kiedy skopiowano go na iPhonie.</summary>
    public void SetFromPhone(string text, bool apply, DateTimeOffset at)
    {
        var item = new ClipboardItem(NewId(), text, "phone", at);
        if (apply)
        {
            // Najpierw zapamiętujemy, żeby nasłuch nie uznał tego za nową kopię z PC.
            _current = item;
            Copy(text);
        }
        ReceivedFromPhone?.Invoke(item, apply);
    }

    /// <summary>Obraz z telefonu (PNG/JPEG/HEIC): zapis jako PNG, do schowka Windowsa, gdy apply.</summary>
    public bool SetImageFromPhone(byte[] data, bool apply, DateTimeOffset at)
    {
        BitmapSource? image;
        try
        {
            var decoder = BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            image = decoder.Frames[0];
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or COMException)
        {
            return false;
        }
        var png = EncodePng(image);
        if (png is null) return false;
        var id = NewId();
        var path = SaveImage(id, png);
        if (path is null) return false;
        var hash = Convert.ToHexString(SHA256.HashData(png));
        var item = new ClipboardItem(id, "", "phone", at, "image") { ImagePath = path, Hash = hash };
        if (apply)
        {
            _current = item;
            SetImage(image);
        }
        ReceivedFromPhone?.Invoke(item, apply);
        return true;
    }

    private void SetImage(BitmapSource image)
    {
        _ignoreImageUntil = Environment.TickCount64 + 1500;
        for (int attempt = 0; ; attempt++)
        {
            try { Clipboard.SetImage(image); return; }
            catch (COMException) when (attempt < 10) { Thread.Sleep(50); }
        }
    }

    internal static BitmapSource? LoadImage(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException or COMException)
        {
            return null;
        }
    }

    private static byte[]? EncodePng(BitmapSource image)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException)
        {
            return null;
        }
    }

    private static string? SaveImage(string id, byte[] png)
    {
        try
        {
            Directory.CreateDirectory(Config.ClipboardImagesFolder);
            var path = Path.Combine(Config.ClipboardImagesFolder, id + ".png");
            File.WriteAllBytes(path, png);
            return path;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
