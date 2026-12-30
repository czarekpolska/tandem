using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem.PcScreen;

/// <summary>
/// Ekran PC na iPhonie (WebSocket /api/pc/screen): obraz monitora leci na telefon, dotyk i klawisze wracają.
/// Nagrywanie i koder pracują tylko, gdy telefon jest połączony, i tylko gdy na ekranie coś się zmienia.
///
/// PC → telefon (binarnie): [1 B typ=1][1 B flagi: 1=kluczowa][4 B numer LE][H.264 Annex-B]
/// PC → telefon (tekst): {"type":"screen","width","height","pixels":[w,h],"monitor":0,"monitors":[{"name","width","height","left","top"}]}
///                       (przychodzi też samo, gdy kursor przeszedł na sąsiedni monitor i obraz poszedł za nim)
///                       {"type":"cursor","x","y","visible"} – lewy górny róg kursora, w pikselach monitora
///                       {"type":"cursor","x","y","visible":false,"drawn":true} – czubek kursora, który jest już w samym obrazie
///                       {"type":"shape","width","height","hotX","hotY","png"} – nowy wygląd kursora
///                       {"type":"state","image":"live"|"locked","input":"ok"|"admin"|"guard","guard":"FACEIT…"}
/// telefon → PC (tekst): {"cmd":"ack","n"} – klatka dotarła · {"cmd":"config","height":0|720|1080,"monitor":0} · {"cmd":"keyframe"}
///                       {"cmd":"move","x","y"} · {"cmd":"button","b","down"} · {"cmd":"click","b","mods"} · {"cmd":"wheel","x","y"}
///                       {"cmd":"touch","p":"down"|"move"|"up"|"cancel","x","y"} · {"cmd":"key","key","mods"} · {"cmd":"text","text"}
///                       {"cmd":"mod","key":"ctrl"|"alt"|"shift"|"win","down"} – klawisz trzymany palcem, powtarzane co 2 s, dopóki leży
/// (musi zgadzać się z PCScreenClient.swift na iPhonie)
/// </summary>
public sealed class PcScreenLink
{
    private const int Fps = 60;

    private readonly object _lock = new();
    private Session? _current;

    public bool Active => _current is not null;

    /// <summary>Telefon otworzył albo zamknął Ekran PC (wątek sieci).</summary>
    public event Action<bool>? ActiveChanged;

    public async Task HandleAsync(WebSocket socket, CancellationToken cancel)
    {
        var session = new Session(socket);
        Session? previous;
        lock (_lock)
        {
            previous = _current;
            _current = session;
        }
        previous?.Abort();
        if (previous is null) ActiveChanged?.Invoke(true);
        try
        {
            await session.RunAsync(cancel);
        }
        finally
        {
            bool last;
            lock (_lock)
            {
                last = _current == session;
                if (last) _current = null;
            }
            if (last) ActiveChanged?.Invoke(false);
        }
    }

    /// <summary>Zamyka podgląd (rozłączenie telefonu albo wyłączenie w Ustawieniach).</summary>
    public void Disconnect() => _current?.Abort();

    private sealed class Session(WebSocket socket)
    {
        private readonly CancellationTokenSource _abort = new();
        private readonly Channel<(byte[] Data, bool Text)> _outgoing = Channel.CreateUnbounded<(byte[], bool)>(new UnboundedChannelOptions { SingleReader = true });
        private readonly AutoResetEvent _wake = new(false);

        // Ustawienia z telefonu (wątek odbierania → wątek obrazu)
        private volatile int _height;
        private volatile int _monitorIndex;
        private volatile bool _keyframe = true;

        // Klatki w drodze: numer i kiedy wyszła
        private readonly Queue<(uint Number, long At)> _flying = new();
        private uint _number;
        private PcInput? _input;
        private string _state = "";

        public async Task RunAsync(CancellationToken cancel)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _abort.Token);
            var stop = linked.Token;
            var thread = new Thread(() => Capture(stop)) { IsBackground = true, Name = "Tandem PC screen", Priority = ThreadPriority.AboveNormal };
            var sending = SendLoop(stop);
            try
            {
                thread.Start();
                await ReceiveLoop(stop);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
            finally
            {
                _abort.Cancel();
                _wake.Set();
                _outgoing.Writer.TryComplete();
                await sending;
                await Task.Run(() => thread.Join(3000));
                _input?.Dispose();
            }
        }

        public void Abort()
        {
            try { _abort.Cancel(); } catch (ObjectDisposedException) { }
        }

        // ---------------------------------------------------------------- sieć

        private async Task SendLoop(CancellationToken cancel)
        {
            try
            {
                await foreach (var (data, text) in _outgoing.Reader.ReadAllAsync(cancel))
                    await socket.SendAsync(data, text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, cancel);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { Abort(); }
        }

        private void Send(object message) => _outgoing.Writer.TryWrite((JsonSerializer.SerializeToUtf8Bytes(message), true));

        private async Task ReceiveLoop(CancellationToken cancel)
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, cancel);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    if (message.Length > 1 << 20) return; // telefon tyle nie wysyła
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                    Handle(doc.RootElement);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { /* nieczytelne – pomijamy */ }
                message.SetLength(0);
            }
        }

        private void Handle(JsonElement json)
        {
            string Text(string name) => json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            double Number(string name) => json.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0;
            List<string> Modifiers() => json.TryGetProperty("mods", out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Select(m => m.GetString() ?? "").Where(m => m is "ctrl" or "alt" or "shift" or "win").Distinct().ToList() : [];

            var input = _input;
            switch (Text("cmd"))
            {
                case "ack":
                    Acknowledge((uint)Number("n"));
                    return;
                case "keyframe":
                    _keyframe = true;
                    _wake.Set();
                    return;
                case "config":
                    _height = Number("height") switch { 720 => 720, 1080 => 1080, _ => 0 };
                    _monitorIndex = (int)Math.Clamp(Number("monitor"), 0, 16);
                    _keyframe = true;
                    _wake.Set();
                    return;
                case "move": input?.Move(Number("x"), Number("y")); return;
                case "wheel": input?.Wheel(Number("x"), Number("y")); return;
                case "button": input?.Button(ButtonName(Text("b")), json.TryGetProperty("down", out var down) && down.ValueKind == JsonValueKind.True); break;
                case "click": input?.Click(ButtonName(Text("b")), Modifiers()); break;
                case "touch": input?.Touch(Text("p"), Number("x"), Number("y")); if (Text("p") == "move") return; break;
                case "mod":
                    if (Text("key") is "ctrl" or "alt" or "shift" or "win")
                        input?.Modifier(Text("key"), json.TryGetProperty("down", out var held) && held.ValueKind == JsonValueKind.True);
                    return;
                case "key": input?.Key(Text("key"), Modifiers()); break;
                case "text": input?.Text(Text("text")); break;
                default: return;
            }
            if (input is not null) ReportState(input, live: true);
        }

        private static string ButtonName(string name) => name is "right" or "middle" ? name : "left";

        /// <summary>Mówi telefonowi, dlaczego obraz albo sterowanie nie działa (tylko gdy coś się zmieniło).</summary>
        private void ReportState(PcInput? input, bool live)
        {
            string? guard = input?.Guard;
            string mode = guard is not null ? "guard" : input is not null && PcInput.ForegroundIsAdmin() ? "admin" : "ok";
            string state = $"{live}/{mode}/{guard}";
            lock (_flying)
            {
                if (state == _state) return;
                _state = state;
            }
            Send(new { type = "state", image = live ? "live" : "locked", input = mode, guard });
        }

        // ---------------------------------------------------------------- tempo

        private void Acknowledge(uint number)
        {
            lock (_flying)
            {
                while (_flying.TryPeek(out var frame) && frame.Number <= number)
                {
                    _flying.Dequeue();
                }
            }
            _wake.Set();
        }

        /// <summary>
        /// Sieć nie nadąża: telefon nie potwierdził jeszcze kilku klatek. Wtedy nie kodujemy następnych, zamiast robić kolejkę –
        /// spada liczba klatek, a opóźnienie zostaje małe.
        /// </summary>
        private bool Congested
        {
            get
            {
                lock (_flying)
                    return _flying.Count >= 8 || _flying.TryPeek(out var oldest) && _flying.Count > 1 && Stopwatch.GetElapsedTime(oldest.At).TotalMilliseconds > 130;
            }
        }

        // ---------------------------------------------------------------- obraz

        private void Capture(CancellationToken stop)
        {
            // Dopóki ktoś patrzy, monitor nie gaśnie i komputer nie zasypia.
            SetThreadExecutionState(0x80000000 | 0x1 | 0x2);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    try { Stream(stop); }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException)
                    {
                        // Ekran blokady, pytanie administratora, zmiana rozdzielczości, uśpiony monitor – próbujemy dalej.
                        Debug.WriteLine("PcScreen: " + ex.Message);
                        ReportState(null, live: false);
                        stop.WaitHandle.WaitOne(400);
                    }
                }
            }
            catch (Exception ex)
            {
                // Błąd tutaj nigdy nie może zamknąć całego Tandem – najwyżej kończymy podgląd.
                Debug.WriteLine("PcScreen: " + ex);
                Abort();
            }
            finally { SetThreadExecutionState(0x80000000); }
        }

        /// <summary>Jeden monitor od otwarcia aż do zmiany ustawień. Wyjątek = obraz przepadł i trzeba zacząć od nowa.</summary>
        private void Stream(CancellationToken stop)
        {
            var monitors = DesktopCapture.Monitors();
            if (monitors.Count == 0) throw new InvalidOperationException("Brak monitora");
            int wantedMonitor = _monitorIndex;
            var monitor = monitors[Math.Min(wantedMonitor, monitors.Count - 1)];

            using var capture = new DesktopCapture(monitor);
            if (_input is null)
            {
                var input = new PcInput(capture.Monitor with { Index = monitor.Index });
                input.Crossed += index =>
                {
                    _monitorIndex = index;
                    _keyframe = true;
                    _wake.Set();
                };
                _input = input;
            }
            else _input.Monitor = capture.Monitor with { Index = monitor.Index };

            H264Encoder? encoder = null;
            byte[] nv12 = [];
            int autoHeight = 1080, wantedHeight = -1;
            int bitrate = 0, maxBitrate = 0;
            long frameTicks = Stopwatch.Frequency / Fps, nextFrame = 0, lastSent = 0, lastGuard = 0;
            long lastDrop = Environment.TickCount64, lastRaise = lastDrop;
            var clock = Stopwatch.StartNew();
            bool dirty = true; // pierwszy obraz idzie od razu, nawet gdy na ekranie nic się nie rusza
            bool gotImage = false;
            int refine = 0;
            string shape = "";
            (int X, int Y) drawnAt = (int.MinValue, 0);
            try
            {
                while (!stop.IsCancellationRequested && _monitorIndex == wantedMonitor)
                {
                    int height = _height == 0 ? autoHeight : _height;
                    if (height != wantedHeight)
                    {
                        wantedHeight = height;
                        capture.Resize(height);
                        encoder?.Dispose();
                        encoder = null;
                        maxBitrate = height <= 720 ? 12_000_000 : 22_000_000;
                        bitrate = bitrate == 0 ? maxBitrate * 2 / 3 : Math.Min(bitrate, maxBitrate);
                        encoder = H264Encoder.Create(capture.Width, capture.Height, Fps, bitrate);
                        nv12 = new byte[capture.Width * capture.Height * 3 / 2];
                        _keyframe = true;
                        Send(new
                        {
                            type = "screen", width = capture.Width, height = capture.Height, pixels = new[] { capture.Monitor.Width, capture.Monitor.Height },
                            monitor = monitor.Index,
                            monitors = monitors.Select(m => new { name = m.Name, width = m.Width, height = m.Height, left = m.Left, top = m.Top }),
                        });
                        lock (_flying) _state = "";
                        ReportState(_input, live: true);
                        dirty = true;
                    }

                    long now = Stopwatch.GetTimestamp();
                    bool congested = Congested;
                    int wait = congested || (dirty && gotImage && now < nextFrame)
                        ? Math.Max(1, (int)((nextFrame - now) * 1000 / Stopwatch.Frequency))
                        : refine > 0 ? 60 : 200;
                    if (dirty && gotImage && !congested && now >= nextFrame) wait = 0;

                    var change = capture.Acquire(wait);
                    if (change.HasFlag(DesktopCapture.Change.CursorShape) && capture.Shape is { } cursor) SendShape(cursor, ref shape);
                    if (change.HasFlag(DesktopCapture.Change.Cursor))
                        Send(new { type = "cursor", x = capture.CursorX, y = capture.CursorY, visible = capture.CursorVisible });
                    if (!capture.CursorVisible && PcInput.CursorOn(capture.Monitor) is { } tip && tip != drawnAt)
                    {
                        // Kursor jest już w obrazie; telefon potrzebuje samego położenia, żeby powiększony obraz jechał za nim.
                        drawnAt = tip;
                        Send(new { type = "cursor", x = tip.X, y = tip.Y, visible = false, drawn = true });
                    }
                    if (change.HasFlag(DesktopCapture.Change.Image))
                    {
                        dirty = gotImage = true;
                        refine = 6;
                    }
                    else if (refine > 0 && !dirty && Environment.TickCount64 - lastSent > 60)
                    {
                        // Obraz stanął: dosyłamy go jeszcze kilka razy, żeby po ruchu tekst zdążył się wyostrzyć.
                        refine--;
                        dirty = true;
                    }

                    if (Environment.TickCount64 - lastGuard > 2000)
                    {
                        lastGuard = Environment.TickCount64;
                        ReportState(_input, live: true);
                    }

                    if (_keyframe && gotImage) dirty = true;
                    now = Stopwatch.GetTimestamp();
                    if (!dirty || !gotImage || now < nextFrame) continue;
                    if (Congested)
                    {
                        long ms = Environment.TickCount64;
                        if (ms - lastDrop > 700)
                        {
                            lastDrop = lastRaise = ms;
                            bitrate = Math.Max(1_200_000, bitrate * 3 / 4);
                            encoder!.SetBitrate(bitrate);
                            if (_height == 0 && bitrate < 2_500_000) autoHeight = 720;
                        }
                        _wake.WaitOne(15);
                        continue;
                    }
                    if (Environment.TickCount64 - lastDrop > 4000 && Environment.TickCount64 - lastRaise > 2000 && bitrate < maxBitrate)
                    {
                        lastRaise = Environment.TickCount64;
                        bitrate = Math.Min(maxBitrate, bitrate * 5 / 4);
                        encoder!.SetBitrate(bitrate);
                        if (autoHeight == 720 && bitrate > 8_000_000) autoHeight = 1080;
                    }

                    dirty = false;
                    nextFrame = Math.Max(nextFrame + frameTicks, now);
                    bool key = _keyframe;
                    _keyframe = false;
                    capture.Read(nv12);
                    foreach (var frame in encoder!.Encode(nv12, nv12.Length, clock.ElapsedTicks * 10_000_000 / Stopwatch.Frequency, key))
                        SendFrame(frame);
                    lastSent = Environment.TickCount64;
                }
            }
            finally { encoder?.Dispose(); }
        }

        private void SendFrame(H264Encoder.Frame frame)
        {
            var packet = new byte[6 + frame.Data.Length];
            packet[0] = 1;
            packet[1] = frame.Key ? (byte)1 : (byte)0;
            uint number = ++_number;
            BitConverter.TryWriteBytes(packet.AsSpan(2), number);
            frame.Data.CopyTo(packet, 6);
            lock (_flying) _flying.Enqueue((number, Stopwatch.GetTimestamp()));
            _outgoing.Writer.TryWrite((packet, false));
        }

        private void SendShape(CursorShape shape, ref string last)
        {
            var png = Png(shape);
            if (png != last) Send(new { type = "shape", width = shape.Width, height = shape.Height, hotX = shape.HotX, hotY = shape.HotY, png });
            last = png;
        }

        private static string Png(CursorShape shape)
        {
            var image = BitmapSource.Create(shape.Width, shape.Height, 96, 96, PixelFormats.Bgra32, null, shape.Bgra, shape.Width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return Convert.ToBase64String(stream.ToArray());
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
