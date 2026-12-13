using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Galeria iPhone'a: siatka miniatur wczytywana porcjami przez <see cref="PhoneLink"/>.
/// Klik = zaznacz, podwójny klik = pobierz i otwórz. Oryginały telefon wysyła zwykłym /api/files,
/// więc trafiają do folderu odbioru i do historii plików.
/// </summary>
public partial class GalleryPage : UserControl
{
    private const int PageSize = 120;
    private const int ThumbPixels = 224; // 112 px × 2 (ekrany HiDPI)

    private readonly ObservableCollection<AssetTile> _tiles = [];
    private readonly HashSet<string> _known = [];
    private string _filter = "all";
    private int _total = -1;
    private bool _loading;
    private bool _downloading;
    private int _generation; // zmiana filtra/odświeżenie unieważnia wczytywanie w toku
    private string? _lastFolder;
    private string? _lastError;

    public GalleryPage()
    {
        InitializeComponent();
        AssetsList.ItemsSource = _tiles;
        UpdateChrome();
    }

    private static PhoneLink? Link => (Application.Current as App)?.PhoneLink;

    /// <summary>Strona pokazana w oknie: wczytaj, jeśli jeszcze pusto.</summary>
    public void Activate()
    {
        if (_total < 0 && !_loading) _ = LoadMoreAsync();
        else UpdateChrome();
    }

    /// <summary>Telefon podłączył się albo rozłączył.</summary>
    public void OnConnectionChanged()
    {
        if (Link?.Connected == true && IsVisible && (_total < 0 || _lastError is not null)) Reload();
        else UpdateChrome();
    }

    private void Reload()
    {
        _generation++;
        _tiles.Clear();
        _known.Clear();
        _total = -1;
        _loading = false;
        _lastError = null;
        GridScroll.ScrollToTop();
        _ = LoadMoreAsync();
    }

    private async Task LoadMoreAsync()
    {
        var link = Link;
        if (_loading || link is null) return;
        if (!link.Connected)
        {
            UpdateChrome();
            return;
        }
        if (_total >= 0 && _tiles.Count >= _total) return;

        _loading = true;
        int generation = _generation;
        UpdateChrome();
        try
        {
            var args = new JsonObject { ["offset"] = _tiles.Count, ["limit"] = PageSize, ["filter"] = _filter };
            var result = await link.RequestAsync("photos.list", args);
            if (generation != _generation) return;
            var page = result.Deserialize<PhoneAssetPage>(PhoneCameraState.Json) ?? new PhoneAssetPage();
            _total = page.Total;
            _lastError = null;

            var added = new List<AssetTile>();
            foreach (var asset in page.Items)
            {
                if (!_known.Add(asset.Id)) continue;
                var tile = new AssetTile(asset);
                _tiles.Add(tile);
                added.Add(tile);
            }
            if (added.Count > 0) _ = LoadThumbsAsync(added, generation);
        }
        catch (PhoneLinkException ex)
        {
            if (generation == _generation) _lastError = ex.Code;
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
                UpdateChrome();
                // Mało zdjęć na ekranie (duże okno) – od razu kolejna porcja.
                Dispatcher.BeginInvoke(MaybeLoadMore, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }

    private async Task LoadThumbsAsync(List<AssetTile> tiles, int generation)
    {
        var link = Link;
        if (link is null) return;
        // Po 40 – pierwsze miniatury pojawiają się szybko, a telefon nie dławi się jednym wielkim zleceniem.
        for (int start = 0; start < tiles.Count; start += 40)
        {
            if (generation != _generation) return;
            var chunk = tiles.Skip(start).Take(40).ToList();
            var ids = new JsonArray(chunk.Select(t => (JsonNode)t.Asset.Id).ToArray());
            try
            {
                await link.RequestAsync("photos.thumbs", new JsonObject { ["ids"] = ids, ["size"] = ThumbPixels },
                    timeout: TimeSpan.FromSeconds(60),
                    onBinary: (index, jpeg) =>
                    {
                        if (index < 0 || index >= chunk.Count) return;
                        var image = Decode(jpeg);
                        if (image is null) return;
                        var tile = chunk[index];
                        Dispatcher.BeginInvoke(() => tile.Thumb = image);
                    });
            }
            catch (PhoneLinkException)
            {
                return; // bez miniatur – zostają ikonki
            }
        }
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
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    private void MaybeLoadMore()
    {
        if (GridScroll.ScrollableHeight - GridScroll.VerticalOffset < 600) _ = LoadMoreAsync();
    }

    private void GridScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => MaybeLoadMore();

    // ---------------------------------------------------------------- wygląd

    private void UpdateChrome()
    {
        var link = Link;
        bool connected = link?.Connected == true;
        int selected = _tiles.Count(t => t.IsSelected);

        if (_total > 0)
            CountText.Text = _filter switch
            {
                "videos" => Count(_total, "film", "filmy", "filmów"),
                "favorites" => Count(_total, "ulubiony", "ulubione", "ulubionych"),
                _ => Count(_total, "element", "elementy", "elementów"),
            } + (connected ? "" : " · iPhone rozłączony");
        else
            CountText.Text = connected ? "Zdjęcia i filmy z iPhone'a" : "iPhone niepołączony";

        LoadingText.Visibility = _loading && _tiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Pusto: brak połączenia / brak zgody / brak zdjęć / wczytywanie.
        string? title = null, text = null, icon = "";
        bool button = true;
        if (_tiles.Count == 0)
        {
            if (!connected)
            {
                (title, text, icon) = ("Otwórz Tandem na iPhonie",
                    "Galeria działa, gdy aplikacja Tandem jest otwarta na telefonie w tej samej sieci Wi-Fi.", "");
                button = false;
            }
            else if (_loading)
            {
                (title, text) = ("Wczytuję galerię…", "Pierwsze wczytanie może chwilę potrwać.");
                button = false;
            }
            else if (_lastError == "photos-denied")
                (title, text, icon) = ("Brak dostępu do zdjęć",
                    "Na iPhonie: Ustawienia → Tandem → Zdjęcia → „Pełny dostęp”. Potem kliknij „Spróbuj ponownie”.", "");
            else if (_lastError is not null)
                (title, text) = ("Nie udało się wczytać galerii", "iPhone nie odpowiedział. Upewnij się, że Tandem jest otwarty na telefonie.");
            else if (_total == 0)
                (title, text) = (_filter == "all" ? "Galeria jest pusta" : "Nic tu nie ma", "Na iPhonie nie ma zdjęć w tym widoku.");
        }
        EmptyState.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
        if (title is not null)
        {
            EmptyTitle.Text = title;
            EmptyText.Text = text;
            EmptyIcon.Text = icon;
            EmptyButton.Visibility = button ? Visibility.Visible : Visibility.Collapsed;
        }

        // Pasek zaznaczenia
        if (_downloading) return;
        bool showBar = selected > 0 || _lastFolder is not null;
        SelectionBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSelectionButton.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = selected == 0 && _lastFolder is not null ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.IsEnabled = connected;
        if (selected > 0) SelectionText.Text = "Zaznaczono: " + selected;
    }

    private static string Count(int n, string one, string few, string many)
    {
        int last = n % 10, lastTwo = n % 100;
        var word = n == 1 ? one : last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? few : many;
        return $"{n:N0} {word}".Replace(' ', ' ');
    }

    // ---------------------------------------------------------------- interakcje

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not RadioButton { Tag: string tag } || tag == _filter) return;
        _filter = tag;
        Reload();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AssetTile tile }) return;
        if (e.ClickCount == 2)
        {
            _ = DownloadAsync([tile], openSingle: true);
        }
        else
        {
            tile.IsSelected = !tile.IsSelected;
            _lastFolder = null;
            UpdateChrome();
        }
        e.Handled = true;
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _tiles) t.IsSelected = false;
        UpdateChrome();
    }

    private void Download_Click(object sender, RoutedEventArgs e) =>
        _ = DownloadAsync(_tiles.Where(t => t.IsSelected).ToList(), openSingle: false);

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastFolder is not null) WindowsShell.OpenFolder(_lastFolder);
    }

    private async Task DownloadAsync(List<AssetTile> tiles, bool openSingle)
    {
        var link = Link;
        if (_downloading || link is null || tiles.Count == 0) return;
        _downloading = true;
        SelectionBar.Visibility = Visibility.Visible;
        DownloadButton.Visibility = Visibility.Collapsed;
        ClearSelectionButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        SelectionText.Text = tiles.Count == 1 ? "Pobieram z iPhone'a…" : $"Pobieram 0 z {tiles.Count}…";

        string folder = App.Current.Config.EffectiveReceiveFolder;
        try
        {
            var ids = new JsonArray(tiles.Select(t => (JsonNode)t.Asset.Id).ToArray());
            var result = await link.RequestAsync("photos.export", new JsonObject { ["ids"] = ids },
                timeout: TimeSpan.FromMinutes(30),
                onProgress: (done, total) => Dispatcher.BeginInvoke(() =>
                {
                    DownloadProgress.Value = total > 0 ? (double)done / total : 0;
                    if (tiles.Count > 1) SelectionText.Text = $"Pobieram {done} z {total}…";
                }));

            var files = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("files", out var f)
                ? f.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
                : [];
            foreach (var t in tiles) t.IsSelected = false;
            _lastFolder = folder;
            SelectionText.Text = files.Count == 1
                ? $"Zapisano {files[0]} w {Path.GetFileName(folder.TrimEnd('\\'))}"
                : $"Zapisano {FileNames.Count(files.Count)} w {Path.GetFileName(folder.TrimEnd('\\'))}";

            if (openSingle && files.Count == 1)
            {
                var path = Path.Combine(folder, files[0]);
                if (File.Exists(path)) WindowsShell.OpenFile(path);
            }
        }
        catch (PhoneLinkException ex)
        {
            _lastFolder = null;
            SelectionText.Text = ex.Message;
        }
        finally
        {
            _downloading = false;
            DownloadProgress.Visibility = Visibility.Collapsed;
            bool keepMessage = SelectionText.Text is { } msg && !msg.StartsWith("Zaznaczono");
            UpdateChrome();
            if (keepMessage && _tiles.All(t => !t.IsSelected)) SelectionBar.Visibility = Visibility.Visible;
        }
    }

    // ---------------------------------------------------------------- kafelek

    public sealed class AssetTile(PhoneAsset asset) : INotifyPropertyChanged
    {
        public PhoneAsset Asset { get; } = asset;

        private ImageSource? _thumb;
        public ImageSource? Thumb
        {
            get => _thumb;
            set { _thumb = value; Raise(); }
        }

        private bool _selected;
        public bool IsSelected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Raise();
                Raise(nameof(SelectedVisibility));
            }
        }

        public Visibility SelectedVisibility => _selected ? Visibility.Visible : Visibility.Collapsed;
        public bool IsVideo => Asset.Kind == "video";
        public string PlaceholderGlyph => IsVideo ? "" : "";
        public Visibility BadgeVisibility => IsVideo || Asset.Favorite ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FavoriteVisibility => Asset.Favorite ? Visibility.Visible : Visibility.Collapsed;

        public string DurationText
        {
            get
            {
                if (!IsVideo) return "";
                var t = TimeSpan.FromSeconds(Math.Round(Asset.Duration));
                return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
            }
        }

        public string Tooltip
        {
            get
            {
                var parts = new List<string>();
                if (Asset.Date is { } d) parts.Add(d.ToLocalTime().ToString("d MMMM yyyy, HH:mm"));
                if (Asset.Width > 0) parts.Add($"{Asset.Width}×{Asset.Height}");
                if (IsVideo) parts.Add("film " + DurationText);
                parts.Add("Podwójny klik – pobierz i otwórz");
                return string.Join("\n", parts);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
