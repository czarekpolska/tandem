using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tandem;

/// <summary>Ustawienia zapisywane w %APPDATA%\Tandem\config.json.</summary>
public sealed class Config
{
    public int Port { get; set; } = 47821;

    /// <summary>Tajny klucz z kodu QR. Bez niego telefon (ani nikt inny w sieci) nie dogada się z PC.</summary>
    public string Token { get; set; } = "";

    /// <summary>Nazwa ostatnio sparowanego telefonu (null = jeszcze nic nie sparowano).</summary>
    public string? PairedDeviceName { get; set; }

    /// <summary>Start razem z Windowsem.</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>Czy telefon może pobierać schowek z PC.</summary>
    public bool ShareClipboard { get; set; } = true;

    /// <summary>Zamieniaj zdjęcia HEIC z iPhone'a na JPG.</summary>
    public bool ConvertHeic { get; set; } = true;

    /// <summary>Folder na pliki z iPhone'a (null = domyślny: Pobrane\Tandem).</summary>
    public string? ReceiveFolder { get; set; }

    [JsonIgnore]
    public string EffectiveReceiveFolder =>
        string.IsNullOrWhiteSpace(ReceiveFolder) ? DefaultReceiveFolder : ReceiveFolder;

    public static string DefaultReceiveFolder => Path.Combine(WindowsShell.DownloadsFolder, "Tandem");

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tandem");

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
