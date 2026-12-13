using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Tandem;

/// <summary>Jeden wpis schowka udostępniany telefonowi. Id zmienia się przy każdej nowej kopii.</summary>
public record ClipboardItem(string Id, string Text, string Source, DateTimeOffset UpdatedAt);

/// <summary>
/// Śledzi schowek Windowsa (tekst) i ustawia go, gdy telefon coś przyśle.
/// Wszystkie metody muszą być wołane z wątku UI (schowek Windowsa tego wymaga).
/// </summary>
public sealed class ClipboardService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    // Formaty, którymi menedżery haseł (Bitwarden, 1Password, KeePass...) oznaczają poufne wpisy.
    private static readonly string[] PrivateFormats =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore",
    ];

    private readonly HwndSource _window;
    private volatile ClipboardItem? _current;

    /// <summary>Najnowszy tekst skopiowany na PC lub przysłany z telefonu.</summary>
    public ClipboardItem? Current => _current;

    /// <summary>Telefon przysłał tekst i jest już w schowku Windowsa.</summary>
    public event Action<ClipboardItem>? ReceivedFromPhone;

    /// <summary>Na PC skopiowano nowy tekst (bez haseł z menedżerów haseł).</summary>
    public event Action<ClipboardItem>? CopiedOnPc;

    public ClipboardService()
    {
        // Niewidzialne okno "tylko na wiadomości" - przez nie Windows mówi nam o zmianach schowka.
        var parameters = new HwndSourceParameters("TandemClipboard")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);
        AddClipboardFormatListener(_window.Handle);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE) OnClipboardChanged();
        return IntPtr.Zero;
    }

    private void OnClipboardChanged()
    {
        string? text = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (PrivateFormats.Any(Clipboard.ContainsData)) return; // hasło - nie udostępniamy
                if (!Clipboard.ContainsText()) return;
                text = Clipboard.GetText();
                break;
            }
            catch (COMException)
            {
                Thread.Sleep(40); // inny program trzyma schowek - próbujemy jeszcze raz
            }
        }

        if (string.IsNullOrEmpty(text)) return;
        if (_current?.Text == text) return; // to samo (np. tekst, który właśnie przyszedł z telefonu)

        var item = new ClipboardItem(NewId(), text, "pc", DateTimeOffset.Now);
        _current = item;
        CopiedOnPc?.Invoke(item);
    }

    /// <summary>Wstawia tekst do schowka Windowsa (np. „Kopiuj” w historii). Nasłuch potraktuje to jak zwykłą kopię na PC.</summary>
    public static void Copy(string text)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { Clipboard.SetDataObject(text, copy: true); return; }
            catch (COMException) when (attempt < 10) { Thread.Sleep(50); }
        }
    }

    /// <summary>Wstawia tekst z telefonu do schowka Windowsa.</summary>
    public void SetFromPhone(string text)
    {
        // Najpierw zapamiętujemy, żeby nasłuch nie uznał tego za nową kopię z PC.
        var item = new ClipboardItem(NewId(), text, "phone", DateTimeOffset.Now);
        _current = item;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                break;
            }
            catch (COMException) when (attempt < 10)
            {
                Thread.Sleep(50); // inny program trzyma schowek
            }
        }
        ReceivedFromPhone?.Invoke(item);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
