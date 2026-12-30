using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Tandem;

/// <summary>Co gra na jednym urządzeniu. Position i Duration mogą być nieznane (nie każdy odtwarzacz je podaje).</summary>
public sealed record MusicState(string Source, string Title, string Artist, bool Playing, ImageSource? Cover, TimeSpan? Position = null, TimeSpan? Duration = null, DateTime At = default)
{
    public bool Has => Title.Length > 0 || Artist.Length > 0;

    /// <summary>iPhone tylko steruje muzyką, która gra gdzie indziej (Spotify na innym urządzeniu).</summary>
    public bool Elsewhere { get; init; }

    /// <summary>Miejsce w utworze w tej chwili: między wiadomościami od odtwarzacza liczymy sami.</summary>
    public TimeSpan? Now
    {
        get
        {
            if (Position is not { } p) return null;
            if (Playing) p += DateTime.UtcNow - At;
            return p < TimeSpan.Zero ? TimeSpan.Zero : Duration is { } d && p > d ? d : p;
        }
    }
}

public partial class PhonePlayer : UserControl
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly ScaleTransform[] _bars = [.. Enumerable.Range(0, 5).Select(_ => new ScaleTransform(1, 0.2))];
    private MusicState? _music;
    private bool _shown, _picking, _waving;

    /// <summary>"toggle", "next", "previous", "source:iphone", "source:pc".</summary>
    public event Action<string>? Command;
    /// <summary>Stuknięto małą okładkę.</summary>
    public event Action? CoverClicked;

    public PhonePlayer()
    {
        InitializeComponent();
        foreach (var bar in _bars)
            Wave.Children.Add(new Rectangle { Width = 2.2, RadiusX = 1.1, RadiusY = 1.1, Fill = Brushes.White, Margin = new Thickness(0, 0, 1.6, 0), RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = bar });
        _tick.Tick += (_, _) => UpdateTime();
        IsVisibleChanged += (_, _) => UpdateMotion();
        TimeRow.SizeChanged += (_, _) => UpdateTime();
    }

    public LockScreen? Screen { set => Glass.Screen = value; }
    internal UIElement Backdrop => Glass;
    public bool Shown => _shown;
    public bool Picking => _picking;
    /// <summary>Mała okładka znika, gdy duża jest na ekranie.</summary>
    public bool Big { set { Motion.To(Art, OpacityProperty, value ? 0 : 1, 220); Art.IsHitTestVisible = !value; } }

    /// <summary>Pokazuje utwór (z animacją, jeśli odtwarzacza nie było) i oba urządzenia w wyborze.</summary>
    public void Show(MusicState music, string onPhone, string onPc)
    {
        bool other = _music is null || _music.Title != music.Title || _music.Source != music.Source;
        _music = music;
        TitleText.Text = music.Title.Length > 0 ? music.Title : music.Artist;
        ArtistText.Text = music.Title.Length > 0 ? music.Artist : "";
        ArtistText.Visibility = ArtistText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleText.ToolTip = music.Artist.Length > 0 ? $"{music.Title}\n{music.Artist}" : music.Title;
        ArtImage.Background = music.Cover is null ? null : new ImageBrush(music.Cover) { Stretch = Stretch.UniformToFill };
        Art.ToolTip = music.Cover is null ? null : "Powiększ okładkę";
        PlayIcon.Data = Geometry.Parse(music.Playing ? "M0,0 H4.4 V15 H0 Z M8.2,0 H12.6 V15 H8.2 Z" : "M0,0 V15 L13,7.5 Z");
        PlayIcon.Margin = new Thickness(music.Playing ? 0 : 2.5, 0, 0, 0);
        PlayButton.ToolTip = music.Playing ? "Pauza" : "Odtwarzaj";
        System.Windows.Automation.AutomationProperties.SetName(PlayButton, music.Playing ? "Pauza" : "Odtwarzaj");
        var tone = new SolidColorBrush(Tone(music.Cover));
        foreach (Rectangle bar in Wave.Children) bar.Fill = tone;
        PhoneNow.Text = onPhone;
        PcNow.Text = onPc;
        PhoneCheck.Visibility = music.Source == "iphone" ? Visibility.Visible : Visibility.Hidden;
        PcCheck.Visibility = music.Source == "pc" ? Visibility.Visible : Visibility.Hidden;
        UpdateTime();

        if (_shown)
        {
            if (other && Motion.On)
                foreach (var text in new UIElement[] { TitleText, ArtistText, ArtImage })
                    text.BeginAnimation(OpacityProperty, new DoubleAnimation(0, text == ArtistText ? 0.74 : 1, TimeSpan.FromMilliseconds(320)));
            UpdateMotion();
            return;
        }
        _shown = true;
        Visibility = Visibility.Visible;
        Motion.To(Card, OpacityProperty, 1, 280);
        Motion.To(CardScale, ScaleTransform.ScaleXProperty, 1, 520, 0.45);
        Motion.To(CardScale, ScaleTransform.ScaleYProperty, 1, 520, 0.45);
        Motion.To(CardMove, TranslateTransform.YProperty, 0, 520, 0.45);
        UpdateMotion();
    }

    public void Hide()
    {
        if (!_shown) return;
        _shown = false;
        Pick(false);
        Motion.To(Card, OpacityProperty, 0, 240);
        Motion.To(CardScale, ScaleTransform.ScaleXProperty, 0.86, 300);
        Motion.To(CardScale, ScaleTransform.ScaleYProperty, 0.86, 300);
        Motion.To(CardMove, TranslateTransform.YProperty, 30, 300, done: () => { if (!_shown) Visibility = Visibility.Collapsed; });
        UpdateMotion();
    }

    public void Pick(bool open)
    {
        if (_picking == open) return;
        _picking = open;
        Picker.IsHitTestVisible = open;
        Motion.To(Picker, OpacityProperty, open ? 1 : 0, open ? 140 : 180);
        Motion.To(PickerScale, ScaleTransform.ScaleXProperty, open ? 1 : 0.3, open ? 340 : 200, open ? 0.4 : 0);
        Motion.To(PickerScale, ScaleTransform.ScaleYProperty, open ? 1 : 0.3, open ? 340 : 200, open ? 0.4 : 0);
    }

    // ---------------------------------------------------------------- czas i falka

    private void UpdateTime()
    {
        var now = _music?.Now;
        bool known = now is not null && _music!.Duration is { TotalSeconds: > 0 };
        TimeRow.Opacity = known ? 1 : 0; // miejsce zostaje, żeby karta nie zmieniała wysokości
        if (!known) return;
        var length = _music!.Duration!.Value;
        Elapsed.Text = Clock(now!.Value);
        Remaining.Text = "-" + Clock(length - now.Value);
        BarFill.Width = Math.Max(3.8, Bar.ActualWidth * now.Value.TotalSeconds / length.TotalSeconds);
    }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    /// <summary>Zegar i falka pracują tylko, gdy coś gra i widać okno.</summary>
    private void UpdateMotion()
    {
        bool active = _shown && _music?.Playing == true && IsVisible;
        _tick.IsEnabled = active;
        bool wave = active && Motion.On;
        if (wave == _waving) return;
        _waving = wave;
        int[] speeds = [980, 700, 540, 830, 640];
        for (int i = 0; i < _bars.Length; i++)
        {
            if (!wave)
            {
                Motion.To(_bars[i], ScaleTransform.ScaleYProperty, 0.2, 250);
                continue;
            }
            var animation = new DoubleAnimation(0.2, 0.95, TimeSpan.FromMilliseconds(speeds[i])) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Timeline.SetDesiredFrameRate(animation, 24); // mała falka nie potrzebuje 60 klatek
            _bars[i].BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
    }

    /// <summary>Kolor falki z okładki.</summary>
    private static Color Tone(ImageSource? cover)
    {
        if (cover is not System.Windows.Media.Imaging.BitmapSource image) return Colors.White;
        var tiny = new System.Windows.Media.Imaging.FormatConvertedBitmap(
            new System.Windows.Media.Imaging.TransformedBitmap(image, new ScaleTransform(12.0 / image.PixelWidth, 12.0 / image.PixelHeight)), PixelFormats.Bgr32, null, 0);
        var pixels = new byte[tiny.PixelWidth * tiny.PixelHeight * 4];
        tiny.CopyPixels(pixels, tiny.PixelWidth * 4, 0);
        double best = 0;
        var color = Colors.White;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])), min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
            double score = (max - min) * (double)max;
            if (score <= best) continue;
            best = score;
            color = Color.FromRgb((byte)(pixels[i + 2] * 255 / max), (byte)(pixels[i + 1] * 255 / max), (byte)(pixels[i] * 255 / max));
        }
        return LockScreen.Mix(color, Colors.White, 0.45);
    }

    // ---------------------------------------------------------------- przyciski

    private void Play_Click(object sender, RoutedEventArgs e) => Command?.Invoke("toggle");
    private void Next_Click(object sender, RoutedEventArgs e) => Command?.Invoke("next");
    private void Previous_Click(object sender, RoutedEventArgs e) => Command?.Invoke("previous");
    private void Device_Click(object sender, RoutedEventArgs e) => Pick(!_picking);
    private void Phone_Click(object sender, RoutedEventArgs e) { Pick(false); Command?.Invoke("source:iphone"); }
    private void Pc_Click(object sender, RoutedEventArgs e) { Pick(false); Command?.Invoke("source:pc"); }

    private void Art_Click(object sender, MouseButtonEventArgs e)
    {
        if (_music?.Cover is not null) CoverClicked?.Invoke();
    }
}
