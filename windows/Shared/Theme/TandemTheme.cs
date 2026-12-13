using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Tandem.Theme;

/// <summary>
/// Wspólny motyw Tandem (instalator + aplikacja). Ładuje Colors.Dark/Light.xaml i Controls.xaml
/// z zasobów bieżącej aplikacji (pliki są dołączone linkiem do obu projektów jako Theme\*.xaml)
/// i idzie za ustawieniem Windowsa „tryb aplikacji: jasny/ciemny”.
/// </summary>
public static class TandemTheme
{
    private static ResourceDictionary? _colors;

    public static bool IsDark { get; private set; } = true;

    public static void Apply(Application app)
    {
        IsDark = SystemPrefersDark();
        _colors = Load(IsDark ? "Colors.Dark.xaml" : "Colors.Light.xaml");
        app.Resources.MergedDictionaries.Add(_colors);
        app.Resources.MergedDictionaries.Add(Load("Controls.xaml"));

        // Zmiana motywu w Ustawieniach Windowsa – przełączamy kolory na żywo.
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool dark = SystemPrefersDark();
                if (dark == IsDark || _colors is null) return;
                IsDark = dark;
                int i = app.Resources.MergedDictionaries.IndexOf(_colors);
                _colors = Load(dark ? "Colors.Dark.xaml" : "Colors.Light.xaml");
                app.Resources.MergedDictionaries[i] = _colors;
                foreach (Window w in app.Windows) ApplyFrame(w);
            }));
        };
    }

    private static ResourceDictionary Load(string file) =>
        new() { Source = new Uri("/Theme/" + file, UriKind.Relative) };

    private static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return true; }
    }

    /// <summary>Okno Windows 11: zaokrąglone rogi i ramka w kolorze motywu. Wołać w SourceInitialized.</summary>
    public static void ApplyFrame(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
