using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Tandem.AirPlay;

/// <summary>
/// Klonowanie ekranu iPhone'a w Tandem: odbiornik AirPlay + obraz do okna/strony + dźwięk przez głośniki PC.
/// Jedna instancja w App. Zdarzenia dla UI zawsze na wątku UI.
/// </summary>
public sealed class ScreenMirroring : IDisposable
{
    private readonly Config _config;
    private readonly Dispatcher _ui;
    private AirPlayReceiver? _receiver;

    // Obraz: wątek sieciowy kopiuje klatkę do _pending, UI przepisuje do WriteableBitmap (najnowsza wygrywa).
    private readonly object _frameLock = new();
    private byte[]? _pending;
    private int _pendingWidth, _pendingHeight;
    private bool _uiScheduled;

    // Dźwięk
#pragma warning disable CS0618
    private WasapiOut? _output;
#pragma warning restore CS0618
    private JitterBuffer? _buffer;
    private VolumeSampleProvider? _volumeProvider;
    private float _volume = 1f;
    private long _lastBufferLog;

    /// <summary>Obraz z iPhone'a (podmieniany, gdy zmienia się rozmiar – np. obrót telefonu).</summary>
    public WriteableBitmap? Frame { get; private set; }

    public event Action? StateChanged;
    public event Action? FrameChanged;
    /// <summary>Rozpoczęło się nowe klonowanie (pierwsza klatka) – App otwiera okno.</summary>
    public event Action? MirroringStarted;

    private readonly List<string> _log = [];
    public IReadOnlyList<string> RecentLog { get { lock (_log) return _log.ToList(); } }

    public ScreenMirroring(Config config, Dispatcher ui)
    {
        _config = config;
        _ui = ui;
    }

    public bool Running => _receiver?.Running == true;
    public bool Streaming => _receiver?.Streaming == true;
    public string? ClientName => _receiver?.ClientName;
    public string? Error => _receiver?.Error;
    public string Name => _receiver?.Name ?? DefaultName;
    public int Width => _receiver?.VideoWidth ?? 0;
    public int Height => _receiver?.VideoHeight ?? 0;
    public double Fps => _receiver?.Fps ?? 0;
    public bool AudioSupported => _receiver?.AudioSupported == true;
    public int AudioCodec => _receiver?.AudioCodec ?? 0;
    public static bool NativeReady => NativeTandem.HasAirPlay;
    public static bool AudioLibraryReady => AacEldDecoder.LibraryAvailable;

    public string DefaultName => string.IsNullOrWhiteSpace(_config.ScreenName) ? Environment.MachineName + " (Tandem)" : _config.ScreenName!;

    public void Start()
    {
        if (_receiver is not null || !_config.ScreenMirroring) return;
        if (string.IsNullOrEmpty(_config.AirPlayKey) || string.IsNullOrEmpty(_config.AirPlayDeviceId))
        {
            _config.AirPlayKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var id = RandomNumberGenerator.GetBytes(6);
            id[0] = (byte)((id[0] & 0xFE) | 0x02); // adres „lokalnie administrowany”, jak w wirtualnych kartach sieciowych
            _config.AirPlayDeviceId = Convert.ToBase64String(id);
            _config.Save();
        }
        _receiver = new AirPlayReceiver(DefaultName, Convert.FromBase64String(_config.AirPlayKey!), Convert.FromBase64String(_config.AirPlayDeviceId!))
        {
            AudioEnabled = _config.ScreenAudio,
        };
        _receiver.StateChanged += OnReceiverState;
        _receiver.FrameReady += OnFrame;
        _receiver.AudioReady += OnAudio;
        _receiver.VolumeChanged += db => _volume = db <= -144 ? 0f : (float)Math.Clamp((db + 30) / 30, 0, 1);
        _receiver.Log += AddLog;
        try { _receiver.Start(); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            AddLog("Nie udało się uruchomić odbiornika: " + ex.Message);
        }
        RaiseState();
    }

    public void Stop()
    {
        if (_receiver is null) return;
        _receiver.StateChanged -= OnReceiverState;
        _receiver.FrameReady -= OnFrame;
        _receiver.AudioReady -= OnAudio;
        _receiver.Stop();
        _receiver = null;
        StopAudio();
        RaiseState();
    }

    /// <summary>Zmiana nazwy albo włączenie/wyłączenie – odbiornik ogłasza się od nowa.</summary>
    public void Restart()
    {
        Stop();
        Start();
    }

    public void Disconnect() => _receiver?.Disconnect();

    public void SetAudio(bool enabled)
    {
        _config.ScreenAudio = enabled;
        _config.Save();
        if (_receiver is not null) _receiver.AudioEnabled = enabled;
        if (!enabled) StopAudio();
        RaiseState();
    }

    /// <summary>Suwak głośności jako wzmocnienie; kwadrat, bo ucho słyszy głośność nieliniowo.</summary>
    private float UserVolume
    {
        get
        {
            float v = Math.Clamp(_config.ScreenVolume, 0, 100) / 100f;
            return v * v;
        }
    }

    private void AddLog(string line)
    {
        lock (_log)
        {
            _log.Add($"{DateTime.Now:HH:mm:ss} {line}");
            if (_log.Count > 200) _log.RemoveRange(0, _log.Count - 200);
        }
    }

    private bool _wasStreaming;

    private void OnReceiverState()
    {
        bool streaming = Streaming;
        if (!streaming && _wasStreaming)
        {
            StopAudio();
            _ui.BeginInvoke(ClearFrame); // następne klonowanie znowu otworzy okno
        }
        _wasStreaming = streaming;
        RaiseState();
    }

    private void RaiseState() => _ui.BeginInvoke(() => StateChanged?.Invoke());

    // ---------------------------------------------------------------- obraz

    private void OnFrame(byte[] pixels, int width, int height)
    {
        lock (_frameLock)
        {
            int size = width * height * 4;
            if (_pending is null || _pending.Length != size) _pending = new byte[size];
            Buffer.BlockCopy(pixels, 0, _pending, 0, size);
            _pendingWidth = width;
            _pendingHeight = height;
            if (_uiScheduled) return;
            _uiScheduled = true;
        }
        _ui.BeginInvoke(DispatcherPriority.Render, ShowPending);
    }

    private void ShowPending()
    {
        byte[] pixels;
        int width, height;
        lock (_frameLock)
        {
            _uiScheduled = false;
            if (_pending is null) return;
            pixels = _pending;
            width = _pendingWidth;
            height = _pendingHeight;
        }
        bool first = Frame is null;
        if (Frame is null || Frame.PixelWidth != width || Frame.PixelHeight != height)
        {
            Frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            FrameChanged?.Invoke();
        }
        lock (_frameLock)
        {
            Frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        }
        if (first) MirroringStarted?.Invoke();
    }

    /// <summary>Koniec klonowania – czyścimy obraz (następne klonowanie znowu otworzy okno).</summary>
    public void ClearFrame()
    {
        Frame = null;
        FrameChanged?.Invoke();
    }

    // ---------------------------------------------------------------- dźwięk

    private readonly object _audioLock = new();

    private void OnAudio(byte[] pcm, int bytes)
    {
        lock (_audioLock) OnAudioLocked(pcm, bytes);
    }

    private void OnAudioLocked(byte[] pcm, int bytes)
    {
        if (!_config.ScreenAudio) return;
        if (_output is null)
        {
            try
            {
                _buffer = new JitterBuffer(new WaveFormat(44100, 16, 2));
                _volumeProvider = new VolumeSampleProvider(_buffer.ToSampleProvider());
#pragma warning disable CS0618 // WasapiOut: prosty i wystarczy (60 ms bufora)
                _output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 100);
#pragma warning restore CS0618
                _output.Init(_volumeProvider);
                _output.Play();
            }
            catch (Exception ex)
            {
                AddLog("Dźwięk: nie mogę otworzyć głośników – " + ex.Message);
                StopAudio();
                return;
            }
        }
        if (_volumeProvider is not null) _volumeProvider.Volume = _volume * UserVolume;
        _buffer!.Add(pcm, bytes);
        if (Environment.TickCount64 - _lastBufferLog > 5000)
        {
            _lastBufferLog = Environment.TickCount64;
            AddLog($"Głośniki 5 s: zapas {_buffer.BufferedMs} ms, przerwy {_buffer.Underruns}, przycięcia {_buffer.Trims}");
            _buffer.Underruns = _buffer.Trims = 0;
        }
    }

    private void StopAudio()
    {
        lock (_audioLock) StopAudioLocked();
    }

    private void StopAudioLocked()
    {
        try { _output?.Stop(); } catch (Exception) { }
        _output?.Dispose();
        _output = null;
        _buffer = null;
        _volumeProvider = null;
    }

    public void Dispose()
    {
        Stop();
    }
}

/// <summary>
/// Bufor na nierówno przychodzący dźwięk (Wi-Fi): gra dopiero po zebraniu ~200 ms, po wyczerpaniu zbiera zapas
/// od nowa (zamiast trzeszczeć), a gdy zaległości urosną ponad ~600 ms, wyrzuca najstarsze do ~200 ms (dźwięk nie odstaje od obrazu).
/// </summary>
internal sealed class JitterBuffer(WaveFormat format) : IWaveProvider
{
    private readonly byte[] _ring = new byte[format.AverageBytesPerSecond * 4];
    private int _read, _count;
    private bool _priming = true;
    private readonly int _target = format.AverageBytesPerSecond / 5 / 4 * 4;       // 200 ms
    private readonly int _max = format.AverageBytesPerSecond * 6 / 10 / 4 * 4;      // 600 ms
    private readonly object _lock = new();

    public WaveFormat WaveFormat => format;
    public int Underruns, Trims;
    public int BufferedMs { get { lock (_lock) return (int)(_count * 1000L / format.AverageBytesPerSecond); } }

    public void Add(byte[] data, int bytes)
    {
        lock (_lock)
        {
            for (int i = 0; i < bytes; i++)
            {
                if (_count == _ring.Length) { _read = (_read + 1) % _ring.Length; _count--; }
                _ring[(_read + _count) % _ring.Length] = data[i];
                _count++;
            }
            if (_count > _max)
            {
                Trims++;
                int drop = _count - _target;
                _read = (_read + drop) % _ring.Length;
                _count -= drop;
            }
        }
    }

    public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public int Read(Span<byte> buffer)
    {
        lock (_lock)
        {
            if (_priming && _count >= _target) _priming = false;
            int n = 0;
            if (!_priming)
            {
                n = Math.Min(buffer.Length, _count) / 4 * 4;
                for (int i = 0; i < n; i++) buffer[i] = _ring[(_read + i) % _ring.Length];
                _read = (_read + n) % _ring.Length;
                _count -= n;
                if (n < buffer.Length) { _priming = true; Underruns++; } // zabrakło – zbieramy zapas od nowa
            }
            buffer[n..].Clear(); // cisza zamiast urwania strumienia
            return buffer.Length;
        }
    }
}
