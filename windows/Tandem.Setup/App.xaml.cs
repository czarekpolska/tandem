using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using Tandem.Theme;

namespace Tandem.Setup;

/// <summary>Argumenty, z którymi instalator uruchamia sam siebie jako administrator.</summary>
public sealed class SetupArgs
{
    public bool Elevated { get; private set; }
    public bool Quiet { get; private set; }
    /// <summary>Uruchomiony przez „Aktualizuj” w Tandem: instaluje od razu, potem sam uruchamia Tandem i się zamyka.</summary>
    public bool Update { get; private set; }
    public bool Desktop { get; private set; } = true;
    public bool AutoStart { get; private set; } = true;
    public double? Left { get; private set; }
    public double? Top { get; private set; }

    public static SetupArgs Parse(string[] args)
    {
        var a = new SetupArgs();
        foreach (var arg in args)
        {
            var parts = arg.Split(new[] { '=' }, 2);
            var value = parts.Length > 1 ? parts[1] : "";
            switch (parts[0])
            {
                case "--elevated": a.Elevated = true; break;
                case "--quiet": a.Quiet = true; break;
                case "--update": a.Update = true; break;
                case "--desktop": a.Desktop = value != "0"; break;
                case "--autostart": a.AutoStart = value != "0"; break;
                case "--left": a.Left = Num(value); break;
                case "--top": a.Top = Num(value); break;
            }
        }
        return a;
    }

    private static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}

public partial class App : Application
{
    /// <summary>Czy działamy z tymczasowej kopii (odinstalator kopiuje się do %TEMP%, żeby móc usunąć folder programu).</summary>
    public static bool RunningFromTemp { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = SetupArgs.Parse(e.Args);

        var exe = Process.GetCurrentProcess().MainModule!.FileName;
        RunningFromTemp = exe.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase);
        if (RunningFromTemp && !Engine.HasPayload) Engine.DeleteOnReboot(exe);

        // „Odinstaluj” bez okna (QuietUninstallString) – np. z winget.
        if (args.Quiet && !Engine.HasPayload)
        {
            if (args.Elevated)
            {
                try { Engine.Uninstall((_, _, _) => { }); } catch { Shutdown(1); return; }
                Shutdown(0);
                return;
            }
            var copy = Path.Combine(Path.GetTempPath(), $"TandemUninstall-{Guid.NewGuid():N}.exe");
            File.Copy(exe, copy);
            try { Process.Start(new ProcessStartInfo(copy, "--elevated --quiet") { UseShellExecute = true, Verb = "runas" }); }
            catch { }
            Shutdown(0);
            return;
        }

        TandemTheme.Apply(this);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new SetupWindow(args);
        MainWindow.Show();
    }
}
