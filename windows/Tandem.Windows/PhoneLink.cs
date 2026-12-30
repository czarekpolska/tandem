using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tandem;

/// <summary>Telefon odpowiedział błędem (np. brak zgody na dostęp do zdjęć).</summary>
public sealed class PhoneLinkException(string code, string message) : Exception(message)
{
    /// <summary>"offline", "timeout", "photos-denied", "contacts-denied", "not-found", "failed"…</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Stałe połączenie z aplikacją na iPhonie (WebSocket /api/link), gdy Tandem jest otwarty na telefonie.
/// PC pyta, telefon odpowiada – tak działa galeria i kontakty (iOS nie pozwala telefonowi nasłuchiwać,
/// więc to iPhone łączy się do PC, a pytania płyną z powrotem tym samym kanałem).
///
/// PC → telefon (tekst): {"id":7,"cmd":"photos.list", …argumenty}
/// telefon → PC (tekst): {"id":7,"ok":true,"result":{…}} | {"id":7,"ok":false,"code":"photos-denied","error":"…"}
///                       {"type":"progress","id":7,"done":2,"total":5}
///                       {"type":"state","background":true} – Tandem na iPhonie w tle (rzadsze {"event":"ping"})
/// telefon → PC (binarnie): [1 B typ=2][4 B id LE][4 B indeks LE][dane] – np. miniatury JPEG
/// </summary>
public sealed class PhoneLink
{
    private readonly object _lock = new();
    private Session? _current;
    private int _nextId;

    public bool Connected => _current is not null || Demo is not null;

#if DEBUG
    /// <summary>Tylko wersja deweloperska: udawany telefon z folderu TANDEM_DEMO_PHONE (do sprawdzania wyglądu bez iPhone'a).
    /// &lt;cmd&gt;.json = odpowiedź, thumbs\&lt;id&gt;.jpg = miniatury.</summary>
    private static readonly string? Demo = Environment.GetEnvironmentVariable("TANDEM_DEMO_PHONE") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    private static async Task<JsonElement> DemoRequestAsync(string cmd, JsonObject? args, Action<int, byte[]>? onBinary)
    {
        await Task.Delay(150);
        if (cmd is "photos.thumbs" or "contacts.thumbs" or "contacts.photo" or "photos.preview" && args?["ids"] is JsonArray ids)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                var file = Path.Combine(Demo!, "thumbs", ids[i]!.GetValue<string>() + ".jpg");
                if (File.Exists(file)) onBinary?.Invoke(i, File.ReadAllBytes(file));
            }
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
        var json = Path.Combine(Demo!, cmd + ".json");
        if (!File.Exists(json)) throw new PhoneLinkException("unknown", "Brak w trybie demo: " + cmd);
        return JsonDocument.Parse(File.ReadAllText(json)).RootElement.Clone();
    }
#else
    private static readonly string? Demo = null;
    private static Task<JsonElement> DemoRequestAsync(string cmd, JsonObject? args, Action<int, byte[]>? onBinary) => throw new InvalidOperationException();
#endif

    /// <summary>Telefon podłączył się albo rozłączył (wątek sieci).</summary>
    public event Action? ConnectionChanged;

    /// <summary>Bateria i ładowanie prosto z aplikacji na iPhonie (od 0.15.2); null = telefon niepołączony albo starsza wersja.</summary>
    public (int? Level, bool Charging)? Battery { get; private set; }
    public event Action? BatteryChanged;

    private void SetBattery((int?, bool)? battery)
    {
        if (Battery == battery) return;
        Battery = battery;
        BatteryChanged?.Invoke();
    }

    public async Task HandleAsync(WebSocket socket, CancellationToken cancel)
    {
        var session = new Session(socket) { OnBattery = b => SetBattery(b) };
        Session? previous;
        lock (_lock)
        {
            previous = _current;
            _current = session;
        }
        previous?.Abort();
        ConnectionChanged?.Invoke();
        try
        {
            await session.RunAsync(cancel);
        }
        finally
        {
            bool last;
            lock (_lock)
            {
                last = _current == session;
                if (last) _current = null;
            }
            if (last) SetBattery(null);
            session.FailAll();
            ConnectionChanged?.Invoke();
        }
    }

    /// <summary>Pytanie do telefonu. Rzuca <see cref="PhoneLinkException"/> (brak połączenia, odmowa, czas minął).</summary>
    public async Task<JsonElement> RequestAsync(string cmd, JsonObject? args = null, TimeSpan? timeout = null,
        Action<int, byte[]>? onBinary = null, Action<int, int>? onProgress = null, CancellationToken cancel = default)
    {
        if (Demo is not null && _current is null) return await DemoRequestAsync(cmd, args, onBinary);
        var session = _current ?? throw new PhoneLinkException("offline", "Otwórz Tandem na iPhonie.");
        int id = Interlocked.Increment(ref _nextId);
        var message = args ?? new JsonObject();
        message["id"] = id;
        message["cmd"] = cmd;

        var pending = new Pending(onBinary, onProgress);
        session.Pending[id] = pending;
        try
        {
            await session.SendAsync(message.ToJsonString());
            using var timer = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancel);
            try
            {
                return await pending.Done.Task.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested)
            {
                throw new PhoneLinkException("timeout", "iPhone nie odpowiedział. Czy Tandem jest otwarty na telefonie?");
            }
        }
        finally
        {
            session.Pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Zdarzenie bez odpowiedzi, np. {"event":"history"} – telefon odświeża historię schowka i plików.
    /// Starsze wersje na iPhonie je pomijają.
    /// </summary>
    public void Notify(string name, JsonObject? data = null)
    {
        var session = _current;
        if (session is null) return;
        var message = data ?? new JsonObject();
        message["event"] = name;
        var json = message.ToJsonString();
        _ = Task.Run(async () =>
        {
            try { await session.SendAsync(json); }
            catch (PhoneLinkException) { /* telefon się rozłączył */ }
        });
    }

    /// <summary>Koniec parowania: telefon dostaje {"event":"unpaired"} (wraca do ekranu parowania) i traci połączenie.</summary>
    public async Task UnpairAsync()
    {
        var session = _current;
        if (session is null) return;
        try
        {
            await session.SendAsync("{\"event\":\"unpaired\"}").WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(500); // przerwane połączenie mogłoby zgubić wiadomość, która jeszcze nie dotarła
        }
        catch (Exception ex) when (ex is PhoneLinkException or TimeoutException) { /* telefon i tak już się rozłączył */ }
        session.Abort();
    }

    private sealed class Pending(Action<int, byte[]>? onBinary, Action<int, int>? onProgress)
    {
        public readonly TaskCompletionSource<JsonElement> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Action<int, byte[]>? OnBinary = onBinary;
        public readonly Action<int, int>? OnProgress = onProgress;
    }

    private sealed class Session(WebSocket socket)
    {
        public readonly ConcurrentDictionary<int, Pending> Pending = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly CancellationTokenSource _abort = new();
        public Action<(int?, bool)>? OnBattery { get; init; }

        public async Task RunAsync(CancellationToken cancel)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _abort.Token);
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            _ = PingAsync(linked.Token);
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var result = await socket.ReceiveAsync(buffer, linked.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;

                    var data = message.ToArray();
                    message.SetLength(0);
                    if (result.MessageType == WebSocketMessageType.Binary) HandleBinary(data);
                    else HandleText(Encoding.UTF8.GetString(data));
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally { _abort.Cancel(); }
        }

        /// <summary>Tandem na iPhonie jest w tle ({"type":"state","background":true}).</summary>
        private volatile bool _background;

        /// <summary>
        /// {"event":"ping"} podtrzymuje połączenie i wykrywa jego zerwanie: co 5 s przy otwartej aplikacji, co minutę w tle –
        /// każdy sygnał wybudza Wi-Fi w telefonie. Starsze wersje na iPhonie pomijają to zdarzenie i nie zgłaszają tła.
        /// </summary>
        private async Task PingAsync(CancellationToken cancel)
        {
            try
            {
                var last = Environment.TickCount64;
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancel);
                    if (_background && Environment.TickCount64 - last < 60_000) continue;
                    last = Environment.TickCount64;
                    await SendAsync("{\"event\":\"ping\"}");
                }
            }
            catch (OperationCanceledException) { }
            catch (PhoneLinkException) { /* telefon się rozłączył */ }
        }

        private void HandleBinary(byte[] data)
        {
            if (data.Length < 9 || data[0] != 2) return;
            int id = BitConverter.ToInt32(data, 1);
            int index = BitConverter.ToInt32(data, 5);
            if (Pending.TryGetValue(id, out var p)) p.OnBinary?.Invoke(index, data[9..]);
        }

        private void HandleText(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var kind) && kind.GetString() == "state")
                {
                    _background = root.TryGetProperty("background", out var bg) && bg.GetBoolean();
                    if (root.TryGetProperty("charging", out var charging))
                        OnBattery?.Invoke((root.TryGetProperty("battery", out var level) && level.TryGetInt32(out int percent) && percent is >= 0 and <= 100 ? percent : null, charging.GetBoolean()));
                    return;
                }
                if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id)) return;
                if (!Pending.TryGetValue(id, out var p)) return;

                if (root.TryGetProperty("type", out var type) && type.GetString() == "progress")
                {
                    p.OnProgress?.Invoke(root.GetProperty("done").GetInt32(), root.GetProperty("total").GetInt32());
                    return;
                }
                if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                {
                    p.Done.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                }
                else
                {
                    string code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "failed" : "failed";
                    string error = root.TryGetProperty("error", out var e) ? e.GetString() ?? "Błąd na iPhonie." : "Błąd na iPhonie.";
                    p.Done.TrySetException(new PhoneLinkException(code, error));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Nieczytelna wiadomość – pomijamy.
            }
        }

        public async Task SendAsync(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync();
            try
            {
                if (socket.State != WebSocketState.Open)
                    throw new PhoneLinkException("offline", "Otwórz Tandem na iPhonie.");
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                throw new PhoneLinkException("offline", "Otwórz Tandem na iPhonie.");
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Abort()
        {
            try { _abort.Cancel(); } catch { }
        }

        public void FailAll()
        {
            foreach (var p in Pending.Values)
                p.Done.TrySetException(new PhoneLinkException("offline", "iPhone się rozłączył."));
            Pending.Clear();
        }
    }
}

// ---------------------------------------------------------------- dane z telefonu

public sealed class PhoneAsset
{
    public string Id { get; set; } = "";
    /// <summary>"photo" albo "video".</summary>
    public string Kind { get; set; } = "photo";
    public DateTimeOffset? Date { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Duration { get; set; }
    public bool Favorite { get; set; }
    /// <summary>Live Photo (zdjęcie + krótki film).</summary>
    public bool Live { get; set; }
}

public sealed class PhoneAlbum
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Count { get; set; }
    /// <summary>Album systemowy (Ulubione, Selfie, Zrzuty ekranu…).</summary>
    public bool Smart { get; set; }
    /// <summary>Rodzaj albumu systemowego: favorites, videos, selfies, live, portrait, panoramas, screenshots…</summary>
    public string? Kind { get; set; }
    /// <summary>Zdjęcie na okładkę (id zasobu).</summary>
    public string? CoverId { get; set; }
}

public sealed class PhoneAlbumList
{
    public List<PhoneAlbum> Items { get; set; } = [];
}

/// <summary>Wynik photos.export: jakie pliki powstały dla każdego zasobu.</summary>
public sealed class PhoneExportItem
{
    public string Id { get; set; } = "";
    public List<string> Files { get; set; } = [];
    /// <summary>Live Photo: nazwa zdjęcia i filmu (zapisane bez zmian, PC je łączy).</summary>
    public string? LiveStill { get; set; }
    public string? LiveVideo { get; set; }
    public double StillTime { get; set; }
    public string? Error { get; set; }
}

public sealed class PhoneExportResult
{
    public List<string> Files { get; set; } = [];
    public List<PhoneExportItem> Items { get; set; } = [];
}

public sealed class PhoneAssetPage
{
    public int Total { get; set; }
    public List<PhoneAsset> Items { get; set; } = [];
}

public sealed class PhoneContactValue
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class PhoneContact
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Org { get; set; } = "";
    public string? Given { get; set; }
    public string? Middle { get; set; }
    public string? Family { get; set; }
    public string? Nickname { get; set; }
    public string? JobTitle { get; set; }
    public bool HasImage { get; set; }
    public List<PhoneContactValue> Phones { get; set; } = [];
    public List<PhoneContactValue> Emails { get; set; } = [];
}

public sealed class PhoneContactList
{
    public List<PhoneContact> Items { get; set; } = [];
}
