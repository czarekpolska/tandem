using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Tandem;

/// <summary>
/// Muzyka grająca na komputerze (Spotify, przeglądarka, odtwarzacz Windows…) – to, co Windows pokazuje przy klawiszach multimedialnych.
/// Dla odtwarzacza na telefonie po lewej.
/// </summary>
public sealed class PcMedia
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public bool Playing { get; private set; }
    public ImageSource? Cover { get; private set; }
    public TimeSpan? Position { get; private set; }
    public TimeSpan? Duration { get; private set; }
    /// <summary>Kiedy odczytano Position (UTC).</summary>
    public DateTime At { get; private set; }
    public bool HasMedia => _session is not null && (Title.Length > 0 || Artist.Length > 0);

    /// <summary>Zmiana utworu albo stanu (wątek w tle).</summary>
    public event Action? Changed;

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => _ = AttachAsync();
            await AttachAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { }
    }

    private async Task AttachAsync()
    {
        if (_session is not null)
        {
            _session.MediaPropertiesChanged -= OnProperties;
            _session.PlaybackInfoChanged -= OnPlayback;
            _session.TimelinePropertiesChanged -= OnTimeline;
        }
        _session = _manager?.GetCurrentSession();
        if (_session is not null)
        {
            _session.MediaPropertiesChanged += OnProperties;
            _session.PlaybackInfoChanged += OnPlayback;
            _session.TimelinePropertiesChanged += OnTimeline;
        }
        await ReadAsync();
    }

    private void OnProperties(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _ = ReadAsync();
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => _ = ReadAsync();

    private void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e)
    {
        // Przeglądarki potrafią zgłaszać czas kilka razy na sekundę – odświeżamy tylko przy przewinięciu albo innym utworze.
        var (before, at, length) = (Position, At, Duration);
        ReadTimeline(s);
        var expected = before + (Playing ? At - at : TimeSpan.Zero);
        if (Duration != length || expected is null != Position is null || Math.Abs(((expected ?? default) - (Position ?? default)).TotalSeconds) > 1.5) Changed?.Invoke();
    }

    private void ReadTimeline(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var time = session.GetTimelineProperties();
            var length = time.EndTime - time.StartTime;
            if (length <= TimeSpan.Zero)
            {
                (Position, Duration) = (null, null);
                return;
            }
            var position = time.Position - time.StartTime;
            var updated = time.LastUpdatedTime.UtcDateTime;
            // Położenie dotyczy chwili LastUpdatedTime; bzdurne daty (rok 1601) pomijamy.
            if (Playing && updated > DateTime.UtcNow.AddHours(-3) && updated < DateTime.UtcNow) position += DateTime.UtcNow - updated;
            (Position, Duration, At) = (position > length ? length : position, length, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { (Position, Duration) = (null, null); }
    }

    private async Task ReadAsync()
    {
        try
        {
            var session = _session;
            if (session is null)
            {
                (Title, Artist, Playing, Cover) = ("", "", false, null);
                (Position, Duration) = (null, null);
            }
            else
            {
                var props = await session.TryGetMediaPropertiesAsync();
                Title = props?.Title ?? "";
                Artist = props?.Artist ?? "";
                Playing = session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                ReadTimeline(session);
                Cover = props?.Thumbnail is { } thumb ? await LoadAsync(thumb) : null;
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        Changed?.Invoke();
    }

    private static async Task<ImageSource?> LoadAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            using var stream = await reference.OpenReadAsync();
            using var copy = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(copy);
            copy.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 360; // wystarcza też na dużą okładkę
            image.StreamSource = copy;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null;
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try { if (_session is { } s) await s.TryTogglePlayPauseAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    public async Task PreviousAsync()
    {
        try { if (_session is { } s) await s.TrySkipPreviousAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    public async Task NextAsync()
    {
        try { if (_session is { } s) await s.TrySkipNextAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
