using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ConnectToPC;

/// <summary>Ustawienia zapisywane w %APPDATA%\ConnectToPC\config.json.</summary>
public sealed class Config
{
    public int Port { get; set; } = 47821;

    /// <summary>Tajny klucz z kodu QR. Bez niego telefon (ani nikt inny w sieci) nie dogada się z PC.</summary>
    public string Token { get; set; } = "";

    /// <summary>Nazwa ostatnio sparowanego telefonu (null = jeszcze nic nie sparowano).</summary>
    public string? PairedDeviceName { get; set; }

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConnectToPC");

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
