using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Ronet.Network;

/// <summary>
/// Российские сайты (банки, МТС, Госуслуги) блокируют заграничные адреса, поэтому при включённом VPN-туннеле (Happ)
/// они не открываются. Пока обход работает, адреса России получают маршруты через физический адаптер, в обход туннеля.
/// Маршруты временные (до перезагрузки), при остановке обхода убираются. Применяются с правами администратора (в помощнике).
/// </summary>
public static class RuRoutes
{
    // Сводный список IPv4-сетей России: одна сеть в строке, например 5.3.0.0/16.
    internal const string ListUrl = "https://www.ipdeny.com/ipblocks/data/aggregated/ru-aggregated.zone";
    private const int MinimumNetworks = 500;
    private const int MaximumNetworks = 30000;
    private const long MaximumListBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(7);

    public static string ListFile(string dataDirectory) => Path.Combine(dataDirectory, "ru-networks.txt");
    public static string StateFile(string dataDirectory) => Path.Combine(dataDirectory, "ru-routes.json");

    internal sealed record State(int InterfaceIndex, string Gateway);

    /// <summary>Строгий разбор: только IPv4 CIDR с длиной 8–32, без частных и служебных диапазонов.</summary>
    internal static List<(uint Address, int Length)> Parse(string text)
    {
        List<(uint, int)> networks = [];
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int slash = line.IndexOf('/');
            if (slash <= 0 || line.Length > 18) continue;
            if (!IPAddress.TryParse(line[..slash], out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                line[..slash].Count(c => c == '.') != 3) continue;
            if (!int.TryParse(line[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                length is < 8 or > 32) continue;
            uint value = ToHost(address);
            uint mask = length == 0 ? 0 : uint.MaxValue << (32 - length);
            if ((value & mask) != value || IsReserved(value)) continue;
            networks.Add((value, length));
            if (networks.Count > MaximumNetworks) break;
        }
        return networks;
    }

    private static bool IsReserved(uint value)
    {
        byte first = (byte)(value >> 24), second = (byte)(value >> 16);
        return first is 0 or 10 or 127 or >= 224 || (first == 169 && second == 254) ||
            (first == 172 && second is >= 16 and <= 31) || (first == 192 && second == 168) ||
            (first == 100 && second is >= 64 and <= 127);
    }

    private static uint ToHost(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    private static uint ToNetworkOrder(uint host) => (host >> 24) | (host >> 8 & 0xFF00) | (host << 8 & 0xFF0000) | (host << 24);

    /// <summary>Скачивает свежий список, если кэша нет или он старше недели. Возвращает true, если список можно использовать.</summary>
    public static async Task<bool> EnsureListAsync(string dataDirectory, CancellationToken token)
    {
        string file = ListFile(dataDirectory);
        bool fresh = File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < MaximumAge;
        if (fresh) return true;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SV-FIXER-PC");
            using var response = await client.GetAsync(ListUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumListBytes) return File.Exists(file);
            string text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (text.Length > MaximumListBytes) return File.Exists(file);
            var networks = Parse(text);
            if (networks.Count < MinimumNetworks) return File.Exists(file);
            Directory.CreateDirectory(dataDirectory);
            string temporary = Path.Combine(dataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                // В файл попадают только прошедшие проверку сети, в канонической записи.
                File.WriteAllLines(temporary, networks.Select(item => Format(item.Address, item.Length)));
                File.Move(temporary, file, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return File.Exists(file);
        }
    }

    private static string Format(uint address, int length) =>
        $"{address >> 24}.{address >> 16 & 255}.{address >> 8 & 255}.{address & 255}/{length}";

    /// <summary>Добавляет маршруты через прямой адаптер. Нужны права администратора и наличие туннеля Happ.</summary>
    public static int Apply(string dataDirectory)
    {
        var snapshot = NetworkDiscovery.Read(null);
        if (snapshot.Happ is null) throw new InvalidOperationException("Туннель Happ не найден, российские сайты и так идут напрямую.");
        var adapter = snapshot.Direct ?? throw new InvalidOperationException("Прямой сетевой адаптер не найден.");
        if (adapter.IPv4 is not > 0)
            throw new InvalidOperationException("У прямого адаптера нет IPv4.");
        var gateway = adapter.Gateways.Select(item => IPAddress.TryParse(item, out var ip) ? ip : null)
            .FirstOrDefault(ip => ip?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ??
            throw new InvalidOperationException("У прямого адаптера нет IPv4-шлюза.");
        string list = ListFile(dataDirectory);
        if (!File.Exists(list)) throw new InvalidOperationException("Список сетей России ещё не скачан.");
        var networks = Parse(File.ReadAllText(list));
        if (networks.Count < MinimumNetworks) throw new InvalidDataException("Список сетей России повреждён.");

        // Сначала убираем прежние маршруты: сеть или шлюз могли смениться.
        Remove(dataDirectory);
        int index = adapter.IPv4!.Value;
        File.WriteAllText(StateFile(dataDirectory), JsonSerializer.Serialize(new State(index, gateway.ToString())));
        int added = 0;
        foreach (var (address, length) in networks)
        {
            var row = Row(index, gateway, address, length);
            uint code = CreateIpForwardEntry2(ref row);
            if (code is 0 or ObjectAlreadyExists) added++;
            else if (code == AccessDenied) throw new Win32Exception((int)code, "Нужны права администратора для маршрутов.");
        }
        return added;
    }

    /// <summary>Убирает ранее добавленные маршруты; без записи о них ничего не делает.</summary>
    public static void Remove(string dataDirectory)
    {
        string state = StateFile(dataDirectory), list = ListFile(dataDirectory);
        if (!File.Exists(state)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<State>(File.ReadAllText(state));
            if (saved is not null && IPAddress.TryParse(saved.Gateway, out var gateway) && saved.InterfaceIndex > 0 && File.Exists(list))
            {
                foreach (var (address, length) in Parse(File.ReadAllText(list)))
                {
                    var row = Row(saved.InterfaceIndex, gateway, address, length);
                    _ = DeleteIpForwardEntry2(ref row);
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        File.Delete(state);
    }

    public static bool Pending(string dataDirectory) => File.Exists(StateFile(dataDirectory));

    internal static MibIpForwardRow2 Row(int interfaceIndex, IPAddress gateway, uint address, int length)
    {
        InitializeIpForwardEntry(out var row);
        row.InterfaceIndex = (uint)interfaceIndex;
        row.DestinationPrefix.Prefix.Family = AfInet;
        row.DestinationPrefix.Prefix.V4Address = BitConverter.ToUInt32(IPAddressBytes(address), 0);
        row.DestinationPrefix.PrefixLength = (byte)length;
        row.NextHop.Family = AfInet;
        row.NextHop.V4Address = BitConverter.ToUInt32(gateway.GetAddressBytes(), 0);
        row.Metric = 1;
        row.Protocol = 3; // MIB_IPPROTO_NETMGMT
        return row;
    }

    private static byte[] IPAddressBytes(uint host) =>
        BitConverter.GetBytes(ToNetworkOrder(host));

    private const ushort AfInet = 2;
    private const uint ObjectAlreadyExists = 5010, AccessDenied = 5;

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    internal struct SockAddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint V4Address;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix
    {
        public SockAddrInet Prefix;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IpAddressPrefix DestinationPrefix;
        public SockAddrInet NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public int Protocol;
        public byte Loopback, AutoconfigureAddress, Publish, Immortal;
        public uint Age;
        public int Origin;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void InitializeIpForwardEntry(out MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CreateIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint DeleteIpForwardEntry2(ref MibIpForwardRow2 row);
}
