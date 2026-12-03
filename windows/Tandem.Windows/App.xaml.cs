using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace Tandem;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private Forms.NotifyIcon? _tray;
    private Server? _server;
    private ClipboardService? _clipboard;
    private PairWindow? _pairWindow;
    private SettingsWindow? _settingsWindow;

    public Config Config { get; private set; } = null!;

    public static new App Current => (App)Application.Current;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool background = e.Args.Contains(WindowsShell.BackgroundArg);

        _singleInstance = new Mutex(true, "Tandem.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            if (!background) MessageBox.Show("Tandem już działa — szukaj ikony obok zegara.", "Tandem");
            Shutdown();
            return;
        }

        Config = Config.Load();
        ApplyAutoStart();
        CreateTray();

        _clipboard = new ClipboardService();
        _clipboard.ReceivedFromPhone += item =>
            ShowBalloon("Skopiowano z iPhone'a", Preview(item.Text));

        _server = new Server(Config, _clipboard, Dispatcher);
        _server.DeviceHello += name => Dispatcher.Invoke(() => OnDeviceHello(name));
        try
        {
            await _server.StartAsync();
        }
        catch (IOException ex)
        {
            MessageBox.Show($"Nie mogę otworzyć portu {Config.Port}. Może inny program go zajmuje?\n\n{ex.Message}",
                "Tandem", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
            return;
        }

        if (Config.PairedDeviceName is null)
        {
            if (background) ShowBalloon("Tandem działa", "Kliknij dwukrotnie ikonę Tandem, aby sparować iPhone'a.");
            else ShowPairWindow();
        }
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Ustawienia", null, (_, _) => ShowSettingsWindow());
        menu.Items.Add("Sparuj iPhone'a (kod QR)", null, (_, _) => ShowPairWindow());
        menu.Items.Add("Otwórz folder z plikami", null, (_, _) => WindowsShell.OpenFolder(Config.EffectiveReceiveFolder));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Zamknij Tandem", null, (_, _) => ExitApp());

        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Tandem",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) =>
        {
            if (Config.PairedDeviceName is null) ShowPairWindow();
            else ShowSettingsWindow();
        };
    }

    public void ApplyAutoStart()
    {
        try { WindowsShell.SetAutoStart(Config.AutoStart); }
        catch { /* brak dostępu do rejestru - nie blokujemy startu */ }
    }

    public void ShowPairWindow()
    {
        if (_pairWindow is { IsLoaded: true })
        {
            _pairWindow.Activate();
            return;
        }
        _pairWindow = new PairWindow(Config);
        _pairWindow.Show();
        _pairWindow.Activate();
    }

    public void ShowSettingsWindow()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(Config);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    /// <summary>Odcina obecny telefon: nowy klucz, stary kod QR przestaje działać.</summary>
    public void ResetPairing()
    {
        Config.Token = Config.NewToken();
        Config.PairedDeviceName = null;
        Config.Save();
        _pairWindow?.Close();
        _pairWindow = null;
        ShowPairWindow();
    }

    private void OnDeviceHello(string deviceName)
    {
        if (Config.PairedDeviceName == deviceName) return;
        Config.PairedDeviceName = deviceName;
        Config.Save();
        ShowBalloon("Sparowano!", $"{deviceName} jest połączony z tym komputerem.");
        _pairWindow?.Close();
        _settingsWindow?.Refresh();
    }

    public void ShowBalloon(string title, string text)
    {
        _tray?.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.Info);
    }

    private static string Preview(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 120 ? oneLine : oneLine[..117] + "…";
    }

    private async void ExitApp()
    {
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        if (_server is not null) await _server.StopAsync();
        _clipboard?.Dispose();
        Shutdown();
    }
}
