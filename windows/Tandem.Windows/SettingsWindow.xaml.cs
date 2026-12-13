using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using Tandem.Theme;

namespace Tandem;

/// <summary>Główne okno Tandem: menu po lewej (Główna, Pliki, Kamera, Schowek, Ogólne), strony z kartami po prawej.</summary>
public partial class SettingsWindow : Window
{
    private readonly Config _config;
    private bool _loading;

    private enum Tone { Ok, Wait, Error, Neutral }

    public SettingsWindow(Config config)
    {
        _config = config;
        InitializeComponent();
        SourceInitialized += (_, _) => TandemTheme.ApplyFrame(this);
        VersionText.Text = $"Tandem {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        MachineText.Text = $"Komputer: {Environment.MachineName}";
        Refresh();
    }

    /// <summary>Odświeża widok po zmianach z zewnątrz (np. telefon właśnie się sparował, ktoś włączył kamerę).</summary>
    public void Refresh()
    {
        _loading = true;

        // Telefon
        var app = App.Current;
        bool connected = app.CameraLink?.PhoneConnected == true;
        if (_config.PairedDeviceName is { } name)
        {
            DeviceName.Text = name;
            SetStatus(PhoneDot, PhoneStatus, connected ? Tone.Ok : Tone.Neutral,
                connected ? "Połączony" : "Sparowany · czeka na iPhone'a");
        }
        else
        {
            DeviceName.Text = "Brak telefonu";
            SetStatus(PhoneDot, PhoneStatus, Tone.Wait, "Nie sparowano – kliknij „Kod QR”");
        }

        // Pliki
        FolderText.Text = _config.EffectiveReceiveFolder;
        FolderText.ToolTip = _config.EffectiveReceiveFolder;
        DefaultFolderRow.Visibility = string.IsNullOrWhiteSpace(_config.ReceiveFolder) ? Visibility.Collapsed : Visibility.Visible;
        DefaultFolderText.Text = Config.DefaultReceiveFolder;

        // Kamera
        var (title, tone, status, hint) = DescribeCamera(app, connected);
        CameraTitle.Text = title;
        SetStatus(CameraDot, CameraStatus, tone, status);
        SetStatus(HomeCameraDot, HomeCameraStatus, tone, status);
        CameraHint.Text = hint;
        CameraHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;

        // Przełączniki (każdy jest w dwóch miejscach: Główna + swoja strona)
        HomeHeicBox.IsChecked = FilesHeicBox.IsChecked = _config.ConvertHeic;
        HomeClipboardBox.IsChecked = ClipboardBox.IsChecked = _config.ShareClipboard;
        HomeAutoStartBox.IsChecked = AutoStartBox.IsChecked = _config.AutoStart;

        _loading = false;
    }

    private static (string Title, Tone Tone, string Status, string Hint) DescribeCamera(App app, bool phoneConnected)
    {
        var camera = app.Camera;
        return camera.State switch
        {
            VirtualCamera.CameraState.Ready when camera.NeedsUpdate =>
                ("Tandem Camera", Tone.Wait, "Wymaga aktualizacji", "Zainstaluj Tandem ponownie najnowszym instalatorem."),
            VirtualCamera.CameraState.Ready when phoneConnected && camera.InUse =>
                ("Tandem Camera", Tone.Ok, "iPhone nadaje obraz", "Obraz z iPhone'a trafia do aplikacji, która używa kamery."),
            VirtualCamera.CameraState.Ready when phoneConnected =>
                ("Tandem Camera", Tone.Neutral, "iPhone gotowy, aparat uśpiony", "Aparat włączy się, gdy jakaś aplikacja wybierze Tandem Camera."),
            VirtualCamera.CameraState.Ready when camera.InUse =>
                ("Tandem Camera", Tone.Wait, "W użyciu – czekam na iPhone'a", "Otwórz Tandem na iPhonie i przejdź do karty Kamera."),
            VirtualCamera.CameraState.Ready =>
                ("Tandem Camera", Tone.Neutral, "Gotowa, nieużywana", ""),
            VirtualCamera.CameraState.Failed =>
                ("Tandem Camera", Tone.Error, "Nie wystartowała", camera.Error ?? ""),
            _ => ("Tandem Camera", Tone.Error, "Nie zainstalowana", "Zainstaluj Tandem ponownie instalatorem – zarejestruje kamerę."),
        };
    }

    private void SetStatus(Ellipse dot, TextBlock text, Tone tone, string label)
    {
        var brush = (Brush)FindResource(tone switch
        {
            Tone.Ok => "SuccessBrush",
            Tone.Wait => "WarningBrush",
            Tone.Error => "DangerBrush",
            _ => "InkMutedBrush",
        });
        dot.Fill = brush;
        text.Foreground = brush;
        text.Text = label;
    }

    // ---------------------------------------------------------------- menu

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (Pages is null) return; // jeszcze w InitializeComponent
        var page = sender == NavFiles ? FilesPage
                 : sender == NavCamera ? CameraPage
                 : sender == NavClipboard ? ClipboardPage
                 : sender == NavGeneral ? GeneralPage
                 : (FrameworkElement)HomePage;
        foreach (FrameworkElement p in Pages.Children) p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;

        // 12px w lewo + przenikanie, 300 ms (duration-slow).
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var move = new TranslateTransform(12, 0);
        page.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // ---------------------------------------------------------------- telefon

    private void ShowQr_Click(object sender, RoutedEventArgs e) => App.Current.ShowPairWindow();
    private void SendFiles_Click(object sender, RoutedEventArgs e) => App.Current.PickFilesToSend();

    private void ResetAsk_Click(object sender, RoutedEventArgs e)
    {
        ResetConfirm.Visibility = Visibility.Visible;
        ResetButton.IsEnabled = false;
    }

    private void ResetCancel_Click(object sender, RoutedEventArgs e)
    {
        ResetConfirm.Visibility = Visibility.Collapsed;
        ResetButton.IsEnabled = true;
    }

    private void ResetConfirm_Click(object sender, RoutedEventArgs e)
    {
        ResetCancel_Click(sender, e);
        App.Current.ResetPairing();
        Refresh();
    }

    // ---------------------------------------------------------------- pliki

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

    // ---------------------------------------------------------------- przełączniki

    private void Heic_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ConvertHeic = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        Refresh();
    }

    private void Clipboard_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ShareClipboard = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        Refresh();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AutoStart = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        App.Current.ApplyAutoStart();
        Refresh();
    }
}
