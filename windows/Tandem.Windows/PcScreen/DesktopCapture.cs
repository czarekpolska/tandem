using System.Runtime.InteropServices;

namespace Tandem.PcScreen;

/// <summary>Monitor podłączony do komputera.</summary>
public sealed record MonitorInfo(int Index, string Device, int Left, int Top, int Width, int Height)
{
    public bool Primary => Left == 0 && Top == 0;
    /// <summary>Nazwa pokazywana na iPhonie.</summary>
    public string Name => Primary ? "Główny" : $"Monitor {Index + 1}";
}

/// <summary>
/// Obraz jednego monitora (Desktop Duplication): karta graficzna oddaje klatkę tylko wtedy, gdy coś się na nim zmieniło.
/// Kursor przychodzi osobno. Klatka jest na karcie zmniejszana do wielkości wysyłanej na telefon i zamieniana na NV12.
/// Cały obiekt należy do jednego wątku.
/// </summary>
internal unsafe sealed class DesktopCapture : IDisposable
{
    public const int AccessLost = unchecked((int)0x887A0026);
    private const int WaitTimeout = unchecked((int)0x887A0027);

    private readonly Com _device, _context, _videoDevice, _videoContext, _duplication;
    private readonly int _sourceWidth, _sourceHeight, _rotation;
    private Com? _desktop, _nv12, _staging, _enumerator, _processor, _input, _output;
    private uint _shapeSize;
    private bool _started;
    private byte[] _shape = [];

    public MonitorInfo Monitor { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>
    /// Kursor względem lewego górnego rogu monitora. Niewidoczny także wtedy, gdy Windows rysuje go sam w obrazie pulpitu
    /// (zależy to od karty graficznej i ustawień) – wtedy nie wolno rysować go drugi raz.
    /// </summary>
    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; }
    public CursorShape? Shape { get; private set; }

    [Flags]
    public enum Change { None = 0, Image = 1, Cursor = 2, CursorShape = 4 }

    // ---------------------------------------------------------------- monitory

    public static List<MonitorInfo> Monitors()
    {
        var list = new List<MonitorInfo>();
        ForEachOutput((_, _, monitor) => { list.Add(monitor); return false; });
        // Główny pierwszy, reszta od lewej – ta sama kolejność na telefonie i tutaj.
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Left).ThenBy(m => m.Top)
            .Select((m, i) => m with { Index = i }).ToList();
    }

    private delegate bool OutputVisitor(Com adapter, Com output, MonitorInfo monitor);

    private static void ForEachOutput(OutputVisitor visit)
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        void* raw;
        Com.Check(CreateDXGIFactory1(&iid, &raw), "CreateDXGIFactory1");
        using var factory = new Com(raw);
        for (uint a = 0; ; a++)
        {
            void* adapterRaw = null;
            if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)factory.Slot(12))(factory.P, a, &adapterRaw) < 0) return;
            using var adapter = new Com(adapterRaw);
            for (uint o = 0; ; o++)
            {
                void* outputRaw = null;
                if (((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)adapter.Slot(7))(adapter.P, o, &outputRaw) < 0) break;
                using var output = new Com(outputRaw);
                OutputDesc desc;
                if (((delegate* unmanaged[Stdcall]<void*, OutputDesc*, int>)output.Slot(7))(output.P, &desc) < 0 || desc.Attached == 0) continue;
                var info = new MonitorInfo(0, new string(desc.Name), desc.Left, desc.Top, desc.Right - desc.Left, desc.Bottom - desc.Top);
                if (visit(adapter, output, info)) return;
            }
        }
    }

    // ---------------------------------------------------------------- start

    public DesktopCapture(MonitorInfo monitor)
    {
        // Bez tego Windows podaje współrzędne przeskalowane (np. przy 125%), a obraz przychodzi w prawdziwych pikselach.
        SetThreadDpiAwarenessContext(-4);

        Com? device = null, context = null, duplication = null;
        MonitorInfo? found = null;
        string? error = null;
        int code = 0;
        ForEachOutput((adapter, output, info) =>
        {
            if (info.Device != monitor.Device) return false;
            void* d = null, c = null;
            // BGRA (0x20) + sterownik nieokreślony, bo karta jest podana wprost: monitor kopiuje tylko „jego” karta.
            int hr = D3D11CreateDevice(adapter.P, 0, 0, 0x20 | 0x800, null, 0, 7, &d, null, &c);
            if (hr < 0) hr = D3D11CreateDevice(adapter.P, 0, 0, 0x20, null, 0, 7, &d, null, &c);
            if (hr < 0) { error = "D3D11CreateDevice"; code = hr; return true; }
            device = new Com(d);
            context = new Com(c);
            using var output1 = output.Query(new Guid("00cddea8-939b-4b83-a340-a685226666cc")); // IDXGIOutput1
            void* dup = null;
            hr = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)output1.Slot(22))(output1.P, d, &dup);
            if (hr < 0) { error = "DuplicateOutput"; code = hr; return true; }
            duplication = new Com(dup);
            found = info with { Index = monitor.Index };
            return true;
        });
        if (duplication is null)
        {
            context?.Dispose();
            device?.Dispose();
            throw new COMException(error ?? "Nie ma już tego monitora", code == 0 ? unchecked((int)0x887A0002) : code);
        }
        Monitor = found!;
        _device = device!;
        _context = context!;
        _duplication = duplication;
        _videoDevice = _device.Query(new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333"));
        _videoContext = _context.Query(new Guid("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4"));

        DuplicationDesc desc;
        ((delegate* unmanaged[Stdcall]<void*, DuplicationDesc*, void>)_duplication.Slot(7))(_duplication.P, &desc);
        _rotation = Math.Max(0, (int)desc.Rotation - 1); // 0, 1 = 90°, 2 = 180°, 3 = 270°
        // Obraz monitora obróconego do pionu przychodzi „leżący”.
        (_sourceWidth, _sourceHeight) = _rotation is 1 or 3 ? (Monitor.Height, Monitor.Width) : (Monitor.Width, Monitor.Height);
        _desktop = CreateTexture(_sourceWidth, _sourceHeight, 87, 0x20 | 0x8, 0, 0); // BGRA, cel rysowania + do shadera
    }

    /// <summary>Wielkość wysyłanego obrazu: monitor zmniejszony do podanej wysokości (szerokość najwyżej 16:9 tej wysokości).</summary>
    public void Resize(int maxHeight)
    {
        double scale = Math.Min(1, Math.Min((double)maxHeight / Monitor.Height, maxHeight * 16 / 9.0 / Monitor.Width));
        // Koder wymaga parzystych wymiarów.
        int width = Math.Max(2, (int)Math.Round(Monitor.Width * scale) & ~1);
        int height = Math.Max(2, (int)Math.Round(Monitor.Height * scale) & ~1);
        if (width == Width && height == Height) return;
        ReleaseProcessor();
        Width = width;
        Height = height;

        _nv12 = CreateTexture(width, height, 103, 0x20, 0, 0);        // NV12 na karcie
        _staging = CreateTexture(width, height, 103, 0, 3, 0x20000);  // NV12 do odczytu przez procesor

        var content = stackalloc uint[10] { 0, 60, 1, (uint)_sourceWidth, (uint)_sourceHeight, 60, 1, (uint)width, (uint)height, 1 };
        void* raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, uint*, void**, int>)_videoDevice.Slot(10))(_videoDevice.P, content, &raw), "CreateVideoProcessorEnumerator");
        _enumerator = new Com(raw);
        raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, uint, void**, int>)_videoDevice.Slot(4))(_videoDevice.P, _enumerator.P, 0, &raw), "CreateVideoProcessor");
        _processor = new Com(raw);

        var inputView = stackalloc uint[4] { 0, 1, 0, 0 };
        raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, void*, uint*, void**, int>)_videoDevice.Slot(8))(_videoDevice.P, _desktop!.P, _enumerator.P, inputView, &raw), "CreateVideoProcessorInputView");
        _input = new Com(raw);
        var outputView = stackalloc uint[4] { 1, 0, 0, 0 };
        raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, void*, uint*, void**, int>)_videoDevice.Slot(9))(_videoDevice.P, _nv12.P, _enumerator.P, outputView, &raw), "CreateVideoProcessorOutputView");
        _output = new Com(raw);

        // Pulpit: RGB w pełnym zakresie. Wynik: BT.709, zakres 16–235, jak opisuje go koder.
        uint rgb = 0, yuv = (1u << 2) | (1u << 4);
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint*, void>)_videoContext.Slot(28))(_videoContext.P, _processor.P, 0, &rgb);
        ((delegate* unmanaged[Stdcall]<void*, void*, uint*, void>)_videoContext.Slot(15))(_videoContext.P, _processor.P, &yuv);
        // Bez „poprawiania” obrazu przez sterownik (odszumianie, wyostrzanie).
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, void>)_videoContext.Slot(37))(_videoContext.P, _processor.P, 0, 0);
        if (_rotation != 0)
            ((delegate* unmanaged[Stdcall]<void*, void*, uint, int, int, void>)_videoContext.Slot(63))(_videoContext.P, _processor.P, 0, 1, _rotation);
    }

    // ---------------------------------------------------------------- klatki

    /// <summary>Czeka na zmianę na ekranie. Rzuca COMException, gdy obraz przepadł (blokada, zmiana rozdzielczości).</summary>
    public Change Acquire(int timeoutMs)
    {
        FrameInfo info;
        void* resourceRaw = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, FrameInfo*, void**, int>)_duplication.Slot(8))(_duplication.P, (uint)timeoutMs, &info, &resourceRaw);
        if (hr == WaitTimeout) return Change.None;
        Com.Check(hr, "AcquireNextFrame");
        var change = Change.None;
        try
        {
            using var resource = new Com(resourceRaw);
            if (info.LastMouseUpdate != 0)
            {
                change |= Change.Cursor;
                CursorVisible = info.PointerVisible != 0;
                if (CursorVisible) { CursorX = info.PointerX; CursorY = info.PointerY; }
            }
            if (info.ShapeBufferSize > 0 && ReadShape(info.ShapeBufferSize)) change |= Change.CursorShape;
            // Pierwsza klatka to cały pulpit, nawet jeśli nic się na nim nie rusza.
            if (info.LastPresent != 0 || !_started)
            {
                using var texture = resource.Query(new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c")); // ID3D11Texture2D
                ((delegate* unmanaged[Stdcall]<void*, void*, void*, void>)_context.Slot(47))(_context.P, _desktop!.P, texture.P);
                change |= Change.Image;
                _started = true;
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<void*, int>)_duplication.Slot(14))(_duplication.P);
        }
        return change;
    }

    /// <summary>Ostatni obraz pulpitu w wielkości <see cref="Width"/> × <see cref="Height"/> jako NV12 (bez odstępów między wierszami).</summary>
    public void Read(byte[] nv12)
    {
        var stream = new ProcessorStream { Enable = 1, Input = _input!.P };
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, uint, ProcessorStream*, int>)_videoContext.Slot(53))(
            _videoContext.P, _processor!.P, _output!.P, 0, 1, &stream), "VideoProcessorBlt");
        ((delegate* unmanaged[Stdcall]<void*, void*, void*, void>)_context.Slot(47))(_context.P, _staging!.P, _nv12!.P);
        Mapped map;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, Mapped*, int>)_context.Slot(14))(_context.P, _staging.P, 0, 1, 0, &map), "Map");
        try
        {
            fixed (byte* target = nv12)
            {
                int rows = Height * 3 / 2; // jasność, a zaraz pod nią kolor w połowie wierszy
                for (int y = 0; y < rows; y++)
                    Buffer.MemoryCopy((byte*)map.Data + (long)y * map.RowPitch, target + (long)y * Width, Width, Width);
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<void*, void*, uint, void>)_context.Slot(15))(_context.P, _staging.P, 0);
        }
    }

    private bool ReadShape(uint size)
    {
        if (_shape.Length < size) _shape = new byte[size];
        ShapeInfo info;
        uint needed;
        fixed (byte* buffer = _shape)
        {
            if (((delegate* unmanaged[Stdcall]<void*, uint, void*, uint*, ShapeInfo*, int>)_duplication.Slot(11))(
                    _duplication.P, (uint)_shape.Length, buffer, &needed, &info) < 0) return false;
        }
        _shapeSize = needed;
        Shape = CursorShape.From(_shape.AsSpan(0, (int)_shapeSize), (int)info.Type, (int)info.Width, (int)info.Height, (int)info.Pitch) is { } shape
            ? shape with { HotX = info.HotX, HotY = info.HotY } : null;
        return Shape is not null;
    }

    // ---------------------------------------------------------------- sprzątanie i pomocnicze

    private Com CreateTexture(int width, int height, uint format, uint bind, uint usage, uint cpu)
    {
        var desc = stackalloc uint[11] { (uint)width, (uint)height, 1, 1, format, 1, 0, usage, bind, cpu, 0 };
        void* raw = null;
        Com.Check(((delegate* unmanaged[Stdcall]<void*, uint*, void*, void**, int>)_device.Slot(5))(_device.P, desc, null, &raw), "CreateTexture2D");
        return new Com(raw);
    }

    private void ReleaseProcessor()
    {
        foreach (var item in new[] { _output, _input, _processor, _enumerator, _staging, _nv12 }) item?.Dispose();
        _output = _input = _processor = _enumerator = _staging = _nv12 = null;
    }

    public void Dispose()
    {
        ReleaseProcessor();
        _desktop?.Dispose();
        _desktop = null;
        _duplication.Dispose();
        _videoContext.Dispose();
        _videoDevice.Dispose();
        _context.Dispose();
        _device.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc
    {
        public fixed char Name[32];
        public int Left, Top, Right, Bottom;
        public int Attached;
        public int Rotation;
        public nint Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicationDesc
    {
        public uint Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
        public uint Rotation;
        public int InSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        public long LastPresent, LastMouseUpdate;
        public uint Accumulated;
        public int Coalesced, ProtectedMasked;
        public int PointerX, PointerY, PointerVisible;
        public uint MetadataSize, ShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShapeInfo { public uint Type, Width, Height, Pitch; public int HotX, HotY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped { public void* Data; public uint RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorStream
    {
        public int Enable;
        public uint OutputIndex, InputFrame, PastFrames, FutureFrames;
        public void* Past, Input, Future, PastRight, InputRight, FutureRight;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(Guid* iid, void** factory);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(void* adapter, int driverType, nint software, uint flags, void* levels, uint levelCount,
        uint sdkVersion, void** device, void* level, void** context);
    [DllImport("user32.dll")]
    internal static extern nint SetThreadDpiAwarenessContext(nint context);
}

/// <summary>Wygląd kursora (strzałka, łapka, kreska…) jako BGRA z przezroczystością.</summary>
public sealed record CursorShape(int Width, int Height, byte[] Bgra)
{
    /// <summary>Czubek kursora – punkt, którym się klika.</summary>
    public int HotX { get; init; }
    public int HotY { get; init; }

    internal static CursorShape? From(ReadOnlySpan<byte> data, int type, int width, int height, int pitch)
    {
        if (width <= 0 || height <= 0 || width > 512 || height > 1024) return null;
        switch (type)
        {
            case 2: // zwykły, z przezroczystością
            {
                var pixels = new byte[width * height * 4];
                for (int y = 0; y < height; y++) data.Slice(y * pitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
                return new CursorShape(width, height, pixels);
            }
            case 1: // czarno-biały: pod maską „przepuść” leży maska „odwróć”
            {
                height /= 2;
                var pixels = new byte[width * height * 4];
                var inverted = new bool[width * height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int bit = 0x80 >> (x & 7);
                        bool and = (data[y * pitch + x / 8] & bit) != 0, xor = (data[(y + height) * pitch + x / 8] & bit) != 0;
                        if (and && !xor) continue;
                        if (and) inverted[y * width + x] = true;
                        Set(pixels, width, x, y, !and && xor ? (byte)255 : (byte)0);
                    }
                Outline(pixels, inverted, width, height);
                return new CursorShape(width, height, pixels);
            }
            case 4: // kolor z maską: 0 = zwykły piksel, 255 = odwróć tło
            {
                var pixels = new byte[width * height * 4];
                var inverted = new bool[width * height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        var p = data.Slice(y * pitch + x * 4, 4);
                        int i = (y * width + x) * 4;
                        if (p[3] == 0)
                        {
                            p[..3].CopyTo(pixels.AsSpan(i));
                            pixels[i + 3] = 255;
                        }
                        else if ((p[0] | p[1] | p[2]) != 0)
                        {
                            inverted[y * width + x] = true;
                            Set(pixels, width, x, y, 0);
                        }
                    }
                Outline(pixels, inverted, width, height);
                return new CursorShape(width, height, pixels);
            }
            default: return null;
        }
    }

    private static void Set(byte[] pixels, int width, int x, int y, byte value)
    {
        int i = (y * width + x) * 4;
        pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
        pixels[i + 3] = 255;
    }

    /// <summary>Kreska w polu tekstowym odwraca kolory tła. Telefon tego nie zrobi, więc jest czarna z białą obwódką – widać ją wszędzie.</summary>
    private static void Outline(byte[] pixels, bool[] inverted, int width, int height)
    {
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (!inverted[y * width + x]) continue;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= width || ny >= height || pixels[(ny * width + nx) * 4 + 3] != 0) continue;
                        Set(pixels, width, nx, ny, 255);
                    }
            }
    }
}
