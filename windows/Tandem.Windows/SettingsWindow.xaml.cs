using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Tandem.Theme;
using PhoneLinkState = Tandem.Bluetooth.PhoneNotifications.LinkState;

namespace Tandem;

/// <summary>Główne okno Tandem: menu po lewej (Główna, Pliki, Galeria, Kontakty, Kamera, Schowek, a na dole Ustawienia), strony z kartami po prawej.</summary>
public partial class SettingsWindow : Window
{
    private readonly Config _config;
    private bool _loading;
    private int _transferLimit = 20;

    // Kamera: kopia ustawień telefonu edytowana w oknie (null = telefon niepodłączony).
    private PhoneCameraSettings? _cam;
    private bool _camLoading;
    private readonly DispatcherTimer _camSendTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private WriteableBitmap? _previewBitmap;
    private string _lensKey = "";

    private enum Tone { Ok, Wait, Error, Neutral }

    public SettingsWindow(Config config)
    {
        _config = config;
        InitializeComponent();
        SourceInitialized += (_, _) => TandemTheme.ApplyFrame(this);
        Phone.AppClicked += ShowTab;
        Phone.OfflineClicked += () =>
        {
            if (_config.PairedDeviceName is null) App.Current.ShowPairWindow();
        };
        InitPhoneWidgets();
        TandemTheme.Changed += OnThemeChanged;
        Closed += (_, _) => TandemTheme.Changed -= OnThemeChanged;
        VersionText.Text = $"Tandem {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        CreditText.Text = VersionText.Text + " · Written by Claude for Czarek";
        MachineText.Text = $"Komputer: {Environment.MachineName} · połączenie z iPhone'em szyfrowane (TLS)";
        Updater.AvailableChanged += OnUpdateAvailableChanged;
        Closed += (_, _) => Updater.AvailableChanged -= OnUpdateAvailableChanged;
        ShowUpdateState();
        ConfigFolderText.Text = Config.Folder;
        ConfigFolderText.ToolTip = Config.Folder;
        Refresh();
        RefreshClipboardHistory();
        RefreshTransfers();

        _camSendTimer.Tick += (_, _) =>
        {
            _camSendTimer.Stop();
            if (_cam is not null) App.Current.CameraLink?.SendSettings(_cam);
        };
        if (App.Current.CameraLink is { } link)
        {
            link.PhoneStateChanged += OnPhoneCameraState;
            link.PreviewFrame += OnPreviewFrame;
        }
        App.Current.Camera.ConsumerFormatChanged += OnPhoneCameraState;
        IsVisibleChanged += (_, _) => UpdatePreviewActive();
        StateChanged += (_, _) => UpdatePreviewActive();
        Closed += (_, _) =>
        {
            if (App.Current.CameraLink is { } l)
            {
                l.PhoneStateChanged -= OnPhoneCameraState;
                l.PreviewFrame -= OnPreviewFrame;
                l.PreviewActive = false;
            }
            App.Current.Camera.ConsumerFormatChanged -= OnPhoneCameraState;
        };
        RefreshCamera();
    }

    /// <summary>Odświeża widok po zmianach z zewnątrz (np. telefon właśnie się sparował, ktoś włączył kamerę).</summary>
    public void Refresh()
    {
        _loading = true;

        // Telefon
        var app = App.Current;
        bool connected = app.CameraLink?.PhoneConnected == true || app.PhoneLink?.Connected == true;
        GalleryPage.OnConnectionChanged();
        HomePage.OnConnectionChanged();
        ContactsPage.OnConnectionChanged();
        MessagesPage.OnConnectionChanged();
        RefreshScene(connected);
        if (connected) _ = RefreshLatestPhotoAsync();
        SettingsDeviceName.Text = DeviceName.Text;
        SetStatus(SettingsPhoneDot, SettingsPhoneStatus, _config.PairedDeviceName is null ? Tone.Wait : connected ? Tone.Ok : Tone.Neutral,
            _config.PairedDeviceName is null ? "Nie sparowano – pokaż kod QR poniżej"
            : connected ? (app.PhoneOverCable ? "Połączony kablem" : "Połączony") : "Sparowany · czeka na iPhone'a");
        var ips = NetworkInfo.LocalIPv4Addresses();
        AddressText.Text = ips.Count == 0
            ? "Brak połączenia z siecią – podłącz komputer do Wi-Fi albo kabla."
            : string.Join(", ", ips.Select(ip => $"{ip}:{_config.Port}"));

        // Pliki
        FolderText.Text = _config.EffectiveReceiveFolder;
        FolderText.ToolTip = _config.EffectiveReceiveFolder;
        DefaultFolderRow.Visibility = string.IsNullOrWhiteSpace(_config.ReceiveFolder) ? Visibility.Collapsed : Visibility.Visible;
        DefaultFolderText.Text = Config.DefaultReceiveFolder;
        FilesFolderText.Text = _config.EffectiveReceiveFolder;
        FilesFolderText.ToolTip = _config.EffectiveReceiveFolder;
        ClipboardSummary.Text = "Teksty i obrazy w obie strony";

        // Kamera
        var (title, tone, status, hint) = DescribeCamera(app, connected);
        CameraTitle.Text = title;
        SetStatus(CameraDot, CameraStatus, tone, status);
        SetStatus(SettingsCameraDot, SettingsCameraStatus, tone, status);
        CameraHint.Text = hint;
        CameraHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        RefreshCamera();

        // Przełączniki (każdy jest w dwóch miejscach: Główna + swoja strona)
        FilesHeicBox.IsChecked = _config.ConvertHeic;
        AskReceiveBox.IsChecked = _config.AskBeforeReceive;
        PcScreenBox.IsChecked = _config.PcScreen;
        ClipboardBox.IsChecked = ClipShareBox.IsChecked = _config.ShareClipboard;
        AutoStartBox.IsChecked = _config.AutoStart;
        AutoApplyBox.IsChecked = ClipAutoBox.IsChecked = _config.AutoApplyPhoneClipboard;
        (_config.Theme switch
        {
            "light" => ThemeLight,
            "dark" => ThemeDark,
            _ => ThemeSystem,
        }).IsChecked = true;
        (_config.LivePhotoMode switch
        {
            LiveModes.Separate => LiveSeparate,
            LiveModes.Still => LiveStill,
            _ => LiveMotion,
        }).IsChecked = true;

        TrayItemsList.ItemsSource = TrayMenu.All.Select(i => new TrayItemRow(i.Key, i.Glyph, i.Name, _config.TrayItems.Contains(i.Key))).ToList();

        _loading = false;
        RefreshPhoneNotifications();
        UpdateMessagesBadge();
    }

    // ---------------------------------------------------------------- SMS-y

    /// <summary>Coś nowego dla strony Aktywność (powiadomienie z iPhone'a).</summary>
    public void RefreshActivity() => HomePage.Reload();

    public void ShowGallery() => NavGallery.IsChecked = true;

    public void RefreshMessages()
    {
        MessagesPage.Reload();
        HomePage.Reload();
        UpdateMessagesBadge();
    }

    public void UpdateMessagesBadge()
    {
        int unread = _config.PhoneMessages ? App.Current.MessageStore.UnreadCount : 0;
        NavMessages.Tag = unread > 0 ? (unread > 99 ? "99+" : unread.ToString()) : null;
        Phone.SetMessagesBadge(unread);
    }

    /// <summary>Strona Wiadomości z otwartą rozmową: po nazwie (powiadomienie) albo numerze (Kontakty).</summary>
    public void ShowMessages(string name, string? number = null)
    {
        NavMessages.IsChecked = true;
        if (number is not null) MessagesPage.Open(number, name);
        else MessagesPage.OpenByName(name);
    }

    // ---------------------------------------------------------------- powiadomienia iPhone'a (Bluetooth)

    public sealed record PhoneAppRow(string Id, string Name, bool Enabled);

    public void RefreshPhoneNotifications()
    {
        bool wasLoading = _loading;
        _loading = true;
        PhoneNotesBox.IsChecked = _config.PhoneNotifications;
        PhoneNotesContentBox.IsChecked = _config.PhoneNotificationsContent;
        PhoneNotesDetails.Visibility = _config.PhoneNotifications ? Visibility.Visible : Visibility.Collapsed;
        PhoneNotesCard.CornerRadius = _config.PhoneNotifications ? new CornerRadius(8, 8, 4, 4) : new CornerRadius(8);

        var state = App.Current.PhoneNotifications.State;
        var (tone, text, hint) = state switch
        {
            PhoneLinkState.Connected => (Tone.Ok, "Połączono", ""),
            PhoneLinkState.Connecting => (Tone.Neutral, "Szukam iPhone'a w pobliżu…", ""),
            PhoneLinkState.Pairing => (Tone.Wait, "Łączę…", "Patrz na iPhone'a – pokaże kod do potwierdzenia."),
            PhoneLinkState.NoBluetooth => (Tone.Error, "Bluetooth nie działa", "Włącz Bluetooth w Windowsie. Jeśli jest włączony, uruchom komputer ponownie."),
            PhoneLinkState.NeedsPairing => (Tone.Wait, "Trzeba połączyć iPhone'a",
                "Na iPhonie otwórz Tandem → Ustawienia → Powiadomienia iPhone'a na PC → Pokazuj na PC, potem kliknij Połącz."),
            _ => (Tone.Neutral, "Wyłączone", ""),
        };
        SetStatus(PhoneNotesDot, PhoneNotesStatus, tone, text);
        PhoneNotesHint.Text = hint;
        PhoneNotesHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PhoneNotesPairButton.Visibility = state == PhoneLinkState.NeedsPairing ? Visibility.Visible : Visibility.Collapsed;
        RefreshScene(App.Current.PhoneLink.Connected || App.Current.CameraLink?.PhoneConnected == true);
        UpdateMusic();

        // Bez nazwy (iPhone czasem jej nie poda) – pusty wiersz nic by nie mówił.
        var apps = _config.PhoneApps.Where(a => !string.IsNullOrWhiteSpace(a.Value.Name)).Select(a => new PhoneAppRow(a.Key, a.Value.Name, !a.Value.Muted))
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        PhoneAppsList.ItemsSource = apps;
        PhoneAppsTitle.Text = $"Aplikacje ({apps.Count})";
        PhoneAppsCard.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PhoneNotesContentCard.CornerRadius = apps.Count > 0 ? new CornerRadius(4) : new CornerRadius(4, 4, 8, 8);
        _loading = wasLoading;
    }

    private void PhoneNotes_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.PhoneNotifications = PhoneNotesBox.IsChecked == true;
        _config.Save();
        App.Current.ApplyPhoneNotifications();
        RefreshPhoneNotifications();
    }

    private void PhoneNotesContent_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.PhoneNotificationsContent = PhoneNotesContentBox.IsChecked == true;
        _config.Save();
    }

    private void PhoneAppsToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = PhoneAppsList.Visibility != Visibility.Visible;
        PhoneAppsList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PhoneAppsToggle.Content = open ? "Zwiń" : "Rozwiń";
    }

    private void PhoneApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string id } box || !_config.PhoneApps.TryGetValue(id, out var app)) return;
        app.Muted = box.IsChecked != true;
        _config.Save();
    }

    private async void PhoneNotesPair_Click(object sender, RoutedEventArgs e)
    {
        var error = await App.Current.PairPhoneNotificationsAsync(code =>
        {
            Activate();
            return MessageBox.Show(this, $"Czy iPhone pokazuje ten sam kod?\n\n{code}\n\nStuknij też „Paruj” na iPhonie.",
                "Połącz iPhone'a", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        });
        if (!IsLoaded) return;
        if (error is null) ShowToast("iPhone połączony przez Bluetooth");
        else MessageBox.Show(this, error, "Połącz iPhone'a", MessageBoxButton.OK, MessageBoxImage.Information);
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

    // ---------------------------------------------------------------- scena z telefonem (lewa strona)

    private void RefreshScene(bool connected)
    {
        var app = App.Current;
        bool paired = _config.PairedDeviceName is not null;
        DeviceName.Text = _config.PairedDeviceName ?? "Brak telefonu";
        PhoneStatus.Text = !paired ? "Nie sparowano" : connected ? "Połączono" : "Niepołączono";
        PhoneStatus.Foreground = (Brush)FindResource(paired ? "InkBrush" : "WarningBrush");
        SetConn(ConnWifi, connected && !app.PhoneOverCable, "Wi-Fi: połączone", "Wi-Fi: niepołączone");
        SetConn(ConnUsb, connected && app.PhoneOverCable, "Kabel USB: podłączony", "Kabel USB: niepodłączony");
        SetConn(ConnBt, app.PhoneNotifications.State == PhoneLinkState.Connected, "Bluetooth: połączony", "Bluetooth: niepołączony");
        bool bluetooth = app.PhoneNotifications.State == PhoneLinkState.Connected;
        if (!paired) Phone.SetOffline(true, false, "Sparuj iPhone'a", "Kliknij, aby pokazać kod QR");
        else Phone.SetOffline(!connected, bluetooth);
    }

    /// <summary>Ikonka połączenia pod telefonem: pełny kolor = połączone, wyblakła = nie.</summary>
    private void SetConn(TextBlock icon, bool on, string onText, string offText)
    {
        icon.Foreground = (Brush)FindResource(on ? "SuccessBrush" : "ConnOffBrush");
        icon.Opacity = on ? 1 : 0.55;
        icon.ToolTip = on ? onText : offText;
        AutomationProperties.SetName(icon, icon.ToolTip as string);
    }

    /// <summary>Zakładka po kluczu (ikonki telefonu, menu ikony przy zegarze): today, msg, people, photo, file, clip, cam, screen, gear.</summary>
    public void ShowTab(string key)
    {
        var nav = key switch
        {
            "msg" => NavMessages,
            "people" => NavContacts,
            "photo" => NavGallery,
            "file" => NavFiles,
            "clip" => NavClipboard,
            "cam" => NavCamera,
            "screen" => NavScreen,
            "gear" => NavSettings,
            _ => NavHome,
        };
        nav.IsChecked = true;
    }

    private void SceneScreen_Click(object sender, RoutedEventArgs e) => NavScreen.IsChecked = true;

    private void OnThemeChanged() => Refresh();

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string mode }) return;
        _config.Theme = mode;
        _config.Save();
        TandemTheme.SetMode(mode);
    }

    // ---------------------------------------------------------------- menu

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (Pages is null) return; // jeszcze w InitializeComponent
        var page = sender == NavFiles ? FilesPage
                 : sender == NavGallery ? GalleryPage
                 : sender == NavContacts ? ContactsPage
                 : sender == NavMessages ? MessagesPage
                 : sender == NavCamera ? CameraPage
                 : sender == NavScreen ? ScreenPage
                 : sender == NavClipboard ? ClipboardPage
                 : sender == NavSettings ? SettingsPage
                 : (FrameworkElement)HomePage;
        foreach (FrameworkElement p in Pages.Children) p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
        if (Phone.Editing) Phone.SetEditing(false);
        _ = RefreshLatestPhotoAsync();
        UpdatePreviewActive();
        if (page == HomePage) HomePage.Activate();
        if (page == GalleryPage) GalleryPage.Activate();
        if (page == ContactsPage) ContactsPage.Activate();
        if (page == MessagesPage) MessagesPage.Activate();
        if (page == ScreenPage) RefreshScreen();
        else Phone.SetMirror(false);
        if (page == SettingsPage) _ = RefreshCacheSizeAsync();
        else if (_addressShown) SetAddressShown(false);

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

    /// <summary>Otwiera stronę Ustawienia (np. z przycisku „Ustawienia…” na stronach Pliki i Schowek).</summary>
    public void ShowSettingsPage() => NavSettings.IsChecked = true;

    /// <summary>Ustawienia na konkretnej stronie: "SetConnection", "SetNotes"…</summary>
    public void ShowSettingsPage(string section)
    {
        NavSettings.IsChecked = true;
        if (FindName("Nav" + section) is RadioButton nav) nav.IsChecked = true;
    }

    private void SettingsNav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string name } || SettingsScroll is null) return;
        foreach (var section in new[] { SetLook, SetGeneral, SetConnection, SetNotes, SetFiles, SetClipboard, SetAbout, SetCamera })
            if (section is not null) section.Visibility = section.Name == name ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.ScrollToTop();
    }

    // ---------------------------------------------------------------- zasłonięty adres IP (Ustawienia → Połączenie)

    private DispatcherTimer? _addressHideTimer;
    private bool _addressShown;

    private void AddressReveal_Click(object sender, RoutedEventArgs e) => SetAddressShown(!_addressShown);

    private void SetAddressShown(bool shown)
    {
        _addressShown = shown;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AddressBlur.BeginAnimation(System.Windows.Media.Effects.BlurEffect.RadiusProperty,
            new DoubleAnimation(shown ? 0 : 10, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        AddressRevealLabel.Text = shown ? "Ukryj" : "Pokaż";
        AddressRevealIcon.Text = shown ? "\uED1A" : "\uE7B3"; // przekreślone oko / oko
        AddressText.ToolTip = shown ? "Kliknij, aby zasłonić" : "Kliknij, aby pokazać";

        _addressHideTimer?.Stop();
        if (!shown) return;
        _addressHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _addressHideTimer.Tick -= AddressHideTick;
        _addressHideTimer.Tick += AddressHideTick;
        _addressHideTimer.Start();
    }

    private void AddressHideTick(object? sender, EventArgs e) => SetAddressShown(false);

    private void GoSettings_Click(object sender, RoutedEventArgs e) => ShowSettingsPage();

    private void GoCamera_Click(object sender, RoutedEventArgs e) => NavCamera.IsChecked = true;

    public sealed record TrayItemRow(string Key, string Glyph, string Name, bool Enabled);

    /// <summary>Ustawienia → Ogólne → Ikona przy zegarze: co jest w menu.</summary>
    private void TrayItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } box) return;
        _config.TrayItems.Remove(key);
        if (box.IsChecked == true) _config.TrayItems.Add(key);
        _config.Save();
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Config.Folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Config.Folder}\"") { UseShellExecute = true });
    }

    // ---------------------------------------------------------------- pamięć podręczna (Ustawienia → Pliki i zdjęcia)

    private static long CacheSize()
    {
        var dir = new DirectoryInfo(Config.CacheFolder);
        if (!dir.Exists) return 0;
        long total = 0;
        foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try { total += file.Length; } catch (IOException) { }
        }
        return total;
    }

    private async Task RefreshCacheSizeAsync()
    {
        long size = await Task.Run(CacheSize);
        CacheText.Text = size == 0
            ? "Pusto. Tu trafiają zdjęcia pobrane z galerii do podglądu i przeciągania."
            : $"{FormatSize(size)} – zdjęcia pobrane z galerii do podglądu i przeciągania. Można je usunąć w każdej chwili.";
        ClearCacheButton.IsEnabled = size > 0;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{Math.Max(1, bytes / 1024)} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    // ---------------------------------------------------------------- aktualizacje

    private bool _updating;

    private void OnUpdateAvailableChanged() => Dispatcher.BeginInvoke(ShowUpdateState);

    private void ShowUpdateState()
    {
        if (_updating) return;
        if (Updater.Available is { } info)
        {
            UpdateTitle.Text = $"Jest nowa wersja: Tandem {info.Version}";
            UpdateDesc.Text = $"Masz {Updater.Current}. Pobranie ~{info.Size / (1024 * 1024)} MB, potem instalator zapyta o zgodę administratora i sam uruchomi Tandem.";
            UpdateButton.Content = "Aktualizuj";
            UpdateButton.Style = (Style)FindResource("PrimaryButton");
        }
        else
        {
            UpdateTitle.Text = "Aktualizacje";
            UpdateButton.Content = "Sprawdź";
            UpdateButton.ClearValue(StyleProperty);
        }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        _updating = true;
        UpdateButton.IsEnabled = false;
        try
        {
            var info = Updater.Available;
            if (info is null)
            {
                UpdateDesc.Text = "Sprawdzam…";
                info = await Updater.CheckAsync();
                if (info is null)
                {
                    UpdateDesc.Text = $"Masz najnowszą wersję ({Updater.Current}).";
                    return;
                }
                _updating = false;
                ShowUpdateState();
                return; // drugi klik („Aktualizuj”) pobiera
            }

            UpdateTitle.Text = $"Pobieram Tandem {info.Version}…";
            UpdateDesc.Text = "Możesz dalej korzystać z Tandem.";
            UpdateBar.Value = 0;
            UpdateBar.Visibility = Visibility.Visible;
            var progress = new Progress<double>(p =>
            {
                UpdateBar.Value = p;
                UpdateDesc.Text = $"{Math.Round(p * 100)}% z ~{info.Size / (1024 * 1024)} MB";
            });
            var path = await Updater.DownloadAsync(info, progress);
            UpdateTitle.Text = "Instaluję…";
            UpdateDesc.Text = "Potwierdź w oknie administratora. Tandem zamknie się na chwilę i wróci sam.";
            if (!Updater.RunInstaller(path, _config.AutoStart))
            {
                UpdateTitle.Text = $"Tandem {info.Version} jest pobrany";
                UpdateDesc.Text = "Aktualizacja wymaga zgody administratora. Kliknij „Aktualizuj”, aby spróbować ponownie.";
            }
        }
        catch (Exception ex)
        {
            UpdateTitle.Text = "Nie udało się zaktualizować";
            UpdateDesc.Text = ex is System.Net.Http.HttpRequestException or TaskCanceledException
                ? "Brak połączenia z GitHubem. Sprawdź internet i spróbuj ponownie."
                : ex.Message;
        }
        finally
        {
            _updating = false;
            UpdateButton.IsEnabled = true;
            UpdateBar.Visibility = Visibility.Collapsed;
            if (Updater.Available is not null) { UpdateButton.Content = "Aktualizuj"; UpdateButton.Style = (Style)FindResource("PrimaryButton"); }
        }
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        ClearCacheButton.IsEnabled = false;
        int skipped = await Task.Run(() =>
        {
            int locked = 0;
            var dir = new DirectoryInfo(Config.CacheFolder);
            if (!dir.Exists) return 0;
            foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try { file.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { locked++; }
            }
            return locked;
        });
        await RefreshCacheSizeAsync();
        ShowToast(skipped == 0 ? "Wyczyszczono pamięć podręczną" : $"Wyczyszczono – {skipped} plików jest w użyciu");
    }
    private void SendFiles_Click(object sender, RoutedEventArgs e) => App.Current.PickFilesToSend();

    // Pliki → upuszczanie na kartę „Z komputera na iPhone'a”
    private void SendDrop_DragOver(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        SendDropBorder.Stroke = (Brush)FindResource(files ? "InkBrush" : "LineControlBrush");
        SendDrop.Background = files ? (Brush)FindResource("BgControlBrush") : Brushes.Transparent;
        e.Handled = true;
    }

    private void SendDrop_DragLeave(object sender, DragEventArgs e)
    {
        SendDropBorder.Stroke = (Brush)FindResource("LineControlBrush");
        SendDrop.Background = Brushes.Transparent;
    }

    private void SendDrop_Drop(object sender, DragEventArgs e)
    {
        SendDrop_DragLeave(sender, e);
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0) App.Current.SendFiles(paths);
    }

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
        App.Current.ResetPairing(); // zamyka też to okno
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

    private void AskReceive_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AskBeforeReceive = ((CheckBox)sender).IsChecked == true;
        _config.Save();
    }

    private void PcScreen_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.PcScreen = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        if (!_config.PcScreen) App.Current.PcScreen.Disconnect();
    }

    private void Clipboard_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ShareClipboard = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        Refresh();
    }

    private void AutoApply_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AutoApplyPhoneClipboard = ((CheckBox)sender).IsChecked == true;
        _config.Save();
        Refresh();
    }

    private void LiveMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string mode }) return;
        _config.LivePhotoMode = mode;
        _config.Save();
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
        if (IsLoaded) HomePage.Reload();
        var rows = App.Current.ClipboardHistory.Snapshot()
            .OrderByDescending(e => e.Pinned) // przypięte na górze, reszta od najnowszych
            .Select(e => new ClipRow(e, this)).ToList();
        PinnedList.ItemsSource = rows.Where(r => r.Entry.Pinned).ToList();
        PinnedSection.Visibility = rows.Any(r => r.Entry.Pinned) ? Visibility.Visible : Visibility.Collapsed;
        ClipsList.ItemsSource = rows.Where(r => !r.Entry.Pinned).ToList();
        ClipsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearClipsButton.IsEnabled = rows.Any(r => !r.Entry.Pinned);
    }

    private static ClipboardEntry EntryOf(object sender) => ((ClipRow)((FrameworkElement)sender).Tag).Entry;

    private void ClipRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) is not null) return; // klik w przycisk wiersza
        CopyClip_Click(sender, e);
    }

    private void CopyClip_Click(object sender, RoutedEventArgs e) => CopyClip(EntryOf(sender));

    public void CopyClip(ClipboardEntry entry)
    {
        if (entry.ImagePath is { } path)
        {
            if (App.Current.Clipboard?.CopyImage(path) != true)
            {
                ShowToast("Tego obrazu już nie ma");
                return;
            }
        }
        else ClipboardService.Copy(entry.Text);
        ShowToast("Skopiowano do schowka");
    }

    /// <summary>Wymusza wpis w schowku iPhone'a – od razu albo, bez połączenia, zaraz po nim.</summary>
    private async void SendClip_Click(object sender, RoutedEventArgs e)
    {
        var entry = EntryOf(sender);
        var link = App.Current.PhoneLink;
        if (!link.Connected)
        {
            if (!_config.ShareClipboard)
            {
                ShowToast("Otwórz Tandem na iPhonie");
                return;
            }
            App.Current.Clipboard?.Offer(entry);
            ShowToast("Trafi do schowka iPhone'a, gdy się połączy");
            return;
        }
        try
        {
            var args = new System.Text.Json.Nodes.JsonObject { ["entryId"] = entry.Id, ["kind"] = entry.Kind };
            if (!entry.IsImage) args["text"] = entry.Text;
            var result = await link.RequestAsync("clipboard.set", args, TimeSpan.FromSeconds(20));
            // Tandem na iPhonie w tle: iOS nie daje wtedy ruszyć schowka, więc wpis czeka na otwarcie aplikacji.
            bool waiting = result.ValueKind == System.Text.Json.JsonValueKind.Object && result.TryGetProperty("pending", out var p) && p.GetBoolean();
            bool noted = waiting && result.TryGetProperty("noted", out var n) && n.GetBoolean();
            ShowToast(!waiting ? "Jest w schowku iPhone'a"
                : noted ? "Stuknij powiadomienie na iPhonie, aby wkleić" : "Otwórz Tandem na iPhonie – wpis trafi wtedy do schowka");
        }
        catch (PhoneLinkException ex)
        {
            ShowToast(ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie" : ex.Message);
        }
    }

    private void PinClip_Click(object sender, RoutedEventArgs e) => App.Current.ClipboardHistory.TogglePin(EntryOf(sender).Id);
    private void RemoveClip_Click(object sender, RoutedEventArgs e)
    {
        // Wiersz znika od razu (zapis na dysk i odświeżenie listy idą potem) – szybkie klikanie nie trafia w kolejny wpis.
        var entry = EntryOf(sender);
        if (sender is FrameworkElement { IsEnabled: true } button) button.IsEnabled = false;
        PinnedList.ItemsSource = (PinnedList.ItemsSource as IEnumerable<ClipRow>)?.Where(r => r.Entry.Id != entry.Id).ToList();
        ClipsList.ItemsSource = (ClipsList.ItemsSource as IEnumerable<ClipRow>)?.Where(r => r.Entry.Id != entry.Id).ToList();
        App.Current.ClipboardHistory.Remove(entry.Id);
    }
    private void ClearClips_Click(object sender, RoutedEventArgs e) => App.Current.ClipboardHistory.ClearUnpinned();

    public sealed class ClipRow(ClipboardEntry entry, FrameworkElement owner)
    {
        public ClipboardEntry Entry { get; } = entry;
        /// <summary>Do 400 znaków i bez pustych linii – wiersz ma max 3 linie.</summary>
        public string Text { get; } = entry.IsImage ? "" : Shorten(entry.Text);
        public Visibility TextVisibility => Entry.IsImage ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ImageVisibility => Entry.IsImage ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>Podgląd obrazu (zmniejszony przy wczytaniu – historia może mieć wiele zrzutów ekranu).</summary>
        public ImageSource? Image { get; } = entry.ImagePath is { } p ? LoadPreview(p) : null;
        public string SourceGlyph => Entry.Source == "phone" ? "\uE8EA" : "\uE7F8"; // telefon / laptop
        public string Detail => (Entry.Source == "phone" ? "Z iPhone'a" : Entry.OnPhone ? "Z komputera · iPhone pobrał" : "Z komputera")
                                + (Entry.IsImage ? " · obraz" : "") + " · " + When(Entry.At);

        /// <summary>Podglądy obrazów raz wczytane – odświeżenie listy (np. po usunięciu) nie dekoduje ich od nowa.</summary>
        private static readonly Dictionary<string, ImageSource> Previews = [];

        private static ImageSource? LoadPreview(string path)
        {
            if (Previews.TryGetValue(path, out var cached)) return cached;
            var image = LoadPreviewFromDisk(path);
            if (image is not null)
            {
                if (Previews.Count > 200) Previews.Clear();
                Previews[path] = image;
            }
            return image;
        }

        private static ImageSource? LoadPreviewFromDisk(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.DecodePixelHeight = 240;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException
                                           or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }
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
        if (IsLoaded) HomePage.Reload();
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
        public Brush DirectionBrush => Entry.Direction == "in" ? (Brush)_owner.FindResource("SuccessBrush") : new SolidColorBrush(Color.FromRgb(0x2F, 0x7F, 0xE0));
        public string Time => When(Entry.At);
        public string Detail => (Entry.Direction == "in" ? "Z iPhone'a" : "Na iPhone'a") + " · " + FormatSize(Entry.Size);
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
    internal void ShowToast(string text)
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

    // ---------------------------------------------------------------- kamera: podgląd i ustawienia

    private void OnPhoneCameraState() => Dispatcher.BeginInvoke(RefreshCamera);

    /// <summary>Podgląd działa tylko, gdy jest włączony, strona Kamera jest na wierzchu, a okno nie jest zminimalizowane.</summary>
    private void UpdatePreviewActive()
    {
        if (App.Current.CameraLink is not { } link) return;
        link.PreviewActive = PreviewToggle.IsChecked == true && CameraPage.Visibility == Visibility.Visible
                             && IsVisible && WindowState != WindowState.Minimized;
        if (link.PreviewActive) App.Current.WakePhoneCamera();
        RefreshCamera();
    }

    private void Preview_Changed(object sender, RoutedEventArgs e) => UpdatePreviewActive();

    private void PreviewOn_Click(object sender, RoutedEventArgs e) => PreviewToggle.IsChecked = true;

    /// <summary>Klatka od dekodera (jego wątek) – rysujemy w oknie i oddajemy bufor.</summary>
    private void OnPreviewFrame(byte[] bgra)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                _previewBitmap ??= new WriteableBitmap(PreviewConverter.Width, PreviewConverter.Height, 96, 96, PixelFormats.Bgr32, null);
                _previewBitmap.WritePixels(new Int32Rect(0, 0, PreviewConverter.Width, PreviewConverter.Height),
                    bgra, PreviewConverter.Width * 4, 0);
                if (PreviewImage.Source != _previewBitmap) PreviewImage.Source = _previewBitmap;
            }
            finally
            {
                App.Current.CameraLink?.PreviewConsumed();
            }
        });
    }

    /// <summary>Kliknięcie w podgląd: ostrość i ekspozycja w tym miejscu (jak stuknięcie w Aparacie).</summary>
    private void Preview_Click(object sender, MouseButtonEventArgs e)
    {
        if (PreviewImage.ActualWidth < 1 || PreviewImage.ActualHeight < 1) return;
        var p = e.GetPosition(PreviewImage);
        double x = Math.Clamp(p.X / PreviewImage.ActualWidth, 0, 1), y = Math.Clamp(p.Y / PreviewImage.ActualHeight, 0, 1);
        App.Current.CameraLink?.Focus(x, y);
        if (_cam is { Locked: true })
        {
            _cam.Locked = false; // iPhone sam zdejmuje blokadę przy ustawianiu ostrości
            _camLoading = true;
            LockBox.IsChecked = false;
            _camLoading = false;
        }

        var at = e.GetPosition(PreviewArea);
        Canvas.SetLeft(FocusRing, at.X - FocusRing.Width / 2);
        Canvas.SetTop(FocusRing, at.Y - FocusRing.Height / 2);
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1200))));
        FocusRing.BeginAnimation(OpacityProperty, fade);
        var scale = new ScaleTransform(1.3, 1.3, FocusRing.Width / 2, FocusRing.Height / 2);
        FocusRing.RenderTransform = scale;
        var shrink = new DoubleAnimation(1.3, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
    }

    private void RefreshCamera()
    {
        var link = App.Current.CameraLink;
        var state = link?.PhoneState;
        bool connected = state is not null;
        bool previewOn = link?.PreviewActive == true;
        bool live = state?.Stats.Live == true;

        // Podgląd: plansza zamiast obrazu, dopóki nie ma klatek.
        bool showImage = connected && previewOn && live && _previewBitmap is not null;
        PreviewImage.Visibility = showImage ? Visibility.Visible : Visibility.Hidden;
        PreviewOverlay.Visibility = showImage ? Visibility.Collapsed : Visibility.Visible;
        PreviewOnButton.Visibility = Visibility.Collapsed;
        if (App.Current.Camera.DecoderLibrary == IntPtr.Zero)
            SetOverlay("\uE722", "Kamera nie jest gotowa", "Zainstaluj Tandem ponownie instalatorem – podgląd korzysta z Tandem Camera.");
        else if (!connected)
            SetOverlay("\uE8EA", "iPhone niepodłączony", "Otwórz Tandem na iPhonie i przejdź do karty Kamera.");
        else if (PreviewToggle.IsChecked != true)
        {
            SetOverlay("\uE714", "Podgląd jest wyłączony", "Włączenie obudzi aparat iPhone'a, nawet gdy żadna aplikacja nie używa kamery.");
            PreviewOnButton.Visibility = Visibility.Visible;
        }
        else if (!live || _previewBitmap is null)
            SetOverlay("\uE895", "Czekam na obraz…", "iPhone włącza aparat.");

        // Statystyki
        if (connected && live)
        {
            var st = state!.Stats;
            CameraStatsText.Text = $"Na żywo · {st.Width}×{st.Height} · {st.Fps:0} kl./s · {st.Megabits:0.0} Mb/s"
                                   + (previewOn ? " · kliknij w obraz, aby ustawić ostrość" : "");
        }
        else if (connected)
            CameraStatsText.Text = "Aparat śpi – włączy się, gdy aplikacja użyje kamery albo włączysz podgląd.";
        else
            CameraStatsText.Text = "Brak połączenia z kamerą iPhone'a.";
        CameraHotText.Visibility = connected && live && state!.Stats.Hot ? Visibility.Visible : Visibility.Collapsed;

        // Opisy trybu „Auto” – co teraz wybrała aplikacja.
        var consumer = App.Current.Camera.InUse ? App.Current.Camera.ConsumerFormat : null;
        ResDesc.Text = consumer is { } c
            ? $"Auto = tyle, ile chce aplikacja – teraz {c.Width}×{c.Height}."
            : "Auto = tyle, ile chce aplikacja (zwykle 1080p). 720p oszczędza baterię.";
        FpsDesc.Text = consumer is { } c2
            ? $"Auto = tyle, ile chce aplikacja – teraz {c2.Fps} kl./s."
            : "60 kl./s jest płynniej, ale telefon bardziej się grzeje.";

        // Sterowanie
        CameraControlsPanel.IsEnabled = connected;
        CameraControlsHint.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (!connected)
        {
            _cam = null;
            return;
        }
        if (_camSendTimer.IsEnabled || Mouse.Captured is System.Windows.Controls.Primitives.Thumb) return; // użytkownik właśnie coś zmienia – nie nadpisujemy

        _cam = state!.Settings.Clone();
        var info = state.Info;
        _camLoading = true;
        try
        {
            Check(new[] { ResAuto, Res720, Res1080 }, _cam.Resolution);
            Check(new[] { FpsAuto, Fps24, Fps30, Fps60 }, _cam.Fps.ToString());
            Check(new[] { QLow, QMedium, QHigh, QMax }, _cam.Quality);

            var lensKey = string.Join(",", info.Lenses.Select(l => l.Id + ":" + l.Label));
            if (lensKey != _lensKey)
            {
                _lensKey = lensKey;
                LensPanel.Children.Clear();
                foreach (var lens in info.Lenses)
                {
                    var rb = new RadioButton { GroupName = "Lens", Content = lens.Label, Tag = lens.Id, Style = (Style)FindResource("Segment") };
                    rb.Checked += Lens_Checked;
                    LensPanel.Children.Add(rb);
                }
            }
            Check(LensPanel.Children.OfType<RadioButton>(), _cam.Lens);

            ZoomSlider.Maximum = Math.Max(1.01, info.MaxZoom);
            ZoomSlider.Value = _cam.Zoom;
            ExposureSlider.Minimum = Math.Max(-2, info.MinBias);
            ExposureSlider.Maximum = Math.Min(2, info.MaxBias);
            ExposureSlider.Value = _cam.ExposureBias;
            TorchRow.Visibility = info.HasTorch ? Visibility.Visible : Visibility.Collapsed;
            TorchSlider.Value = _cam.Torch;
            LockBox.IsChecked = _cam.Locked;
            MirrorBox.IsChecked = _cam.Mirrored;
            StabilizationBox.IsChecked = _cam.Stabilization;
            UpdateSliderLabels();
        }
        finally
        {
            _camLoading = false;
        }

        void SetOverlay(string glyph, string title, string text)
        {
            PreviewOverlayIcon.Text = glyph;
            PreviewOverlayTitle.Text = title;
            PreviewOverlayText.Text = text;
        }
    }

    private static void Check(IEnumerable<RadioButton> buttons, string value)
    {
        foreach (var b in buttons) b.IsChecked = (string)b.Tag == value;
    }

    private void UpdateSliderLabels()
    {
        ZoomText.Text = $"{ZoomSlider.Value:0.0}×";
        ExposureText.Text = $"{ExposureSlider.Value:+0.0;-0.0;0.0}";
        TorchText.Text = TorchSlider.Value < 0.03 ? "wył." : $"{TorchSlider.Value * 100:0}%";
    }

    /// <summary>Zmiana z okna: od razu w kopii, do telefonu z lekkim opóźnieniem (suwaki nie zalewają sieci).</summary>
    private void ChangeCamera(Action<PhoneCameraSettings> change, bool immediate = true)
    {
        if (_camLoading || _cam is null) return;
        change(_cam);
        _camSendTimer.Stop();
        if (immediate) App.Current.CameraLink?.SendSettings(_cam);
        else _camSendTimer.Start();
    }

    private void Res_Checked(object sender, RoutedEventArgs e) => ChangeCamera(c => c.Resolution = (string)((FrameworkElement)sender).Tag);
    private void Fps_Checked(object sender, RoutedEventArgs e) => ChangeCamera(c => c.Fps = int.Parse((string)((FrameworkElement)sender).Tag));
    private void Quality_Checked(object sender, RoutedEventArgs e) => ChangeCamera(c => c.Quality = (string)((FrameworkElement)sender).Tag);

    private void Lens_Checked(object sender, RoutedEventArgs e)
    {
        ChangeCamera(c => { c.Lens = (string)((FrameworkElement)sender).Tag; c.Zoom = 1; });
        if (!_camLoading)
        {
            _camLoading = true;
            ZoomSlider.Value = 1;
            _camLoading = false;
            UpdateSliderLabels();
        }
    }

    private void CameraSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ZoomText is null || TorchText is null) return; // jeszcze w InitializeComponent
        UpdateSliderLabels();
        if (sender == ZoomSlider) ChangeCamera(c => c.Zoom = Math.Round(ZoomSlider.Value, 2), immediate: false);
        else if (sender == ExposureSlider) ChangeCamera(c => c.ExposureBias = Math.Round(ExposureSlider.Value, 1), immediate: false);
        else if (sender == TorchSlider) ChangeCamera(c => c.Torch = TorchSlider.Value < 0.03 ? 0 : Math.Round(TorchSlider.Value, 2), immediate: false);
    }

    private void CameraToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ((CheckBox)sender).IsChecked == true;
        if (sender == LockBox) ChangeCamera(c => c.Locked = on);
        else if (sender == MirrorBox) ChangeCamera(c => c.Mirrored = on);
        else if (sender == StabilizationBox) ChangeCamera(c => c.Stabilization = on);
    }
}
