using System.IO;
using System.Text.Json;

namespace Tandem;

/// <summary>Jeden wpis historii schowka.</summary>
public sealed class ClipboardEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    /// <summary>"pc" albo "phone" – skąd tekst przyszedł.</summary>
    public string Source { get; set; } = "pc";
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public bool Pinned { get; set; }
    /// <summary>Tekst z PC, który iPhone już pobrał.</summary>
    public bool OnPhone { get; set; }
}

/// <summary>Jeden wpis historii plików.</summary>
public sealed class TransferEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>"in" = z iPhone'a na PC, "out" = z PC na iPhone'a.</summary>
    public string Direction { get; set; } = "in";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    /// <summary>Dla "out": id w kolejce (outbox) i czy iPhone już pobrał plik.</summary>
    public string? OutboxId { get; set; }
    public bool Delivered { get; set; }
    /// <summary>Dla "out": odrzucony na iPhonie bez pobierania.</summary>
    public bool Dismissed { get; set; }
}

/// <summary>
/// Lista zapisywana w %APPDATA%\Tandem\&lt;plik&gt;.json. Bezpieczna wątkowo; Changed woła się z wątku,
/// który zmienił listę (UI przełącza się sam przez Dispatcher).
/// </summary>
public abstract class JsonHistory<T> where T : class
{
    protected readonly object Lock = new();
    protected readonly List<T> Items;
    private readonly string _file;

    public event Action? Changed;

    protected JsonHistory(string fileName)
    {
        _file = System.IO.Path.Combine(Config.Folder, fileName);
        try
        {
            Items = File.Exists(_file) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(_file)) ?? [] : [];
        }
        catch
        {
            Items = [];
        }
    }

    public List<T> Snapshot()
    {
        lock (Lock) return [.. Items];
    }

    /// <summary>Zmienia listę pod blokadą, zapisuje plik i powiadamia okno.</summary>
    protected void Mutate(Action<List<T>> change)
    {
        lock (Lock)
        {
            change(Items);
            try
            {
                Directory.CreateDirectory(Config.Folder);
                File.WriteAllText(_file, JsonSerializer.Serialize(Items));
            }
            catch { /* historia to dodatek – błąd zapisu nie może zatrzymać przesyłania */ }
        }
        Changed?.Invoke();
    }
}

/// <summary>Wspólna historia schowka: teksty z iPhone'a i (gdy udostępnianie jest włączone) skopiowane na PC.</summary>
public sealed class ClipboardHistory() : JsonHistory<ClipboardEntry>("clipboard-history.json")
{
    private const int MaxUnpinned = 100;

    public void Add(string text, string source, string? id = null)
    {
        Mutate(items =>
        {
            // Ten sam tekst wraca na górę zamiast się dublować.
            var same = items.FirstOrDefault(e => e.Text == text);
            bool pinned = same?.Pinned ?? false;
            if (same is not null) items.Remove(same);
            items.Insert(0, new ClipboardEntry { Id = id ?? Guid.NewGuid().ToString("N"), Text = text, Source = source, Pinned = pinned });
            var unpinned = items.Where(e => !e.Pinned).Skip(MaxUnpinned).ToList();
            foreach (var e in unpinned) items.Remove(e);
        });
    }

    public void MarkOnPhone(string id)
    {
        // iPhone pyta o schowek przy każdym otwarciu – zapis tylko przy pierwszym pobraniu.
        lock (Lock) if (!Items.Any(e => e.Id == id && !e.OnPhone)) return;
        Mutate(items =>
        {
            if (items.FirstOrDefault(e => e.Id == id) is { } e) e.OnPhone = true;
        });
    }

    public void TogglePin(string id) => Mutate(items =>
    {
        if (items.FirstOrDefault(e => e.Id == id) is { } e) e.Pinned = !e.Pinned;
    });

    public void Remove(string id) => Mutate(items => items.RemoveAll(e => e.Id == id));

    /// <summary>Czyści historię, przypięte zostają.</summary>
    public void ClearUnpinned() => Mutate(items => items.RemoveAll(e => !e.Pinned));
}

/// <summary>Historia plików w obie strony.</summary>
public sealed class TransferHistory() : JsonHistory<TransferEntry>("transfers.json")
{
    private const int Max = 300;

    public void AddReceived(string path) => Mutate(items =>
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }
        items.Insert(0, new TransferEntry { Direction = "in", Name = System.IO.Path.GetFileName(path), Path = path, Size = size });
        Trim(items);
    });

    public void AddSent(IEnumerable<OutboxItem> sent) => Mutate(items =>
    {
        foreach (var o in sent)
            items.Insert(0, new TransferEntry { Direction = "out", Name = o.Name, Path = o.Path, Size = o.Size, OutboxId = o.Id });
        Trim(items);
    });

    public void MarkDelivered(string outboxId, bool downloaded) => Mutate(items =>
    {
        foreach (var e in items.Where(e => e.OutboxId == outboxId))
        {
            e.Delivered = downloaded;
            e.Dismissed = !downloaded;
        }
    });

    public void Remove(string id) => Mutate(items => items.RemoveAll(e => e.Id == id));

    public void Clear() => Mutate(items => items.Clear());

    private static void Trim(List<TransferEntry> items)
    {
        if (items.Count > Max) items.RemoveRange(Max, items.Count - Max);
    }
}
