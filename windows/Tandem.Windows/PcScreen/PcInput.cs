using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tandem.PcScreen;

/// <summary>
/// Mysz, klawiatura i dotyk z iPhone'a. Działa tylko wtedy, gdy na telefonie jest otwarty Ekran PC: niczego nie nasłuchuje
/// i nie podpina się pod inne programy. Gdy pracuje program przeciw oszustwom (np. FACEIT), nie wysyła nic –
/// sztuczne kliknięcia mogłyby zostać uznane za oszustwo.
/// </summary>
internal sealed class PcInput : IDisposable
{
    /// <summary>Procesy, które działają tylko podczas gry z zabezpieczeniem (nazwa procesu → nazwa dla użytkownika).</summary>
    private static readonly (string Process, string Name)[] AntiCheats =
    [
        ("faceitservice", "FACEIT Anti-Cheat"), ("vgc", "Riot Vanguard"), ("EasyAntiCheat", "Easy Anti-Cheat"),
        ("EasyAntiCheat_EOS", "Easy Anti-Cheat"), ("BEService", "BattlEye"), ("ESEADriver2", "ESEA"),
    ];

    private readonly object _lock = new();
    private readonly HashSet<string> _buttons = [];
    private readonly Dictionary<ushort, long> _heldKeys = [];
    private Timer? _heldTimer;
    private MonitorInfo _monitor;
    private double _restX, _restY, _wheelX, _wheelY;
    private bool _touching, _touchReady, _touchFailed;
    private POINT _touchAt;
    private Timer? _touchTimer;
    /// <summary>Ostatni błąd dotyku (do testów): 0 = Windows przyjął.</summary>
    internal static int TouchError;
    private long _guardUntil;
    private string? _guard;

    /// <summary>Kursor ma przejść na sąsiedni monitor dopiero, gdy palec wyraźnie pcha go za krawędź – inaczej uciekałby przy paskach przewijania.</summary>
    private const double EdgePush = 70;
    private double _pushed;
    private long _pushedAt;

    /// <summary>Gładzik przeprowadził kursor na inny monitor (numer). Obraz na telefonie ma pójść za nim.</summary>
    public event Action<int>? Crossed;

    public PcInput(MonitorInfo monitor)
    {
        _monitor = monitor;
        PrepareTouch();
    }

    /// <summary>
    /// Windows zakłada „ekran dotykowy” dopiero przy pierwszym dotknięciu i tego pierwszego nie doręcza nikomu.
    /// Dlatego zaraz po połączeniu idzie jedno puste: palec nad ekranem, bez dotykania, i od razu odwołany.
    /// </summary>
    private void PrepareTouch()
    {
        lock (_lock)
        {
            if (_touchReady || _touchFailed || Guard is not null) return;
            _touchReady = InitializeTouchInjection(1, 3); // 3 = bez kółek rysowanych przez Windowsa, telefon ma własne
            _touchFailed = !_touchReady;
            if (_touchFailed)
            {
                TouchError = Marshal.GetLastWin32Error();
                return;
            }
            UseRealPixels();
            // Dokładnie tam, gdzie stoi kursor: Windows przestawia go w miejsce dotyku.
            if (!GetCursorPos(out _touchAt)) return;
            if (Inject(0x20000 | 0x2)) Inject(0x20000 | 0x8000); // UPDATE + INRANGE, potem CANCELED
        }
    }

    public MonitorInfo Monitor
    {
        set
        {
            lock (_lock)
            {
                if (value == _monitor) return; // po przejściu za kursorem: trzymany przycisk zostaje, więc da się przeciągnąć okno na drugi monitor
                ReleaseAll();
                _monitor = value;
            }
        }
    }

    /// <summary>Program przeciw oszustwom, przez który sterowanie jest wyłączone (null = można sterować). Sprawdzane co 2 s.</summary>
    public string? Guard
    {
        get
        {
            lock (_lock)
            {
                long now = Environment.TickCount64;
                if (now < _guardUntil) return _guard;
                _guardUntil = now + 2000;
                _guard = null;
                foreach (var (process, name) in AntiCheats)
                {
                    var found = Process.GetProcessesByName(process);
                    foreach (var p in found) p.Dispose();
                    if (found.Length == 0) continue;
                    _guard = name;
                    break;
                }
                if (_guard is not null) ReleaseAll();
                return _guard;
            }
        }
    }

    // ---------------------------------------------------------------- mysz

    /// <summary>Gładzik: przesunięcie w pikselach. Pchnięty za krawędź przechodzi na sąsiedni monitor, a z nim obraz na telefonie.</summary>
    public void Move(double dx, double dy)
    {
        lock (_lock)
        {
            if (Guard is not null) return;
            UseRealPixels();
            if (!GetCursorPos(out var at)) return;
            _restX += dx;
            _restY += dy;
            int stepX = (int)_restX, stepY = (int)_restY; // ułamki czekają na następny ruch, żeby wolny ruch nie stał w miejscu
            _restX -= stepX;
            _restY -= stepY;
            int x = at.X + stepX, y = at.Y + stepY;
            if (Contains(_monitor, at.X, at.Y) && !Contains(_monitor, x, y))
            {
                long now = Environment.TickCount64;
                if (now - _pushedAt > 400) _pushed = 0;
                _pushedAt = now;
                _pushed += Outside(_monitor, x, y);
                if (_pushed >= EdgePush && Neighbour(AllMonitors(), _monitor, x, y) is { } next)
                {
                    _pushed = 0;
                    _monitor = next;
                    MoveTo(x, y);
                    Crossed?.Invoke(next.Index);
                    return;
                }
            }
            else _pushed = 0;
            MoveTo(x, y);
        }
    }

    private static List<MonitorInfo> AllMonitors()
    {
        try { return DesktopCapture.Monitors(); }
        catch (COMException) { return []; } // np. akurat zmienia się rozdzielczość – kursor po prostu zostaje
    }

    private static bool Contains(MonitorInfo m, int x, int y) => x >= m.Left && y >= m.Top && x < m.Left + m.Width && y < m.Top + m.Height;

    /// <summary>Jak daleko punkt leży poza monitorem.</summary>
    private static double Outside(MonitorInfo m, int x, int y)
    {
        double dx = Math.Max(Math.Max(m.Left - x, x - (m.Left + m.Width - 1)), 0), dy = Math.Max(Math.Max(m.Top - y, y - (m.Top + m.Height - 1)), 0);
        return Math.Max(dx, dy);
    }

    /// <summary>
    /// Monitor za tą krawędzią, przez którą wychodzi kursor (jak w Windowsie: tylko tam, gdzie monitory się stykają).
    /// Null, gdy za krawędzią nic nie ma.
    /// </summary>
    internal static MonitorInfo? Neighbour(IEnumerable<MonitorInfo> monitors, MonitorInfo from, int x, int y)
    {
        // Punkt tuż za krawędzią, w miejscu, w którym kursor ją przecina.
        int right = from.Left + from.Width, bottom = from.Top + from.Height;
        int insideX = Math.Clamp(x, from.Left, right - 1), insideY = Math.Clamp(y, from.Top, bottom - 1);
        int overX = x < from.Left ? from.Left - x : x - (right - 1), overY = y < from.Top ? from.Top - y : y - (bottom - 1);
        var others = monitors.Where(m => m.Left != from.Left || m.Top != from.Top).ToList();
        var sideways = x == insideX ? null : others.FirstOrDefault(m => Contains(m, x < from.Left ? from.Left - 1 : right, insideY));
        var upDown = y == insideY ? null : others.FirstOrDefault(m => Contains(m, insideX, y < from.Top ? from.Top - 1 : bottom));
        return overX >= overY ? sideways ?? upDown : upDown ?? sideways;
    }

    /// <summary>Czubek kursora względem monitora; null, gdy stoi na innym.</summary>
    public static (int X, int Y)? CursorOn(MonitorInfo monitor)
    {
        UseRealPixels();
        if (!GetCursorPos(out var at)) return null;
        int x = at.X - monitor.Left, y = at.Y - monitor.Top;
        return x >= 0 && y >= 0 && x < monitor.Width && y < monitor.Height ? (x, y) : null;
    }

    private void MoveTo(int x, int y)
    {
        x = Math.Clamp(x, _monitor.Left, _monitor.Left + _monitor.Width - 1);
        y = Math.Clamp(y, _monitor.Top, _monitor.Top + _monitor.Height - 1);
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0) return;
        // Zwykłe zdarzenie myszy (0…65535 na całym pulpicie), a nie samo przestawienie kursora – inaczej nie działałoby przeciąganie.
        Send(new INPUT { Type = 0, Mouse = new MOUSEINPUT
        {
            X = (int)(((x - left) * 65536L + 32768) / width), Y = (int)(((y - top) * 65536L + 32768) / height),
            Flags = 0x0001 | 0x8000 | 0x4000,
        } });
    }

    public void Button(string button, bool down)
    {
        lock (_lock)
        {
            if (down && Guard is not null) return;
            if (down ? !_buttons.Add(button) : !_buttons.Remove(button)) return;
            Send(MouseButton(button, down));
        }
    }

    public void Click(string button, IReadOnlyList<string> modifiers)
    {
        lock (_lock)
        {
            if (Guard is not null) return;
            using var held = Hold(modifiers);
            Send(MouseButton(button, true), MouseButton(button, false));
        }
    }

    private static INPUT MouseButton(string button, bool down) => new()
    {
        Type = 0,
        Mouse = new MOUSEINPUT
        {
            Flags = button switch { "right" => down ? 0x0008u : 0x0010u, "middle" => down ? 0x0020u : 0x0040u, _ => down ? 0x0002u : 0x0004u },
        },
    };

    /// <summary>Przewijanie; 120 = jeden ząbek kółka.</summary>
    public void Wheel(double dx, double dy)
    {
        lock (_lock)
        {
            if (Guard is not null) return;
            _wheelX += dx;
            _wheelY += dy;
            int x = (int)_wheelX, y = (int)_wheelY;
            _wheelX -= x;
            _wheelY -= y;
            if (y != 0) Send(new INPUT { Type = 0, Mouse = new MOUSEINPUT { Data = y, Flags = 0x0800 } });
            if (x != 0) Send(new INPUT { Type = 0, Mouse = new MOUSEINPUT { Data = x, Flags = 0x1000 } });
        }
    }

    // ---------------------------------------------------------------- klawiatura

    /// <summary>Tekst dokładnie taki, jak na telefonie (polskie litery, emoji) – niezależnie od układu klawiatury na PC.</summary>
    public void Text(string text)
    {
        lock (_lock)
        {
            if (Guard is not null) return;
            foreach (char c in text.ReplaceLineEndings("\n"))
            {
                if (c == '\n') Tap(0x0D);
                else if (c == '\t') Tap(0x09);
                else
                    Send(new INPUT { Type = 1, Key = new KEYBDINPUT { Scan = c, Flags = 0x0004 } },
                         new INPUT { Type = 1, Key = new KEYBDINPUT { Scan = c, Flags = 0x0004 | 0x0002 } });
            }
        }
    }

    /// <summary>Klawisz z nazwy („esc”, „f5”, „left”) albo jeden znak („c”), razem z Ctrl/Alt/Shift/Win.</summary>
    public void Key(string key, IReadOnlyList<string> modifiers)
    {
        lock (_lock)
        {
            if (Guard is not null) return;
            if (KeyCode(key) is not { } code)
            {
                Text(key);
                return;
            }
            using var held = Hold(modifiers);
            Tap(code);
        }
    }

    private static ushort? KeyCode(string key)
    {
        if (key.Length == 1)
        {
            short scan = VkKeyScanW(char.ToLowerInvariant(key[0]));
            return (byte)scan == 0xFF ? null : (ushort)(scan & 0xFF);
        }
        if (key.Length is 2 or 3 && key[0] == 'f' && int.TryParse(key.AsSpan(1), out int f) && f is >= 1 and <= 12) return (ushort)(0x6F + f);
        return key switch
        {
            "esc" => 0x1B, "tab" => 0x09, "enter" => 0x0D, "back" => 0x08, "delete" => 0x2E, "insert" => 0x2D, "space" => 0x20,
            "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28, "home" => 0x24, "end" => 0x23, "pgup" => 0x21, "pgdn" => 0x22,
            "win" => 0x5B, "ctrl" => 0xA2, "alt" => 0xA4, "shift" => 0xA0, "print" => 0x2C, _ => null,
        };
    }

    /// <summary>
    /// Ctrl, Alt, Shift albo Win trzymany palcem na telefonie, żeby np. Alt+Tab, Tab, Tab działało jak na zwykłej klawiaturze.
    /// Telefon przypomina o nim co 2 s; gdy zamilknie (zerwane Wi-Fi), klawisz puszczamy sami.
    /// </summary>
    public void Modifier(string name, bool down)
    {
        lock (_lock)
        {
            if (KeyCode(name) is not { } code) return;
            if (!down)
            {
                if (_heldKeys.Remove(code)) Send(KeyInput(code, false));
                return;
            }
            if (Guard is not null) return;
            if (!_heldKeys.ContainsKey(code)) Send(KeyInput(code, true));
            _heldKeys[code] = Environment.TickCount64;
            _heldTimer ??= new Timer(_ => ReleaseForgotten());
            _heldTimer.Change(1000, 1000);
        }
    }

    private void ReleaseForgotten()
    {
        lock (_lock)
        {
            foreach (var (code, seen) in _heldKeys.ToArray())
                if (Environment.TickCount64 - seen > 5000 && _heldKeys.Remove(code)) Send(KeyInput(code, false));
            if (_heldKeys.Count == 0) _heldTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private static void Tap(ushort code) => Send(KeyInput(code, true), KeyInput(code, false));

    private static INPUT KeyInput(ushort code, bool down)
    {
        // Strzałki, Home, Delete, Win… to klawisze „rozszerzone” – bez tej flagi udawałyby klawiaturę numeryczną.
        bool extended = code is (>= 0x21 and <= 0x28) or 0x2D or 0x2E or 0x2C or 0x5B;
        return new INPUT { Type = 1, Key = new KEYBDINPUT
        {
            Code = code, Scan = (ushort)MapVirtualKeyW(code, 0), Flags = (extended ? 1u : 0) | (down ? 0 : 2u),
        } };
    }

    /// <summary>Trzyma Ctrl/Alt/Shift/Win tylko na czas jednej czynności, więc zerwane połączenie nie zostawi wciśniętego klawisza.</summary>
    private Held Hold(IReadOnlyList<string> modifiers)
    {
        // Trzymanego palcem nie wciskamy drugi raz – puściłby się razem z tą jedną czynnością.
        var codes = modifiers.Select(KeyCode).OfType<ushort>().Where(c => !_heldKeys.ContainsKey(c)).ToArray();
        foreach (var code in codes) Send(KeyInput(code, true));
        return new Held(codes);
    }

    private readonly struct Held(ushort[] codes) : IDisposable
    {
        public void Dispose()
        {
            foreach (var code in codes.Reverse()) Send(KeyInput(code, false));
        }
    }

    // ---------------------------------------------------------------- dotyk

    /// <summary>
    /// Tryb „Dotyk”: Windows dostaje prawdziwe dotknięcie, więc stuknięcie klika, przesunięcie przewija, a przytrzymanie
    /// to prawy przycisk – jak na tablecie. x, y = 0…1 na widocznym monitorze.
    /// </summary>
    public void Touch(string phase, double x, double y)
    {
        lock (_lock)
        {
            if (phase == "down" && Guard is not null) return;
            UseRealPixels();
            var at = new POINT
            {
                X = _monitor.Left + (int)Math.Clamp(x * _monitor.Width, 0, _monitor.Width - 1),
                Y = _monitor.Top + (int)Math.Clamp(y * _monitor.Height, 0, _monitor.Height - 1),
            };
            switch (phase)
            {
                case "down":
                    EndTouch(cancel: true);
                    PrepareTouch(); // zwykle już gotowe; ustawia swój punkt, dlatego nasz wraca zaraz potem
                    _touchAt = at;
                    if (_touchReady && Inject(0x10000 | 0x2 | 0x4)) // DOWN | INRANGE | INCONTACT
                    {
                        _touching = true;
                        // Windows zapomina o palcu, który przez chwilę nic nie zgłasza – przypominamy o nim, dopóki leży.
                        _touchTimer ??= new Timer(_ => { lock (_lock) if (_touching) { UseRealPixels(); Inject(0x20000 | 0x2 | 0x4); } });
                        _touchTimer.Change(50, 50);
                    }
                    else // bez obsługi dotyku: zwykła mysz
                    {
                        MoveTo(at.X, at.Y);
                        Button("left", true);
                    }
                    break;
                case "move":
                    _touchAt = at;
                    if (_touching) Inject(0x20000 | 0x2 | 0x4); // UPDATE
                    else if (_buttons.Contains("left")) MoveTo(at.X, at.Y);
                    break;
                case "up": EndTouch(cancel: false); break;
                case "cancel": EndTouch(cancel: true); break;
            }
        }
    }

    private void EndTouch(bool cancel)
    {
        if (_touching)
        {
            _touching = false;
            _touchTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            Inject(0x40000u | (cancel ? 0x8000u : 0)); // UP, przy anulowaniu bez kliknięcia
        }
        else Button("left", false);
    }

    private bool Inject(uint flags)
    {
        var info = new TOUCHINFO
        {
            PointerType = 2, PointerId = 0, PointerFlags = flags, Pixel = _touchAt,
            TouchMask = 0x1 | 0x2 | 0x4, Orientation = 90, Pressure = 1024,
            Contact = new RECT { Left = _touchAt.X - 2, Top = _touchAt.Y - 2, Right = _touchAt.X + 2, Bottom = _touchAt.Y + 2 },
        };
        bool done = InjectTouchInput(1, ref info);
        if (!done) TouchError = Marshal.GetLastWin32Error();
        return done;
    }

    // ---------------------------------------------------------------- pomocnicze

    /// <summary>
    /// Aktywne okno działa jako administrator, a Tandem nie: Windows po cichu wyrzuca wtedy kliknięcia i klawisze.
    /// </summary>
    public static bool ForegroundIsAdmin()
    {
        if (Environment.IsPrivilegedProcess) return false;
        _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        if (pid == 0) return false;
        nint process = OpenProcess(0x1000, false, pid);
        if (process == 0) return false;
        try
        {
            if (!OpenProcessToken(process, 0x8, out nint token)) return Marshal.GetLastWin32Error() == 5;
            try { return GetTokenInformation(token, 20, out int elevated, 4, out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    /// <summary>Puszcza wszystko, co telefon trzymał (koniec połączenia, zmiana monitora).</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            UseRealPixels();
            if (_touching) EndTouch(cancel: true);
            foreach (var button in _buttons.ToArray()) Button(button, false);
            foreach (var code in _heldKeys.Keys.ToArray()) Send(KeyInput(code, false));
            _heldKeys.Clear();
            _restX = _restY = _wheelX = _wheelY = 0;
        }
    }

    public void Dispose()
    {
        ReleaseAll();
        lock (_lock) { _touchTimer?.Dispose(); _touchTimer = null; _heldTimer?.Dispose(); _heldTimer = null; }
    }

    private static void UseRealPixels() => DesktopCapture.SetThreadDpiAwarenessContext(-4);

    private static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort Code, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MOUSEINPUT Mouse;
        [FieldOffset(8)] public KEYBDINPUT Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOUCHINFO
    {
        public uint PointerType, PointerId, FrameId, PointerFlags;
        public nint Source, Target;
        public POINT Pixel, Himetric, PixelRaw, HimetricRaw;
        public uint Time, HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong Performance;
        public uint ButtonChange;
        private readonly uint _padding; // w Windowsie pierwsza część to osobna struktura, dopełniona do 8 bajtów
        public uint TouchFlags, TouchMask;
        public RECT Contact, ContactRaw;
        public uint Orientation, Pressure;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short VkKeyScanW(char c);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InitializeTouchInjection(uint contacts, uint mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InjectTouchInput(uint count, ref TOUCHINFO contacts);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int kind, out int value, int size, out int needed);
}
