using System.IO;
using System.Text.Json;

namespace Tandem;

/// <summary>Bezpieczne nazwy plików i polska odmiana "plik/pliki/plików".</summary>
public static class FileNames
{
    private static readonly object ReserveLock = new();
    public const string PartSuffix = ".tandem-part";

    /// <summary>Usuwa ścieżki i znaki niedozwolone w Windowsie (nazwa przychodzi z telefonu).</summary>
    public static string Sanitize(string? name)
    {
        name = Path.GetFileName(name ?? "");
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(name)) name = "plik";
        if (name.Length > 180) name = name[..120] + Path.GetExtension(name);
        return name;
    }

    /// <summary>
    /// Rezerwuje wolną nazwę w folderze ("zdjęcie (2).jpg" itd.) i zwraca ścieżkę docelową
    /// oraz ścieżkę pliku tymczasowego, który od razu tworzy (żeby dwa równoległe wysyłania się nie zderzyły).
    /// </summary>
    public static (string Target, FileStream PartStream) ReserveUnique(string folder, string name)
    {
        lock (ReserveLock)
        {
            var baseName = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            for (int i = 1; ; i++)
            {
                var candidate = Path.Combine(folder, i == 1 ? name : $"{baseName} ({i}){ext}");
                if (File.Exists(candidate) || File.Exists(candidate + PartSuffix)) continue;
                var stream = new FileStream(candidate + PartSuffix, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1 << 16, useAsync: true);
                return (candidate, stream);
            }
        }
    }

    /// <summary>Wolna nazwa w folderze ("zdjęcie (2).jpg"), bez tworzenia pliku – dla zapisu w całości od razu.</summary>
    public static string UniquePath(string folder, string name)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            var candidate = Path.Combine(folder, i == 1 ? name : $"{baseName} ({i}){ext}");
            if (!File.Exists(candidate) && !File.Exists(candidate + PartSuffix)) return candidate;
        }
    }

    public static string Count(int n)
    {
        if (n == 1) return "1 plik";
        int lastTwo = n % 100, last = n % 10;
        bool few = last is >= 2 and <= 4 && lastTwo is not (>= 12 and <= 14);
        return few ? $"{n} pliki" : $"{n} plików";
    }
}

/// <summary>Plik czekający na odebranie przez iPhone'a (PC → telefon).</summary>
public sealed class OutboxItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>"photos" = do zapisania w Zdjęciach na iPhonie (z okna Galeria) – nie pokazuje się na liście „Z komputera”.</summary>
    public string? Purpose { get; set; }
    /// <summary>Live Photo: wspólny identyfikator pary i rola ("still" / "video").</summary>
    public string? PairId { get; set; }
    public string? Role { get; set; }
    /// <summary>Live Photo: moment w filmie odpowiadający zdjęciu (sekundy).</summary>
    public double StillTime { get; set; }
    /// <summary>Plik tymczasowy Tandem (np. część rozdzielonego Motion Photo) – usuwany po odebraniu.</summary>
    public bool Temporary { get; set; }
}

/// <summary>
/// "Skrzynka nadawcza" PC → iPhone. Trzyma tylko ścieżki do oryginalnych plików (bez kopiowania),
/// zapisana w %APPDATA%\Tandem\outbox.json, żeby przetrwała restart komputera.
/// </summary>
public sealed class Outbox
{
    private readonly object _lock = new();
    private readonly List<OutboxItem> _items;
    private static string FilePath => System.IO.Path.Combine(Config.Folder, "outbox.json");

    public Outbox()
    {
        try
        {
            _items = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<List<OutboxItem>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch
        {
            _items = [];
        }
        _items.RemoveAll(i => !File.Exists(i.Path));
    }

    /// <summary>Dodaje pliki (foldery i nieistniejące ścieżki pomija). Zwraca dodane wpisy.</summary>
    public List<OutboxItem> Add(IEnumerable<string> paths)
    {
        var added = new List<OutboxItem>();
        lock (_lock)
        {
            foreach (var path in paths)
            {
                if (!File.Exists(path)) continue;
                var full = System.IO.Path.GetFullPath(path);
                if (_items.Any(i => string.Equals(i.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
                var item = new OutboxItem
                {
                    Path = full,
                    Name = System.IO.Path.GetFileName(full),
                    Size = new FileInfo(full).Length,
                };
                _items.Add(item);
                added.Add(item);
            }
            if (added.Count > 0) Save();
        }
        return added;
    }

    /// <summary>Pliki do zapisania w Zdjęciach iPhone'a (z okna Galeria). Nie sprawdza duplikatów.</summary>
    public List<OutboxItem> AddForPhotos(IEnumerable<OutboxItem> items)
    {
        var added = new List<OutboxItem>();
        lock (_lock)
        {
            foreach (var item in items)
            {
                if (!File.Exists(item.Path)) continue;
                item.Purpose = "photos";
                if (item.Size == 0) item.Size = new FileInfo(item.Path).Length;
                if (string.IsNullOrEmpty(item.Name)) item.Name = System.IO.Path.GetFileName(item.Path);
                _items.Add(item);
                added.Add(item);
            }
            if (added.Count > 0) Save();
        }
        return added;
    }

    /// <summary>Lista „Z komputera” na iPhonie (bez plików zamówionych do Zdjęć).</summary>
    public List<OutboxItem> List()
    {
        lock (_lock) return _items.Where(i => i.Purpose != "photos" && File.Exists(i.Path)).ToList();
    }

    public OutboxItem? Get(string id)
    {
        lock (_lock) return _items.FirstOrDefault(i => i.Id == id);
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            _items.Remove(item);
            Save();
            if (item.Temporary)
            {
                try { File.Delete(item.Path); } catch { /* sprzątanie – nie krytyczne */ }
            }
            return true;
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Config.Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(_items));
    }
}
