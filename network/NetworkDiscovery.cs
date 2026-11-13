using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ronet.Network;

public sealed record Adapter(string Id, string Name, int? IPv4, int? IPv6,
    string[] Addresses, string[] Gateways, string NetworkKey)
{
    public int? Index(AddressFamily family) => family == AddressFamily.InterNetwork ? IPv4 : IPv6;
    internal string DnsSignature { get; init; } = "";
    internal string Signature => $"{NetworkKey}|{string.Join(',', Addresses)}|{IPv4}/{IPv6}|{DnsSignature}";
}

public sealed record NetworkSnapshot(IReadOnlyList<Adapter> DirectAdapters, Adapter? Direct, Adapter? Happ)
{
    public string Signature => $"{Direct?.Signature}|{Happ?.Signature}|{BestIPv4}/{BestIPv6}|{HasActiveTunnel}";
    internal long Generation { get; init; }
    internal uint BestIPv4 { get; init; }
    internal uint BestIPv6 { get; init; }
    internal bool HasActiveTunnel => Tunnels.Count > 0;
    /// <summary>Names of the up tunnel/VPN interfaces that take the direct path away.</summary>
    public IReadOnlyList<string> Tunnels { get; init; } = [];
    public bool HasDirectDefaultPath => Direct is { } adapter && !HasActiveTunnel && Happ is null &&
        (BestIPv4 != 0 || BestIPv6 != 0) &&
        (BestIPv4 == 0 || adapter.IPv4 == BestIPv4) && (BestIPv6 == 0 || adapter.IPv6 == BestIPv6);

    /// <summary>Why there is no direct default path, for the support report; null when there is one.</summary>
    public string? DirectPathProblem =>
        HasDirectDefaultPath ? null :
        Direct is not { } adapter ? "нет адаптера Wi-Fi/Ethernet со шлюзом" :
        Happ is not null ? "включён Happ" :
        HasActiveTunnel ? "активен туннель: " + string.Join(", ", Tunnels) :
        BestIPv4 == 0 && BestIPv6 == 0 ? "Windows не нашла маршрут в интернет" :
        BestIPv4 != 0 && adapter.IPv4 != BestIPv4 ? $"IPv4 идёт через другой интерфейс (#{BestIPv4})" :
        $"IPv6 идёт через другой интерфейс (#{BestIPv6}), у адаптера IPv6 {(adapter.IPv6 is null ? "нет" : "#" + adapter.IPv6)}";
}

public static class NetworkDiscovery
{
    public static NetworkSnapshot Read(string? adapterId)
    {
        List<(NetworkInterface Interface, Adapter Adapter)> active = [];
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            try { active.Add((adapter, ReadAdapter(adapter))); }
            catch (NetworkInformationException) { /* An interface can disappear during enumeration. */ }
        }
        uint bestV4 = BestInterface(IPAddress.Parse("1.1.1.1"));
        uint bestV6 = BestInterface(IPAddress.Parse("2606:4700:4700::1111"));
        var direct = active.Where(item =>
                (item.Interface.NetworkInterfaceType is NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT) &&
                item.Adapter.Gateways.Length > 0 && item.Adapter.Addresses.Length > 0)
            .Select(item => item.Adapter)
            .OrderByDescending(adapter => adapter.IPv4 == bestV4 || adapter.IPv6 == bestV6)
            .ThenBy(adapter => adapter.Id, StringComparer.Ordinal).ToArray();
        var happ = active.FirstOrDefault(item => item.Interface.Name.Equals(
            "happ-xray", StringComparison.OrdinalIgnoreCase)).Adapter;
        return new(direct, adapterId is null ? direct.FirstOrDefault() :
            direct.FirstOrDefault(adapter => adapter.Id == adapterId), happ)
        {
            BestIPv4 = bestV4,
            BestIPv6 = bestV6,
            Tunnels = active.Where(item => item.Interface.NetworkInterfaceType is
                    NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
                    item.Interface.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                    item.Interface.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase))
                .Select(item => $"{item.Interface.Name} ({item.Interface.Description})").Order().ToArray()
        };
    }

    private static Adapter ReadAdapter(NetworkInterface adapter)
    {
        var properties = adapter.GetIPProperties();
        var unicast = properties.UnicastAddresses.Where(item => !IPAddress.IsLoopback(item.Address) &&
            !item.Address.IsIPv6LinkLocal && !item.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)).ToArray();
        string[] addresses = unicast.Select(item => item.Address.ToString()).Order().ToArray();
        string[] prefixes = unicast.Select(item => Prefix(item.Address, item.PrefixLength)).Distinct().Order().ToArray();
        string[] gateways = properties.GatewayAddresses.Select(item => item.Address)
            .Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
            .Select(address => address.ToString()).Order().ToArray();
        int? v4 = unicast.Any(item => item.Address.AddressFamily == AddressFamily.InterNetwork)
            ? properties.GetIPv4Properties()?.Index : null;
        int? v6 = unicast.Any(item => item.Address.AddressFamily == AddressFamily.InterNetworkV6)
            ? properties.GetIPv6Properties()?.Index : null;
        string key = $"{adapter.Id}|{properties.DnsSuffix}|{string.Join(',', gateways)}|{string.Join(',', prefixes)}";
        return new(adapter.Id, adapter.Name, v4, v6, addresses, gateways, key)
        {
            DnsSignature = string.Join(',', properties.DnsAddresses.Select(address => address.ToString()))
        };
    }

    private static string Prefix(IPAddress address, int length)
    {
        byte[] bytes = address.GetAddressBytes();
        for (int i = 0; i < bytes.Length; i++)
        {
            int bits = Math.Clamp(length - i * 8, 0, 8);
            bytes[i] &= (byte)(0xff << (8 - bits));
        }
        return $"{new IPAddress(bytes)}/{length}";
    }

    private static uint BestInterface(IPAddress address)
    {
        byte[] socketAddress = new byte[28];
        bool v4 = address.AddressFamily == AddressFamily.InterNetwork;
        socketAddress[0] = (byte)address.AddressFamily;
        address.GetAddressBytes().CopyTo(socketAddress, v4 ? 4 : 8);
        return GetBestInterfaceEx(socketAddress, out uint index) == 0 ? index : 0;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterfaceEx(byte[] destination, out uint index);
}
