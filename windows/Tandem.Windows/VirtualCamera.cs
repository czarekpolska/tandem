using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Tandem;

/// <summary>
/// Kamera wirtualna "Tandem Camera" (Windows 11, Media Foundation).
/// Sama kamera to TandemCam.dll (C++, native/TandemCam), zarejestrowana w C:\Program Files\Tandem przez install.ps1.
/// Tandem.exe: 1) ładuje DLL i woła TandemCam_Start (kamera istnieje, dopóki działa Tandem),
/// 2) pisze klatki NV12 do pamięci współdzielonej, z której DLL je czyta.
/// Układ pamięci MUSI zgadzać się z native/TandemCam/FrameGenerator.h.
/// </summary>
public sealed class VirtualCamera : IDisposable
{
    public const string Clsid = "{e1f5e813-6b0b-4185-a9f2-02863d56c9d0}";
    public const int Width = 1920, Height = 1080;
    private const string MappingName = @"Global\TandemCameraFrames";
    private const uint Magic = 0x4D43444E;
    private const int HeaderSize = 4096;
    private const int FrameSize = Width * Height * 3 / 2;
    private const int MappingSize = HeaderSize + 2 * FrameSize;
    private const int OffConsumerTick = 16, OffProducerTick = 24, OffFrameSeq = 32, OffReadySlot = 36;
    private const int OffVersion = 4, OffConsumerWidth = 40, OffConsumerHeight = 44, OffConsumerFps = 48;

    // Zegar wspólny z TandemCam.dll (GetTickCount64 – liczy też czas uśpienia komputera).
    // NIE Environment.TickCount64: w .NET 11 pomija czas uśpienia, więc po pierwszym uśpieniu PC
    // rozjeżdża się z zegarem DLL i ta uznaje każdą klatkę za nieaktualną (czarny obraz w Discordzie).
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();
    private static long SystemTick() => (long)GetTickCount64();

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int StartFn(string friendlyName);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StopFn();

    private IntPtr _library;

    /// <summary>Uchwyt załadowanej TandemCam.dll (dekoder H.264 dla CameraLink); 0 = brak kamery.</summary>
    public IntPtr DecoderLibrary =>
        State == CameraState.Ready && NativeLibrary.TryGetExport(_library, "TandemCam_DecoderOpen", out _) ? _library : IntPtr.Zero;

    /// <summary>Kamera działa, ale DLL jest stara (bez dekodera) – trzeba pobrać nową i uruchomić install.ps1.</summary>
    public bool NeedsUpdate => State == CameraState.Ready && DecoderLibrary == IntPtr.Zero;
    private StopFn? _stop;
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private Timer? _timer;
    private byte[]? _placeholder;
    private long _lastLiveFrameTick;
    private bool _inUse;
    private readonly object _writeLock = new();

    public enum CameraState { NotInstalled, Failed, Ready }
    public CameraState State { get; private set; } = CameraState.NotInstalled;
    public string? Error { get; private set; }

    /// <summary>Jakaś aplikacja (Zoom, Teams, Kamera...) właśnie pobiera obraz z Tandem Camera.</summary>
    public bool InUse => _inUse;

    /// <summary>Zmiana "ktoś używa kamery" – w etapie 2 iPhone dostaje sygnał start/stop (oszczędzanie baterii).</summary>
    public event Action<bool>? InUseChanged;

    /// <summary>Format wybrany przez aplikację (np. 1280×720, 60 kl./s); null = nieznany (stara DLL albo nikt jeszcze nie otworzył kamery).</summary>
    public (int Width, int Height, int Fps)? ConsumerFormat { get; private set; }

    /// <summary>Aplikacja wybrała inny format. Wątek zegara.</summary>
    public event Action? ConsumerFormatChanged;

    /// <summary>Ścieżka zarejestrowanej TandemCam.dll (null = kamera nie jest zainstalowana).</summary>
    public static string? RegisteredDllPath()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey($@"Software\Classes\CLSID\{Clsid}\InprocServer32");
        return key?.GetValue(null) is string path && File.Exists(path) ? path : null;
    }

    /// <summary>Uruchamia kamerę. Wołać z wątku UI (render ekranu zastępczego); ciężka część idzie w tle.</summary>
    public async Task StartAsync()
    {
        var dll = RegisteredDllPath();
        if (dll is null) { State = CameraState.NotInstalled; return; }

        _placeholder = RenderPlaceholder();
        try
        {
            await Task.Run(() =>
            {
                _library = NativeLibrary.Load(dll);
                var start = Marshal.GetDelegateForFunctionPointer<StartFn>(NativeLibrary.GetExport(_library, "TandemCam_Start"));
                _stop = Marshal.GetDelegateForFunctionPointer<StopFn>(NativeLibrary.GetExport(_library, "TandemCam_Stop"));
                int hr = start("Tandem Camera");
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            });
            State = CameraState.Ready;
            _timer = new Timer(_ => Tick(), null, 0, 250);
        }
        catch (Exception ex)
        {
            State = CameraState.Failed;
            Error = ex.Message;
        }
    }

    /// <summary>Klatka z telefonu (NV12 1920×1080). Etap 2.</summary>
    public void WriteLiveFrame(ReadOnlySpan<byte> nv12)
    {
        _lastLiveFrameTick = SystemTick();
        WriteFrame(nv12);
    }

    private void Tick()
    {
        try
        {
            if (_view is null && !TryOpenMapping()) return;
            var view = _view!;

            if (view.ReadUInt32(OffVersion) >= 2)
            {
                int w = view.ReadInt32(OffConsumerWidth), h = view.ReadInt32(OffConsumerHeight), fps = view.ReadInt32(OffConsumerFps);
                (int, int, int)? format = w > 0 && h > 0 && fps > 0 ? (w, h, fps) : null;
                if (format != ConsumerFormat)
                {
                    ConsumerFormat = format;
                    ConsumerFormatChanged?.Invoke();
                }
            }

            long consumer = view.ReadInt64(OffConsumerTick);
            bool inUse = consumer != 0 && SystemTick() - consumer < 2000;
            if (inUse != _inUse)
            {
                _inUse = inUse;
                InUseChanged?.Invoke(inUse);
            }

            // Bez obrazu z telefonu: ekran zastępczy (odświeżany, żeby DLL nie uznała go za nieaktualny).
            bool liveRecently = SystemTick() - _lastLiveFrameTick < 1000;
            if (inUse && !liveRecently && _placeholder is not null)
                WriteFrame(_placeholder);
        }
        catch
        {
            // Np. usługa Frame Server się zrestartowała – otworzymy pamięć od nowa.
            CloseMapping();
        }
    }

    private bool TryOpenMapping()
    {
        try
        {
            var mapping = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            var view = mapping.CreateViewAccessor(0, MappingSize, MemoryMappedFileAccess.ReadWrite);
            if (view.ReadUInt32(0) != Magic)
            {
                view.Dispose();
                mapping.Dispose();
                return false;
            }
            _mapping = mapping;
            _view = view;
            return true;
        }
        catch
        {
            return false; // DLL jeszcze nie utworzyła pamięci (żadna aplikacja nie otworzyła kamery)
        }
    }

    private unsafe void WriteFrame(ReadOnlySpan<byte> nv12)
    {
        if (nv12.Length < FrameSize) return;
        lock (_writeLock)
        {
            var view = _view;
            if (view is null) return;
            byte* basePtr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                basePtr += view.PointerOffset;
                int ready = *(int*)(basePtr + OffReadySlot) & 1;
                int target = ready ^ 1;
                nv12[..FrameSize].CopyTo(new Span<byte>(basePtr + HeaderSize + (long)target * FrameSize, FrameSize));
                Volatile.Write(ref *(int*)(basePtr + OffReadySlot), target);
                Volatile.Write(ref *(long*)(basePtr + OffProducerTick), SystemTick());
                Interlocked.Increment(ref *(int*)(basePtr + OffFrameSeq));
            }
            finally
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    private void CloseMapping()
    {
        lock (_writeLock)
        {
            _view?.Dispose();
            _mapping?.Dispose();
            _view = null;
            _mapping = null;
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        try { _stop?.Invoke(); } catch { }
        CloseMapping();
    }

    // --- Ekran zastępczy ---

    /// <summary>Rysuje plansze "Otwórz Tandem na iPhonie" (WPF) i zamienia na NV12.</summary>
    private static byte[] RenderPlaceholder()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush(Color.FromRgb(0x12, 0x10, 0x2A), Color.FromRgb(0x2B, 0x1E, 0x5E), 35);
            dc.DrawRectangle(bg, null, new Rect(0, 0, Width, Height));

            // Logo: dwa splecione pierścienie.
            var ring = new LinearGradientBrush(Color.FromRgb(0x7C, 0x83, 0xFF), Color.FromRgb(0xC0, 0x7C, 0xFF), 0);
            var pen = new Pen(ring, 22);
            dc.DrawEllipse(null, pen, new Point(Width / 2.0 - 55, 400), 95, 95);
            dc.DrawEllipse(null, pen, new Point(Width / 2.0 + 55, 400), 95, 95);

            var face = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal,
                FontWeights.SemiBold, FontStretches.Normal);
            var light = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
                FontWeights.Normal, FontStretches.Normal);
            DrawCentered(dc, "Tandem Camera", face, 84, Brushes.White, 600);
            DrawCentered(dc, "Otwórz Tandem na iPhonie i wybierz kartę Kamera", light, 40,
                new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)), 720);
        }

        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var bgra = new byte[Width * Height * 4];
        bitmap.CopyPixels(bgra, Width * 4, 0);
        return BgraToNv12(bgra, Width, Height);
    }

    private static void DrawCentered(DrawingContext dc, string text, Typeface face, double size, Brush brush, double y)
    {
        var ft = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            face, size, brush, 1.0);
        dc.DrawText(ft, new Point((Width - ft.Width) / 2, y));
    }

    /// <summary>BGRA → NV12, BT.709, zakres 16–235 (tak opisuje format TandemCam.dll).</summary>
    public static byte[] BgraToNv12(byte[] bgra, int width, int height)
    {
        var nv12 = new byte[width * height * 3 / 2];
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                double b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                nv12[y * width + x] = (byte)Math.Clamp(16 + 0.1826 * r + 0.6142 * g + 0.0620 * b + 0.5, 0, 255);
            }
        }
        int uvBase = width * height;
        for (int y = 0; y < height; y += 2)
        {
            for (int x = 0; x < width; x += 2)
            {
                double r = 0, g = 0, b = 0;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int i = ((y + dy) * width + x + dx) * 4;
                    b += bgra[i]; g += bgra[i + 1]; r += bgra[i + 2];
                }
                r /= 4; g /= 4; b /= 4;
                int o = uvBase + (y / 2) * width + x;
                nv12[o] = (byte)Math.Clamp(128 - 0.1006 * r - 0.3386 * g + 0.4392 * b + 0.5, 0, 255);
                nv12[o + 1] = (byte)Math.Clamp(128 + 0.4392 * r - 0.3989 * g - 0.0403 * b + 0.5, 0, 255);
            }
        }
        return nv12;
    }
}
