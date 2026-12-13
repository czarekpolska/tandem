using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Tandem;

/// <summary>Drobne integracje z Windowsem: autostart, folder Pobrane, otwieranie folderów.</summary>
public static class WindowsShell
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Tandem";
    public const string BackgroundArg = "--background";
    public const string SendArg = "--send";

    /// <summary>
    /// Tworzy/odświeża wpis "Wyślij do → iPhone (Tandem)" w menu kontekstowym Eksploratora.
    /// Eksplorator uruchamia wtedy: Tandem.exe --send plik1 plik2 ...
    /// </summary>
    public static void EnsureSendToShortcut()
    {
        if (Environment.ProcessPath is not { } exe) return;
        var link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "iPhone (Tandem).lnk");

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = exe;
            shortcut.Arguments = SendArg;
            shortcut.IconLocation = exe + ",0";
            shortcut.Description = "Wyślij na iPhone'a przez Tandem";
            shortcut.Save();
            Marshal.FinalReleaseComObject(shortcut);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Otwiera Eksplorator z zaznaczonym plikiem.</summary>
    public static void RevealFile(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    /// <summary>Otwiera plik domyślnym programem.</summary>
    public static void OpenFile(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    /// <summary>Włącza/wyłącza start Tandem razem z Windowsem (dla bieżącego użytkownika, bez uprawnień admina).</summary>
    public static void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(RunValueName, $"\"{exe}\" {BackgroundArg}");
        else
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
    }

    /// <summary>Prawdziwy folder Pobrane (także gdy użytkownik przeniósł go na inny dysk).</summary>
    public static string DownloadsFolder
    {
        get
        {
            var downloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(downloadsId, 0, IntPtr.Zero, out var pathPtr) == 0)
            {
                try { return Marshal.PtrToStringUni(pathPtr)!; }
                finally { Marshal.FreeCoTaskMem(pathPtr); }
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
