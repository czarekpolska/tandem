using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tandem;

/// <summary>
/// Telefon po lewej stronie głównego okna: iPhone z ekranem głównym. Ikonki to skróty do zakładek
/// (klucze jak na makiecie: today, msg, people, photo, file, clip, cam, screen, gear).
/// </summary>
public partial class PhoneView : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(10) };

    /// <summary>Kliknięto ikonkę aplikacji (klucz zakładki).</summary>
    public event Action<string>? AppClicked;

    public PhoneView()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) => { UpdateClock(); _clock.Start(); };
        Unloaded += (_, _) => _clock.Stop();
    }

    private void UpdateClock() => Clock.Text = DateTime.Now.ToString("H:mm");

    private void App_Click(object sender, RoutedEventArgs e)
    {
        string key = sender == AppToday ? "today"
                   : sender == AppPhoto ? "photo"
                   : sender == AppFile ? "file"
                   : sender == AppClip ? "clip"
                   : sender == AppScreen ? "screen"
                   : sender == AppGear ? "gear"
                   : sender == AppPeople ? "people"
                   : sender == AppMsg ? "msg"
                   : "cam";
        AppClicked?.Invoke(key);
    }

    /// <summary>Zakładka Ekran: telefon pokazuje sklonowany ekran iPhone'a (frame = null → czekanie z podpowiedzią).</summary>
    public void SetMirror(bool on, ImageSource? frame = null, string title = "", string text = "", string live = "Na żywo")
    {
        Mirror.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        if (!ReferenceEquals(MirrorImage.Source, frame)) MirrorImage.Source = frame;
        MirrorWaiting.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        MirrorLive.Visibility = frame is null ? Visibility.Collapsed : Visibility.Visible;
        MirrorTitle.Text = title;
        MirrorText.Text = text;
        MirrorLiveText.Text = live;
    }

    /// <summary>Niepołączony telefon: przyciemniony ekran z podpowiedzią.</summary>
    public void SetOffline(bool offline, string title = "Czekam na iPhone'a", string text = "Otwórz Tandem na telefonie")
    {
        Offline.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        OfflineTitle.Text = title;
        OfflineText.Text = text;
    }

    /// <summary>Liczba nieprzeczytanych SMS-ów na ikonce Wiadomości (0 = bez plakietki).</summary>
    public void SetMessagesBadge(int count)
    {
        MsgBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MsgBadgeText.Text = count > 99 ? "99+" : count.ToString();
    }
}
