using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace Tandem.Bluetooth;

/// <summary>Wiadomość odczytana z iPhone'a. Subject = skrót z listy (do rozpoznawania), Text = pełna treść.</summary>
public sealed record MapMessage(DateTimeOffset At, string Address, string Name, string Subject, string Text, bool Outgoing, bool Read);

/// <summary>Nie udało się odczytać albo wysłać. MaybeSent = połączenie zerwało się w trakcie wysyłania i nie wiadomo, czy SMS wyszedł.</summary>
public sealed class PhoneMessagesException(string message, bool maybeSent = false) : Exception(message)
{
    public bool MaybeSent { get; } = maybeSent;
}

/// <summary>
/// SMS-y z iPhone'a przez zwykły Bluetooth (profil MAP – ten sam, z którego korzystają samochody).
/// iPhone oddaje tylko najnowsze wiadomości, a wysłanych prawie wcale, dlatego historię trzyma MessageStore.
/// Połączenie otwieramy na żądanie (potrafi złapać dopiero za którymś razem) i zamykamy po chwili bezczynności.
/// </summary>
public sealed class PhoneMessages
{
    private const uint MessageService = 0x1132;
    private static readonly TimeSpan IdleTime = TimeSpan.FromSeconds(40);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Timer _idle;
    private Session? _session;

    public PhoneMessages() => _idle = new Timer(_ => _ = CloseIdleAsync());

    /// <summary>Najnowsze wiadomości. isKnown pomija pobieranie pełnej treści tych, które już mamy.</summary>
    public Task<List<MapMessage>> ReadAsync(Func<MapMessage, bool> isKnown) => Task.Run(() => LockedAsync(async () =>
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var session = _session ??= await Session.OpenAsync();
                var result = await session.ListAsync("inbox", outgoing: false, isKnown);
                result.AddRange(await session.ListAsync("sent", outgoing: true, isKnown));
                return result;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                Drop();
                if (attempt > 0) throw new PhoneMessagesException("iPhone przerwał połączenie. Spróbuj ponownie.");
            }
        }
    }));

    /// <summary>Wysyła SMS. Ponawiamy tylko łączenie – nigdy samego wysłania, żeby wiadomość nie poszła dwa razy.</summary>
    public Task SendAsync(string number, string text) => Task.Run(() => LockedAsync(async () =>
    {
        try
        {
            if (_session is { } open && !await open.IsAliveAsync()) Drop();
            _session ??= await Session.OpenAsync();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Drop();
            throw new PhoneMessagesException("iPhone przerwał połączenie. SMS nie został wysłany.");
        }

        try
        {
            byte code = await _session.SendAsync(number, text);
            if (code != Session.Ok) throw new PhoneMessagesException($"iPhone odrzucił wiadomość (0x{code:X2}).");
            return true;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            Drop();
            throw new PhoneMessagesException("Połączenie zerwało się w trakcie wysyłania. Sprawdź na iPhonie, czy SMS wyszedł.", maybeSent: true);
        }
    }));

    public void Close() => _ = CloseIdleAsync();

    private async Task<T> LockedAsync<T>(Func<Task<T>> work)
    {
        await _lock.WaitAsync();
        try
        {
            _idle.Change(Timeout.Infinite, Timeout.Infinite);
            return await work();
        }
        finally
        {
            _idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
            _lock.Release();
        }
    }

    private async Task CloseIdleAsync()
    {
        await _lock.WaitAsync();
        try { Drop(); }
        finally { _lock.Release(); }
    }

    private void Drop()
    {
        _session?.Dispose();
        _session = null;
    }

    private static bool IsConnectionError(Exception ex) =>
        ex is COMException or IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or InvalidDataException;

    // ---------------------------------------------------------------- treść wiadomości (bez połączenia – do testów)

    /// <summary>Wiadomość w formacie bMessage, jakiego oczekuje iPhone.</summary>
    public static string BuildMessage(string number, string text)
    {
        // Linia „END:MSG” w treści zakończyłaby wiadomość za wcześnie – standard każe ją poprzedzić ukośnikiem.
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => Regex.IsMatch(l, "^/*(BEGIN|END):MSG") ? "/" + l : l);
        var body = "BEGIN:MSG\r\n" + string.Join("\r\n", lines) + "\r\nEND:MSG\r\n";
        return "BEGIN:BMSG\r\nVERSION:1.0\r\nSTATUS:UNREAD\r\nTYPE:SMS_GSM\r\nFOLDER:telecom/msg/outbox\r\nBEGIN:BENV\r\n"
            + $"BEGIN:VCARD\r\nVERSION:2.1\r\nN:;\r\nTEL:{CleanNumber(number)}\r\nEND:VCARD\r\n"
            + $"BEGIN:BBODY\r\nCHARSET:UTF-8\r\nLENGTH:{Encoding.UTF8.GetByteCount(body)}\r\n{body}END:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n";
    }

    public static string CleanNumber(string number) => Regex.Replace(number, "[^0-9+*#]", "");

    /// <summary>Sama treść z bMessage (null = nie ma jej w odpowiedzi).</summary>
    public static string? ParseBody(string message)
    {
        var match = Regex.Match(message, "BEGIN:MSG\r?\n(.*?)\r?\nEND:MSG", RegexOptions.Singleline);
        if (!match.Success) return null;
        var lines = match.Groups[1].Value.ReplaceLineEndings("\n").Split('\n')
            .Select(l => Regex.IsMatch(l, "^/+(BEGIN|END):MSG") ? l[1..] : l);
        return string.Join("\n", lines).Trim();
    }

    /// <summary>Lista wiadomości z iPhone'a: (uchwyt do pobrania treści, dane).</summary>
    public static List<(string Handle, MapMessage Message)> ParseList(string xml, bool outgoing)
    {
        var result = new List<(string, MapMessage)>();
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml.TrimEnd('\0')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex) { throw new InvalidDataException("Niepoprawna lista wiadomości", ex); }

        foreach (var m in doc.Descendants("msg"))
        {
            string Get(string name) => (string?)m.Attribute(name) ?? "";
            NoteListInfo(m, outgoing);
            var stamp = Get("datetime");
            if (stamp.Length < 15 || !DateTime.TryParseExact(stamp[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var at)) continue;
            var side = outgoing ? "recipient" : "sender";
            var address = Get(side + "_addressing").Trim();
            var name = Get(side + "_name").Trim();
            if (address.Length == 0) address = name;
            if (address.Length == 0) continue;
            var subject = Get("subject");
            result.Add((Get("handle"), new MapMessage(at, address, name, subject, subject, outgoing, outgoing || Get("read") == "yes")));
        }
        return result;
    }

    // ---------------------------------------------------------------- rozpoznanie: czy iPhone odróżnia iMessage od SMS-a

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ListInfo = new();

    /// <summary>Liczy same typy wiadomości i nazwy pól, jakie podaje iPhone – bez treści, numerów i nazwisk.</summary>
    private static void NoteListInfo(XElement message, bool outgoing)
    {
        var side = outgoing ? "wysłane" : "odebrane";
        ListInfo.AddOrUpdate($"{side}: typ {(string?)message.Attribute("type") ?? "(brak)"}", 1, (_, n) => n + 1);
        foreach (var a in message.Attributes()) ListInfo.TryAdd($"{side}: pole {a.Name.LocalName}", 1);
    }

    /// <summary>Zapisuje policzone typy do %APPDATA%\Tandem\message-types.txt (podstawa decyzji o niebieskich dymkach).</summary>
    public static void SaveListInfo()
    {
        try { File.WriteAllLines(Path.Combine(Config.Folder, "message-types.txt"), ListInfo.OrderBy(p => p.Key).Select(p => $"{p.Key} = {p.Value}")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ListInfo.Clear();
    }

    // ---------------------------------------------------------------- połączenie (OBEX)

    private sealed class Session : IDisposable
    {
        public const byte Ok = 0xA0;
        private const byte Continue = 0x90, Forbidden = 0xC3, Unauthorized = 0xC1;
        private const byte HName = 0x01, HType = 0x42, HBody = 0x48, HEndOfBody = 0x49, HApp = 0x4C, HTarget = 0x46, HConnection = 0xCB;
        private static readonly byte[] Target = Convert.FromHexString("BB582B40420C11DBB0DE0800200C9A66");

        private readonly StreamSocket _socket;
        private readonly RfcommDeviceService _service;
        private readonly DataWriter _writer;
        private readonly DataReader _reader;
        private byte[] _connection = [];
        private int _maxPacket = 1024;

        private Session(StreamSocket socket, RfcommDeviceService service)
        {
            (_socket, _service) = (socket, service);
            _writer = new DataWriter(socket.OutputStream);
            _reader = new DataReader(socket.InputStream);
        }

        public static async Task<Session> OpenAsync()
        {
            if (await BluetoothAdapter.GetDefaultAsync() is null)
                throw new PhoneMessagesException("Bluetooth nie działa. Włącz go w Windowsie albo uruchom komputer ponownie.");
            using var phone = await FindPhoneAsync()
                ?? throw new PhoneMessagesException("Najpierw połącz iPhone'a: Ustawienia → Powiadomienia iPhone'a → Połącz.");

            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (attempt > 0) await Task.Delay(2500);
                var found = await phone.GetRfcommServicesForIdAsync(RfcommServiceId.FromShortId(MessageService), BluetoothCacheMode.Uncached);
                if (found.Services.Count == 0) continue;
                var service = found.Services[0];
                var socket = new StreamSocket();
                try
                {
                    await service.RequestAccessAsync();
                    await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (Exception ex) when (IsConnectionError(ex))
                {
                    socket.Dispose();
                    service.Dispose();
                    continue;
                }

                var session = new Session(socket, service);
                try
                {
                    await session.ConnectAsync();
                    return session;
                }
                catch (Exception ex)
                {
                    session.Dispose();
                    if (!IsConnectionError(ex)) throw;
                }
            }
            throw new PhoneMessagesException("iPhone nie odpowiada. Sprawdź, czy ma włączony Bluetooth i jest blisko komputera.");
        }

        private static async Task<BluetoothDevice?> FindPhoneAsync()
        {
            var devices = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
            foreach (var info in devices.OrderByDescending(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)))
            {
                var device = await BluetoothDevice.FromIdAsync(info.Id);
                if (device?.ClassOfDevice.MajorClass == BluetoothMajorClass.Phone) return device;
                device?.Dispose();
            }
            return null;
        }

        private async Task ConnectAsync()
        {
            var (code, body) = await AskAsync(0x80, [0x10, 0x00, 0x10, 0x00], Header(HTarget, Target),
                Header(HApp, [0x29, 4, 0x00, 0x00, 0x02, 0x7F]));
            if (code is Forbidden or Unauthorized)
                throw new PhoneMessagesException("iPhone nie udostępnia wiadomości. Włącz na nim: Ustawienia → Bluetooth → ⓘ przy tym komputerze → Pokazuj powiadomienia.");
            if (code != Ok || body.Length < 4) throw new InvalidDataException($"OBEX 0x{code:X2}");
            _maxPacket = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2)), 255, 4096);
            if (ParseHeaders(body.AsSpan(4)).TryGetValue(HConnection, out var id)) _connection = [HConnection, .. id[0]];

            foreach (var folder in new[] { "", "telecom", "msg" })
                if ((await AskAsync(0x85, [0x02, 0x00], _connection, NameHeader(folder))).Code != Ok)
                    throw new InvalidDataException("Brak folderu " + folder);
        }

        public async Task<bool> IsAliveAsync()
        {
            try { return (await GetAsync("x-obex/folder-listing", "", [0x01, 2, 0, 1])).Code == Ok; }
            catch (Exception ex) when (IsConnectionError(ex)) { return false; }
        }

        public async Task<List<MapMessage>> ListAsync(string folder, bool outgoing, Func<MapMessage, bool> isKnown)
        {
            var (code, xml) = await GetAsync("x-bt/MAP-msg-listing", folder, [0x01, 2, 0x01, 0x00]); // najwyżej 256
            if (code != Ok) return [];
            var result = new List<MapMessage>();
            foreach (var (handle, message) in ParseList(xml, outgoing))
            {
                if (handle.Length == 0 || isKnown(message))
                {
                    result.Add(message);
                    continue;
                }
                var (status, raw) = await GetAsync("x-bt/message", handle, [0x0A, 1, 0, 0x14, 1, 1]); // bez załączników, UTF-8
                result.Add(status == Ok && ParseBody(raw) is { Length: > 0 } full ? message with { Text = full } : message);
            }
            return result;
        }

        public async Task<byte> SendAsync(string number, string text)
        {
            var data = Encoding.UTF8.GetBytes(BuildMessage(number, text));
            int chunk = _maxPacket - 200; // miejsce na nagłówki
            byte[][] first = [_connection, Header(HType, [.. Encoding.ASCII.GetBytes("x-bt/message"), 0]), NameHeader("outbox"),
                Header(HApp, [0x0B, 1, 0, 0x0C, 1, 1, 0x14, 1, 1])];
            for (int offset = 0; ; offset += chunk)
            {
                bool last = offset + chunk >= data.Length;
                var part = Header(last ? HEndOfBody : HBody, data[offset..Math.Min(data.Length, offset + chunk)]);
                byte[][] headers = offset == 0 ? [.. first, part] : [_connection, part];
                var (code, _) = await AskAsync((byte)(last ? 0x82 : 0x02), headers);
                if (last || code != Continue) return code;
            }
        }

        private async Task<(byte Code, string Text)> GetAsync(string type, string name, byte[] app)
        {
            var (code, body) = await AskAsync(0x83, _connection, Header(HType, [.. Encoding.ASCII.GetBytes(type), 0]), NameHeader(name), Header(HApp, app));
            using var all = new MemoryStream();
            while (true)
            {
                var headers = ParseHeaders(body);
                foreach (var id in new[] { HBody, HEndOfBody })
                    if (headers.TryGetValue(id, out var parts))
                        foreach (var part in parts) all.Write(part);
                if (all.Length > 4 * 1024 * 1024) throw new InvalidDataException("Za długa odpowiedź");
                if (code != Continue) return (code, Encoding.UTF8.GetString(all.ToArray()));
                (code, body) = await AskAsync(0x83, _connection);
            }
        }

        private async Task<(byte Code, byte[] Body)> AskAsync(byte operation, params byte[][] parts)
        {
            int length = 3 + parts.Sum(p => p.Length);
            _writer.WriteBytes([operation, (byte)(length >> 8), (byte)length, .. parts.SelectMany(p => p)]);
            await _writer.StoreAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            var head = await ReadAsync(3);
            int size = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
            if (size < 3) throw new InvalidDataException("Niepoprawna odpowiedź");
            return (head[0], await ReadAsync((uint)(size - 3)));
        }

        private async Task<byte[]> ReadAsync(uint count)
        {
            while (_reader.UnconsumedBufferLength < count)
                if (await _reader.LoadAsync(count - _reader.UnconsumedBufferLength).AsTask().WaitAsync(TimeSpan.FromSeconds(20)) == 0)
                    throw new IOException("iPhone zamknął połączenie");
            var data = new byte[count];
            _reader.ReadBytes(data);
            return data;
        }

        private static byte[] Header(byte id, byte[] value) => [id, (byte)((value.Length + 3) >> 8), (byte)(value.Length + 3), .. value];

        private static byte[] NameHeader(string name) =>
            Header(HName, name.Length == 0 ? [] : [.. Encoding.BigEndianUnicode.GetBytes(name), 0, 0]);

        private static Dictionary<byte, List<byte[]>> ParseHeaders(ReadOnlySpan<byte> data)
        {
            var headers = new Dictionary<byte, List<byte[]>>();
            while (data.Length > 0)
            {
                byte id = data[0];
                int start = 1, size = (id >> 6) switch { 2 => 2, 3 => 5, _ => 0 };
                if (size == 0)
                {
                    if (data.Length < 3) throw new InvalidDataException("Ucięty nagłówek");
                    (start, size) = (3, BinaryPrimitives.ReadUInt16BigEndian(data[1..]));
                }
                if (size < start || size > data.Length) throw new InvalidDataException("Ucięty nagłówek");
                if (!headers.TryGetValue(id, out var list)) headers[id] = list = [];
                list.Add(data[start..size].ToArray());
                data = data[size..];
            }
            return headers;
        }

        public void Dispose()
        {
            _writer.Dispose();
            _reader.Dispose();
            _socket.Dispose();
            _service.Dispose();
        }
    }
}
