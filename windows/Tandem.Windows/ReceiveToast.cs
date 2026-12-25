using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Tandem;

/// <summary>
/// Pytanie o pliki jako prawdziwe powiadomienie Windowsa: z jego animacją, dźwiękiem i miejscem w Centrum powiadomień.
/// Zostaje na ekranie, aż ktoś kliknie. Gdy powiadomienia są w Windowsie wyłączone, zastępuje je okienko <see cref="ReceivePrompt"/>.
/// </summary>
public static class ReceiveToast
{
    private const string AppId = "Tandem.Pliki";
    private const string Tag = "zgoda";
    private const string Group = "pliki";
    private static ToastNotifier? _notifier;

    /// <summary>true = przyjmij, false = odrzuć, null = nikt nie odpowiedział. Rzuca <see cref="NotSupportedException"/>, gdy Windows nie pokaże powiadomienia.</summary>
    public static async Task<bool?> AskAsync(string device, ReceiveRequest request, CancellationToken cancel)
    {
        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ToastNotification toast;
        try
        {
            _notifier ??= CreateNotifier();
            if (!Enabled(_notifier)) throw new NotSupportedException("Powiadomienia są wyłączone");
            var xml = new XmlDocument();
            xml.LoadXml(Build(device, request).ToString(SaveOptions.DisableFormatting));
            toast = new ToastNotification(xml) { Tag = Tag, Group = Group, ExpirationTime = DateTimeOffset.Now + ReceiveGate.Patience };
            toast.Activated += (_, args) =>
            {
                // Kliknięcie obok przycisków niczego nie rozstrzyga – pytanie czeka dalej w Centrum powiadomień.
                if (args is ToastActivatedEventArgs { Arguments: "accept" or "reject" } a) answer.TrySetResult(a.Arguments == "accept");
            };
            toast.Dismissed += (_, e) =>
            {
                if (e.Reason == ToastDismissalReason.UserCanceled) answer.TrySetResult(false); // zamknięte krzyżykiem
            };
            toast.Failed += (_, _) => answer.TrySetException(new NotSupportedException("Windows nie pokazał powiadomienia"));
            _notifier.Show(toast);
        }
        catch (COMException ex) { throw new NotSupportedException("Powiadomienia nie działają", ex); }

        using var stop = cancel.Register(() => answer.TrySetResult(null));
        try { return await answer.Task; }
        finally
        {
            GC.KeepAlive(toast); // bez tego obiektu przestałyby działać przyciski
            try
            {
                _notifier.Hide(toast);
                ToastNotificationManager.History.Remove(Tag, Group, AppId);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException) { /* już go nie ma */ }
        }
    }

    private static bool Enabled(ToastNotifier notifier)
    {
        try { return notifier.Setting == NotificationSetting.Enabled; }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070490)) { return true; } // przed pierwszym powiadomieniem Windows jeszcze nie zna ustawień
    }

    internal static XElement Build(string device, ReceiveRequest request)
    {
        var names = request.Names.Take(3).Select(n => FileNames.Sanitize(n)).ToList();
        int more = request.Count - names.Count;
        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
            new XElement("text", Bluetooth.PhoneToasts.Clean($"{device} chce wysłać {FileNames.Count(request.Count)}")),
            new XElement("text", Bluetooth.PhoneToasts.Clean(string.Join(", ", names) + (more > 0 ? $" i jeszcze {more}" : ""))));
        if (request.Size > 0) binding.Add(new XElement("text", new XAttribute("placement", "attribution"), ReceivePrompt.SizeText(request.Size)));
        return new XElement("toast", new XAttribute("launch", "open"), new XAttribute("scenario", "reminder"), new XAttribute("useButtonStyle", "true"),
            new XElement("visual", binding),
            new XElement("actions", Button("Przyjmij", "accept", "Success"), Button("Odrzuć", "reject", "Critical")));

        static XElement Button(string text, string arguments, string style) =>
            new("action", new XAttribute("content", text), new XAttribute("arguments", arguments), new XAttribute("activationType", "foreground"),
                new XAttribute("hint-buttonStyle", style));
    }

    private static ToastNotifier CreateNotifier()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId))
        {
            key.SetValue("DisplayName", "Tandem");
            if (Bluetooth.PhoneToasts.SaveIcon() is { } icon) key.SetValue("IconUri", icon);
        }
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    /// <summary>Tylko test wersji deweloperskiej: czy powiadomienie naprawdę trafiło do Windowsa.</summary>
    internal static bool IsShown()
    {
        try { return ToastNotificationManager.History.GetHistory(AppId).Any(t => t.Tag == Tag); }
        catch (COMException) { return false; }
    }
}
