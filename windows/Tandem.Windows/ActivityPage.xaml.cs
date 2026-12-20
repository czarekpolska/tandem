using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Strona Aktywność: jedna oś zdarzeń z SMS-ów, połączeń i powiadomień iPhone'a, schowka i przesłanych plików
/// (najnowsze u góry, „Pokaż więcej” dokłada kolejne) oraz pasek ostatnich zdjęć z iPhone'a.
/// </summary>
public partial class ActivityPage : UserControl
{
    private const int FirstPage = 7, MorePage = 10;
    private int _limit = FirstPage;
    private DateTime _photosLoaded = DateTime.MinValue;
    private bool _photosLoading;

    public ActivityPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Activate();
    }

    private static App App => (App)Application.Current;
    private SettingsWindow? Owner => Window.GetWindow(this) as SettingsWindow;

    /// <summary>Strona stała się widoczna.</summary>
    public void Activate()
    {
        Reload();
        _ = LoadPhotosAsync(force: false);
    }

    /// <summary>Telefon połączył się albo rozłączył.</summary>
    public void OnConnectionChanged()
    {
        if (!App.PhoneLink.Connected) return; // zdjęcia zostają, aż telefon wróci
        if (IsVisible) _ = LoadPhotosAsync(force: true);
        else _photosLoaded = DateTime.MinValue;
    }

    // ---------------------------------------------------------------- oś zdarzeń

    public void Reload()
    {
        var all = Collect();
        var shown = all.Take(_limit).ToList();
        Events.ItemsSource = shown;
        MoreButton.Visibility = all.Count > shown.Count ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in shown) item.LoadThumb(Dispatcher);
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        _limit += MorePage;
        Reload();
    }

    private List<Item> Collect()
    {
        var app = App;
        var config = app.Config;
        var items = new List<Item>();

        // SMS-y: najnowsza przychodząca wiadomość z każdej rozmowy.
        if (config.PhoneMessages)
        {
            foreach (var m in app.MessageStore.Messages.Where(m => !m.Outgoing)
                         .GroupBy(m => MessageStore.Key(m.Address)).Select(g => g.MaxBy(m => m.At)!))
            {
                var name = string.IsNullOrWhiteSpace(m.Name) ? m.Address : m.Name;
                var address = m.Address;
                items.Add(new Item
                {
                    At = m.At, Initials = Initials(name), Title = name,
                    Subtitle = m.Unread ? "Nowa wiadomość: " + OneLine(m.Text) : OneLine(m.Text),
                    ActionText = MessageStore.CanReply(m.Address) ? "Odpisz" : "Pokaż",
                    Run = () => Owner?.ShowMessages(name, address),
                });
            }
        }

        // Połączenia i powiadomienia z iPhone'a (od uruchomienia Tandem).
        foreach (var (n, at) in app.RecentNotifications)
        {
            if (n.IncomingCall)
            {
                var number = app.ContactBook.Find(n.Title).FirstOrDefault()?.Number;
                items.Add(new Item
                {
                    At = at, Initials = Initials(n.Title), Title = "Dzwonił(a) " + n.Title, Subtitle = "Połączenie przychodzące",
                    ActionText = number is null ? null : "Oddzwoń",
                    Run = number is null ? null : () => _ = PhoneActions.AskAsync("phone.call", number, n.Title, Owner),
                });
            }
            else
            {
                bool content = config.PhoneNotificationsContent;
                var who = content && n.Title.Length > 0 ? n.Title : n.AppName;
                items.Add(new Item
                {
                    At = at, Icon = AppIcon("today"), Title = who,
                    Subtitle = content ? n.AppName + (n.Message.Length > 0 ? ": " + OneLine(n.Message) : "") : "Nowe powiadomienie",
                });
            }
        }

        // Schowek.
        foreach (var c in app.ClipboardHistory.Snapshot())
        {
            var entry = c;
            items.Add(new Item
            {
                At = c.At, Icon = AppIcon("clip"), ThumbPath = c.ImagePath,
                Title = c.Source == "phone" ? "Skopiowane na iPhonie" : "Skopiowane na komputerze",
                Subtitle = c.IsImage ? "Obraz" : OneLine(c.Text),
                ActionText = "Kopiuj", Run = () => Owner?.CopyClip(entry),
            });
        }

        // Pliki: kilka plików z iPhone'a jeden po drugim (do 3 min) = jeden wpis.
        var transfers = app.TransferHistory.Snapshot().OrderByDescending(t => t.At).ToList();
        for (int i = 0; i < transfers.Count; i++)
        {
            var t = transfers[i];
            var group = new List<TransferEntry> { t };
            while (i + 1 < transfers.Count && transfers[i + 1].Direction == t.Direction
                   && group[^1].At - transfers[i + 1].At < TimeSpan.FromMinutes(3))
                group.Add(transfers[++i]);

            var path = t.Path;
            string title;
            if (group.Count == 1) title = t.Name;
            else
            {
                bool photos = group.All(g => IsImage(g.Name));
                title = $"{group.Count} {(photos ? Plural(group.Count, "zdjęcie", "zdjęcia", "zdjęć") : Plural(group.Count, "plik", "pliki", "plików"))}"
                        + (t.Direction == "in" ? " z iPhone'a" : " na iPhone'a");
            }
            string sub = t.Direction == "in"
                ? (group.Count == 1 ? "Z iPhone'a · " + FormatSize(t.Size) : "Zapisane w folderze Tandem")
                : group.All(g => g.Delivered) ? "Odebrane na iPhonie" : group.Any(g => g.Dismissed) ? "Odrzucone na iPhonie" : "Czeka na iPhonie";
            items.Add(new Item
            {
                At = t.At, Icon = AppIcon("file"), ThumbPath = File.Exists(path) ? path : null, ShellThumb = true,
                Title = title, Subtitle = sub,
                ActionText = File.Exists(path) ? "Pokaż" : null, Run = () => WindowsShell.RevealFile(path),
            });
        }

        return items.OrderByDescending(x => x.At).ToList();
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Item { Run: { } run } }) run();
    }

    // ---------------------------------------------------------------- ostatnie zdjęcia

    private async Task LoadPhotosAsync(bool force)
    {
        var link = App.PhoneLink;
        if (_photosLoading || !link.Connected) return;
        if (!force && DateTime.Now - _photosLoaded < TimeSpan.FromMinutes(1)) return;
        _photosLoading = true;
        try
        {
            var args = new JsonObject { ["offset"] = 0, ["limit"] = 6, ["filter"] = "all", ["sort"] = "newest" };
            var result = await link.RequestAsync("photos.list", args, timeout: TimeSpan.FromSeconds(30));
            var page = result.Deserialize<PhoneAssetPage>(PhoneCameraState.Json) ?? new PhoneAssetPage();
            var assets = page.Items.Take(6).ToList();
            if (assets.Count == 0)
            {
                PhotosSection.Visibility = Visibility.Collapsed;
                return;
            }
            var thumbs = new ImageSource?[assets.Count];
            await link.RequestAsync("photos.thumbs",
                new JsonObject { ["ids"] = new JsonArray(assets.Select(a => (JsonNode)a.Id).ToArray()), ["size"] = 256 },
                timeout: TimeSpan.FromSeconds(20),
                onBinary: (index, jpeg) =>
                {
                    if (index >= 0 && index < thumbs.Length) thumbs[index] = Decode(jpeg);
                });
            Photos.ItemsSource = thumbs.ToList();
            PhotosSection.Visibility = Visibility.Visible;
            _photosLoaded = DateTime.Now;
        }
        catch (PhoneLinkException) { /* zdjęcia to dodatek – brak zgody albo telefon w tle */ }
        finally { _photosLoading = false; }
    }

    private static BitmapSource? Decode(byte[] jpeg)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException) { return null; }
    }

    private void Photo_Click(object sender, RoutedEventArgs e) => Owner?.ShowGallery();
    private void Gallery_Click(object sender, RoutedEventArgs e) => Owner?.ShowGallery();

    // ---------------------------------------------------------------- pomocnicze

    private static readonly Dictionary<string, ImageSource> Icons = [];

    private static ImageSource AppIcon(string key)
    {
        if (!Icons.TryGetValue(key, out var icon))
        {
            var bmp = new BitmapImage(new Uri($"pack://application:,,,/Assets/Phone/icon-{key}.png"));
            bmp.Freeze();
            Icons[key] = icon = bmp;
        }
        return icon;
    }

    private static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        if (!char.IsLetter(parts[0][0])) return "#";
        return (parts[0][..1] + (parts.Length > 1 && char.IsLetter(parts[^1][0]) ? parts[^1][..1] : "")).ToUpperInvariant();
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private static bool IsImage(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".gif" or ".webp";

    private static string Plural(int n, string one, string few, string many) =>
        n == 1 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many;

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    private static string When(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        if (local.Date == DateTime.Today) return local.ToString("HH:mm");
        if (local.Date == DateTime.Today.AddDays(-1)) return "wczoraj";
        return local.ToString(local.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
    }

    /// <summary>Jeden wpis na osi.</summary>
    public sealed class Item : INotifyPropertyChanged
    {
        public DateTimeOffset At { get; init; }
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string? Initials { get; init; }
        public ImageSource? Icon { get; init; }
        public string? ThumbPath { get; init; }
        public bool ShellThumb { get; init; }
        public string? ActionText { get; init; }
        public Action? Run { get; init; }

        private ImageSource? _thumb;
        public ImageSource? Thumb { get => _thumb; private set { _thumb = value; Changed(nameof(Thumb)); Changed(nameof(ThumbVisibility)); } }
        public string Time => When(At);
        public Visibility InitialsVisibility => Initials is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ThumbVisibility => Thumb is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ActionVisibility => ActionText is null || Run is null ? Visibility.Collapsed : Visibility.Visible;

        private bool _thumbRequested;

        public void LoadThumb(System.Windows.Threading.Dispatcher dispatcher)
        {
            if (_thumbRequested || ThumbPath is null) return;
            _thumbRequested = true;
            var path = ThumbPath;
            if (ShellThumb)
            {
                _ = ShellThumbnails.GetAsync(path, 84).ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion && t.Result is { } img) dispatcher.BeginInvoke(() => Thumb = img);
                }, TaskScheduler.Default);
                return;
            }
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 84;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                Thumb = bmp;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or UriFormatException) { }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
    }
}
