using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Tandem.Bluetooth;

namespace Tandem;

/// <summary>Telefon po lewej: tapety (strona „Ekran blokady”), muzyka z iPhone'a i komputera, latarka.</summary>
public partial class SettingsWindow
{
    private LockScreens? _lockScreens;
    private PcMedia? _pcMedia;
    private RadioButton? _navBeforeLock;

    private void InitPhone()
    {
        _lockScreens = new LockScreens(_config);
        Phone.Init(_lockScreens, _config.PhoneTilt);
        LockPage.Init(Phone, _lockScreens, _config);
        LockPage.PlayerChanged += UpdateMusic;
        LockPage.AddRequested += AddWallpaper;
        LockPage.DoneClicked += Phone.Close;
        Phone.AddRequested += AddWallpaper;
        Phone.Message += ShowToast;
        Phone.CameraClicked += () => ShowTab("cam");
        Phone.TorchClicked += () => _ = ToggleTorchAsync();
        Phone.FilesDropped += files => App.Current.SendFiles(files);
        Phone.MusicCommand += OnMusicCommand;
        Phone.ModeChanged += mode =>
        {
            if (mode != PhoneView.Mode.Idle) ShowLockPage();
            else if (LockPage.Visibility == Visibility.Visible) (_navBeforeLock ?? NavHome).IsChecked = true;
        };

        var notes = App.Current.PhoneNotifications;
        notes.BatteryChanged += OnPhoneBattery;
        notes.MediaChanged += OnMediaChanged;
        App.Current.PhoneLink.BatteryChanged += OnPhoneBattery;
        _pcMedia = new PcMedia();
        _pcMedia.Changed += OnMediaChanged;
        _ = _pcMedia.StartAsync();
        _musicQuiet.Tick += (_, _) => UpdateMusic();
        Closed += (_, _) =>
        {
            notes.BatteryChanged -= OnPhoneBattery;
            notes.MediaChanged -= OnMediaChanged;
            App.Current.PhoneLink.BatteryChanged -= OnPhoneBattery;
            _musicQuiet.Stop();
            if (_pcMedia is not null) _pcMedia.Changed -= OnMediaChanged;
        };
        UpdateBattery();
        UpdateMusic();
    }

    private void OnPhoneBattery() => Dispatcher.BeginInvoke(UpdateBattery);

    /// <summary>Poziom najdokładniej podaje Bluetooth, ładowanie – aplikacja na iPhonie.</summary>
    private void UpdateBattery()
    {
        var notes = App.Current.PhoneNotifications;
        var app = App.Current.PhoneLink.Battery;
        Phone.SetBattery(notes.Battery ?? app?.Level, app?.Charging ?? notes.BatteryRising);
    }

    private void OnMediaChanged() => Dispatcher.BeginInvoke(UpdateMusic);

    // ---------------------------------------------------------------- muzyka

    /// <summary>Po tylu minutach pauzy odtwarzacz znika.</summary>
    private static readonly TimeSpan PauseStays = TimeSpan.FromMinutes(3);
    private readonly DispatcherTimer _musicQuiet = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly Dictionary<string, DateTime> _lastPlayed = [];
    private readonly HashSet<string> _playingNow = [];

    private MusicState PhoneMusic()
    {
        if (App.Current.PhoneNotifications.Media is not { } m) return new MusicState("iphone", "", "", false, null);
        var (title, artist, elsewhere) = m.Song;
        ImageSource? cover = null;
        if (_config.PhoneCovers && title.Length > 0 && artist.Length > 0 && !CoverFinder.TryGet(title, artist, out cover)) _ = FindCoverAsync(m);
        return new MusicState("iphone", title, artist, m.Playing, cover, m.Position, m.Duration, m.At) { Elsewhere = elsewhere };
    }

    private MusicState PcMusic() => _pcMedia is { HasMedia: true } pc
        ? new MusicState("pc", pc.Title, pc.Artist, pc.Playing, pc.Cover, pc.Position, pc.Duration, pc.At)
        : new MusicState("pc", "", "", false, null);

    private async Task FindCoverAsync(PhoneMedia media)
    {
        // Tytuł, wykonawca i długość przychodzą osobno; chwila na komplet i na szybkie przeskakiwanie utworów.
        await Task.Delay(700);
        if (App.Current.PhoneNotifications.Media is not { Playing: true } now || now.Song != media.Song) return;
        if (await CoverFinder.FindAsync(now.Song.Title, now.Song.Artist, now.Duration) is not null) UpdateMusic();
    }

    /// <summary>
    /// Które urządzenie pokazać: to, na którym właśnie coś włączono, a potem wybrane ręcznie. Gdy tam cisza, drugie. Gdy wszędzie cisza – nic.
    /// </summary>
    private void UpdateMusic()
    {
        var states = new[] { PhoneMusic(), PcMusic() };
        foreach (var s in states)
        {
            bool playing = s.Playing && s.Has;
            if (playing) _lastPlayed[s.Source] = DateTime.UtcNow;
            if (playing && _playingNow.Add(s.Source) && s.Source != _config.PhoneMusicSource)
            {
                // iPhone jest tylko pilotem do Spotify na innym urządzeniu: gdy gra też komputer, to on jest źródłem.
                bool remote = states[0].Elsewhere;
                bool busy = _playingNow.Contains(_config.PhoneMusicSource) && !(remote && s.Source == "pc");
                if (!busy && !(remote && s.Source == "iphone" && states[1].Playing)) _config.PhoneMusicSource = s.Source;
            }
            if (!playing) _playingNow.Remove(s.Source);
        }
        bool Fresh(MusicState s) => s.Has && (s.Playing || _lastPlayed.TryGetValue(s.Source, out var at) && DateTime.UtcNow - at < PauseStays);
        var shown = states.FirstOrDefault(s => s.Source == _config.PhoneMusicSource && Fresh(s)) ?? states.FirstOrDefault(Fresh);
        _musicQuiet.IsEnabled = shown is { Playing: false };
        if (!_config.PhonePlayer || shown is null)
        {
            Phone.SetMusic(null);
            return;
        }
        static string Now(MusicState s) => !s.Has ? "Nic nie gra" : (s.Title.Length > 0 ? s.Title : s.Artist) + (s.Playing ? "" : " (pauza)");
        Phone.SetMusic(shown, Now(states[0]), Now(states[1]));
        _shownMusic = shown.Source;
    }

    private string _shownMusic = "iphone";

    private void OnMusicCommand(string command)
    {
        if (command.StartsWith("source:", StringComparison.Ordinal))
        {
            var source = command["source:".Length..];
            _config.PhoneMusicSource = source;
            _config.Save();
            var picked = source == "pc" ? PcMusic() : PhoneMusic();
            if (picked.Has) _lastPlayed[source] = DateTime.UtcNow; // wybrane ręcznie pokazujemy też na pauzie
            else ShowToast(source == "pc" ? "Na komputerze nic nie gra"
                : App.Current.PhoneNotifications.State == PhoneNotifications.LinkState.Connected ? "Na iPhonie nic nie gra" : "Muzyka z iPhone'a wymaga Bluetooth (Ustawienia → Powiadomienia)");
            UpdateMusic();
            return;
        }
        if (_shownMusic == "pc" && _pcMedia is { } pc)
            _ = command switch { "next" => pc.NextAsync(), "previous" => pc.PreviousAsync(), _ => pc.TogglePlayPauseAsync() };
        else
            _ = App.Current.PhoneNotifications.MediaCommandAsync(command switch
            {
                "next" => PhoneExtras.NextTrack, "previous" => PhoneExtras.PreviousTrack, _ => PhoneExtras.TogglePlayPause,
            });
    }

    // ---------------------------------------------------------------- latarka

    private bool _torch, _torchBusy;

    private async Task ToggleTorchAsync()
    {
        var link = App.Current.PhoneLink;
        if (!link.Connected)
        {
            ShowToast("Otwórz Tandem na iPhonie, żeby włączyć latarkę");
            return;
        }
        if (_torchBusy) return;
        _torchBusy = true;
        try
        {
            await link.RequestAsync("phone.torch", new JsonObject { ["on"] = !_torch }, TimeSpan.FromSeconds(6));
            SetTorch(!_torch);
        }
        catch (PhoneLinkException ex) { ShowToast(ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie" : ex.Message); }
        finally { _torchBusy = false; }
    }

    private void SetTorch(bool on)
    {
        _torch = on;
        Phone.SetTorch(on);
    }

    // ---------------------------------------------------------------- ekran blokady

    private void AddWallpaper()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Zdjęcie na tapetę telefonu", Filter = "Zdjęcia|*.jpg;*.jpeg;*.png;*.heic;*.webp;*.bmp|Wszystkie pliki|*.*",
            InitialDirectory = Directory.Exists(_config.EffectiveReceiveFolder) ? _config.EffectiveReceiveFolder : null,
        };
        if (dialog.ShowDialog(this) == true) Phone.AddPicture(dialog.FileName);
    }

    private void ShowLockPage()
    {
        if (LockPage.Visibility == Visibility.Visible)
        {
            LockPage.Refresh();
            return;
        }
        _navBeforeLock = new[] { NavHome, NavMessages, NavContacts, NavGallery, NavFiles, NavClipboard, NavCamera, NavScreen, NavSettings }
            .FirstOrDefault(n => n.IsChecked == true) ?? _navBeforeLock;
        foreach (FrameworkElement p in Pages.Children) p.Visibility = p == LockPage ? Visibility.Visible : Visibility.Collapsed;
        if (_navBeforeLock is not null) _navBeforeLock.IsChecked = false;
        Phone.SetMirror(false);
        LockPage.Refresh();
        FadeIn(LockPage);
    }

    private void Wallpaper_Click(object sender, RoutedEventArgs e) => Phone.OpenGallery();

    private void PhoneTilt_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.PhoneTilt = PhoneTiltBox.IsChecked == true;
        _config.Save();
        Phone.SetTilt(_config.PhoneTilt);
        if (_config.PhoneTilt) Phone.Welcome();
    }
}
