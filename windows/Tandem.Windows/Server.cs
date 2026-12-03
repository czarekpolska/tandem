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

/// <summary>Serwer HTTP w sieci lokalnej. iPhone jest klientem, PC jest "bazą".</summary>
public sealed class Server(Config config, ClipboardService clipboard, Dispatcher ui)
{
    public const string TokenHeader = "X-Tandem-Token";

    private WebApplication? _app;

    /// <summary>Telefon się przywitał (nazwa urządzenia). Wywoływane z wątku serwera.</summary>
    public event Action<string>? DeviceHello;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");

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

        app.MapPost("/api/hello", (HelloRequest req) =>
        {
            DeviceHello?.Invoke(string.IsNullOrWhiteSpace(req.DeviceName) ? "iPhone" : req.DeviceName);
            return new HelloResponse(Environment.MachineName, typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "0");
        });

        // Schowek PC -> telefon. 204 = nic do pobrania (pusto albo udostępnianie wyłączone).
        app.MapGet("/api/clipboard", () =>
            config.ShareClipboard && clipboard.Current is { } item
                ? Results.Ok(item)
                : Results.NoContent());

        // Schowek telefon -> PC.
        app.MapPost("/api/clipboard", async (ClipboardPush push) =>
        {
            if (string.IsNullOrEmpty(push.Text)) return Results.BadRequest();
            await ui.InvokeAsync(() => clipboard.SetFromPhone(push.Text));
            return Results.Ok();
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
