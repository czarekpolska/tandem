#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Tylko wersja deweloperska: zrzuty wyglądu bez pokazywania czegokolwiek na ekranie (okna stoją poza nim i nie biorą fokusu).
/// TANDEM_SHOTS = folder na PNG, TANDEM_SHOT_STEPS = kroki po przecinku: klucz zakładki, "set:SetGeneral", "mirror", "vol:30", "drag", "tray", "apps", "edit", "menu", "unpair" (test rozłączania, wynik w unpair.txt).
/// </summary>
internal static class LookShots
{
    public static async Task RunAsync(App app, string folder)
    {
        Directory.CreateDirectory(folder);
        var window = new SettingsWindow(app.Config)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        window.Show();
        await Task.Delay(1500);
        int n = 0;
        foreach (var step in (Environment.GetEnvironmentVariable("TANDEM_SHOT_STEPS") ?? "today").Split(','))
        {
            Window target = window;
            TrayMenu? menu = null;
            var phone = (PhoneView)window.FindName("Phone");
            if (step == "menu")
            {
                target = menu = new TrayMenu(app.Config, app.PhoneLink.Connected, _ => { }) { ShowActivated = false };
                menu.Show();
            }
            else if (step == "mirror")
            {
                window.ShowTab("screen");
                phone.SetMirror(true, FakeScreen());
            }
            else if (step.StartsWith("vol:", StringComparison.Ordinal)) ((System.Windows.Controls.Slider)window.FindName("ScreenVolumeSlider")).Value = int.Parse(step[4..]);
            else if (step == "drag") await DragVolumeAsync(window, folder);
            else if (step == "unpair")
            {
                await UnpairAsync(app, folder);
                continue;
            }
            else if (step == "toast")
            {
                // Prawdziwe powiadomienie na chwilę na ekranie; samo znika, gdy pytanie wygasa.
                using var limit = new CancellationTokenSource(3000);
                var asking = ReceiveToast.AskAsync("iPhone", new ReceiveRequest(["IMG_2041.HEIC", "wakacje nad morzem.mov"], 5, 48_300_000), limit.Token);
                await Task.Delay(1500);
                bool shown = ReceiveToast.IsShown();
                string result;
                try { result = (await asking)?.ToString() ?? "brak odpowiedzi"; }
                catch (NotSupportedException ex) { result = "BŁĄD: " + ex.Message + " / " + ex.InnerException; }
                await Task.Delay(500);
                File.WriteAllText(Path.Combine(folder, "toast.txt"), $"w Centrum powiadomień: {shown}; wynik: {result}; po wszystkim zostało: {ReceiveToast.IsShown()}");
                continue;
            }
            else if (step == "clip")
            {
                await ClipOrderAsync(app, folder);
                continue;
            }
            else if (step == "touch")
            {
                await PcScreen.PcScreenTest.TapsAsync(folder);
                continue;
            }
            else if (step is "ask" or "pcscreen")
            {
                await (step == "ask" ? AskReceiveAsync(app, folder) : PcScreen.PcScreenTest.RunAsync(app, folder));
                continue;
            }
            else if (step == "tray") await TrayFocusAsync(app, folder);
            else if (step == "apps")
            {
                window.ShowSettingsPage("SetNotes");
                await Task.Delay(300);
                ((System.Windows.Controls.Button)window.FindName("PhoneAppsToggle")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            else if (step == "gallery") phone.OpenGallery();
            else if (step == "edit") phone.Customize();
            else if (step == "link")
            {
                await LinkAsync(app, folder);
                continue;
            }
            else if (step == "ble")
            {
                await FindPhoneAsync(folder);
                continue;
            }
            else if (step == "phone")
            {
                await PhoneShots.RunAsync(window, phone, folder);
                continue;
            }
            else if (step.StartsWith("set:", StringComparison.Ordinal)) window.ShowSettingsPage(step[4..]);
            else window.ShowTab(step);
            await Task.Delay(step == "mirror" ? 400 : 900);
            Save(target, Path.Combine(folder, $"{++n:00}-{step.Replace(':', '-')}.png"));
            menu?.Close();
        }
        app.Shutdown();
    }

    /// <summary>Udawany iPhone na prawdziwym serwerze: bateria i ładowanie z telefonu, wiadomość o Bluetooth do telefonu.</summary>
    private static async Task LinkAsync(App app, string folder)
    {
        var log = new List<string>();
        app.Config.Port = 48995;
        var server = new Server(app.Config, null!, app.Outbox, app.Dispatcher, app.ClipboardHistory, app.TransferHistory) { LinkHandler = app.PhoneLink.HandleAsync };
        app.WireForTest(server);
        await server.StartAsync();
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        socket.Options.SetRequestHeader(Server.TokenHeader, app.Config.Token);
        await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{app.Config.Port}/api/link"), CancellationToken.None);
        foreach (var json in new[] { "{\"type\":\"state\",\"background\":false}", "{\"type\":\"state\",\"background\":false,\"battery\":41,\"charging\":true}", "{\"type\":\"state\",\"background\":true,\"charging\":false}" })
        {
            await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(json), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
            await Task.Delay(200);
            log.Add($"{json} → {app.PhoneLink.Battery?.ToString() ?? "brak"}");
        }
        app.PhoneLink.Notify("bluetooth", new System.Text.Json.Nodes.JsonObject { ["on"] = true });
        var buffer = new byte[4096];
        using var limit = new CancellationTokenSource(3000);
        var got = await socket.ReceiveAsync(buffer, limit.Token);
        log.Add("iPhone dostał: " + System.Text.Encoding.UTF8.GetString(buffer, 0, got.Count));
        socket.Abort();
        await Task.Delay(500);
        log.Add($"po rozłączeniu: {app.PhoneLink.Battery?.ToString() ?? "brak"}");
        File.WriteAllLines(Path.Combine(folder, "link.txt"), log);
        await server.StopAsync();
    }

    /// <summary>Prawdziwy iPhone sparowany w Windowsie: czy Tandem odnajdzie go bez zapamiętanego identyfikatora i co od niego dostanie. Bez treści.</summary>
    private static async Task FindPhoneAsync(string folder)
    {
        var log = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Note(string text) { lock (log) log.Add($"{clock.ElapsedMilliseconds,6} ms  {text}"); }
        var phone = new Bluetooth.PhoneNotifications();
        phone.StateChanged += () => Note("stan: " + phone.State);
        phone.Recovered += _ => Note("odnaleziony wśród sparowanych");
        phone.BatteryChanged += () => Note($"bateria: {phone.Battery}");
        phone.MediaChanged += () => Note(phone.Media is { } m ? $"muzyka: gra {m.Playing}, tytuł {m.Title.Length} zn., wykonawca {m.Artist.Length} zn., album {m.Album.Length} zn., miejsce {m.Position}, długość {m.Duration}" : "muzyka: brak");
        phone.Added += n => Note($"powiadomienie z aplikacji {n.AppName}");
        foreach (var info in await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)))
        {
            using var device = await Windows.Devices.Bluetooth.BluetoothLEDevice.FromIdAsync(info.Id);
            if (device is null) { Note("sparowane urządzenie nie daje się otworzyć"); continue; }
            Note($"sparowane BLE: wygląd {device.Appearance.Category}/{device.Appearance.SubCategory}, stan {device.ConnectionStatus}, adres {device.BluetoothAddressType}, szyfrowanie {device.DeviceInformation.Pairing.ProtectionLevel}");
            foreach (var mode in new[] { Windows.Devices.Bluetooth.BluetoothCacheMode.Cached })
            {
                var all = await device.GetGattServicesAsync(mode);
                Note($"  usługi ({mode}): {all.Status}, błąd {all.ProtocolError}, {string.Join(", ", all.Services.Select(x => x.Uuid.ToString()[..8]))}");
                foreach (var x in all.Services) x.Dispose();
            }
            Note($"  po pytaniu: {device.ConnectionStatus}");
        }
        // Czy Tandem na iPhonie w ogóle się zgłasza (8 s nasłuchu).
        var ours = Guid.TryParse(Environment.GetEnvironmentVariable("TANDEM_BLE_SERVICE"), out var id) ? id : Guid.NewGuid();
        int heard = 0, apple = 0, best = -127;
        var watcher = new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher { ScanningMode = Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode.Active };
        watcher.Received += (_, e) =>
        {
            if (e.Advertisement.ServiceUuids.Contains(ours)) { heard++; best = Math.Max(best, e.RawSignalStrengthInDBm); }
            if (e.Advertisement.ManufacturerData.Any(m => m.CompanyId == 0x004C)) apple++;
        };
        watcher.Start();
        await Task.Delay(8000);
        watcher.Stop();
        Note($"nasłuch: zgłoszeń Tandem z tym kluczem {heard} (najsilniejszy {best} dBm), zgłoszeń urządzeń Apple {apple}");
        phone.Start(null, ours);
        await Task.Delay(int.TryParse(Environment.GetEnvironmentVariable("TANDEM_BLE_SECONDS"), out int s) ? s * 1000 : 40_000);
        if (phone.Media is { } playing)
            Note($"okładka do „{playing.Title}” / „{playing.Artist}”: " + (await CoverFinder.FindAsync(playing.Title, playing.Artist, playing.Duration) is null ? "nie znaleziona" : "znaleziona"));
        phone.Stop();
        await Task.Delay(500);
        File.WriteAllLines(Path.Combine(folder, "ble.txt"), log);
    }

    /// <summary>Naciśnięcie paska suwaka ma od razu złapać kropkę (położenie bierze się z prawdziwej myszy, więc sprawdzamy sam chwyt).</summary>
    private static async Task DragVolumeAsync(SettingsWindow window, string folder)
    {
        window.ShowTab("screen");
        await Task.Delay(300);
        var slider = (System.Windows.Controls.Slider)window.FindName("ScreenVolumeSlider");
        var thumb = ((System.Windows.Controls.Primitives.Track)slider.Template.FindName("PART_Track", slider)).Thumb;
        bool started = false;
        thumb.DragStarted += (_, _) => started = true;
        slider.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        File.WriteAllText(Path.Combine(folder, "drag.txt"), $"chwyt kropki: {started}; trzyma: {thumb.IsDragging}; mysz przechwycona: {thumb.IsMouseCaptured}");
        thumb.CancelDrag();
    }

    /// <summary>Menu przy zegarze nie może zabrać aktywności (inaczej znika okienko z ukrytymi ikonami).</summary>
    private static async Task TrayFocusAsync(App app, string folder)
    {
        var before = GetForegroundWindow();
        var menu = new TrayMenu(app.Config, true, _ => { });
        bool closed = false;
        menu.Closed += (_, _) => closed = true;
        menu.ShowAtCursor();
        await Task.Delay(700);
        File.WriteAllText(Path.Combine(folder, "tray.txt"), $"aktywne okno bez zmian: {before == GetForegroundWindow()}; menu aktywne: {menu.IsActive}; samo się zamknęło: {closed}");
        if (!closed) menu.Close();
    }

    /// <summary>Prawdziwy serwer na osobnym porcie: rozłączenie z telefonu i z komputera ma zostawić samo okno z kodem QR.</summary>
    private static async Task UnpairAsync(App app, string folder)
    {
        var log = new List<string>();
        string Windows() => string.Join(" + ", app.Windows.OfType<Window>().Where(w => w.IsVisible && w is SettingsWindow or PairWindow && w != app.MainWindow)
            .Select(w => w.GetType().Name).Order());
        var config = app.Config;
        config.Port = 48997;
        var server = new Server(config, null!, app.Outbox, app.Dispatcher, app.ClipboardHistory, app.TransferHistory) { LinkHandler = app.PhoneLink.HandleAsync };
        app.WireForTest(server);
        await server.StartAsync();
        using var handler = new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new System.Net.Http.HttpClient(handler);
        async Task<int> Post(string path, string token)
        {
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"https://127.0.0.1:{config.Port}{path}")
                { Content = new System.Net.Http.StringContent("{\"deviceName\":\"Test\"}", System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Add(Server.TokenHeader, token);
            return (int)(await http.SendAsync(request)).StatusCode;
        }

        config.PairedDeviceName = null;
        app.ShowPairWindow();
        foreach (var fromPhone in new[] { true, false })
        {
            var token = config.Token;
            log.Add($"--- rozłącza {(fromPhone ? "iPhone" : "komputer")} ---");
            log.Add($"hello: {await Post("/api/hello", token)}");
            await Task.Delay(600);
            log.Add($"po sparowaniu widać: {Windows()}");
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            socket.Options.SetRequestHeader(Server.TokenHeader, token);
            await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{config.Port}/api/link"), CancellationToken.None);
            await Task.Delay(200);
            if (fromPhone) log.Add($"unpair: {await Post("/api/unpair", token)}");
            else app.ResetPairing();
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    using var limit = new CancellationTokenSource(4000);
                    var got = await socket.ReceiveAsync(buffer, limit.Token);
                    if (got.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) { log.Add("stałe połączenie zamknięte"); break; }
                    log.Add("telefon dostał: " + System.Text.Encoding.UTF8.GetString(buffer, 0, got.Count));
                }
            }
            catch (System.Net.WebSockets.WebSocketException) { log.Add("stałe połączenie zerwane"); }
            catch (OperationCanceledException) { log.Add("BŁĄD: stałe połączenie nadal otwarte"); }
            await Task.Delay(300);
            log.Add($"po rozłączeniu widać: {Windows()}; klucz zmieniony: {token != config.Token}; stary klucz: {await Post("/api/hello", token)}; telefon: {config.PairedDeviceName ?? "brak"}");
        }
        if (app.Windows.OfType<PairWindow>().FirstOrDefault() is { } pair) Save(pair, Path.Combine(folder, "unpair.png"));
        File.WriteAllLines(Path.Combine(folder, "unpair.txt"), log);
        await server.StopAsync();
    }

    /// <summary>
    /// Schowek z iPhone'a, który czekał na połączenie: kolejność według godziny i kto jest najnowszy.
    /// Nie rusza prawdziwego schowka Windowsa (automatyczne wklejanie wyłączone).
    /// </summary>
    private static async Task ClipOrderAsync(App app, string folder)
    {
        var log = new List<string>();
        var config = app.Config;
        config.Port = 48996;
        config.AutoApplyPhoneClipboard = false;
        var history = app.ClipboardHistory;
        history.ClearUnpinned();
        ClipboardItem Pc(string text, int minutesAgo) => new(Guid.NewGuid().ToString("N"), text, "pc", DateTimeOffset.Now.AddMinutes(-minutesAgo));
        history.Add(Pc("PC 60 min", 60));
        history.Add(Pc("PC 20 min", 20));
        using var clipboard = new ClipboardService();
        clipboard.ReceivedFromPhone += (item, _) => history.Add(item);
        clipboard.CopiedOnPc += history.Add;
        clipboard.Restore(history.Snapshot().MaxBy(e => e.At));
        log.Add($"po starcie najnowsze na PC: {clipboard.Current?.Text}");
        var server = new Server(config, clipboard, app.Outbox, app.Dispatcher, history, app.TransferHistory);
        app.WireForTest(server);
        await server.StartAsync();
        using var handler = new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new System.Net.Http.HttpClient(handler);
        http.DefaultRequestHeaders.Add(Server.TokenHeader, config.Token);
        string address = $"https://127.0.0.1:{config.Port}/api/clipboard";
        async Task Push(string text, double? age) => log.Add($"{text}: " + await (await System.Net.Http.Json.HttpClientJsonExtensions
            .PostAsJsonAsync(http, address, new { text, force = false, historyOnly = false, ageSeconds = age })).Content.ReadAsStringAsync());
        await Push("iPhone 40 min", 2400);
        await Push("iPhone 5 min", 300);
        await Push("PC 20 min", 7200); // to samo, ale na PC skopiowane później
        await Push("starszy iPhone, bez wieku", null);
        var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgr32, null, new byte[16], 8)));
        encoder.Save(png);
        log.Add("obraz 30 min: " + await (await http.PostAsync(address + "/image?age=1800", new System.Net.Http.ByteArrayContent(png.ToArray()))).Content.ReadAsStringAsync());
        log.Add("historia: " + string.Join(" | ", history.Snapshot().Select(e => $"{(e.IsImage ? "obraz" : e.Text)} ({(DateTimeOffset.Now - e.At).TotalMinutes:0})")));
        clipboard.Offer(history.Snapshot().First(e => e.Text == "PC 60 min"));
        log.Add($"wysłane na iPhone'a bez połączenia: {clipboard.Current?.Text}, na górze historii: {history.Snapshot()[0].Text}, razem {history.Snapshot().Count}");
        log.Add("iPhone pobiera: " + await http.GetStringAsync(address));
        File.WriteAllLines(Path.Combine(folder, "clip.txt"), log);
        await server.StopAsync();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>Obraz jak z klonowania ekranu: własny pasek stanu i dok przy samych brzegach.</summary>
    private static ImageSource FakeScreen()
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.SteelBlue, null, new Rect(0, 0, 1180, 2556));
            void Text(string s, double x, double y) => dc.DrawText(new FormattedText(s, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 60, Brushes.White, 1), new Point(x, y));
            Text("12:45", 150, 60);
            Text("100%", 900, 60);
            dc.DrawRoundedRectangle(Brushes.LightSteelBlue, null, new Rect(40, 2240, 1100, 270), 90, 90);
        }
        var bmp = new RenderTargetBitmap(1180, 2556, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Zgoda na pliki: jedno pytanie na paczkę, przepustka na dokładnie tyle plików, odmowa bez zapisu.</summary>
    private static async Task AskReceiveAsync(App app, string folder)
    {
        var log = new List<string>();
        var config = app.Config;
        config.Port = 48998;
        config.ReceiveFolder = Path.Combine(folder, "odebrane");
        config.AskBeforeReceive = true;
        var server = new Server(config, null!, app.Outbox, app.Dispatcher, app.ClipboardHistory, app.TransferHistory);
        app.WireForTest(server);
        await server.StartAsync();
        using var handler = new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new System.Net.Http.HttpClient(handler);
        http.DefaultRequestHeaders.Add(Server.TokenHeader, config.Token);
        string address = $"https://127.0.0.1:{config.Port}";
        async Task<string> Upload(string name, string? ticket, bool quiet = false)
        {
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, address + "/api/files") { Content = new System.Net.Http.ByteArrayContent(new byte[2000]) };
            request.Headers.Add(Server.FilenameHeader, name);
            if (ticket is not null) request.Headers.Add(Server.TicketHeader, ticket);
            if (quiet) request.Headers.Add(Server.QuietHeader, "1");
            try { return ((int)(await http.SendAsync(request)).StatusCode).ToString(); }
            catch (System.Net.Http.HttpRequestException) { return "zerwane"; }
        }
        async Task<ReceivePrompt?> Prompt()
        {
            for (int i = 0; i < 40; i++)
            {
                if (app.Windows.OfType<ReceivePrompt>().FirstOrDefault(w => !w.Answered) is { IsLoaded: true } shown) return shown;
                await Task.Delay(50);
            }
            return null;
        }
        static void Press(ReceivePrompt window, string text)
        {
            var button = Descendants(window).OfType<System.Windows.Controls.Button>().First(b => (string)b.Content == text);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        async Task<System.Text.Json.JsonElement> Ask(string press)
        {
            var asking = System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http, address + "/api/files/request",
                new { names = new[] { "IMG_2041.HEIC", "IMG_2042.HEIC", "wakacje nad morzem.mov", "IMG_2044.HEIC" }, count = 2, size = 48_300_000 });
            var prompt = await Prompt();
            if (prompt is null) { log.Add("BŁĄD: nie ma okienka"); return default; }
            await Task.Delay(150);
            if (press == "Przyjmij") Save(prompt, Path.Combine(folder, "ask.png"));
            Press(prompt, press);
            return System.Text.Json.JsonDocument.Parse(await (await asking).Content.ReadAsStringAsync()).RootElement.Clone();
        }

        var yes = await Ask("Przyjmij");
        log.Add($"zgoda: {yes}".Replace(yes.GetProperty("ticket").GetString() ?? "-", "<przepustka>"));
        var ticket = yes.GetProperty("ticket").GetString();
        log.Add($"plik 1: {await Upload("a.txt", ticket)}, plik 2: {await Upload("b.txt", ticket)}");
        var third = Upload("c.txt", ticket);
        var extra = await Prompt();
        log.Add($"trzeci plik na przepustce dla dwóch: {(extra is null ? "BŁĄD: przeszedł bez pytania" : "pyta od nowa")}");
        if (extra is not null) Press(extra, "Odrzuć");
        log.Add($"po odrzuceniu: {await third}");
        log.Add($"odmowa paczki: {await Ask("Odrzuć")}");
        log.Add($"zamówiony z PC: {await Upload("d.txt", null, quiet: true)}");
        await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http, address + "/api/pc/settings", new { askBeforeReceive = false });
        log.Add($"iPhone wyłączył pytanie: {!config.AskBeforeReceive}; plik bez pytania: {await Upload("e.txt", null)}");
        log.Add("zapisane: " + string.Join(", ", Directory.GetFiles(config.ReceiveFolder).Select(Path.GetFileName)));
        File.WriteAllLines(Path.Combine(folder, "ask.txt"), log);
        await server.StopAsync();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static void Save(Window window, string path)
    {
        window.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)(window.ActualWidth * 1.5), (int)(window.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        bmp.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        png.Save(f);
    }
}
#endif
