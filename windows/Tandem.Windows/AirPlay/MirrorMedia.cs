using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Tandem.AirPlay;

/// <summary>Dekoder H.264 z TandemCam.dll (Media Foundation) – klatka w natywnym rozmiarze jako BGRA.</summary>
internal sealed class MirrorDecoder : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr OpenFn(int width, int height);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DecodeFn(IntPtr handle, byte[] data, int length, long time, byte[] output, int outputLength,
        out int width, out int height, out int got);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CloseFn(IntPtr handle);

    private readonly IntPtr _handle;
    private readonly DecodeFn? _decode;
    private readonly CloseFn? _close;
    private byte[] _output = new byte[1080 * 1920 * 4];

    public MirrorDecoder()
    {
        var lib = NativeTandem.Library;
        if (lib == IntPtr.Zero || !NativeTandem.HasAirPlay) return;
        var open = Marshal.GetDelegateForFunctionPointer<OpenFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderOpen"));
        _decode = Marshal.GetDelegateForFunctionPointer<DecodeFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderDecodeBgra"));
        _close = Marshal.GetDelegateForFunctionPointer<CloseFn>(NativeLibrary.GetExport(lib, "TandemCam_DecoderClose"));
        _handle = open(1920, 1080);
    }

    public bool Available => _handle != IntPtr.Zero;

    public (byte[] Pixels, int Width, int Height)? Decode(byte[] annexB, int length, long time100ns)
    {
        if (_closed || _handle == IntPtr.Zero || _decode is null) return null;
        int hr = _decode(_handle, annexB, length, time100ns, _output, _output.Length, out int w, out int h, out int got);
        if (hr < 0) return null;
        if (got == 0 && w > 0 && h > 0 && w * h * 4 > _output.Length)
        {
            _output = new byte[w * h * 4]; // większy ekran – kolejna klatka już się zmieści
            return null;
        }
        return got == 1 ? (_output, w, h) : null;
    }

    private bool _closed;

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        if (_handle != IntPtr.Zero) _close?.Invoke(_handle);
    }
}

/// <summary>
/// Dźwięk z klonowania ekranu: pakiety RTP przez UDP, AES-128-CBC (pełne bloki), AAC-ELD 44,1 kHz stereo
/// (480 próbek na ramkę) → fdk-aac.dll → PCM. Jak w UxPlay: pakiety układane wg numeru (Wi-Fi je przestawia),
/// zgubione iPhone przysyła ponownie na prośbę (kanał kontrolny), a gdy nie zdąży – dekoder „łata” ramkę.
/// </summary>
internal sealed class AudioStream : IDisposable
{
    private const int MaxWaiting = 12; // ~130 ms czekania na brakujący pakiet

    private readonly AirPlayReceiver _owner;
    private readonly UdpClient _data;
    private readonly UdpClient _control;
    private readonly byte[] _key;
    private readonly byte[] _iv;
    private readonly IPEndPoint? _remoteControl;
    private readonly CancellationTokenSource _cts = new();
    private readonly AacEldDecoder? _decoder;
    private readonly object _lock = new();
    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _pcm = new byte[480 * 2 * 2 * 4];

    private readonly Dictionary<ushort, byte[]> _pending = [];
    private readonly HashSet<ushort> _requested = [];
    private ushort? _next;
    private ushort _controlSeq;
    private bool _disposed;

    // Licznik do logu (co 5 s)
    private int _received, _resent, _lost, _late, _errors, _requests;
    private long _lastStats = Environment.TickCount64;

    public int DataPort => ((IPEndPoint)_data.Client.LocalEndPoint!).Port;
    public int ControlPort => ((IPEndPoint)_control.Client.LocalEndPoint!).Port;

    public AudioStream(AirPlayReceiver owner, byte[] key, byte[] iv, int codec, int samplesPerFrame, IPEndPoint? remoteControl)
    {
        _owner = owner;
        _key = key;
        _iv = iv;
        _remoteControl = remoteControl;
        _aes.Key = key;
        _data = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _control = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _data.Client.ReceiveBufferSize = 1 << 20;
        if (codec == 8) _decoder = AacEldDecoder.TryCreate();
        owner.ReportAudio(codec, _decoder is not null);
        _ = Task.Run(() => ReceiveLoopAsync(_data, false, _cts.Token));
        _ = Task.Run(() => ReceiveLoopAsync(_control, true, _cts.Token));
    }

    private async Task ReceiveLoopAsync(UdpClient udp, bool control, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await udp.ReceiveAsync(cancel); }
            catch (Exception) { return; }
            var data = packet.Buffer;
            int offset = 0;
            if (control)
            {
                // 0xD6 = pakiet przysłany ponownie: 4 bajty nagłówka, potem zwykły pakiet RTP.
                if ((data.Length < 16) || (data[1] & 0x7F) != 0x56) continue;
                offset = 4;
            }
            if (data.Length - offset < 12 || (data[offset + 1] & 0x7F) != 0x60) continue;
            if (!_owner.AudioEnabled || _decoder is null) continue;
            lock (_lock)
            {
                if (_disposed) return;
                Accept(data, offset, control);
            }
        }
    }

    private void Accept(byte[] data, int offset, bool resent)
    {
        ushort seq = (ushort)(data[offset + 2] << 8 | data[offset + 3]);
        if (resent) _resent++; else _received++;
        _next ??= seq;
        short ahead = (short)(seq - _next.Value);
        if (ahead < 0 || _pending.ContainsKey(seq))
        {
            _late++;
            return;
        }
        if (ahead > 500) // iPhone zaczął nową serię (np. po FLUSH) – zaczynamy od niej
        {
            _pending.Clear();
            _requested.Clear();
            _next = seq;
            ahead = 0;
        }
        _pending[seq] = data.AsSpan(offset + 12).ToArray();

        // Dziura przed tym pakietem – prosimy iPhone'a o brakujące (raz).
        if (ahead > 0 && !resent)
        {
            ushort first = 0;
            int count = 0;
            for (ushort s = _next.Value; s != seq; s++)
            {
                if (_pending.ContainsKey(s) || _requested.Contains(s)) continue;
                if (count == 0) first = s;
                count++;
                _requested.Add(s);
            }
            if (count > 0) RequestResend(first, count);
        }

        // Grajmy po kolei; brakujący po ~130 ms czekania – łatamy.
        while (true)
        {
            if (_pending.Remove(_next!.Value, out var payload))
            {
                Decode(payload);
            }
            else if (_pending.Count > MaxWaiting)
            {
                _lost++;
                int n = _decoder!.Conceal(_pcm);
                if (n > 0) _owner.RaiseAudio(_pcm, n * 4);
            }
            else break;
            _requested.Remove(_next.Value);
            _next = (ushort)(_next.Value + 1);
        }

        if (Environment.TickCount64 - _lastStats > 5000)
        {
            _lastStats = Environment.TickCount64;
            _owner.LogLine($"Dźwięk 5 s: pakiety {_received}, ponowione {_resent} (prośby {_requests}), stracone {_lost}, spóźnione {_late}, błędy dekodera {_errors}");
            _received = _resent = _lost = _late = _errors = _requests = 0;
        }
    }

    private void Decode(byte[] payload)
    {
        var frame = new byte[payload.Length];
        int encrypted = payload.Length / 16 * 16;
        if (encrypted > 0) _aes.DecryptCbc(payload.AsSpan(0, encrypted), _iv, frame, PaddingMode.None);
        Array.Copy(payload, encrypted, frame, encrypted, payload.Length - encrypted);
        int samples = _decoder!.Decode(frame, _pcm);
        if (samples > 0) _owner.RaiseAudio(_pcm, samples * 4);
        else _errors++;
    }

    private void RequestResend(ushort first, int count)
    {
        if (_remoteControl is null) return;
        _requests++;
        var p = new byte[8];
        p[0] = 0x80; p[1] = 0x55 | 0x80;
        p[2] = (byte)(_controlSeq >> 8); p[3] = (byte)_controlSeq; _controlSeq++;
        p[4] = (byte)(first >> 8); p[5] = (byte)first;
        p[6] = (byte)(count >> 8); p[7] = (byte)count;
        try { _control.Send(p, p.Length, _remoteControl); } catch (SocketException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _decoder?.Dispose();
            _aes.Dispose();
        }
        _data.Dispose();
        _control.Dispose();
    }
}

/// <summary>AAC-ELD przez fdk-aac.dll (budowana w CI z github.com/mstorsjo/fdk-aac, dołączona do instalatora).</summary>
internal sealed class AacEldDecoder : IDisposable
{
    private const string Dll = "fdk-aac.dll";
    private static IntPtr _lib;
    private static bool _tried;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr OpenFn(int transport, uint layers);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ConfigRawFn(IntPtr self, IntPtr[] conf, uint[] length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FillFn(IntPtr self, IntPtr[] buffer, uint[] size, ref uint valid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DecodeFrameFn(IntPtr self, IntPtr pcm, int size, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CloseFn(IntPtr self);

    private static OpenFn? _open;
    private static ConfigRawFn? _configRaw;
    private static FillFn? _fill;
    private static DecodeFrameFn? _decodeFrame;
    private static CloseFn? _closeFn;

    private IntPtr _handle;
    private readonly short[] _pcm = new short[2048 * 2];

    public static bool LibraryAvailable => Load();

    private static bool Load()
    {
        if (_tried) return _lib != IntPtr.Zero;
        _tried = true;
        var path = Path.Combine(AppContext.BaseDirectory, Dll);
        if (!NativeLibrary.TryLoad(path, out _lib) && !NativeLibrary.TryLoad(Dll, out _lib)) return false;
        try
        {
            _open = Marshal.GetDelegateForFunctionPointer<OpenFn>(NativeLibrary.GetExport(_lib, "aacDecoder_Open"));
            _configRaw = Marshal.GetDelegateForFunctionPointer<ConfigRawFn>(NativeLibrary.GetExport(_lib, "aacDecoder_ConfigRaw"));
            _fill = Marshal.GetDelegateForFunctionPointer<FillFn>(NativeLibrary.GetExport(_lib, "aacDecoder_Fill"));
            _decodeFrame = Marshal.GetDelegateForFunctionPointer<DecodeFrameFn>(NativeLibrary.GetExport(_lib, "aacDecoder_DecodeFrame"));
            _closeFn = Marshal.GetDelegateForFunctionPointer<CloseFn>(NativeLibrary.GetExport(_lib, "aacDecoder_Close"));
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            _lib = IntPtr.Zero;
            return false;
        }
    }

    public static AacEldDecoder? TryCreate()
    {
        if (!Load()) return null;
        var d = new AacEldDecoder();
        d._handle = _open!(0 /* TT_MP4_RAW */, 1);
        if (d._handle == IntPtr.Zero) return null;
        // AudioSpecificConfig: AAC-ELD, 44,1 kHz, stereo, 480 próbek (jak w UxPlay: f8e85000).
        var asc = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.Copy(new byte[] { 0xF8, 0xE8, 0x50, 0x00 }, 0, asc, 4);
            if (_configRaw!(d._handle, [asc], [4u]) != 0)
            {
                d.Dispose();
                return null;
            }
        }
        finally { Marshal.FreeHGlobal(asc); }
        return d;
    }

    /// <summary>Jedna ramka AAC-ELD → PCM 16 bit stereo w <paramref name="output"/>. Zwraca liczbę próbek na kanał.</summary>
    public unsafe int Decode(byte[] frame, byte[] output)
    {
        if (_handle == IntPtr.Zero) return 0;
        fixed (byte* input = frame)
        fixed (short* pcm = _pcm)
        {
            uint valid = (uint)frame.Length;
            if (_fill!(_handle, [(IntPtr)input], [(uint)frame.Length], ref valid) != 0) return 0;
            if (_decodeFrame!(_handle, (IntPtr)pcm, _pcm.Length, 0) != 0) return 0;
        }
        const int samples = 480;
        Buffer.BlockCopy(_pcm, 0, output, 0, Math.Min(output.Length, samples * 2 * 2));
        return samples;
    }

    /// <summary>Ramka „załatana” przez dekoder (zgubiony pakiet) zamiast ciszy/trzasku.</summary>
    public unsafe int Conceal(byte[] output)
    {
        if (_handle == IntPtr.Zero) return 0;
        fixed (short* pcm = _pcm)
        {
            if (_decodeFrame!(_handle, (IntPtr)pcm, _pcm.Length, 1 /* AACDEC_CONCEAL */) != 0) return 0;
        }
        Buffer.BlockCopy(_pcm, 0, output, 0, Math.Min(output.Length, 480 * 4));
        return 480;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) _closeFn?.Invoke(_handle);
        _handle = IntPtr.Zero;
    }
}
