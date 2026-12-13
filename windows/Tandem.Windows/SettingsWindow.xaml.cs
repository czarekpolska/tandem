using System.Windows;
using Microsoft.Win32;

namespace Tandem;

public partial class SettingsWindow : Window
{
    private readonly Config _config;
    private bool _loading;

    public SettingsWindow(Config config)
    {
        _config = config;
        InitializeComponent();
        VersionText.Text = $"Wersja {typeof(App).Assembly.GetName().Version?.ToString(3)} · {Environment.MachineName}";
        Refresh();
    }

    /// <summary>Odświeża widok po zmianach z zewnątrz (np. telefon właśnie się sparował).</summary>
    public void Refresh()
    {
        _loading = true;
        DeviceText.Text = _config.PairedDeviceName is { } name
            ? $"📱  {name}"
            : "Brak sparowanego telefonu";
        FolderBox.Text = _config.EffectiveReceiveFolder;
        DefaultFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(_config.ReceiveFolder);
        var camera = App.Current.Camera;
        (CameraText.Text, CameraHint.Text) = camera.State switch
        {
            VirtualCamera.CameraState.Ready when camera.NeedsUpdate =>
                ("⚠️  Zaktualizuj kamerę", "Pobierz nową TandemCam.dll z Releases „camera” do Pobranych i uruchom tools\\install.ps1."),
            VirtualCamera.CameraState.Ready when App.Current.CameraLink?.PhoneConnected == true =>
                (camera.InUse ? "🎥  iPhone nadaje obraz" : "📱  iPhone gotowy (aparat uśpiony)",
                 camera.InUse ? "Obraz z iPhone'a trafia do Tandem Camera." : "Aparat włączy się, gdy jakaś aplikacja wybierze Tandem Camera."),
            VirtualCamera.CameraState.Ready when camera.InUse =>
                ("🎥  Tandem Camera – w użyciu", "Jakaś aplikacja pobiera teraz obraz z kamery."),
            VirtualCamera.CameraState.Ready =>
                ("✅  Tandem Camera gotowa", "Wybierz „Tandem Camera” w Zoomie, Teams, Discordzie albo w aplikacji Kamera."),
            VirtualCamera.CameraState.Failed =>
                ("⚠️  Kamera nie wystartowała", camera.Error ?? ""),
            _ => ("Kamera nie jest zainstalowana", "Uruchom tools\\install.ps1 – zapyta raz o uprawnienia administratora."),
        };
        ConvertHeicBox.IsChecked = _config.ConvertHeic;
        ShareClipboardBox.IsChecked = _config.ShareClipboard;
        AutoStartBox.IsChecked = _config.AutoStart;
        _loading = false;
    }

    private void ShowQr_Click(object sender, RoutedEventArgs e) => App.Current.ShowPairWindow();

    private void ResetPairing_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Obecny telefon zostanie odłączony, a stary kod QR przestanie działać. Kontynuować?",
            "Rozłącz telefon", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        App.Current.ResetPairing();
        Refresh();
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Gdzie zapisywać pliki z iPhone'a?",
            InitialDirectory = _config.EffectiveReceiveFolder,
        };
        if (dialog.ShowDialog(this) != true) return;
        _config.ReceiveFolder = dialog.FolderName;
        _config.Save();
        Refresh();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        WindowsShell.OpenFolder(_config.EffectiveReceiveFolder);

    private void DefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        _config.ReceiveFolder = null;
        _config.Save();
        Refresh();
    }

    private void ConvertHeic_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ConvertHeic = ConvertHeicBox.IsChecked == true;
        _config.Save();
    }

    private void ShareClipboard_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ShareClipboard = ShareClipboardBox.IsChecked == true;
        _config.Save();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AutoStart = AutoStartBox.IsChecked == true;
        _config.Save();
        App.Current.ApplyAutoStart();
    }
}
