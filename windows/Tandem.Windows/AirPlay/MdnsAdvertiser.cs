using System.Net;
using System.Runtime.InteropServices;

namespace Tandem.AirPlay;

/// <summary>
/// Ogłoszenie usługi w sieci lokalnej (Bonjour/mDNS) wbudowanym w Windows 10/11 mechanizmem DnsServiceRegister –
/// bez instalowania Bonjour. Dzięki temu komputer pojawia się na liście „Klonowanie ekranu” w iPhonie.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    private const uint DnsRequestPending = 9506;

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr ServiceInstance;
        public IntPtr CompletionCallback;
        public IntPtr Context;
        public IntPtr Credentials;
        public int UnicastEnabled;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RegisterComplete(uint status, IntPtr context, IntPtr instance);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DnsServiceConstructInstance(string serviceName, string hostName, IntPtr ip4, IntPtr ip6,
        ushort port, ushort priority, ushort weight, uint propertiesCount, IntPtr[] keys, IntPtr[] values);

    [DllImport("dnsapi.dll")]
    private static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    private sealed record Registration(IntPtr Request, IntPtr Instance);

    private readonly List<Registration> _registrations = [];
    // Windows woła ten callback asynchronicznie – delegat musi żyć tak długo jak ogłoszenie.
    private static readonly RegisterComplete Callback = (status, _, instance) =>
    {
        LastStatus = status;
        if (instance != IntPtr.Zero) DnsServiceFreeInstance(instance);
    };
    private static readonly IntPtr CallbackPtr = Marshal.GetFunctionPointerForDelegate(Callback);

    /// <summary>Wynik ostatniej rejestracji (0 = OK) – do diagnostyki na stronie Ekran.</summary>
    public static uint LastStatus { get; private set; } = uint.MaxValue;

    /// <summary>Ogłasza usługę, np. ("Tandem (PC)", "_airplay._tcp", 7000, txt). Zwraca false, gdy Windows odmówił.</summary>
    public bool Register(string instanceName, string serviceType, int port, IReadOnlyList<KeyValuePair<string, string>> txt, IPAddress? address)
    {
        string fullName = $"{instanceName}.{serviceType}.local";
        string host = Dns.GetHostName() + ".local";

        var keys = txt.Select(p => Marshal.StringToHGlobalUni(p.Key)).ToArray();
        var values = txt.Select(p => Marshal.StringToHGlobalUni(p.Value)).ToArray();
        IntPtr ip4 = IntPtr.Zero;
        try
        {
            if (address is not null)
            {
                ip4 = Marshal.AllocHGlobal(4);
                Marshal.WriteInt32(ip4, BitConverter.ToInt32(address.GetAddressBytes(), 0));
            }
            var instance = DnsServiceConstructInstance(fullName, host, ip4, IntPtr.Zero, (ushort)port, 0, 0, (uint)txt.Count, keys, values);
            if (instance == IntPtr.Zero) return false;

            var request = Marshal.AllocHGlobal(Marshal.SizeOf<RegisterRequest>());
            Marshal.StructureToPtr(new RegisterRequest
            {
                Version = 1,
                InterfaceIndex = 0,
                ServiceInstance = instance,
                CompletionCallback = CallbackPtr,
            }, request, false);
            uint result = DnsServiceRegister(request, IntPtr.Zero);
            if (result != DnsRequestPending)
            {
                DnsServiceFreeInstance(instance);
                Marshal.FreeHGlobal(request);
                LastStatus = result;
                return false;
            }
            _registrations.Add(new Registration(request, instance));
            return true;
        }
        finally
        {
            foreach (var k in keys) Marshal.FreeHGlobal(k);
            foreach (var v in values) Marshal.FreeHGlobal(v);
            if (ip4 != IntPtr.Zero) Marshal.FreeHGlobal(ip4);
        }
    }

    public void Dispose()
    {
        foreach (var r in _registrations)
        {
            try { DnsServiceDeRegister(r.Request, IntPtr.Zero); }
            catch (Exception) { /* zamykanie – i tak znika */ }
            // Instancję i żądanie zwalniamy dopiero po wyrejestrowaniu (callback może jeszcze przyjść).
        }
        _registrations.Clear();
    }
}
