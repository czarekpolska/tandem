using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ConnectToPC;

public static class NetworkInfo
{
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
