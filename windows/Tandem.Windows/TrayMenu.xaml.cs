using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Tandem;

/// <summary>
/// Menu ikony przy zegarze (prawy klik) w wyglądzie Tandem. Środkowe pozycje wybiera się w Ustawienia → Ogólne
/// (<see cref="Config.TrayItems"/>); telefon na górze, Ustawienia i Zamknij są zawsze.
/// </summary>
public partial class TrayMenu : Window
{
    /// <summary>Pozycje do wyboru, w kolejności w menu.</summary>
    public static readonly (string Key, string Glyph, string Name)[] All =
    [
        ("send", "\uE724", "Wyślij plik na iPhone'a…"),
        ("folder", "\uE8B7", "Otwórz folder z plikami"),
        ("msg", "\uE8BD", "Wiadomości"),
        ("photo", "\uEB9F", "Galeria"),
        ("clip", "\uE77F", "Schowek"),
        ("cam", "\uE722", "Kamera"),
        ("screen", "\uE8EA", "Ekran iPhone'a"),
        ("pair", "\uED14", "Sparuj iPhone'a (kod QR)"),
    ];

    private bool _closing;

    public TrayMenu(Config config, bool connected, Action<string> run)
    {
        InitializeComponent();
        _run = run;
        PhoneName.Text = config.PairedDeviceName ?? "Tandem";
        StatusText.Text = config.PairedDeviceName is null ? "Nie sparowano" : connected ? "Połączono" : "Niepołączono";
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "SuccessBrush" : "ConnOffBrush");
        foreach (var (key, glyph, name) in All.Where(i => config.TrayItems.Contains(i.Key)))
        {
            var row = new Button { Style = (Style)FindResource("MenuRow"), Tag = glyph, Content = name };
            AutomationProperties.SetName(row, name);
            row.Click += (_, _) => Run(key);
            Rows.Children.Add(row);
        }
        if (Rows.Children.Count == 0) RowsLine.Visibility = Visibility.Collapsed;
        Closing += (_, _) =>
        {
            _closing = true;
            _watch.Stop();
        };
        _watch.Tick += (_, _) => Watch();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(hwnd, ExStyle, GetWindowLongPtr(hwnd, ExStyle) | ExNoActivate);
        };
    }

    // Menu nie bierze aktywności: gdyby wzięło, Windows zamknąłby okienko z ukrytymi ikonami, z którego je otwarto.
    // Nie dostaje więc klawiatury ani informacji o kliknięciu obok – sprawdza to samo, dopóki jest otwarte.
    private readonly DispatcherTimer _watch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private IntPtr _foreground;

    private static bool Pressed(int key) => (GetAsyncKeyState(key) & 0x8001) != 0;

    private void Watch()
    {
        bool click = Pressed(VkLeft) | Pressed(VkRight) | Pressed(VkMiddle); // „|”: odczyt kasuje znacznik, każdy musi się wykonać
        if (Pressed(VkEscape))
        {
            CloseOnce();
            return;
        }
        if (CursorOverMenu()) return;
        if (click || GetForegroundWindow() != _foreground) CloseOnce();
    }

    private bool CursorOverMenu()
    {
        if (!GetWindowRect(new WindowInteropHelper(this).Handle, out var r)) return false;
        int shadow = (int)(12 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        var c = Forms.Cursor.Position;
        return c.X >= r.Left + shadow && c.X < r.Right - shadow && c.Y >= r.Top + shadow && c.Y < r.Bottom - shadow;
    }

    private readonly Action<string> _run;

    /// <summary>Pokazuje menu przy kursorze (w całości na ekranie, na którym jest kursor).</summary>
    public void ShowAtCursor()
    {
        var cursor = Forms.Cursor.Position;
        var area = Forms.Screen.FromPoint(cursor).WorkingArea;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        // Najpierw na właściwy ekran (może mieć inne skalowanie), dopiero potem rozmiar w pikselach.
        SetWindowPos(hwnd, IntPtr.Zero, area.Left, area.Top, 0, 0, NoSize | NoZOrder | NoActivate);
        UpdateLayout();
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int width = (int)(ActualWidth * scale), height = (int)(ActualHeight * scale), shadow = (int)(12 * scale);
        int x = Math.Clamp(cursor.X - width + shadow, area.Left - shadow, Math.Max(area.Left - shadow, area.Right - width + shadow));
        int y = cursor.Y - height + shadow;
        if (y < area.Top - shadow) y = cursor.Y - shadow; // pasek zadań u góry
        y = Math.Clamp(y, area.Top - shadow, Math.Max(area.Top - shadow, area.Bottom - height + shadow));
        SetWindowPos(hwnd, TopMost, x, y, 0, 0, NoSize | NoActivate); // nad okienkiem z ukrytymi ikonami
        _foreground = GetForegroundWindow();
        foreach (var key in new[] { VkLeft, VkRight, VkMiddle, VkEscape }) GetAsyncKeyState(key); // kasuje klik, który otworzył menu
        _watch.Start();

        if (!SystemParameters.ClientAreaAnimation) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var move = new TranslateTransform();
        Box.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        Box.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
    }

    private void Run(string key)
    {
        CloseOnce();
        // Po zamknięciu menu – inaczej okno wyboru pliku dostałoby je za właściciela.
        Application.Current.Dispatcher.BeginInvoke(() => _run(key));
    }

    private void CloseOnce()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    private void Open_Click(object sender, RoutedEventArgs e) => Run("open");
    private void Settings_Click(object sender, RoutedEventArgs e) => Run("settings");
    private void Exit_Click(object sender, RoutedEventArgs e) => Run("exit");

    private const uint NoSize = 0x1, NoZOrder = 0x4, NoActivate = 0x10;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private const int VkLeft = 0x01, VkRight = 0x02, VkMiddle = 0x04, VkEscape = 0x1B, ExStyle = -20;
    private const long ExNoActivate = 0x08000000;
    private static readonly IntPtr TopMost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern long SetWindowLongPtr(IntPtr hwnd, int index, long value);
}
