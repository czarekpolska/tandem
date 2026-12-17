using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Tandem.Theme;

namespace Tandem.Setup;

public partial class SetupWindow : Window
{
    private readonly bool _uninstall;
    private readonly SetupArgs _args;
    private bool _busy;
    private string[] _steps = [];

    public SetupWindow(SetupArgs args)
    {
        _args = args;
        _uninstall = !Engine.HasPayload;
        InitializeComponent();
        SourceInitialized += (_, _) => TandemTheme.ApplyFrame(this);

        var v = typeof(Engine).Assembly.GetName().Version;
        VersionText.Text = $"Wersja {v.Major}.{v.Minor}";
        FolderText.Text = Engine.InstallDir;

        if (_uninstall)
        {
            Title = TitleText.Text = "Odinstaluj Tandem";
            WelcomeTitle.Text = "Odinstaluj Tandem";
            WelcomeTitle.Style = (Style)FindResource("Title");
            WelcomeText.Text = "Usunięte zostaną program, kamera Tandem Camera, skróty i autostart. " +
                               "Ustawienia i odebrane pliki zostaną na komputerze.";
            InstallOptionsPanel.Visibility = Visibility.Collapsed;
            StartButtonText.Text = "Odinstaluj";
            StartButton.Style = (Style)FindResource(typeof(Button)); // zwykły – to nie jest „główna” akcja
        }
        else if (Engine.IsInstalled)
        {
            WelcomeText.Text = "Tandem jest już zainstalowany – ta wersja go zaktualizuje. Ustawienia zostaną.";
            StartButtonText.Text = "Aktualizuj";
        }

        if (args.Left is double left && args.Top is double top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        if (args.Elevated)
        {
            DesktopBox.IsChecked = args.Desktop;
            AutoStartBox.IsChecked = args.AutoStart;
            Loaded += (_, _) => RunWork();
        }
    }

    private static bool IsAdmin =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    // ---------------------------------------------------------------- przyciski

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        // Odinstalator musi działać z kopii w %TEMP%, inaczej nie usunie samego siebie.
        bool needsRelaunch = !IsAdmin || (_uninstall && !App.RunningFromTemp);
        if (!needsRelaunch) { RunWork(); return; }

        var exe = Process.GetCurrentProcess().MainModule!.FileName;
        if (_uninstall && !App.RunningFromTemp)
        {
            var copy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"TandemUninstall-{Guid.NewGuid():N}.exe");
            File.Copy(exe, copy);
            exe = copy;
        }

        var args = string.Join(" ",
            "--elevated",
            $"--desktop={(DesktopBox.IsChecked == true ? 1 : 0)}",
            $"--autostart={(AutoStartBox.IsChecked == true ? 1 : 0)}",
            FormattableString.Invariant($"--left={Left:0}"),
            FormattableString.Invariant($"--top={Top:0}"));
        try
        {
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas" });
            Close(); // dalej prowadzi okno z uprawnieniami administratora, w tym samym miejscu
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Użytkownik kliknął „Nie” w oknie UAC – zostajemy na ekranie powitalnym.
        }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => RunWork();

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (!_uninstall && LaunchBox.IsChecked == true)
        {
            try { Engine.LaunchApp(); } catch { }
        }
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) e.Cancel = true; // przerwana instalacja zostawiłaby pół programu
        base.OnClosing(e);
    }

    // ---------------------------------------------------------------- praca

    private async void RunWork()
    {
        _busy = true;
        CloseButton.IsEnabled = false;
        _steps = _uninstall ? Engine.UninstallSteps : Engine.InstallSteps;
        ProgressTitle.Text = _uninstall ? "Odinstalowywanie" : "Instalowanie";
        ProgressText.Text = "To potrwa kilkanaście sekund.";
        ProgressRow.Visibility = Visibility.Visible;
        Bar.Visibility = Visibility.Visible;
        RetryButton.Visibility = ErrorCloseButton.Visibility = Visibility.Collapsed;
        BusyCancelButton.Visibility = Visibility.Visible;
        ShowSteps(0);
        ShowPage(ProgressPage);

        var options = new InstallOptions { DesktopShortcut = DesktopBox.IsChecked == true, AutoStart = AutoStartBox.IsChecked == true };
        int failedStep = 0;
        void Report(int step, double fraction, string activity) => Dispatcher.BeginInvoke(new Action(() =>
        {
            failedStep = step;
            ShowSteps(step);
            ActivityText.Text = activity;
            PercentText.Text = $"{Math.Round(fraction * 100)}%";
            Bar.BeginAnimation(RangeBase_Value, new DoubleAnimation(fraction, TimeSpan.FromMilliseconds(200)));
        }));

        try
        {
            await Task.Run(() =>
            {
                if (_uninstall) Engine.Uninstall(Report);
                else Engine.Install(options, Report);
            });
            await Task.Delay(400); // żeby 100% i ostatni ✓ były widoczne
            _busy = false;
            CloseButton.IsEnabled = true;
            if (_uninstall)
            {
                DoneTitle.Text = "Odinstalowano";
                DoneText.Text = "Tandem został usunięty z komputera. Ustawienia zostały w folderze %APPDATA%\\Tandem.";
                PairSteps.Visibility = LaunchBox.Visibility = Visibility.Collapsed;
            }
            else if (_args.Update)
            {
                // Aktualizacja z Tandem: bez ekranu „Gotowe” – od razu wraca nowa wersja.
                try { Engine.LaunchApp(); } catch { }
                Close();
                return;
            }
            ShowPage(DonePage);
        }
        catch (Exception ex)
        {
            _busy = false;
            CloseButton.IsEnabled = true;
            ShowSteps(failedStep, failed: true);
            ProgressTitle.Text = _uninstall ? "Nie udało się odinstalować" : "Nie udało się zainstalować";
            ProgressText.Text = ex.Message;
            ProgressRow.Visibility = Bar.Visibility = Visibility.Collapsed;
            BusyCancelButton.Visibility = Visibility.Collapsed;
            RetryButton.Visibility = ErrorCloseButton.Visibility = Visibility.Visible;
        }
    }

    private static readonly DependencyProperty RangeBase_Value = System.Windows.Controls.Primitives.RangeBase.ValueProperty;

    /// <summary>Lista kroków: zrobione ✓ (success), bieżący (accent), następne (wyszarzone).</summary>
    private void ShowSteps(int current, bool failed = false)
    {
        StepList.Items.Clear();
        for (int i = 0; i < _steps.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            FrameworkElement marker;
            Brush text;
            if (i < current)
            {
                marker = new TextBlock { Text = "", Style = (Style)FindResource("Icon"), Foreground = (Brush)FindResource("SuccessBrush") };
                text = (Brush)FindResource("InkBrush");
            }
            else if (i == current)
            {
                marker = failed
                    ? new TextBlock { Text = "", Style = (Style)FindResource("Icon"), Foreground = (Brush)FindResource("DangerBrush") }
                    : new Ellipse { Width = 8, Height = 8, Fill = (Brush)FindResource("AccentTextBrush") };
                text = (Brush)FindResource("InkBrush");
            }
            else
            {
                marker = new Ellipse { Width = 8, Height = 8, Stroke = (Brush)FindResource("InkMutedBrush"), StrokeThickness = 1 };
                text = (Brush)FindResource("InkMutedBrush");
            }
            var slot = new Grid { Width = 16, Margin = new Thickness(0, 0, 12, 0) };
            marker.HorizontalAlignment = HorizontalAlignment.Center;
            marker.VerticalAlignment = VerticalAlignment.Center;
            slot.Children.Add(marker);
            row.Children.Add(slot);
            row.Children.Add(new TextBlock { Text = _steps[i], Foreground = text, VerticalAlignment = VerticalAlignment.Center });
            StepList.Items.Add(row);
        }
    }

    /// <summary>Przejście między krokami: 12px w lewo + przenikanie, 300 ms.</summary>
    private void ShowPage(Grid page)
    {
        foreach (var p in Pages.Children.OfType<Grid>()) p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var move = new TranslateTransform(12, 0);
        page.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
    }
}
