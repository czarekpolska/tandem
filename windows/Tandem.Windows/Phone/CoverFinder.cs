using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Okładka utworu z iPhone'a. Przez Bluetooth iPhone podaje tylko tytuł i wykonawcę, więc obrazka szukamy w publicznym katalogu Apple
/// (iTunes Search, bez klucza). Katalog zawsze coś zwraca, dlatego tytuł i wykonawca muszą się zgadzać – lepsza nuta niż cudza okładka.
/// Do Apple trafia sam tytuł, album i wykonawca. Znalezione okładki zostają na dysku.
/// </summary>
internal static partial class CoverFinder
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly Dictionary<string, ImageSource?> Known = [];
    private static readonly SemaphoreSlim One = new(1, 1);

    private static string Folder => Path.Combine(Config.CacheFolder, "Covers");

    /// <summary>Wynik, jeśli już go znamy (także „nie ma”).</summary>
    public static bool TryGet(string title, string artist, out ImageSource? cover) => Known.TryGetValue(Key(title, artist), out cover);

    /// <summary>Szuka okładki. Null = nie ma albo brak internetu (wtedy spróbujemy przy następnej okazji).</summary>
    public static async Task<ImageSource?> FindAsync(string title, string artist, TimeSpan? length)
    {
        string key = Key(title, artist);
        if (Known.TryGetValue(key, out var known)) return known;
        await One.WaitAsync();
        try
        {
            if (Known.TryGetValue(key, out known)) return known;
            var file = Path.Combine(Folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".jpg");
            if (File.Exists(file) && Decode(await File.ReadAllBytesAsync(file)) is { } saved) return Known[key] = saved;
            // Katalog szuka wszystkich słów naraz, więc jedno inaczej zapisane psuje wynik – stąd kilka coraz prostszych pytań.
            string plain = Simple(title), first = First(artist);
            foreach (var (term, country) in new[] { ($"{plain} {first}", "pl"), (plain, "pl"), ($"{plain} {first}", "us"), (first, "pl") })
            {
                if (await SearchAsync(term, title, artist, length, country) is not { } address) continue;
                var bytes = await Http.GetByteArrayAsync(address);
                if (Decode(bytes) is not { } cover) continue;
                try
                {
                    Directory.CreateDirectory(Folder);
                    await File.WriteAllBytesAsync(file, bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* bez zapisu też działa */ }
                return Known[key] = cover;
            }
            return Known[key] = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException) { return null; }
        finally { One.Release(); }
    }

    private static async Task<string?> SearchAsync(string words, string title, string artist, TimeSpan? length, string country)
    {
        var term = Uri.EscapeDataString(words.Trim());
        using var json = JsonDocument.Parse(await Http.GetStringAsync($"https://itunes.apple.com/search?term={term}&media=music&entity=song&country={country}&limit=50"));
        string? best = null;
        double score = double.MaxValue;
        foreach (var item in json.RootElement.GetProperty("results").EnumerateArray())
        {
            string Text(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (!Matches(title, artist, Text("trackName"), Text("artistName")) || Text("artworkUrl100") is not { Length: > 0 } art) continue;
            // Ten sam utwór bywa na kilku płytach: bierzemy ten o najbliższej długości.
            double off = length is { } l && item.TryGetProperty("trackTimeMillis", out var ms) ? Math.Abs(l.TotalMilliseconds - ms.GetDouble()) : 0;
            if (off >= score) continue;
            score = off;
            best = art.Replace("100x100bb", "600x600bb", StringComparison.Ordinal);
        }
        return best is not null && Uri.TryCreate(best, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase) ? best : null;
    }

    /// <summary>Czy znaleziony utwór to na pewno ten.</summary>
    internal static bool Matches(string title, string artist, string foundTitle, string foundArtist)
    {
        string a = Plain(Simple(title)), b = Plain(Simple(foundTitle));
        if (a.Length == 0 || b.Length == 0) return false;
        // Bardzo długi tytuł iPhone potrafi uciąć, stąd „zaczyna się tak samo”.
        bool sameTitle = a == b || a.Length >= 18 && b.StartsWith(a, StringComparison.Ordinal);
        if (!sameTitle) return false;
        // Kolejność wykonawców bywa inna, więc wystarczy, że zgadza się którykolwiek.
        string x = Plain(First(artist)), y = Plain(foundArtist);
        if (Split(artist).Select(Plain).Any(a1 => a1.Length > 2 && Split(foundArtist).Select(Plain).Contains(a1))) return true;
        return x.Length > 0 && (y.Contains(x, StringComparison.Ordinal) || Plain(First(foundArtist)) is { Length: > 1 } f && Plain(artist).Contains(f, StringComparison.Ordinal));
    }

    /// <summary>Bez dopisków w nawiasach i po myślniku: „(feat. X)”, „- Remastered 2011”.</summary>
    private static string Simple(string title)
    {
        var text = Extras().Replace(title, "").Trim();
        return text.Length > 0 ? text : title;
    }

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]|\s+-\s+(?:.*\b(?:remaster(?:ed)?|version|edit|mix|live|mono|stereo|single|bonus|deluxe|explicit|feat\.?|ft\.?)\b.*)$|\s+(?:feat|ft|prod)\.?\s+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex Extras();

    /// <summary>Pierwszy z wykonawców: „A, B &amp; C” → „A”.</summary>
    private static string First(string artist) => Split(artist)[0].Trim();

    private static string[] Split(string artist) => Regex.Split(artist, @"\s*(?:,|;|&|\s+feat\.?\s+|\s+ft\.?\s+|\s+x\s+|\s+i\s+)\s*", RegexOptions.IgnoreCase);

    /// <summary>Małe litery bez znaków diakrytycznych i interpunkcji.</summary>
    private static string Plain(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char c in text.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) result.Append(c);
        return result.ToString();
    }

    private static string Key(string title, string artist) => Plain(title) + "|" + Plain(artist);

    private static BitmapImage? Decode(byte[] bytes)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 360;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }
}
