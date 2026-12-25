using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Tandem.Bluetooth;

/// <summary>
/// Pokazuje powiadomienia iPhone'a jako zwykłe powiadomienia Windowsa: trafiają do Centrum powiadomień, szanują
/// „Nie przeszkadzać” i znikają, gdy przeczytasz je na iPhonie.
/// </summary>
public sealed class PhoneToasts
{
    private const string AppId = "Tandem.iPhone";
    private const string Group = "iphone";

    private readonly object _lock = new();
    /// <summary>Trzymamy obiekty, bo bez nich przestają działać przyciski.</summary>
    private readonly Dictionary<uint, ToastNotification> _shown = [];
    private ToastNotifier? _notifier;

    /// <summary>Kliknięto „Odbierz” (true) albo „Odrzuć” (false) przy połączeniu.</summary>
    public event Action<uint, bool>? ActionClicked;

    /// <summary>Kliknięto samo powiadomienie.</summary>
    public event Action<PhoneNotification>? Clicked;

    public void Show(PhoneNotification n, bool showContent)
    {
        try
        {
            _notifier ??= CreateNotifier();
            var xml = new XmlDocument();
            xml.LoadXml(Build(n, showContent).ToString(SaveOptions.DisableFormatting));
            var toast = new ToastNotification(xml)
            {
                Tag = n.Uid.ToString(),
                Group = Group,
                ExpirationTime = DateTimeOffset.Now.AddDays(1),
            };
            toast.Activated += (_, args) =>
            {
                if (args is ToastActivatedEventArgs { Arguments: "answer" or "decline" } a)
                    ActionClicked?.Invoke(n.Uid, a.Arguments == "answer");
                else Clicked?.Invoke(n);
            };
            lock (_lock)
            {
                if (_shown.Count > 200) _shown.Clear();
                _shown[n.Uid] = toast;
            }
            _notifier.Show(toast);
        }
        catch (COMException)
        {
            // Powiadomienia wyłączone w Windowsie albo usługa powiadomień nie działa.
        }
    }

    public void Remove(uint uid)
    {
        lock (_lock)
        {
            if (!_shown.Remove(uid)) return;
        }
        try { ToastNotificationManager.History.Remove(uid.ToString(), Group, AppId); }
        catch (COMException) { /* już go nie ma */ }
    }

    public static XElement Build(PhoneNotification n, bool showContent)
    {
        var title = n.Title.Length > 0 ? n.Title : n.AppName;
        var lines = new List<string> { showContent ? title : n.AppName };
        if (!showContent) lines.Add(n.IncomingCall ? "Połączenie przychodzące" : "Nowe powiadomienie");
        else
        {
            if (n.Subtitle.Length > 0) lines.Add(n.Subtitle);
            if (n.Message.Length > 0) lines.Add(n.Message);
        }

        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"), lines.Take(3).Select(l => new XElement("text", Clean(l))));
        binding.Add(new XElement("text", new XAttribute("placement", "attribution"), Clean($"{n.AppName} · iPhone")));
        var toast = new XElement("toast", new XAttribute("launch", "open"), new XElement("visual", binding));

        if (n.IncomingCall && (n.PositiveLabel ?? n.NegativeLabel) is not null)
        {
            toast.Add(new XAttribute("useButtonStyle", "true")); // Windows 11: zielony i czerwony przycisk
            toast.Add(new XAttribute("scenario", "incomingCall")); // zostaje na ekranie, aż ktoś odbierze albo odrzuci
            var actions = new XElement("actions");
            if (n.PositiveLabel is not null) actions.Add(Button("Odbierz na iPhonie", "answer", "Success"));
            if (n.NegativeLabel is not null) actions.Add(Button("Odrzuć", "decline", "Critical"));
            toast.Add(actions);
        }
        // iPhone i tak dzwoni; ciche powiadomienia zostają ciche.
        if (n.Silent || n.IncomingCall) toast.Add(new XElement("audio", new XAttribute("silent", "true")));
        return toast;

        static XElement Button(string text, string arguments, string style) =>
            new("action", new XAttribute("content", text), new XAttribute("arguments", arguments), new XAttribute("activationType", "foreground"),
                new XAttribute("hint-buttonStyle", style));
    }

    /// <summary>Znaki sterujące w tekście (trafiają się w powiadomieniach) wywróciłyby XML.</summary>
    internal static string Clean(string s) =>
        string.Concat(s.Where(c => (!char.IsControl(c) || c is '\n' or '\t') && c is not ('\uFFFE' or '\uFFFF')));

    /// <summary>Windows bierze nazwę i ikonę powiadomień z rejestru (Tandem nie jest aplikacją ze Sklepu).</summary>
    private static ToastNotifier CreateNotifier()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId))
        {
            key.SetValue("DisplayName", "iPhone (Tandem)");
            if (SaveIcon() is { } icon) key.SetValue("IconUri", icon);
        }
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    internal static string? SaveIcon()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tandem", "notify.png");
            if (File.Exists(path)) return path;
            using var stream = typeof(PhoneToasts).Assembly.GetManifestResourceStream("Tandem.ico");
            if (stream is null) return null;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.MaxBy(f => f.PixelWidth);
            if (frame is null) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = File.Create(path);
            encoder.Save(file);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
