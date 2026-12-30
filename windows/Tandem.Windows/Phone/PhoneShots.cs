#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Tylko wersja deweloperska (krok „phone” w LookShots): zrzuty telefonu w ruchu, odtwarzacza i tapet oraz pomiar płynności.
/// Zrzuty robi Windows (PrintWindow), więc widać prawdziwy obraz z karty graficznej.
/// </summary>
internal static class PhoneShots
{
    public static async Task RunAsync(SettingsWindow window, PhoneView phone, string folder)
    {
        var log = new List<string> { $"grafika: poziom {RenderCapability.Tier >> 16}, 3D włączone: {phone.Tilt?.Enabled}" };
        async Task Shot(string name, int wait = 700)
        {
            await Task.Delay(wait);
            Capture(window, Path.Combine(folder, $"phone-{name}.png"));
        }
        // Poza ekranem Windows nic nie składa. Okno staje więc na monitorze, ale pod wszystkimi innymi i bez aktywowania.
        SetWindowPos(new WindowInteropHelper(window).Handle, 1, 60, 60, 0, 0, 0x0001 | 0x0010);
        phone.SetOffline(false);
        foreach (var (level, charging) in new[] { (82, false), (39, false), (39, true), (96, true), (12, false) })
        {
            phone.SetBattery(level, charging);
            await Shot($"bateria-{level}{(charging ? "-ladowanie" : "")}", 500);
        }
        phone.SetBattery(82);
        var remote = new Bluetooth.PhoneMedia("Spotify", "martin shkreli freestyle • schafter", "Słuchasz na urządzeniu KOMPUTER", true).Song;
        var normal = new Bluetooth.PhoneMedia("Spotify", "Blinding Lights", "The Weeknd", true).Song;
        log.Add($"Spotify na innym urządzeniu: „{remote.Title}” / „{remote.Artist}” (zdalnie: {remote.Elsewhere}); zwykły utwór: „{normal.Title}” / „{normal.Artist}” (zdalnie: {normal.Elsewhere})");
        await Shot("1-zwykly", 1000);

        phone.Tilt!.Pose(0.9, 0.35);
        await Shot("2-prawo", 200);
        phone.Tilt.Pose(-1, -0.6);
        await Shot("3-lewo", 200);
        phone.Tilt.Pose(0, 0);

        var cover = LockImages.Get(new LockScreen { Id = "wino" });
        var song = new MusicState("iphone", "Zimowy spacer", "Przykładowy wykonawca", true, cover, TimeSpan.FromSeconds(47), TimeSpan.FromSeconds(204), DateTime.UtcNow);
        phone.SetMusic(song, "Zimowy spacer", "Nic nie gra");
        await Shot("4-muzyka");
        phone.Player.Pick(true);
        await Shot("5-wybor");
        phone.Player.Pick(false);
        phone.BigCover(true);
        await Shot("6-okladka");
        phone.BigCover(false);
        await Task.Delay(600);

        // Płynność: telefon chodzi za udawaną myszą przez 3 s, z muzyką w tle.
        var frames = new List<double>();
        TimeSpan last = default;
        void Count(object? s, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (last != default && now != last) frames.Add((now - last).TotalMilliseconds);
            last = now;
        }
        CompositionTarget.Rendering += Count;
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 3000)
        {
            phone.Tilt.Aim(Math.Sin(clock.ElapsedMilliseconds / 260.0), Math.Cos(clock.ElapsedMilliseconds / 410.0));
            await Task.Delay(12);
        }
        process.Refresh();
        log.Add($"w ruchu: {frames.Count / 3.0:0} kl./s, najdłuższa klatka {frames.DefaultIfEmpty().Max():0} ms, procesor {(process.TotalProcessorTime - cpu).TotalMilliseconds / 30 / Environment.ProcessorCount:0.0}%");
        CompositionTarget.Rendering -= Count;
        phone.Tilt.Rest();
        await Task.Delay(1500);
        log.Add($"po powrocie: pętla działa: {phone.Tilt.IsMoving}, widać scenę 3D: {phone.Tilt.View.IsVisible}");
        phone.SetMusic(null);
        await Task.Delay(700);
        process.Refresh();
        cpu = process.TotalProcessorTime;
        await Task.Delay(2000);
        process.Refresh();
        log.Add($"w spoczynku: procesor {(process.TotalProcessorTime - cpu).TotalMilliseconds / 20 / Environment.ProcessorCount:0.00}%");

        phone.SetOffline(true);
        await Shot("7-niepolaczony");
        phone.SetOffline(false);
        phone.OpenGallery();
        await Shot("8-galeria", 900);
        phone.Customize();
        await Shot("9-dostosuj", 900);
        phone.Close();
        await Task.Delay(500);
        await LogicAsync(window, phone, folder, log);
        File.WriteAllLines(Path.Combine(folder, "phone.txt"), log);
    }

    /// <summary>Zapis, własne zdjęcie, „Anuluj”, usuwanie i dopasowanie okładek.</summary>
    private static async Task LogicAsync(SettingsWindow window, PhoneView phone, string folder, List<string> log)
    {
        var config = App.Current.Config;
        var screens = (LockScreens)typeof(PhoneView).GetField("_screens", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(phone)!;
        int before = screens.Items.Count;

        // przytrzymanie palcem i zwykłe stuknięcie
        var screen = (FrameworkElement)phone.FindName("Screen");
        void Mouse(RoutedEvent what) => screen.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = what });
        Mouse(UIElement.PreviewMouseLeftButtonDownEvent);
        await Task.Delay(200);
        Mouse(UIElement.PreviewMouseLeftButtonUpEvent);
        await Task.Delay(500);
        log.Add($"krótkie stuknięcie: {phone.Current}");
        Mouse(UIElement.PreviewMouseLeftButtonDownEvent);
        await Task.Delay(700);
        Mouse(UIElement.PreviewMouseLeftButtonUpEvent);
        log.Add($"przytrzymanie: {phone.Current}, strona tapet widoczna: {((FrameworkElement)window.FindName("LockPage")).IsVisible}");
        await Task.Delay(500);
        ((System.Windows.Controls.RadioButton)window.FindName("NavFiles")).IsChecked = true;
        await Task.Delay(500);
        log.Add($"inna zakładka zamyka tapety: {phone.Current}");
        log.Add($"wyłączony efekt 3D: {Tilted(phone, false)}, włączony: {Tilted(phone, true)}");

        // zdjęcie zrobione „bokiem” (obrót zapisany w pliku), duże
        var photo = Path.Combine(folder, "zdjecie.jpg");
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Colors.SkyBlue, Colors.SandyBrown, 0), null, new Rect(0, 0, 3000, 2000));
            dc.DrawEllipse(Brushes.DarkGreen, null, new Point(2300, 1000), 600, 600);
        }
        var bitmap = new RenderTargetBitmap(3000, 2000, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap, null, metadata, null));
        using (var file = File.Create(photo)) encoder.Save(file);

        phone.AddPicture(photo);
        await Task.Delay(700);
        var own = screens.Current;
        var image = LockImages.Get(own);
        log.Add($"własne zdjęcie: tryb {phone.Current}, tapet {screens.Items.Count} (było {before}), po obrocie {image.PixelWidth}×{image.PixelHeight}, plik zapisany: {File.Exists(Path.Combine(LockScreens.Folder, own.File!))}");
        screens.Edit(s => { s.Color = "#FF453A"; s.Tall = 2.2; s.Zoom = 1.4; s.X = 80; });
        await Task.Delay(300);
        Capture(window, Path.Combine(folder, "phone-a-wlasne.png"));
        typeof(PhoneView).GetMethod("Cancel_Click", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(phone, [null, new RoutedEventArgs()]);
        log.Add($"Anuluj: kolor {own.Color}, wysokość {own.Tall}, powiększenie {own.Zoom}, tryb {phone.Current}");
        await Task.Delay(900);
        var saved = Config.Load();
        log.Add($"zapis: wybrana {(saved.LockScreenId == own.Id ? "własna" : "BŁĄD " + saved.LockScreenId)}, w pliku {saved.LockScreens.Count} tapet; po ponownym starcie wybrana: {new LockScreens(saved).Current.Name}");
        phone.AddPicture(Path.Combine(folder, "phone.txt.brak.jpg"));
        log.Add($"zły plik: tapet nadal {screens.Items.Count}");
        screens.Remove();
        log.Add($"usunięcie: tapet {screens.Items.Count}, wybrana {screens.Current.Name}, plik zniknął: {!File.Exists(Path.Combine(LockScreens.Folder, own.File!))}");
        phone.Close();
        await Task.Delay(400);
        log.Add($"po „Gotowe” strona tapet widoczna: {((FrameworkElement)window.FindName("LockPage")).IsVisible}");

        foreach (var (title, artist, found, by, expected) in new[]
                 {
                     ("Blinding Lights", "The Weeknd", "Blinding Lights", "The Weeknd", true),
                     ("Małomiasteczkowy", "Dawid Podsiadło", "Malomiasteczkowy", "Dawid Podsiadlo", true),
                     ("Bohemian Rhapsody - Remastered 2011", "Queen", "Bohemian Rhapsody (2011 Remaster)", "Queen", true),
                     ("One Kiss (with Dua Lipa)", "Calvin Harris, Dua Lipa", "One Kiss", "Calvin Harris & Dua Lipa", true),
                     ("Następna stacja", "Taco Hemingway", "Od zera", "Taco Hemingway", false),
                     ("Hello", "Adele", "Hello", "Lionel Richie", false),
                     ("22", "Taylor Swift", "22 (Taylor's Version)", "Taylor Swift", true),
                 })
            if (CoverFinder.Matches(title, artist, found, by) != expected) log.Add($"BŁĄD okładki: {title} / {found}");
        foreach (var (title, artist) in new[] { ("Stay", "The Kid LAROI, Justin Bieber"), ("Kiss Me More (feat. SZA)", "Doja Cat, SZA"), ("Money Trees", "Kendrick Lamar, Jay Rock"), ("Tamagotchi", "Taconafide, Quebonafide, Taco Hemingway"), ("Pół kilo", "Nikt, Taki") })
            log.Add($"okładka {title} / {artist}: {(await CoverFinder.FindAsync(title, artist, null) is null ? "brak" : "jest")}");
        var clock = Stopwatch.StartNew();
        var real = await CoverFinder.FindAsync("Blinding Lights", "The Weeknd", TimeSpan.FromSeconds(200)) as BitmapSource;
        var none = await CoverFinder.FindAsync("Zimowy spacer którego nie ma", "Nikt Taki", null);
        log.Add($"okładki: prawdziwy utwór {(real is null ? "BRAK" : $"{real.PixelWidth}×{real.PixelHeight}")}, zmyślony {(none is null ? "brak, dobrze" : "BŁĄD: cudza okładka")}, razem {clock.ElapsedMilliseconds} ms");
    }

    private static string Tilted(PhoneView phone, bool on)
    {
        phone.SetTilt(on);
        phone.Tilt!.Aim(1, 0);
        bool moving = phone.Tilt.IsMoving;
        phone.Tilt.Rest();
        return moving ? "rusza się" : "stoi";
    }

    private static void Capture(Window window, string path)
    {
        var handle = new WindowInteropHelper(window).Handle;
        GetWindowRect(handle, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        using var bitmap = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            var dc = g.GetHdc();
            PrintWindow(handle, dc, 2); // 2 = cała treść okna, także z karty graficznej
            g.ReleaseHdc(dc);
        }
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
#endif
