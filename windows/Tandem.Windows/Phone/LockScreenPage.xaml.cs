using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tandem;

/// <summary>Strona „Ekran blokady”: wybór tapety i wygląd zegara. Pracuje na tych samych danych co telefon po lewej, więc oba zmieniają się razem.</summary>
public partial class LockScreenPage : UserControl
{
    private static readonly (string Key, string Name)[] Faces = [("inter", "Prosty"), ("nunito", "Okrągły"), ("serif", "Szeryfowy"), ("oswald", "Wąski")];
    private static readonly string[] Palette = ["#FFFFFF", "#FFD60A", "#FF9F0A", "#FF453A", "#FF6FA5", "#BF5AF2", "#4AA3FF", "#40C8E0", "#30D158"];

    private PhoneView? _phone;
    private LockScreens? _screens;
    private Config? _config;
    private bool _loading;

    public event Action? DoneClicked;
    public event Action? AddRequested;
    /// <summary>Zmieniono przełącznik odtwarzacza albo okładek.</summary>
    public event Action? PlayerChanged;

    public LockScreenPage() => InitializeComponent();

    public void Init(PhoneView phone, LockScreens screens, Config config)
    {
        (_phone, _screens, _config) = (phone, screens, config);
        screens.Changed += () => { if (IsVisible) Refresh(); };
        phone.MinuteChanged += () =>
        {
            if (!IsVisible) return;
            foreach (var thumb in _thumbs.Values) thumb.InvalidateVisual();
            BuildFonts(screens.Current);
        };
        screens.Edited += () => { if (IsVisible) RefreshValues(); };
    }

    /// <summary>Cała strona: nagłówek, lista tapet i ustawienia wybranej.</summary>
    public void Refresh()
    {
        if (_screens is null || _phone is null) return;
        bool editing = _phone.Current == PhoneView.Mode.Edit;
        Heading.Text = editing ? "Dostosuj" : "Ekran blokady";
        Sub.Text = editing ? $"Zegar na tapecie „{_screens.Current.Name}”. Wysokość zmienisz też uchwytem na telefonie."
                           : "Wybierz tapetę albo dodaj swoje zdjęcie. Każda ma własny zegar.";
        var first = editing ? ClockSection : WallpaperSection;
        if (Sections.Children[0] != first)
        {
            Sections.Children.Remove(first);
            Sections.Children.Insert(0, first);
            Scroll.ScrollToTop();
        }
        BuildWallpapers();
        RefreshValues();
    }

    // ---------------------------------------------------------------- tapety

    private readonly Dictionary<string, LockFace> _thumbs = [];

    private void BuildWallpapers()
    {
        const double width = 90; // siedem w rzędzie
        Wallpapers.Children.Clear();
        _thumbs.Clear();
        var plus = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "\uE710", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) },
                new TextBlock { Text = "Wybierz albo\nupuść", FontSize = 12, TextAlignment = TextAlignment.Center },
            },
        };
        var empty = new Grid { Width = width, Height = width * LockPaint.H / LockPaint.W, Children = { plus } };
        var dashed = new Rectangle { RadiusX = 15, RadiusY = 15, StrokeThickness = 1.5, StrokeDashArray = [4, 3] };
        dashed.SetResourceReference(Shape.StrokeProperty, "RingBrush");
        empty.Children.Add(dashed);
        AddTile(empty, "Własne zdjęcie", false, () => AddRequested?.Invoke());

        for (int i = 0; i < _screens!.Items.Count; i++)
        {
            int index = i;
            var screen = _screens.Items[i];
            var face = new LockFace { Screen = screen, Width = width, Height = width * LockPaint.H / LockPaint.W };
            face.Clip = LockPaint.Round(new Rect(0, 0, face.Width, face.Height), 15);
            _thumbs[screen.Id] = face;
            AddTile(face, screen.Name, screen == _screens.Current, () => _screens.Select(index));
        }
    }

    private void AddTile(FrameworkElement picture, string name, bool selected, Action click)
    {
        var ring = new Border { CornerRadius = new CornerRadius(19), BorderThickness = new Thickness(2), Padding = new Thickness(2.5), Child = picture, BorderBrush = Brushes.Transparent };
        if (selected) ring.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        var label = new TextBlock { Text = name, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0), FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty, selected ? "InkBrush" : "InkMutedBrush");
        var button = new Button { Style = (Style)FindResource("Tile"), Margin = new Thickness(0, 0, 8, 14), Content = new StackPanel { Children = { ring, label } } };
        System.Windows.Automation.AutomationProperties.SetName(button, selected ? name + ", wybrana" : name);
        button.Click += (_, _) => click();
        Wallpapers.Children.Add(button);
    }

    // ---------------------------------------------------------------- zegar

    private string _shownFonts = "", _shownSwatches = "";

    /// <summary>Suwaki, kolory i miniatura wybranej tapety – także w trakcie ciągnięcia, więc niczego pod kursorem nie buduje od nowa bez potrzeby.</summary>
    private void RefreshValues()
    {
        var s = _screens!.Current;
        _loading = true;
        if (_thumbs.TryGetValue(s.Id, out var thumb)) thumb.InvalidateVisual();

        WeightSlider.Maximum = LockPaint.Heaviest(s.Font);
        WeightSlider.Value = s.Weight;
        WeightText.Text = s.Weight switch { <= 300 => "Cienki", <= 500 => "Zwykły", <= 700 => "Półgruby", _ => "Gruby" };
        TallSlider.Value = s.Tall;
        TallText.Text = $"{s.Tall * 100:0}%";
        (s.Glass ? GlassOn : GlassOff).IsChecked = true;
        ClearRow.Visibility = s.Glass ? Visibility.Visible : Visibility.Collapsed;
        ClearSlider.Value = s.Clear;
        ClearText.Text = s.Clear < 20 ? "Przezroczyste" : s.Clear > 75 ? "Mleczne" : "";
        bool white = string.Equals(s.Color, "#FFFFFF", StringComparison.OrdinalIgnoreCase);
        ToneRow.Visibility = white ? Visibility.Collapsed : Visibility.Visible;
        ToneTrack.Value = s.Tone;
        ToneText.Text = s.Tone < 20 ? "Jasny" : s.Tone > 75 ? "Ciemny" : "";

        var fonts = $"{s.Font}/{s.Weight}";
        if (fonts != _shownFonts)
        {
            _shownFonts = fonts;
            BuildFonts(s);
        }
        var swatches = $"{s.Id}/{s.Color}/{s.Auto}";
        if (swatches != _shownSwatches)
        {
            _shownSwatches = swatches;
            var color = LockScreen.Parse(s.Color);
            ToneTrack.Background = new LinearGradientBrush([new(Colors.White, 0), new(color, 0.5), new(LockScreen.Mix(color, Color.FromRgb(0x0B, 0x0B, 0x0D), 0.75), 1)], 0);
            BuildSwatches(s);
        }
        PlayerBox.IsChecked = _config!.PhonePlayer;
        CoversBox.IsChecked = _config.PhoneCovers;
        CoversBox.IsEnabled = _config.PhonePlayer;
        _loading = false;
    }

    private void BuildFonts(LockScreen s)
    {
        Fonts.Children.Clear();
        foreach (var (key, name) in Faces)
        {
            var sample = new ClockSample { Font = key, Weight = Math.Min(s.Weight, LockPaint.Heaviest(key)) };
            sample.SetResourceReference(ClockSample.InkProperty, "InkBrush");
            var box = new Border { Height = 66, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, Child = sample };
            box.SetResourceReference(Border.BackgroundProperty, "BgControlBrush");
            if (key == s.Font) box.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            var button = new Button { Style = (Style)FindResource("Tile"), Margin = new Thickness(0, 0, 10, 0), Content = box, ToolTip = name };
            System.Windows.Automation.AutomationProperties.SetName(button, "Krój zegara: " + name);
            button.Click += (_, _) => _screens!.Edit(x =>
            {
                x.Font = key;
                x.Weight = Math.Min(x.Weight, LockPaint.Heaviest(key));
            });
            Fonts.Children.Add(button);
        }
    }

    private void BuildSwatches(LockScreen s)
    {
        Swatches.Children.Clear();
        bool known = false;
        foreach (var hex in Palette)
        {
            bool on = string.Equals(hex, s.Color, StringComparison.OrdinalIgnoreCase) && !s.Auto;
            known |= on;
            AddSwatch(new SolidColorBrush(LockScreen.Parse(hex)), on, "Kolor " + hex, () => SetColor(hex, false));
        }
        AddSwatch(new ImageBrush(LockImages.Get(s)) { Stretch = Stretch.UniformToFill }, s.Auto, "Kolor z tapety", () => SetColor(LockScreen.Hex(LockImages.Accent(s)), true));
        var rainbow = new LinearGradientBrush([new(Color.FromRgb(0xFF, 0x3B, 0x30), 0), new(Color.FromRgb(0xFF, 0xCC, 0), 0.25), new(Color.FromRgb(0x34, 0xC7, 0x59), 0.5),
            new(Color.FromRgb(0x32, 0xAD, 0xE6), 0.75), new(Color.FromRgb(0xAF, 0x52, 0xDE), 1)], 45);
        AddSwatch(!known && !s.Auto ? new SolidColorBrush(LockScreen.Parse(s.Color)) : rainbow, !known && !s.Auto, "Dowolny kolor", PickColor);
    }

    private void AddSwatch(Brush fill, bool selected, string name, Action click)
    {
        var dot = new Ellipse { Width = 36, Height = 36, Fill = fill, StrokeThickness = 1, Stroke = new SolidColorBrush(Color.FromArgb(0x55, 0x80, 0x80, 0x80)) };
        var ring = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(23), BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, Child = dot };
        if (selected) ring.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        var button = new Button { Style = (Style)FindResource("Tile"), Margin = new Thickness(0, 0, 4, 4), Content = ring, ToolTip = name };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        Swatches.Children.Add(button);
    }

    private void SetColor(string hex, bool auto) => _screens!.Edit(s => (s.Color, s.Auto, s.Tone) = (hex, auto, 50));

    private void PickColor()
    {
        var now = LockScreen.Parse(_screens!.Current.Color);
        using var dialog = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(now.R, now.G, now.B) };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetColor(LockScreen.Hex(Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B)), false);
    }

    private void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _screens is null || sender is not Slider { Tag: string key }) return;
        _screens.Edit(s =>
        {
            switch (key)
            {
                case "weight": s.Weight = (int)e.NewValue; break;
                case "tall": s.Tall = Math.Round(e.NewValue * 20) / 20; break;
                case "clear": s.Clear = (int)e.NewValue; break;
                case "tone": s.Tone = (int)e.NewValue; break;
            }
        });
    }

    private void Glass_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loading) _screens?.Edit(s => s.Glass = sender == GlassOn);
    }

    private void Player_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _config is null) return;
        _config.PhonePlayer = PlayerBox.IsChecked == true;
        _config.PhoneCovers = CoversBox.IsChecked == true;
        CoversBox.IsEnabled = _config.PhonePlayer;
        _config.Save();
        PlayerChanged?.Invoke();
    }

    private void Done_Click(object sender, RoutedEventArgs e) => DoneClicked?.Invoke();
}

/// <summary>Godzina jednym krojem, na przycisku wyboru.</summary>
public sealed class ClockSample : FrameworkElement
{
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink), typeof(Brush), typeof(ClockSample),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public string Font { get; init; } = "inter";
    public int Weight { get; init; } = 600;

    protected override void OnRender(DrawingContext dc) => LockPaint.Sample(dc, Font, Weight, RenderSize, Ink ?? Brushes.White);
}
