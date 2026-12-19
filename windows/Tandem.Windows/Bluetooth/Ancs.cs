using System.Buffers.Binary;
using System.Text;

namespace Tandem.Bluetooth;

/// <summary>Powiadomienie z iPhone'a. Uid jest ważny tylko do rozłączenia.</summary>
public sealed record PhoneNotification(uint Uid, string AppId, string AppName, string Title, string Subtitle, string Message,
    bool Silent, bool IncomingCall, string? PositiveLabel, string? NegativeLabel);

/// <summary>
/// Protokół ANCS (Apple Notification Center Service): iOS oddaje powiadomienia sparowanemu urządzeniu Bluetooth.
/// Tu tylko bajty – połączeniem zajmuje się <see cref="PhoneNotifications"/>.
/// </summary>
public static class Ancs
{
    public static readonly Guid Service = new("7905F431-B5CE-4E99-A40F-4B1E122D00D0");
    public static readonly Guid NotificationSource = new("9FBF120D-6301-42D9-8C58-25E699A21DBD");
    public static readonly Guid ControlPoint = new("69D1D8F3-45E1-49A8-9821-9BBDFDAAD9D9");
    public static readonly Guid DataSource = new("22EAC6E9-24D6-4BB5-BE44-B36ACE7C7BFB");

    public enum EventKind : byte { Added = 0, Modified = 1, Removed = 2 }

    public readonly record struct Event(EventKind Kind, byte Flags, byte Category, uint Uid)
    {
        public bool Silent => (Flags & 1) != 0;
        /// <summary>Było na iPhonie, zanim się połączyliśmy – takich nie pokazujemy.</summary>
        public bool PreExisting => (Flags & 4) != 0;
        public bool HasPositive => (Flags & 8) != 0;
        public bool HasNegative => (Flags & 16) != 0;
        public bool IncomingCall => Category == 1;
    }

    private const byte AppIdentifier = 0, Title = 1, Subtitle = 2, Message = 3, Positive = 6, Negative = 7;
    private const int AttributeCount = 6;

    public static Event? ParseEvent(ReadOnlySpan<byte> b) =>
        b.Length < 8 || b[0] > 2 ? null
            : new Event((EventKind)b[0], b[1], b[2], BinaryPrimitives.ReadUInt32LittleEndian(b[4..]));

    /// <summary>Pytanie o treść: aplikacja, tytuł, podtytuł, wiadomość i nazwy przycisków.</summary>
    public static byte[] DetailsRequest(uint uid)
    {
        byte[] request = [0, 0, 0, 0, 0, AppIdentifier, Title, 128, 0, Subtitle, 128, 0, Message, 0, 2, Positive, Negative];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(1), uid);
        return request;
    }

    public static byte[] AppNameRequest(string appId) => [1, .. Encoding.UTF8.GetBytes(appId), 0, 0];

    /// <summary>Przycisk powiadomienia, np. „Odbierz” (positive) albo „Odrzuć”.</summary>
    public static byte[] ActionRequest(uint uid, bool positive)
    {
        byte[] request = [2, 0, 0, 0, 0, (byte)(positive ? 0 : 1)];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(1), uid);
        return request;
    }

    /// <summary>Odpowiedź przychodzi w kawałkach. null = jeszcze niepełna.</summary>
    public static PhoneNotification? ParseDetails(ReadOnlySpan<byte> b, Event e)
    {
        if (b.Length < 5 || b[0] != 0 || BinaryPrimitives.ReadUInt32LittleEndian(b[1..]) != e.Uid) return null;
        var rest = b[5..];
        var values = new Dictionary<byte, string>();
        for (int i = 0; i < AttributeCount; i++)
            if (!ReadAttribute(ref rest, values)) return null;

        string Get(byte id) => values.GetValueOrDefault(id, "");
        return new PhoneNotification(e.Uid, Get(AppIdentifier), "", Get(Title), Get(Subtitle), Get(Message), e.Silent, e.IncomingCall,
            e.HasPositive ? NullIfEmpty(Get(Positive)) : null, e.HasNegative ? NullIfEmpty(Get(Negative)) : null);
    }

    /// <summary>null = odpowiedź jeszcze niepełna.</summary>
    public static string? ParseAppName(ReadOnlySpan<byte> b, string appId)
    {
        var id = Encoding.UTF8.GetBytes(appId);
        if (b.Length < id.Length + 2 || b[0] != 1 || !b.Slice(1, id.Length).SequenceEqual(id)) return null;
        var rest = b[(id.Length + 2)..];
        var values = new Dictionary<byte, string>();
        return ReadAttribute(ref rest, values) ? values.GetValueOrDefault((byte)0, "") : null;
    }

    private static bool ReadAttribute(ref ReadOnlySpan<byte> rest, Dictionary<byte, string> values)
    {
        if (rest.Length < 3) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(rest[1..]);
        if (rest.Length < 3 + length) return false;
        // iOS ucina tekst co do bajtu, więc na końcu może zostać pół znaku.
        values[rest[0]] = Encoding.UTF8.GetString(rest.Slice(3, length)).TrimEnd('\uFFFD').Trim();
        rest = rest[(3 + length)..];
        return true;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
