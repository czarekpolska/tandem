using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Tandem;

/// <summary>
/// Telefon po lewej stronie głównego okna: iPhone z ekranem głównym – widżety (Bateria, Najnowsze zdjęcie, Muzyka) i ikonki,
/// które są skrótami do zakładek (klucze: today, msg, people, photo, file, clip, cam, screen, gear).
/// Przytrzymanie = tryb układania jak na iPhonie: drganie, minusy, „+” (galeria widżetów), „Gotowe”, przesuwanie ikonek.
/// </summary>
public partial class PhoneView : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private Config? _config;
    private bool _editing, _swallowClick, _offline, _batteryLive;
    private Point _downAt;
    private string? _dragApp;

    private int? _battery;
    private ImageSource? _photo;
    private MusicState _music = new("iphone", "", "", false, null, "");

    /// <summary>Kliknięto ikonkę aplikacji (klucz zakładki).</summary>
    public event Action<string>? AppClicked;
    /// <summary>Klik w widżet zdjęcia (otwórz Galerię).</summary>
    public event Action? PhotoClicked;
    /// <summary>Przeciąganie zdjęcia z widżetu: zwraca pliki (null = jeszcze się pobiera).</summary>
    public Func<string[]?>? PhotoFiles { get; set; }
    /// <summary>Przycisk w widżecie Muzyka: "toggle", "next", "source:iphone", "source:pc".</summary>
    public event Action<string>? MusicCommand;
    /// <summary>„+” w trybie układania (galeria widżetów).</summary>
    public event Action? AddRequested;
    public event Action<bool>? EditingChanged;

    public bool Editing => _editing;

    public PhoneView()
    {
        InitializeComponent();
        AppPeople.CommandParameter = "people";
        AppMsg.CommandParameter = "msg";
        AppCam.CommandParameter = "cam";
        _clock.Tick += (_, _) => UpdateClock();
        _hold.Tick += (_, _) => { _hold.Stop(); _swallowClick = true; SetEditing(true); };
        Loaded += (_, _) => { UpdateClock(); _clock.Start(); };
        Unloaded += (_, _) => _clock.Stop();
    }

    /// <summary>Układ (widżety, ikonki) zapisany w konfiguracji.</summary>
    public void Init(Config config)
    {
        _config = config;
        _music = _music with { Source = config.PhoneMusicSource };
        BuildHome();
    }

    private void UpdateClock() => Clock.Text = DateTime.Now.ToString("H:mm");

    // ---------------------------------------------------------------- dane widżetów

    public void SetBattery(int? level)
    {
        if (_battery == level) return;
        _battery = level;
        BuildHome();
    }

    public void SetPhoto(ImageSource? photo)
    {
        if (ReferenceEquals(_photo, photo)) return;
        _photo = photo;
        BuildHome();
    }

    public void SetMusic(MusicState music)
    {
        if (_music == music) return;
        _music = music;
        BuildHome();
    }

    // ---------------------------------------------------------------- ekran główny

    private void BuildHome()
    {
        if (_config is null) return;
        HomeArea.Children.Clear();
        var widgets = _config.PhoneWidgets;

        var small = widgets.Where(w => w is "battery" or "photo").ToList();
        if (small.Count > 0)
        {
            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var key in small)
            {
                var item = Wrap(key, key == "battery" ? PhoneWidgets.Battery(_battery) : PhotoWidget(), isWidget: true);
                if (!_editing && (key == "battery" ? !_batteryLive : _offline)) item.Opacity = 0.5;
                DockPanel.SetDock(item, small.Count == 2 && key == small[1] ? Dock.Right : Dock.Left);
                row.Children.Add(item);
            }
            HomeArea.Children.Add(row);
        }
        if (widgets.Contains("music"))
        {
            var music = Wrap("music", PhoneWidgets.Music(_music, cmd => { if (!_editing) MusicCommand?.Invoke(cmd); }), isWidget: true);
            ((FrameworkElement)music).Margin = new Thickness(0, 0, 0, 11);
            HomeArea.Children.Add(music);
        }

        var apps = new WrapPanel { Margin = new Thickness(-3, 0, -3, 0), ItemWidth = 47 };
        foreach (var key in _config.PhoneHomeApps)
        {
            var name = PhoneWidgets.Apps.FirstOrDefault(a => a.Key == key).Name;
            if (name is null) continue;
            var button = new Button
            {
                Style = (Style)FindResource("AppIcon"), Tag = PhoneWidgets.Icon(key), Content = name, CommandParameter = key, Margin = new Thickness(0, 0, 0, 7),
            };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += App_Click;
            apps.Children.Add(Wrap(key, button, isWidget: false));
        }
        HomeArea.Children.Add(apps);
    }

    private FrameworkElement PhotoWidget()
    {
        var w = PhoneWidgets.Photo(_photo);
        w.Cursor = _photo is null ? Cursors.Arrow : Cursors.Hand;
        w.MouseLeftButtonUp += (_, e) =>
        {
            if (_editing || _swallowClick) return;
            PhotoClicked?.Invoke();
        };
        w.MouseMove += (_, e) =>
        {
            if (_editing || e.LeftButton != MouseButtonState.Pressed || _photo is null) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _downAt.X) < 6 && Math.Abs(p.Y - _downAt.Y) < 6) return;
            _hold.Stop();
            if (PhotoFiles?.Invoke() is { Length: > 0 } files)
                DragDrop.DoDragDrop(w, new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy);
        };
        return w;
    }

    /// <summary>W trybie układania element drży i ma minus w rogu.</summary>
    private UIElement Wrap(string key, FrameworkElement content, bool isWidget)
    {
        var grid = new Grid { Tag = (isWidget ? "w:" : "a:") + key, HorizontalAlignment = HorizontalAlignment.Left };
        grid.Children.Add(content);
        if (!_editing) return grid;

        var minus = new Button
        {
            Width = 19, MinWidth = 0, Height = 19, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(isWidget ? -6 : 0, -6, 0, 0), Cursor = Cursors.Hand, ToolTip = "Usuń z ekranu (funkcja zostaje w zakładkach)",
            Template = (ControlTemplate)FindResource("MinusButton"),
        };
        System.Windows.Automation.AutomationProperties.SetName(minus, "Usuń: " + key);
        minus.Click += (_, _) => Remove(key, isWidget);
        grid.Children.Add(minus);

        var rotate = new RotateTransform();
        grid.RenderTransformOrigin = new Point(0.5, 0.5);
        grid.RenderTransform = rotate;
        var deg = isWidget ? 0.8 : 2.2;
        var wobble = new DoubleAnimation(-deg, deg, TimeSpan.FromMilliseconds(130 + key.Length * 7))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(key.Length * 23 % 120),
        };
        if (!SystemParameters.ClientAreaAnimation) rotate.Angle = deg; // „mniej ruchu” w Windowsie – sam przechył
        else rotate.BeginAnimation(RotateTransform.AngleProperty, wobble);
        return grid;
    }

    private void Remove(string key, bool isWidget)
    {
        if (_config is null) return;
        (isWidget ? _config.PhoneWidgets : _config.PhoneHomeApps).Remove(key);
        _config.Save();
        BuildHome();
        LayoutChanged?.Invoke();
    }

    /// <summary>Galeria widżetów dodała coś na telefon.</summary>
    public event Action? LayoutChanged;

    public void Add(string key, bool isWidget)
    {
        if (_config is null) return;
        if (isWidget)
        {
            if (_config.PhoneWidgets.Contains(key)) return;
            // kolejność jak na iPhonie: małe widżety u góry, muzyka pod nimi
            var order = PhoneWidgets.All.Select(w => w.Key).ToList();
            _config.PhoneWidgets.Add(key);
            _config.PhoneWidgets.Sort((a, b) => order.IndexOf(a).CompareTo(order.IndexOf(b)));
        }
        else if (!_config.PhoneHomeApps.Contains(key)) _config.PhoneHomeApps.Add(key);
        _config.Save();
        BuildHome();
        LayoutChanged?.Invoke();
    }

    // ---------------------------------------------------------------- tryb układania

    public void SetEditing(bool editing)
    {
        if (_editing == editing) return;
        _editing = editing;
        UpdateTop();
        BuildHome();
        EditingChanged?.Invoke(editing);
    }

    private void EditAdd_Click(object sender, RoutedEventArgs e) => AddRequested?.Invoke();
    private void EditDone_Click(object sender, RoutedEventArgs e) => SetEditing(false);

    private void Home_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _downAt = e.GetPosition(this);
        _swallowClick = false;
        _dragApp = null;
        if (_editing)
        {
            // przesuwanie ikonki: zapamiętujemy, którą chwycono
            _dragApp = ItemKey(e.OriginalSource as DependencyObject, "a:");
            return;
        }
        if (Mirror.Visibility != Visibility.Visible) _hold.Start();
    }

    private void Home_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _downAt.X) > 6 || Math.Abs(p.Y - _downAt.Y) > 6) _hold.Stop();
    }

    private void Home_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _hold.Stop();
        if (!_editing || _dragApp is null || _config is null) return;
        var target = ItemKey(InputHitTest(e.GetPosition(this)) as DependencyObject, "a:");
        if (target is not null && target != _dragApp)
        {
            var list = _config.PhoneHomeApps;
            list.Remove(_dragApp);
            list.Insert(list.IndexOf(target), _dragApp);
            _config.Save();
            BuildHome();
            e.Handled = true;
        }
        _dragApp = null;
    }

    private static string? ItemKey(DependencyObject? d, string prefix)
    {
        for (var cur = d; cur is not null; cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur))
            if (cur is Grid { Tag: string tag } && tag.StartsWith(prefix, StringComparison.Ordinal)) return tag[prefix.Length..];
        return null;
    }

    // ---------------------------------------------------------------- kliknięcia

    private void App_Click(object sender, RoutedEventArgs e)
    {
        if (_swallowClick) { _swallowClick = false; return; }
        if (_editing) return;
        if (sender is Button { CommandParameter: string key }) AppClicked?.Invoke(key);
    }

    /// <summary>Niepołączony telefon: pasek zamiast wyspy, przygaszone tylko widżety bez świeżych danych. Reszta działa dalej.</summary>
    public void SetOffline(bool offline, bool batteryLive, string title = "iPhone niepołączony", string hint = "Otwórz Tandem na iPhonie")
    {
        OfflineTitle.Text = title;
        Offline.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(Offline, title);
        if (_offline == offline && _batteryLive == batteryLive) return;
        (_offline, _batteryLive) = (offline, batteryLive);
        UpdateTop();
        BuildHome();
    }

    /// <summary>Klik w pasek „niepołączony”.</summary>
    public event Action? OfflineClicked;
    private void Offline_Click(object sender, MouseButtonEventArgs e) => OfflineClicked?.Invoke();

    /// <summary>Góra ekranu: godzina i wyspa / pasek „niepołączony” / przyciski układania / nic (klonowanie ma własny pasek stanu).</summary>
    private void UpdateTop()
    {
        bool mirroring = Mirror.Visibility == Visibility.Visible;
        bool frame = mirroring && MirrorImage.Source is not null;
        bool bar = _offline && !_editing && !mirroring;
        Offline.Visibility = bar ? Visibility.Visible : Visibility.Collapsed;
        Island.Visibility = bar || frame ? Visibility.Collapsed : Visibility.Visible;
        StatusBar.Visibility = bar || _editing ? Visibility.Hidden : Visibility.Visible;
        EditBar.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Zakładka Ekran: telefon pokazuje sklonowany ekran iPhone'a (frame = null → czekanie z podpowiedzią).</summary>
    public void SetMirror(bool on, ImageSource? frame = null, string title = "", string text = "")
    {
        Mirror.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            UpdateTop();
            return;
        }
        if (!ReferenceEquals(MirrorImage.Source, frame)) MirrorImage.Source = frame;
        UpdateTop();
        MirrorWaiting.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        MirrorTitle.Text = title;
        MirrorText.Text = text;
    }

    /// <summary>Liczba nieprzeczytanych SMS-ów na ikonce Wiadomości (0 = bez plakietki).</summary>
    public void SetMessagesBadge(int count)
    {
        MsgBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MsgBadgeText.Text = count > 99 ? "99+" : count.ToString();
    }
}
