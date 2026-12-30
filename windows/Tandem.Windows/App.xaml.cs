using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Tandem;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private Forms.NotifyIcon? _tray;
    private Action? _balloonClick;
    private Server? _server;

    /// <summary>iPhone łączy się po kablu USB (hotspot), a nie przez Wi-Fi.</summary>
    public bool PhoneOverCable => _server?.PhoneOverCable == true;
    private ClipboardService? _clipboard;
    private PairWindow? _pairWindow;
    private SettingsWindow? _settingsWindow;
    public VirtualCamera Camera { get; } = new();
    public CameraLink CameraLink { get; private set; } = null!;
    public PhoneLink PhoneLink { get; } = new();
    /// <summary>Ekran komputera pokazywany i sterowany na iPhonie.</summary>
    public Tandem.PcScreen.PcScreenLink PcScreen { get; } = new();
    private long _pcScreenAnnounced = long.MinValue / 2;
    /// <summary>Powiadomienia innych aplikacji z iPhone'a (Bluetooth).</summary>
    public Tandem.Bluetooth.PhoneNotifications PhoneNotifications { get; } = new();
    private readonly Tandem.Bluetooth.PhoneToasts _phoneToasts = new();

    /// <summary>SMS-y z iPhone'a (Bluetooth) i ich historia na PC.</summary>
    private readonly Tandem.Bluetooth.PhoneMessages _phoneMessages = new();
    private MessageStore? _messageStore;
    public MessageStore MessageStore => _messageStore ??= new MessageStore();
    private ContactBook? _contactBook;
    /// <summary>Kontakty zapamiętane na PC – podpowiedzi i nazwy w Wiadomościach.</summary>
    public ContactBook ContactBook => _contactBook ??= new ContactBook();
    private bool _contactsLoading;
    public string MessagesStatus { get; private set; } = "";
    public bool MessagesRefreshing { get; private set; }
    private bool _messagesAgain;
    private const string MessagesAppId = "com.apple.MobileSMS";
    /// <summary>Klonowanie ekranu iPhone'a (AirPlay) – strona „Ekran” i okno „Ekran iPhone'a”.</summary>
    public Tandem.AirPlay.ScreenMirroring Screen { get; private set; } = null!;
    private ScreenWindow? _screenWindow;
    /// <summary>Schowek Windowsa (null przed startem).</summary>
    public ClipboardService? Clipboard => _clipboard;

    // Pliki z telefonu zbieramy przez chwilę, żeby przy 10 zdjęciach pokazać jedno powiadomienie.
    private readonly List<string> _receivedBatch = [];
    private DispatcherTimer? _receivedTimer;

    public Config Config { get; private set; } = null!;
    public ClipboardHistory ClipboardHistory { get; } = new();
    public TransferHistory TransferHistory { get; } = new();
    public Outbox Outbox { get; private set; } = null!;

    public static new App Current => (App)Application.Current;

#if DEBUG
    /// <summary>
    /// Tylko wersja deweloperska z przykładowymi danymi (TANDEM_DATA_DIR): sam wygląd, obok zainstalowanego Tandem –
    /// bez serwera, kamery, AirPlay, Bluetooth, schowka i wpisów w Windowsie, żeby mu nie przeszkadzać.
    /// </summary>
    private static readonly bool LookOnly = Environment.GetEnvironmentVariable("TANDEM_DATA_DIR") is { Length: > 0 };
#else
    private const bool LookOnly = false;
#endif
#if DEBUG
    /// <summary>Test rozłączania (LookShots): zdarzenia serwera jak w zwykłym Tandem.</summary>
    internal void WireForTest(Server server)
    {
        WireShared(server);
        server.DeviceHello += name => Dispatcher.Invoke(() => OnDeviceHello(name));
        server.DeviceUnpaired += () => Dispatcher.BeginInvoke(OnDeviceUnpaired);
    }
#endif
    /// <summary>Zdarzenia serwera potrzebne też w testach wersji deweloperskiej.</summary>
    private void WireShared(Server server)
    {
        server.ScreenHandler = PcScreen.HandleAsync;
        server.SettingsChanged += () => Dispatcher.BeginInvoke(() => _settingsWindow?.Refresh());
        server.Gate.Ask = (request, cancel) => Dispatcher.InvokeAsync(() => AskReceiveAsync(request, cancel)).Task.Unwrap();
    }

    private async Task<bool?> AskReceiveAsync(ReceiveRequest request, CancellationToken cancel)
    {
        var device = Config.PairedDeviceName ?? "iPhone";
        if (!LookOnly)
        {
            try { return await ReceiveToast.AskAsync(device, request, cancel); }
            catch (NotSupportedException) { /* powiadomienia wyłączone w Windowsie – pytamy własnym okienkiem */ }
        }
        return await ReceivePrompt.AskAsync(device, request, cancel, HideInTests);
    }

    /// <summary>Ktoś patrzy na ten ekran przez iPhone'a – mówimy o tym (najwyżej raz na 10 minut, żeby nie przeszkadzać).</summary>
    private void OnPcScreenActive(bool active)
    {
        if (_tray is not null) _tray.Text = active ? "Tandem – iPhone pokazuje ten ekran" : "Tandem";
        if (!active || Environment.TickCount64 - _pcScreenAnnounced < 600_000) return;
        _pcScreenAnnounced = Environment.TickCount64;
        ShowBalloon("iPhone pokazuje ten ekran", "Możesz nim sterować z telefonu. Wyłączysz to w Ustawieniach → Połączenie.");
    }

    private static string TestSuffix => LookOnly ? ".Test" : "";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool background = e.Args.Contains(WindowsShell.BackgroundArg);
        var filesToSend = ParseSendArgs(e.Args);

        _singleInstance = new Mutex(true, "Tandem.SingleInstance" + TestSuffix, out bool isFirst);
        if (!isFirst)
        {
            // Tandem już działa - przekazujemy mu pliki z "Wyślij do" i kończymy.
            if (filesToSend is not null) await ForwardToRunningInstance(filesToSend);
            else if (!background) SignalRunningInstance();
            Shutdown();
            return;
        }
        ListenForShowRequests();
        SliderDrag.Register();
        Config = Config.Load();
        Tandem.Theme.TandemTheme.Apply(this, Config.Theme);
        Outbox = new Outbox();
        if (!LookOnly) ApplyAutoStart();
        if (!LookOnly) try { WindowsShell.EnsureSendToShortcut(); } catch { /* menu "Wyślij do" to dodatek */ }
        if (!LookOnly) CreateTray();

#if DEBUG
        if (LookOnly)
        {
            CameraLink = new CameraLink(Camera);
            Screen = new Tandem.AirPlay.ScreenMirroring(Config, Dispatcher);
            if (Environment.GetEnvironmentVariable("TANDEM_SHOTS") is { Length: > 0 } shots) await LookShots.RunAsync(this, shots);
            else
            {
                // Podgląd obok zainstalowanego Tandem: bez ikony przy zegarze, więc zamknięcie okna kończy program.
                ShowSettingsWindow();
                if (_settingsWindow is { } preview) preview.Closed += (_, _) => Shutdown();
            }
            return;
        }
#endif

        _clipboard = new ClipboardService();
        _clipboard.Restore(ClipboardHistory.Snapshot().MaxBy(e => e.At));
        _clipboard.ReceivedFromPhone += OnClipboardFromPhone;
        _clipboard.CopiedOnPc += item =>
        {
            // Do wspólnej historii trafia tylko to, co PC udostępnia telefonowi.
            if (Config.ShareClipboard) ClipboardHistory.Add(item);
        };
        ClipboardHistory.Changed += () =>
        {
            Dispatcher.BeginInvoke(() => _settingsWindow?.RefreshClipboardHistory());
            NotifyPhoneHistory();
        };
        TransferHistory.Changed += () =>
        {
            Dispatcher.BeginInvoke(() => _settingsWindow?.RefreshTransfers());
            NotifyPhoneHistory();
        };

        CameraLink = new CameraLink(Camera);
        CameraLink.PhoneConnectionChanged += _ => Dispatcher.Invoke(() => _settingsWindow?.Refresh());
        _server = new Server(Config, _clipboard, Outbox, Dispatcher, ClipboardHistory, TransferHistory) { CameraHandler = CameraLink.HandleAsync, LinkHandler = PhoneLink.HandleAsync };
        PhoneLink.ConnectionChanged += () =>
        {
            Dispatcher.BeginInvoke(() => _settingsWindow?.Refresh());
            TellPhoneBluetooth();
            if (Camera.InUse || CameraLink.PreviewActive) WakePhoneCamera();
        };
        Camera.InUseChanged += inUse => { if (inUse) WakePhoneCamera(); };
        WireShared(_server);
        PcScreen.ActiveChanged += active => Dispatcher.BeginInvoke(() => OnPcScreenActive(active));
        _server.DeviceHello += name => Dispatcher.Invoke(() => OnDeviceHello(name));
        _server.DeviceUnpaired += () => Dispatcher.BeginInvoke(OnDeviceUnpaired);
        _server.FileReceived += (path, quiet) => Dispatcher.Invoke(() => OnFileReceived(path, quiet));
        _server.OutboxAdded += added => Dispatcher.Invoke(() => AnnounceOutbox(added));
        _server.ClipboardFetched += ClipboardHistory.MarkOnPhone;
        _server.OutboxDelivered += TransferHistory.MarkDelivered;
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

        Camera.InUseChanged += inUse => Dispatcher.Invoke(() => OnCameraInUseChanged(inUse));
        await Camera.StartAsync();

        Screen = new Tandem.AirPlay.ScreenMirroring(Config, Dispatcher);
        Screen.StateChanged += () => _settingsWindow?.RefreshScreen();
        Screen.FrameChanged += () => _settingsWindow?.OnScreenFrameChanged();
        Screen.MirroringStarted += () =>
        {
            if (Config.ScreenOpenWindow) ShowScreenWindow();
        };
        Screen.Start();
        PhoneNotifications.StateChanged += () =>
        {
            TellPhoneBluetooth();
            Dispatcher.BeginInvoke(() => _settingsWindow?.RefreshPhoneNotifications());
        };
        PhoneNotifications.Recovered += id => Dispatcher.BeginInvoke(() =>
        {
            if (Config.PairedDeviceName is null) return; // w międzyczasie rozłączono
            Config.PhoneBluetoothId = id;
            Config.Save();
        });
        PhoneNotifications.Added += n => Dispatcher.BeginInvoke(() => OnPhoneNotification(n));
        // Też przez wątek okna, żeby „usunięto” nigdy nie wyprzedziło „pokaż”.
        PhoneNotifications.Removed += uid => Dispatcher.BeginInvoke(() => _phoneToasts.Remove(uid));
        _phoneToasts.Clicked += n => Dispatcher.BeginInvoke(() =>
        {
            if (n.AppId != MessagesAppId || !Config.PhoneMessages) return;
            ShowSettingsWindow();
            _settingsWindow?.ShowMessages(n.Title);
        });
        _phoneToasts.ActionClicked += (uid, answer) => _ = AnswerCallAsync(uid, answer);
        ApplyPhoneNotifications();
        _settingsWindow?.Refresh();
        _ = CheckUpdatesLoopAsync();

        if (filesToSend is not null)
        {
            AnnounceOutbox(Outbox.Add(filesToSend));
        }
        else if (Config.PairedDeviceName is null)
        {
            if (background) ShowBalloon("Tandem działa", "Kliknij dwukrotnie ikonę Tandem, aby sparować iPhone'a.");
            else ShowPairWindow();
        }
        else if (!Config.SecurePaired)
        {
            // Aktualizacja z wersji bez szyfrowania: stary iPhone już się nie połączy – trzeba zeskanować nowy kod.
            ShowBalloon("Sparuj iPhone'a ponownie", "Tandem szyfruje teraz połączenie. Zaktualizuj aplikację na iPhonie i zeskanuj nowy kod QR.");
            ShowPairWindow();
        }
        else if (!background)
        {
            // Uruchomienie ręczne (skrót, menu Start, „Uruchom Tandem” w instalatorze) – pokaż okno.
            // Autostart z Windowsem ma --background i zostaje po cichu w zasobniku.
            ShowSettingsWindow();
        }
    }

    /// <summary>Co 12 godzin (pierwszy raz minutę po starcie) sprawdza, czy na GitHubie jest nowa wersja.</summary>
    private async Task CheckUpdatesLoopAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        while (true)
        {
            try
            {
                if (await Updater.CheckAsync() is { } info && Config.UpdateAnnounced != info.Version.ToString())
                {
                    Config.UpdateAnnounced = info.Version.ToString();
                    Config.Save();
                    ShowBalloon($"Jest Tandem {info.Version}", "Ustawienia → O programie → Aktualizuj.");
                }
            }
            catch
            {
                // Brak internetu albo GitHub nie odpowiada – spróbujemy później.
            }
            await Task.Delay(TimeSpan.FromHours(12));
        }
    }

    /// <summary>Okno „Ekran iPhone'a” (jedno) – do udostępnienia w Discordzie.</summary>
    public void ShowScreenWindow()
    {
        if (_screenWindow is null)
        {
            _screenWindow = new ScreenWindow();
            _screenWindow.Closed += (_, _) => _screenWindow = null;
            _screenWindow.Show();
        }
        else
        {
            if (_screenWindow.WindowState == WindowState.Minimized) _screenWindow.WindowState = WindowState.Normal;
            _screenWindow.Activate();
        }
    }

    /// <summary>Tandem.exe --send plik1 plik2 ... → lista plików (null = brak --send).</summary>
    private static List<string>? ParseSendArgs(string[] args)
    {
        int i = Array.IndexOf(args, WindowsShell.SendArg);
        return i < 0 ? null : args.Skip(i + 1).ToList();
    }

    // --- Drugie uruchomienie (np. skrót z pulpitu, gdy Tandem już działa) otwiera okno działającej instancji ---

    private static readonly string ShowEventName = "Tandem.ShowWindow" + TestSuffix;
    private EventWaitHandle? _showEvent;

    private void ListenForShowRequests()
    {
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var thread = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(() =>
                {
                    if (Config.PairedDeviceName is null) ShowPairWindow();
                    else ShowSettingsWindow();
                });
        }) { IsBackground = true, Name = "Tandem show requests" };
        thread.Start();
    }

    private static void SignalRunningInstance()
    {
        // Ten proces uruchomił użytkownik, więc może oddać prawo do wysunięcia okna na wierzch.
        AllowSetForegroundWindow(-1);
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ShowEventName);
            ev.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Stara wersja Tandem bez nasłuchu – nic nie robimy.
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private static async Task ForwardToRunningInstance(List<string> files)
    {
        try
        {
            var config = Config.Load();
            // Ten sam certyfikat co serwer – sprawdzamy odcisk, żeby nie oddać tokenu komuś innemu na tym porcie.
            var expected = TlsIdentity.Fingerprint;
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && TlsIdentity.FingerprintOf(cert) == expected,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.Add(Server.TokenHeader, config.Token);
            var response = await http.PostAsJsonAsync($"https://127.0.0.1:{config.Port}/api/local/send",
                new LocalSendRequest(files));
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Nie udało się przekazać plików do Tandem.\n\n{ex.Message}", "Tandem",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CreateTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Tandem",
            Visible = true,
        };
        _tray.DoubleClick += (_, _) =>
        {
            if (Config.PairedDeviceName is null) ShowPairWindow();
            else ShowSettingsWindow();
        };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Right) ShowTrayMenu();
        };
        _tray.BalloonTipClicked += (_, _) => _balloonClick?.Invoke();
    }

    /// <summary>Menu ikony przy zegarze.</summary>
    private void ShowTrayMenu() =>
        new TrayMenu(Config, PhoneLink.Connected || CameraLink?.PhoneConnected == true, OnTrayCommand).ShowAtCursor();

    private void OnTrayCommand(string key)
    {
        switch (key)
        {
            case "send": PickFilesToSend(); break;
            case "folder": WindowsShell.OpenFolder(Config.EffectiveReceiveFolder); break;
            case "pair": ShowPairWindow(); break;
            case "exit": ExitApp(); break;
            // Bez sparowanego telefonu zakładki są puste – zostaje samo okno z kodem (ustawienia nadal dostępne).
            case not "settings" when Config.PairedDeviceName is null: ShowPairWindow(); break;
            default:
                ShowSettingsWindow();
                if (key != "open") _settingsWindow?.ShowTab(key == "settings" ? "gear" : key);
                break;
        }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream("Tandem.ico");
        return stream is null
            ? System.Drawing.SystemIcons.Application
            : new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    public void ApplyAutoStart()
    {
        try { WindowsShell.SetAutoStart(Config.AutoStart); }
        catch { /* brak dostępu do rejestru - nie blokujemy startu */ }
    }

    // --- Okna ---

    /// <summary>Zrzuty i testy wersji deweloperskiej (TANDEM_SHOTS): okna stoją poza ekranem i nie zabierają fokusu.</summary>
    private static void HideInTests(Window window)
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("TANDEM_SHOTS") is not { Length: > 0 }) return;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -20000;
        window.ShowActivated = window.ShowInTaskbar = false;
#endif
    }

    public void ShowPairWindow()
    {
        if (_pairWindow is { IsLoaded: true })
        {
            if (_pairWindow.WindowState == WindowState.Minimized) _pairWindow.WindowState = WindowState.Normal;
            _pairWindow.Activate();
            return;
        }
        _pairWindow = new PairWindow(Config);
        HideInTests(_pairWindow);
        _pairWindow.Show();
        _pairWindow.Activate();
    }

    public void ShowSettingsWindow()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(Config);
        HideInTests(_settingsWindow);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    /// <summary>
    /// Odcina obecny telefon: nowy klucz, stary kod QR przestaje działać. Okno Tandem się zamyka i zostaje samo okno z nowym kodem.
    /// </summary>
    public void ResetPairing()
    {
        // Otwarte połączenia sprawdzały klucz tylko na początku – bez tego telefon działałby dalej na starym.
        _ = PhoneLink.UnpairAsync();
        CameraLink?.DisconnectPhone();
        PcScreen.Disconnect();
        Config.Token = Config.NewToken();
        Config.PairedDeviceName = null;
        ContactBook.Clear();
        Config.PhoneBluetoothId = null;
        Config.Save();
        ApplyPhoneNotifications();
        _pairWindow?.Close();
        _pairWindow = null;
        ShowPairWindow();
        var main = _settingsWindow;
        _settingsWindow = null;
        main?.Close();
        _screenWindow?.Close();
    }

    // --- Powiadomienia iPhone'a (Bluetooth) ---

    /// <summary>iPhone sam nie wie, czy komputer odbiera przez Bluetooth – ikonka w aplikacji bierze się stąd.</summary>
    private void TellPhoneBluetooth() => PhoneLink.Notify("bluetooth",
        new System.Text.Json.Nodes.JsonObject { ["on"] = PhoneNotifications.State == Tandem.Bluetooth.PhoneNotifications.LinkState.Connected });

    public void ApplyPhoneNotifications()
    {
        // Telefon sparowany z Tandem, ale nieznany z Bluetooth: niech odnajdzie się sam.
        Guid? search = Config.PairedDeviceName is null ? null : Tandem.Bluetooth.PhoneNotifications.ServiceId(Config.Token);
        if (Config.PhoneNotifications) PhoneNotifications.Start(Config.PhoneBluetoothId, search);
        else PhoneNotifications.Stop();
    }

    /// <summary>Pierwsze połączenie Bluetooth. Zwraca powód niepowodzenia albo null, gdy się udało.</summary>
    public async Task<string?> PairPhoneNotificationsAsync(Func<string, bool> confirmCode)
    {
        var serviceId = Tandem.Bluetooth.PhoneNotifications.ServiceId(Config.Token);
        var (deviceId, error) = await PhoneNotifications.PairAsync(serviceId, async code => await Dispatcher.InvokeAsync(() => confirmCode(code)));
        if (deviceId is null) return error;
        Config.PhoneBluetoothId = deviceId;
        Config.Save();
        ApplyPhoneNotifications();
        return null;
    }

    /// <summary>Powiadomienie z iPhone'a zapamiętane dla strony Aktywność.</summary>
    public sealed record LoggedNotification(Tandem.Bluetooth.PhoneNotification Notification, DateTimeOffset At);

    /// <summary>Ostatnie powiadomienia (najnowsze pierwsze), tylko w pamięci.</summary>
    public List<LoggedNotification> RecentNotifications { get; } = [];

    private void OnPhoneNotification(Tandem.Bluetooth.PhoneNotification n)
    {
        if (!Config.PhoneNotifications) return;
        if (!Config.PhoneApps.TryGetValue(n.AppId, out var app) || app.Name != n.AppName)
        {
            Config.PhoneApps[n.AppId] = app = new PhoneApp { Name = n.AppName, Muted = app?.Muted ?? false };
            Config.Save();
            _settingsWindow?.RefreshPhoneNotifications();
        }
        if (!app.Muted)
        {
            _phoneToasts.Show(n, Config.PhoneNotificationsContent);
            // Do Aktywności (tylko w pamięci, do zamknięcia Tandem). SMS-y są tam z historii Wiadomości.
            if (n.AppId != MessagesAppId || !Config.PhoneMessages)
            {
                RecentNotifications.Insert(0, new LoggedNotification(n, DateTimeOffset.Now));
                if (RecentNotifications.Count > 50) RecentNotifications.RemoveAt(RecentNotifications.Count - 1);
                _settingsWindow?.RefreshActivity();
            }
        }
        // Nowy SMS: dopisujemy go do historii (iPhone potrzebuje chwili, zanim poda go na liście).
        if (n.AppId == MessagesAppId && Config.PhoneMessages) _ = RefreshMessagesAsync(TimeSpan.FromSeconds(1.5));
    }

    // --- SMS-y (Bluetooth) ---

    public async Task RefreshMessagesAsync(TimeSpan delay = default)
    {
        if (MessagesRefreshing)
        {
            _messagesAgain = true;
            return;
        }
        MessagesRefreshing = true;
        MessagesStatus = "Łączę z iPhone'em…";
        _settingsWindow?.RefreshMessages();
        try
        {
            do
            {
                _messagesAgain = false;
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                // Kopia listy: odczyt idzie w tle, a historię zmienia tylko wątek okna.
                var store = MessageStore;
                var known = store.Messages.ToList();
                var messages = await _phoneMessages.ReadAsync(m => MessageStore.Contains(known, m));
                store.Merge(messages);
                Tandem.Bluetooth.PhoneMessages.SaveListInfo();
            }
            while (_messagesAgain);
            MessagesStatus = $"Zaktualizowano o {DateTime.Now:HH:mm}";
        }
        catch (Tandem.Bluetooth.PhoneMessagesException ex) { MessagesStatus = ex.Message; }
        catch (Exception ex) { MessagesStatus = "Nie udało się pobrać wiadomości: " + ex.Message; }
        finally
        {
            MessagesRefreshing = false;
            _settingsWindow?.RefreshMessages();
        }
    }

    /// <summary>Dociąga kontakty z iPhone'a (Wi-Fi), najwyżej raz na uruchomienie; bez połączenia zostaje zapamiętana lista.</summary>
    public async Task RefreshContactBookAsync()
    {
        if (_contactsLoading || ContactBook.Fresh || !PhoneLink.Connected) return;
        _contactsLoading = true;
        try
        {
            var result = await PhoneLink.RequestAsync("contacts.list", timeout: TimeSpan.FromSeconds(60));
            if (System.Text.Json.JsonSerializer.Deserialize<PhoneContactList>(result, PhoneCameraState.Json) is { } list)
                ContactBook.Update(list.Items);
            _settingsWindow?.RefreshMessages();
        }
        catch (Exception ex) when (ex is PhoneLinkException or System.Text.Json.JsonException)
        {
            // Brak zgody na kontakty albo iPhone się rozłączył – spróbujemy przy następnym wejściu.
        }
        finally { _contactsLoading = false; }
    }

    public async Task SendMessageAsync(string address, string name, string text)
    {
        var message = new StoredMessage { Address = address, Name = name, Text = text, At = DateTimeOffset.Now, Outgoing = true, Status = MessageStatus.Sending };
        MessageStore.Messages.Add(message);
        MessageStore.Save();
        _settingsWindow?.RefreshMessages();
        try
        {
            await _phoneMessages.SendAsync(address, text);
            message.Status = null;
        }
        catch (Tandem.Bluetooth.PhoneMessagesException ex)
        {
            message.Status = ex.MaybeSent ? MessageStatus.Unknown : MessageStatus.Failed;
            MessagesStatus = ex.Message;
        }
        catch (Exception)
        {
            message.Status = MessageStatus.Unknown;
            MessagesStatus = "Nieoczekiwany błąd wysyłania. Sprawdź na iPhonie, czy SMS wyszedł.";
        }
        MessageStore.Save();
        _settingsWindow?.RefreshMessages();
    }

    public void UpdateMessagesBadge() => _settingsWindow?.UpdateMessagesBadge();

    private async Task AnswerCallAsync(uint uid, bool answer)
    {
        try { await PhoneNotifications.PerformAsync(uid, answer); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException)
        {
            // Połączenie już się skończyło albo iPhone wyszedł z zasięgu.
        }
    }

    // --- Zdarzenia od telefonu ---

    private void OnDeviceHello(string deviceName)
    {
        // Każde zapytanie przyszło już szyfrowanym połączeniem (serwer działa tylko po HTTPS).
        bool firstSecure = !Config.SecurePaired;
        if (Config.PairedDeviceName == deviceName && !firstSecure) return;
        Config.PairedDeviceName = deviceName;
        Config.SecurePaired = true;
        Config.Save();
        ApplyPhoneNotifications(); // nowy kod QR: Bluetooth też wraca, bez ponownego „Połącz”
        ShowBalloon("Sparowano!", $"{deviceName} jest połączony z tym komputerem.");
        bool scanned = _pairWindow is { IsLoaded: true };
        _pairWindow?.Close();
        _pairWindow = null;
        _settingsWindow?.Refresh();
        // Kod zeskanowany z okna parowania: w jego miejsce wchodzi zwykłe okno Tandem.
        if (scanned) ShowSettingsWindow();
    }

    /// <summary>Na iPhonie wybrano „Rozłącz komputer”.</summary>
    private void OnDeviceUnpaired()
    {
        if (Config.PairedDeviceName is not { } name) return;
        ResetPairing();
        ShowBalloon("iPhone rozłączony", $"{name} zakończył parowanie. Zeskanuj nowy kod QR, aby połączyć go znowu.");
    }

    private void OnClipboardFromPhone(ClipboardItem item, bool applied)
    {
        ClipboardHistory.Add(item);
        // Tylko do historii (automatyczne wklejanie wyłączone) – bez dymka, iPhone sam to pokazał.
        if (!applied) return;
        if (item.Kind == "image")
        {
            ShowBalloon("Obraz z iPhone'a w schowku", "Wklej go (Ctrl+V) w dowolnym programie.");
            return;
        }
        var text = item.Text.Trim();
        bool isLink = !text.Any(char.IsWhiteSpace)
                      && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                      && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        if (isLink)
            ShowBalloon("Link z iPhone'a — kliknij, aby otworzyć", Preview(text), () => WindowsShell.OpenUrl(text));
        else
            ShowBalloon("Skopiowano z iPhone'a", Preview(item.Text));
    }

    private void OnFileReceived(string path, bool quiet)
    {
        TransferHistory.AddReceived(path);
        if (quiet) return; // zamówione z okna (galeria) – okno samo pokazuje postęp
        _receivedBatch.Add(path);
        if (_receivedTimer is null)
        {
            _receivedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _receivedTimer.Tick += (_, _) => FlushReceived();
        }
        _receivedTimer.Stop();
        _receivedTimer.Start();
    }

    private void FlushReceived()
    {
        _receivedTimer?.Stop();
        if (_receivedBatch.Count == 0) return;
        var files = _receivedBatch.ToList();
        _receivedBatch.Clear();

        if (files.Count == 1)
        {
            var path = files[0];
            ShowBalloon("Odebrano z iPhone'a", $"{Path.GetFileName(path)} — kliknij, aby pokazać",
                () => WindowsShell.RevealFile(path));
        }
        else
        {
            var folder = Path.GetDirectoryName(files[0])!;
            ShowBalloon("Odebrano z iPhone'a", $"{FileNames.Count(files.Count)} — kliknij, aby otworzyć folder",
                () => WindowsShell.OpenFolder(folder));
        }
    }

    // Zmiany historii przychodzą seriami (np. 10 zdjęć) – telefon dostaje jedno zdarzenie.
    private Timer? _historyTimer;

    private void NotifyPhoneHistory()
    {
        _historyTimer ??= new Timer(_ => PhoneLink.Notify("history"));
        _historyTimer.Change(400, Timeout.Infinite);
    }

    /// <summary>
    /// Kamera potrzebna (aplikacja na PC albo podgląd), a iPhone ma otwarty Tandem, ale nie ekran Kamery:
    /// prosimy telefon, żeby sam go otworzył.
    /// </summary>
    public void WakePhoneCamera()
    {
        if (CameraLink is null || CameraLink.PhoneConnected || !PhoneLink.Connected) return;
        _ = Task.Run(async () =>
        {
            try { await PhoneLink.RequestAsync("camera.open", timeout: TimeSpan.FromSeconds(5)); }
            catch (PhoneLinkException) { /* starsza wersja na iPhonie albo telefon zajęty */ }
        });
    }

    // --- PC -> telefon ---

    public void PickFilesToSend()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Wyślij na iPhone'a",
            Multiselect = true,
        };
        if (dialog.ShowDialog() == true) AnnounceOutbox(Outbox.Add(dialog.FileNames));
    }

    /// <summary>Pliki upuszczone na okno (Pliki → „Z komputera na iPhone'a”).</summary>
    public void SendFiles(IEnumerable<string> paths) => AnnounceOutbox(Outbox.Add(paths));

    private void AnnounceOutbox(List<OutboxItem> added)
    {
        if (added.Count == 0)
        {
            ShowBalloon("Nic nie dodano", "Tandem wysyła pojedyncze pliki (foldery pomija), a te pliki już czekają.");
            return;
        }
        TransferHistory.AddSent(added);
        var what = added.Count == 1 ? added[0].Name : FileNames.Count(added.Count);
        ShowBalloon("Czeka na iPhonie 📱", $"{what} — otwórz Tandem na telefonie, aby pobrać.");
    }

    // --- Kamera ---

    private void OnCameraInUseChanged(bool inUse)
    {
        _settingsWindow?.Refresh();
        // Etap 2: tu iPhone dostanie sygnał "nadawaj" / "uśpij aparat".
        if (inUse && !CameraLink.PhoneConnected)
            ShowBalloon("Aplikacja używa Tandem Camera 🎥", "Otwórz Tandem na iPhonie i wybierz kartę Kamera.");
    }

    // --- Pomocnicze ---

    public void ShowBalloon(string title, string text, Action? onClick = null)
    {
        _balloonClick = onClick;
        _tray?.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);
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
        Screen?.Dispose();
        if (_server is not null) await _server.StopAsync();
        _clipboard?.Dispose();
        Camera.Dispose();
        Shutdown();
    }
}
