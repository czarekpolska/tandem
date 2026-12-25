using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Tandem;

/// <summary>
/// Pytanie „iPhone chce wysłać 3 pliki” w rogu ekranu, gdy powiadomienia Windowsa są wyłączone (zwykle robi to <see cref="ReceiveToast"/>). Nie zabiera fokusu, więc nie przerwie pisania ani gry.
/// </summary>
public partial class ReceivePrompt : Window
{
    private readonly TaskCompletionSource<bool?> _answer = new();

    private ReceivePrompt(string device, ReceiveRequest request)
    {
        InitializeComponent();
        TitleText.Text = $"{device} chce wysłać {FileNames.Count(request.Count)} ({SizeText(request.Size)})";
        var names = request.Names.Take(3).Select(n => FileNames.Sanitize(n)).ToList();
        int more = request.Count - names.Count;
        NamesText.Text = string.Join(", ", names) + (more > 0 ? $" i jeszcze {more}" : "");
        NamesText.Visibility = names.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) =>
        {
            if (Left < -10000) return; // zrzuty wyglądu poza ekranem
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 4;
            Top = area.Bottom - ActualHeight - 4;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            Slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(48, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        };
        Closed += (_, _) => _answer.TrySetResult(null);
    }

    public static async Task<bool?> AskAsync(string device, ReceiveRequest request, CancellationToken cancel, Action<Window>? prepare = null)
    {
        var window = new ReceivePrompt(device, request);
        prepare?.Invoke(window);
        window.Show();
        // Brak odpowiedzi na czas albo iPhone zrezygnował – okienko znika samo.
        using var stop = cancel.Register(() => window.Dispatcher.BeginInvoke(window.Close));
        return await window._answer.Task;
    }

    internal static string SizeText(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1 << 20 => $"{bytes / (double)(1 << 20):0.#} MB",
        _ => $"{Math.Max(1, bytes / 1024)} KB",
    };

    internal bool Answered => _answer.Task.IsCompleted;

    private void Accept_Click(object sender, RoutedEventArgs e) => Answer(true);
    private void Reject_Click(object sender, RoutedEventArgs e) => Answer(false);

    private void Answer(bool value)
    {
        _answer.TrySetResult(value);
        var leave = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        leave.Completed += (_, _) => Close();
        Card.BeginAnimation(OpacityProperty, leave);
    }
}
