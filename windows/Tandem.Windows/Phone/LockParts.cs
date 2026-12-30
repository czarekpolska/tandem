using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Tandem;

/// <summary>Szklane tło odtwarzacza: rozmyty kawałek tapety, na którym stoi.</summary>
public sealed class LockGlass : FrameworkElement
{
    private LockScreen? _screen;
    public LockScreen? Screen { get => _screen; set { _screen = value; InvalidateVisual(); } }

    protected override void OnRender(DrawingContext dc)
    {
        if (_screen is null || ActualHeight <= 0) return;
        // Odtwarzacz stoi 62 nad dolną krawędzią ekranu, na środku.
        var origin = new Point((LockPaint.W - ActualWidth) / 2, LockPaint.H - 62 - ActualHeight);
        dc.PushTransform(new TranslateTransform(-origin.X, -origin.Y));
        LockPaint.Glass(dc, _screen, new Rect(origin, RenderSize), 20);
        dc.Pop();
    }
}

/// <summary>Latarka i aparat na dole ekranu blokady.</summary>
public sealed class LockButton : ButtonBase
{
    private LockScreen? _screen;
    private bool _lit;

    static LockButton() => FocusVisualStyleProperty.OverrideMetadata(typeof(LockButton), new FrameworkPropertyMetadata(null));

    public LockButton()
    {
        Width = Height = LockPaint.ButtonRadius * 2;
        Cursor = Cursors.Hand;
        RenderTransformOrigin = new Point(0.5, 0.5);
    }

    public LockScreen? Screen { get => _screen; set { _screen = value; InvalidateVisual(); } }
    public bool Lit { get => _lit; set { _lit = value; InvalidateVisual(); } }

    protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsPressedChanged(e);
        RenderTransform = IsPressed ? new ScaleTransform(1.14, 1.14) : Transform.Identity;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_screen is null) return;
        bool torch = Name == "TorchButton";
        var at = torch ? LockPaint.TorchAt : LockPaint.CameraAt;
        dc.PushTransform(new TranslateTransform(LockPaint.ButtonRadius - at.X, LockPaint.ButtonRadius - at.Y));
        LockPaint.RoundButton(dc, _screen, at, torch ? LockPaint.Torch : LockPaint.Camera, _lit);
        dc.Pop();
        if (IsKeyboardFocused) dc.DrawEllipse(null, new Pen(Brushes.White, 1.5), new Point(LockPaint.ButtonRadius, LockPaint.ButtonRadius), 16.5, 16.5);
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        InvalidateVisual();
    }
}

/// <summary>Krótkie animacje z uwzględnieniem „mniej ruchu” w Windowsie.</summary>
internal static class Motion
{
    public static bool On => SystemParameters.ClientAreaAnimation;

    /// <summary>Animuje własność do wartości; spring = z lekkim przestrzeleniem, jak w iOS.</summary>
    public static void To(System.Windows.Media.Animation.IAnimatable target, DependencyProperty property, double value, int ms, double spring = 0, Action? done = null)
    {
        var animation = new System.Windows.Media.Animation.DoubleAnimation(value, TimeSpan.FromMilliseconds(On ? ms : 1))
        {
            EasingFunction = spring > 0
                ? new System.Windows.Media.Animation.BackEase { Amplitude = spring, EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                : new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
        };
        if (done is not null) animation.Completed += (_, _) => done();
        target.BeginAnimation(property, animation);
    }
}
