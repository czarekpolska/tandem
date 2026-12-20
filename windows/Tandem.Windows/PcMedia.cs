using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Tandem;

/// <summary>
/// Muzyka grająca na komputerze (Spotify, przeglądarka, odtwarzacz Windows…) – to, co Windows pokazuje przy klawiszach multimedialnych.
/// Dla widżetu „Muzyka” na telefonie po lewej.
/// </summary>
public sealed class PcMedia
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public bool Playing { get; private set; }
    public ImageSource? Cover { get; private set; }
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
        }
        _session = _manager?.GetCurrentSession();
        if (_session is not null)
        {
            _session.MediaPropertiesChanged += OnProperties;
            _session.PlaybackInfoChanged += OnPlayback;
        }
        await ReadAsync();
    }

    private void OnProperties(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _ = ReadAsync();
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => _ = ReadAsync();

    private async Task ReadAsync()
    {
        try
        {
            var session = _session;
            if (session is null)
            {
                (Title, Artist, Playing, Cover) = ("", "", false, null);
            }
            else
            {
                var props = await session.TryGetMediaPropertiesAsync();
                Title = props?.Title ?? "";
                Artist = props?.Artist ?? "";
                Playing = session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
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
            image.DecodePixelWidth = 96;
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

    public async Task NextAsync()
    {
        try { if (_session is { } s) await s.TrySkipNextAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
