using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Tandem;

public static class NetworkInfo
{
    /// <summary>
    /// Czy połączenie przyszło kablem: iPhone przez USB z Hotspotem osobistym to w Windowsie karta Ethernet
    /// w sieci 172.20.10.x. Hotspot przez Wi-Fi ma te same adresy, więc rozstrzyga rodzaj karty.
    /// </summary>
    public static bool IsPhoneCable(System.Net.IPAddress? local)
    {
        if (local is null) return false;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        if (!local.ToString().StartsWith("172.20.10.")) return false;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211
                && !nic.Description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                && nic.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(local)));
        }
        catch (NetworkInformationException) { return false; } // kabel właśnie odłączony
    }

    /// <summary>
    /// Adresy IPv4 tego komputera w sieci lokalnej. Najpierw te z bramą domyślną
    /// (prawdziwe Wi-Fi / Ethernet), potem reszta (np. karty wirtualne).
    /// </summary>
    public static List<string> LocalIPv4Addresses()
    {
        var withGateway = new List<string>();
        var others = new List<string>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var props = nic.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any));

            foreach (var addr in props.UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = addr.Address.ToString();
                if (ip.StartsWith("169.254.")) continue; // adres awaryjny, bez sieci
                (hasGateway ? withGateway : others).Add(ip);
            }
        }

        return withGateway.Concat(others).Distinct().ToList();
    }
}
