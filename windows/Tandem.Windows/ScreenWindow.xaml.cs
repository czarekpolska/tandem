using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace Tandem;

/// <summary>
/// Okno „Ekran iPhone'a” – sam obraz z klonowania, bez niczego więcej (do udostępnienia w Discordzie).
/// Rozmiar dopasowuje się do proporcji telefonu (pion/poziom). Dwuklik / F11 = pełny ekran.
/// </summary>
public partial class ScreenWindow : Window
{
    private Size _lastFrameSize;
    private WindowState _restoreState;

    public ScreenWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Tandem.Theme.TandemTheme.ApplyFrame(this);
        var screen = App.Current.Screen;
        screen.FrameChanged += OnFrameChanged;
        screen.StateChanged += OnStateChanged;
        Closed += (_, _) =>
        {
            screen.FrameChanged -= OnFrameChanged;
            screen.StateChanged -= OnStateChanged;
        };
        OnFrameChanged();
        OnStateChanged();
        Loaded += (_, _) => FlashHint();
    }

    private void OnStateChanged()
    {
        var screen = App.Current.Screen;
        WaitingText.Text = screen.ClientName is { } name && !screen.Streaming
            ? name + " łączy się…"
            : "Na iPhonie: Centrum sterowania → Klonowanie ekranu → " + screen.DefaultName;
        if (!screen.Streaming && screen.Frame is not null && screen.ClientName is null)
        {
            WaitingTitle.Text = "Klonowanie zakończone";
        }
        else WaitingTitle.Text = "Czekam na obraz z iPhone'a";
    }

    private void OnFrameChanged()
    {
        var frame = App.Current.Screen.Frame;
        ScreenImage.Source = frame;
        WaitingPanel.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        if (frame is null) return;
        var size = new Size(frame.PixelWidth, frame.PixelHeight);
        if (size != _lastFrameSize)
        {
            // Nowy rozmiar (pierwsza klatka albo obrót telefonu) – okno przyjmuje proporcje obrazu.
            _lastFrameSize = size;
            if (WindowState == WindowState.Normal && WindowStyle != WindowStyle.None) FitToFrame(size);
        }
    }

    /// <summary>Okno w proporcjach obrazu, do 85% wysokości/szerokości pulpitu, środek w tym samym miejscu.</summary>
    private void FitToFrame(Size frame)
    {
        var area = SystemParameters.WorkArea;
        double chromeW = ActualWidth > 0 && ScreenImage.ActualWidth > 0 ? ActualWidth - ((FrameworkElement)Content).ActualWidth : 16;
        double chromeH = ActualHeight > 0 && ScreenImage.ActualHeight > 0 ? ActualHeight - ((FrameworkElement)Content).ActualHeight : 39;
        double maxW = area.Width * 0.85 - chromeW, maxH = area.Height * 0.85 - chromeH;
        double scale = Math.Min(maxW / frame.Width, maxH / frame.Height);
        double w = frame.Width * scale + chromeW, h = frame.Height * scale + chromeH;
        double cx = double.IsNaN(Left) ? area.Left + area.Width / 2 : Left + ActualWidth / 2;
        double cy = double.IsNaN(Top) ? area.Top + area.Height / 2 : Top + ActualHeight / 2;
        Width = w;
        Height = h;
        Left = Math.Clamp(cx - w / 2, area.Left, Math.Max(area.Left, area.Right - w));
        Top = Math.Clamp(cy - h / 2, area.Top, Math.Max(area.Top, area.Bottom - h));
    }

    private void Grid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleFullScreen();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) ToggleFullScreen();
        else if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) ToggleFullScreen();
    }

    private void ToggleFullScreen()
    {
        if (WindowStyle == WindowStyle.None)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _restoreState;
            ResizeMode = ResizeMode.CanResize;
        }
        else
        {
            _restoreState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal; // przejście Normal → Maximized zakrywa też pasek zadań
            WindowState = WindowState.Maximized;
            FlashHint();
        }
    }

    private void FlashHint()
    {
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2700))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(3200))));
        HintBar.BeginAnimation(OpacityProperty, fade);
    }
}
