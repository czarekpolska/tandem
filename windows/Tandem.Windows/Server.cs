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
/// <summary>
/// Tekst z telefonu. Force = „wklej na PC” (zawsze do schowka Windowsa, niezależnie od ustawienia).
/// HistoryOnly = na PC też jest coś nowego, więc tylko do historii – bez nadpisywania schowka.
/// AgeSeconds = ile sekund temu skopiowano (wpis czekał na iPhonie na połączenie); wiek, a nie godzina, bo zegary mogą się różnić.
/// </summary>
public record ClipboardPush(string Text, bool? Force, bool? HistoryOnly = null, double? AgeSeconds = null);
public record LocalSendRequest(List<string> Paths);
public record FilesRequest(List<string>? Names, int Count, long Size);
public record PcSettingsChange(bool? AskBeforeReceive);

/// <summary>Serwer HTTPS w sieci lokalnej. iPhone jest klientem, PC jest "bazą".</summary>
public sealed class Server(Config config, ClipboardService clipboard, Outbox outbox, Dispatcher ui,
    ClipboardHistory clipboardHistory, TransferHistory transferHistory)
{
    public const string TokenHeader = "X-Tandem-Token";
    public const string FilenameHeader = "X-Tandem-Filename";
    /// <summary>"1" = plik zamówiony z okna PC (galeria) – bez dymka z powiadomieniem.</summary>
    public const string QuietHeader = "X-Tandem-Quiet";
    /// <summary>"cache" = plik do pamięci podręcznej (przeciąganie z galerii) – bez historii i bez dymka.</summary>
    public const string StoreHeader = "X-Tandem-Store";
    /// <summary>Przepustka z /api/files/request (gdy PC pyta o zgodę na pliki).</summary>
    public const string TicketHeader = "X-Tandem-Ticket";
    /// <summary>"1" = nie zmieniaj pliku (np. HEIC z Live Photo – PC sam złoży Motion Photo).</summary>
    public const string RawHeader = "X-Tandem-Raw";

    /// <summary>Folder plików zamówionych do przeciągania z galerii.</summary>
    public static string GalleryCacheFolder => Path.Combine(Config.CacheFolder, "Gallery");

    private WebApplication? _app;

    /// <summary>Obsługa strumienia z kamery iPhone'a (WebSocket /api/camera).</summary>
    public Func<System.Net.WebSockets.WebSocket, CancellationToken, Task>? CameraHandler { get; set; }

    /// <summary>Telefon się przywitał (nazwa urządzenia). Wywoływane z wątku serwera.</summary>
    public event Action<string>? DeviceHello;

    /// <summary>Ekran PC na iPhonie (WebSocket /api/pc/screen).</summary>
    public Func<System.Net.WebSockets.WebSocket, CancellationToken, Task>? ScreenHandler { get; set; }

    /// <summary>Zgoda na pliki z iPhone'a.</summary>
    public ReceiveGate Gate { get; } = new();

    /// <summary>iPhone zmienił ustawienie komputera. Wątek serwera.</summary>
    public event Action? SettingsChanged;

    /// <summary>Na iPhonie wybrano „Rozłącz komputer”. Wątek serwera.</summary>
    public event Action? DeviceUnpaired;

    /// <summary>Zapisano plik z telefonu (pełna ścieżka, true = bez powiadomienia). Wywoływane z wątku serwera.</summary>
    public event Action<string, bool>? FileReceived;

    /// <summary>Stałe połączenie z aplikacją na iPhonie (WebSocket /api/link) – galeria, kontakty.</summary>
    public Func<System.Net.WebSockets.WebSocket, CancellationToken, Task>? LinkHandler { get; set; }

    /// <summary>Ostatnie stałe połączenie iPhone'a (galeria albo kamera) przyszło kablem USB.</summary>
    public bool PhoneOverCable { get; private set; }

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
        // Tylko HTTPS: certyfikat komputera (TlsIdentity), którego odcisk iPhone zna z kodu QR.
        var certificate = TlsIdentity.Certificate;
        builder.WebHost.ConfigureKestrel(o =>
        {
            // Duże filmy z telefonu: bez limitu rozmiaru (plik i tak leci strumieniowo na dysk).
            o.Limits.MaxRequestBodySize = null;
            o.ListenAnyIP(config.Port, listen =>
            {
                // HTTP/1.1 jak dotąd: WebSockety (kamera, galeria) i długie wysyłanie plików bez niespodzianek HTTP/2.
                listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listen.UseHttps(certificate);
            });
        });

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

        // iPhone szuka tak komputera w sieci swojego hotspotu; cable = połączenie po USB (od 0.9.11).
        app.MapGet("/api/ping", (HttpContext ctx) => new { cable = NetworkInfo.IsPhoneCable(ctx.Connection.LocalIpAddress) });

        // --- Kamera: iPhone nadaje klatki H.264, PC odsyła start/stop ---
        app.Map("/api/camera", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || CameraHandler is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            PhoneOverCable = NetworkInfo.IsPhoneCable(ctx.Connection.LocalIpAddress);
            await CameraHandler(socket, ctx.RequestAborted);
        });

        app.Map("/api/link", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || LinkHandler is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            // Bez automatycznych sygnałów co 5 s: PhoneLink wysyła własne, rzadkie gdy iPhone jest w tle (bateria).
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = Timeout.InfiniteTimeSpan });
            PhoneOverCable = NetworkInfo.IsPhoneCable(ctx.Connection.LocalIpAddress);
            await LinkHandler(socket, ctx.RequestAborted);
        });

        // --- Ekran PC: obraz monitora na iPhonie, dotyk i klawiatura z powrotem (od 0.12.0) ---
        app.Map("/api/pc/screen", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || ScreenHandler is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!config.PcScreen)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await ScreenHandler(socket, ctx.RequestAborted);
        });

        // Wybór monitora na iPhonie: lista i małe zdjęcia (od 0.13.0).
        app.MapGet("/api/pc/screens", () => config.PcScreen
            ? Results.Ok(PcScreen.DesktopCapture.Monitors().Select(m => new { m.Index, m.Name, m.Width, m.Height, m.Left, m.Top }))
            : Results.StatusCode(StatusCodes.Status403Forbidden));

        app.MapGet("/api/pc/screens/{index:int}/image", (int index) =>
        {
            if (!config.PcScreen) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (PcScreen.DesktopCapture.Monitors().FirstOrDefault(m => m.Index == index) is not { } monitor) return Results.NotFound();
            return PcScreen.MonitorPreview.Take(monitor) is { } jpeg ? Results.Bytes(jpeg, "image/jpeg") : Results.NoContent();
        });

        app.MapPost("/api/hello", (HelloRequest req) =>
        {
            DeviceHello?.Invoke(string.IsNullOrWhiteSpace(req.DeviceName) ? "iPhone" : req.DeviceName);
            return new HelloResponse(Environment.MachineName, typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "0");
        });

        // iPhone kończy parowanie: PC zmienia klucz i pokazuje nowy kod QR (od 0.11.1).
        app.MapPost("/api/unpair", (HttpContext ctx) =>
        {
            // Dopiero po odpowiedzi – zmiana klucza zamyka połączenia tego telefonu.
            ctx.Response.OnCompleted(() => { DeviceUnpaired?.Invoke(); return Task.CompletedTask; });
            return Results.Ok();
        });

        // --- Komputer: karta „Komputer” i przycisk „Zablokuj PC” w aplikacji na iPhonie ---

        app.MapGet("/api/pc/info", () => new
        {
            name = Environment.MachineName,
            user = Environment.UserName,
            version = typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "0",
            os = Environment.OSVersion.VersionString,
            ips = NetworkInfo.LocalIPv4Addresses(),
            port = config.Port,
            uptimeSeconds = Environment.TickCount64 / 1000,
            tandemUptimeSeconds = (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalSeconds,
            screen = ScreenInfo(),
            updateAvailable = Updater.Available?.Version.ToString(),
            pcScreen = config.PcScreen,
            askBeforeReceive = config.AskBeforeReceive,
        });

        // Ustawienie wspólne dla obu urządzeń (na iPhonie: Ustawienia → Pliki).
        app.MapPost("/api/pc/settings", (PcSettingsChange change) =>
        {
            if (change.AskBeforeReceive is { } ask && ask != config.AskBeforeReceive)
            {
                config.AskBeforeReceive = ask;
                config.Save();
                SettingsChanged?.Invoke();
            }
            return Results.Ok();
        });

        app.MapPost("/api/pc/lock", () =>
        {
            // Jak Win+L. Działa z sesji użytkownika (Tandem działa jako zwykły program).
            return LockWorkStation() ? Results.Ok() : Results.Problem("Nie udało się zablokować komputera.");
        });

        // --- Schowek ---

        // PC -> telefon. 204 = nic do pobrania (pusto albo udostępnianie wyłączone).
        app.MapGet("/api/clipboard", () =>
        {
            if (!config.ShareClipboard || clipboard.Current is not { } item) return Results.NoContent();
            ClipboardFetched?.Invoke(item.Id);
            return Results.Ok(item);
        });

        // Telefon -> PC: tekst. Do historii zawsze, do schowka Windowsa wg ustawienia albo gdy telefon wymusza.
        app.MapPost("/api/clipboard", async (ClipboardPush push) =>
        {
            if (string.IsNullOrEmpty(push.Text)) return Results.BadRequest();
            var at = CopiedAt(push.AgeSeconds);
            return await ui.InvokeAsync(() =>
            {
                bool newest = push.AgeSeconds is null || clipboard.IsNewest(at);
                bool apply = newest && push.HistoryOnly != true && (push.Force == true || config.AutoApplyPhoneClipboard);
                clipboard.SetFromPhone(push.Text, apply, at);
                return Results.Ok(new { applied = apply, newest });
            });
        });

        // Telefon -> PC: obraz (surowe bajty PNG/JPEG/HEIC). ?force=1 = wklej na PC, ?age= jak AgeSeconds.
        app.MapPost("/api/clipboard/image", async (HttpContext ctx) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            if (ms.Length == 0 || ms.Length > 50L * 1024 * 1024) return Results.BadRequest();
            double? age = double.TryParse(ctx.Request.Query["age"], System.Globalization.CultureInfo.InvariantCulture, out var a) && double.IsFinite(a) ? a : null;
            var at = CopiedAt(age);
            return await ui.InvokeAsync(() =>
            {
                bool newest = age is null || clipboard.IsNewest(at);
                bool apply = newest && ctx.Request.Query["history"] != "1" && (ctx.Request.Query["force"] == "1" || config.AutoApplyPhoneClipboard);
                return clipboard.SetImageFromPhone(ms.ToArray(), apply, at) ? Results.Ok(new { applied = apply, newest }) : Results.BadRequest();
            });
        });

        // Wspólna historia schowka (telefon pokazuje ją u siebie).
        app.MapGet("/api/clipboard/history", () =>
            clipboardHistory.Snapshot()
                .Where(e => config.ShareClipboard || e.Source == "phone")
                .Select(e => new { e.Id, e.Kind, e.Text, e.Source, e.At, e.Pinned }));

        app.MapGet("/api/clipboard/{id}/image", (string id) =>
        {
            var entry = clipboardHistory.Get(id);
            if (entry?.ImagePath is not { } path || !File.Exists(path)) return Results.NotFound();
            if (entry.Source == "pc" && !config.ShareClipboard) return Results.NotFound();
            return Results.File(path, "image/png");
        });

        app.MapPost("/api/clipboard/{id}/pin", (string id) =>
        {
            clipboardHistory.TogglePin(id);
            return Results.Ok();
        });

        app.MapDelete("/api/clipboard/{id}", (string id) =>
        {
            clipboardHistory.Remove(id);
            return Results.Ok();
        });

        // Telefon: „Wklej na PC” dla wpisu z historii.
        app.MapPost("/api/clipboard/{id}/apply", async (string id) =>
        {
            var entry = clipboardHistory.Get(id);
            if (entry is null) return Results.NotFound();
            bool ok = await ui.InvokeAsync(() =>
            {
                if (entry.ImagePath is { } path) return clipboard.CopyImage(path);
                ClipboardService.Copy(entry.Text);
                return true;
            });
            return ok ? Results.Ok() : Results.NotFound();
        });

        // --- Historia plików (zakładka Aktywność na iPhonie) ---
        app.MapGet("/api/transfers", () =>
            transferHistory.Snapshot().Take(60).Select(e => new
            {
                e.Id, e.Direction, e.Name, e.Size, e.At, e.Delivered, e.Dismissed,
                Exists = File.Exists(e.Path),
                Waiting = e.Direction == "out" && !e.Delivered && !e.Dismissed && e.OutboxId is { } oid && outbox.Get(oid) is not null,
                e.OutboxId,
            }));

        app.MapGet("/api/transfers/{id}/thumb", async (string id) =>
        {
            var entry = transferHistory.Get(id);
            if (entry is null || !File.Exists(entry.Path)) return Results.NotFound();
            var jpeg = await ShellThumbnails.GetJpegAsync(entry.Path, 160);
            return jpeg is null ? Results.NotFound() : Results.File(jpeg, "image/jpeg");
        });

        // Cały plik z historii – przeciąganie z Tandem na iPhonie do innej aplikacji. Tylko pliki zapisane w historii.
        app.MapGet("/api/transfers/{id}/file", (string id) =>
        {
            var entry = transferHistory.Get(id);
            return entry is null || !File.Exists(entry.Path)
                ? Results.NotFound()
                : Results.File(entry.Path, "application/octet-stream", entry.Name, enableRangeProcessing: true);
        });

        // --- Pliki telefon -> PC ---
        // Najpierw pytanie o całą paczkę: jedno okienko na PC, a nie osobne przy każdym zdjęciu.
        app.MapPost("/api/files/request", async (FilesRequest req, HttpContext ctx) =>
        {
            int count = Math.Clamp(req.Count, 1, 10_000);
            if (!config.AskBeforeReceive) return Results.Ok(new { answer = "yes", ticket = (string?)null });
            var answer = await Gate.AskAsync(new ReceiveRequest(req.Names ?? [], count, Math.Max(0, req.Size)), ctx.RequestAborted);
            return Results.Ok(new { answer = answer switch { true => "yes", false => "no", _ => "timeout" }, ticket = answer == true ? Gate.Issue(count) : null });
        });

        // Treść żądania = surowe bajty pliku, nazwa w nagłówku X-Tandem-Filename (zakodowana jak w URL).
        app.MapPost("/api/files", async (HttpContext ctx) =>
        {
            var rawName = ctx.Request.Headers[FilenameHeader].ToString();
            var name = FileNames.Sanitize(Uri.UnescapeDataString(rawName));
            bool toCache = ctx.Request.Headers[StoreHeader] == "cache";
            bool raw = ctx.Request.Headers[RawHeader] == "1";
            bool ordered = toCache || ctx.Request.Headers[QuietHeader] == "1"; // zamówione w oknie na PC
            if (config.AskBeforeReceive && !ordered && !Gate.Use(ctx.Request.Headers[TicketHeader]))
            {
                // Starsza aplikacja na iPhonie nie pyta sama – pytamy przy pliku, zanim cokolwiek odbierzemy.
                if (await Gate.AskAsync(new ReceiveRequest([name], 1, ctx.Request.ContentLength ?? 0), ctx.RequestAborted) != true)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            var folder = toCache ? GalleryCacheFolder : config.EffectiveReceiveFolder;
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

            if (!raw && config.ConvertHeic && HeicConverter.IsHeic(target)
                && await HeicConverter.ConvertAsync(target) is { } jpg)
                target = jpg;

            if (!toCache) FileReceived?.Invoke(target, ctx.Request.Headers[QuietHeader] == "1");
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

    private static DateTimeOffset CopiedAt(double? ageSeconds) => DateTimeOffset.Now.AddSeconds(-Math.Clamp(ageSeconds ?? 0, 0, 90 * 86400));

    private bool IsAuthorized(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(TokenHeader, out var provided)) return false;
        var a = Encoding.UTF8.GetBytes(provided.ToString());
        var b = Encoding.UTF8.GetBytes(config.Token);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    /// <summary>Klonowanie ekranu dla aplikacji na iPhonie: czy odbiornik działa, pod jaką nazwą i czy trwa klonowanie.</summary>
    private object ScreenInfo()
    {
        var screen = (System.Windows.Application.Current as App)?.Screen;
        return new
        {
            enabled = config.ScreenMirroring,
            ready = screen?.Running == true,
            name = screen?.DefaultName ?? Environment.MachineName + " (Tandem)",
            streaming = screen?.Streaming == true,
            audio = config.ScreenAudio,
        };
    }
}
