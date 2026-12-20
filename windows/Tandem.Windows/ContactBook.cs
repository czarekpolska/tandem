using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Tandem;

public sealed class BookEntry
{
    public string Name { get; set; } = "";
    public string Number { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>
/// Nazwy i numery z kontaktów iPhone'a zapamiętane na PC – do szukania osób w Wiadomościach, także gdy Tandem na iPhonie
/// jest zamknięty. Plik zaszyfrowany kluczem konta Windows (DPAPI), jak historia SMS-ów. Używać z wątku okna.
/// </summary>
public sealed class ContactBook
{
    private static readonly byte[] Entropy = "Tandem contacts v1"u8.ToArray();
    private readonly string _path;
    private List<(BookEntry Entry, string Search, string Digits)> _index = [];
    private Dictionary<string, string> _names = [];

    /// <summary>Wczytane z iPhone'a od startu programu (inaczej: z pliku albo wcale).</summary>
    public bool Fresh { get; private set; }
    public int Count => _index.Count;
    /// <summary>Rośnie przy każdej zmianie listy.</summary>
    public int Version { get; private set; }

    public ContactBook(string? path = null)
    {
        _path = path ?? Path.Combine(Config.Folder, "contacts.dat");
        try
        {
            if (File.Exists(_path))
                Index(JsonSerializer.Deserialize<List<BookEntry>>(
                    ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            // Uszkodzony albo z innego konta – lista wczyta się z iPhone'a od nowa.
        }
    }

    /// <summary>Zastępuje listę świeżą z iPhone'a. Osoba z kilkoma numerami ma kilka wpisów.</summary>
    public void Update(IEnumerable<PhoneContact> contacts)
    {
        var entries = contacts.SelectMany(c =>
        {
            var name = ContactNames.Display(c);
            return c.Phones.Where(p => MessageStore.CanReply(p.Value)).DistinctBy(p => MessageStore.Key(p.Value))
                .Select(p => new BookEntry { Name = name, Number = p.Value.Trim(), Label = ContactNames.Label(p.Label, false) });
        }).OrderBy(e => e.Name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("pl-PL"), ignoreCase: true)).ToList();
        Index(entries);
        Fresh = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(_path, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(entries), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Lista działa dalej z pamięci.
        }
    }

    /// <summary>Rozparowany iPhone – jego kontakty nie zostają na PC.</summary>
    public void Clear()
    {
        Index([]);
        Fresh = false;
        try { File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Index(List<BookEntry> entries)
    {
        _index = entries.Select(e => (e, ContactsPage.Fold(e.Name), Digits(e.Number))).ToList();
        Version++;
        _names = entries.GroupBy(e => MessageStore.Key(e.Number)).ToDictionary(g => g.Key, g => g.First().Name);
    }

    public string? NameOf(string address) => _names.GetValueOrDefault(MessageStore.Key(address));

    /// <summary>Osoby pasujące do nazwy (każde słowo, bez polskich znaków) albo fragmentu numeru. Puste = wszystkie.</summary>
    public IEnumerable<BookEntry> Find(string query) => _index.Where(x => Matches(query, x.Search, x.Digits)).Select(x => x.Entry);

    /// <summary>folded = nazwa po <see cref="ContactsPage.Fold"/>, digits = same cyfry numeru.</summary>
    public static bool Matches(string query, string folded, string digits)
    {
        var words = ContactsPage.Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.All(folded.Contains)) return true;
        var number = Digits(query);
        if (number.Length < 3 || query.Any(char.IsLetter)) return false;
        // „+48 500…” i „500…” to ten sam numer, niezależnie od tego, jak zapisano go w kontaktach.
        return digits.Contains(number) || (number.Length >= 9 && digits.EndsWith(number[^9..]));
    }

    public static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));
}
