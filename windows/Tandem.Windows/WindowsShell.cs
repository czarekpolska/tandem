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
