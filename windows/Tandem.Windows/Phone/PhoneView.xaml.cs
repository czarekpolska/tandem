using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tandem;

/// <summary>
/// Telefon po lewej stronie okna: iPhone z ekranem blokady. Przytrzymanie (albo prawy klik, Enter) otwiera galerię tapet jak na iPhonie,
/// „Dostosuj” pozwala zmienić zegar i kadr zdjęcia. Gdy coś gra, na ekranie jest odtwarzacz. Pochyla się za myszą (<see cref="PhoneTilt"/>).
/// </summary>
public partial class PhoneView : UserControl
{
    public enum Mode { Idle, Gallery, Edit }

    private const double CardWidth = 155.4, CardStep = 167.4;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(480) };
    private PhoneTilt? _tilt;
    private LockScreens? _screens;
    private LockScreen? _before;
    private Mode _mode;
    private string _minute = "";
    private bool _offline, _big, _tiltWanted = true;

    public event Action<Mode>? ModeChanged;
    /// <summary>Zegar pokazał nową minutę.</summary>
    public event Action? MinuteChanged;
    /// <summary>Aparat na ekranie blokady.</summary>
    public event Action? CameraClicked;
    public event Action? TorchClicked;
    /// <summary>Klik w pasek „niepołączony”.</summary>
    public event Action? OfflineClicked;
    /// <summary>„+” w galerii.</summary>
    public event Action? AddRequested;
    /// <summary>Upuszczono pliki, które nie są zdjęciem.</summary>
    public event Action<string[]>? FilesDropped;
    /// <summary>Krótki komunikat dla użytkownika.</summary>
    public event Action<string>? Message;
    /// <summary>"toggle", "next", "previous", "source:iphone", "source:pc".</summary>
    public event Action<string>? MusicCommand;

    public Mode Current => _mode;
    internal PhoneTilt? Tilt => _tilt;

    public PhoneView()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => UpdateClock();
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            _down = null;
            ReleaseScreen();
            OpenGallery();
        };
        Player.Command += c => MusicCommand?.Invoke(c);
        Player.CoverClicked += () => SetBig(true);
        Loaded += (_, _) =>
        {
            BuildTilt();
            UpdateClock();
        };
        IsVisibleChanged += (_, _) => _clock.IsEnabled = IsVisible;
        // Cały obszar wokół telefonu: pochylenie zaczyna się, zanim kursor dojedzie do krawędzi.
        MouseMove += (_, e) =>
        {
            var p = e.GetPosition(Host);
            _tilt?.Aim((p.X / Host.Width - 0.5) * 2, (0.5 - p.Y / Host.Height) * 2);
        };
        MouseLeave += (_, _) => { if (!IsMouseCaptureWithin) _tilt?.Rest(); };
    }

    public void Init(LockScreens screens, bool tilt)
    {
        _screens = screens;
        _tiltWanted = tilt;
        screens.Edited += ShowScreen;
        screens.Changed += () => { ShowScreen(); if (_mode == Mode.Gallery) BuildCards(); MoveTrack(animate: true); UpdateGalleryLabel(); };
        ShowScreen();
    }

    /// <summary>Ustawienia → Wygląd → Efekt 3D.</summary>
    public void SetTilt(bool on)
    {
        _tiltWanted = on;
        if (_tilt is not null) _tilt.Enabled = on;
    }

    // ---------------------------------------------------------------- 3D

    private void BuildTilt()
    {
        if (_tilt is not null) return;
        _tilt = new PhoneTilt(Host, Face, Body(), new Size(Host.Width, Host.Height), new Size(Width, Height)) { Enabled = _tiltWanted };
        Root.Children.Add(_tilt.View);
        _tilt.Moved += OnTilted;
        // W ruchu cały ekran maluje się od nowa co klatkę. Kontury cyfr i szkło są drogie, więc na ten czas zamieniają się w gotowe obrazki.
        _tilt.Switched += moving =>
        {
            foreach (var part in new UIElement[] { Wall, Clock, TorchButton, CameraButton, Player.Backdrop })
                part.CacheMode = moving ? new BitmapCache(1.56) { SnapsToDevicePixels = false } : null;
        };
    }

    /// <summary>Sama obudowa: z niej składa się grubość telefonu.</summary>
    private static FrameworkElement Body()
    {
        var canvas = new Canvas { Width = 190.32, Height = 383.76 };
        var metal = LockPaint.Freeze(new LinearGradientBrush([new(Color.FromRgb(0xD8, 0xD9, 0xDC), 0), new(Color.FromRgb(0x9A, 0x9B, 0x9F), 0.5), new(Color.FromRgb(0xC4, 0xC5, 0xC9), 1)], 90));
        void Add(double x, double y, double w, double h, double r)
        {
            var part = new Border { Width = w * 0.78, Height = h * 0.78, CornerRadius = new CornerRadius(r * 0.78), Background = metal };
            Canvas.SetLeft(part, x * 0.78);
            Canvas.SetTop(part, y * 0.78);
            canvas.Children.Add(part);
        }
        Add(3, 0, 238, 492, 47);
        Add(1, 88, 5, 18, 2);
        Add(1, 124, 5, 36, 2);
        Add(1, 170, 5, 36, 2);
        Add(238, 140, 5, 58, 2);
        return canvas;
    }

    private void OnTilted(double x, double y, double lift)
    {
        // Tapeta, zegar i odtwarzacz są jednym ekranem i pochylają się razem z telefonem. Osobne przesuwanie zegara (0.15.0)
        // wyglądało, jakby godzina i data wisiały nad telefonem.
        double tilt = Math.Min(1, Math.Sqrt(x * x + y * y));
        Glare.Opacity = tilt * 0.62;
        GlareMove.X = -x * 0.55 - y * 0.12;
        MetalTurn.Angle = x * 55 + y * 25;
        ShadowMove.X = -x * 9;
        ShadowScale.ScaleX = 1 - lift * 0.012;
        ShadowScale.ScaleY = 1 - lift * 0.02 + Math.Abs(y) * 0.08;
    }

    /// <summary>iPhone się połączył.</summary>
    public void Welcome()
    {
        _tilt?.Bounce();
        Ring();
    }

    private void Ring()
    {
        if (!Motion.On || !_tiltWanted || !IsVisible) return;
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(1000);
        var grow = new System.Windows.Media.Animation.DoubleAnimation(0.92, 1.36, time) { EasingFunction = ease };
        RippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        RippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(0.9, 2.9, time) { EasingFunction = ease });
        Ripple.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0, time));
    }

    // ---------------------------------------------------------------- treść ekranu

    private void ShowScreen()
    {
        if (_screens is null) return;
        var s = _screens.Current;
        Wall.Screen = Clock.Screen = s;
        TorchButton.Screen = CameraButton.Screen = s;
        Player.Screen = s;
        TipText.Text = s.Own ? "Przesuń, kółko powiększa" : "Pociągnij uchwyt zegara";
        if (_mode == Mode.Gallery && CardOf(_screens.Index) is { } card) card.Screen = s;
    }

    private void UpdateClock()
    {
        var minute = LockPaint.Date(DateTime.Now) + LockPaint.Time(DateTime.Now);
        if (minute == _minute) return;
        _minute = minute;
        Clock.InvalidateVisual();
        MinuteChanged?.Invoke();
        if (_mode == Mode.Gallery) foreach (var card in Track.Children.OfType<Border>()) (card.Child as LockFace)?.InvalidateVisual();
    }

    /// <summary>
    /// Bateria iPhone'a (null = nieznana, wtedy sama ikonka). Jak w iOS: biała z ciemnymi cyframi, przy ładowaniu zielona z białymi,
    /// poniżej 20% czerwona z białymi.
    /// </summary>
    public void SetBattery(int? level, bool charging = false)
    {
        bool low = level is <= 20 && !charging;
        var color = charging ? Color.FromRgb(0x2F, 0xB3, 0x50) : low ? Color.FromRgb(0xF0, 0x3E, 0x34) : Colors.White;
        BatteryFill.Width = 24.0 * (level ?? 75) / 100;
        BatteryFill.Background = new SolidColorBrush(color);
        // Pusta część w tym samym odcieniu – cyfry stoją na obu i muszą być czytelne wszędzie.
        BatteryBack.Background = new SolidColorBrush(Color.FromArgb(0xA6, color.R, color.G, color.B));
        BatteryText.Text = level?.ToString() ?? "";
        BatteryText.Foreground = charging || low ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11));
        Battery.ToolTip = level is null ? null : charging ? $"Bateria iPhone'a: {level}%, ładuje się" : $"Bateria iPhone'a: {level}%";
    }

    public void SetTorch(bool on) => TorchButton.Lit = on;

    /// <summary>Niepołączony telefon: wyspa rozwija się w pasek. Reszta działa dalej.</summary>
    public void SetOffline(bool offline, string title = "iPhone niepołączony", string hint = "Otwórz Tandem na iPhonie")
    {
        OfflineTitle.Text = title;
        Island.ToolTip = offline ? hint : null;
        if (_offline == offline) return;
        bool returned = _offline && IsLoaded;
        _offline = offline;
        UpdateTop();
        if (returned) Welcome();
    }

    private void UpdateTop()
    {
        bool mirroring = Mirror.Visibility == Visibility.Visible;
        bool frame = mirroring && MirrorImage.Source is not null;
        bool bar = _offline && _mode != Mode.Edit && !mirroring;
        Island.Visibility = frame || _mode == Mode.Edit ? Visibility.Collapsed : Visibility.Visible;
        Island.Cursor = bar ? Cursors.Hand : null;
        Motion.To(Island, WidthProperty, bar ? 176 : 70, 420, 0.35);
        Motion.To(Island, HeightProperty, bar ? 30 : 20, 420, 0.35);
        Motion.To(OfflineRow, OpacityProperty, bar ? 1 : 0, bar ? 380 : 90);
        StatusBar.Visibility = bar || _mode != Mode.Idle ? Visibility.Hidden : Visibility.Visible;
        EditBar.Visibility = _mode == Mode.Edit ? Visibility.Visible : Visibility.Collapsed;
        if (_tilt is not null) _tilt.Still = _mode != Mode.Idle || mirroring;
    }

    /// <summary>Zakładka Ekran: telefon pokazuje sklonowany ekran iPhone'a (frame = null → czekanie z podpowiedzią).</summary>
    public void SetMirror(bool on, ImageSource? frame = null, string title = "", string text = "")
    {
        if (on && _mode != Mode.Idle) Close();
        Mirror.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            if (!ReferenceEquals(MirrorImage.Source, frame)) MirrorImage.Source = frame;
            MirrorWaiting.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
            MirrorTitle.Text = title;
            MirrorText.Text = text;
        }
        UpdateTop();
    }

    // ---------------------------------------------------------------- muzyka

    /// <summary>null = cisza, odtwarzacz znika.</summary>
    public void SetMusic(MusicState? music, string onPhone = "", string onPc = "")
    {
        if (music is null)
        {
            SetBig(false);
            Player.Hide();
            return;
        }
        if (!ReferenceEquals(CoverImage.ImageSource, music.Cover)) CoverImage.ImageSource = music.Cover;
        if (music.Cover is null) SetBig(false);
        Player.Show(music, onPhone, onPc);
        if (_mode != Mode.Idle) Player.Visibility = Visibility.Collapsed; // przy tapetach go nie widać, wróci po „Gotowe”
    }

    /// <summary>Duża okładka wyrasta z małej, a zegar robi jej miejsce – jak na iPhonie.</summary>
    private void SetBig(bool big)
    {
        if (_big == big || _screens is null) return;
        _big = big;
        Player.Pick(false);
        Player.Big = big;
        Cover.IsHitTestVisible = big;
        if (big)
        {
            CoverScale.ScaleX = CoverScale.ScaleY = 0.24;
            (CoverMove.X, CoverMove.Y) = (-77, 100);
        }
        Motion.To(Cover, OpacityProperty, big ? 1 : 0, big ? 200 : 260);
        Motion.To(CoverScale, ScaleTransform.ScaleXProperty, big ? 1 : 0.24, 480, big ? 0.3 : 0);
        Motion.To(CoverScale, ScaleTransform.ScaleYProperty, big ? 1 : 0.24, 480, big ? 0.3 : 0);
        Motion.To(CoverMove, TranslateTransform.XProperty, big ? 0 : -77, 480, big ? 0.3 : 0);
        Motion.To(CoverMove, TranslateTransform.YProperty, big ? 0 : 100, 480, big ? 0.3 : 0);
        double tall = _screens.Current.Tall;
        Clock.BeginAnimation(LockFace.TallProperty, null);
        Clock.Tall = big ? tall : 1;
        Motion.To(Clock, LockFace.TallProperty, big ? 1 : tall, 460, done: () =>
        {
            if (_big) return;
            Clock.BeginAnimation(LockFace.TallProperty, null);
            Clock.Tall = 0; // znowu z ustawień
        });
    }

    private void Cover_Click(object sender, MouseButtonEventArgs e) => SetBig(false);
    internal void BigCover(bool big) => SetBig(big);

    private void HideExtras()
    {
        SetBig(false);
        Player.Pick(false);
    }

    // ---------------------------------------------------------------- galeria tapet

    public void OpenGallery()
    {
        if (_mode == Mode.Gallery || _screens is null || Mirror.Visibility == Visibility.Visible) return;
        HideExtras();
        SetMode(Mode.Gallery);
        BuildCards();
        MoveTrack(animate: false);
        UpdateGalleryLabel();
        Gallery.IsHitTestVisible = true;
        Motion.To(Gallery, OpacityProperty, 1, 260);
        Scale(0.7, () => { if (_mode == Mode.Gallery) Live.Visibility = Visibility.Hidden; });
        Focus();
    }

    /// <summary>Wraca na zwykły ekran blokady z wybraną tapetą.</summary>
    public void Close()
    {
        if (_mode == Mode.Idle) return;
        Live.Visibility = Visibility.Visible;
        Clock.Editing = false;
        Gallery.IsHitTestVisible = false;
        SetMode(Mode.Idle);
        Motion.To(Gallery, OpacityProperty, 0, 240);
        Scale(1, null);
    }

    public void Customize()
    {
        if (_screens is null) return;
        HideExtras();
        _before = _screens.Current.Copy();
        Live.Visibility = Visibility.Visible;
        Gallery.IsHitTestVisible = false;
        SetMode(Mode.Edit);
        Clock.Editing = true;
        Motion.To(Gallery, OpacityProperty, 0, 240);
        Scale(1, null);
    }

    private void SetMode(Mode mode)
    {
        _mode = mode;
        bool idle = mode == Mode.Idle;
        Player.Visibility = idle && Player.Shown ? Visibility.Visible : Visibility.Collapsed;
        Bottom.IsHitTestVisible = idle;
        Bottom.Opacity = mode == Mode.Edit ? 0.35 : 1;
        Tip.Visibility = mode == Mode.Edit ? Visibility.Visible : Visibility.Collapsed;
        Screen.Cursor = mode == Mode.Edit ? Cursors.SizeAll : Cursors.Hand;
        UpdateTop();
        ModeChanged?.Invoke(mode);
    }

    private void Scale(double to, Action? done)
    {
        Motion.To(LiveScale, ScaleTransform.ScaleXProperty, to, 400, to < 1 ? 0.25 : 0);
        Motion.To(LiveScale, ScaleTransform.ScaleYProperty, to, 400, to < 1 ? 0.25 : 0, done);
    }

    private void BuildCards()
    {
        Track.Children.Clear();
        for (int i = 0; i < _screens!.Items.Count; i++)
        {
            var face = new LockFace { Screen = _screens.Items[i], Width = CardWidth, Height = CardWidth * LockPaint.H / LockPaint.W };
            var card = new Border { Child = face, Tag = i, Clip = LockPaint.Round(new Rect(0, 0, face.Width, face.Height), 27.5) };
            Canvas.SetLeft(card, 111 - CardWidth / 2 + i * CardStep);
            Canvas.SetTop(card, 58.5);
            Track.Children.Add(card);
        }
    }

    private LockFace? CardOf(int index) => index >= 0 && index < Track.Children.Count ? (Track.Children[index] as Border)?.Child as LockFace : null;

    private void MoveTrack(bool animate)
    {
        if (_screens is null) return;
        double to = -_screens.Index * CardStep;
        if (animate) Motion.To(TrackMove, TranslateTransform.XProperty, to, 380);
        else
        {
            TrackMove.BeginAnimation(TranslateTransform.XProperty, null);
            TrackMove.X = to;
        }
    }

    private void UpdateGalleryLabel()
    {
        if (_screens is null) return;
        GalleryName.Text = _screens.Current.Name;
        DeleteButton.Visibility = _screens.Current.Own ? Visibility.Visible : Visibility.Hidden;
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => _screens?.Remove();
    private void Add_Click(object sender, RoutedEventArgs e) => AddRequested?.Invoke();
    private void Customize_Click(object sender, RoutedEventArgs e) => Customize();
    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_before is { } before && _screens?.Current.Id == before.Id) _screens.Edit(s => s.CopyFrom(before));
        Clock.Editing = false;
        OpenGallery();
    }

    /// <summary>Własne zdjęcie: zapis i od razu dostosowywanie.</summary>
    public void AddPicture(string path)
    {
        if (_screens?.Add(path) is { } error) Message?.Invoke(error);
        else Customize();
    }

    // ---------------------------------------------------------------- mysz i klawiatura

    private enum Grab { Hold, Track, Picture, Handle }
    private (Point At, Grab What, double X, double Y)? _down;
    private bool _dragged;
    private int _wheelAt;

    private static bool Within(object? source, DependencyObject root)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d == root) return true;
        return false;
    }

    private static bool OnButton(object? source)
    {
        for (var d = source as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
        return false;
    }

    private void Screen_Down(object sender, MouseButtonEventArgs e)
    {
        if (_screens is null || Mirror.Visibility == Visibility.Visible) return;
        var at = e.GetPosition(Screen);
        _dragged = false;
        switch (_mode)
        {
            case Mode.Idle:
                if (Player.Picking && !Within(e.OriginalSource, Player))
                {
                    Player.Pick(false);
                    e.Handled = true;
                    return;
                }
                if (Within(e.OriginalSource, Player) || Within(e.OriginalSource, Cover) || _offline && Within(e.OriginalSource, Island)) return;
                _down = (at, Grab.Hold, 0, 0);
                _tilt?.Press(true);
                _hold.Start();
                break;
            case Mode.Gallery:
                if (OnButton(e.OriginalSource)) return;
                _down = (at, Grab.Track, TrackMove.X, 0);
                TrackMove.BeginAnimation(TranslateTransform.XProperty, null);
                TrackMove.X = _down.Value.X;
                Screen.CaptureMouse();
                break;
            case Mode.Edit:
                if (OnButton(e.OriginalSource)) return;
                var s = _screens.Current;
                var clock = LockPaint.ClockArea(s, s.Tall);
                bool handle = new Rect(160, clock.Bottom - 6, 46, 30).Contains(at);
                _down = (at, handle ? Grab.Handle : Grab.Picture, handle ? s.Tall : s.X, s.Y);
                Screen.CaptureMouse();
                break;
        }
    }

    private void Screen_Move(object sender, MouseEventArgs e)
    {
        var at = e.GetPosition(Screen);
        if (_mode == Mode.Edit && _down is null && _screens is not null)
        {
            var area = LockPaint.ClockArea(_screens.Current, _screens.Current.Tall);
            Screen.Cursor = new Rect(160, area.Bottom - 6, 46, 30).Contains(at) ? Cursors.SizeNS : OnButton(e.OriginalSource) ? Cursors.Hand : Cursors.SizeAll;
        }
        if (_down is not { } down || _screens is null) return;
        var move = at - down.At;
        if (!_dragged && move.Length < 6) return;
        _dragged = true;
        switch (down.What)
        {
            case Grab.Hold:
                _hold.Stop();
                ReleaseScreen();
                break;
            case Grab.Track:
                TrackMove.X = down.X + move.X;
                break;
            case Grab.Handle:
                _screens.Edit(s => s.Tall = Math.Clamp(Math.Round((down.X + move.Y / 45) * 20) / 20, 1, 2.6));
                break;
            case Grab.Picture:
                _screens.Edit(s =>
                {
                    s.X = Math.Clamp(down.X - move.X * 0.5, 0, 100);
                    s.Y = Math.Clamp(down.Y - move.Y * 0.35, 0, 100);
                });
                break;
        }
    }

    private void Screen_Up(object sender, MouseButtonEventArgs e)
    {
        _hold.Stop();
        var down = _down;
        _down = null;
        ReleaseScreen();
        if (Screen.IsMouseCaptured) Screen.ReleaseMouseCapture();
        if (down is not { } d || _screens is null) return;
        if (d.What == Grab.Hold && !_dragged && !OnButton(e.OriginalSource))
        {
            Ring();
            if (_big) SetBig(false);
        }
        if (d.What != Grab.Track) return;
        double moved = e.GetPosition(Screen).X - d.At.X;
        if (_dragged)
        {
            int by = Math.Abs(moved) > 28 ? Math.Max(1, (int)Math.Round(Math.Abs(moved) / CardStep)) * -Math.Sign(moved) : 0;
            Choose(_screens.Index + by);
            return;
        }
        int hit = (int)Math.Round((d.At.X - 111 - TrackMove.X) / CardStep);
        if (d.At.Y is < 58 or > 392) return;
        if (hit == _screens.Index) Close();
        else Choose(hit);
    }

    private void Choose(int index)
    {
        index = Math.Clamp(index, 0, _screens!.Items.Count - 1);
        if (index == _screens.Index) MoveTrack(animate: true);
        else _screens.Select(index);
    }

    private void ReleaseScreen() => _tilt?.Press(false);

    private void Screen_RightUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode != Mode.Idle) return;
        OpenGallery();
        e.Handled = true;
    }

    private void Screen_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (_screens is null || _mode == Mode.Idle) return;
        e.Handled = true;
        if (_mode == Mode.Edit)
        {
            _screens.Edit(s => s.Zoom = Math.Clamp(s.Zoom * (e.Delta > 0 ? 1.06 : 1 / 1.06), 1, 3));
            return;
        }
        if (Environment.TickCount - _wheelAt < 200) return;
        _wheelAt = Environment.TickCount;
        Choose(_screens.Index - Math.Sign(e.Delta));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_screens is null || e.Handled) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Enter or Key.Space when _mode == Mode.Idle && e.OriginalSource == this: OpenGallery(); break;
            case Key.Enter when _mode == Mode.Gallery && e.OriginalSource == this: Close(); break;
            case Key.Escape when _mode != Mode.Idle: Close(); break;
            case Key.Escape when _big || Player.Picking: HideExtras(); break;
            case Key.Left when _mode == Mode.Gallery: Choose(_screens.Index - 1); break;
            case Key.Right when _mode == Mode.Gallery: Choose(_screens.Index + 1); break;
            default: e.Handled = false; break;
        }
    }

    // Przytrzymanie otwarło już tapety, a palec schodzi z przycisku – to nie jest kliknięcie.
    private void Torch_Click(object sender, RoutedEventArgs e) { if (_mode == Mode.Idle) TorchClicked?.Invoke(); }
    private void Camera_Click(object sender, RoutedEventArgs e) { if (_mode == Mode.Idle) CameraClicked?.Invoke(); }

    private void Island_Click(object sender, MouseButtonEventArgs e)
    {
        if (_offline) OfflineClicked?.Invoke();
    }

    // ---------------------------------------------------------------- upuszczanie zdjęcia

    protected override void OnDragOver(DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = files && Picture(e) is not null ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    protected override void OnDrop(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (Picture(e) is { } picture) AddPicture(picture);
        else FilesDropped?.Invoke(files);
    }

    /// <summary>Jedno zdjęcie = tapeta; cokolwiek innego idzie na iPhone'a jako plik.</summary>
    private static string? Picture(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files
        && System.IO.Path.GetExtension(files[0]).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".heic" or ".webp" or ".bmp" ? files[0] : null;
}
