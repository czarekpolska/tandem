using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace Tandem.Bluetooth;

/// <summary>Muzyka grająca na iPhonie (Apple Media Service).</summary>
/// <param name="Position">Miejsce w utworze w chwili At (UTC); null, gdy odtwarzacz go nie podaje.</param>
public sealed record PhoneMedia(string Player, string Title, string Artist, bool Playing, string Album = "", TimeSpan? Position = null, TimeSpan? Duration = null, DateTime At = default)
{
    /// <summary>
    /// Prawdziwy tytuł i wykonawca. Gdy Spotify gra na innym urządzeniu, iPhone podaje w tytule „utwór • wykonawca”,
    /// a w polu wykonawcy napis w rodzaju „Słuchasz na urządzeniu …”.
    /// </summary>
    public (string Title, string Artist, bool Elsewhere) Song
    {
        get
        {
            int dot = Title.LastIndexOf(" • ", StringComparison.Ordinal);
            return dot > 0 && dot + 3 < Title.Length ? (Title[..dot].Trim(), Title[(dot + 3)..].Trim(), true) : (Title, Artist, false);
        }
    }
}

/// <summary>
/// Dodatki z tego samego połączenia Bluetooth co powiadomienia (widżety telefonu po lewej):
/// bateria iPhone'a (standardowa usługa Battery 0x180F) i muzyka (Apple Media Service, AMS – jak ANCS, usługa samego iOS).
/// Wszystko „po cichu”: gdy iPhone czegoś nie udostępni, widżet po prostu nie ma danych.
/// </summary>
internal sealed class PhoneExtras : IDisposable
{
    private static readonly Guid BatteryService = new("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryLevel = new("00002A19-0000-1000-8000-00805F9B34FB");

    // AMS: https://developer.apple.com/library/archive/documentation/CoreBluetooth/Reference/AppleMediaService_Reference/
    private static readonly Guid AmsService = new("89D3502B-0F36-433A-8EF4-C502AD55F8DC");
    private static readonly Guid AmsRemoteCommand = new("9B3C81D8-57B1-4A8A-B8DF-0E56F7CA51C2");
    private static readonly Guid AmsEntityUpdate = new("2F7CABCE-808D-411F-9A0C-BB92BA96C102");

    private const byte EntityPlayer = 0, EntityTrack = 2;
    private const byte PlayerName = 0, PlayerPlaybackInfo = 1;
    private const byte TrackArtist = 0, TrackAlbum = 1, TrackTitle = 2, TrackDuration = 3;
    private static readonly Guid AmsEntityAttribute = new("C6B2F38C-23AB-46D8-A6AB-A3A870BBD5D7");

    /// <summary>Komendy AMS (Remote Command).</summary>
    public const byte TogglePlayPause = 2, NextTrack = 3, PreviousTrack = 4;

    private readonly Action<int?> _onBattery;
    private readonly Action<PhoneMedia?> _onMedia;
    private GattDeviceService? _battery, _ams;
    private GattCharacteristic? _level, _command, _update, _whole;
    private string _player = "", _title = "", _artist = "", _album = "";
    private bool _playing;
    private TimeSpan? _position, _duration;
    private DateTime _at;

    public PhoneExtras(Action<int?> onBattery, Action<PhoneMedia?> onMedia)
    {
        _onBattery = onBattery;
        _onMedia = onMedia;
    }

    public async Task StartAsync(BluetoothLEDevice device)
    {
        try { await StartBatteryAsync(device); }
        catch (Exception ex) when (IsGattError(ex)) { }
        try { await StartMediaAsync(device); }
        catch (Exception ex) when (IsGattError(ex)) { }
    }

    private async Task StartBatteryAsync(BluetoothLEDevice device)
    {
        _battery = (await device.GetGattServicesForUuidAsync(BatteryService, BluetoothCacheMode.Uncached)).Services.FirstOrDefault();
        if (_battery is null) return;
        _level = (await _battery.GetCharacteristicsForUuidAsync(BatteryLevel, BluetoothCacheMode.Uncached)).Characteristics.FirstOrDefault();
        if (_level is null) return;
        var read = await _level.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (read.Status == GattCommunicationStatus.Success && read.Value.Length > 0) _onBattery(read.Value.ToArray()[0]);
        _level.ValueChanged += OnLevel;
        await _level.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
    }

    private void OnLevel(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var value = args.CharacteristicValue.ToArray();
        if (value.Length > 0) _onBattery(value[0]);
    }

    private async Task StartMediaAsync(BluetoothLEDevice device)
    {
        _ams = (await device.GetGattServicesForUuidAsync(AmsService, BluetoothCacheMode.Uncached)).Services.FirstOrDefault();
        if (_ams is null) return;
        _command = (await _ams.GetCharacteristicsForUuidAsync(AmsRemoteCommand, BluetoothCacheMode.Uncached)).Characteristics.FirstOrDefault();
        _update = (await _ams.GetCharacteristicsForUuidAsync(AmsEntityUpdate, BluetoothCacheMode.Uncached)).Characteristics.FirstOrDefault();
        _whole = (await _ams.GetCharacteristicsForUuidAsync(AmsEntityAttribute, BluetoothCacheMode.Uncached)).Characteristics.FirstOrDefault();
        if (_update is null) return;
        _update.ValueChanged += OnUpdate;
        if (await _update.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify)
            != GattCommunicationStatus.Success) return;
        if (_command is not null)
            await _command.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        // Zapis „chcę wiedzieć o…”: [encja, atrybuty…]
        await _update.WriteValueAsync(new byte[] { EntityPlayer, PlayerName, PlayerPlaybackInfo }.AsBuffer(), GattWriteOption.WriteWithResponse);
        await _update.WriteValueAsync(new byte[] { EntityTrack, TrackArtist, TrackAlbum, TrackTitle, TrackDuration }.AsBuffer(), GattWriteOption.WriteWithResponse);
    }

    /// <summary>Powiadomienie AMS: [encja][atrybut][flagi][wartość UTF-8].</summary>
    private void OnUpdate(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var b = args.CharacteristicValue.ToArray();
        if (b.Length < 3) return;
        Apply(b[0], b[1], Encoding.UTF8.GetString(b, 3, b.Length - 3));
        if ((b[2] & 1) != 0) _ = ReadWholeAsync(b[0], b[1]); // długi tytuł przyszedł ucięty
    }

    /// <summary>Pełna wartość, gdy nie zmieściła się w powiadomieniu.</summary>
    private async Task ReadWholeAsync(byte entity, byte attribute)
    {
        if (_whole is not { } whole) return;
        await _reading.WaitAsync();
        try
        {
            if (await whole.WriteValueAsync(new[] { entity, attribute }.AsBuffer(), GattWriteOption.WriteWithResponse) != GattCommunicationStatus.Success) return;
            var read = await whole.ReadValueAsync(BluetoothCacheMode.Uncached);
            if (read.Status == GattCommunicationStatus.Success && read.Value.Length > 0) Apply(entity, attribute, Encoding.UTF8.GetString(read.Value.ToArray()));
        }
        catch (Exception ex) when (IsGattError(ex)) { }
        finally { _reading.Release(); }
    }

    private readonly SemaphoreSlim _reading = new(1, 1);

    private static double? Seconds(string text) =>
        double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var s) && s is >= 0 and < 360_000 ? s : null;

    private void Apply(byte entity, byte attribute, string value)
    {
        switch (entity, attribute)
        {
            case (EntityPlayer, PlayerName): _player = value; break;
            // „stan,szybkość,czas” – stan: 0 pauza, 1 gra, 2 przewijanie do tyłu, 3 do przodu
            case (EntityPlayer, PlayerPlaybackInfo):
                var info = value.Split(',');
                _playing = info[0] is "1" or "2" or "3";
                _position = info.Length > 2 && Seconds(info[2]) is { } at ? TimeSpan.FromSeconds(at) : null;
                _at = DateTime.UtcNow;
                break;
            case (EntityTrack, TrackAlbum): _album = value; break;
            case (EntityTrack, TrackDuration): _duration = Seconds(value) is { } length and > 0 ? TimeSpan.FromSeconds(length) : null; break;
            case (EntityTrack, TrackTitle): _title = value; break;
            case (EntityTrack, TrackArtist): _artist = value; break;
            default: return;
        }
        _onMedia(_player.Length == 0 && _title.Length == 0 ? null : new PhoneMedia(_player, _title, _artist, _playing, _album, _position, _duration, _at));
    }

    public async Task<bool> CommandAsync(byte command)
    {
        if (_command is null) return false;
        try
        {
            return await _command.WriteValueAsync(new[] { command }.AsBuffer(), GattWriteOption.WriteWithResponse) == GattCommunicationStatus.Success;
        }
        catch (Exception ex) when (IsGattError(ex)) { return false; }
    }

    private static bool IsGattError(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException;

    public void Dispose()
    {
        if (_level is not null) _level.ValueChanged -= OnLevel;
        if (_update is not null) _update.ValueChanged -= OnUpdate;
        _battery?.Dispose();
        _ams?.Dispose();
    }
}
