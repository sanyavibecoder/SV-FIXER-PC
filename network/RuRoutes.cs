using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ronet.Network;

/// <summary>
/// Временные маршруты через физический адаптер для российских сервисов при активном VPN.
/// </summary>
public static class RuRoutes
{
    // Сводный список IPv4-сетей России: одна сеть в строке, например 5.3.0.0/16.
    internal const string ListUrl = "https://www.ipdeny.com/ipblocks/data/aggregated/ru-aggregated.zone";
    private const int MinimumNetworks = 500;
    private const int MaximumNetworks = 30000;
    private const long MaximumListBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(7);
    private static readonly string[] DirectDomains =
        ["sberbank.ru", "sber.ru", "sberbank.com", "sberbankonline.ru", "mts.ru", "mtsbank.ru", "gosuslugi.ru"];
    private static readonly string[] RouteHosts =
        [.. DirectDomains, "www.sberbank.ru", "online.sberbank.ru", "www.sber.ru", "www.mts.ru", "lk.mts.ru",
            "www.gosuslugi.ru", "esia.gosuslugi.ru"];

    public static string ListFile(string dataDirectory) => Path.Combine(dataDirectory, "ru-networks.txt");
    public static bool Needed(NetworkSnapshot snapshot) => snapshot.Happ is not null || snapshot.Tunnels.Count > 0;

    public static bool HasLegacyRoutesThisBoot(string dataDirectory)
    {
        var marker = new FileInfo(Path.Combine(dataDirectory, "ru-routes.json"));
        return marker.Exists && marker.LastWriteTimeUtc >= DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64);
    }

    internal static bool DirectHost(string host) => DirectDomains.Any(domain => Routing.Domain(host.TrimEnd('.'), domain));

    public static string[] ParseDomains(string text)
    {
        if (text.Length > 4096) throw new FormatException("Список доменов слишком длинный.");
        const string invalid = "Введи доменные имена без URL, IP-адресов, портов и звёздочек.";
        var idn = new IdnMapping { UseStd3AsciiRules = true };
        HashSet<string> domains = new(StringComparer.Ordinal);
        foreach (string value in text.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            string domain;
            try { domain = idn.GetAscii(value).ToLowerInvariant(); }
            catch (ArgumentException) { throw new FormatException(invalid); }
            if (domain.EndsWith('.')) domain = domain[..^1];
            if (domain.Length > 253 || !domain.Contains('.') || IPAddress.TryParse(domain, out _) ||
                domain.Split('.').Any(label => label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-') ||
                    label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                throw new FormatException(invalid);
            domains.Add(domain);
            if (domains.Count > 16) throw new FormatException("Можно добавить до 16 доменных имён.");
        }
        return domains.Order(StringComparer.Ordinal).ToArray();
    }

    internal static string[] HostsFor(string[] domains) => [.. RouteHosts.Concat(domains).Distinct(StringComparer.Ordinal)];

    /// <summary>Строгий разбор: только IPv4 CIDR с длиной 8–32, без частных и служебных диапазонов.</summary>
    internal static List<(uint Address, int Length)> Parse(string text)
    {
        List<(uint, int)> networks = [];
        HashSet<(uint, int)> seen = [];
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
            if ((value & mask) != value || IsReserved(value) || !seen.Add((value, length))) continue;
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
        var file = new FileInfo(ListFile(dataDirectory));
        bool cached = (await ReadListAsync(file, token).ConfigureAwait(false)).Count is >= MinimumNetworks and <= MaximumNetworks;
        if (cached && DateTime.UtcNow - file.LastWriteTimeUtc < MaximumAge) return true;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = MaximumListBytes };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SV-FIXER-PC");
            using var response = await client.GetAsync(ListUrl, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumListBytes) return cached;
            string text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (text.Length > MaximumListBytes) return cached;
            var networks = Parse(text);
            if (networks.Count is < MinimumNetworks or > MaximumNetworks) return cached;
            Directory.CreateDirectory(dataDirectory);
            string temporary = Path.Combine(dataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                // В файл попадают только прошедшие проверку сети, в канонической записи.
                File.WriteAllLines(temporary, networks.Select(item => Format(item.Address, item.Length)));
                File.Move(temporary, file.FullName, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return cached;
        }
    }

    private static async Task<List<(uint Address, int Length)>> ReadListAsync(FileInfo file, CancellationToken token)
    {
        try
        {
            if (file.Exists && file.Length <= MaximumListBytes)
            {
                string text = await File.ReadAllTextAsync(file.FullName, token).ConfigureAwait(false);
                if (text.Length <= MaximumListBytes) return Parse(text);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return [];
    }

    private static string Format(uint address, int length) =>
        $"{address >> 24}.{address >> 16 & 255}.{address >> 8 & 255}.{address & 255}/{length}";

    internal sealed class Session
    {
        private readonly HashSet<Route> owned = [];
        private readonly Dictionary<string, (IPAddress[] Addresses, long Expires)> lastAnswers = [];
        private string? answerPath;

        internal async Task<string> ApplyAsync(string dataDirectory, string[] domains, CancellationToken token)
        {
            var snapshot = NetworkDiscovery.Read(null);
            if (!Needed(snapshot) || snapshot.Direct is not { } adapter)
            {
                Remove();
                return Needed(snapshot) ? "Физический сетевой адаптер не найден." : "Активный VPN-туннель не найден.";
            }
            var v4 = PathFor(adapter, AddressFamily.InterNetwork);
            var v6 = PathFor(adapter, AddressFamily.InterNetworkV6);
            if (v4 is null && v6 is null)
            {
                Remove();
                return "У физического адаптера нет подходящего шлюза.";
            }

            var routeHosts = HostsFor(domains);
            var hosts = await ResolveHostsAsync(routeHosts, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (answerPath != adapter.PathSignature)
            {
                lastAnswers.Clear();
                answerPath = adapter.PathSignature;
            }
            long now = Environment.TickCount64;
            Dictionary<Route, uint> desired = [];
            foreach (string retired in lastAnswers.Keys.Except(routeHosts, StringComparer.Ordinal).ToArray())
                lastAnswers.Remove(retired);
            foreach (var (host, addresses) in routeHosts.Zip(hosts))
            {
                if (addresses is not null) lastAnswers[host] = (addresses, now + RouteLifetime * 1000L);
                if (!lastAnswers.TryGetValue(host, out var answer) || answer.Expires <= now) continue;
                uint lifetime = (uint)((answer.Expires - now + 999) / 1000);
                foreach (var address in answer.Addresses)
                {
                    var path = address.AddressFamily == AddressFamily.InterNetwork ? v4 : v6;
                    if (path is null) continue;
                    var route = new Route(path, address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
                    desired[route] = Math.Max(lifetime, desired.GetValueOrDefault(route));
                }
            }
            int hostRoutes = desired.Count;
            bool countryRequested = snapshot.Happ is not null && v4 is not null;
            int countryNetworks = 0;
            if (countryRequested)
            {
                var networks = await ReadListAsync(new FileInfo(ListFile(dataDirectory)), token).ConfigureAwait(false);
                if (networks.Count is >= MinimumNetworks and <= MaximumNetworks)
                {
                    foreach (var (address, length) in networks)
                        desired[new(v4!, new IPAddress(IPAddressBytes(address)), length)] = RouteLifetime;
                    countryNetworks = networks.Count;
                }
            }

            token.ThrowIfCancellationRequested();
            int updated = 0, existing = 0, failed = 0;
            HashSet<uint> errors = [];
            List<Route> added = [];
            try
            {
                foreach (var (route, lifetime) in desired)
                {
                    token.ThrowIfCancellationRequested();
                    var row = route.ToRow(lifetime);
                    if (owned.Contains(route))
                    {
                        var current = row;
                        uint read = GetIpForwardEntry2(ref current);
                        if (read == 0 && Owns(current))
                        {
                            uint update = SetIpForwardEntry2(ref row);
                            if (update == 0) updated++;
                            else if (!Missing(update)) RecordFailure(update);
                            else owned.Remove(route);
                            if (!Missing(update)) continue;
                        }
                        else if (read != 0 && !Missing(read)) { RecordFailure(read); continue; }
                        else owned.Remove(route);
                    }
                    uint code = CreateIpForwardEntry2(ref row);
                    if (code == 0)
                    {
                        owned.Add(route);
                        added.Add(route);
                    }
                    else if (code is AlreadyExists or ObjectAlreadyExists) existing++;
                    else RecordFailure(code);
                }
            }
            catch (OperationCanceledException)
            {
                foreach (var route in added) _ = Remove(route);
                throw;
            }

            foreach (var route in owned.Where(route => !desired.ContainsKey(route)).ToArray())
            {
                uint code = Remove(route);
                if (code != 0) RecordFailure(code);
            }
            string result = $"Адресов сайтов найдено: {hostRoutes}. Установлено маршрутов: {added.Count + updated}. Уже существовало: {existing}.";
            if (countryRequested) result += countryNetworks > 0 ? $" IPv4-сетей в списке: {countryNetworks}." : " Список IPv4-сетей недоступен.";
            int unresolved = hosts.Count(addresses => addresses is null or { Length: 0 });
            if (unresolved > 0) result += $" Имён без публичного DNS-ответа: {unresolved}.";
            if (errors.Count > 0) result += $" Ошибок маршрутизации: {failed}. Коды Windows: {string.Join(", ", errors.Order())}.";
            return result;

            void RecordFailure(uint code)
            {
                failed++;
                errors.Add(code);
            }
        }

        internal void Remove()
        {
            lastAnswers.Clear();
            answerPath = null;
            uint firstError = 0;
            foreach (var route in owned.ToArray())
            {
                uint error = Remove(route);
                if (firstError == 0) firstError = error;
            }
            if (firstError != 0) throw new Win32Exception((int)firstError, $"Осталось временных маршрутов: {owned.Count}. Код Windows {firstError}.");
        }

        private uint Remove(Route route)
        {
            var row = route.ToRow();
            uint code = GetIpForwardEntry2(ref row);
            if (code == 0 && Owns(row)) code = DeleteIpForwardEntry2(ref row);
            if (code != 0 && !Missing(code)) return code;
            owned.Remove(route);
            return 0;
        }

        private static bool Owns(MibIpForwardRow2 row) => row.Protocol == RouteProtocol && row.Origin == 0 &&
            row.Metric == RouteMetric && row.Immortal == 0 && row.ValidLifetime is > 0 and <= RouteLifetime;
    }

    private static async Task<IPAddress[]?[]> ResolveHostsAsync(string[] routeHosts, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        return await Task.WhenAll(routeHosts.Select(ResolveAsync)).ConfigureAwait(false);

        async Task<IPAddress[]?> ResolveAsync(string host)
        {
            try
            {
                return (await Dns.GetHostAddressesAsync(host + ".", budget.Token).ConfigureAwait(false))
                    .Where(PublicAddress).Distinct().Take(16).ToArray();
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData) { return []; }
            catch (SocketException) { return null; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        }
    }

    internal static bool PublicAddress(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !IsReserved(ToHost(address)) && bytes is not [192, 0, 0 or 2, _] and
                not [198, 18 or 19, _, _] and not [198, 51, 100, _] and not [203, 0, 113, _];
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (bytes[0] & 0xe0) == 0x20 && bytes is not [0x20, 0x01, 0x0d, 0xb8, ..] and
            not [0x20, 0x01, 0, 0, ..] and not [0x20, 0x02, ..] and not [0x3f, 0xff, ..];
    }

    private static Gateway? PathFor(Adapter adapter, AddressFamily family)
    {
        if (adapter.Index(family) is not int index || index <= 0 ||
            ConvertInterfaceIndexToLuid((uint)index, out ulong luid) != 0) return null;
        var gateway = adapter.Gateways.Select(item => IPAddress.TryParse(item, out var ip) ? ip : null)
            .FirstOrDefault(ip => ip?.AddressFamily == family);
        if (gateway is null) return null;
        if (gateway.IsIPv6LinkLocal && gateway.ScopeId == 0) gateway = new(gateway.GetAddressBytes(), index);
        return new(index, luid, gateway);
    }

    private sealed record Gateway(int Index, ulong Luid, IPAddress Address);

    private sealed record Route(Gateway Path, IPAddress Destination, int Length)
    {
        internal MibIpForwardRow2 ToRow(uint lifetime = RouteLifetime)
        {
            var row = CreateRow(Path.Index, Path.Address, Destination, Length);
            row.InterfaceLuid = Path.Luid;
            // In-memory ownership avoids trusting a cache supplied by another process. Routes expire if cleanup cannot run.
            row.Immortal = 0;
            row.ValidLifetime = row.PreferredLifetime = lifetime;
            return row;
        }
    }

    internal static MibIpForwardRow2 Row(int interfaceIndex, IPAddress gateway, uint address, int length) =>
        CreateRow(interfaceIndex, gateway, new IPAddress(IPAddressBytes(address)), length);

    private static MibIpForwardRow2 CreateRow(int interfaceIndex, IPAddress gateway, IPAddress address, int length)
    {
        InitializeIpForwardEntry(out var row);
        row.InterfaceIndex = (uint)interfaceIndex;
        row.DestinationPrefix.Prefix = SocketAddress(address);
        row.DestinationPrefix.PrefixLength = (byte)length;
        row.NextHop = SocketAddress(gateway);
        row.Metric = RouteMetric;
        row.Protocol = RouteProtocol;
        return row;
    }

    private static SockAddrInet SocketAddress(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? new() { Family = AfInet, V4Address = BitConverter.ToUInt32(bytes) }
            : new() { Family = AfInet6, V6First = BitConverter.ToUInt64(bytes), V6Second = BitConverter.ToUInt64(bytes, 8), ScopeId = (uint)address.ScopeId };
    }

    private static byte[] IPAddressBytes(uint host) =>
        BitConverter.GetBytes(ToNetworkOrder(host));

    private const ushort AfInet = 2, AfInet6 = 23;
    private const uint RouteMetric = 1, RouteLifetime = 300, AlreadyExists = 183, ObjectAlreadyExists = 5010;
    private const int RouteProtocol = 3; // MIB_IPPROTO_NETMGMT
    private static bool Missing(uint code) => code is 2 or 1168; // ERROR_FILE_NOT_FOUND, ERROR_NOT_FOUND

    [StructLayout(LayoutKind.Explicit, Size = 28, Pack = 4)]
    internal struct SockAddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint V4Address;
        [FieldOffset(8)] public ulong V6First;
        [FieldOffset(16)] public ulong V6Second;
        [FieldOffset(24)] public uint ScopeId;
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
    private static extern uint GetIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint DeleteIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid);
}
