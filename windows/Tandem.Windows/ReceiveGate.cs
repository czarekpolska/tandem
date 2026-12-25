using System.Collections.Concurrent;

namespace Tandem;

/// <summary>Co iPhone chce wysłać.</summary>
public sealed record ReceiveRequest(IReadOnlyList<string> Names, int Count, long Size);

/// <summary>
/// „Pytaj, zanim przyjmiesz plik” (Ustawienia → Pliki i zdjęcia): iPhone najpierw pyta o całą paczkę, a dopiero po
/// „Przyjmij” na komputerze wysyła pliki z jednorazową przepustką. Pliki zamówione na PC (galeria) pytania nie potrzebują.
/// </summary>
public sealed class ReceiveGate
{
    /// <summary>Krócej niż minuta, po której iPhone sam przestaje czekać na odpowiedź.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(50);

    private sealed class Pass { public int Left; public DateTime Until; }

    private readonly ConcurrentDictionary<string, Pass> _passes = new();
    private readonly SemaphoreSlim _one = new(1, 1); // jedno pytanie na raz

    /// <summary>Pokazuje pytanie: true = przyjmij, false = odrzuć, null = nikt nie odpowiedział.</summary>
    public Func<ReceiveRequest, CancellationToken, Task<bool?>>? Ask { get; set; }

    public async Task<bool?> AskAsync(ReceiveRequest request, CancellationToken cancel)
    {
        if (Ask is not { } ask) return null;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timer.CancelAfter(Patience);
        try
        {
            await _one.WaitAsync(timer.Token);
            try { return await ask(request, timer.Token); }
            finally { _one.Release(); }
        }
        catch (OperationCanceledException) { return null; }
    }

    public string Issue(int files)
    {
        foreach (var (key, pass) in _passes)
            if (pass.Until < DateTime.UtcNow) _passes.TryRemove(key, out _);
        var ticket = Config.NewToken();
        _passes[ticket] = new Pass { Left = files, Until = DateTime.UtcNow.AddHours(6) }; // duże filmy potrafią iść długo
        return ticket;
    }

    /// <summary>Zużywa jedno miejsce na plik.</summary>
    public bool Use(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || !_passes.TryGetValue(ticket, out var pass) || pass.Until < DateTime.UtcNow) return false;
        if (Interlocked.Decrement(ref pass.Left) >= 0) return true;
        _passes.TryRemove(ticket, out _);
        return false;
    }
}
