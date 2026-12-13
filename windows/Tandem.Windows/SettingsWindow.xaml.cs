using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private int _transferLimit = 20;

    private enum Tone { Ok, Wait, Error, Neutral }

    public SettingsWindow(Config config)
    {
        _config = config;
        InitializeComponent();
        SourceInitialized += (_, _) => TandemTheme.ApplyFrame(this);
        VersionText.Text = $"Tandem {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        MachineText.Text = $"Komputer: {Environment.MachineName}";
        Refresh();
        RefreshClipboardHistory();
        RefreshTransfers();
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

    // ---------------------------------------------------------------- historia schowka

    public void RefreshClipboardHistory()
    {
        var rows = App.Current.ClipboardHistory.Snapshot()
            .OrderByDescending(e => e.Pinned) // przypięte na górze, reszta od najnowszych
            .Select(e => new ClipRow(e, this)).ToList();
        ClipsList.ItemsSource = rows;
        ClipsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearClipsButton.IsEnabled = rows.Any(r => !r.Entry.Pinned);
    }

    private static ClipboardEntry EntryOf(object sender) => ((ClipRow)((FrameworkElement)sender).Tag).Entry;

    private void ClipRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) is not null) return; // klik w przycisk wiersza
        CopyClip_Click(sender, e);
    }

    private void CopyClip_Click(object sender, RoutedEventArgs e)
    {
        ClipboardService.Copy(EntryOf(sender).Text);
        ShowToast("Skopiowano do schowka");
    }

    private void PinClip_Click(object sender, RoutedEventArgs e) => App.Current.ClipboardHistory.TogglePin(EntryOf(sender).Id);
    private void RemoveClip_Click(object sender, RoutedEventArgs e) => App.Current.ClipboardHistory.Remove(EntryOf(sender).Id);
    private void ClearClips_Click(object sender, RoutedEventArgs e) => App.Current.ClipboardHistory.ClearUnpinned();

    public sealed class ClipRow(ClipboardEntry entry, FrameworkElement owner)
    {
        public ClipboardEntry Entry { get; } = entry;
        /// <summary>Do 400 znaków i bez pustych linii – wiersz ma max 3 linie.</summary>
        public string Text { get; } = Shorten(entry.Text);
        public string SourceGlyph => Entry.Source == "phone" ? "\uE8EA" : "\uE7F8"; // telefon / laptop
        public string Detail => (Entry.Source == "phone" ? "Z iPhone'a" : Entry.OnPhone ? "Z komputera · iPhone pobrał" : "Z komputera")
                                + " · " + When(Entry.At);
        public string PinGlyph => Entry.Pinned ? "\uE841" : "\uE718";
        public string PinTip => Entry.Pinned ? "Odepnij" : "Przypnij (nie znika przy czyszczeniu)";
        public Brush PinBrush => (Brush)owner.FindResource(Entry.Pinned ? "AccentTextBrush" : "InkBrush");

        private static string Shorten(string text)
        {
            var lines = text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0);
            var joined = string.Join("\n", lines);
            return joined.Length > 400 ? joined[..400] + "…" : joined;
        }
    }

    // ---------------------------------------------------------------- historia plików

    public void RefreshTransfers()
    {
        var all = App.Current.TransferHistory.Snapshot();
        var rows = all.Take(_transferLimit).Select(e => new TransferRow(e, this)).ToList();
        TransfersList.ItemsSource = rows;
        TransfersEmpty.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearTransfersButton.IsEnabled = all.Count > 0;
        MoreTransfersButton.Visibility = all.Count > _transferLimit ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TransferEntry TransferOf(object sender) => ((TransferRow)((FrameworkElement)sender).Tag).Entry;

    private void TransferRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) is not null) return;
        var entry = TransferOf(sender);
        if (File.Exists(entry.Path)) WindowsShell.OpenFile(entry.Path);
        else ShowToast("Tego pliku już nie ma na komputerze");
    }

    private void RevealTransfer_Click(object sender, RoutedEventArgs e) => WindowsShell.RevealFile(TransferOf(sender).Path);
    private void RemoveTransfer_Click(object sender, RoutedEventArgs e) => App.Current.TransferHistory.Remove(TransferOf(sender).Id);
    private void ClearTransfers_Click(object sender, RoutedEventArgs e) => App.Current.TransferHistory.Clear();

    private void MoreTransfers_Click(object sender, RoutedEventArgs e)
    {
        _transferLimit += 40;
        RefreshTransfers();
    }

    public sealed class TransferRow : INotifyPropertyChanged
    {
        private readonly FrameworkElement _owner;
        private ImageSource? _thumb;

        public TransferRow(TransferEntry entry, FrameworkElement owner)
        {
            Entry = entry;
            _owner = owner;
            Exists = File.Exists(entry.Path);
            if (!Exists) return;
            // Z pamięci od razu (lista nie mruga przy odświeżeniu), inaczej dociąga się w tle.
            var thumb = ShellThumbnails.GetAsync(entry.Path, 80);
            if (thumb.IsCompletedSuccessfully) _thumb = thumb.Result;
            else _ = LoadThumbAsync(thumb);
        }

        public TransferEntry Entry { get; }
        public string Name => Entry.Name;
        public string Path => Entry.Path;
        public bool Exists { get; }
        public ImageSource? Thumb { get => _thumb; private set { _thumb = value; PropertyChanged?.Invoke(this, new(nameof(Thumb))); } }
        public string FallbackGlyph => "\uE8A5"; // dokument
        public string DirectionGlyph => Entry.Direction == "in" ? "\uE896" : "\uE898"; // strzałka w dół / w górę
        public string Detail => (Entry.Direction == "in" ? "Z iPhone'a" : "Na iPhone'a") + " · " + FormatSize(Entry.Size) + " · " + When(Entry.At);
        public string Status => Entry.Direction == "out" && Entry.Dismissed ? " · odrzucony na iPhonie"
                              : !Exists ? " · plik usunięty"
                              : Entry.Direction == "out" && !Entry.Delivered ? " · czeka na odbiór" : "";
        public Brush StatusBrush => (Brush)_owner.FindResource(
            Entry.Direction == "out" && !Entry.Delivered && !Entry.Dismissed && Exists ? "WarningBrush" : "InkMutedBrush");

        public event PropertyChangedEventHandler? PropertyChanged;

        private async Task LoadThumbAsync(Task<ImageSource?> thumb)
        {
            var img = await thumb;
            await _owner.Dispatcher.InvokeAsync(() => Thumb = img);
        }

        private static string FormatSize(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        };
    }

    // ---------------------------------------------------------------- pomocnicze

    /// <summary>Komunikat na dole okna: pojawia się (120 ms), wisi 1,6 s, znika (300 ms).</summary>
    private void ShowToast(string text)
    {
        ToastText.Text = text;
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1720))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2020))));
        Toast.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>„14:32”, „wczoraj 09:10”, „3 gru 18:05”.</summary>
    private static string When(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return local.ToString("HH:mm");
        if (local.Date == today.AddDays(-1)) return "wczoraj " + local.ToString("HH:mm");
        var pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
        return local.Year == today.Year ? local.ToString("d MMM HH:mm", pl) : local.ToString("d MMM yyyy", pl);
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var cur = d; cur is not null; cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur))
            if (cur is T t) return t;
        return null;
    }
}
