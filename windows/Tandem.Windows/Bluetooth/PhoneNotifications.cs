using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Tandem.Bluetooth;

/// <summary>
/// Powiadomienia innych aplikacji z iPhone'a na PC (Bluetooth Low Energy, usługa ANCS samego iOS).
///
/// iPhone sam się w eterze nie zgłasza, więc przy pierwszym łączeniu robi to Tandem na iPhonie (BluetoothBeacon.swift):
/// ogłasza usługę o identyfikatorze wyliczonym z klucza parowania. Potem Windows pamięta iPhone'a i łączy się sam.
/// </summary>
public sealed class PhoneNotifications
{
    public enum LinkState { Off, NoBluetooth, NeedsPairing, Pairing, Connecting, Connected }

    private static readonly Guid HelloCharacteristic = new("7A4D0002-5C1B-4E0E-9B52-54414E44454D");

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, string> _appNames = new();
    private CancellationTokenSource? _cancel;
    private Connection? _connection;
    private string? _deviceId;
    private Guid? _serviceId;

    public LinkState State { get; private set; } = LinkState.Off;

    /// <summary>Wszystkie zdarzenia przychodzą z wątków w tle.</summary>
    public event Action? StateChanged;
    public event Action<PhoneNotification>? Added;
    /// <summary>Przeczytane albo usunięte na iPhonie.</summary>
    public event Action<uint>? Removed;

    /// <summary>Bateria iPhone'a w % (null = nieznana / brak połączenia). Widżet na telefonie po lewej.</summary>
    public int? Battery { get; private set; }
    /// <summary>Ostatnia zmiana poziomu była w górę, czyli iPhone się ładuje.</summary>
    public bool BatteryRising { get; private set; }
    /// <summary>Muzyka grająca na iPhonie (null = nic albo brak połączenia).</summary>
    public PhoneMedia? Media { get; private set; }
    public event Action? BatteryChanged;
    public event Action? MediaChanged;

    private void SetBattery(int? level)
    {
        if (Battery == level) return;
        // Samo Bluetooth nie mówi o ładowaniu, ale poziom rośnie tylko wtedy.
        BatteryRising = level is not null && Battery is not null && level > Battery;
        Battery = level;
        BatteryChanged?.Invoke();
    }

    private void SetMedia(PhoneMedia? media)
    {
        if (Media == media) return;
        Media = media;
        MediaChanged?.Invoke();
    }

    /// <summary>Pauza / następny utwór na iPhonie (PhoneExtras.TogglePlayPause, NextTrack…).</summary>
    public Task<bool> MediaCommandAsync(byte command) => _connection?.Extras?.CommandAsync(command) ?? Task.FromResult(false);

    /// <summary>Identyfikator usługi Tandem na iPhonie – musi zgadzać się z BluetoothBeacon.serviceID(token:).</summary>
    public static Guid ServiceId(string token) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("tandem-ble:" + token)).AsSpan(0, 16), bigEndian: true);

    /// <summary>Tandem sam odnalazł iPhone'a sparowanego w Windowsie (identyfikator do zapamiętania). Wątek w tle.</summary>
    public event Action<string>? Recovered;

    /// <summary>
    /// Włącza odbieranie. deviceId = iPhone zapamiętany przy parowaniu (null = nieznany).
    /// serviceId = usługa Tandem na sparowanym telefonie; gdy podana, a iPhone'a nie znamy, szukamy go wśród sparowanych w Windowsie.
    /// Tak jest po „Rozłącz” i nowym kodzie QR: Tandem zapomina telefon, a parowanie Bluetooth w Windowsie zostaje.
    /// </summary>
    public void Start(string? deviceId, Guid? serviceId = null)
    {
        CancellationToken token;
        lock (_lock)
        {
            _cancel?.Cancel();
            _cancel = new CancellationTokenSource();
            _deviceId = deviceId;
            _serviceId = serviceId;
            token = _cancel.Token;
        }
        _ = Task.Run(() => RunAsync(deviceId, serviceId, token));
    }

    public void Stop()
    {
        lock (_lock)
        {
            _cancel?.Cancel();
            _cancel = null;
        }
        SetState(LinkState.Off);
    }

    /// <summary>Przycisk powiadomienia, np. odebranie albo odrzucenie połączenia.</summary>
    public async Task PerformAsync(uint uid, bool positive)
    {
        if (_connection is { } connection) await connection.WriteAsync(Ancs.ActionRequest(uid, positive));
    }

    // ---------------------------------------------------------------- pierwsze połączenie

    /// <summary>
    /// Szuka iPhone'a z otwartym Tandem i paruje. confirm dostaje kod do porównania z tym na iPhonie.
    /// Zwraca (identyfikator do zapamiętania, null) albo (null, powód niepowodzenia).
    /// </summary>
    public async Task<(string? DeviceId, string? Error)> PairAsync(Guid serviceId, Func<string, Task<bool>> confirm)
    {
        string? previous;
        lock (_lock)
        {
            _cancel?.Cancel();
            _cancel = null;
            previous = _deviceId;
        }
        SetState(LinkState.Pairing);
        try
        {
            if (!await BluetoothReadyAsync()) return Fail("Włącz Bluetooth w Windowsie.", LinkState.NoBluetooth);

            if (await FindAsync(serviceId, TimeSpan.FromSeconds(25)) is not { } found)
                return Fail("Nie widzę iPhone'a. Otwórz na nim Tandem i włącz Ustawienia → Powiadomienia iPhone'a na PC.");

            using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(found.Address, found.Type);
            if (device is null) return Fail("iPhone przestał odpowiadać. Spróbuj ponownie.");

            var id = device.DeviceInformation.Id;
            var pairing = device.DeviceInformation.Pairing;
            if (pairing.IsPaired && !await CanReadHelloAsync(device, serviceId))
            {
                // Zostało parowanie, którego iPhone już nie przyjmuje (np. „Zapomnij to urządzenie”).
                await pairing.UnpairAsync();
                await Task.Delay(1500);
                pairing = (await DeviceInformation.CreateFromIdAsync(id)).Pairing;
            }
            if (!pairing.IsPaired)
            {
                pairing.Custom.PairingRequested += async (_, e) =>
                {
                    var deferral = e.GetDeferral();
                    try
                    {
                        if (await confirm(e.Pin ?? "")) e.Accept();
                    }
                    finally { deferral.Complete(); }
                };
                var result = await pairing.Custom.PairAsync(DevicePairingKinds.ConfirmPinMatch,
                    DevicePairingProtectionLevel.EncryptionAndAuthentication);
                if (result.Status is not (DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired))
                    return Fail("Parowanie nie doszło do skutku. Potwierdź kod na iPhonie i na komputerze w ciągu 30 sekund.");
            }
            lock (_lock) _deviceId = id;
            return (id, null);
        }
        catch (Exception ex) when (IsBluetoothError(ex))
        {
            return Fail("Bluetooth przerwał parowanie. Spróbuj ponownie.");
        }

        (string?, string?) Fail(string message, LinkState state = LinkState.NeedsPairing)
        {
            SetState(state);
            if (previous is not null || _serviceId is not null) Start(previous, _serviceId); // poprzednie parowanie mogło zostać – sprawdzi to RunAsync
            return (null, message);
        }
    }

    private static async Task<(ulong Address, BluetoothAddressType Type)?> FindAsync(Guid serviceId, TimeSpan timeout)
    {
        var found = new TaskCompletionSource<(ulong, BluetoothAddressType)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, e) =>
        {
            if (e.Advertisement.ServiceUuids.Contains(serviceId)) found.TrySetResult((e.BluetoothAddress, e.BluetoothAddressType));
        };
        watcher.Start();
        try { return await found.Task.WaitAsync(timeout); }
        catch (TimeoutException) { return null; }
        finally { watcher.Stop(); }
    }

    /// <summary>Szyfrowane pole Tandem da się odczytać tylko przy prawidłowym parowaniu.</summary>
    private static async Task<bool> CanReadHelloAsync(BluetoothLEDevice device, Guid serviceId)
    {
        var services = await device.GetGattServicesForUuidAsync(serviceId, BluetoothCacheMode.Uncached);
        if (services.Services.Count == 0) return false;
        using var service = services.Services[0];
        var fields = await service.GetCharacteristicsForUuidAsync(HelloCharacteristic, BluetoothCacheMode.Uncached);
        if (fields.Characteristics.Count == 0) return false;
        return (await fields.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached)).Status == GattCommunicationStatus.Success;
    }

    // ---------------------------------------------------------------- utrzymanie połączenia

    private async Task RunAsync(string? deviceId, Guid? serviceId, CancellationToken cancel)
    {
        int failures = 0;
        bool searched = false;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (!await BluetoothReadyAsync())
                {
                    SetState(LinkState.NoBluetooth, cancel);
                    await Task.Delay(TimeSpan.FromSeconds(20), cancel);
                    continue;
                }
                if (deviceId is null || !await IsPairedAsync(deviceId))
                {
                    if (serviceId is null)
                    {
                        SetState(LinkState.NeedsPairing, cancel);
                        return; // dalej dopiero po „Połącz”
                    }
                    if (!searched) SetState(LinkState.Connecting, cancel); // przy kolejnych próbach „Połącz” ma zostać na ekranie
                    var found = await FindPairedAsync(serviceId.Value, cancel);
                    if (cancel.IsCancellationRequested) return;
                    if (found is null)
                    {
                        searched = true;
                        SetState(LinkState.NeedsPairing, cancel);
                        await Task.Delay(TimeSpan.FromSeconds(45), cancel);
                        continue;
                    }
                    deviceId = found;
                    lock (_lock) _deviceId = found;
                    Recovered?.Invoke(found);
                }

                SetState(LinkState.Connecting, cancel);
                using var connection = new Connection(this);
                if (await connection.OpenAsync(deviceId, cancel))
                {
                    failures = 0;
                    _connection = connection;
                    SetState(LinkState.Connected, cancel);
                    _ = connection.StartExtrasAsync();
                    await connection.Closed.WaitAsync(cancel);
                }
                else failures++;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (IsBluetoothError(ex)) { failures++; }
            finally
            {
                _connection = null;
                SetBattery(null);
                SetMedia(null);
            }

            SetState(LinkState.Connecting, cancel);
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 + failures * 4)), cancel); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// iPhone już sparowany w Windowsie. Pewny jest ten, na którym Windows widział nasz Tandem z tym kluczem;
    /// inaczej wystarczy jedyny sparowany telefon z powiadomieniami iOS. Przy dwóch nie zgadujemy.
    /// </summary>
    private static async Task<string?> FindPairedAsync(Guid serviceId, CancellationToken cancel)
    {
        var phones = new List<string>();
        foreach (var info in await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                using var device = await BluetoothLEDevice.FromIdAsync(info.Id);
                if (device is null) continue;
                // Z pamięci Windowsa: telefon nie musi akurat odpowiadać (uśpiony, w innym pokoju). Połączy się, gdy się odezwie.
                var result = await device.GetGattServicesForUuidAsync(Ancs.Service, BluetoothCacheMode.Cached).AsTask(cancel).WaitAsync(TimeSpan.FromSeconds(8), cancel);
                bool phone = result.Services.Count > 0;
                foreach (var service in result.Services) service.Dispose();
                if (!phone) continue; // klawiatura, słuchawki…
                var ours = await device.GetGattServicesForUuidAsync(serviceId, BluetoothCacheMode.Cached).AsTask(cancel).WaitAsync(TimeSpan.FromSeconds(8), cancel);
                bool known = ours.Services.Count > 0;
                foreach (var service in ours.Services) service.Dispose();
                if (known) return device.DeviceId;
                phones.Add(device.DeviceId);
            }
            catch (Exception ex) when (IsBluetoothError(ex)) { }
        }
        return phones.Count == 1 ? phones[0] : null;
    }

    private static async Task<bool> IsPairedAsync(string deviceId)
    {
        using var device = await BluetoothLEDevice.FromIdAsync(deviceId);
        return device?.DeviceInformation.Pairing.IsPaired == true;
    }

    private static async Task<bool> BluetoothReadyAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        if (adapter is not { IsLowEnergySupported: true }) return false;
        var radio = await adapter.GetRadioAsync();
        return radio?.State == RadioState.On;
    }

    /// <summary>Błędy WinRT przy zerwanym połączeniu przychodzą jako różne wyjątki z kodem HRESULT.</summary>
    private static bool IsBluetoothError(Exception ex) =>
        ex is COMException or ObjectDisposedException or TimeoutException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or System.IO.IOException;

    private void SetState(LinkState state, CancellationToken cancel = default)
    {
        if (cancel.IsCancellationRequested || State == state) return;
        State = state;
        StateChanged?.Invoke();
    }

    /// <summary>Jedno połączenie z iPhone'em: od zapisania się na powiadomienia do zerwania.</summary>
    private sealed class Connection(PhoneNotifications owner) : IDisposable
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _ask = new(1, 1);
        private readonly object _bufferLock = new();
        private readonly List<byte> _buffer = [];
        private Func<byte[], bool>? _onData;
        private BluetoothLEDevice? _device;
        private GattSession? _session;
        private GattDeviceService? _service;
        private GattCharacteristic? _source, _data, _control;

        public Task Closed => _closed.Task;
        public PhoneExtras? Extras { get; private set; }

        /// <summary>Bateria i muzyka (po powiadomieniach, żeby nie opóźniać tego, co najważniejsze).</summary>
        public async Task StartExtrasAsync()
        {
            if (_device is null) return;
            Extras = new PhoneExtras(owner.SetBattery, owner.SetMedia);
            try { await Extras.StartAsync(_device); }
            catch (Exception ex) when (IsBluetoothError(ex)) { }
        }

        public async Task<bool> OpenAsync(string deviceId, CancellationToken cancel)
        {
            _device = await BluetoothLEDevice.FromIdAsync(deviceId);
            if (_device is null) return false;
            _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId);
            _session.MaintainConnection = true; // Windows sam łączy się, gdy iPhone wróci w zasięg

            for (int attempt = 0; attempt < 4 && _service is null; attempt++)
            {
                var services = await _device.GetGattServicesForUuidAsync(Ancs.Service, BluetoothCacheMode.Uncached);
                _service = services.Services.FirstOrDefault();
                if (_service is null) await Task.Delay(2000, cancel);
            }
            if (_service is null) return false;

            _source = await FieldAsync(Ancs.NotificationSource);
            _data = await FieldAsync(Ancs.DataSource);
            _control = await FieldAsync(Ancs.ControlPoint);
            if (_source is null || _data is null || _control is null) return false;

            _device.ConnectionStatusChanged += OnStatus;
            _data.ValueChanged += OnData;
            _source.ValueChanged += OnSource;
            // Najpierw treść, potem lista zdarzeń – żeby nie zgubić odpowiedzi na pierwsze pytanie.
            return await SubscribeAsync(_data) && await SubscribeAsync(_source)
                && _device.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }

        private async Task<GattCharacteristic?> FieldAsync(Guid id) =>
            (await _service!.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached)).Characteristics.FirstOrDefault();

        private static async Task<bool> SubscribeAsync(GattCharacteristic field) =>
            await field.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify) == GattCommunicationStatus.Success;

        private void OnStatus(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected) _closed.TrySetResult();
        }

        private void OnSource(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            if (Ancs.ParseEvent(args.CharacteristicValue.ToArray()) is not { } e) return;
            if (e.Kind == Ancs.EventKind.Removed) owner.Removed?.Invoke(e.Uid);
            else if (e.Kind == Ancs.EventKind.Added && !e.PreExisting) _ = LoadAsync(e);
        }

        private async Task LoadAsync(Ancs.Event e)
        {
            try
            {
                PhoneNotification? details = null;
                await AskAsync(Ancs.DetailsRequest(e.Uid), b => (details = Ancs.ParseDetails(b, e)) is not null);
                if (details is null || details.AppId.StartsWith("com.tandem.app", StringComparison.Ordinal)) return; // własne pomijamy

                if (!owner._appNames.TryGetValue(details.AppId, out var name))
                {
                    await AskAsync(Ancs.AppNameRequest(details.AppId), b => (name = Ancs.ParseAppName(b, details.AppId)) is not null);
                    if (!string.IsNullOrEmpty(name)) owner._appNames[details.AppId] = name;
                }
                owner.Added?.Invoke(details with { AppName = string.IsNullOrEmpty(name) ? details.AppId : name });
            }
            catch (Exception ex) when (IsBluetoothError(ex) || ex is OperationCanceledException)
            {
                // Powiadomienie zniknęło, zanim zdążyliśmy zapytać, albo połączenie się zerwało.
            }
        }

        /// <summary>iPhone odpowiada na jedno pytanie naraz, a odpowiedź dzieli na kawałki – zbieramy, aż complete powie „mam całość”.</summary>
        private async Task AskAsync(byte[] request, Func<byte[], bool> complete)
        {
            await _ask.WaitAsync();
            try
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_bufferLock)
                {
                    _buffer.Clear();
                    _onData = all =>
                    {
                        if (!complete(all)) return false;
                        done.TrySetResult();
                        return true;
                    };
                }
                await WriteAsync(request);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                lock (_bufferLock) _onData = null;
                _ask.Release();
            }
        }

        private void OnData(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            lock (_bufferLock)
            {
                if (_onData is null) return;
                _buffer.AddRange(args.CharacteristicValue.ToArray());
                if (_onData(_buffer.ToArray())) _onData = null;
            }
        }

        public async Task WriteAsync(byte[] value)
        {
            if (_control is { } control) await control.WriteValueAsync(value.AsBuffer(), GattWriteOption.WriteWithResponse);
        }

        public void Dispose()
        {
            if (_device is not null) _device.ConnectionStatusChanged -= OnStatus;
            if (_data is not null) _data.ValueChanged -= OnData;
            if (_source is not null) _source.ValueChanged -= OnSource;
            Extras?.Dispose();
            _closed.TrySetResult();
            _service?.Dispose();
            _session?.Dispose();
            _device?.Dispose();
        }
    }
}
