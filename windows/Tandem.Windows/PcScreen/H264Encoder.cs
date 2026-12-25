using System.Runtime.InteropServices;

namespace Tandem.PcScreen;

/// <summary>
/// Koder H.264 z Windowsa (Media Foundation): najpierw sprzętowy z karty graficznej, a gdy go nie ma – programowy.
/// Bez klatek „do przodu”, więc każda klatka wychodzi od razu. Należy do jednego wątku.
/// </summary>
internal unsafe sealed class H264Encoder : IDisposable
{
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int NoEvents = unchecked((int)0xC00D3E80);

    private static readonly Guid Major = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid Nv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid H264 = new("34363248-0000-0010-8000-00AA00389B71");

    private readonly Com _transform;
    private readonly Com? _events, _codec;
    private readonly bool _ownsSamples;
    private readonly int _outputSize;
    private readonly int _fps;
    private byte[] _header = [];
    private int _wanted; // ile klatek koder jest gotów przyjąć (tylko sprzętowy)
    private int _ready;  // ile ma już gotowych

    public string Name { get; }
    public bool Hardware => _events is not null;

    /// <summary>Zakodowana klatka: H.264 z nagłówkami 00 00 00 01, true = kluczowa.</summary>
    public readonly record struct Frame(byte[] Data, bool Key);

    static H264Encoder() => Com.Check(MFStartup(0x00020070, 0), "MFStartup");

    public static H264Encoder Create(int width, int height, int fps, int bitrate, bool allowHardware = true)
    {
        Exception? last = null;
        // 0x4 = sprzętowe, 0x1 = zwykłe programowe, 0x40 = od najlepszego
        foreach (uint flags in allowHardware ? new uint[] { 0x44, 0x41 } : [0x41])
            foreach (var activate in Find(flags))
                using (activate)
                {
                    try { return new H264Encoder(activate, flags == 0x44, width, height, fps, bitrate); }
                    catch (COMException ex) { last = ex; } // np. sterownik bez wolnej sesji kodera – próbujemy następny
                }
        throw last ?? new COMException("Windows nie ma kodera H.264");
    }

    private static List<Com> Find(uint flags)
    {
        var category = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a"); // MFT_CATEGORY_VIDEO_ENCODER
        var output = stackalloc Guid[2] { Video, H264 };
        void** list = null;
        uint count = 0;
        var found = new List<Com>();
        if (MFTEnumEx(category, flags, null, output, &list, &count) < 0 || list == null) return found;
        for (uint i = 0; i < count; i++) found.Add(new Com(list[i]));
        Marshal.FreeCoTaskMem((nint)list);
        return found;
    }

    private H264Encoder(Com activate, bool hardware, int width, int height, int fps, int bitrate)
    {
        _fps = fps;
        Name = ReadString(activate, new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3")) ?? "H.264";
        var iid = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d"); // IMFTransform
        void* raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)activate.Slot(33))(activate.P, &iid, &raw), "ActivateObject");
        _transform = new Com(raw);
        try
        {
            raw = null;
            if (((delegate* unmanaged[Stdcall]<void*, void**, int>)_transform.Slot(8))(_transform.P, &raw) >= 0 && raw != null)
            {
                using var attributes = new Com(raw);
                if (hardware) SetUInt(attributes, new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207"), 1); // odblokowanie trybu zdarzeń
                SetUInt(attributes, new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"), 1);               // małe opóźnienie
            }
            _codec = _transform.TryQuery(new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"));
            // Ustawienia, których dany koder nie zna, po prostu pomija.
            Set("9c27891a-ed7a-40e1-88e8-b22727a024ee", 1, boolean: true); // małe opóźnienie
            Set("1c0608e9-370c-4710-8a58-cb6181c42423", 0);                // stały strumień
            Set("f7222374-2144-4815-b550-a37f8e12ee52", (uint)bitrate);
            Set("8d390aac-dc5c-4200-b57f-814d04babab2", 0);                // bez klatek dwukierunkowych
            Set("95f31b26-95a4-41aa-9303-246a7fc6eef1", (uint)(fps * 20)); // kluczowa co 20 s; wcześniej tylko na prośbę telefonu

            using (var type = NewType(H264, width, height, fps))
            {
                SetUInt(type, new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), (uint)bitrate);
                SetUInt(type, new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036"), 100); // profil High
                Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)_transform.Slot(16))(_transform.P, 0, type.P, 0), "SetOutputType");
            }
            using (var type = NewType(Nv12, width, height, fps))
                Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)_transform.Slot(15))(_transform.P, 0, type.P, 0), "SetInputType");

            var info = stackalloc uint[3];
            Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, uint*, int>)_transform.Slot(7))(_transform.P, 0, info), "GetOutputStreamInfo");
            _ownsSamples = (info[0] & 0x100) == 0;
            _outputSize = Math.Max((int)info[1], width * height * 2);
            if (hardware) _events = _transform.Query(new Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D"));
            Message(0x10000000); // początek nadawania
            Message(0x10000003); // początek strumienia
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void SetBitrate(int bitrate) => Set("f7222374-2144-4815-b550-a37f8e12ee52", (uint)bitrate);

    /// <summary>Koduje klatkę NV12. Zwykle oddaje ją od razu; czasem dopiero przy następnej (wtedy lista jest pusta).</summary>
    public List<Frame> Encode(byte[] nv12, int length, long time100ns, bool key)
    {
        if (key) Set("398c1b98-8353-475a-9ef2-8f265d260345", 1);
        var frames = new List<Frame>(1);
        using var sample = NewSample(length);
        CopyIn(sample, nv12, length);
        ((delegate* unmanaged[Stdcall]<void*, long, int>)sample.Slot(36))(sample.P, time100ns);
        ((delegate* unmanaged[Stdcall]<void*, long, int>)sample.Slot(38))(sample.P, 10_000_000 / _fps);

        if (_events is null)
        {
            int hr = Feed(sample);
            if (hr < 0) { Drain(frames); hr = Feed(sample); }
            Com.Check(hr, "ProcessInput");
            Drain(frames);
            return frames;
        }

        if (!WaitUntil(() => _wanted > 0, 200)) throw new COMException("Koder karty graficznej nie odpowiada");
        _wanted--;
        Com.Check(Feed(sample), "ProcessInput");
        WaitUntil(() => _ready > 0, 60);
        while (_ready > 0)
        {
            _ready--;
            if (Take() is { } frame) frames.Add(frame);
            Poll();
        }
        return frames;
    }

    private int Feed(Com sample) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)_transform.Slot(24))(_transform.P, 0, sample.P, 0);

    private void Drain(List<Frame> frames)
    {
        while (Take() is { } frame) frames.Add(frame);
    }

    private bool WaitUntil(Func<bool> done, int milliseconds)
    {
        long end = Environment.TickCount64 + milliseconds;
        while (true)
        {
            Poll();
            if (done()) return true;
            if (Environment.TickCount64 > end) return false;
            Thread.Sleep(1);
        }
    }

    /// <summary>Zdarzenia kodera sprzętowego: „daj klatkę” i „mam gotową”.</summary>
    private void Poll()
    {
        while (true)
        {
            void* raw = null;
            int hr = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)_events!.Slot(3))(_events.P, 1, &raw);
            if (hr == NoEvents || raw == null) return;
            Com.Check(hr, "GetEvent");
            using var ev = new Com(raw);
            uint type;
            ((delegate* unmanaged[Stdcall]<void*, uint*, int>)ev.Slot(33))(ev.P, &type);
            if (type == 601) _wanted++;
            else if (type == 602) _ready++;
        }
    }

    private Frame? Take()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var own = _ownsSamples ? NewSample(_outputSize) : null;
            var buffer = new OutputBuffer { Sample = own is null ? null : own.P };
            uint status;
            int hr = ((delegate* unmanaged[Stdcall]<void*, uint, uint, OutputBuffer*, uint*, int>)_transform.Slot(25))(_transform.P, 0, 1, &buffer, &status);
            if (buffer.Events != null) new Com(buffer.Events).Dispose();
            if (hr == NeedMoreInput) return null;
            if (hr == StreamChange)
            {
                // Koder dopracował opis strumienia – przyjmujemy jego wersję.
                void* typeRaw = null;
                Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, int>)_transform.Slot(14))(_transform.P, 0, 0, &typeRaw), "GetOutputAvailableType");
                using var type = new Com(typeRaw);
                Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)_transform.Slot(16))(_transform.P, 0, type.P, 0), "SetOutputType");
                continue;
            }
            Com.Check(hr, "ProcessOutput");
            if (own is not null) return ReadFrame(own);
            using var given = new Com(buffer.Sample);
            return ReadFrame(given);
        }
        return null;
    }

    private Frame? ReadFrame(Com sample)
    {
        void* raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)sample.Slot(41))(sample.P, &raw), "ConvertToContiguousBuffer");
        using var buffer = new Com(raw);
        byte* data;
        uint length;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, int>)buffer.Slot(3))(buffer.P, &data, null, &length), "Lock");
        byte[] bytes;
        try { bytes = new ReadOnlySpan<byte>(data, (int)length).ToArray(); }
        finally { ((delegate* unmanaged[Stdcall]<void*, int>)buffer.Slot(4))(buffer.P); }
        if (bytes.Length == 0) return null;

        var kinds = NalKinds(bytes);
        bool key = kinds.Contains(5);
        // Telefon czyta opis obrazu (SPS i PPS) z klatki kluczowej – jeśli koder trzyma go osobno, doklejamy.
        if (key && !kinds.Contains(7))
        {
            if (_header.Length == 0) _header = ReadHeader();
            bytes = [.. _header, .. bytes];
        }
        return new Frame(bytes, key);
    }

    /// <summary>Rodzaje części w klatce (5 = obraz kluczowy, 7 = SPS, 8 = PPS).</summary>
    internal static HashSet<int> NalKinds(ReadOnlySpan<byte> data)
    {
        var kinds = new HashSet<int>();
        for (int i = 0; i + 3 < data.Length; i++)
        {
            int next = data[i..].IndexOf(new byte[] { 0, 0, 1 });
            if (next < 0 || i + next + 3 >= data.Length) break;
            i += next + 3;
            int kind = data[i] & 0x1F;
            kinds.Add(kind);
            if (kind is 1 or 5) break; // dalej są już tylko dane obrazu
        }
        return kinds;
    }

    private byte[] ReadHeader()
    {
        void* raw = null;
        if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)_transform.Slot(18))(_transform.P, 0, &raw) < 0 || raw == null) return [];
        using var type = new Com(raw);
        var key = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
        uint size = 0;
        if (((delegate* unmanaged[Stdcall]<void*, Guid*, uint*, int>)type.Slot(14))(type.P, &key, &size) < 0 || size == 0) return [];
        var header = new byte[size];
        fixed (byte* p = header)
            ((delegate* unmanaged[Stdcall]<void*, Guid*, byte*, uint, uint*, int>)type.Slot(15))(type.P, &key, p, size, null);
        return header;
    }

    // ---------------------------------------------------------------- Media Foundation

    private static Com NewType(Guid subtype, int width, int height, int fps)
    {
        void* raw;
        Com.Check(MFCreateMediaType(&raw), "MFCreateMediaType");
        var type = new Com(raw);
        SetGuid(type, Major, Video);
        SetGuid(type, Subtype, subtype);
        SetPair(type, new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), width, height);
        SetPair(type, new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"), fps, 1);
        SetPair(type, new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), 1, 1);
        SetUInt(type, new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"), 2); // bez przeplotu
        SetUInt(type, new Guid("3e23d450-2c75-4d25-a00e-b91670d12327"), 1); // BT.709
        SetUInt(type, new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935"), 2);
        SetUInt(type, new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93"), 5);
        SetUInt(type, new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11"), 2); // zakres 16–235
        return type;
    }

    private static Com NewSample(int size)
    {
        void* sampleRaw, bufferRaw;
        Com.Check(MFCreateSample(&sampleRaw), "MFCreateSample");
        var sample = new Com(sampleRaw);
        Com.Check(MFCreateMemoryBuffer((uint)size, &bufferRaw), "MFCreateMemoryBuffer");
        using var buffer = new Com(bufferRaw);
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, int>)sample.Slot(42))(sample.P, buffer.P), "AddBuffer");
        return sample;
    }

    private static void CopyIn(Com sample, byte[] source, int length)
    {
        void* raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)sample.Slot(40))(sample.P, 0, &raw), "GetBufferByIndex");
        using var buffer = new Com(raw);
        byte* data;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, int>)buffer.Slot(3))(buffer.P, &data, null, null), "Lock");
        source.AsSpan(0, length).CopyTo(new Span<byte>(data, length));
        ((delegate* unmanaged[Stdcall]<void*, int>)buffer.Slot(4))(buffer.P);
        ((delegate* unmanaged[Stdcall]<void*, uint, int>)buffer.Slot(6))(buffer.P, (uint)length);
    }

    private void Set(string property, uint value, bool boolean = false)
    {
        if (_codec is null) return;
        var id = new Guid(property);
        var variant = new Variant { Type = (ushort)(boolean ? 11 : 19), Value = boolean ? 0xFFFF : value };
        ((delegate* unmanaged[Stdcall]<void*, Guid*, Variant*, int>)_codec.Slot(9))(_codec.P, &id, &variant);
    }

    private void Message(uint message) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, nint, int>)_transform.Slot(23))(_transform.P, message, 0);

    private static void SetUInt(Com attributes, Guid key, uint value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, int>)attributes.Slot(21))(attributes.P, &key, value);

    private static void SetPair(Com attributes, Guid key, int high, int low) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong, int>)attributes.Slot(22))(attributes.P, &key, ((ulong)(uint)high << 32) | (uint)low);

    private static void SetGuid(Com attributes, Guid key, Guid value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)attributes.Slot(24))(attributes.P, &key, &value);

    private static string? ReadString(Com attributes, Guid key)
    {
        char* text = null;
        uint length;
        if (((delegate* unmanaged[Stdcall]<void*, Guid*, char**, uint*, int>)attributes.Slot(13))(attributes.P, &key, &text, &length) < 0) return null;
        var result = new string(text, 0, (int)length);
        Marshal.FreeCoTaskMem((nint)text);
        return result;
    }

    public void Dispose()
    {
        if (_transform.P == null) return;
        Message(0x10000001); // koniec nadawania
        _events?.Dispose();
        _codec?.Dispose();
        // Koder sprzętowy trzyma własny wątek i sesję na karcie – bez tego nie oddałby jej od razu.
        using (var shutdown = _transform.TryQuery(new Guid("97ec2ea4-0e42-4937-97ac-9d6d328824e1")))
            if (shutdown is not null) ((delegate* unmanaged[Stdcall]<void*, int>)shutdown.Slot(3))(shutdown.P);
        _transform.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputBuffer { public uint Stream; public void* Sample; public uint Status; public void* Events; }

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct Variant { public ushort Type, R1, R2, R3; public ulong Value; }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid category, uint flags, void* input, void* output, void*** activates, uint* count);
    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(void** type);
    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(void** sample);
    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint size, void** buffer);
}
