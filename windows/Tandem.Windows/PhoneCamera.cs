using System.Text.Json;

namespace Tandem;

// Ustawienia i stan aparatu iPhone'a – te same pola co CameraSettings/CameraStreamer w aplikacji na iOS
// (JSON camelCase). iPhone przysyła je po połączeniu i po każdej zmianie, PC odsyła zmienione ustawienia.

public sealed class PhoneCameraSettings
{
    /// <summary>"ultraWide", "wide", "tele", "front".</summary>
    public string Lens { get; set; } = "wide";
    public double Zoom { get; set; } = 1;
    public bool Locked { get; set; }
    public double ExposureBias { get; set; }
    public bool Mirrored { get; set; }
    /// <summary>Latarka 0–1 (0 = wyłączona).</summary>
    public double Torch { get; set; }
    public bool Stabilization { get; set; }
    /// <summary>"auto", "720p", "1080p".</summary>
    public string Resolution { get; set; } = "auto";
    /// <summary>0 = automatycznie, albo 24 / 30 / 60.</summary>
    public int Fps { get; set; }
    /// <summary>"low", "medium", "high", "max".</summary>
    public string Quality { get; set; } = "high";

    public PhoneCameraSettings Clone() => (PhoneCameraSettings)MemberwiseClone();
}

public sealed class PhoneLens
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class PhoneCameraInfo
{
    public List<PhoneLens> Lenses { get; set; } = [];
    public double MaxZoom { get; set; } = 1;
    public bool HasTorch { get; set; }
    public double MinBias { get; set; } = -2;
    public double MaxBias { get; set; } = 2;
}

public sealed class PhoneCameraStats
{
    public bool Live { get; set; }
    public double Fps { get; set; }
    public double Megabits { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Hot { get; set; }
}

public sealed class PhoneCameraState
{
    public PhoneCameraSettings Settings { get; set; } = new();
    public PhoneCameraInfo Info { get; set; } = new();
    public PhoneCameraStats Stats { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

/// <summary>Zmniejszony podgląd: NV12 1920×1080 (BT.709, 16–235) → BGRA 960×540.</summary>
public static class PreviewConverter
{
    public const int Width = 960, Height = 540;

    public static void Convert(ReadOnlySpan<byte> nv12, byte[] bgra)
    {
        const int srcW = VirtualCamera.Width, srcH = VirtualCamera.Height;
        int uvBase = srcW * srcH;
        int o = 0;
        for (int y = 0; y < Height; y++)
        {
            int sy = y * 2;
            int yRow = sy * srcW;
            int uvRow = uvBase + (sy / 2) * srcW;
            for (int x = 0; x < Width; x++)
            {
                int sx = x * 2;
                int c = nv12[yRow + sx] - 16;
                int d = nv12[uvRow + sx] - 128;      // U (Cb)
                int e = nv12[uvRow + sx + 1] - 128;  // V (Cr)
                int l = 298 * c + 128;
                bgra[o] = Clamp((l + 541 * d) >> 8);
                bgra[o + 1] = Clamp((l - 55 * d - 136 * e) >> 8);
                bgra[o + 2] = Clamp((l + 459 * e) >> 8);
                bgra[o + 3] = 255;
                o += 4;
            }
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
