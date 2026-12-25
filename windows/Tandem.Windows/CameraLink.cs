using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Tandem;

/// <summary>
/// Obraz z iPhone'a: telefon łączy się przez WebSocket (/api/camera) i wysyła klatki H.264,
/// PC dekoduje je (TandemCam.dll, Media Foundation) i podaje do "Tandem Camera".
///
/// Protokół:
///  telefon → PC, binarnie: [1 B typ=1][1 B flagi: 1=klatka kluczowa][8 B czas w 100 ns, LE][H.264 Annex-B]
///  telefon → PC, tekst JSON: {"type":"state","settings":{…},"info":{…},"stats":{…}} – stan aparatu (PhoneCamera.cs)
///  PC → telefon, tekst JSON: {"cmd":"start"} – ktoś używa kamery albo jest otwarty podgląd, nadawaj
///                            {"cmd":"stop"}  – nikt nie patrzy, uśpij aparat (bateria)
///                            {"cmd":"keyframe"} – zgubiony obraz, przyślij klatkę kluczową
///                            {"cmd":"set","settings":{…}} – nowe ustawienia z okna PC
///                            {"cmd":"focus","x":0.5,"y":0.5} – ostrość/ekspozycja w punkcie obrazu (0–1)
///                            {"cmd":"consumer","width":1280,"height":720,"fps":60} – format wybrany przez aplikację
/// </summary>
public sealed class CameraLink
{
    private const int FrameSize = VirtualCamera.Width * VirtualCamera.Height * 3 / 2;

    private readonly VirtualCamera _camera;
    private readonly object _lock = new();
    private Session? _current;
    private volatile bool _previewActive;
    private readonly byte[] _previewBuffer = new byte[PreviewConverter.Width * PreviewConverter.Height * 4];
    private int _previewBusy;
    private long _lastPreviewTick;

    public CameraLink(VirtualCamera camera)
    {
        _camera = camera;
        _camera.InUseChanged += _ => UpdateCapture();
        _camera.ConsumerFormatChanged += () => SendConsumer(_current);
    }

    /// <summary>Telefon jest podłączony (karta Kamera otwarta).</summary>
    public bool PhoneConnected => _current is not null;

    /// <summary>Ostatni stan aparatu przysłany przez telefon (null = telefon niepodłączony).</summary>
    public PhoneCameraState? PhoneState { get; private set; }

    /// <summary>Telefon przysłał nowy stan (ustawienia, obiektywy, statystyki). Wątek sieci.</summary>
    public event Action? PhoneStateChanged;

    /// <summary>
    /// Klatka podglądu BGRA <see cref="PreviewConverter.Width"/>×<see cref="PreviewConverter.Height"/> (wątek dekodera).
    /// Odbiorca MUSI zawołać <see cref="PreviewConsumed"/>, gdy skończy z buforem.
    /// </summary>
    public event Action<byte[]>? PreviewFrame;

    /// <summary>Okno PC pokazuje podgląd – iPhone nadaje, nawet gdy żadna aplikacja nie używa kamery.</summary>
    public bool PreviewActive
    {
        get => _previewActive;
        set
        {
            if (_previewActive == value) return;
            _previewActive = value;
            Volatile.Write(ref _previewBusy, 0);
            UpdateCapture();
        }
    }

    public void PreviewConsumed() => Volatile.Write(ref _previewBusy, 0);

    /// <summary>Wysyła ustawienia z okna PC do telefonu.</summary>
    public void SendSettings(PhoneCameraSettings settings)
    {
        if (PhoneState is { } state) state.Settings = settings.Clone();
        _current?.SendJson(new { cmd = "set", settings });
    }

    /// <summary>Koniec parowania: zamyka połączenie kamery ze starym kluczem.</summary>
    public void DisconnectPhone() => _current?.Abort();

    /// <summary>Ostrość i ekspozycja w punkcie obrazu (0–1, tak jak widać go na PC).</summary>
    public void Focus(double x, double y) => _current?.SendJson(new { cmd = "focus", x, y });

    private bool CaptureWanted => _camera.InUse || _previewActive;

    private void UpdateCapture() => _current?.SendCommand(CaptureWanted ? "start" : "stop");

    private void SendConsumer(Session? session)
    {
        if (session is null || _camera.ConsumerFormat is not { } f) return;
        session.SendJson(new { cmd = "consumer", width = f.Width, height = f.Height, fps = f.Fps });
    }

    private void OnPhoneMessage(Session session, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var type) || type.GetString() != "state") return;
            var state = doc.RootElement.Deserialize<PhoneCameraState>(PhoneCameraState.Json);
            if (state is null || _current != session) return;
            PhoneState = state;
            PhoneStateChanged?.Invoke();
        }
        catch (JsonException) { /* nieznana wiadomość – pomijamy */ }
    }

    private void OfferPreview(byte[] nv12)
    {
        if (!_previewActive || PreviewFrame is null) return;
        long now = Environment.TickCount64;
        if (now - _lastPreviewTick < 30) return; // podgląd do ~30 kl./s
        if (Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return; // okno jeszcze rysuje poprzednią
        _lastPreviewTick = now;
        PreviewConverter.Convert(nv12, _previewBuffer);
        if (PreviewFrame is { } handler) handler(_previewBuffer);
        else PreviewConsumed();
    }

    /// <summary>Zmiana: telefon podłączył się / rozłączył (nazwa urządzenia albo null).</summary>
    public event Action<bool>? PhoneConnectionChanged;

    public async Task HandleAsync(WebSocket socket, CancellationToken cancel)
    {
        if (_camera.DecoderLibrary == IntPtr.Zero)
        {
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation,
                _camera.NeedsUpdate ? "Zaktualizuj TandemCam.dll na PC" : "Kamera nie jest zainstalowana na PC", cancel);
            return;
        }

        var session = new Session(socket, _camera, this);
        Session? previous;
        lock (_lock)
        {
            previous = _current;
            _current = session;
        }
        previous?.Abort(); // nowy telefon (albo ponowne połączenie) zastępuje stare
        PhoneConnectionChanged?.Invoke(true);

        try
        {
            SendConsumer(session);
            session.SendCommand(CaptureWanted ? "start" : "stop");
            await session.RunAsync(cancel);
        }
        finally
        {
            bool wasCurrent;
            lock (_lock)
            {
                wasCurrent = _current == session;
                if (wasCurrent) _current = null;
            }
            session.Dispose();
            if (wasCurrent)
            {
                PhoneState = null;
                PhoneStateChanged?.Invoke();
            }
            PhoneConnectionChanged?.Invoke(PhoneConnected);
        }
    }

    private sealed class Session : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr OpenFn(int width, int height);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DecodeFn(IntPtr handle, byte[] data, int length, long time, byte[] output, int outputLength, out int got);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CloseFn(IntPtr handle);

        private readonly WebSocket _socket;
        private readonly VirtualCamera _camera;
        private readonly CameraLink _link;
        private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(6) { FullMode = BoundedChannelFullMode.Wait });
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly CancellationTokenSource _abort = new();
        private volatile bool _waitForKeyframe = true;

        public Session(WebSocket socket, VirtualCamera camera, CameraLink link)
        {
            _socket = socket;
            _camera = camera;
            _link = link;
        }

        public async Task RunAsync(CancellationToken cancel)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _abort.Token);
            var decodeThread = new Thread(() => DecodeLoop(linked.Token)) { IsBackground = true, Name = "Tandem decoder" };
            decodeThread.Start();
            try
            {
                await ReceiveLoop(linked.Token);
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                _frames.Writer.TryComplete();
                decodeThread.Join(2000);
            }
        }

        private async Task ReceiveLoop(CancellationToken cancel)
        {
            var buffer = new byte[256 * 1024];
            var message = new MemoryStreamSlim();
            while (_socket.State == WebSocketState.Open && !cancel.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer, cancel);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Append(buffer, result.Count);
                if (!result.EndOfMessage) continue;

                if (result.MessageType == WebSocketMessageType.Binary && message.Length > 10 && message.Data[0] == 1)
                {
                    bool keyframe = (message.Data[1] & 1) != 0;
                    if (_waitForKeyframe && !keyframe)
                    {
                        // Po zgubionych klatkach dekoder dostaje dopiero następną kluczową.
                    }
                    else if (_frames.Writer.TryWrite(message.ToArray()))
                    {
                        _waitForKeyframe = false;
                    }
                    else
                    {
                        // PC nie nadąża – wyrzucamy kolejkę i prosimy o świeży obraz.
                        while (_frames.Reader.TryRead(out _)) { }
                        _waitForKeyframe = true;
                        SendCommand("keyframe");
                    }
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    _link.OnPhoneMessage(this, Encoding.UTF8.GetString(message.Data, 0, message.Length));
                }
                message.Reset();
            }
        }

        private void DecodeLoop(CancellationToken cancel)
        {
            // Błąd dekodera nigdy nie może zamknąć całego Tandem – najwyżej rozłączamy telefon.
            try { DecodeLoopCore(cancel); }
            catch { Abort(); }
        }

        private void DecodeLoopCore(CancellationToken cancel)
        {
            var lib = _camera.DecoderLibrary;
            var open = Marshal.GetDelegateForFunctionPointer<OpenFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderOpen"));
            var decode = Marshal.GetDelegateForFunctionPointer<DecodeFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderDecode"));
            var close = Marshal.GetDelegateForFunctionPointer<CloseFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderClose"));

            var decoder = open(VirtualCamera.Width, VirtualCamera.Height);
            if (decoder == IntPtr.Zero) { Abort(); return; }
            var output = new byte[FrameSize];
            int errors = 0;
            try
            {
                var reader = _frames.Reader;
                while (!cancel.IsCancellationRequested)
                {
                    if (!reader.TryRead(out var frame))
                    {
                        if (!reader.WaitToReadAsync(cancel).AsTask().GetAwaiter().GetResult()) break;
                        continue;
                    }
                    long time = BitConverter.ToInt64(frame, 2);
                    var payload = frame.AsSpan(10).ToArray();
                    int hr = decode(decoder, payload, payload.Length, time, output, output.Length, out int got);
                    if (hr < 0)
                    {
                        if (++errors % 15 == 1) SendCommand("keyframe");
                        continue;
                    }
                    errors = 0;
                    if (got != 0)
                    {
                        _camera.WriteLiveFrame(output);
                        _link.OfferPreview(output);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                close(decoder);
            }
        }

        public void SendCommand(string cmd) => SendJson(new { cmd });

        public void SendJson(object message)
        {
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, PhoneCameraState.Json));
            _ = Task.Run(async () =>
            {
                await _sendLock.WaitAsync();
                try
                {
                    if (_socket.State == WebSocketState.Open)
                        await _socket.SendAsync(json, WebSocketMessageType.Text, true, CancellationToken.None);
                }
                catch { /* telefon się rozłączył */ }
                finally { _sendLock.Release(); }
            });
        }

        public void Abort()
        {
            try { _abort.Cancel(); } catch { }
        }

        public void Dispose()
        {
            _abort.Dispose();
            _sendLock.Dispose();
        }
    }

    /// <summary>Prosty bufor na składanie wiadomości WebSocket z kawałków.</summary>
    private sealed class MemoryStreamSlim
    {
        public byte[] Data = new byte[512 * 1024];
        public int Length;

        public void Append(byte[] src, int count)
        {
            if (Length + count > Data.Length) Array.Resize(ref Data, Math.Max(Data.Length * 2, Length + count));
            Buffer.BlockCopy(src, 0, Data, Length, count);
            Length += count;
        }

        public byte[] ToArray() => Data.AsSpan(0, Length).ToArray();
        public void Reset() => Length = 0;
    }
}
