#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Tylko wersja deweloperska: zrzuty wyglądu bez pokazywania czegokolwiek na ekranie (okna stoją poza nim i nie biorą fokusu).
/// TANDEM_SHOTS = folder na PNG, TANDEM_SHOT_STEPS = kroki po przecinku: klucz zakładki, "set:SetGeneral", "mirror", "vol:30", "drag", "tray", "apps", "edit", "menu".
/// </summary>
internal static class LookShots
{
    public static async Task RunAsync(App app, string folder)
    {
        Directory.CreateDirectory(folder);
        var window = new SettingsWindow(app.Config)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        window.Show();
        await Task.Delay(1500);
        int n = 0;
        foreach (var step in (Environment.GetEnvironmentVariable("TANDEM_SHOT_STEPS") ?? "today").Split(','))
        {
            Window target = window;
            TrayMenu? menu = null;
            var phone = (PhoneView)window.FindName("Phone");
            if (step == "menu")
            {
                target = menu = new TrayMenu(app.Config, app.PhoneLink.Connected, _ => { }) { ShowActivated = false };
                menu.Show();
            }
            else if (step == "mirror")
            {
                window.ShowTab("screen");
                phone.SetMirror(true, FakeScreen());
            }
            else if (step.StartsWith("vol:", StringComparison.Ordinal)) ((System.Windows.Controls.Slider)window.FindName("ScreenVolumeSlider")).Value = int.Parse(step[4..]);
            else if (step == "drag") await DragVolumeAsync(window, folder);
            else if (step == "tray") await TrayFocusAsync(app, folder);
            else if (step == "apps")
            {
                window.ShowSettingsPage("SetNotes");
                await Task.Delay(300);
                ((System.Windows.Controls.Button)window.FindName("PhoneAppsToggle")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            else if (step == "edit") phone.SetEditing(true);
            else if (step.StartsWith("set:", StringComparison.Ordinal)) window.ShowSettingsPage(step[4..]);
            else window.ShowTab(step);
            await Task.Delay(step == "mirror" ? 400 : 900);
            Save(target, Path.Combine(folder, $"{++n:00}-{step.Replace(':', '-')}.png"));
            menu?.Close();
        }
        app.Shutdown();
    }

    /// <summary>Naciśnięcie paska suwaka ma od razu złapać kropkę (położenie bierze się z prawdziwej myszy, więc sprawdzamy sam chwyt).</summary>
    private static async Task DragVolumeAsync(SettingsWindow window, string folder)
    {
        window.ShowTab("screen");
        await Task.Delay(300);
        var slider = (System.Windows.Controls.Slider)window.FindName("ScreenVolumeSlider");
        var thumb = ((System.Windows.Controls.Primitives.Track)slider.Template.FindName("PART_Track", slider)).Thumb;
        bool started = false;
        thumb.DragStarted += (_, _) => started = true;
        slider.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        File.WriteAllText(Path.Combine(folder, "drag.txt"), $"chwyt kropki: {started}; trzyma: {thumb.IsDragging}; mysz przechwycona: {thumb.IsMouseCaptured}");
        thumb.CancelDrag();
    }

    /// <summary>Menu przy zegarze nie może zabrać aktywności (inaczej znika okienko z ukrytymi ikonami).</summary>
    private static async Task TrayFocusAsync(App app, string folder)
    {
        var before = GetForegroundWindow();
        var menu = new TrayMenu(app.Config, true, _ => { });
        bool closed = false;
        menu.Closed += (_, _) => closed = true;
        menu.ShowAtCursor();
        await Task.Delay(700);
        File.WriteAllText(Path.Combine(folder, "tray.txt"), $"aktywne okno bez zmian: {before == GetForegroundWindow()}; menu aktywne: {menu.IsActive}; samo się zamknęło: {closed}");
        if (!closed) menu.Close();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>Obraz jak z klonowania ekranu: własny pasek stanu i dok przy samych brzegach.</summary>
    private static ImageSource FakeScreen()
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.SteelBlue, null, new Rect(0, 0, 1180, 2556));
            void Text(string s, double x, double y) => dc.DrawText(new FormattedText(s, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 60, Brushes.White, 1), new Point(x, y));
            Text("12:45", 150, 60);
            Text("100%", 900, 60);
            dc.DrawRoundedRectangle(Brushes.LightSteelBlue, null, new Rect(40, 2240, 1100, 270), 90, 90);
        }
        var bmp = new RenderTargetBitmap(1180, 2556, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    private static void Save(Window window, string path)
    {
        window.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)(window.ActualWidth * 1.5), (int)(window.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        bmp.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        png.Save(f);
    }
}
#endif
