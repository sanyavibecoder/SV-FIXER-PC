using System.Net;
using System.Net.Sockets;

namespace Ronet.Network;

public static class InterfaceSocket
{
    public static async Task<Socket> ConnectAsync(
        int index, IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            const SocketOptionName ipUnicastInterface = (SocketOptionName)31;
            // Winsock IP_UNICAST_IF takes the index in network byte order.
            bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
            socket.SetSocketOption(ipv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
                ipUnicastInterface, ipv4 ? IPAddress.HostToNetworkOrder(index) : index);
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
