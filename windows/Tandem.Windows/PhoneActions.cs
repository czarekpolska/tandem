using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tandem;

/// <summary>Prośby do iPhone'a, które iOS każe potwierdzić na telefonie (połączenie, Wiadomości).</summary>
public static class PhoneActions
{
    /// <summary>cmd = "phone.call" albo "phone.sms". Wynik pokazuje dymek w oknie.</summary>
    public static async Task AskAsync(string cmd, string number, string? name, SettingsWindow? owner)
    {
        var link = (System.Windows.Application.Current as App)?.PhoneLink;
        if (link?.Connected != true)
        {
            owner?.ShowToast("Otwórz Tandem na iPhonie");
            return;
        }
        try
        {
            var reply = await link.RequestAsync(cmd, new JsonObject { ["number"] = number, ["name"] = name }, TimeSpan.FromSeconds(10));
            // Tandem na iPhonie działa w tle: iOS każe najpierw stuknąć powiadomienie.
            bool notified = reply.ValueKind == JsonValueKind.Object
                && reply.TryGetProperty("notified", out var flag) && flag.ValueKind == JsonValueKind.True;
            owner?.ShowToast(notified ? "Stuknij powiadomienie na iPhonie" : cmd == "phone.call" ? "Potwierdź połączenie na iPhonie" : "Wiadomości otwarte na iPhonie");
        }
        catch (PhoneLinkException ex)
        {
            owner?.ShowToast(ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie" : ex.Message);
        }
    }
}
