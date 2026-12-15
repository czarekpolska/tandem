using System.IO;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Tandem.AirPlay;

/// <summary>
/// Odbiornik AirPlay (klonowanie ekranu iPhone'a) – Tandem udaje Apple TV. iPhone: Centrum sterowania →
/// Klonowanie ekranu → nazwa komputera. Protokół jak w UxPlay/RPiPlay (AirPlay „legacy” z parowaniem
/// Ed25519/X25519 i FairPlay), obraz H.264 przez TCP, dźwięk AAC-ELD przez UDP.
/// Zdarzenia przychodzą z wątków sieciowych – odbiorca sam przechodzi na wątek UI.
/// </summary>
public sealed class AirPlayReceiver : IDisposable
{
    public const int DefaultPort = 7000;
    private const string Model = "AppleTV3,2";
    private const string SourceVersion = "220.68";
    private const string Pi = "2e388006-13ba-4041-9a67-25dd4a43d536";
    // Bity jak w UxPlay (domyślnie): klonowanie, dźwięk, FairPlay, parowanie „legacy”; bez wideo HLS i bez H.265.
    private const ulong Features = 0x5A7FFEE6;

    private readonly string _name;
    private readonly byte[] _deviceIdBytes;
    private readonly Ed25519PrivateKeyParameters _signingKey;
    private readonly byte[] _publicKey;
    private TcpListener? _listener;
    private MdnsAdvertiser? _mdns;
    private CancellationTokenSource? _cts;
    private Session? _active;
    private readonly object _lock = new();

    /// <summary>Stan dla strony „Ekran”: Wyłączony / Gotowy / iPhone połączony / Obraz.</summary>
    public event Action? StateChanged;
    /// <summary>Gotowa klatka BGRA (bufor jest wielokrotnego użytku – skopiuj przed powrotem). Wątek sieciowy.</summary>
    public event Action<byte[], int, int>? FrameReady;
    /// <summary>Dźwięk: zdekodowany PCM 16 bit stereo 44,1 kHz. Wątek sieciowy.</summary>
    public event Action<byte[], int>? AudioReady;
    /// <summary>Głośność z iPhone'a (dB, -144 = wyciszone … 0).</summary>
    public event Action<double>? VolumeChanged;
    public event Action<string>? Log;

    public bool Running { get; private set; }
    public string? Error { get; private set; }
    public string? ClientName { get; private set; }
    public bool Streaming { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public double Fps { get; private set; }
    public string Name => _name;

    /// <summary>Przełącznik „Dźwięk” na stronie Ekran (wyłączony = pakiety dźwięku są pomijane).</summary>
    public bool AudioEnabled { get; set; } = true;
    /// <summary>Format dźwięku z iPhone'a (8 = AAC-ELD przy klonowaniu) i czy umiemy go odtworzyć.</summary>
    public int AudioCodec { get; private set; }
    public bool AudioSupported { get; private set; }

    internal void ReportAudio(int codec, bool supported)
    {
        AudioCodec = codec;
        AudioSupported = supported;
        Log?.Invoke($"AirPlay: dźwięk ct={codec}, dekoder={(supported ? "jest" : "brak")}");
        StateChanged?.Invoke();
    }

    internal void RaiseAudio(byte[] pcm, int bytes) => AudioReady?.Invoke(pcm, bytes);
    internal void LogLine(string line) => Log?.Invoke(line);

    public AirPlayReceiver(string name, byte[] signingSeed, byte[] deviceId)
    {
        _name = name;
        _deviceIdBytes = deviceId;
        _signingKey = new Ed25519PrivateKeyParameters(signingSeed, 0);
        _publicKey = _signingKey.GeneratePublicKey().GetEncoded();
    }

    private string DeviceId => string.Join(":", _deviceIdBytes.Select(b => b.ToString("X2")));

    // ---------------------------------------------------------------- start / stop

    public void Start(int port = DefaultPort)
    {
        if (Running) return;
        Error = null;
        _cts = new CancellationTokenSource();
        try
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
        }
        catch (SocketException ex)
        {
            // Port 7000 zajęty (np. inny odbiornik AirPlay) – bierzemy dowolny wolny; iPhone i tak bierze port z ogłoszenia.
            Log?.Invoke($"Port {port} zajęty ({ex.SocketErrorCode}) – używam innego");
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }
        int actualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _mdns = new MdnsAdvertiser();
        var address = NetworkInfo.LocalIPv4Addresses().Select(IPAddress.Parse).FirstOrDefault();
        bool airplay = _mdns.Register(_name, "_airplay._tcp", actualPort, AirPlayTxt(), address);
        bool raop = _mdns.Register(Convert.ToHexString(_deviceIdBytes) + "@" + _name, "_raop._tcp", actualPort, RaopTxt(), address);
        if (!airplay || !raop) Error = $"Windows nie ogłosił usługi w sieci (kod {MdnsAdvertiser.LastStatus}).";
        Log?.Invoke($"AirPlay: nasłuch na porcie {actualPort}, ogłoszenie airplay={airplay} raop={raop}");

        Running = true;
        _ = AcceptLoopAsync(_listener, _cts.Token);
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch (SocketException) { }
        _mdns?.Dispose();
        _mdns = null;
        lock (_lock) { _active?.Dispose(); _active = null; }
        ClientName = null;
        Streaming = false;
        StateChanged?.Invoke();
    }

    public void Dispose() => Stop();

    /// <summary>Rozłącz bieżący iPhone (przycisk „Zakończ” na stronie Ekran).</summary>
    public void Disconnect()
    {
        lock (_lock) { _active?.Dispose(); _active = null; }
        ClientName = null;
        Streaming = false;
        StateChanged?.Invoke();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancel); }
            catch (Exception) { return; }
            client.NoDelay = true;
            var session = new Session(this, client);
            _ = Task.Run(() => session.RunAsync(cancel), cancel);
        }
    }

    // ---------------------------------------------------------------- TXT (ogłoszenie)

    private string FeaturesText => $"0x{Features & 0xFFFFFFFF:X},0x{Features >> 32:X}";

    private List<KeyValuePair<string, string>> AirPlayTxt() =>
    [
        new("deviceid", DeviceId),
        new("features", FeaturesText),
        new("pw", "false"),
        new("flags", "0x4"),
        new("model", Model),
        new("pk", Convert.ToHexString(_publicKey).ToLowerInvariant()),
        new("pi", Pi),
        new("srcvers", SourceVersion),
        new("vv", "2"),
    ];

    private List<KeyValuePair<string, string>> RaopTxt() =>
    [
        new("ch", "2"), new("cn", "0,1,2,3"), new("da", "true"), new("et", "0,3,5"), new("vv", "2"),
        new("ft", FeaturesText), new("am", Model), new("md", "0,1,2"), new("rhd", "5.6.0.0"),
        new("pw", "false"), new("sf", "0x4"), new("sr", "44100"), new("ss", "16"), new("sv", "false"),
        new("tp", "UDP"), new("txtvers", "1"), new("vs", SourceVersion), new("vn", "65537"),
        new("pk", Convert.ToHexString(_publicKey).ToLowerInvariant()),
    ];

    private static byte[] TxtBytes(List<KeyValuePair<string, string>> txt)
    {
        var ms = new MemoryStream();
        foreach (var (k, v) in txt)
        {
            var entry = Encoding.UTF8.GetBytes(k + "=" + v);
            ms.WriteByte((byte)entry.Length);
            ms.Write(entry);
        }
        return ms.ToArray();
    }

    // ---------------------------------------------------------------- jedno połączenie z iPhone'em

    private sealed class Session(AirPlayReceiver owner, TcpClient client) : IDisposable
    {
        private readonly NetworkStream _stream = client.GetStream();
        private readonly FairPlay _fairPlay = new();
        private X25519PrivateKeyParameters? _ecdhOurs;
        private byte[]? _ecdhTheirs;
        private byte[]? _edTheirs;
        private byte[]? _sharedSecret;
        private byte[]? _aesKey;
        private byte[]? _aesIv;
        private IPAddress RemoteAddress => ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        private TcpListener? _mirrorListener;
        private MirrorStream? _mirror;
        private AudioStream? _audio;
        private UdpClient? _timing;
        private CancellationTokenSource? _timingCts;
        private bool _disposed;

        public async Task RunAsync(CancellationToken cancel)
        {
            var reader = new RtspReader(_stream);
            try
            {
                while (!cancel.IsCancellationRequested && !_disposed)
                {
                    var request = await reader.ReadAsync(cancel);
                    if (request is null) break;
                    var response = Handle(request);
                    await _stream.WriteAsync(response.Serialize(request), cancel);
                    if (response.Close) break;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or FormatException)
            {
                owner.Log?.Invoke("AirPlay: połączenie zakończone – " + ex.Message);
            }
            finally
            {
                Dispose();
                lock (owner._lock)
                {
                    if (owner._active == this)
                    {
                        owner._active = null;
                        owner.ClientName = null;
                        owner.Streaming = false;
                        owner.StateChanged?.Invoke();
                    }
                }
            }
        }

        private RtspResponse Handle(RtspRequest r)
        {
            if (r.Path != "/feedback" && r.Method != "SET_PARAMETER") owner.Log?.Invoke($"AirPlay ← {r.Method} {r.Path} ({r.Body.Length} B)");
            switch (r.Method, r.Path)
            {
                case ("GET", "/info"):
                    return Info(r);
                case ("POST", "/pair-setup"):
                    return r.Body.Length == 32 ? RtspResponse.Binary(owner._publicKey) : RtspResponse.Status(400, "Bad Request");
                case ("POST", "/pair-verify"):
                    return PairVerify(r);
                case ("POST", "/fp-setup"):
                {
                    var reply = _fairPlay.Setup(r.Body);
                    return reply is null ? RtspResponse.Status(400, "Bad Request") : RtspResponse.Binary(reply);
                }
                case ("OPTIONS", _):
                    return new RtspResponse { Headers = { ["Public"] = "SETUP, RECORD, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER" } };
                case ("SETUP", _):
                    return Setup(r);
                case ("GET_PARAMETER", _):
                    return new RtspResponse { ContentType = "text/parameters", Body = "volume: 0.000000\r\n"u8.ToArray() };
                case ("SET_PARAMETER", _):
                {
                    var text = Encoding.ASCII.GetString(r.Body);
                    if (text.StartsWith("volume: ") && double.TryParse(text[8..].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var vol))
                        owner.VolumeChanged?.Invoke(vol);
                    return new RtspResponse();
                }
                case ("RECORD", _):
                    return new RtspResponse { Headers = { ["Audio-Latency"] = "0", ["Audio-Jack-Status"] = "connected; type=analog" } };
                case ("TEARDOWN", _):
                    return Teardown(r);
                default:
                    return new RtspResponse(); // feedback, FLUSH, audioMode itp. – wystarczy „OK”
            }
        }

        private RtspResponse Info(RtspRequest r)
        {
            var result = new Dictionary<string, object?>();
            if (r.Header("Content-Type")?.Contains("bplist") == true)
            {
                // Pierwsze zapytanie: tylko TXT z ogłoszenia.
                try
                {
                    var req = BinaryPlist.ReadDict(r.Body);
                    if (req.TryGetValue("qualifier", out var q) && q is List<object?> { Count: > 0 } list && list[0] is string s)
                    {
                        if (s == "txtAirPlay") result["txtAirPlay"] = TxtBytes(owner.AirPlayTxt());
                        if (s == "txtRAOP") result["txtRAOP"] = TxtBytes(owner.RaopTxt());
                    }
                }
                catch (FormatException) { }
                return RtspResponse.Plist(result);
            }

            result["deviceID"] = owner.DeviceId;
            result["macAddress"] = owner.DeviceId;
            result["pk"] = owner._publicKey;
            result["features"] = (long)Features;
            result["name"] = owner._name;
            result["pi"] = Pi;
            result["vv"] = 2L;
            result["statusFlags"] = 68L;
            result["keepAliveLowPower"] = true;
            result["sourceVersion"] = SourceVersion;
            result["keepAliveSendStatsAsBody"] = true;
            result["model"] = Model;
            result["initialVolume"] = 0.0;
            result["audioLatencies"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = 100L, ["inputLatencyMicros"] = 0L, ["audioType"] = "default", ["outputLatencyMicros"] = false },
                new Dictionary<string, object?> { ["type"] = 101L, ["audioType"] = "default", ["inputLatencyMicros"] = 0L, ["outputLatencyMicros"] = false },
            };
            result["audioFormats"] = new List<object?>
            {
                new Dictionary<string, object?> { ["audioOutputFormats"] = 0x3fffffcL, ["type"] = 100L, ["audioInputFormats"] = 0x3fffffcL },
                new Dictionary<string, object?> { ["audioOutputFormats"] = 0x3fffffcL, ["type"] = 101L, ["audioInputFormats"] = 0x3fffffcL },
            };
            result["displays"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["uuid"] = "e0ff8a27-6738-3d56-8a16-cc53aacee925",
                    ["widthPhysical"] = 0L, ["heightPhysical"] = 0L,
                    ["width"] = 1920L, ["height"] = 1080L, ["widthPixels"] = 1920L, ["heightPixels"] = 1080L,
                    ["rotation"] = false, ["refreshRate"] = 1.0 / 60, ["maxFPS"] = 60L, ["overscanned"] = false, ["features"] = 14L,
                },
            };
            return RtspResponse.Plist(result);
        }

        // Parowanie „legacy”: wymiana kluczy X25519, podpisy Ed25519 zaszyfrowane AES-CTR (klucz z SHA-512 wspólnego sekretu).
        private RtspResponse PairVerify(RtspRequest r)
        {
            var data = r.Body;
            if (data.Length < 4) return RtspResponse.Status(400, "Bad Request");
            if (data[0] == 1)
            {
                if (data.Length != 4 + 32 + 32) return RtspResponse.Status(400, "Bad Request");
                _ecdhTheirs = data.AsSpan(4, 32).ToArray();
                _edTheirs = data.AsSpan(36, 32).ToArray();
                _ecdhOurs = new X25519PrivateKeyParameters(new SecureRandom());
                var ours = _ecdhOurs.GeneratePublicKey().GetEncoded();
                var agreement = new X25519Agreement();
                agreement.Init(_ecdhOurs);
                _sharedSecret = new byte[32];
                agreement.CalculateAgreement(new X25519PublicKeyParameters(_ecdhTheirs, 0), _sharedSecret, 0);

                var message = ours.Concat(_ecdhTheirs).ToArray();
                var signer = new Ed25519Signer();
                signer.Init(true, owner._signingKey);
                signer.BlockUpdate(message, 0, message.Length);
                var signature = signer.GenerateSignature();
                using (var aes = PairCipher()) aes.Process(signature);
                return RtspResponse.Binary(ours.Concat(signature).ToArray());
            }
            if (data.Length != 4 + 64 || _sharedSecret is null || _ecdhOurs is null || _ecdhTheirs is null || _edTheirs is null)
                return RtspResponse.Status(400, "Bad Request");
            var theirSignature = data.AsSpan(4, 64).ToArray();
            using (var aes = PairCipher())
            {
                aes.Process(new byte[64]); // „pusta” runda – strumień przesunięty o nasz podpis
                aes.Process(theirSignature);
            }
            var verifyMessage = _ecdhTheirs.Concat(_ecdhOurs.GeneratePublicKey().GetEncoded()).ToArray();
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(_edTheirs, 0));
            verifier.BlockUpdate(verifyMessage, 0, verifyMessage.Length);
            if (!verifier.VerifySignature(theirSignature))
            {
                owner.Log?.Invoke("AirPlay: błędny podpis przy parowaniu");
                return RtspResponse.Status(470, "Connection Authorization Required");
            }
            return RtspResponse.Binary([]);
        }

        private AesCtrStream PairCipher()
        {
            var key = SHA512.HashData("Pair-Verify-AES-Key"u8.ToArray().Concat(_sharedSecret!).ToArray());
            var iv = SHA512.HashData("Pair-Verify-AES-IV"u8.ToArray().Concat(_sharedSecret!).ToArray());
            return new AesCtrStream(key.AsSpan(0, 16), iv.AsSpan(0, 16));
        }

        private RtspResponse Setup(RtspRequest r)
        {
            Dictionary<string, object?> req;
            try { req = BinaryPlist.ReadDict(r.Body); }
            catch (FormatException) { return RtspResponse.Status(400, "Bad Request"); }
            var result = new Dictionary<string, object?>();

            if (req.Data("ekey") is { } ekey && req.Data("eiv") is { } eiv)
            {
                // SETUP 1: klucze i zegar. Jeden iPhone naraz – nowy wypiera poprzedni.
                lock (owner._lock)
                {
                    if (owner._active != this) owner._active?.Dispose();
                    owner._active = this;
                    owner.ClientName = req.Str("name") ?? "iPhone";
                }
                owner.StateChanged?.Invoke();

                var key = _fairPlay.DecryptKey(ekey);
                if (key is null)
                {
                    owner.Log?.Invoke("AirPlay: FairPlay nie odszyfrował klucza (stara TandemCam.dll?)");
                    owner.Error = NativeTandem.HasAirPlay ? "Nie udało się odszyfrować obrazu (FairPlay)." : "Zaktualizuj Tandem – brakuje nowej części kamery (TandemCam.dll).";
                    return RtspResponse.Status(400, "Bad Request");
                }
                if (_sharedSecret is not null) key = SHA512.HashData(key.Concat(_sharedSecret).ToArray()).AsSpan(0, 16).ToArray();
                _aesKey = key;
                _aesIv = eiv;

                int timingPort = (int)(req.Int("timingPort") ?? 0);
                _timing = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                _timingCts = new CancellationTokenSource();
                if (timingPort > 0) _ = TimingLoopAsync(new IPEndPoint(RemoteAddress, timingPort), _timingCts.Token);
                result["timingPort"] = (long)((IPEndPoint)_timing.Client.LocalEndPoint!).Port;
                result["eventPort"] = 0L;
            }

            if (req.TryGetValue("streams", out var s) && s is List<object?> streams)
            {
                var replies = new List<object?>();
                foreach (var item in streams.OfType<Dictionary<string, object?>>())
                {
                    long type = item.Int("type") ?? 0;
                    if (type == 110 && _aesKey is not null)
                    {
                        ulong connectionId = unchecked((ulong)(item.Int("streamConnectionID") ?? 0));
                        _mirror?.Dispose();
                        _mirrorListener?.Stop();
                        _mirrorListener = new TcpListener(IPAddress.Any, 0);
                        _mirrorListener.Start();
                        _mirror = new MirrorStream(owner, _aesKey, connectionId);
                        _ = _mirror.AcceptAsync(_mirrorListener);
                        replies.Add(new Dictionary<string, object?> { ["dataPort"] = (long)((IPEndPoint)_mirrorListener.LocalEndpoint).Port, ["type"] = 110L });
                    }
                    else if (type == 96 && _aesKey is not null && _aesIv is not null)
                    {
                        int ct = (int)(item.Int("ct") ?? 0);
                        int spf = (int)(item.Int("spf") ?? 480);
                        _audio?.Dispose();
                        int remoteControl = (int)(item.Int("controlPort") ?? 0);
                        _audio = new AudioStream(owner, _aesKey, _aesIv, ct, spf,
                            remoteControl > 0 ? new IPEndPoint(RemoteAddress, remoteControl) : null);
                        replies.Add(new Dictionary<string, object?>
                        {
                            ["dataPort"] = (long)_audio.DataPort, ["controlPort"] = (long)_audio.ControlPort, ["type"] = 96L,
                        });
                    }
                }
                result["streams"] = replies;
            }
            return RtspResponse.Plist(result);
        }

        private RtspResponse Teardown(RtspRequest r)
        {
            bool audio = false, video = false;
            try
            {
                if (r.Body.Length > 0 && BinaryPlist.ReadDict(r.Body).TryGetValue("streams", out var s) && s is List<object?> list)
                    foreach (var item in list.OfType<Dictionary<string, object?>>())
                    {
                        if (item.Int("type") == 96) audio = true;
                        if (item.Int("type") == 110) video = true;
                    }
            }
            catch (FormatException) { }

            if (audio && !video)
            {
                _audio?.Dispose();
                _audio = null;
                return new RtspResponse();
            }
            // Koniec obrazu albo całej sesji (iOS 27 przy końcu klonowania wysyła TEARDOWN bez listy).
            _mirror?.Dispose();
            _mirror = null;
            owner.Streaming = false;
            owner.StateChanged?.Invoke();
            if (!audio && !video)
            {
                _audio?.Dispose();
                _audio = null;
            }
            return new RtspResponse { Headers = { ["Connection"] = "close" } };
        }

        /// <summary>Zegar (NTP): co 3 s pytamy iPhone'a o czas – bez tego część wersji iOS przerywa klonowanie.</summary>
        private async Task TimingLoopAsync(IPEndPoint remote, CancellationToken cancel)
        {
            var request = new byte[32];
            request[0] = 0x80; request[1] = 0xd2; request[3] = 0x07;
            while (!cancel.IsCancellationRequested && _timing is { } udp)
            {
                var now = DateTime.UtcNow - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                ulong seconds = (ulong)now.TotalSeconds;
                ulong fraction = (ulong)((now.TotalSeconds - Math.Floor(now.TotalSeconds)) * 4294967296.0);
                BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(24), (uint)seconds);
                BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(28), (uint)fraction);
                try
                {
                    await udp.SendAsync(request, remote, cancel);
                    // Odpowiedzi nie potrzebujemy (obraz pokazujemy od razu) – tylko je zbieramy.
                    while (udp.Available > 0) udp.Receive(ref remote);
                    await Task.Delay(3000, cancel);
                }
                catch (Exception) { return; }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _mirror?.Dispose();
            _audio?.Dispose();
            try { _mirrorListener?.Stop(); } catch (SocketException) { }
            _timingCts?.Cancel();
            _timing?.Dispose();
            try { client.Close(); } catch (Exception) { }
        }
    }

    // ---------------------------------------------------------------- strumień obrazu (TCP)

    private sealed class MirrorStream(AirPlayReceiver owner, byte[] aesKey, ulong connectionId) : IDisposable
    {
        private TcpClient? _client;
        private bool _disposed;
        private MirrorDecoder? _decoder;

        public async Task AcceptAsync(TcpListener listener)
        {
            try
            {
                _client = await listener.AcceptTcpClientAsync();
                listener.Stop();
                await Task.Run(Read);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                owner.Log?.Invoke("AirPlay: obraz zakończony – " + ex.Message);
            }
            finally
            {
                if (!_disposed)
                {
                    owner.Streaming = false;
                    owner.StateChanged?.Invoke();
                }
                Dispose();
            }
        }

        private void Read()
        {
            var stream = _client!.GetStream();
            var key = SHA512.HashData(Encoding.ASCII.GetBytes("AirPlayStreamKey" + connectionId).Concat(aesKey).ToArray());
            var iv = SHA512.HashData(Encoding.ASCII.GetBytes("AirPlayStreamIV" + connectionId).Concat(aesKey).ToArray());
            using var cipher = new AesCtrStream(key.AsSpan(0, 16), iv.AsSpan(0, 16));
            // Dekoder należy tylko do tego wątku: tworzymy i zamykamy go tutaj (zamknięcie z innego wątku
            // w trakcie dekodowania kończyło się crashem przy końcu klonowania).
            using var decoder = new MirrorDecoder();
            _decoder = decoder;

            var header = new byte[128];
            byte[] payload = new byte[256 * 1024];
            byte[]? parameterSets = null;
            var annexB = new MemoryStream();
            var frameTimes = new Queue<long>();
            long frameNo = 0;

            while (!_disposed)
            {
                ReadExactly(stream, header, 128);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size < 0 || size > 32 * 1024 * 1024) throw new IOException("Zły rozmiar pakietu obrazu");
                if (payload.Length < size) payload = new byte[Math.Max(size, payload.Length * 2)];
                ReadExactly(stream, payload, size);

                switch (header[4])
                {
                    case 0x00: // zaszyfrowana klatka (NAL z długościami jak w MP4)
                    {
                        cipher.Process(payload.AsSpan(0, size));
                        annexB.SetLength(0);
                        if (parameterSets is not null)
                        {
                            annexB.Write(parameterSets);
                            parameterSets = null;
                        }
                        int pos = 0;
                        while (pos + 4 <= size)
                        {
                            int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(pos));
                            if (len <= 0 || pos + 4 + len > size) break;
                            annexB.Write([0, 0, 0, 1]);
                            annexB.Write(payload, pos + 4, len);
                            pos += 4 + len;
                        }
                        if (annexB.Length == 0) break;
                        if (!owner.Streaming)
                        {
                            owner.Streaming = true;
                            owner.StateChanged?.Invoke();
                        }
                        var frame = _decoder.Decode(annexB.GetBuffer(), (int)annexB.Length, frameNo++ * 166666);
                        if (frame is not null)
                        {
                            long now = Environment.TickCount64;
                            frameTimes.Enqueue(now);
                            while (frameTimes.Count > 0 && now - frameTimes.Peek() > 1000) frameTimes.Dequeue();
                            owner.Fps = frameTimes.Count;
                            if (owner.VideoWidth != frame.Value.Width || owner.VideoHeight != frame.Value.Height)
                            {
                                owner.VideoWidth = frame.Value.Width;
                                owner.VideoHeight = frame.Value.Height;
                                owner.StateChanged?.Invoke();
                            }
                            owner.FrameReady?.Invoke(frame.Value.Pixels, frame.Value.Width, frame.Value.Height);
                        }
                        break;
                    }
                    case 0x01: // SPS + PPS (bez szyfrowania), format avcC
                    {
                        if (size < 11) break;
                        int spsSize = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(6));
                        if (spsSize + 11 > size) break;
                        int ppsSize = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(9 + spsSize));
                        if (spsSize + 11 + ppsSize > size) break;
                        var ps = new MemoryStream();
                        ps.Write([0, 0, 0, 1]);
                        ps.Write(payload, 8, spsSize);
                        ps.Write([0, 0, 0, 1]);
                        ps.Write(payload, 11 + spsSize, ppsSize);
                        parameterSets = ps.ToArray();
                        owner.Log?.Invoke($"AirPlay: nowy format obrazu {BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(40))}×{BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(44))}");
                        break;
                    }
                    default: // 0x02 sygnał życia, 0x05 informacje – pomijamy
                        break;
                }
            }
        }

        private static void ReadExactly(NetworkStream s, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buffer, read, count - read);
                if (n <= 0) throw new IOException("iPhone zakończył klonowanie");
                read += n;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _client?.Close(); } catch (Exception) { }
            // _decoder zamyka wątek Read (using) – tu tylko przerywamy połączenie.
        }
    }
}

// ---------------------------------------------------------------- RTSP

internal sealed class RtspRequest
{
    public string Method = "";
    public string Path = "";
    public string Protocol = "RTSP/1.0";
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body = [];
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

internal sealed class RtspResponse
{
    public int Code = 200;
    public string Reason = "OK";
    public string? ContentType;
    public byte[] Body = [];
    public bool Close => Headers.TryGetValue("Connection", out var c) && c == "close";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static RtspResponse Status(int code, string reason) => new() { Code = code, Reason = reason };
    public static RtspResponse Binary(byte[] body) => new() { ContentType = "application/octet-stream", Body = body };
    public static RtspResponse Plist(Dictionary<string, object?> plist) =>
        new() { ContentType = "application/x-apple-binary-plist", Body = BinaryPlist.Write(plist) };

    public byte[] Serialize(RtspRequest request)
    {
        var sb = new StringBuilder();
        sb.Append(request.Protocol.StartsWith("HTTP") ? "HTTP/1.1" : "RTSP/1.0").Append(' ').Append(Code).Append(' ').Append(Reason).Append("\r\n");
        if (request.Header("CSeq") is { } cseq) sb.Append("CSeq: ").Append(cseq).Append("\r\n");
        sb.Append("Server: AirTunes/220.68\r\n");
        foreach (var (k, v) in Headers) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        if (ContentType is not null) sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(Body.Length).Append("\r\n\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        var all = new byte[head.Length + Body.Length];
        head.CopyTo(all, 0);
        Body.CopyTo(all, head.Length);
        return all;
    }
}

/// <summary>Czyta kolejne zapytania RTSP/HTTP (nagłówki + treść wg Content-Length) z jednego połączenia.</summary>
internal sealed class RtspReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start, _end;

    public async Task<RtspRequest?> ReadAsync(CancellationToken cancel)
    {
        // Nagłówki do pustej linii.
        int headerEnd;
        while ((headerEnd = FindHeaderEnd()) < 0)
        {
            if (!await FillAsync(cancel)) return null;
        }
        var head = Encoding.ASCII.GetString(_buffer, _start, headerEnd - _start);
        _start = headerEnd + 4;
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 3) throw new FormatException("Zła linia RTSP: " + lines[0]);
        var request = new RtspRequest { Method = first[0], Path = first[1], Protocol = first[2] };
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) request.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        int length = int.TryParse(request.Header("Content-Length"), out var l) ? l : 0;
        if (length < 0 || length > 16 * 1024 * 1024) throw new FormatException("Zła długość treści");
        var body = new byte[length];
        int copied = 0;
        while (copied < length)
        {
            if (_start == _end && !await FillAsync(cancel)) return null;
            int n = Math.Min(length - copied, _end - _start);
            Array.Copy(_buffer, _start, body, copied, n);
            _start += n;
            copied += n;
        }
        request.Body = body;
        return request;
    }

    private int FindHeaderEnd()
    {
        for (int i = _start; i + 3 < _end; i++)
            if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n') return i;
        return -1;
    }

    private async Task<bool> FillAsync(CancellationToken cancel)
    {
        if (_start > 0)
        {
            Array.Copy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        if (_end == _buffer.Length) throw new FormatException("Za długie nagłówki");
        int n = await stream.ReadAsync(_buffer.AsMemory(_end), cancel);
        if (n <= 0) return false;
        _end += n;
        return true;
    }
}
