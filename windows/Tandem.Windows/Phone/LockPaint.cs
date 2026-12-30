using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Tandem;

/// <summary>
/// Rysuje ekran blokady w układzie 222 × 476 (ekran telefonu). Ten sam kod maluje telefon po lewej, karty w galerii i miniatury na stronie,
/// więc wszędzie wygląda to identycznie.
/// </summary>
internal static class LockPaint
{
    public const double W = 222, H = 476, ClockTop = 65;
    public static readonly Rect Bounds = new(0, 0, W, H);

    /// <summary>Kroje z plików aplikacji; znaki, których nie mają (np. cyrylica w tytule piosenki), bierze Windows.</summary>
    public static readonly FontFamily Semibold = new(new Uri("pack://application:,,,/"), "./Assets/Clock/#TandemInter600, Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily Medium = new(new Uri("pack://application:,,,/"), "./Assets/Clock/#TandemInter500, Segoe UI Variable Text, Segoe UI");

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly Dictionary<string, (double Size, double Spacing, int Heaviest)> Fonts = new()
    {
        ["inter"] = (62, -1.8, 900), ["nunito"] = (64, -1.6, 900), ["serif"] = (65, -1.6, 900), ["oswald"] = (60, 0, 700),
    };

    public static int Heaviest(string font) => Fonts.TryGetValue(font, out var f) ? f.Heaviest : 900;
    public static string Time(DateTime now) => now.ToString("H:mm", CultureInfo.InvariantCulture);
    public static string Date(DateTime now) => now.ToString("dddd, d MMMM", Polish);

    // ---------------------------------------------------------------- tapeta

    /// <summary>Gdzie leży całe zdjęcie, żeby wypełniło ekran (kadr i powiększenie z ustawień).</summary>
    public static Rect Picture(LockScreen s, Rect screen)
    {
        var image = LockImages.Get(s);
        double k = Math.Max(screen.Width / image.PixelWidth, screen.Height / image.PixelHeight), w = image.PixelWidth * k, h = image.PixelHeight * k;
        double ox = screen.X + screen.Width * s.X / 100, oy = screen.Y + screen.Height * s.Y / 100;
        double x = screen.X + (screen.Width - w) * s.X / 100, y = screen.Y + (screen.Height - h) * s.Y / 100;
        return new Rect(ox + (x - ox) * s.Zoom, oy + (y - oy) * s.Zoom, w * s.Zoom, h * s.Zoom);
    }

    public static void Wallpaper(DrawingContext dc, LockScreen s) => dc.DrawImage(LockImages.Get(s), Picture(s, Bounds));

    /// <summary>Szkło: kawałek tapety rozmyty pod spodem, przyciemniony, z jasną krawędzią.</summary>
    public static void Glass(DrawingContext dc, LockScreen s, Rect area, double radius)
    {
        dc.PushClip(Round(area, radius));
        dc.DrawImage(LockImages.Blurred(s, 9, 84), Picture(s, Bounds));
        dc.DrawRectangle(GlassSheen, null, area);
        dc.Pop();
        dc.DrawRoundedRectangle(null, GlassEdge, Rect.Inflate(area, -0.4, -0.4), radius, radius);
    }

    private static readonly Brush GlassSheen = Freeze(new LinearGradientBrush(
        [new(Color.FromArgb(0x38, 255, 255, 255), 0), new(Color.FromArgb(0x14, 255, 255, 255), 0.45), new(Color.FromArgb(0x24, 255, 255, 255), 1)], new Point(0.2, 0), new Point(0.8, 1)));
    private static readonly Pen GlassEdge = Freeze(new Pen(new LinearGradientBrush(Color.FromArgb(0x66, 255, 255, 255), Color.FromArgb(0x1E, 255, 255, 255), 90), 0.8));

    // ---------------------------------------------------------------- zegar

    private static readonly Dictionary<(string, int, string), (Geometry Shape, Rect Bounds)> Shapes = [];

    /// <summary>Kontur godziny: lewy górny róg cyfr w (0,0).</summary>
    private static (Geometry Shape, Rect Bounds) Shape(string font, int weight, string text)
    {
        if (!Fonts.TryGetValue(font, out var f)) (font, f) = ("inter", Fonts["inter"]);
        weight = Math.Clamp((int)Math.Round(weight / 100.0) * 100, 200, f.Heaviest);
        if (Shapes.TryGetValue((font, weight, text), out var ready)) return ready;
        if (Shapes.Count > 200) Shapes.Clear();

        var face = new GlyphTypeface(new Uri($"pack://application:,,,/Assets/Clock/{font}-{weight}.ttf"));
        double digit = face.GetGlyphOutline(face.CharacterToGlyphMap['0'], f.Size, f.Size).Bounds is var zero ? (zero.Top + zero.Bottom) / 2 : 0;
        var all = new GeometryGroup { FillRule = FillRule.Nonzero };
        double x = 0;
        foreach (char c in text)
        {
            var index = face.CharacterToGlyphMap[c];
            var glyph = face.GetGlyphOutline(index, f.Size, f.Size).Clone();
            // Dwukropek na środku wysokości cyfr, jak na iPhonie.
            double lift = c == ':' ? digit - (glyph.Bounds.Top + glyph.Bounds.Bottom) / 2 : 0;
            glyph.Transform = new TranslateTransform(x, lift);
            all.Children.Add(glyph);
            x += face.AdvanceWidths[index] * f.Size + f.Spacing;
        }
        var flat = all.GetOutlinedPathGeometry(0.02, ToleranceType.Absolute); // jeden kontur bez zakładek – inaczej krawędź szkła szłaby też w środku cyfr
        var bounds = flat.Bounds;
        flat.Transform = new TranslateTransform(-bounds.X, -bounds.Y);
        var shape = flat.GetFlattenedPathGeometry(0.03, ToleranceType.Absolute);
        shape.Freeze();
        return Shapes[(font, weight, text)] = (shape, new Rect(0, 0, bounds.Width, bounds.Height));
    }

    /// <summary>Obszar cyfr na ekranie (do ramki i uchwytu w trybie dostosowywania).</summary>
    public static Rect ClockArea(LockScreen s, double tall)
    {
        var (_, b) = Shape(s.Font, s.Weight, Time(DateTime.Now));
        return new Rect(W / 2 - b.Width / 2, ClockTop, b.Width, b.Height * tall);
    }

    /// <summary>Godzina na środku pola, na przyciskach wyboru kroju.</summary>
    public static void Sample(DrawingContext dc, string font, int weight, Size area, Brush ink)
    {
        var (shape, b) = Shape(font, weight, Time(DateTime.Now));
        double k = 21 / b.Height;
        dc.PushTransform(new MatrixTransform(k, 0, 0, k, (area.Width - b.Width * k) / 2, (area.Height - b.Height * k) / 2));
        dc.DrawGeometry(ink, null, shape);
        dc.Pop();
    }

    public static void Clock(DrawingContext dc, LockScreen s, DateTime now, double tall)
    {
        var (shape, b) = Shape(s.Font, s.Weight, Time(now));
        var place = new Matrix(1, 0, 0, tall, W / 2 - b.Width / 2, ClockTop);
        var digits = shape.Clone();
        digits.Transform = new MatrixTransform(place);
        digits.Freeze();

        var ink = s.Ink;
        var date = Text(Date(now), 12.2, new SolidColorBrush(s.Glass ? LockScreen.Mix(Colors.White, ink, 0.55) : ink) { Opacity = s.Glass ? 0.94 : 1 });
        dc.DrawText(date, new Point(W / 2 - date.Width / 2, 45));

        if (!s.Glass)
        {
            dc.DrawGeometry(Freeze(new SolidColorBrush(ink)), null, digits);
            return;
        }

        double milk = s.Clear / 100.0;
        // miękki cień pod spodem
        for (int i = 1; i <= 4; i++)
        {
            dc.PushTransform(new TranslateTransform(0, 1.6));
            dc.DrawGeometry(null, Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x10, 0, 0, 0))), i * 2.2) { LineJoin = PenLineJoin.Round }), digits);
            dc.Pop();
        }
        // tapeta widziana przez szkło: rozmyta, jaśniejsza i odrobinę powiększona, jak pod soczewką
        dc.PushClip(digits);
        var picture = Picture(s, Bounds);
        dc.PushTransform(new ScaleTransform(1.07, 1.07, W / 2, 90));
        dc.DrawImage(LockImages.Blurred(s, 1 + milk * 7, 125), picture);
        dc.Pop();
        dc.DrawRectangle(Freeze(new SolidColorBrush(ink) { Opacity = 0.15 + milk * 0.67 }), null, Bounds);
        // światło wpada z lewej góry: łagodna poświata od wewnątrz i ostra krawędź
        var area = digits.Bounds;
        var light = Freeze(new LinearGradientBrush(
            [new(Color.FromArgb(0xFF, 255, 255, 255), 0), new(Color.FromArgb(0x70, 255, 255, 255), 0.5), new(Color.FromArgb(0xD8, 255, 255, 255), 1)], area.TopLeft, area.BottomRight)
            { MappingMode = BrushMappingMode.Absolute, Opacity = 0.95 - milk * 0.35 });
        for (int i = 1; i <= 3; i++)
            dc.DrawGeometry(null, Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255))), 1.6 + i * 1.5) { LineJoin = PenLineJoin.Round }), digits);
        dc.DrawGeometry(null, Freeze(new Pen(light, 1.7) { LineJoin = PenLineJoin.Round }), digits);
        dc.Pop();
    }

    // ---------------------------------------------------------------- latarka, aparat, kreska

    public static readonly Geometry Torch = Freeze(Geometry.Parse("M8,3 H16 V6 L14,10 V20 A1,1 0 0 1 13,21 H11 A1,1 0 0 1 10,20 V10 L8,6 Z M8,6 H16 M12,12 V14"));
    public static readonly Geometry Camera = Freeze(Geometry.Parse(
        "M3.5,8.5 A1.5,1.5 0 0 1 5,7 H7.5 L9,5 H15 L16.5,7 H19 A1.5,1.5 0 0 1 20.5,8.5 V17 A1.5,1.5 0 0 1 19,18.5 H5 A1.5,1.5 0 0 1 3.5,17 Z M15.3,12.5 A3.3,3.3 0 1 1 8.7,12.5 A3.3,3.3 0 1 1 15.3,12.5"));

    /// <summary>Środki okrągłych przycisków na dole.</summary>
    public static readonly Point TorchAt = new(39.7, 436), CameraAt = new(182.3, 436);
    public const double ButtonRadius = 14.2;

    public static void RoundButton(DrawingContext dc, LockScreen s, Point at, Geometry icon, bool lit)
    {
        var area = new Rect(at.X - ButtonRadius, at.Y - ButtonRadius, ButtonRadius * 2, ButtonRadius * 2);
        if (lit) dc.DrawEllipse(Brushes.White, null, at, ButtonRadius, ButtonRadius);
        else Glass(dc, s, area, ButtonRadius);
        double k = 13.6 / 24;
        dc.PushTransform(new MatrixTransform(k, 0, 0, k, at.X - 12 * k, at.Y - 12 * k));
        dc.DrawGeometry(null, lit ? DarkLine : WhiteLine, icon);
        dc.Pop();
    }

    public static void HomeBar(DrawingContext dc) => dc.DrawRoundedRectangle(Brushes.White, null, new Rect(W / 2 - 39.3, H - 7.7, 78.6, 3), 1.5, 1.5);

    private static readonly Pen WhiteLine = Freeze(new Pen(Brushes.White, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
    private static readonly Pen DarkLine = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11))), 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });

    // ---------------------------------------------------------------- pomocnicze

    public static FormattedText Text(string text, double size, Brush brush) =>
        new(text, Polish, FlowDirection.LeftToRight, new Typeface(Semibold, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, brush, 1.5);

    public static Geometry Round(Rect r, double radius) => Freeze(new RectangleGeometry(r, radius, radius));

    public static T Freeze<T>(T item) where T : Freezable
    {
        if (item.CanFreeze) item.Freeze();
        return item;
    }
}

/// <summary>Kawałek ekranu blokady jako element okna. Skaluje się do swojej szerokości.</summary>
public sealed class LockFace : FrameworkElement
{
    public static readonly DependencyProperty TallProperty = DependencyProperty.Register(nameof(Tall), typeof(double), typeof(LockFace),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private LockScreen? _screen;
    private bool _editing;

    public LockScreen? Screen
    {
        get => _screen;
        set { _screen = value; InvalidateVisual(); }
    }

    public bool ShowsWallpaper { get; set; } = true;
    public bool ShowsClock { get; set; } = true;
    /// <summary>Latarka, aparat i kreska na dole – tylko rysunek (miniatury i karty).</summary>
    public bool ShowsButtons { get; set; } = true;

    /// <summary>Wysokość cyfr na chwilę inna niż w ustawieniach (0 = z ustawień): przy dużej okładce zegar się kurczy.</summary>
    public double Tall { get => (double)GetValue(TallProperty); set => SetValue(TallProperty, value); }

    /// <summary>Ramka wokół zegara i uchwyt wysokości.</summary>
    public bool Editing { get => _editing; set { _editing = value; InvalidateVisual(); } }

    protected override void OnRender(DrawingContext dc)
    {
        if (_screen is not { } s || ActualWidth <= 0) return;
        double k = ActualWidth / LockPaint.W;
        dc.PushTransform(new ScaleTransform(k, k));
        if (ShowsWallpaper) LockPaint.Wallpaper(dc, s);
        if (ShowsClock)
        {
            double tall = Tall > 0 ? Tall : s.Tall;
            LockPaint.Clock(dc, s, DateTime.Now, tall);
            if (_editing)
            {
                var a = LockPaint.ClockArea(s, tall);
                dc.DrawRoundedRectangle(null, Frame, new Rect(17, a.Top - 9, 188, a.Height + 18), 13, 13);
                dc.DrawRoundedRectangle(Brushes.White, null, new Rect(170, a.Bottom + 4.5, 26, 9), 4.5, 4.5);
            }
        }
        if (ShowsButtons)
        {
            LockPaint.RoundButton(dc, s, LockPaint.TorchAt, LockPaint.Torch, false);
            LockPaint.RoundButton(dc, s, LockPaint.CameraAt, LockPaint.Camera, false);
            LockPaint.HomeBar(dc);
        }
        dc.Pop();
    }

    private static readonly Pen Frame = LockPaint.Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xB8, 255, 255, 255)), 1.6));
}
