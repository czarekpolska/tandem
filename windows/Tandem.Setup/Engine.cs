using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace Tandem.Setup;

/// <summary>Opcje wybrane na ekranie powitalnym.</summary>
public sealed class InstallOptions
{
    public bool DesktopShortcut { get; set; } = true;
    public bool AutoStart { get; set; } = true;
}

/// <summary>
/// Właściwa instalacja / odinstalowanie. Działa z uprawnieniami administratora (Program Files, HKLM, regsvr32).
/// Ustawienia użytkownika (%APPDATA%\Tandem) zostają nietknięte poza przełącznikiem autostartu.
/// </summary>
public static class Engine
{
    public static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tandem");
    public static string AppExe => Path.Combine(InstallDir, "Tandem.exe");
    public static string CameraDll => Path.Combine(InstallDir, "TandemCam.dll");
    public static string UninstallExe => Path.Combine(InstallDir, "Uninstall.exe");

    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Tandem";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string StartMenuShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Tandem.lnk");
    private static string DesktopShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Tandem.lnk");
    private static string SendToShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "iPhone (Tandem).lnk");
    private static string OldInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Tandem");
    private static string ConfigFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tandem", "config.json");

    public static bool HasPayload =>
        typeof(Engine).Assembly.GetManifestResourceInfo("payload.zip") is not null;

    public static bool IsInstalled => File.Exists(AppExe);

    // ---------------------------------------------------------------- instalacja

    /// <summary>Kroki instalacji w kolejności – te same nazwy pokazuje lista w oknie.</summary>
    public static readonly string[] InstallSteps =
        ["Zatrzymanie starej wersji", "Kopiowanie plików", "Rejestrowanie kamery", "Skróty i autostart"];

    /// <param name="progress">(numer kroku, postęp 0–1 całości, opis bieżącej czynności)</param>
    public static void Install(InstallOptions options, Action<int, double, string> progress)
    {
        // 1. Zatrzymaj Tandem (nowy i stary z %LOCALAPPDATA%) i usługę kamery, która trzyma DLL.
        progress(0, 0.02, "Zamykanie Tandem");
        StopTandem();
        StopCameraService();

        // 2. Pliki.
        progress(1, 0.05, "Kopiowanie plików");
        Directory.CreateDirectory(InstallDir);
        using (var stream = typeof(Engine).Assembly.GetManifestResourceStream("payload.zip")
                            ?? throw new InvalidOperationException("Instalator nie zawiera plików Tandem."))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            long total = Math.Max(1, zip.Entries.Sum(e => e.Length)), done = 0;
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(InstallDir, entry.FullName));
                if (!target.StartsWith(InstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue; // ścieżka spoza folderu – pomijamy
                if (entry.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                ExtractWithRetry(entry, target);
                done += entry.Length;
                progress(1, 0.05 + 0.75 * done / total, "Kopiowanie plików");
            }
        }

        // 3. Kamera wirtualna.
        progress(2, 0.82, "Rejestrowanie kamery Tandem Camera");
        if (File.Exists(CameraDll))
        {
            int code = Run("regsvr32.exe", $"/s \"{CameraDll}\"");
            if (code != 0) throw new InvalidOperationException($"Nie udało się zarejestrować kamery (regsvr32: {code}).");
        }

        // 4. Skróty, autostart, wpis w „Aplikacje zainstalowane”.
        progress(3, 0.92, "Skróty i autostart");
        CreateShortcut(StartMenuShortcut, AppExe, "", "Tandem – iPhone i PC razem");
        if (options.DesktopShortcut) CreateShortcut(DesktopShortcut, AppExe, "", "Tandem – iPhone i PC razem");
        else TryDelete(DesktopShortcut);
        CreateShortcut(SendToShortcut, AppExe, "--send", "Wyślij na iPhone'a przez Tandem");
        SetAutoStart(options.AutoStart);
        TrustSigningCertificate(true);
        RegisterUninstall();
        RemoveOldInstall();
        progress(3, 1.0, "Gotowe");
    }

    private static void ExtractWithRetry(ZipArchiveEntry entry, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var src = entry.Open();
                using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(600); // plik jeszcze trzymany przez zamykany proces/usługę
            }
            catch (IOException)
            {
                // Nadal zablokowany (np. DLL kamery w innej aplikacji) – podmień przy następnym uruchomieniu.
                var pending = target + ".new";
                using (var src = entry.Open())
                using (var dst = File.Create(pending)) src.CopyTo(dst);
                MoveFileEx(pending, target, MOVEFILE_REPLACE_EXISTING | MOVEFILE_DELAY_UNTIL_REBOOT);
                return;
            }
        }
    }

    private static void SetAutoStart(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (enabled) key.SetValue("Tandem", $"\"{AppExe}\" --background");
            else key.DeleteValue("Tandem", throwOnMissingValue: false);
        }

        // Tandem przy starcie ustawia autostart wg config.json – zapisujemy tam ten sam wybór.
        try
        {
            var value = enabled ? "true" : "false";
            if (File.Exists(ConfigFile))
            {
                var json = File.ReadAllText(ConfigFile);
                var re = new Regex("\"AutoStart\"\\s*:\\s*(true|false)");
                json = re.IsMatch(json)
                    ? re.Replace(json, "\"AutoStart\": " + value, 1)
                    : new Regex("\\{").Replace(json, "{\n  \"AutoStart\": " + value + ",", 1);
                File.WriteAllText(ConfigFile, json);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
                File.WriteAllText(ConfigFile, "{\n  \"AutoStart\": " + value + "\n}");
            }
        }
        catch { /* bez config.json Tandem użyje ustawień domyślnych */ }
    }

    private static void RegisterUninstall()
    {
        long sizeKb = 0;
        try { sizeKb = new DirectoryInfo(InstallDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024; }
        catch { }

        var version = typeof(Engine).Assembly.GetName().Version;
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "Tandem");
        key.SetValue("DisplayVersion", $"{version.Major}.{version.Minor}.{version.Build}");
        key.SetValue("Publisher", "Tandem");
        key.SetValue("DisplayIcon", $"\"{AppExe}\",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", $"\"{UninstallExe}\"");
        key.SetValue("QuietUninstallString", $"\"{UninstallExe}\" --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
    }

    /// <summary>Stara instalacja z tools\install.ps1 (%LOCALAPPDATA%\Programs\Tandem) – już niepotrzebna.</summary>
    private static void RemoveOldInstall()
    {
        try { if (Directory.Exists(OldInstallDir)) Directory.Delete(OldInstallDir, recursive: true); }
        catch { /* coś trzyma plik – nie szkodzi, nic stamtąd już nie startuje */ }
    }

    // ---------------------------------------------------------------- odinstalowanie

    public static readonly string[] UninstallSteps =
        ["Zamykanie Tandem", "Wyrejestrowanie kamery", "Usuwanie plików", "Skróty i autostart"];

    public static void Uninstall(Action<int, double, string> progress)
    {
        progress(0, 0.05, "Zamykanie Tandem");
        StopTandem();

        progress(1, 0.25, "Wyrejestrowanie kamery");
        if (File.Exists(CameraDll)) Run("regsvr32.exe", $"/u /s \"{CameraDll}\"");
        StopCameraService();

        progress(2, 0.5, "Usuwanie plików");
        DeleteDirectory(InstallDir);

        progress(3, 0.85, "Skróty i autostart");
        TryDelete(StartMenuShortcut);
        TryDelete(DesktopShortcut);
        TryDelete(SendToShortcut);
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            key?.DeleteValue("Tandem", throwOnMissingValue: false);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        TrustSigningCertificate(false);
        progress(3, 1.0, "Gotowe");
    }

    private static void DeleteDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
        {
            try { File.Delete(file); }
            catch { MoveFileEx(file, null, MOVEFILE_DELAY_UNTIL_REBOOT); }
        }
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                                     .OrderByDescending(d => d.Length).Concat(new[] { dir }).ToList())
        {
            try { Directory.Delete(sub); }
            catch { MoveFileEx(sub, null, MOVEFILE_DELAY_UNTIL_REBOOT); }
        }
    }

    // ---------------------------------------------------------------- wspólne

    private static void StopTandem()
    {
        foreach (var p in Process.GetProcessesByName("Tandem"))
        {
            try { p.Kill(); p.WaitForExit(5000); } catch { }
            finally { p.Dispose(); }
        }
    }

    /// <summary>Usługa kamer Windows (Frame Server) trzyma załadowaną TandemCam.dll – sama wstanie przy następnym użyciu kamery.</summary>
    private static void StopCameraService()
    {
        foreach (var name in new[] { "FrameServerMonitor", "FrameServer" })
        {
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                }
            }
            catch { /* usługi może nie być albo już stoi */ }
        }
    }

    private static int Run(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!;
        p.WaitForExit();
        return p.ExitCode;
    }

    private static void CreateShortcut(string link, string target, string args, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            dynamic shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = target;
            shortcut.Arguments = args;
            shortcut.WorkingDirectory = Path.GetDirectoryName(target);
            shortcut.IconLocation = target + ",0";
            shortcut.Description = description;
            shortcut.Save();
            Marshal.FinalReleaseComObject(shortcut);
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    /// <summary>
    /// Certyfikat, którym GitHub Actions podpisuje Tandem (własny, nie od firmy): w „Zaufanych głównych” i „Zaufanych
    /// wydawcach” komputera – wtedy okno UAC pokazuje wydawcę „Tandem”. Służy tylko do podpisu kodu (nie do stron WWW),
    /// a odinstalowanie go usuwa.
    /// </summary>
    private static void TrustSigningCertificate(bool trust)
    {
        try
        {
            using var stream = typeof(Engine).Assembly.GetManifestResourceStream("signing.cer");
            if (stream is null) return;
            var raw = new byte[stream.Length];
            stream.Read(raw, 0, raw.Length);
            var cert = new X509Certificate2(raw);
            foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher })
            {
                var store = new X509Store(name, StoreLocation.LocalMachine);
                try
                {
                    store.Open(OpenFlags.ReadWrite);
                    var found = store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false);
                    if (trust && found.Count == 0) store.Add(cert);
                    if (!trust) foreach (var c in found) store.Remove(c);
                }
                finally { store.Close(); }
            }
        }
        catch
        {
            // Bez tego Tandem działa normalnie – UAC pokaże tylko „Nieznany wydawca”.
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>Uruchamia Tandem jako zwykły użytkownik (nie admin) – przez Eksplorator.</summary>
    public static void LaunchApp()
    {
        if (File.Exists(AppExe))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppExe}\"") { UseShellExecute = true });
    }

    /// <summary>Plik do usunięcia po restarcie (np. tymczasowa kopia odinstalatora).</summary>
    public static void DeleteOnReboot(string path) => MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT);

    private const int MOVEFILE_REPLACE_EXISTING = 0x1;
    private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existing, string? newName, int flags);
}
