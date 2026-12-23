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
/// Klik = duży podgląd (strzałki, filmy i Live, Pobierz). Zaznaczanie: kółko w rogu, Ctrl, Shift, prawy przycisk.
/// Przytrzymanie prawego (albo lewego na niezaznaczonym) i przesuwanie = zaznaczanie po kolei, jak w galerii telefonu.
/// Przeciągnięcie lewym zaczęte na zaznaczonym zdjęciu = pliki na pulpit.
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

    // Mysz: klik, zaznaczanie przeciągnięciem, przeciąganie plików
    private bool _pressActive;
    private bool _pressRight;
    private Point _pressPoint;
    private AssetTile? _pressed;
    private bool _pressOnCircle;
    private bool _dragHandled;
    private bool _dragging;
    private AssetTile? _anchor;
    private bool _sweeping;
    private bool _sweepSelect;
    private AssetTile? _sweepFrom;
    private AssetTile? _sweepTo;
    private int _sweepA = -1, _sweepB = -2;
    private HashSet<AssetTile> _sweepBase = [];
    private VirtualizingStackPanel? _rowsPanel;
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
        Scroll.PreviewMouseRightButtonDown += Scroll_MouseDown;
        Scroll.PreviewMouseRightButtonUp += Scroll_MouseUp;
        Scroll.LostMouseCapture += (_, _) => { if (_sweeping) EndSweep(); };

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
    /// Gdzie który wiersz jest na ekranie, mówi WPF (RealizedRows) – patrz uwaga niżej.
    /// </summary>
    private void RebuildRows(bool keepPosition)
    {
        double width = Scroll.ViewportWidth > 0 ? Scroll.ViewportWidth : Scroll.ActualWidth;
        if (width <= 0) width = 800;
        var (cols, size) = Layout(width);

        var anchor = keepPosition ? FirstVisibleTile() : null;
        double anchorTop = 0;
        if (anchor is not null && RealizedRows().FirstOrDefault(x => x.Row == anchor.Row) is { Height: > 0 } found) anchorTop = found.Top;

        _cols = cols;
        _tileSize = size;
        var rows = new List<object>();
        string? month = null;
        GalleryTileRow? row = null;
        foreach (var tile in _all)
        {
            if (tile.Month != month)
            {
                month = tile.Month;
                rows.Add(new GalleryHeaderRow(month, HeaderHeight));
                row = null;
            }
            if (row is null || row.Tiles.Count >= cols)
            {
                row = new GalleryTileRow(size, Gap);
                rows.Add(row);
            }
            tile.Row = rows.Count - 1;
            row.Tiles.Add(tile);
        }
        _rows = rows;
        AssetsList.ItemsSource = rows;

        if (anchor is not null) ScrollRowTo(anchor.Row, anchorTop);
        ScheduleThumbs();
    }

    // Uwaga: pozycji wierszy NIE liczymy sami. WPF przy dalekim przewijaniu tylko szacuje wysokości wierszy,
    // których jeszcze nie ułożył, więc własne wyliczenia rozjeżdżały się z ekranem (przy tysiącach zdjęć
    // zaznaczały się kafelki wyżej/niżej). Zawsze pytamy o wiersze, które są naprawdę ułożone.

    private VirtualizingStackPanel? RowsPanel => _rowsPanel ??= FindChild<VirtualizingStackPanel>(AssetsList);

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>Ułożone wiersze: indeks i położenie w widoku (0 = górna krawędź galerii), posortowane.</summary>
    private List<(int Row, double Top, double Height)> RealizedRows()
    {
        var list = new List<(int Row, double Top, double Height)>();
        if (RowsPanel is not { } panel) return list;
        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement fe || fe.Visibility != Visibility.Visible) continue;
            int index = AssetsList.ItemContainerGenerator.IndexFromContainer(fe);
            if (index < 0 || index >= _rows.Count) continue;
            list.Add((index, fe.TranslatePoint(new Point(0, 0), Scroll).Y, fe.ActualHeight));
        }
        list.Sort((a, b) => a.Row.CompareTo(b.Row));
        return list;
    }

    /// <summary>Przewija tak, żeby wiersz stał w podanym miejscu widoku (najpierw WPF go układa, potem dokładna korekta).</summary>
    private void ScrollRowTo(int row, double viewportTop)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (row < 0 || row >= _rows.Count || RowsPanel is not { } panel) return;
            if (AssetsList.ItemContainerGenerator.ContainerFromIndex(row) is null) panel.BringIndexIntoViewPublic(row);
            Dispatcher.BeginInvoke(() =>
            {
                if (row >= _rows.Count || AssetsList.ItemContainerGenerator.ContainerFromIndex(row) is not FrameworkElement fe) return;
                double top = fe.TranslatePoint(new Point(0, 0), Scroll).Y;
                Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + top - viewportTop);
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Loaded);
    }

    private int RowOf(AssetTile tile) => tile.Row >= 0 && tile.Row < _rows.Count ? tile.Row : -1;

    private AssetTile? FirstVisibleTile()
    {
        foreach (var (r, top, height) in RealizedRows())
            if (top + height > 0 && _rows[r] is GalleryTileRow row && row.Tiles.Count > 0) return row.Tiles[0];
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
        double height = Math.Max(Scroll.ViewportHeight, 400);
        int first = -1, last = -1;
        foreach (var (r, top, h) in RealizedRows())
        {
            if (top + h <= 0 || top >= height) continue;
            if (first < 0) first = r;
            last = r;
        }
        if (first < 0) (first, last) = (0, Math.Min(_rows.Count - 1, 8)); // jeszcze nic nie ułożone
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
        bool first = tile.Thumb is null;
        tile.Thumb = image; // iPhone może przysłać najpierw małą wersję, potem lepszą
        if (first) _thumbOrder.Enqueue(tile);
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
        string? title = null, text = null, icon = "\uEB9F";
        bool button = true;
        bool empty = ShowingAlbumList ? !_albumsLoaded || _albums.Count == 0 : _all.Count == 0;
        if (empty)
        {
            if (!connected)
            {
                (title, text, icon) = ("Otwórz Tandem na iPhonie",
                    "Galeria działa, gdy aplikacja Tandem jest otwarta na telefonie w tej samej sieci Wi-Fi.", "\uE8EA");
                button = false;
            }
            else if (_loading)
            {
                (title, text) = ("Wczytuję galerię…", "Pierwsze wczytanie może chwilę potrwać.");
                button = false;
            }
            else if (_lastError == "photos-denied")
                (title, text, icon) = ("Brak dostępu do zdjęć",
                    "Na iPhonie: Ustawienia → Tandem → Zdjęcia → „Pełny dostęp”. Potem kliknij „Spróbuj ponownie”.", "\uE72E");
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

    // ---------------------------------------------------------------- mysz: podgląd, zaznaczanie, przeciąganie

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
        if (_pressActive || _sweeping) { e.Handled = true; return; } // drugi przycisk w trakcie
        var p = e.GetPosition(Scroll);
        _pressPoint = p;
        _pressRight = e.ChangedButton == MouseButton.Right;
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
        if (!_pressActive) return;
        var button = _pressRight ? e.RightButton : e.LeftButton;
        if (button != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Scroll);
        if (_sweeping)
        {
            UpdateSweep(p);
            return;
        }
        if (_dragHandled) return;
        var delta = p - _pressPoint;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance * 2
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _dragHandled = true;

        // Lewym od zaznaczonego = wyciągnij pliki; prawym albo od niezaznaczonego = zaznaczanie po kolei.
        if (!_pressRight && _pressed is { IsSelected: true } && !_pressOnCircle)
        {
            _pressActive = false;
            _ = DragOutAsync(SelectedTiles);
            return;
        }
        var from = _pressed ?? TileAt(_pressPoint);
        if (from is null)
        {
            _pressActive = false;
            return;
        }
        StartSweep(from, p);
    }

    private void Scroll_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressActive && (e.ChangedButton == MouseButton.Right) != _pressRight) return; // nie ten przycisk
        if (_sweeping)
        {
            EndSweep();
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
            if (!_pressRight && !ctrl && !shift && SelectedCount > 0) ClearSelection();
            return;
        }
        if (shift && _anchor is not null)
        {
            int a = Math.Min(_anchor.Index, tile.Index), b = Math.Max(_anchor.Index, tile.Index);
            for (int i = a; i <= b && i < _all.Count; i++) _all[i].IsSelected = true;
            AfterSelectionChanged();
        }
        else if (_pressRight || ctrl || _pressOnCircle)
        {
            // Prawy klik = zaznacz / odznacz (jak kółko w rogu).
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

    /// <summary>Kafelek pod punktem widoku (to, co naprawdę widać). Poza widokiem – kafelek przy krawędzi.</summary>
    private AssetTile? TileAt(Point p)
    {
        double w = Scroll.ViewportWidth, h = Scroll.ViewportHeight;
        if (w <= 4 || h <= 4) return null;
        var at = new Point(Math.Clamp(p.X, 2, w - 2), Math.Clamp(p.Y, 2, h - 2));
        if (Scroll.InputHitTest(at) is DependencyObject hit && TileElement(hit)?.Tag is AssetTile tile) return tile;

        // Odstęp między kafelkami albo nagłówek miesiąca – najbliższy kafelek w tym wierszu / najbliższym rzędzie.
        AssetTile? best = null;
        double bestDistance = double.MaxValue;
        foreach (var (r, top, height) in RealizedRows())
        {
            if (_rows[r] is not GalleryTileRow row || row.Tiles.Count == 0) continue;
            double dy = at.Y < top ? top - at.Y : at.Y > top + _tileSize ? at.Y - top - _tileSize : 0;
            int c = Math.Clamp((int)(at.X / (_tileSize + Gap)), 0, row.Tiles.Count - 1);
            double left = c * (_tileSize + Gap);
            double dx = at.X < left ? left - at.X : at.X > left + _tileSize ? at.X - left - _tileSize : 0;
            double d = dy * 4 + dx; // wiersz ważniejszy niż kolumna
            if (d < bestDistance) (best, bestDistance) = (row.Tiles[c], d);
        }
        return best;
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

    // Zaznaczanie po kolei: od kafelka, na którym zacząłeś, do kafelka pod kursorem (jak w galerii telefonu).
    // Zaczęte na niezaznaczonym – zaznacza; na zaznaczonym – odznacza. Cofnięcie kursora przywraca stan sprzed.

    private void StartSweep(AssetTile from, Point p)
    {
        _sweepFrom = from;
        _sweepTo = from;
        _sweepSelect = !from.IsSelected;
        _sweepBase = _all.Where(t => t.IsSelected).ToHashSet();
        _sweepA = -1;
        _sweepB = -2;
        _sweeping = true;
        _anchor = from;
        Scroll.CaptureMouse();
        _autoScroll.Start();
        UpdateSweep(p);
    }

    private void UpdateSweep(Point p)
    {
        if (_sweepFrom is null) return;
        if (TileAt(p) is { } tile) _sweepTo = tile;
        if (_sweepTo is null) return;
        int a = Math.Min(_sweepFrom.Index, _sweepTo.Index), b = Math.Max(_sweepFrom.Index, _sweepTo.Index);
        if (a == _sweepA && b == _sweepB) return;
        for (int i = Math.Max(0, _sweepA); i <= _sweepB && i < _all.Count; i++)
            if (i < a || i > b) _all[i].IsSelected = _sweepBase.Contains(_all[i]);
        for (int i = a; i <= b && i < _all.Count; i++) _all[i].IsSelected = _sweepSelect;
        (_sweepA, _sweepB) = (a, b);
        int count = SelectedCount;
        SelectionBar.Visibility = Visibility.Visible;
        SelectionText.Text = "Zaznaczono: " + count.ToString("N0").Replace(' ', ' ');
    }

    private void AutoScrollTick()
    {
        if (!_sweeping)
        {
            _autoScroll.Stop();
            return;
        }
        var p = Mouse.GetPosition(Scroll);
        double speed = 0;
        if (p.Y < 40) speed = -Math.Min(60, 40 - p.Y) * 0.8;
        else if (p.Y > Scroll.ViewportHeight - 40) speed = Math.Min(60, p.Y - (Scroll.ViewportHeight - 40)) * 0.8;
        if (speed == 0) return;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + speed);
        Scroll.UpdateLayout(); // kafelki pod kursorem muszą być już ułożone
        UpdateSweep(p);
    }

    private void EndSweep()
    {
        if (!_sweeping) return;
        _sweeping = false;
        _pressActive = false;
        _autoScroll.Stop();
        if (Scroll.IsMouseCaptured) Scroll.ReleaseMouseCapture();
        if (_sweepTo is not null) _anchor = _sweepTo;
        _sweepFrom = _sweepTo = null;
        _sweepBase = [];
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

    /// <summary>Widżet „Najnowsze zdjęcie”: pobiera zdjęcie do pamięci podręcznej (jak przy przeciąganiu) i zwraca jego pliki.</summary>
    public async Task<List<string>> CacheForDragAsync(PhoneAsset asset) =>
        (await EnsureCachedAsync([new AssetTile(asset)], null)).Where(File.Exists).ToList();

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
        if (AssetsList.ItemContainerGenerator.ContainerFromIndex(r) is FrameworkElement fe && fe.IsVisible)
        {
            double top = fe.TranslatePoint(new Point(0, 0), Scroll).Y, bottom = top + _tileSize;
            if (top < 0) Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + top - 8);
            else if (bottom > Scroll.ViewportHeight) Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + bottom - Scroll.ViewportHeight + 8);
            if (top >= -Scroll.ViewportHeight && bottom <= 2 * Scroll.ViewportHeight) return;
        }
        ScrollRowTo(r, Math.Max(8, (Scroll.ViewportHeight - _tileSize) / 2));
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
        // Plik jest tylko kopią do odtworzenia w podglądzie – pobieranie i przeciąganie biorą osobny oryginał.
        await Task.Run(() => IPhoneAudio.HideSpatialTrack(file));
        if (_viewing != tile) return;
        // Filmy z iPhone'a mają obrót (a z przedniego aparatu także odbicie) zapisany w pliku – MediaElement go nie stosuje.
        var matrix = Mp4Rotation.Read(file);
        ViewerVideo.LayoutTransform = matrix.IsIdentity ? Transform.Identity : new MatrixTransform(matrix);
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
        ViewerStatus.Text = "Windows nie odtworzy tego filmu w Tandem (może brakować „Rozszerzeń wideo HEVC” ze Sklepu Microsoft) – otwieram w domyślnej aplikacji.";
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
        /// <summary>Wiersz siatki (do zaznaczania i przewijania do zdjęcia).</summary>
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
/// Obrót filmu z iPhone'a (.mov/.mp4): macierz z nagłówka ścieżki wideo (moov/trak/tkhd) – obrót o 0/90/180/270°,
/// a w filmach z przedniego aparatu (Live Photo selfie) dodatkowo odbicie lustrzane (wyznacznik ujemny).
/// Zwraca samą część 2×2 (bez przesunięcia) – do LayoutTransform, który i tak układa wynik od nowa.
/// </summary>
public static class Mp4Rotation
{
    public static Matrix Read(string path)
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
        return Matrix.Identity;
    }

    private static Matrix FromMoov(byte[] moov)
    {
        foreach (var (type, start, len) in Children(moov, 0, moov.Length))
        {
            if (type != "trak") continue;
            Matrix? rotation = null;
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
        return Matrix.Identity;
    }

    private static Matrix FromTkhd(byte[] b, int start, int len)
    {
        int version = b[start];
        int matrix = start + 4 + (version == 1 ? 8 + 8 + 4 + 4 + 8 : 4 + 4 + 4 + 4 + 4) + 8 + 2 + 2 + 2 + 2;
        if (matrix + 36 > start + len) return Matrix.Identity;
        // Macierz [a b u; c d v; x y w], a–d w formacie 16.16; punkt (x, y) → (x·a + y·c, x·b + y·d) – tak samo jak w WPF.
        static double Fixed(byte[] b, int at) => Math.Round(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(at)) / 65536.0);
        double a = Fixed(b, matrix), bb = Fixed(b, matrix + 4), c = Fixed(b, matrix + 12), d = Fixed(b, matrix + 16);
        // Tylko obroty o wielokrotność 90° i odbicia (każdy element 0 / ±1, dokładnie jeden niezerowy w wierszu).
        bool valid = Math.Abs(a) + Math.Abs(bb) == 1 && Math.Abs(c) + Math.Abs(d) == 1 && Math.Abs(a * d - bb * c) == 1;
        return valid ? new Matrix(a, bb, c, d, 0, 0) : Matrix.Identity;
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

/// <summary>
/// iPhone (od 16) dopisuje do filmu drugą ścieżkę dźwięku: przestrzenną, w formacie „apac”. Windows jej nie zna i przez nią
/// odmawia odtworzenia całego filmu (0xC00D109B), choć obraz HEVC i zwykły dźwięk AAC umie. Zmieniamy nazwę tej jednej
/// ścieżki w spisie pliku z „trak” na „free” (= puste miejsce): 4 bajty, bez konwersji i bez zmiany rozmiaru.
/// </summary>
public static class IPhoneAudio
{
    public static bool HideSpatialTrack(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var hide = new List<long>();
            foreach (var moov in Atoms(f, 0, f.Length).Where(a => a.Type == "moov").ToList())
                foreach (var trak in Atoms(f, moov.Body, moov.End).Where(a => a.Type == "trak").ToList())
                    if (Codec(f, trak) == "apac") hide.Add(trak.Start + 4);
            foreach (var at in hide)
            {
                f.Position = at;
                f.Write("free"u8);
            }
            return hide.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private readonly record struct Atom(string Type, long Start, long Body, long End);

    private static string? Codec(FileStream f, Atom trak)
    {
        var at = trak;
        foreach (var name in new[] { "mdia", "minf", "stbl", "stsd" })
        {
            at = Atoms(f, at.Body, at.End).FirstOrDefault(a => a.Type == name);
            if (at.Type is null) return null;
        }
        if (at.Body + 16 > at.End) return null;
        // stsd: 4 B wersja, 4 B liczba wpisów, 4 B długość wpisu, 4 B nazwa kodeka
        f.Position = at.Body + 12;
        var codec = new byte[4];
        f.ReadExactly(codec);
        return System.Text.Encoding.ASCII.GetString(codec);
    }

    private static IEnumerable<Atom> Atoms(FileStream f, long start, long end)
    {
        var head = new byte[16];
        for (long pos = start; pos + 8 <= end;)
        {
            f.Position = pos;
            int read = f.ReadAtLeast(head, 16, throwOnEndOfStream: false);
            if (read < 8) yield break;
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head);
            int header = 8;
            if (size == 1 && read == 16) (size, header) = (System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8)), 16);
            else if (size == 0) size = end - pos;
            if (size < header || size > end - pos) yield break;
            yield return new Atom(System.Text.Encoding.ASCII.GetString(head, 4, 4), pos, pos + header, pos + size);
            pos += size;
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
