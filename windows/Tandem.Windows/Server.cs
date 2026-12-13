using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tandem;

public record HelloRequest(string DeviceName);
public record HelloResponse(string PcName, string Version);
public record ClipboardPush(string Text);
public record LocalSendRequest(List<string> Paths);

/// <summary>Serwer HTTP w sieci lokalnej. iPhone jest klientem, PC jest "bazą".</summary>
public sealed class Server(Config config, ClipboardService clipboard, Outbox outbox, Dispatcher ui)
{
    public const string TokenHeader = "X-Tandem-Token";
    public const string FilenameHeader = "X-Tandem-Filename";
    /// <summary>"1" = plik zamówiony z okna PC (galeria) – bez dymka z powiadomieniem.</summary>
    public const string QuietHeader = "X-Tandem-Quiet";

    private WebApplication? _app;

    /// <summary>Obsługa strumienia z kamery iPhone'a (WebSocket /api/camera).</summary>
    public Func<System.Net.WebSockets.WebSocket, CancellationToken, Task>? CameraHandler { get; set; }

    /// <summary>Telefon się przywitał (nazwa urządzenia). Wywoływane z wątku serwera.</summary>
    public event Action<string>? DeviceHello;

    /// <summary>Zapisano plik z telefonu (pełna ścieżka, true = bez powiadomienia). Wywoływane z wątku serwera.</summary>
    public event Action<string, bool>? FileReceived;

    /// <summary>Stałe połączenie z aplikacją na iPhonie (WebSocket /api/link) – galeria, kontakty.</summary>
    public Func<System.Net.WebSockets.WebSocket, CancellationToken, Task>? LinkHandler { get; set; }

    /// <summary>iPhone pobrał schowek PC (id wpisu). Wątek serwera.</summary>
    public event Action<string>? ClipboardFetched;

    /// <summary>iPhone zdjął plik z kolejki: (id w outbox, true = najpierw go pobrał, false = odrzucił). Wątek serwera.</summary>
    public event Action<string, bool>? OutboxDelivered;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _downloaded = new();

    /// <summary>Drugie uruchomienie Tandem (np. "Wyślij do → iPhone") przekazało pliki. Wątek serwera.</summary>
    public event Action<List<OutboxItem>>? OutboxAdded;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");
        // Duże filmy z telefonu: bez limitu rozmiaru (plik i tak leci strumieniowo na dysk).
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);

        var app = builder.Build();

        // Każde zapytanie musi mieć poprawny klucz z kodu QR.
        app.Use(async (ctx, next) =>
        {
            if (!IsAuthorized(ctx.Request))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next();
        });

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5) });

        app.MapGet("/api/ping", () => Results.Ok());

        // --- Kamera: iPhone nadaje klatki H.264, PC odsyła start/stop ---
        app.Map("/api/camera", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || CameraHandler is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await CameraHandler(socket, ctx.RequestAborted);
        });

        app.Map("/api/link", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || LinkHandler is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await LinkHandler(socket, ctx.RequestAborted);
        });

        app.MapPost("/api/hello", (HelloRequest req) =>
        {
            DeviceHello?.Invoke(string.IsNullOrWhiteSpace(req.DeviceName) ? "iPhone" : req.DeviceName);
            return new HelloResponse(Environment.MachineName, typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "0");
        });

        // --- Schowek ---

        // PC -> telefon. 204 = nic do pobrania (pusto albo udostępnianie wyłączone).
        app.MapGet("/api/clipboard", () =>
        {
            if (!config.ShareClipboard || clipboard.Current is not { } item) return Results.NoContent();
            ClipboardFetched?.Invoke(item.Id);
            return Results.Ok(item);
        });

        // Telefon -> PC.
        app.MapPost("/api/clipboard", async (ClipboardPush push) =>
        {
            if (string.IsNullOrEmpty(push.Text)) return Results.BadRequest();
            await ui.InvokeAsync(() => clipboard.SetFromPhone(push.Text));
            return Results.Ok();
        });

        // --- Pliki telefon -> PC ---
        // Treść żądania = surowe bajty pliku, nazwa w nagłówku X-Tandem-Filename (zakodowana jak w URL).
        app.MapPost("/api/files", async (HttpContext ctx) =>
        {
            var rawName = ctx.Request.Headers[FilenameHeader].ToString();
            var name = FileNames.Sanitize(Uri.UnescapeDataString(rawName));
            var folder = config.EffectiveReceiveFolder;
            Directory.CreateDirectory(folder);

            var (target, part) = FileNames.ReserveUnique(folder, name);
            var partPath = target + FileNames.PartSuffix;
            try
            {
                await using (part)
                {
                    await ctx.Request.Body.CopyToAsync(part, ctx.RequestAborted);
                }
                File.Move(partPath, target);
            }
            catch
            {
                try { File.Delete(partPath); } catch { /* sprzątanie po przerwanym wysyłaniu */ }
                throw;
            }

            if (config.ConvertHeic && HeicConverter.IsHeic(target)
                && await HeicConverter.ConvertAsync(target) is { } jpg)
                target = jpg;

            FileReceived?.Invoke(target, ctx.Request.Headers[QuietHeader] == "1");
            return Results.Ok(new { savedAs = Path.GetFileName(target) });
        });

        // --- Pliki PC -> telefon ---
        app.MapGet("/api/outbox", () =>
            outbox.List().Select(i => new { i.Id, i.Name, i.Size, i.AddedAt }));

        app.MapGet("/api/outbox/{id}", (string id) =>
        {
            var item = outbox.Get(id);
            if (item is null || !File.Exists(item.Path)) return Results.NotFound();
            _downloaded[id] = true;
            return Results.File(item.Path, "application/octet-stream", item.Name, enableRangeProcessing: true);
        });

        app.MapDelete("/api/outbox/{id}", (string id) =>
        {
            if (outbox.Remove(id)) OutboxDelivered?.Invoke(id, _downloaded.TryRemove(id, out _));
            return Results.Ok();
        });

        // Tylko z tego komputera: drugie uruchomienie Tandem przekazuje pliki pierwszemu.
        app.MapPost("/api/local/send", (HttpContext ctx, LocalSendRequest req) =>
        {
            if (ctx.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
                return Results.Forbid();
            var added = outbox.Add(req.Paths ?? []);
            OutboxAdded?.Invoke(added);
            return Results.Ok(new { added = added.Count });
        });

        await app.StartAsync();
        _app = app;
    }

    public async Task StopAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    private bool IsAuthorized(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(TokenHeader, out var provided)) return false;
        var a = Encoding.UTF8.GetBytes(provided.ToString());
        var b = Encoding.UTF8.GetBytes(config.Token);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
