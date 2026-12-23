using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
        Deactivated += (_, _) => CloseOnce();
        Closing += (_, _) => _closing = true;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            CloseOnce();
            e.Handled = true;
        };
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
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, NoSize | NoZOrder | NoActivate);
        SetForegroundWindow(hwnd); // bez tego kliknięcie obok nie zamyka menu
        Activate();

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

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
