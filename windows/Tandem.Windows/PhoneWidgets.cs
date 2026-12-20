using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Tandem;

/// <summary>Stan widżetu Muzyka.</summary>
public sealed record MusicState(string Source, string Title, string Artist, bool Playing, ImageSource? Cover, string EmptyHint);

/// <summary>
/// Rysunki widżetów telefonu po lewej (jak na makiecie, w stylu iOS): Bateria, Najnowsze zdjęcie, Muzyka.
/// Te same rysunki pokazuje galeria widżetów w trybie układania.
/// </summary>
public static class PhoneWidgets
{
    public static readonly (string Key, string Name, string Desc)[] All =
    [
        ("battery", "Bateria", "iPhone"),
        ("photo", "Najnowsze zdjęcie", "Do przeciągania"),
        ("music", "Muzyka", "iPhone i komputer"),
    ];

    public static readonly (string Key, string Name)[] Apps =
    [
        ("today", "Aktywność"), ("photo", "Galeria"), ("file", "Pliki"), ("clip", "Schowek"), ("screen", "Ekran"), ("gear", "Ustawienia"),
    ];

    private static readonly Dictionary<string, ImageSource> Icons = [];

    public static ImageSource Icon(string key)
    {
        if (!Icons.TryGetValue(key, out var icon))
        {
            var bmp = new BitmapImage(new Uri($"pack://application:,,,/Assets/Phone/icon-{key}.png"));
            bmp.Freeze();
            Icons[key] = icon = bmp;
        }
        return icon;
    }

    private static readonly Brush Black = Frozen(Color.FromRgb(0x0B, 0x0B, 0x0C));
    private static readonly Brush Track = Frozen(Color.FromRgb(0x3A, 0x3A, 0x3E));
    private static readonly Brush Muted = Frozen(Color.FromRgb(0xA9, 0xA9, 0xAE));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ---------------------------------------------------------------- Bateria

    public static FrameworkElement Battery(int? level, double size = 87)
    {
        double k = size / 87;
        var canvas = new Canvas { Width = 87, Height = 87 };
        canvas.Children.Add(Place(new Ellipse { Width = 30, Height = 30, Stroke = Track, StrokeThickness = 3.6 }, 10.5, 11.5));
        if (level is { } l && l > 0)
        {
            var color = l <= 20 ? Color.FromRgb(0xFF, 0x45, 0x3A) : Color.FromRgb(0x30, 0xD1, 0x58);
            canvas.Children.Add(new Path
            {
                Data = Arc(25.5, 26.5, 15, Math.Min(l, 99.9) / 100.0),
                Stroke = new SolidColorBrush(color), StrokeThickness = 3.6,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            });
        }
        // telefonik w środku pierścienia
        canvas.Children.Add(Place(new Rectangle { Width = 7.4, Height = 13, RadiusX = 1.7, RadiusY = 1.7, Fill = Frozen(Color.FromRgb(0x4A, 0x4A, 0x4D)),
            Stroke = Brushes.White, StrokeThickness = 1.1 }, 21.8, 20));
        canvas.Children.Add(Place(new TextBlock
        {
            Text = level is { } v ? $"{v}%" : "–", Foreground = Brushes.White, FontSize = 25, FontWeight = FontWeights.Normal,
        }, 10, 48));
        var box = new Border
        {
            Width = 87, Height = 87, CornerRadius = new CornerRadius(19), Background = Black, Child = canvas,
            ToolTip = level is null ? "Bateria iPhone'a – potrzebne połączenie Bluetooth (Ustawienia → Powiadomienia)" : $"Bateria iPhone'a: {level}%",
        };
        AutomationName(box, level is null ? "Bateria iPhone'a nieznana" : $"Bateria iPhone'a {level} procent");
        return Scaled(box, k);
    }

    private static Geometry Arc(double cx, double cy, double r, double fraction)
    {
        double angle = fraction * 2 * Math.PI;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Sin(angle), cy - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true));
        var g = new PathGeometry([figure]);
        g.Freeze();
        return g;
    }

    // ---------------------------------------------------------------- Najnowsze zdjęcie

    public static FrameworkElement Photo(ImageSource? photo, double size = 87)
    {
        var grid = new Grid { Width = 87, Height = 87 };
        var bg = new Border { CornerRadius = new CornerRadius(19) };
        if (photo is not null) bg.Background = new ImageBrush(photo) { Stretch = Stretch.UniformToFill };
        else
        {
            bg.Background = new LinearGradientBrush(Color.FromRgb(0x8F, 0xC7, 0xE8), Color.FromRgb(0x3F, 0x7F, 0x8C), 90);
            grid.Children.Add(bg);
            grid.Children.Add(new TextBlock
            {
                Text = "\uEB9F", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 24, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 14),
            });
            bg = null!;
        }
        if (bg is not null) grid.Children.Add(bg);
        grid.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(7),
            Padding = new Thickness(8, 2, 8, 3), CornerRadius = new CornerRadius(9), Background = Frozen(Color.FromArgb(0xE6, 0x10, 0x22, 0x2B)),
            Child = new TextBlock { Text = photo is null ? "Czekam" : "Przeciągnij", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold },
        });
        grid.ToolTip = photo is null ? "Najnowsze zdjęcie z iPhone'a – pojawi się, gdy Tandem na iPhonie się połączy"
                                     : "Najnowsze zdjęcie z iPhone'a – przeciągnij na pulpit albo do innej aplikacji, kliknij = Galeria";
        AutomationName(grid, "Najnowsze zdjęcie z iPhone'a");
        return Scaled(grid, size / 87);
    }

    // ---------------------------------------------------------------- Muzyka

    /// <summary>onCommand("toggle" | "next" | "source:iphone" | "source:pc"); null = podgląd bez akcji (galeria widżetów).</summary>
    public static FrameworkElement Music(MusicState state, Action<string>? onCommand, double width = 182)
    {
        var icons = (FontFamily)Application.Current.FindResource("IconFont");
        var cover = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(9), Background = Track };
        if (state.Cover is not null) cover.Background = new ImageBrush(state.Cover) { Stretch = Stretch.UniformToFill };
        else cover.Child = new TextBlock { Text = "\uE8D6", FontFamily = icons, FontSize = 16, Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };

        bool has = state.Title.Length > 0 || state.Artist.Length > 0;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        text.Children.Add(new TextBlock { Text = has ? (state.Title.Length > 0 ? state.Title : state.Artist) : "Nic nie gra", Foreground = Brushes.White,
            FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = has ? state.Artist : state.EmptyHint, Foreground = Muted, FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis });

        Button Control(string glyph, string name, string cmd, double size) => new Button
        {
            Width = 26, MinWidth = 0, Padding = new Thickness(0), Height = 34, Cursor = Cursors.Hand, Focusable = onCommand is not null, IsEnabled = has,
            ToolTip = name, Template = BareButton(),
            Content = new TextBlock { Text = glyph, FontFamily = icons, FontSize = size, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        }.With(b => { AutomationName(b, name); if (onCommand is not null) b.Click += (_, _) => onCommand(cmd); });

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        controls.Children.Add(Control(state.Playing ? "\uE769" : "\uE768", state.Playing ? "Pauza" : "Odtwórz", "toggle", 15));
        controls.Children.Add(Control("\uE893", "Następny utwór", "next", 15));
        Grid.SetColumn(text, 1);
        Grid.SetColumn(controls, 2);
        top.Children.Add(cover);
        top.Children.Add(text);
        top.Children.Add(controls);

        var devices = new UniformGrid { Rows = 1, Margin = new Thickness(0, 5, 0, 0) };
        Border Device(string key, string glyph, string label)
        {
            bool on = state.Source == key;
            var b = new Border
            {
                Height = 20, CornerRadius = new CornerRadius(10), Background = on ? Frozen(Color.FromRgb(0x3A, 0x3A, 0x3D)) : Brushes.Transparent,
                Cursor = Cursors.Hand, ToolTip = on ? null : "Pokaż muzykę: " + label,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = glyph, FontFamily = icons, FontSize = 11, Foreground = on ? Brushes.White : Muted, VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 4, 0) },
                        new TextBlock { Text = label, FontSize = 11, Foreground = on ? Brushes.White : Muted, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
                            VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            AutomationName(b, "Muzyka: " + label);
            if (onCommand is not null) b.MouseLeftButtonUp += (_, e) => { onCommand("source:" + key); e.Handled = true; };
            return b;
        }
        devices.Children.Add(Device("iphone", "\uE8EA", "iPhone"));
        devices.Children.Add(Device("pc", "\uE7F8", "Komputer"));
        var devicesBox = new Border { CornerRadius = new CornerRadius(10), Background = Frozen(Color.FromRgb(0x1C, 0x1C, 0x1E)), Child = devices,
            Margin = new Thickness(0, 5, 0, 0) };
        devices.Margin = new Thickness(2);

        var panel = new StackPanel();
        panel.Children.Add(top);
        panel.Children.Add(devicesBox);
        return new Border
        {
            Width = width, CornerRadius = new CornerRadius(19), Background = Black, Padding = new Thickness(7, 7, 7, 6), Child = panel,
        };
    }

    // ---------------------------------------------------------------- pomocnicze

    private static ControlTemplate BareButton()
    {
        var t = new ControlTemplate(typeof(Button));
        var f = new FrameworkElementFactory(typeof(Border));
        f.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        f.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        t.VisualTree = f;
        return t;
    }

    private static T With<T>(this T item, Action<T> action) { action(item); return item; }

    private static UIElement Place(UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        return e;
    }

    private static FrameworkElement Scaled(FrameworkElement e, double k)
    {
        if (Math.Abs(k - 1) < 0.01) return e;
        return new Viewbox { Width = 87 * k, Height = 87 * k, Child = e };
    }

    private static void AutomationName(DependencyObject d, string name) => System.Windows.Automation.AutomationProperties.SetName(d, name);
}
