using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tandem;

public static class LiveModes
{
    public const string Motion = "motion";
    public const string Separate = "separate";
    public const string Still = "still";
}

/// <summary>Aplikacja z iPhone'a, która przysyła powiadomienia.</summary>
public sealed class PhoneApp
{
    public string Name { get; set; } = "";
    public bool Muted { get; set; }
}

/// <summary>Ustawienia zapisywane w %APPDATA%\Tandem\config.json.</summary>
public sealed class Config
{
    public int Port { get; set; } = 47821;

    /// <summary>Tajny klucz z kodu QR. Bez niego telefon (ani nikt inny w sieci) nie dogada się z PC.</summary>
    public string Token { get; set; } = "";

    /// <summary>Nazwa ostatnio sparowanego telefonu (null = jeszcze nic nie sparowano).</summary>
    public string? PairedDeviceName { get; set; }

    /// <summary>Telefon połączył się już szyfrowanym połączeniem (od 0.9.9). false po aktualizacji = trzeba sparować ponownie.</summary>
    public bool SecurePaired { get; set; }

    /// <summary>Wersja, o której dymek „Jest nowa wersja” już się pokazał (żeby nie powtarzać).</summary>
    public string? UpdateAnnounced { get; set; }

    /// <summary>Tapety ekranu blokady telefonu po lewej, każda ze swoim zegarem (uzupełnia i sprawdza je LockScreens).</summary>
    public List<LockScreen> LockScreens { get; set; } = [];

    /// <summary>Wybrana tapeta.</summary>
    public string LockScreenId { get; set; } = "ocean";

    /// <summary>Odtwarzacz na ekranie blokady: którym urządzeniem steruje ("iphone" albo "pc").</summary>
    public string PhoneMusicSource { get; set; } = "iphone";

    /// <summary>Odtwarzacz pojawia się na telefonie, gdy coś gra.</summary>
    public bool PhonePlayer { get; set; } = true;

    /// <summary>Okładki muzyki z iPhone'a z publicznego katalogu Apple (iPhone nie przysyła ich przez Bluetooth). Apple widzi wtedy tytuł utworu.</summary>
    public bool PhoneCovers { get; set; } = true;

    /// <summary>Telefon pochyla się za myszą.</summary>
    public bool PhoneTilt { get; set; } = true;

    /// <summary>Menu ikony przy zegarze: pozycje do wyboru (TrayMenu.All); Ustawienia i Zamknij są zawsze.</summary>
    public List<string> TrayItems { get; set; } = ["send", "folder", "msg", "clip", "screen"];

    /// <summary>Wygląd: "system" (jak Windows), "light" albo "dark".</summary>
    public string Theme { get; set; } = "system";

    /// <summary>Start razem z Windowsem.</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>Czy telefon może pobierać schowek z PC.</summary>
    public bool ShareClipboard { get; set; } = true;

    /// <summary>To, co przyjdzie ze schowka iPhone'a, od razu trafia do schowka Windowsa (inaczej tylko do historii).</summary>
    public bool AutoApplyPhoneClipboard { get; set; } = true;

    /// <summary>Eksperyment: powiadomienia innych aplikacji z iPhone'a na PC przez Bluetooth.</summary>
    public bool PhoneNotifications { get; set; }

    /// <summary>false = samo „Nowe powiadomienie”, bez nadawcy i treści.</summary>
    public bool PhoneNotificationsContent { get; set; } = true;

    /// <summary>Eksperyment: SMS-y z iPhone'a na stronie Wiadomości (Bluetooth).</summary>
    public bool PhoneMessages { get; set; }

    /// <summary>iPhone zapamiętany przy parowaniu Bluetooth (identyfikator Windowsa).</summary>
    public string? PhoneBluetoothId { get; set; }

    /// <summary>Aplikacje, które przysłały już powiadomienie (klucz = identyfikator w iOS) – do wyciszania na PC.</summary>
    public Dictionary<string, PhoneApp> PhoneApps { get; set; } = [];

    /// <summary>Zanim iPhone wyśle plik albo zdjęcie, na PC pojawia się pytanie „Przyjmij / Odrzuć” (to samo ustawienie zmienia iPhone).</summary>
    public bool AskBeforeReceive { get; set; }

    /// <summary>iPhone może pokazać ekran komputera i nim sterować.</summary>
    public bool PcScreen { get; set; } = true;

    /// <summary>Zamieniaj zdjęcia HEIC z iPhone'a na JPG.</summary>
    public bool ConvertHeic { get; set; } = true;

    /// <summary>
    /// Live Photo pobrane z galerii iPhone'a: "motion" = jeden plik Motion Photo (jak we Flicku, Galeria Windows
    /// odtwarza ruch), "separate" = zdjęcie i film osobno, "still" = samo zdjęcie.
    /// </summary>
    public string LivePhotoMode { get; set; } = LiveModes.Motion;

    /// <summary>Klonowanie ekranu iPhone'a (AirPlay): komputer widoczny w „Klonowanie ekranu” na iPhonie.</summary>
    public bool ScreenMirroring { get; set; } = true;

    /// <summary>Dźwięk z klonowania ekranu odtwarzany na PC.</summary>
    public bool ScreenAudio { get; set; } = true;

    /// <summary>Głośność dźwięku z iPhone'a na PC, 0–100 (niezależna od głośności Windowsa).</summary>
    public int ScreenVolume { get; set; } = 100;

    /// <summary>Po rozpoczęciu klonowania otwórz okno „Ekran iPhone'a” (do udostępnienia w Discordzie).</summary>
    public bool ScreenOpenWindow { get; set; } = true;

    /// <summary>Nazwa komputera na liście „Klonowanie ekranu” (null = nazwa Windowsa).</summary>
    public string? ScreenName { get; set; }

    /// <summary>Stałe klucze AirPlay (iPhone pamięta odbiornik po nich): Ed25519 i identyfikator urządzenia.</summary>
    public string? AirPlayKey { get; set; }
    public string? AirPlayDeviceId { get; set; }

    /// <summary>Folder na pliki z iPhone'a (null = domyślny: Pobrane\Tandem).</summary>
    public string? ReceiveFolder { get; set; }

    [JsonIgnore]
    public string EffectiveReceiveFolder =>
        string.IsNullOrWhiteSpace(ReceiveFolder) ? DefaultReceiveFolder : ReceiveFolder;

    public static string DefaultReceiveFolder => Path.Combine(WindowsShell.DownloadsFolder, "Tandem");

    public static string Folder { get; } =
#if DEBUG
        // Tylko wersja deweloperska: osobny folder z przykładowymi danymi do sprawdzania wyglądu.
        Environment.GetEnvironmentVariable("TANDEM_DATA_DIR") is { Length: > 0 } dev ? dev :
#endif
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tandem");

    /// <summary>Obrazki z historii schowka.</summary>
    public static string ClipboardImagesFolder => Path.Combine(Folder, "clipboard");

    /// <summary>Pliki tymczasowe (np. zdjęcia z galerii przeciągane na pulpit) – można je w każdej chwili usunąć.</summary>
    public static string CacheFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tandem", "Cache");

    private static string FilePath => Path.Combine(Folder, "config.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static Config Load()
    {
        Config config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath)) ?? new Config()
                : new Config();
        }
        catch
        {
            config = new Config();
        }

        if (string.IsNullOrEmpty(config.Token))
        {
            config.Token = NewToken();
            config.Save();
        }
        return config;
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
    }

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
