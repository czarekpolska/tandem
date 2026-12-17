using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Tandem;

/// <summary>Nowa wersja z publicznego wydania „windows” na GitHubie (plik version.json obok TandemSetup.exe).</summary>
public sealed record UpdateInfo(Version Version, string Sha256, long Size);

/// <summary>
/// Aktualizacja w aplikacji: sprawdza wydanie na GitHubie (bez tokenów – repo jest publiczne), pobiera
/// TandemSetup.exe przez HttpClient (bez znacznika „pobrane z internetu”, więc bez ostrzeżenia SmartScreen),
/// sprawdza sumę SHA-256 i podpis certyfikatem Tandem, potem uruchamia instalator, który sam zamyka Tandem.
/// </summary>
public static class Updater
{
    private const string ReleaseBase = "https://github.com/czarekpolska/tandem/releases/download/windows/";

    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>Ostatnio znaleziona nowsza wersja (null = brak albo jeszcze nie sprawdzano).</summary>
    public static UpdateInfo? Available { get; private set; }

    public static event Action? AvailableChanged;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Tandem/{Current}");
        return http;
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var json = await Http.GetStringAsync(ReleaseBase + "version.json?t=" + DateTime.UtcNow.Ticks, cts.Token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var version = Normalize(Version.Parse(root.GetProperty("version").GetString()!));
        var info = version > Current
            ? new UpdateInfo(version, root.GetProperty("sha256").GetString()!.ToLowerInvariant(), root.GetProperty("size").GetInt64())
            : null;
        if (info != Available)
        {
            Available = info;
            AvailableChanged?.Invoke();
        }
        return info;
    }

    /// <summary>Pobiera instalator do %LOCALAPPDATA%\Tandem\Update i sprawdza go. Zwraca ścieżkę.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        var folder = Path.Combine(Path.GetDirectoryName(Config.CacheFolder)!, "Update");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "TandemSetup-*.exe"))
            try { File.Delete(old); } catch { /* np. jeszcze uruchomiony */ }

        var path = Path.Combine(folder, $"TandemSetup-{info.Version}.exe");
        using (var response = await Http.GetAsync(ReleaseBase + "TandemSetup.exe", HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? info.Size;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = File.Create(path);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                sha.AppendData(buffer, 0, read);
                done += read;
                progress?.Report(total > 0 ? Math.Min(1, (double)done / total) : 0);
            }
            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (hash != info.Sha256)
                throw new InvalidOperationException("Pobrany plik jest uszkodzony (suma kontrolna się nie zgadza). Spróbuj jeszcze raz.");
        }

        if (!HasTandemSignature(path))
        {
            try { File.Delete(path); } catch { }
            throw new InvalidOperationException("Instalator nie ma podpisu Tandem – nie uruchamiam go. Pobierz go ręcznie z GitHuba.");
        }
        return path;
    }

    /// <summary>Uruchamia instalator jako administrator (okno UAC). Instalator zamyka Tandem i uruchamia go po aktualizacji.</summary>
    public static bool RunInstaller(string path, bool autoStart)
    {
        var desktop = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Tandem.lnk"));
        try
        {
            Process.Start(new ProcessStartInfo(path, $"--elevated --update --desktop={(desktop ? 1 : 0)} --autostart={(autoStart ? 1 : 0)}")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false; // „Nie” w oknie UAC
        }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    // ------------------------------------------------------------ podpis

    /// <summary>Certyfikat, którym GitHub Actions podpisuje Tandem (publiczna część, wbudowana w aplikację).</summary>
    private static X509Certificate2? SigningCertificate
    {
        get
        {
            using var stream = typeof(Updater).Assembly.GetManifestResourceStream("Tandem.signing.cer");
            if (stream is null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return X509CertificateLoader.LoadCertificate(ms.ToArray());
        }
    }

    /// <summary>Plik ma nienaruszony podpis Authenticode złożony certyfikatem Tandem.</summary>
    public static bool HasTandemSignature(string path)
    {
        using var expected = SigningCertificate;
        if (expected is null) return false;

        // 1. Podpis nienaruszony. Certyfikat jest własny (nie od firmy), więc „niezaufany główny” jest w porządku,
        //    dopóki sam plik się zgadza – to sprawdza punkt 2.
        int result = VerifyFile(path);
        const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
        const int CERT_E_CHAINING = unchecked((int)0x800B010A);
        if (result != 0 && result != CERT_E_UNTRUSTEDROOT && result != CERT_E_CHAINING) return false;

        // 2. Podpisał dokładnie nasz certyfikat.
        try
        {
#pragma warning disable SYSLIB0057
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return signer.RawData.AsSpan().SequenceEqual(expected.RawData);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static int VerifyFile(string path)
    {
        var file = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
        };
        var fileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, fileInfo, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,              // WTD_UI_NONE
                fdwRevocationChecks = 0,     // WTD_REVOKE_NONE
                dwUnionChoice = 1,           // WTD_CHOICE_FILE
                pFile = fileInfo,
                dwStateAction = 0,           // WTD_STATEACTION_IGNORE
                dwProvFlags = 0x10 | 0x1000, // bez sprawdzania odwołań, bez pobierania z sieci
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfo);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
