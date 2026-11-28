using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ScreenCast;

public static class NetUtil
{
    /// <summary>Endereços IPv4 locais; os de interfaces com gateway (rede "real") primeiro.</summary>
    public static List<string> GetLocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                        && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                               && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
            .Select(a => a.Address.ToString())
            .Distinct()
            .ToList();

    /// <summary>O IP deste PC que a TV consegue alcançar (o da placa usada para chegar até ela).</summary>
    public static IPAddress LocalAddressFor(IPAddress remote)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(remote, 1900); // UDP: não envia nada, só escolhe a rota
        return ((IPEndPoint)s.LocalEndPoint!).Address;
    }
}
