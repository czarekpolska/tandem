using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Tandem.Bluetooth;

namespace Tandem;

public static class MessageStatus
{
    public const string Sending = "sending", Failed = "failed", Unknown = "unknown";
}

public sealed class StoredMessage
{
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public bool Outgoing { get; set; }
    public bool Unread { get; set; }
    /// <summary>null = odebrana albo wysłana; inaczej <see cref="MessageStatus"/>.</summary>
    public string? Status { get; set; }
}

/// <summary>
/// Historia SMS-ów na PC (iPhone oddaje tylko najnowsze). Plik jest zaszyfrowany kluczem konta Windows (DPAPI),
/// bo w SMS-ach bywają kody do banku. Używać z wątku okna.
/// </summary>
public sealed class MessageStore
{
    private const int MaxMessages = 2000;
    private static readonly byte[] Entropy = "Tandem messages v1"u8.ToArray();
    private readonly string _path;

    public List<StoredMessage> Messages { get; private set; } = [];

    public MessageStore(string? path = null)
    {
        _path = path ?? Path.Combine(Config.Folder, "messages.dat");
        try
        {
            if (File.Exists(_path))
                Messages = JsonSerializer.Deserialize<List<StoredMessage>>(
                    ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            // Uszkodzony albo z innego konta – zaczynamy od nowa, iPhone odda najnowsze.
        }
        // Tandem zamknięto w trakcie wysyłania.
        foreach (var m in Messages.Where(m => m.Status == MessageStatus.Sending)) m.Status = MessageStatus.Unknown;
    }

    public int UnreadCount => Messages.Count(m => m.Unread);

    /// <summary>Wspólny klucz rozmowy: „+48 123 456 789” i „123456789” to ten sam numer, a nadawcy bez numeru mają samą nazwę.</summary>
    public static string Key(string address)
    {
        var digits = string.Concat(address.Where(char.IsAsciiDigit));
        if (address.Any(char.IsLetter) || digits.Length == 0) return address.Trim().ToLowerInvariant();
        return digits.Length > 9 ? digits[^9..] : digits;
    }

    /// <summary>Na nadawców z nazwą zamiast numeru (np. bank, kurier) nie da się odpisać.</summary>
    public static bool CanReply(string address) => !address.Any(char.IsLetter) && address.Count(char.IsAsciiDigit) >= 3;

    public static bool Contains(List<StoredMessage> messages, MapMessage m)
    {
        var key = Key(m.Address);
        return messages.Any(s => s.Outgoing == m.Outgoing && s.At == m.At && s.Subject == m.Subject && Key(s.Address) == key);
    }

    /// <summary>Dokłada nowe wiadomości. Zwraca, ile ich było.</summary>
    public int Merge(IEnumerable<MapMessage> incoming)
    {
        int added = 0;
        foreach (var m in incoming)
        {
            if (Contains(Messages, m)) continue;
            var key = Key(m.Address);
            // SMS wysłany z Tandem wraca na liście „wysłane” z iPhone'a.
            if (m.Outgoing && Messages.Any(s => s.Outgoing && s.Subject.Length == 0 && Key(s.Address) == key
                    && s.Text.Trim() == m.Text.Trim() && (s.At - m.At).Duration() < TimeSpan.FromMinutes(10))) continue;
            Messages.Add(new StoredMessage
            {
                Address = m.Address, Name = m.Name, Subject = m.Subject, Text = m.Text, At = m.At, Outgoing = m.Outgoing, Unread = !m.Read,
            });
            added++;
        }
        if (added > 0)
        {
            Messages = Messages.OrderBy(m => m.At).TakeLast(MaxMessages).ToList();
            Save();
        }
        return added;
    }

    public void MarkRead(string key)
    {
        var unread = Messages.Where(m => m.Unread && Key(m.Address) == key).ToList();
        if (unread.Count == 0) return;
        foreach (var m in unread) m.Unread = false;
        Save();
    }

    public void Clear()
    {
        Messages = [];
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(_path, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(Messages), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Dysk pełny albo plik zajęty – historia zostaje w pamięci do następnego zapisu.
        }
    }
}
