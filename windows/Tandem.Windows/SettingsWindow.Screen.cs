using System.Windows;
using System.Windows.Controls;
using Tandem.AirPlay;

namespace Tandem;

/// <summary>Strona „Ekran” – klonowanie ekranu iPhone'a (AirPlay): stan, podgląd, przełączniki, instrukcja do Discorda.</summary>
public partial class SettingsWindow
{
    private bool _screenLoading;
    private System.Windows.Threading.DispatcherTimer? _screenStatsTimer;

    /// <summary>Odświeża stronę Ekran (stan odbiornika, przełączniki, podgląd).</summary>
    public void RefreshScreen()
    {
        var app = App.Current;
        var screen = app.Screen;
        var config = app.Config;

        _screenLoading = true;
        ScreenEnabledBox.IsChecked = config.ScreenMirroring;
        ScreenAudioBox.IsChecked = config.ScreenAudio;
        ScreenOpenWindowBox.IsChecked = config.ScreenOpenWindow;
        ScreenVolumeSlider.Value = Math.Clamp(config.ScreenVolume, 0, 100);
        ScreenVolumeText.Text = $"{ScreenVolumeSlider.Value:0}%";
        ScreenVolumeRow.IsEnabled = config.ScreenAudio;
        ScreenVolumeRow.Opacity = config.ScreenAudio ? 1 : 0.45;
        if (!ScreenNameBox.IsKeyboardFocused) ScreenNameBox.Text = screen.DefaultName;
        _screenLoading = false;
        ScreenNameRun.Text = "„" + screen.DefaultName + "”";

        ScreenTitle.Text = screen.Streaming ? screen.ClientName ?? "iPhone" : "Klonowanie ekranu";
        Tone tone;
        string status, hint;
        if (!config.ScreenMirroring)
            (tone, status, hint) = (Tone.Neutral, "Wyłączone", "Włącz „Odbieraj klonowanie ekranu” poniżej.");
        else if (!ScreenMirroring.NativeReady)
            (tone, status, hint) = (Tone.Error, "Wymaga aktualizacji",
                "Zainstaluj Tandem ponownie najnowszym instalatorem – brakuje nowej części kamery (TandemCam.dll).");
        else if (screen.Error is { } error && !screen.Streaming)
            (tone, status, hint) = (Tone.Error, "Problem", error);
        else if (screen.Streaming)
            (tone, status, hint) = (Tone.Ok, "Klonowanie trwa", "Okno „Ekran iPhone'a” możesz udostępnić w Discordzie.");
        else if (screen.ClientName is { } name)
            (tone, status, hint) = (Tone.Wait, name + " łączy się…", "Za chwilę pojawi się obraz.");
        else if (screen.Running)
            (tone, status, hint) = (Tone.Neutral, "Gotowe – czekam na iPhone'a",
                "Na iPhonie: Centrum sterowania → Klonowanie ekranu → " + screen.DefaultName + ".");
        else
            (tone, status, hint) = (Tone.Error, "Nie działa", "Odbiornik się nie uruchomił – zajrzyj w „Szczegóły połączenia”.");
        SetStatus(ScreenDot, ScreenStatus, tone, status);
        ScreenHint.Text = hint;
        ScreenDisconnectButton.Visibility = screen.ClientName is not null ? Visibility.Visible : Visibility.Collapsed;

        ScreenPreview.Source = screen.Frame;
        ScreenPreviewOverlay.Visibility = screen.Frame is null ? Visibility.Visible : Visibility.Collapsed;
        ScreenPreviewTitle.Text = config.ScreenMirroring ? "Czekam na iPhone'a" : "Klonowanie wyłączone";
        ScreenPreviewText.Text = config.ScreenMirroring
            ? "Centrum sterowania → Klonowanie ekranu → " + screen.DefaultName
            : "";

        ScreenAudioDesc.Text = !ScreenMirroring.AudioLibraryReady
            ? "Brak dekodera dźwięku (fdk-aac.dll) – zainstaluj Tandem ponownie najnowszym instalatorem."
            : screen.Streaming && screen.AudioCodec != 0 && !screen.AudioSupported
                ? $"iPhone wysyła dźwięk w formacie, którego Tandem jeszcze nie zna (ct={screen.AudioCodec})."
                : "Gra z głośników komputera – Discord przekaże go razem z oknem.";
        UpdateScreenStats();
        UpdatePhoneMirror();

        if (ScreenPage.Visibility == Visibility.Visible)
        {
            _screenStatsTimer ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1),
                System.Windows.Threading.DispatcherPriority.Background, (_, _) => UpdateScreenStats(), Dispatcher);
            _screenStatsTimer.Start();
        }
        else _screenStatsTimer?.Stop();
    }

    private void UpdateScreenStats()
    {
        var screen = App.Current.Screen;
        if (ScreenPage.Visibility != Visibility.Visible)
        {
            _screenStatsTimer?.Stop();
            return;
        }
        ScreenStatsText.Text = screen.Streaming && screen.Width > 0
            ? $"Na żywo · {screen.Width} × {screen.Height} · {screen.Fps:0} kl/s" + (screen.AudioSupported && App.Current.Config.ScreenAudio ? " · dźwięk" : "")
            : "";
        UpdatePhoneMirror();
        if (ScreenLogBox.Visibility == Visibility.Visible) ScreenLogBox.Text = string.Join("\n", screen.RecentLog);
    }

    /// <summary>Na zakładce Ekran telefon po lewej pokazuje sklonowany ekran iPhone'a.</summary>
    private void UpdatePhoneMirror()
    {
        var screen = App.Current.Screen;
        bool on = ScreenPage.Visibility == Visibility.Visible;
        bool enabled = App.Current.Config.ScreenMirroring;
        Phone.SetMirror(on, screen.Frame,
            enabled ? "Czekam na iPhone'a" : "Klonowanie wyłączone",
            enabled ? "Centrum sterowania → Klonowanie ekranu → " + screen.DefaultName : "Włącz „Odbieraj klonowanie ekranu”.");
    }

    /// <summary>Nowa klatka innego rozmiaru (np. obrót telefonu) – podgląd dostaje nowy obraz.</summary>
    public void OnScreenFrameChanged()
    {
        UpdatePhoneMirror();
        ScreenPreview.Source = App.Current.Screen.Frame;
        ScreenPreviewOverlay.Visibility = App.Current.Screen.Frame is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScreenEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_screenLoading) return;
        var app = App.Current;
        app.Config.ScreenMirroring = ScreenEnabledBox.IsChecked == true;
        app.Config.Save();
        if (app.Config.ScreenMirroring) app.Screen.Start();
        else app.Screen.Stop();
        RefreshScreen();
    }

    private void ScreenAudio_Changed(object sender, RoutedEventArgs e)
    {
        if (_screenLoading) return;
        App.Current.Screen.SetAudio(ScreenAudioBox.IsChecked == true);
    }

    private System.Windows.Threading.DispatcherTimer? _volumeSave;

    private void ScreenVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_screenLoading || ScreenVolumeText is null) return;
        App.Current.Config.ScreenVolume = (int)Math.Round(e.NewValue); // słychać od razu, zapis po puszczeniu suwaka
        ScreenVolumeText.Text = $"{App.Current.Config.ScreenVolume}%";
        if (_volumeSave is null)
        {
            _volumeSave = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _volumeSave.Tick += (_, _) =>
            {
                _volumeSave.Stop();
                App.Current.Config.Save();
            };
        }
        _volumeSave.Stop();
        _volumeSave.Start();
    }

    private void ScreenOpenWindow_Changed(object sender, RoutedEventArgs e)
    {
        if (_screenLoading) return;
        App.Current.Config.ScreenOpenWindow = ScreenOpenWindowBox.IsChecked == true;
        App.Current.Config.Save();
    }

    private void ScreenName_Click(object sender, RoutedEventArgs e)
    {
        var name = ScreenNameBox.Text.Trim();
        var app = App.Current;
        app.Config.ScreenName = name.Length == 0 || name == Environment.MachineName + " (Tandem)" ? null : name;
        app.Config.Save();
        app.Screen.Restart();
        ShowToast("Nazwa zmieniona – iPhone zobaczy ją za chwilę");
        RefreshScreen();
    }

    private void ScreenWindow_Click(object sender, RoutedEventArgs e) => App.Current.ShowScreenWindow();

    private void ScreenDisconnect_Click(object sender, RoutedEventArgs e) => App.Current.Screen.Disconnect();

    private void ScreenLog_Click(object sender, RoutedEventArgs e)
    {
        ScreenLogBox.Visibility = ScreenLogBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ScreenLogBox.Text = string.Join("\n", App.Current.Screen.RecentLog);
        ScreenLogBox.ScrollToEnd();
    }
}
