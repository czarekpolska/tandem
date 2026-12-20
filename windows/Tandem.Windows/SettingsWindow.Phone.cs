using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tandem.Bluetooth;

namespace Tandem;

/// <summary>Telefon po lewej: widżety (bateria, najnowsze zdjęcie, muzyka) i tryb układania z galerią widżetów.</summary>
public partial class SettingsWindow
{
    private PcMedia? _pcMedia;
    private string? _latestPhotoId;
    private string[]? _latestPhotoFiles;
    private bool _latestPhotoLoading;
    private DateTime _latestPhotoChecked = DateTime.MinValue;
    private RadioButton? _navBeforeLayout;

    private void InitPhoneWidgets()
    {
        Phone.Init(_config);
        Phone.PhotoClicked += ShowGallery;
        Phone.PhotoFiles = () =>
        {
            if (_latestPhotoFiles is { Length: > 0 } files && files.All(File.Exists)) return files;
            ShowToast("Pobieram zdjęcie z iPhone'a – za chwilę przeciągnij jeszcze raz");
            _ = CacheLatestPhotoAsync();
            return null;
        };
        Phone.MusicCommand += OnMusicCommand;
        Phone.AddRequested += ShowLayoutPage;
        Phone.EditingChanged += editing =>
        {
            if (!editing && LayoutPage.Visibility == Visibility.Visible) (_navBeforeLayout ?? NavHome).IsChecked = true;
            if (editing) ShowLayoutPage();
        };
        Phone.LayoutChanged += () => LayoutPage.Refresh();
        LayoutPage.Init(Phone, _config, CurrentMusic);

        var notes = App.Current.PhoneNotifications;
        notes.BatteryChanged += OnPhoneBattery;
        notes.MediaChanged += OnPhoneMediaChanged;
        _pcMedia = new PcMedia();
        _pcMedia.Changed += OnPhoneMediaChanged;
        _ = _pcMedia.StartAsync();
        Closed += (_, _) =>
        {
            notes.BatteryChanged -= OnPhoneBattery;
            notes.MediaChanged -= OnPhoneMediaChanged;
            if (_pcMedia is not null) _pcMedia.Changed -= OnPhoneMediaChanged;
        };
        Phone.SetBattery(notes.Battery);
        UpdateMusic();
    }

    private void OnPhoneBattery() => Dispatcher.BeginInvoke(() => Phone.SetBattery(App.Current.PhoneNotifications.Battery));
    private void OnPhoneMediaChanged() => Dispatcher.BeginInvoke(UpdateMusic);

    // ---------------------------------------------------------------- muzyka

    private MusicState CurrentMusic()
    {
        var source = _config.PhoneMusicSource == "pc" ? "pc" : "iphone";
        if (source == "pc")
        {
            var pc = _pcMedia;
            return pc is { HasMedia: true }
                ? new MusicState("pc", pc.Title, pc.Artist, pc.Playing, pc.Cover, "")
                : new MusicState("pc", "", "", false, null, "Na komputerze nic nie gra");
        }
        var notes = App.Current.PhoneNotifications;
        if (notes.Media is { } m) return new MusicState("iphone", m.Title, m.Artist, m.Playing, null, "");
        return new MusicState("iphone", "", "", false, null,
            notes.State == PhoneNotifications.LinkState.Connected ? "Włącz muzykę na iPhonie" : "Potrzebny Bluetooth (Ustawienia → Powiadomienia)");
    }

    private void UpdateMusic()
    {
        Phone.SetMusic(CurrentMusic());
    }

    private void OnMusicCommand(string cmd)
    {
        if (cmd.StartsWith("source:", StringComparison.Ordinal))
        {
            _config.PhoneMusicSource = cmd["source:".Length..];
            _config.Save();
            UpdateMusic();
            return;
        }
        if (_config.PhoneMusicSource == "pc" && _pcMedia is { } pc)
            _ = cmd == "next" ? pc.NextAsync() : pc.TogglePlayPauseAsync();
        else
            _ = App.Current.PhoneNotifications.MediaCommandAsync(cmd == "next" ? PhoneExtras.NextTrack : PhoneExtras.TogglePlayPause);
    }

    // ---------------------------------------------------------------- najnowsze zdjęcie

    /// <summary>Po połączeniu telefonu i co kilka minut: najnowsze zdjęcie (miniatura od razu, plik do przeciągania w tle).</summary>
    private async Task RefreshLatestPhotoAsync(bool force = false)
    {
        var link = App.Current.PhoneLink;
        if (_latestPhotoLoading || !link.Connected || !_config.PhoneWidgets.Contains("photo")) return;
        if (!force && DateTime.Now - _latestPhotoChecked < TimeSpan.FromMinutes(2)) return;
        _latestPhotoLoading = true;
        _latestPhotoChecked = DateTime.Now;
        try
        {
            var args = new JsonObject { ["offset"] = 0, ["limit"] = 1, ["filter"] = "photos", ["sort"] = "newest" };
            var result = await link.RequestAsync("photos.list", args, timeout: TimeSpan.FromSeconds(30));
            var asset = (result.Deserialize<PhoneAssetPage>(PhoneCameraState.Json) ?? new PhoneAssetPage()).Items.FirstOrDefault();
            if (asset is null || asset.Id == _latestPhotoId) return;
            ImageSource? thumb = null;
            await link.RequestAsync("photos.thumbs", new JsonObject { ["ids"] = new JsonArray((JsonNode)asset.Id), ["size"] = 256 },
                timeout: TimeSpan.FromSeconds(20), onBinary: (_, jpeg) => thumb = DecodeJpeg(jpeg));
            if (thumb is null) return;
            _latestPhotoId = asset.Id;
            _latestPhotoFiles = null;
            _latestAsset = asset;
            Phone.SetPhoto(thumb);
            _ = CacheLatestPhotoAsync();
        }
        catch (PhoneLinkException) { /* brak zgody na zdjęcia albo telefon w tle – widżet czeka */ }
        finally { _latestPhotoLoading = false; }
    }

    private PhoneAsset? _latestAsset;
    private bool _caching;

    private async Task CacheLatestPhotoAsync()
    {
        if (_caching || _latestAsset is not { } asset) return;
        _caching = true;
        try
        {
            var files = await GalleryPage.CacheForDragAsync(asset);
            if (asset.Id == _latestPhotoId && files.Count > 0) _latestPhotoFiles = [.. files];
        }
        catch (PhoneLinkException) { }
        finally { _caching = false; }
    }

    private static BitmapSource? DecodeJpeg(byte[] jpeg)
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

    // ---------------------------------------------------------------- układanie

    private void ShowLayoutPage()
    {
        if (LayoutPage.Visibility == Visibility.Visible) return;
        _navBeforeLayout = new[] { NavHome, NavMessages, NavContacts, NavGallery, NavFiles, NavClipboard, NavCamera, NavScreen, NavSettings }
            .FirstOrDefault(n => n.IsChecked == true) ?? _navBeforeLayout;
        foreach (FrameworkElement p in Pages.Children) p.Visibility = p == LayoutPage ? Visibility.Visible : Visibility.Collapsed;
        if (_navBeforeLayout is not null) _navBeforeLayout.IsChecked = false;
        Phone.SetMirror(false);
        LayoutPage.Refresh();
        if (!Phone.Editing) Phone.SetEditing(true);
    }

    private void ArrangePhone_Click(object sender, RoutedEventArgs e) => Phone.SetEditing(true);
}
