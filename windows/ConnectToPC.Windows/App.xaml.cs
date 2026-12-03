using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace ConnectToPC;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private Forms.NotifyIcon? _tray;
    private Server? _server;
    private PairWindow? _pairWindow;

    public Config Config { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, "ConnectToPC.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("ConnectToPC już działa — szukaj ikony obok zegara.", "ConnectToPC");
            Shutdown();
            return;
        }

        Config = Config.Load();
        CreateTray();

        _server = new Server(Config);
        _server.DeviceHello += name => Dispatcher.Invoke(() => OnDeviceHello(name));
        try
        {
            await _server.StartAsync();
        }
        catch (IOException ex)
        {
            MessageBox.Show($"Nie mogę otworzyć portu {Config.Port}. Może inny program go zajmuje?\n\n{ex.Message}",
                "ConnectToPC", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
            return;
        }

        if (Config.PairedDeviceName is null) ShowPairWindow();
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Sparuj iPhone'a (kod QR)", null, (_, _) => ShowPairWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Zamknij ConnectToPC", null, (_, _) => ExitApp());

        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "ConnectToPC",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowPairWindow();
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

    private void OnDeviceHello(string deviceName)
    {
        bool isNew = Config.PairedDeviceName != deviceName;
        if (isNew)
        {
            Config.PairedDeviceName = deviceName;
            Config.Save();
            ShowBalloon("Sparowano!", $"{deviceName} jest połączony z tym komputerem.");
            _pairWindow?.Close();
        }
    }

    public void ShowBalloon(string title, string text)
    {
        _tray?.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.Info);
    }

    private async void ExitApp()
    {
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        if (_server is not null) await _server.StopAsync();
        Shutdown();
    }
}
