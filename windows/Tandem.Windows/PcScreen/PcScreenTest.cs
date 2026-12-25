#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Tandem.PcScreen;

/// <summary>
/// Tylko wersja deweloperska (krok „pcscreen” w LookShots): udaje iPhone'a na prawdziwym serwerze. Obraz trafia do pcscreen.h264,
/// a sterowanie trafia wyłącznie w małe okienko testu – i tylko wtedy, gdy od 15 s nikt nie rusza myszy ani klawiatury.
/// </summary>
internal static class PcScreenTest
{
    private static int _frames;

    public static async Task RunAsync(App app, string folder)
    {
        var log = new List<string>();
        try { await RunAsync(app, folder, log); }
        catch (Exception ex) { log.Add("BŁĄD: " + ex); }
        File.WriteAllLines(Path.Combine(folder, "pcscreen.txt"), log);
    }

    private static async Task RunAsync(App app, string folder, List<string> log)
    {
        // Test sterowania czeka, aż nikt nie będzie używał komputera (TANDEM_WAIT_IDLE = ile minut najwyżej).
        if (int.TryParse(Environment.GetEnvironmentVariable("TANDEM_WAIT_IDLE"), out int minutes))
            for (long end = Environment.TickCount64 + minutes * 60_000; IdleSeconds() < 15 && Environment.TickCount64 < end;) await Task.Delay(1000);
        foreach (var m in DesktopCapture.Monitors()) log.Add($"monitor {m.Index}: {m.Width}×{m.Height} ({m.Left},{m.Top})");
        using (var probe = H264Encoder.Create(1920, 1080, 60, 8_000_000)) log.Add($"koder: {probe.Name}, sprzętowy: {probe.Hardware}");

        var box = new TextBox { Height = 34, FontSize = 16 };
        var button = new Button { Content = "Dotyk", Height = 44, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new System.Windows.Shapes.Rectangle { Width = 40, Height = 12, Fill = Brushes.Red, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        var move = new TranslateTransform();
        bar.RenderTransform = move;
        var window = new Window
        {
            Title = "Tandem – test Ekranu PC", Width = 380, Height = 230, WindowStyle = WindowStyle.ToolWindow, Topmost = true, ShowActivated = false, ShowInTaskbar = false,
            Content = new StackPanel { Margin = new Thickness(12), Children = { new TextBlock { Text = "Test Tandem – zniknie za chwilę" }, box, button, bar } },
        };
        window.Left = SystemParameters.WorkArea.Right - 400;
        window.Top = SystemParameters.WorkArea.Bottom - 250;
        window.Show();
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 300, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });

        var config = app.Config;
        config.Port = 48999;
        var server = new Server(config, null!, app.Outbox, app.Dispatcher, app.ClipboardHistory, app.TransferHistory);
        app.WireForTest(server);
        await server.StartAsync();
        using (var handler = new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        using (var http = new System.Net.Http.HttpClient(handler))
        {
            http.DefaultRequestHeaders.Add(Server.TokenHeader, config.Token);
            log.Add("lista: " + await http.GetStringAsync($"https://127.0.0.1:{config.Port}/api/pc/screens"));
            var watch = Stopwatch.StartNew();
            var jpeg = await http.GetByteArrayAsync($"https://127.0.0.1:{config.Port}/api/pc/screens/0/image");
            using var picture = new System.Drawing.Bitmap(new MemoryStream(jpeg));
            log.Add($"zdjęcie monitora: {picture.Width}×{picture.Height}, {jpeg.Length / 1024} KB, {watch.ElapsedMilliseconds} ms");
        }
        using var socket = new ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        socket.Options.SetRequestHeader(Server.TokenHeader, config.Token);
        await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{config.Port}/api/pc/screen"), CancellationToken.None);
        var sendLock = new SemaphoreSlim(1, 1);
        async Task Send(object message)
        {
            await sendLock.WaitAsync();
            try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { sendLock.Release(); }
        }

        int frames = 0, keys = 0, bytes = 0, shapes = 0, cursors = 0;
        bool acks = true;
        long lastFrame = 0, longest = 0;
        var texts = new List<string>();
        var stop = new CancellationTokenSource();
        var receiving = Task.Run(async () =>
        {
            var buffer = new byte[4 << 20];
            await using var file = File.Create(Path.Combine(folder, "pcscreen.h264"));
            while (true)
            {
                int length = 0;
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), stop.Token);
                    length += part.Count;
                } while (!part.EndOfMessage);
                if (part.MessageType == WebSocketMessageType.Close) return;
                if (part.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(buffer, 0, length);
                    if (text.Contains("\"cursor\"")) cursors++;
                    else if (text.Contains("\"shape\""))
                    {
                        shapes++;
                        using var doc = JsonDocument.Parse(text);
                        await File.WriteAllBytesAsync(Path.Combine(folder, $"kursor{shapes}.png"), Convert.FromBase64String(doc.RootElement.GetProperty("png").GetString()!));
                    }
                    else lock (texts) texts.Add(text);
                    continue;
                }
                long now = Stopwatch.GetTimestamp();
                if (lastFrame != 0) longest = Math.Max(longest, (long)Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds);
                lastFrame = now;
                frames++;
                _frames = frames;
                bytes += length;
                if (buffer[1] == 1) keys++;
                if (acks) await file.WriteAsync(buffer.AsMemory(6, length - 6));
                if (acks) await Send(new { cmd = "ack", n = BitConverter.ToUInt32(buffer, 2) });
            }
        });

        // Zaczynamy od monitora, na którym stoi kursor – inaczej nie wiadomo, czy jego brak to błąd.
        PcInput.GetCursorPos(out var pointer);
        var under = DesktopCapture.Monitors().FirstOrDefault(m => pointer.X >= m.Left && pointer.X < m.Left + m.Width && pointer.Y >= m.Top && pointer.Y < m.Top + m.Height);
        await Send(new { cmd = "config", height = 0, monitor = under?.Index ?? 0 });
        log.Add($"kursor {pointer.X},{pointer.Y} na monitorze {under?.Index}");
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        await Task.Delay(4000);
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        log.Add($"4 s: {frames} klatek ({frames / 4.0:0}/s), kluczowe {keys}, {bytes * 8 / 4.0 / 1e6:0.0} Mb/s, najdłuższa przerwa {longest} ms, procesor {cpu.TotalMilliseconds / 40 / Environment.ProcessorCount:0.0}%, kursor {cursors}, kształty {shapes}");

        if (IdleSeconds() >= 5) await InputAsync(window, box, button, Send, log);
        else log.Add($"sterowanie pominięte: ktoś używa komputera ({IdleSeconds():0} s temu)");

        log.Add($"wiadomości o kursorze razem: {cursors}, kształty: {shapes}");

        // Zmiana jakości, potem telefon, który przestał odpowiadać.
        await Send(new { cmd = "config", height = 720, monitor = 0 });
        await Task.Delay(1200);
        acks = false;
        await Task.Delay(300);
        int before = frames;
        await Task.Delay(1500);
        log.Add($"bez potwierdzeń: jeszcze {frames - before} klatek (ma być 0)");
        if (DesktopCapture.Monitors().Count > 1)
        {
            before = keys;
            await Send(new { cmd = "ack", n = uint.MaxValue });
            await Send(new { cmd = "config", height = 0, monitor = 1 });
            await Task.Delay(1500);
            log.Add($"drugi monitor: klatek kluczowych {keys - before}");
        }
        lock (texts) log.AddRange(texts);

        bool active = app.PcScreen.Active;
        app.PcScreen.Disconnect();
        await Task.Delay(1000);
        log.Add($"aktywny: {active}, po rozłączeniu: {app.PcScreen.Active}, telefon: {socket.State}");
        config.PcScreen = false;
        using var refused = new ClientWebSocket();
        refused.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        refused.Options.SetRequestHeader(Server.TokenHeader, config.Token);
        try
        {
            await refused.ConnectAsync(new Uri($"wss://127.0.0.1:{config.Port}/api/pc/screen"), CancellationToken.None);
            log.Add("BŁĄD: wyłączony ekran przyjął połączenie");
        }
        catch (WebSocketException) { log.Add($"wyłączony w Ustawieniach: {refused.HttpStatusCode}"); }
        config.PcScreen = true;
        stop.Cancel();
        try { await receiving; } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        window.Close();
        await server.StopAsync();
    }

    private static async Task InputAsync(Window window, TextBox box, Button button, Func<object, Task> send, List<string> log)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var previous = GetForegroundWindow();
        PcInput.GetCursorPos(out var original);
        int wheel = 0, right = 0, touched = 0;
        window.PreviewMouseWheel += (_, _) => wheel++;
        window.PreviewMouseRightButtonUp += (_, _) => right++;
        button.Click += (_, _) => touched++;
        try
        {
            async Task<PcInput.POINT> MoveTo(FrameworkElement target)
            {
                var goal = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
                PcInput.GetCursorPos(out var from);
                await send(new { cmd = "move", x = goal.X - from.X, y = goal.Y - from.Y });
                await Task.Delay(120);
                PcInput.GetCursorPos(out var now);
                log.Add($"klatka {_frames}; gładzik: cel {goal.X:0},{goal.Y:0} → kursor {now.X},{now.Y}");
                return now;
            }
            bool Ours(PcInput.POINT at) => GetAncestor(WindowFromPoint(at), 2) == handle;

            var at = await MoveTo(box);
            if (!Ours(at)) { log.Add("sterowanie przerwane: pod kursorem jest inne okno"); return; }
            await send(new { cmd = "click", b = "left", mods = Array.Empty<string>() });
            await Task.Delay(250);
            if (GetForegroundWindow() != handle) { log.Add("sterowanie przerwane: okienko testu nie jest aktywne"); return; }
            await send(new { cmd = "text", text = "Zażółć 🙂 jaźń" });
            await Task.Delay(200);
            log.Add("tekst: " + box.Text);
            await send(new { cmd = "key", key = "a", mods = new[] { "ctrl" } });
            await Task.Delay(120);
            log.Add($"Ctrl+A zaznaczyło: {box.SelectionLength} z {box.Text.Length}");
            await send(new { cmd = "key", key = "home", mods = Array.Empty<string>() });
            await send(new { cmd = "key", key = "delete", mods = Array.Empty<string>() });
            await Task.Delay(150);
            log.Add("Home i Delete: " + box.Text);
            // Shift trzymany palcem przy trzech osobnych strzałkach, potem puszczony; na końcu „zapomniany” klawisz.
            await send(new { cmd = "key", key = "home", mods = Array.Empty<string>() });
            await send(new { cmd = "mod", key = "shift", down = true });
            for (int i = 0; i < 3; i++) await send(new { cmd = "key", key = "right", mods = Array.Empty<string>() });
            await Task.Delay(150);
            int selected = box.SelectionLength;
            bool during = GetAsyncKeyState(0x10) < 0;
            await send(new { cmd = "mod", key = "shift", down = false });
            await Task.Delay(100);
            log.Add($"trzymany Shift i 3 strzałki: zaznaczone {selected}, wciśnięty {during}, po puszczeniu {GetAsyncKeyState(0x10) < 0}");
            await send(new { cmd = "mod", key = "shift", down = true });
            await Task.Delay(7000);
            log.Add($"Shift bez przypomnienia, po 7 s nadal wciśnięty: {GetAsyncKeyState(0x10) < 0}");
            await send(new { cmd = "wheel", x = 0, y = -120 });
            await send(new { cmd = "click", b = "right", mods = Array.Empty<string>() });
            await Task.Delay(250);
            log.Add($"kółko: {wheel}, prawy przycisk: {right}");
            await send(new { cmd = "key", key = "esc", mods = Array.Empty<string>() });
            await Task.Delay(150);

            var monitor = DesktopCapture.Monitors()[0];
            var spot = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
            double x = (spot.X - monitor.Left) / monitor.Width, y = (spot.Y - monitor.Top) / monitor.Height;
            if (Ours(new PcInput.POINT { X = (int)spot.X, Y = (int)spot.Y }))
            {
                bool byTouch = false;
                button.PreviewMouseLeftButtonDown += (_, _) => byTouch = (GetMessageExtraInfo() & 0xFFFFFF00) == 0xFF515700; // tak Windows oznacza klik z dotyku
                await send(new { cmd = "touch", p = "down", x, y });
                await Task.Delay(200); // dłużej niż jedno „przypomnienie” o palcu
                await send(new { cmd = "touch", p = "up", x, y });
                await Task.Delay(300);
                log.Add($"dotyk: kliknięć {touched}, prawdziwy dotyk: {byTouch}, błąd {PcInput.TouchError}");
            }
            await send(new { cmd = "move", x = 100000, y = 100000 });
            await Task.Delay(120);
            PcInput.GetCursorPos(out var edge);
            log.Add($"kursor zatrzymany na krawędzi monitora: {edge.X},{edge.Y}");
        }
        finally
        {
            SetCursorPos(original.X, original.Y);
            SetForegroundWindow(previous);
        }
    }

    private static double IdleSeconds()
    {
        var info = new LASTINPUT { Size = 8 };
        GetLastInputInfo(ref info);
        return unchecked((uint)Environment.TickCount - info.Time) / 1000.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUT { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUT info);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetMessageExtraInfo();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(PcInput.POINT point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
}
#endif
