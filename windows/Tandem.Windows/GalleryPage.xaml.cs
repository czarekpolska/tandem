using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Tandem;

/// <summary>
/// Galeria iPhone'a: cała galeria od razu do przewijania (spis z telefonu, wirtualna siatka z miesiącami,
/// miniatury dociągane przy przewijaniu), albumy, filtr (Live, filmy…), sortowanie.
/// Klik = duży podgląd (strzałki, filmy i Live, Pobierz). Zaznaczanie: kółko w rogu, Ctrl, Shift, ramka myszką.
/// Przeciągnięcie zaczęte na zaznaczonym zdjęciu = pliki na pulpit; na niezaznaczonym / w pustym miejscu = ramka.
/// Live Photo PC zamienia wg ustawienia (domyślnie w Motion Photo, jak Flick). Pliki upuszczone na okno
/// (albo „Dodaj do Zdjęć…”) trafiają do aplikacji Zdjęcia na iPhonie – Motion Photo jako Live Photo.
/// </summary>
public partial class GalleryPage : UserControl
{
    private const int IndexChunk = 5000;
    private const int LegacyPageSize = 500;
    private const int ThumbPixels = 256; // kafelek ~120 px × 2 (ekrany HiDPI)
    private const int CoverPixels = 328;
    private const int PreviewPixels = 2048;
    /// <summary>Tyle miniatur trzymamy w pamięci – dalsze od ekranu są zwalniane (cała galeria to dziesiątki tysięcy).</summary>
    private const int MaxThumbs = 900;
    private const double TargetTile = 118;
    private const double Gap = 6;
    private const double HeaderHeight = 44;
    /// <summary>Zaznaczone zdjęcia pobierają się w tle do pamięci podręcznej (szybkie przeciąganie) – do tylu sztuk.</summary>
    private const int PrefetchLimit = 12;

    /// <summary>Cała galeria (spis) w kolejności wyświetlania.</summary>
    private readonly List<AssetTile> _all = [];
    private readonly HashSet<string> _known = [];
    private List<object> _rows = [];
    private List<double> _rowTops = [];
    private double _contentHeight;
    private int _cols;
    private double _tileSize;

    private readonly ScrollViewer Scroll;
    private string _filter = "all";
    private string _sort = "newest";
    private string _mode = "photos";
    private PhoneAlbum? _album;
    private List<AlbumTile> _albums = [];
    private bool _albumsLoaded;
    private int _total = -1;
    private bool _loading;
    private bool _busy;
    private int _generation; // zmiana filtra/odświeżenie unieważnia wczytywanie w toku
    private string? _lastFolder;
    private string? _lastError;

    // Miniatury
    private readonly DispatcherTimer _thumbTimer;
    private int _thumbInFlight;
    private const int MaxThumbRequests = 3;
    private const int ThumbBatch = 24;
    private readonly Queue<AssetTile> _thumbOrder = new();

    // Mysz: klik, zaznaczanie, ramka, przeciąganie
    private bool _pressActive;
    private Point _pressPoint;
    private Point _pressContent;
    private AssetTile? _pressed;
    private bool _pressOnCircle;
    private bool _dragHandled;
    private bool _dragging;
    private AssetTile? _anchor;
    private bool _banding;
    private HashSet<AssetTile> _bandBase = [];
    private HashSet<AssetTile> _bandSet = [];
    private readonly DispatcherTimer _autoScroll;

    // Podgląd
    private AssetTile? _viewing;
    private readonly Dictionary<string, BitmapSource> _previews = [];
    private readonly LinkedList<string> _previewOrder = new();
    private readonly HashSet<string> _previewLoading = [];
    private readonly Dictionary<string, string> _playable = [];
    private bool _previewUnsupported;
    private Point _viewerPress;
    private bool _viewerPressed;

    /// <summary>Id zasobu → gotowe pliki w pamięci podręcznej (do przeciągania).</summary>
    private readonly Dictionary<string, List<string>> _cache = [];
    private readonly SemaphoreSlim _exportLock = new(1, 1);

    public GalleryPage()
    {
        InitializeComponent();
        AssetsList.ApplyTemplate();
        Scroll = (ScrollViewer)AssetsList.Template.FindName("Scroll", AssetsList);
        Scroll.ScrollChanged += Scroll_ScrollChanged;
        Scroll.PreviewMouseLeftButtonDown += Scroll_MouseDown;
        Scroll.PreviewMouseMove += Scroll_MouseMove;
        Scroll.PreviewMouseLeftButtonUp += Scroll_MouseUp;
        Scroll.LostMouseCapture += (_, _) => { if (_banding) EndBand(); };

        _thumbTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(90) };
        _thumbTimer.Tick += (_, _) =>
        {
            _thumbTimer.Stop();
            PumpThumbs();
        };
        _autoScroll = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScroll.Tick += (_, _) => AutoScrollTick();

        PreviewKeyDown += Page_PreviewKeyDown;
        UpdateChrome();
        CleanCache();
    }

    private static PhoneLink? Link => (Application.Current as App)?.PhoneLink;
    private SettingsWindow? Owner => Window.GetWindow(this) as SettingsWindow;

    /// <summary>Strona pokazana w oknie: wczytaj, jeśli jeszcze pusto.</summary>
    public void Activate()
    {
        if (_mode == "albums" && _album is null)
        {
            if (!_albumsLoaded && !_loading) _ = LoadAlbumsAsync();
            else UpdateChrome();
        }
        else if (_total < 0 && !_loading) _ = LoadIndexAsync();
        else UpdateChrome();
    }

    /// <summary>Telefon podłączył się albo rozłączył.</summary>
    public void OnConnectionChanged()
    {
        bool connected = Link?.Connected == true;
        if (connected && IsVisible && _lastError is not null) Reload();
        else if (connected && IsVisible && (_mode == "albums" && _album is null ? !_albumsLoaded : _total < 0)) Reload();
        else
        {
            UpdateChrome();
            if (connected) ScheduleThumbs();
        }
    }

    private void Reload()
    {
        _generation++;
        _loading = false;
        _lastError = null;
        if (_mode == "albums" && _album is null)
        {
            _albumsLoaded = false;
            _ = LoadAlbumsAsync();
            return;
        }
        ResetPhotos();
        _ = LoadIndexAsync();
    }

    // ---------------------------------------------------------------- spis galerii

    /// <summary>
    /// Spis całej galerii porcjami po 5000 (photos.index – samo id, data i flagi). Po pierwszej porcji siatka
    /// już się przewija. Starsza aplikacja na iPhonie nie zna photos.index – wtedy photos.list po 500.
    /// </summary>
    private async Task LoadIndexAsync()
    {
        var link = Link;
        if (_loading || link is null) return;
        if (!link.Connected)
        {
            UpdateChrome();
            return;
        }

        _loading = true;
        int generation = _generation;
        UpdateChrome();
        try
        {
            int offset = 0;
            bool legacy = false;
            while (true)
            {
                var args = new JsonObject
                {
                    ["offset"] = offset, ["limit"] = legacy ? LegacyPageSize : IndexChunk, ["filter"] = _filter, ["sort"] = _sort,
                };
                if (_album is not null) args["album"] = _album.Id;

                int total;
                List<PhoneAsset> chunk;
                if (!legacy)
                {
                    try
                    {
                        var result = await link.RequestAsync("photos.index", args, timeout: TimeSpan.FromSeconds(90));
                        (total, chunk) = ParseIndex(result);
                    }
                    catch (PhoneLinkException ex) when (ex.Code == "unknown")
                    {
                        legacy = true;
                        continue;
                    }
                }
                else
                {
                    var result = await link.RequestAsync("photos.list", args, timeout: TimeSpan.FromSeconds(60));
                    var page = result.Deserialize<PhoneAssetPage>(PhoneCameraState.Json) ?? new PhoneAssetPage();
                    (total, chunk) = (page.Total, page.Items);
                }
                if (generation != _generation) return;

                _total = total;
                foreach (var asset in chunk)
                {
                    if (!_known.Add(asset.Id)) continue;
                    _all.Add(new AssetTile(asset) { Index = _all.Count });
                }
                RebuildRows(keepPosition: offset > 0);
                offset += chunk.Count;
                _lastError = null;
                UpdateChrome();
                if (chunk.Count == 0 || offset >= total) break;
            }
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
                ScheduleThumbs();
            }
        }
    }

    private static (int Total, List<PhoneAsset> Items) ParseIndex(JsonElement result)
    {
        int total = result.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
        var list = new List<PhoneAsset>();
        if (!result.TryGetProperty("ids", out var ids)) return (total, list);
        long[] times = result.TryGetProperty("t", out var tt) && tt.ValueKind == JsonValueKind.Array
            ? tt.EnumerateArray().Select(x => x.GetInt64()).ToArray() : [];
        int[] flags = result.TryGetProperty("f", out var ff) && ff.ValueKind == JsonValueKind.Array
            ? ff.EnumerateArray().Select(x => x.GetInt32()).ToArray() : [];
        double[] durations = result.TryGetProperty("d", out var dd) && dd.ValueKind == JsonValueKind.Array
            ? dd.EnumerateArray().Select(x => x.GetDouble()).ToArray() : [];
        int i = 0;
        foreach (var id in ids.EnumerateArray())
        {
            long time = i < times.Length ? times[i] : 0;
            int f = i < flags.Length ? flags[i] : 0;
            list.Add(new PhoneAsset
            {
                Id = id.GetString() ?? "",
                Kind = (f & 1) != 0 ? "video" : "photo",
                Date = time > 0 ? DateTimeOffset.FromUnixTimeSeconds(time) : null,
                Duration = i < durations.Length ? durations[i] : 0,
                Live = (f & 2) != 0,
                Favorite = (f & 4) != 0,
            });
            i++;
        }
        return (total, list);
    }

    // ---------------------------------------------------------------- wiersze (wirtualna siatka)

    private (int Cols, double Size) Layout(double width)
    {
        width -= 4;
        int cols = Math.Max(2, (int)Math.Round((width + Gap) / (TargetTile + Gap)));
        return (cols, Math.Floor((width + Gap) / cols - Gap));
    }

    /// <summary>
    /// Układa całą galerię w wiersze: nagłówek miesiąca + rzędy kafelków. Kafelki wypełniają szerokość okna.
    /// Wiersze mają stałe wysokości, więc pozycję każdego zdjęcia liczymy sami (ramka, przewijanie do zdjęcia).
    /// </summary>
    private void RebuildRows(bool keepPosition)
    {
        double width = Scroll.ViewportWidth > 0 ? Scroll.ViewportWidth : Scroll.ActualWidth;
        if (width <= 0) width = 800;
        var (cols, size) = Layout(width);

        var anchor = keepPosition ? FirstVisibleTile() : null;
        double anchorShift = 0;
        if (anchor is not null && RowOf(anchor) is var r && r >= 0) anchorShift = Scroll.VerticalOffset - _rowTops[r];

        _cols = cols;
        _tileSize = size;
        var rows = new List<object>();
        var tops = new List<double>();
        double y = 0;
        string? month = null;
        GalleryTileRow? row = null;
        foreach (var tile in _all)
        {
            if (tile.Month != month)
            {
                month = tile.Month;
                rows.Add(new GalleryHeaderRow(month, HeaderHeight));
                tops.Add(y);
                y += HeaderHeight;
                row = null;
            }
            if (row is null || row.Tiles.Count >= cols)
            {
                row = new GalleryTileRow(size, Gap);
                rows.Add(row);
                tops.Add(y);
                y += row.Height;
            }
            tile.Row = rows.Count - 1;
            row.Tiles.Add(tile);
        }
        _rows = rows;
        _rowTops = tops;
        _contentHeight = y;
        AssetsList.ItemsSource = rows;

        if (anchor is not null)
        {
            double target = _rowTops[anchor.Row] + anchorShift;
            Dispatcher.BeginInvoke(() => Scroll.ScrollToVerticalOffset(target), DispatcherPriority.Loaded);
        }
        ScheduleThumbs();
    }

    private int RowOf(AssetTile tile) => tile.Row >= 0 && tile.Row < _rows.Count ? tile.Row : -1;

    /// <summary>Indeks wiersza na wysokości y (w treści).</summary>
    private int RowAt(double y)
    {
        if (_rowTops.Count == 0) return -1;
        int i = _rowTops.BinarySearch(y);
        if (i < 0) i = ~i - 1;
        return Math.Clamp(i, 0, _rowTops.Count - 1);
    }

    private AssetTile? FirstVisibleTile()
    {
        for (int r = RowAt(Scroll.VerticalOffset); r >= 0 && r < _rows.Count; r++)
            if (_rows[r] is GalleryTileRow row && row.Tiles.Count > 0) return row.Tiles[0];
        return null;
    }

    private IEnumerable<AssetTile> TilesInRows(int first, int last)
    {
        for (int r = Math.Max(0, first); r <= last && r < _rows.Count; r++)
            if (_rows[r] is GalleryTileRow row)
                foreach (var t in row.Tiles) yield return t;
    }

    private (int First, int Last) VisibleRows(int extra)
    {
        if (_rows.Count == 0) return (0, -1);
        int first = RowAt(Scroll.VerticalOffset);
        int last = RowAt(Scroll.VerticalOffset + Math.Max(Scroll.ViewportHeight, 400));
        return (Math.Max(0, first - extra), Math.Min(_rows.Count - 1, last + extra));
    }

    private void Scroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange != 0 && _all.Count > 0)
        {
            var (cols, size) = Layout(Scroll.ViewportWidth);
            if (cols != _cols || Math.Abs(size - _tileSize) >= 1) RebuildRows(keepPosition: true);
        }
        ScheduleThumbs();
    }

    // ---------------------------------------------------------------- miniatury

    private void ScheduleThumbs()
    {
        if (_all.Count == 0) return;
        _thumbTimer.Stop();
        _thumbTimer.Start();
    }

    /// <summary>
    /// Dociąga miniatury: zawsze najpierw to, co widać teraz (potem trochę wokół), małymi paczkami, do 3 naraz.
    /// Wolna paczka (np. zdjęcia z iCloud, na które iPhone czeka) nie blokuje miejsca, w którym się zatrzymałeś.
    /// </summary>
    private void PumpThumbs()
    {
        var link = Link;
        if (link?.Connected != true) return;
        int generation = _generation;
        while (_thumbInFlight < MaxThumbRequests)
        {
            var want = WantedThumbs();
            if (want.Count == 0) return;
            foreach (var t in want) t.Requested = true;
            _thumbInFlight++;
            _ = RequestThumbsAsync(link, want, generation);
        }
    }

    /// <summary>Widoczne bez miniatur; gdy wszystkie są, to 4 wiersze wokół.</summary>
    private List<AssetTile> WantedThumbs()
    {
        var (first, last) = VisibleRows(0);
        var want = TilesInRows(first, last).Where(t => t.Thumb is null && !t.Requested).Take(ThumbBatch).ToList();
        if (want.Count > 0) return want;
        (first, last) = VisibleRows(4);
        return TilesInRows(first, last).Where(t => t.Thumb is null && !t.Requested).Take(ThumbBatch).ToList();
    }

    private async Task RequestThumbsAsync(PhoneLink link, List<AssetTile> want, int generation)
    {
        var ids = new JsonArray(want.Select(t => (JsonNode)t.Asset.Id).ToArray());
        try
        {
            await link.RequestAsync("photos.thumbs", new JsonObject { ["ids"] = ids, ["size"] = ThumbPixels },
                timeout: TimeSpan.FromSeconds(20),
                onBinary: (index, jpeg) =>
                {
                    if (index < 0 || index >= want.Count || Decode(jpeg) is not { } image) return;
                    var tile = want[index];
                    Dispatcher.BeginInvoke(() => SetThumb(tile, image));
                });
        }
        catch (PhoneLinkException) { /* bez odpowiedzi – te kafelki spróbujemy jeszcze raz poniżej */ }
        finally
        {
            _thumbInFlight--;
            if (generation == _generation)
            {
                // Miniatury, które nie przyszły (np. iCloud nie zdążył), wolno zamówić ponownie, gdy znów będą widoczne.
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background); // najpierw wstawione miniatury
                foreach (var t in want)
                    if (t.Thumb is null && ++t.ThumbFailures < 3) t.Requested = false; // po 3 próbach zostaje ikonka
                EvictThumbs();
                PumpThumbs();
            }
        }
    }

    private void SetThumb(AssetTile tile, ImageSource image)
    {
        tile.Thumb = image;
        _thumbOrder.Enqueue(tile);
    }

    /// <summary>Za dużo miniatur w pamięci – zwalniamy te najdalej od ekranu (wrócą przy przewinięciu).</summary>
    private void EvictThumbs()
    {
        if (_thumbOrder.Count <= MaxThumbs) return;
        var (first, last) = VisibleRows(12);
        int guard = _thumbOrder.Count;
        while (_thumbOrder.Count > MaxThumbs * 3 / 4 && guard-- > 0)
        {
            var t = _thumbOrder.Dequeue();
            if (t.Row >= first && t.Row <= last && t.Thumb is not null)
            {
                _thumbOrder.Enqueue(t);
                continue;
            }
            t.Thumb = null;
            t.Requested = false;
        }
    }

    private async Task LoadAlbumsAsync()
    {
        var link = Link;
        if (_loading || link is null) return;
        if (!link.Connected)
        {
            UpdateChrome();
            return;
        }
        _loading = true;
        int generation = _generation;
        UpdateChrome();
        try
        {
            var result = await link.RequestAsync("photos.albums", timeout: TimeSpan.FromSeconds(60));
            if (generation != _generation) return;
            var list = result.Deserialize<PhoneAlbumList>(PhoneCameraState.Json) ?? new PhoneAlbumList();
            _albums = list.Items.Select(a => new AlbumTile(a)).ToList();
            AlbumsList.ItemsSource = _albums;
            _albumsLoaded = true;
            _lastError = null;
            var covers = _albums.Where(a => a.Album.CoverId is not null)
                .Select(a => (a.Album.CoverId!, (Action<ImageSource>)(img => a.Cover = img))).ToList();
            _ = LoadCoversAsync(covers, CoverPixels, generation);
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
            }
        }
    }

    private async Task LoadCoversAsync(List<(string Id, Action<ImageSource> Set)> targets, int size, int generation)
    {
        var link = Link;
        if (link is null) return;
        for (int start = 0; start < targets.Count; start += 40)
        {
            if (generation != _generation) return;
            var chunk = targets.Skip(start).Take(40).ToList();
            var ids = new JsonArray(chunk.Select(t => (JsonNode)t.Id).ToArray());
            try
            {
                await link.RequestAsync("photos.thumbs", new JsonObject { ["ids"] = ids, ["size"] = size },
                    timeout: TimeSpan.FromSeconds(60),
                    onBinary: (index, jpeg) =>
                    {
                        if (index < 0 || index >= chunk.Count || Decode(jpeg) is not { } image) return;
                        var set = chunk[index].Set;
                        Dispatcher.BeginInvoke(() => set(image));
                    });
            }
            catch (PhoneLinkException)
            {
                return; // bez okładek – zostają ikonki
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

    // ---------------------------------------------------------------- wygląd

    private bool ShowingAlbumList => _mode == "albums" && _album is null;

    private int SelectedCount => _all.Count(t => t.IsSelected);
    private List<AssetTile> SelectedTiles => _all.Where(t => t.IsSelected).ToList();

    private void UpdateChrome()
    {
        var link = Link;
        bool connected = link?.Connected == true;
        int selected = SelectedCount;

        TitleText.Text = _album?.Name ?? (ShowingAlbumList ? "Albumy" : "Galeria");
        BackButton.Visibility = _album is not null ? Visibility.Visible : Visibility.Collapsed;
        FilterRow.Visibility = ShowingAlbumList ? Visibility.Collapsed : Visibility.Visible;
        AlbumsScroll.Visibility = ShowingAlbumList ? Visibility.Visible : Visibility.Collapsed;
        AssetsList.Visibility = ShowingAlbumList ? Visibility.Collapsed : Visibility.Visible;
        SortText.Text = _sort == "newest" ? "Od najnowszych" : "Od najstarszych";

        if (ShowingAlbumList)
            CountText.Text = _albumsLoaded ? Count(_albums.Count, "album", "albumy", "albumów") + (connected ? "" : " · iPhone rozłączony")
                : connected ? "Albumy z iPhone'a" : "iPhone niepołączony";
        else if (_total > 0)
        {
            CountText.Text = _filter switch
            {
                "videos" => Count(_total, "film", "filmy", "filmów"),
                "favorites" => Count(_total, "ulubiony", "ulubione", "ulubionych"),
                "live" => Count(_total, "Live Photo", "Live Photo", "Live Photo"),
                "photos" => Count(_total, "zdjęcie", "zdjęcia", "zdjęć"),
                _ => Count(_total, "element", "elementy", "elementów"),
            } + (connected ? "" : " · iPhone rozłączony");
            if (_loading && _all.Count < _total)
                CountText.Text += $" · wczytuję spis {_all.Count:N0} z {_total:N0}…".Replace(' ', ' ');
        }
        else
            CountText.Text = connected ? "Zdjęcia i filmy z iPhone'a" : "iPhone niepołączony";

        ImportButton.IsEnabled = connected && !_busy;

        // Pusto: brak połączenia / brak zgody / brak zdjęć / wczytywanie.
        string? title = null, text = null, icon = "";
        bool button = true;
        bool empty = ShowingAlbumList ? !_albumsLoaded || _albums.Count == 0 : _all.Count == 0;
        if (empty)
        {
            if (!connected)
            {
                (title, text, icon) = ("Otwórz Tandem na iPhonie",
                    "Galeria działa, gdy aplikacja Tandem jest otwarta na telefonie w tej samej sieci Wi-Fi.", "");
                button = false;
            }
            else if (_loading)
            {
                (title, text) = ("Wczytuję galerię…", "Pierwsze wczytanie może chwilę potrwać.");
                button = false;
            }
            else if (_lastError == "photos-denied")
                (title, text, icon) = ("Brak dostępu do zdjęć",
                    "Na iPhonie: Ustawienia → Tandem → Zdjęcia → „Pełny dostęp”. Potem kliknij „Spróbuj ponownie”.", "");
            else if (_lastError == "unknown")
                (title, text) = ("Zaktualizuj Tandem na iPhonie", "Albumy wymagają nowszej wersji aplikacji na telefonie.");
            else if (_lastError is not null)
                (title, text) = ("Nie udało się wczytać galerii", "iPhone nie odpowiedział. Upewnij się, że Tandem jest otwarty na telefonie.");
            else if (ShowingAlbumList && _albumsLoaded)
                (title, text) = ("Brak albumów", "Na iPhonie nie ma albumów.");
            else if (!ShowingAlbumList && _total == 0)
                (title, text) = (_filter == "all" && _album is null ? "Galeria jest pusta" : "Nic tu nie ma", "Na iPhonie nie ma zdjęć w tym widoku.");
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
        if (_busy) return;
        bool showBar = !ShowingAlbumList && (selected > 0 || _lastFolder is not null);
        SelectionBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSelectionButton.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAllButton.Visibility = selected > 0 && selected < _all.Count ? Visibility.Visible : Visibility.Collapsed;
        SelectionHint.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = selected == 0 && _lastFolder is not null ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.IsEnabled = connected;
        if (selected > 0) SelectionText.Text = "Zaznaczono: " + selected.ToString("N0").Replace(' ', ' ');
    }

    private static string Count(int n, string one, string few, string many)
    {
        int last = n % 10, lastTwo = n % 100;
        var word = n == 1 ? one : last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? few : many;
        return $"{n:N0} {word}".Replace(' ', ' ');
    }

    /// <summary>Pasek na czas pobierania/wysyłania: tekst + postęp, bez przycisków.</summary>
    private void ShowBusy(string text)
    {
        _busy = true;
        SelectionBar.Visibility = Visibility.Visible;
        DownloadButton.Visibility = ClearSelectionButton.Visibility = SelectAllButton.Visibility =
            OpenFolderButton.Visibility = SelectionHint.Visibility = Visibility.Collapsed;
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        SelectionText.Text = text;
        ImportButton.IsEnabled = false;
    }

    private void EndBusy(string? message)
    {
        _busy = false;
        DownloadProgress.Visibility = Visibility.Collapsed;
        UpdateChrome();
        if (message is null) return;
        if (Viewer.Visibility == Visibility.Visible) Owner?.ShowToast(message);
        if (_all.All(t => !t.IsSelected))
        {
            SelectionBar.Visibility = Visibility.Visible;
            SelectionText.Text = message;
        }
    }

    // ---------------------------------------------------------------- nawigacja

    private void View_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not RadioButton { Tag: string tag } || tag == _mode) return;
        _mode = tag;
        if (_album is not null)
        {
            _album = null;
            ResetFilter();
            ResetPhotos();
        }
        if (_mode == "albums") { if (!_albumsLoaded) _ = LoadAlbumsAsync(); else UpdateChrome(); }
        else if (_total < 0) _ = LoadIndexAsync();
        else UpdateChrome();
    }

    private void Album_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AlbumTile album }) return;
        _album = album.Album;
        ResetFilter();
        ResetPhotos();
        _ = LoadIndexAsync();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        _album = null;
        ResetFilter();
        ResetPhotos();
        UpdateChrome();
    }

    /// <summary>Czyści siatkę (np. przejście do albumu) – kolejne wczytanie zacznie od początku.</summary>
    private void ResetPhotos()
    {
        _generation++;
        _loading = false;
        _lastError = null;
        CloseViewer();
        _all.Clear();
        _known.Clear();
        _thumbOrder.Clear();
        _rows = [];
        _rowTops = [];
        AssetsList.ItemsSource = null;
        _total = -1;
        _lastFolder = null;
        _anchor = null;
        Scroll.ScrollToTop();
    }

    /// <summary>Wejście do albumu / wyjście z niego zaczyna od „Wszystkie” – filtr nie przecieka między widokami.</summary>
    private void ResetFilter()
    {
        _filter = "all"; // najpierw pole: Filter_Checked zobaczy ten sam tag i nie przeładuje drugi raz
        FilterAll.IsChecked = true;
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not RadioButton { Tag: string tag } || tag == _filter) return;
        _filter = tag;
        Reload();
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        _sort = _sort == "newest" ? "oldest" : "newest";
        Reload();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    // ---------------------------------------------------------------- mysz: podgląd, zaznaczanie, ramka, przeciąganie

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    private static bool InScrollBar(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = ParentOf(d))
            if (d is ScrollBar) return true;
        return false;
    }

    /// <summary>Kafelek pod kursorem (element szablonu z Tag = kafelek).</summary>
    private static FrameworkElement? TileElement(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = ParentOf(d))
            if (d is FrameworkElement { Tag: AssetTile } fe) return fe;
        return null;
    }

    private void Scroll_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (InScrollBar(e.OriginalSource)) return; // pasek przewijania działa normalnie
        var p = e.GetPosition(Scroll);
        _pressPoint = p;
        _pressContent = new Point(p.X + Scroll.HorizontalOffset, p.Y + Scroll.VerticalOffset);
        var element = TileElement(e.OriginalSource);
        _pressed = element?.Tag as AssetTile;
        _pressOnCircle = false;
        if (element is not null)
        {
            var local = e.GetPosition(element);
            _pressOnCircle = local.X <= 34 && local.Y <= 34;
        }
        _pressActive = true;
        _dragHandled = false;
        Focus();
        e.Handled = true;
    }

    private void Scroll_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressActive || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Scroll);
        if (_banding)
        {
            UpdateBand(p);
            return;
        }
        if (_dragHandled) return;
        var delta = p - _pressPoint;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance * 2
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _dragHandled = true;

        // Od zaznaczonego = wyciągnij pliki; od niezaznaczonego albo z pustego miejsca = ramka zaznaczania.
        if (_pressed is { IsSelected: true } && !_pressOnCircle)
        {
            _pressActive = false;
            _ = DragOutAsync(SelectedTiles);
            return;
        }
        StartBand(p);
    }

    private void Scroll_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_banding)
        {
            EndBand();
            e.Handled = true;
            return;
        }
        if (!_pressActive) return;
        _pressActive = false;
        if (_dragHandled) return;
        e.Handled = true;

        var tile = _pressed;
        _pressed = null;
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (tile is null)
        {
            // Klik w puste miejsce bez klawiszy – odznacz wszystko (jak w Eksploratorze).
            if (!ctrl && !shift && SelectedCount > 0) ClearSelection();
            return;
        }
        if (shift && _anchor is not null)
        {
            int a = Math.Min(_anchor.Index, tile.Index), b = Math.Max(_anchor.Index, tile.Index);
            for (int i = a; i <= b && i < _all.Count; i++) _all[i].IsSelected = true;
            AfterSelectionChanged();
        }
        else if (ctrl || shift || _pressOnCircle)
        {
            tile.IsSelected = !tile.IsSelected;
            _anchor = tile;
            AfterSelectionChanged();
        }
        else
        {
            _anchor = tile;
            OpenViewer(tile);
        }
    }

    private void AfterSelectionChanged()
    {
        _lastFolder = null;
        UpdateChrome();
        if (SelectedCount > 0) _ = PrefetchAsync();
    }

    private void ClearSelection()
    {
        foreach (var t in _all) t.IsSelected = false;
        UpdateChrome();
    }

    // Ramka zaznaczania – liczona z układu wierszy, więc działa też przy przewijaniu poza ekran.

    private void StartBand(Point p)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!ctrl) foreach (var t in _all) t.IsSelected = false;
        _bandBase = ctrl ? _all.Where(t => t.IsSelected).ToHashSet() : [];
        _bandSet = [];
        _banding = true;
        Scroll.CaptureMouse();
        Band.Visibility = Visibility.Visible;
        _autoScroll.Start();
        UpdateBand(p);
    }

    private void UpdateBand(Point p)
    {
        var current = new Point(p.X + Scroll.HorizontalOffset, Math.Clamp(p.Y + Scroll.VerticalOffset, 0, Math.Max(0, _contentHeight)));
        var rect = new Rect(_pressContent, current);

        // Rysunek w układzie widoku.
        Canvas.SetLeft(Band, rect.X - Scroll.HorizontalOffset);
        Canvas.SetTop(Band, rect.Y - Scroll.VerticalOffset);
        Band.Width = rect.Width;
        Band.Height = rect.Height;

        // Kafelki przecinające ramkę.
        var now = new HashSet<AssetTile>();
        int first = RowAt(rect.Top), last = RowAt(rect.Bottom);
        for (int r = Math.Max(0, first); r <= last && r < _rows.Count; r++)
        {
            if (_rows[r] is not GalleryTileRow row) continue;
            double top = _rowTops[r], bottom = top + _tileSize;
            if (bottom < rect.Top || top > rect.Bottom) continue;
            for (int c = 0; c < row.Tiles.Count; c++)
            {
                double left = c * (_tileSize + Gap), right = left + _tileSize;
                if (right >= rect.Left && left <= rect.Right) now.Add(row.Tiles[c]);
            }
        }
        foreach (var t in _bandSet) if (!now.Contains(t)) t.IsSelected = _bandBase.Contains(t);
        foreach (var t in now) t.IsSelected = true;
        _bandSet = now;
        SelectionBar.Visibility = Visibility.Visible;
        SelectionText.Text = "Zaznaczono: " + (_bandBase.Count + now.Count(t => !_bandBase.Contains(t)));
    }

    private void AutoScrollTick()
    {
        if (!_banding)
        {
            _autoScroll.Stop();
            return;
        }
        var p = Mouse.GetPosition(Scroll);
        double speed = 0;
        if (p.Y < 40) speed = -Math.Min(40, 40 - p.Y) * 0.8;
        else if (p.Y > Scroll.ViewportHeight - 40) speed = Math.Min(40, p.Y - (Scroll.ViewportHeight - 40)) * 0.8;
        if (speed == 0) return;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + speed);
        UpdateBand(p);
    }

    private void EndBand()
    {
        if (!_banding) return;
        _banding = false;
        _pressActive = false;
        _autoScroll.Stop();
        Band.Visibility = Visibility.Collapsed;
        if (Scroll.IsMouseCaptured) Scroll.ReleaseMouseCapture();
        _bandSet = [];
        _bandBase = [];
        AfterSelectionChanged();
    }

    /// <summary>Zaznaczone (do kilkunastu) pobierają się w tle, żeby przeciągnięcie ruszyło od razu.</summary>
    private async Task PrefetchAsync()
    {
        await Task.Delay(350); // seria kliknięć – jedno zlecenie
        var selected = SelectedTiles;
        var wanted = selected.Where(t => !_cache.ContainsKey(t.Asset.Id)).Take(PrefetchLimit).ToList();
        if (wanted.Count == 0 || _busy || selected.Count > PrefetchLimit) return;
        try { await EnsureCachedAsync(wanted, null); }
        catch (PhoneLinkException) { /* przy przeciąganiu spróbujemy jeszcze raz */ }
    }

    private async Task DragOutAsync(List<AssetTile> tiles)
    {
        if (tiles.Count == 0 || _busy) return;
        List<string> files;
        bool waited = tiles.Any(t => !_cache.ContainsKey(t.Asset.Id) || !_cache[t.Asset.Id].All(File.Exists));
        if (waited)
        {
            ShowBusy(tiles.Count == 1 ? "Przygotowuję plik do przeciągnięcia…" : $"Przygotowuję {tiles.Count} pliki do przeciągnięcia…");
            Mouse.OverrideCursor = Cursors.AppStarting;
            try
            {
                files = await EnsureCachedAsync(tiles, (done, total) => DownloadProgress.Value = total > 0 ? (double)done / total : 0);
            }
            catch (PhoneLinkException ex)
            {
                Mouse.OverrideCursor = null;
                EndBusy(ex.Message);
                return;
            }
            Mouse.OverrideCursor = null;
            EndBusy(null);
        }
        else files = tiles.SelectMany(t => _cache[t.Asset.Id]).ToList();

        files = files.Where(File.Exists).ToList();
        if (files.Count == 0) return;
        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            // Przycisk puszczony w trakcie pobierania – pliki są gotowe, następne przeciągnięcie ruszy od razu.
            Owner?.ShowToast("Gotowe – przeciągnij jeszcze raz");
            return;
        }
        var data = new DataObject(DataFormats.FileDrop, files.ToArray());
        _dragging = true;
        try { DragDrop.DoDragDrop(this, data, DragDropEffects.Copy); }
        finally { _dragging = false; }
    }

    /// <summary>Pobiera brakujące zasoby do pamięci podręcznej; zwraca pliki wszystkich podanych (w kolejności).</summary>
    private async Task<List<string>> EnsureCachedAsync(List<AssetTile> tiles, Action<int, int>? progress)
    {
        await _exportLock.WaitAsync();
        try
        {
            var missing = tiles.Where(t => !_cache.TryGetValue(t.Asset.Id, out var f) || !f.All(File.Exists)).ToList();
            if (missing.Count > 0)
            {
                var result = await ExportAsync(missing, toCache: true, progress);
                foreach (var (id, paths) in result.ById) _cache[id] = paths;
                // Stara wersja na iPhonie nie mówi, który plik jest czyj – wtedy wszystkie trafiają do pierwszego.
                if (result.ById.Count == 0 && result.All.Count > 0) _cache[missing[0].Asset.Id] = result.All;
            }
            return tiles.SelectMany(t => _cache.TryGetValue(t.Asset.Id, out var f) ? f : []).Distinct().ToList();
        }
        finally { _exportLock.Release(); }
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => ClearSelection();

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _all) t.IsSelected = true;
        UpdateChrome();
    }

    private void Download_Click(object sender, RoutedEventArgs e) =>
        _ = DownloadAsync(SelectedTiles, openSingle: false);

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastFolder is not null) WindowsShell.OpenFolder(_lastFolder);
    }

    // ---------------------------------------------------------------- duży podgląd

    private void OpenViewer(AssetTile tile)
    {
        Viewer.Visibility = Visibility.Visible;
        Viewer.Focus();
        ShowInViewer(tile);
    }

    private void CloseViewer()
    {
        if (Viewer.Visibility != Visibility.Visible) return;
        StopVideo();
        Viewer.Visibility = Visibility.Collapsed;
        ViewerImage.Source = null;
        if (_viewing is not null) ScrollIntoView(_viewing);
        _viewing = null;
        Focus();
    }

    /// <summary>Po zamknięciu podglądu siatka pokazuje ostatnio oglądane zdjęcie.</summary>
    private void ScrollIntoView(AssetTile tile)
    {
        int r = RowOf(tile);
        if (r < 0) return;
        double top = _rowTops[r], bottom = top + _tileSize;
        if (top < Scroll.VerticalOffset) Scroll.ScrollToVerticalOffset(top - 8);
        else if (bottom > Scroll.VerticalOffset + Scroll.ViewportHeight) Scroll.ScrollToVerticalOffset(bottom - Scroll.ViewportHeight + 8);
    }

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    private void ShowInViewer(AssetTile tile)
    {
        StopVideo();
        _viewing = tile;
        var a = tile.Asset;
        ViewerTitle.Text = a.Date is { } d ? d.ToLocalTime().ToString("dddd, d MMMM yyyy · HH:mm", Polish) : "Bez daty";
        var info = new List<string> { $"{tile.Index + 1:N0} z {_all.Count:N0}".Replace(' ', ' ') };
        if (tile.IsVideo) info.Add("film " + tile.DurationText);
        if (a.Live) info.Add("Live Photo");
        if (a.Favorite) info.Add("ulubione");
        ViewerInfo.Text = string.Join(" · ", info);

        bool hasPreview = _previews.TryGetValue(a.Id, out var preview);
        ViewerImage.Source = hasPreview ? preview : tile.Thumb;
        ViewerStatus.Text = "";
        ViewerPlay.Visibility = tile.IsVideo || a.Live ? Visibility.Visible : Visibility.Collapsed;
        ViewerPlayText.Text = tile.IsVideo ? "Odtwórz" : "Odtwórz Live";
        ViewerPrev.Visibility = tile.Index > 0 ? Visibility.Visible : Visibility.Hidden;
        ViewerNext.Visibility = tile.Index < _all.Count - 1 ? Visibility.Visible : Visibility.Hidden;
        UpdateViewerSelect();

        if (!hasPreview && !_previewUnsupported) _ = LoadPreviewAsync(tile, current: true);
        else PrefetchNeighbors(tile);
    }

    private void UpdateViewerSelect()
    {
        if (_viewing is null) return;
        ViewerSelectText.Text = _viewing.IsSelected ? "Zaznaczone" : "Zaznacz";
        ViewerSelectIcon.Text = _viewing.IsSelected ? "" : "";
    }

    private void PrefetchNeighbors(AssetTile tile)
    {
        if (_previewUnsupported) return;
        foreach (int i in new[] { tile.Index + 1, tile.Index - 1 })
            if (i >= 0 && i < _all.Count && !_previews.ContainsKey(_all[i].Asset.Id))
                _ = LoadPreviewAsync(_all[i], current: false);
    }

    private async Task LoadPreviewAsync(AssetTile tile, bool current)
    {
        var link = Link;
        var id = tile.Asset.Id;
        if (link?.Connected != true || !_previewLoading.Add(id)) return;
        if (current && ViewerImage.Source is null) ViewerStatus.Text = "Wczytuję…";
        try
        {
            BitmapSource? image = null;
            await link.RequestAsync("photos.preview",
                new JsonObject { ["ids"] = new JsonArray((JsonNode)id), ["size"] = PreviewPixels },
                timeout: TimeSpan.FromSeconds(60),
                onBinary: (_, jpeg) => image = Decode(jpeg));
            if (image is null) return;
            _previews[id] = image;
            _previewOrder.AddLast(id);
            while (_previewOrder.Count > 10)
            {
                _previews.Remove(_previewOrder.First!.Value);
                _previewOrder.RemoveFirst();
            }
            if (_viewing == tile)
            {
                if (ViewerVideo.Visibility != Visibility.Visible) ViewerImage.Source = image;
                ViewerStatus.Text = "";
                if (current) PrefetchNeighbors(tile);
            }
        }
        catch (PhoneLinkException ex)
        {
            if (ex.Code == "unknown") _previewUnsupported = true;
            if (_viewing == tile)
                ViewerStatus.Text = ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie, żeby zobaczyć duży podgląd" : ex.Message;
        }
        finally { _previewLoading.Remove(id); }
    }

    private void ViewerStep(int delta)
    {
        if (_viewing is null) return;
        int i = _viewing.Index + delta;
        if (i < 0 || i >= _all.Count) return;
        ShowInViewer(_all[i]);
    }

    private void ViewerPrev_Click(object sender, RoutedEventArgs e) => ViewerStep(-1);
    private void ViewerNext_Click(object sender, RoutedEventArgs e) => ViewerStep(1);
    private void ViewerClose_Click(object sender, RoutedEventArgs e) => CloseViewer();

    private void ViewerSelect_Click(object sender, RoutedEventArgs e)
    {
        if (_viewing is null) return;
        _viewing.IsSelected = !_viewing.IsSelected;
        _anchor = _viewing;
        UpdateViewerSelect();
        AfterSelectionChanged();
    }

    private void ViewerDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_viewing is { } tile) _ = DownloadAsync([tile], openSingle: false);
    }

    private void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Viewer.Visibility == Visibility.Visible)
        {
            switch (e.Key)
            {
                case Key.Left: ViewerStep(-1); e.Handled = true; break;
                case Key.Right: ViewerStep(1); e.Handled = true; break;
                case Key.Escape: CloseViewer(); e.Handled = true; break;
                case Key.Space when ViewerPlay.Visibility == Visibility.Visible: ViewerPlay_Click(this, e); e.Handled = true; break;
            }
            return;
        }
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !ShowingAlbumList && _all.Count > 0)
        {
            foreach (var t in _all) t.IsSelected = true;
            UpdateChrome();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
        }
    }

    // Przeciągnięcie dużego zdjęcia z podglądu = plik na pulpit.
    private void ViewerImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _viewerPress = e.GetPosition(this);
        _viewerPressed = true;
    }

    private void ViewerImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_viewerPressed || e.LeftButton != MouseButtonState.Pressed || _viewing is null) return;
        var delta = e.GetPosition(this) - _viewerPress;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance * 2
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _viewerPressed = false;
        _ = DragOutAsync([_viewing]);
    }

    private void ViewerImage_MouseUp(object sender, MouseButtonEventArgs e) => _viewerPressed = false;

    // Filmy i Live Photo: plik pobierany do pamięci podręcznej, odtwarzany w podglądzie.

    private async void ViewerPlay_Click(object sender, RoutedEventArgs e)
    {
        var tile = _viewing;
        if (tile is null) return;
        if (ViewerVideo.Visibility == Visibility.Visible)
        {
            StopVideo();
            return;
        }
        string? file = _playable.TryGetValue(tile.Asset.Id, out var cached) && File.Exists(cached) ? cached : null;
        if (file is null)
        {
            ViewerStatus.Text = tile.IsVideo ? "Pobieram film z iPhone'a…" : "Pobieram Live Photo…";
            ViewerPlay.IsEnabled = false;
            try { file = await ExportPlayableAsync(tile); }
            catch (PhoneLinkException ex)
            {
                if (_viewing == tile) ViewerStatus.Text = ex.Message;
                return;
            }
            finally { ViewerPlay.IsEnabled = true; }
            if (file is null || !File.Exists(file))
            {
                if (_viewing == tile) ViewerStatus.Text = "Nie udało się pobrać filmu.";
                return;
            }
            _playable[tile.Asset.Id] = file;
        }
        if (_viewing != tile) return;
        ViewerStatus.Text = "";
        // Filmy z iPhone'a mają obrót zapisany w pliku (macierz w nagłówku), którego MediaElement nie stosuje.
        int rotation = Mp4Rotation.Read(file);
        ViewerVideo.LayoutTransform = rotation == 0 ? Transform.Identity : new RotateTransform(rotation);
        ViewerVideo.Source = new Uri(file);
        ViewerVideo.Visibility = Visibility.Visible;
        ViewerImage.Visibility = Visibility.Hidden; // film zamiast zdjęcia, nie na nim
        ViewerVideo.IsMuted = !tile.IsVideo; // Live Photo bez dźwięku, jak w Zdjęciach
        ViewerVideo.Play();
        ViewerPlayText.Text = "Zatrzymaj";
    }

    private async Task<string?> ExportPlayableAsync(AssetTile tile)
    {
        var link = Link ?? throw new PhoneLinkException("offline", "Otwórz Tandem na iPhonie.");
        var args = new JsonObject
        {
            ["ids"] = new JsonArray((JsonNode)tile.Asset.Id), ["target"] = "cache", ["live"] = "separate",
        };
        var result = await link.RequestAsync("photos.export", args, timeout: TimeSpan.FromMinutes(10));
        var reply = result.Deserialize<PhoneExportResult>(PhoneCameraState.Json) ?? new PhoneExportResult();
        var item = reply.Items.FirstOrDefault();
        var name = item?.LiveVideo ?? item?.Files.FirstOrDefault(IsVideoFile) ?? reply.Files.FirstOrDefault(IsVideoFile);
        return name is null ? null : Path.Combine(Server.GalleryCacheFolder, name);
    }

    private void StopVideo()
    {
        if (ViewerVideo.Visibility != Visibility.Visible && ViewerVideo.Source is null) return;
        ViewerVideo.Stop();
        ViewerVideo.Source = null;
        ViewerVideo.Visibility = Visibility.Collapsed;
        ViewerImage.Visibility = Visibility.Visible;
        if (_viewing is not null) ViewerPlayText.Text = _viewing.IsVideo ? "Odtwórz" : "Odtwórz Live";
    }

    private void ViewerVideo_MediaEnded(object sender, RoutedEventArgs e) => StopVideo();

    private void ViewerVideo_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        var file = ViewerVideo.Source?.LocalPath;
        StopVideo();
        ViewerStatus.Text = "Windows nie odtworzy tego filmu w Tandem (np. HEVC bez rozszerzenia) – otwieram w domyślnej aplikacji.";
        if (file is not null && File.Exists(file)) WindowsShell.OpenFile(file);
    }

    // ---------------------------------------------------------------- pobieranie

    private async Task DownloadAsync(List<AssetTile> tiles, bool openSingle)
    {
        if (_busy || Link is null || tiles.Count == 0) return;
        ShowBusy(tiles.Count == 1 ? "Pobieram z iPhone'a…" : $"Pobieram 0 z {tiles.Count}…");
        string folder = App.Current.Config.EffectiveReceiveFolder;
        string? message;
        await _exportLock.WaitAsync();
        try
        {
            var result = await ExportAsync(tiles, toCache: false, (done, total) =>
            {
                DownloadProgress.Value = total > 0 ? (double)done / total : 0;
                if (tiles.Count > 1) SelectionText.Text = $"Pobieram {done} z {total}…";
            });
            foreach (var t in tiles) t.IsSelected = false;
            _lastFolder = folder;
            var shortFolder = Path.GetFileName(folder.TrimEnd('\\'));
            message = result.All.Count == 1
                ? $"Zapisano {Path.GetFileName(result.All[0])} w {shortFolder}"
                : $"Zapisano {FileNames.Count(result.All.Count)} w {shortFolder}";
            if (result.LiveFailed > 0) message += $" · {result.LiveFailed} Live Photo bez łączenia (zdjęcie i film osobno)";

            if (openSingle && result.All.Count >= 1)
            {
                // Live Photo rozdzielone – otwieramy zdjęcie.
                var path = result.All.FirstOrDefault(p => !IsVideoFile(p)) ?? result.All[0];
                if (File.Exists(path)) WindowsShell.OpenFile(path);
            }
        }
        catch (PhoneLinkException ex)
        {
            _lastFolder = null;
            message = ex.Message;
        }
        finally { _exportLock.Release(); }
        EndBusy(message);
    }

    private static bool IsVideoFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mov" or ".mp4" or ".m4v";

    private sealed record ExportResult(List<string> All, Dictionary<string, List<string>> ById, int LiveFailed);

    /// <summary>
    /// photos.export: telefon wysyła oryginały (do folderu odbioru albo pamięci podręcznej), PC składa Live Photo
    /// wg ustawienia. Zwraca pełne ścieżki gotowych plików.
    /// </summary>
    private async Task<ExportResult> ExportAsync(List<AssetTile> tiles, bool toCache, Action<int, int>? progress)
    {
        var link = Link ?? throw new PhoneLinkException("offline", "Otwórz Tandem na iPhonie.");
        var config = App.Current.Config;
        string folder = toCache ? Server.GalleryCacheFolder : config.EffectiveReceiveFolder;
        var ids = new JsonArray(tiles.Select(t => (JsonNode)t.Asset.Id).ToArray());
        var args = new JsonObject { ["ids"] = ids, ["target"] = toCache ? "cache" : "folder", ["live"] = config.LivePhotoMode };
        var result = await link.RequestAsync("photos.export", args, timeout: TimeSpan.FromMinutes(30),
            onProgress: progress is null ? null : (done, total) => Dispatcher.BeginInvoke(() => progress(done, total)));
        var reply = result.Deserialize<PhoneExportResult>(PhoneCameraState.Json) ?? new PhoneExportResult();

        var byId = new Dictionary<string, List<string>>();
        var all = new List<string>();
        int liveFailed = 0;
        foreach (var item in reply.Items)
        {
            if (item.Error is not null) continue;
            var paths = item.Files.Select(f => Path.Combine(folder, f)).ToList();
            if (item.LiveStill is { } stillName && item.LiveVideo is { } videoName)
            {
                var (final, ok) = await LivePhotoFiles.FinishAsync(Path.Combine(folder, stillName), Path.Combine(folder, videoName),
                    item.StillTime, config, inHistory: !toCache);
                if (!ok) liveFailed++;
                paths = paths.Where(p => !p.Equals(Path.Combine(folder, stillName), StringComparison.OrdinalIgnoreCase)
                                         && !p.Equals(Path.Combine(folder, videoName), StringComparison.OrdinalIgnoreCase))
                    .Concat(final).ToList();
            }
            byId[item.Id] = paths;
            all.AddRange(paths);
        }
        if (reply.Items.Count == 0) all.AddRange(reply.Files.Select(f => Path.Combine(folder, f)));
        return new ExportResult(all, byId, liveFailed);
    }

    /// <summary>Stare pliki z pamięci podręcznej (przeciągnięte dzień temu) – precz.</summary>
    private static void CleanCache()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var dir = new DirectoryInfo(Server.GalleryCacheFolder);
                if (!dir.Exists) return;
                foreach (var f in dir.EnumerateFiles())
                    if (f.LastWriteTime < DateTime.Now.AddDays(-1))
                        try { f.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            catch (IOException) { }
        });
    }

    // ---------------------------------------------------------------- do Zdjęć na iPhonie

    private static readonly string[] ImportExtensions =
        [".jpg", ".jpeg", ".heic", ".heif", ".png", ".gif", ".webp", ".tif", ".tiff", ".bmp", ".dng", ".mov", ".mp4", ".m4v", ".avif"];

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Dodaj do Zdjęć na iPhonie",
            Multiselect = true,
            Filter = "Zdjęcia i filmy|" + string.Join(";", ImportExtensions.Select(x => "*" + x)) + "|Wszystkie pliki|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _ = ImportAsync(dialog.FileNames.ToList());
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        bool ok = !_dragging && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void Page_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void Page_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_dragging || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var files = paths.SelectMany(p => Directory.Exists(p)
            ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories) : [p]).ToList();
        _ = ImportAsync(files);
    }

    private async Task ImportAsync(List<string> paths)
    {
        var link = Link;
        paths = paths.Where(p => File.Exists(p) && ImportExtensions.Contains(Path.GetExtension(p).ToLowerInvariant())).ToList();
        if (paths.Count == 0)
        {
            Owner?.ShowToast("To nie są zdjęcia ani filmy");
            return;
        }
        if (link?.Connected != true)
        {
            Owner?.ShowToast("Otwórz Tandem na iPhonie");
            return;
        }
        if (_busy) return;
        ShowBusy(paths.Count == 1 ? "Wysyłam do Zdjęć na iPhonie…" : $"Wysyłam {paths.Count} do Zdjęć na iPhonie…");

        // Motion Photo → zdjęcie + film (iPhone zapisze je jako Live Photo).
        var tempFolder = Path.Combine(Config.CacheFolder, "Import");
        var items = await Task.Run(() =>
        {
            var list = new List<OutboxItem>();
            foreach (var path in paths)
            {
                (string Still, string Video, double StillTime)? split = null;
                try { split = MotionPhoto.Split(path, tempFolder); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (split is { } s)
                {
                    var pair = Guid.NewGuid().ToString("N");
                    var baseName = Path.GetFileNameWithoutExtension(path);
                    list.Add(new OutboxItem { Path = s.Still, Name = baseName + Path.GetExtension(s.Still), PairId = pair, Role = "still", StillTime = s.StillTime, Temporary = true });
                    list.Add(new OutboxItem { Path = s.Video, Name = baseName + Path.GetExtension(s.Video), PairId = pair, Role = "video", StillTime = s.StillTime, Temporary = true });
                }
                else list.Add(new OutboxItem { Path = path, Name = Path.GetFileName(path) });
            }
            return list;
        });

        var outbox = App.Current.Outbox;
        var added = outbox.AddForPhotos(items);
        string message;
        try
        {
            var arr = new JsonArray(added.Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id, ["name"] = i.Name, ["size"] = i.Size,
                ["pairId"] = i.PairId, ["role"] = i.Role, ["stillTime"] = i.StillTime,
            }).ToArray());
            var result = await link.RequestAsync("photos.import", new JsonObject { ["items"] = arr }, timeout: TimeSpan.FromMinutes(30),
                onProgress: (done, total) => Dispatcher.BeginInvoke(() =>
                {
                    DownloadProgress.Value = total > 0 ? (double)done / total : 0;
                    if (total > 1) SelectionText.Text = $"Wysyłam do Zdjęć {done} z {total}…";
                }));
            int saved = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("saved", out var s) ? s.GetInt32() : paths.Count;
            int live = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("live", out var l) ? l.GetInt32() : 0;
            message = $"Dodano do Zdjęć na iPhonie: {saved}" + (live > 0 ? $" (w tym Live Photo: {live})" : "");
            if (saved > 0) _ = ReloadSoonAsync();
        }
        catch (PhoneLinkException ex)
        {
            message = ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie, żeby dodawać do Zdjęć" : ex.Message;
        }
        finally
        {
            foreach (var i in added) outbox.Remove(i.Id); // zostałe po błędzie (i pliki tymczasowe)
        }
        EndBusy(message);
    }

    private async Task ReloadSoonAsync()
    {
        await Task.Delay(800);
        if (!ShowingAlbumList && _sort == "newest") Reload();
    }

    // ---------------------------------------------------------------- kafelki

    public sealed class AssetTile(PhoneAsset asset) : INotifyPropertyChanged
    {
        private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

        public PhoneAsset Asset { get; } = asset;

        /// <summary>Pozycja w całej galerii (zaznaczanie z Shift, strzałki w podglądzie).</summary>
        public int Index { get; init; }
        /// <summary>Wiersz siatki (do ramki zaznaczania i przewijania do zdjęcia).</summary>
        public int Row { get; set; } = -1;
        /// <summary>Miniatura zamówiona u telefonu (żeby nie pytać drugi raz).</summary>
        public bool Requested { get; set; }
        public int ThumbFailures { get; set; }

        /// <summary>Nagłówek grupy: „Grudzień 2026”.</summary>
        public string Month { get; } = asset.Date is { } d
            ? Polish.TextInfo.ToTitleCase(d.ToLocalTime().ToString("MMMM yyyy", Polish))
            : "Bez daty";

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
        public Visibility LiveVisibility => Asset.Live ? Visibility.Visible : Visibility.Collapsed;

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
                if (Asset.Date is { } d) parts.Add(d.ToLocalTime().ToString("d MMMM yyyy, HH:mm", Polish));
                if (Asset.Width > 0) parts.Add($"{Asset.Width}×{Asset.Height}" + (Asset.Live ? " · Live Photo" : ""));
                else if (Asset.Live) parts.Add("Live Photo");
                if (IsVideo) parts.Add("film " + DurationText);
                parts.Add("Klik – podgląd · kółko / Ctrl – zaznacz · Shift – zakres · przeciągnij zaznaczone – na pulpit");
                return string.Join("\n", parts);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class AlbumTile(PhoneAlbum album) : INotifyPropertyChanged
    {
        public PhoneAlbum Album { get; } = album;
        public string Name => Album.Name;
        public string CountText => Album.Count switch
        {
            1 => "1 element",
            var n when n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 => $"{n:N0} elementy".Replace(' ', ' '),
            var n => $"{n:N0} elementów".Replace(' ', ' '),
        };

        public string Glyph => Album.Kind switch
        {
            "favorites" => "",
            "videos" or "slomo" or "timelapses" => "",
            "selfies" => "",
            "screenshots" => "",
            "live" => "",
            _ => "",
        };

        private ImageSource? _cover;
        public ImageSource? Cover
        {
            get => _cover;
            set { _cover = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

/// <summary>
/// Obrót filmu z iPhone'a (.mov/.mp4): macierz z nagłówka ścieżki wideo (moov/trak/tkhd). 0, 90, 180 albo 270 stopni.
/// </summary>
public static class Mp4Rotation
{
    public static int Read(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var buf = new byte[Math.Min(f.Length, 64L * 1024 * 1024)];
            // moov bywa na początku albo na końcu pliku – szukamy go po atomach najwyższego poziomu.
            long pos = 0;
            while (pos + 8 <= f.Length)
            {
                f.Position = pos;
                var head = new byte[16];
                if (f.Read(head, 0, 16) < 8) break;
                long size = (uint)(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]);
                string type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                int headerLen = 8;
                if (size == 1) { size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8)); headerLen = 16; }
                else if (size == 0) size = f.Length - pos;
                if (size < headerLen) break;
                if (type == "moov")
                {
                    var moov = new byte[Math.Min(size - headerLen, 32L * 1024 * 1024)];
                    f.Position = pos + headerLen;
                    f.ReadExactly(moov);
                    return FromMoov(moov);
                }
                pos += size;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException) { }
        return 0;
    }

    private static int FromMoov(byte[] moov)
    {
        foreach (var (type, start, len) in Children(moov, 0, moov.Length))
        {
            if (type != "trak") continue;
            int? rotation = null;
            bool video = false;
            foreach (var (t2, s2, l2) in Children(moov, start, len))
            {
                if (t2 == "tkhd") rotation = FromTkhd(moov, s2, l2);
                if (t2 == "mdia")
                    foreach (var (t3, s3, l3) in Children(moov, s2, l2))
                        if (t3 == "minf")
                            foreach (var (t4, _, _) in Children(moov, s3, l3))
                                if (t4 == "vmhd") video = true;
            }
            if (video && rotation is { } r) return r;
        }
        return 0;
    }

    private static int FromTkhd(byte[] b, int start, int len)
    {
        int version = b[start];
        int matrix = start + 4 + (version == 1 ? 8 + 8 + 4 + 4 + 8 : 4 + 4 + 4 + 4 + 4) + 8 + 2 + 2 + 2 + 2;
        if (matrix + 36 > start + len) return 0;
        int a = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(matrix));
        int bb = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(matrix + 4));
        double angle = Math.Atan2(bb, a) * 180 / Math.PI;
        int r = (int)Math.Round(angle / 90.0) * 90;
        return ((r % 360) + 360) % 360;
    }

    /// <summary>Atomy wewnątrz [start, start+len): (typ, początek treści, długość treści).</summary>
    private static IEnumerable<(string Type, int Start, int Len)> Children(byte[] b, int start, int len)
    {
        int pos = start, end = start + len;
        while (pos + 8 <= end)
        {
            long size = (uint)(b[pos] << 24 | b[pos + 1] << 16 | b[pos + 2] << 8 | b[pos + 3]);
            string type = System.Text.Encoding.ASCII.GetString(b, pos + 4, 4);
            int header = 8;
            if (size == 1 && pos + 16 <= end) { size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(pos + 8)); header = 16; }
            else if (size == 0) size = end - pos;
            if (size < header || pos + size > end) yield break;
            yield return (type, pos + header, (int)size - header);
            pos += (int)size;
        }
    }
}

/// <summary>Wiersz siatki galerii: nagłówek miesiąca.</summary>
public sealed class GalleryHeaderRow(string title, double height)
{
    public string Title { get; } = title;
    public double Height { get; } = height;
}

/// <summary>Wiersz siatki galerii: rząd kafelków tej samej wielkości.</summary>
public sealed class GalleryTileRow(double tileSize, double gap)
{
    public List<GalleryPage.AssetTile> Tiles { get; } = [];
    public double TileSize { get; } = tileSize;
    public Thickness TileMargin { get; } = new(0, 0, gap, 0);
    public double Height { get; } = tileSize + gap;
}

/// <summary>Live Photo pobrane z iPhone'a (zdjęcie + film, bez zmian) → wg ustawienia: Motion Photo / osobno / samo zdjęcie.</summary>
public static class LivePhotoFiles
{
    /// <summary>Zwraca gotowe pliki i false, gdy łączenie się nie udało (wtedy zostają osobno).</summary>
    public static async Task<(List<string> Files, bool Ok)> FinishAsync(string still, string video, double stillTime, Config config, bool inHistory)
    {
        var history = App.Current.TransferHistory;
        switch (config.LivePhotoMode)
        {
            case LiveModes.Motion:
                try
                {
                    var temp = still + ".motion";
                    await Task.Run(() => MotionPhoto.Compose(still, video, temp, stillTime));
                    File.Delete(video);
                    File.Move(temp, still, overwrite: true);
                    if (inHistory) history.ReplacePaths([still, video], still);
                    return ([still], true);
                }
                catch (Exception ex) when (ex is MotionPhotoException or IOException or UnauthorizedAccessException)
                {
                    // Np. Live Photo w formacie, którego nie umiemy – zostawiamy obie części.
                    return ([await ConvertStillAsync(still, config, inHistory), video], false);
                }

            case LiveModes.Still:
                try { File.Delete(video); } catch (IOException) { }
                if (inHistory) history.ReplacePaths([video], null);
                return ([await ConvertStillAsync(still, config, inHistory)], true);

            default:
                return ([await ConvertStillAsync(still, config, inHistory), video], true);
        }
    }

    /// <summary>Zdjęcie przyszło bez zmian (żeby dało się złożyć Motion Photo) – przy rozdzielaniu dochodzi zwykła zamiana HEIC na JPG.</summary>
    private static async Task<string> ConvertStillAsync(string still, Config config, bool inHistory)
    {
        if (!config.ConvertHeic || !HeicConverter.IsHeic(still)) return still;
        if (await HeicConverter.ConvertAsync(still) is not { } jpg) return still;
        if (inHistory) App.Current.TransferHistory.ReplacePaths([still], jpg);
        return jpg;
    }
}
