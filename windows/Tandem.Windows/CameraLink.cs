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
///  PC → telefon, tekst JSON: {"cmd":"start"} – ktoś używa kamery, nadawaj
///                            {"cmd":"stop"}  – nikt nie patrzy, uśpij aparat (bateria)
///                            {"cmd":"keyframe"} – zgubiony obraz, przyślij klatkę kluczową
/// </summary>
public sealed class CameraLink
{
    private const int FrameSize = VirtualCamera.Width * VirtualCamera.Height * 3 / 2;

    private readonly VirtualCamera _camera;
    private readonly object _lock = new();
    private Session? _current;

    public CameraLink(VirtualCamera camera)
    {
        _camera = camera;
        _camera.InUseChanged += inUse => _current?.SendCommand(inUse ? "start" : "stop");
    }

    /// <summary>Telefon jest podłączony (karta Kamera otwarta).</summary>
    public bool PhoneConnected => _current is not null;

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

        var session = new Session(socket, _camera);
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
            session.SendCommand(_camera.InUse ? "start" : "stop");
            await session.RunAsync(cancel);
        }
        finally
        {
            lock (_lock)
            {
                if (_current == session) _current = null;
            }
            session.Dispose();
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
        private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(6) { FullMode = BoundedChannelFullMode.Wait });
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly CancellationTokenSource _abort = new();
        private volatile bool _waitForKeyframe = true;

        public Session(WebSocket socket, VirtualCamera camera)
        {
            _socket = socket;
            _camera = camera;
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
                    if (got != 0) _camera.WriteLiveFrame(output);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                close(decoder);
            }
        }

        public void SendCommand(string cmd)
        {
            var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cmd }));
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
