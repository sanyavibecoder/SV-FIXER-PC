using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Ronet.Network;

public enum ProbeStage { Adapter, Dns, Tcp, Tls, Http, Content, Transfer, Complete, Proxy, Quic }
public enum Failure { None, NoNetwork, Dns, Timeout, Refused, Certificate, Tls, Http, Content, Unknown }

internal sealed class RouteException(ProbeStage stage, Failure failure, string message, Exception? inner = null)
    : IOException(message, inner)
{
    internal ProbeStage Stage => stage;
    internal Failure Failure => failure;
}

public sealed class Routing
{
    private const string YouTubeTransfer = "YouTube media";
    private readonly NetworkProfile profile;
    private readonly Func<string, bool>? hasValidatedYouTubeStrategy;
    private readonly Func<string?, NetworkSnapshot> discover;
    private readonly Func<Adapter, string, int, CancellationToken, Task<Socket>> connectOn;
    private readonly DnsResolver dns;
    private readonly ConcurrentDictionary<(string Host, string Network), Health> health = new();
    private readonly ConcurrentDictionary<(string Service, string Network), Health> serviceHealth = new();
    private readonly object networkLock = new();
    private NetworkSnapshot snapshot;

    public Routing(NetworkProfile profile, Func<string, bool>? hasValidatedYouTubeStrategy = null)
        : this(profile, hasValidatedYouTubeStrategy, NetworkDiscovery.Read, null) { }

    internal Routing(NetworkProfile profile, Func<string, bool>? hasValidatedYouTubeStrategy,
        Func<string?, NetworkSnapshot> discover, Func<Adapter, string, int, CancellationToken, Task<Socket>>? connectOn)
    {
        this.profile = profile;
        this.hasValidatedYouTubeStrategy = hasValidatedYouTubeStrategy;
        this.discover = discover;
        this.connectOn = connectOn ?? ConnectOnAsync;
        dns = new(profile.Doh);
        snapshot = discover(profile.AdapterId);
    }

    public NetworkSnapshot Snapshot => Volatile.Read(ref snapshot);
    public string DnsDescription => dns.Description;
    internal void ClearDnsCache() => dns.Clear();

    public bool Refresh()
    {
        lock (networkLock)
        {
            var updated = discover(profile.AdapterId);
            bool changed = snapshot.Signature != updated.Signature;
            if (changed)
            {
                dns.Clear();
                health.Clear();
                serviceHealth.Clear();
            }
            Volatile.Write(ref snapshot, updated with { Generation = snapshot.Generation + (changed ? 1 : 0) });
            return changed;
        }
    }

    internal bool NeedsRecheck => serviceHealth.Values.Any(state => state.RetryAfter > DateTimeOffset.UtcNow);

    internal bool RecordDiagnostics(NetworkSnapshot measured, IEnumerable<ProbeResult> results)
    {
        lock (networkLock)
        {
            if (snapshot.Generation != measured.Generation) return false;
            Record(measured.Direct, "Прямой", profile.HappFallback ? measured.Happ : null, "Happ");
            Record(measured.Happ, "Happ", measured.Direct, "Прямой");
            return true;
        }

        void Record(Adapter? adapter, string label, Adapter? alternate, string alternateLabel)
        {
            if (adapter is null) return;
            foreach (var (service, scenario) in new[] { ("YouTube", Diagnostics.YouTubeSite), (YouTubeTransfer, Diagnostics.YouTubeMedia),
                         ("Roblox", Diagnostics.RobloxApi), ("Discord", Diagnostics.DiscordGateway) })
            {
                var result = results.FirstOrDefault(item => item.Route == $"{label} · {adapter.Name}" &&
                    item.Scenario == scenario);
                if (result is null) continue;
                var key = (service, adapter.Signature);
                if (result.Passed)
                    serviceHealth.TryRemove(key, out _);
                else if (result.Stage is ProbeStage.Dns or ProbeStage.Tcp or ProbeStage.Tls ||
                         result.Failure == Failure.Http)
                {
                    bool alternatePassed = alternate is not null && alternate.Id != adapter.Id && results.Any(item =>
                        item.Route == $"{alternateLabel} · {alternate.Name}" && item.Scenario == scenario && item.Passed);
                    serviceHealth.AddOrUpdate(key, _ => Health.After(1, alternatePassed),
                        (_, old) => Health.After(old.Failures + 1, alternatePassed));
                }
            }
        }
    }

    internal async Task<(Socket Socket, string Route)> ConnectAsync(string host, CancellationToken token)
    {
        var network = Snapshot;
        if (profile.RuDirect && RuRoutes.DirectHost(host))
            return await ConnectRoutesAsync([network.Direct], "Российские сайты", host, token, network.Generation).ConfigureAwait(false);
        string service = ServiceFor(host);
        bool preferHapp = service switch
        {
            "Roblox" => profile.PreferHappForRoblox,
            "YouTube" or YouTubeTransfer => profile.PreferHappForYouTube &&
                (network.Direct is null || hasValidatedYouTubeStrategy?.Invoke(network.Direct.NetworkKey) != true),
            _ => false
        };
        Adapter? happ = profile.HappFallback ? network.Happ : null;
        Adapter?[] ordered = preferHapp ? [happ, network.Direct] : [network.Direct, happ];
        return await ConnectRoutesAsync(ordered, service, host, token, network.Generation).ConfigureAwait(false);
    }

    internal async Task<(Socket Socket, string Route)> ConnectRoutesAsync(
        Adapter?[] ordered, string service, string host, CancellationToken token, long? generation = null)
    {
        var available = ordered.OfType<Adapter>().DistinctBy(adapter => adapter.Id).ToArray();
        if (available.Length == 0)
            throw new RouteException(ProbeStage.Adapter, Failure.NoNetwork, "Нет активного разрешённого адаптера.");

        List<string> errors = [];
        string hostname = host.TrimEnd('.').ToLowerInvariant();
        foreach (var route in available.OrderBy(route =>
            IsCoolingDown(health, (hostname, route.Signature)) || IsCoolingDown(serviceHealth, (service, route.Signature))))
        {
            var key = (hostname, route.Signature);
            try
            {
                var socket = await connectOn(route, host, 443, token).ConfigureAwait(false);
                lock (networkLock)
                    if (generation is null || snapshot.Generation == generation) health.TryRemove(key, out _);
                return (socket, route.Name);
            }
            catch (RouteException error)
            {
                token.ThrowIfCancellationRequested();
                errors.Add($"{route.Name} · {error.Stage} · {error.Message}");
                lock (networkLock)
                {
                    if (generation is not null && snapshot.Generation != generation) continue;
                    if (health.Count >= 2048 && !health.ContainsKey(key)) health.Clear();
                    health.AddOrUpdate(key, _ => Health.After(1), (_, previous) => Health.After(previous.Failures + 1));
                }
            }
        }
        throw new IOException(string.Join(" | ", errors));

        static bool IsCoolingDown(ConcurrentDictionary<(string, string), Health> states, (string, string) key) =>
            states.TryGetValue(key, out var value) && value.RetryAfter > DateTimeOffset.UtcNow;
    }

    internal async Task<Socket> ConnectOnAsync(Adapter route, string host, int port, CancellationToken token)
    {
        if (route.IPv4 is null && route.IPv6 is null)
            throw new RouteException(ProbeStage.Adapter, Failure.NoNetwork, "У адаптера нет подходящего IP-адреса.");

        IPAddress[] addresses;
        using (var dnsBudget = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            dnsBudget.CancelAfter(TimeSpan.FromSeconds(5));
            try { addresses = await dns.ResolveAsync(route, host, dnsBudget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new RouteException(ProbeStage.Dns, Failure.Timeout, $"Истекло время разрешения имени {host} ({DnsDescription}).");
            }
            catch (Exception error) when (error is SocketException or IOException or ArgumentException)
            {
                token.ThrowIfCancellationRequested();
                bool timeout = error.InnerException is TimeoutException || error is SocketException { SocketErrorCode: SocketError.TimedOut };
                throw new RouteException(ProbeStage.Dns, timeout ? Failure.Timeout : Failure.Dns,
                    $"{host} · {DnsDescription} · {error.Message}", error);
            }
        }
        if (addresses.Length == 0)
            throw new RouteException(ProbeStage.Dns, Failure.Dns, $"{DnsDescription} не вернул подходящих адресов для {host}.");

        return await TcpConnectionRace.ConnectAsync(host, port, addresses,
            (address, destinationPort, cancellation) => InterfaceSocket.ConnectAsync(
                route.Index(address.AddressFamily)!.Value, address, destinationPort, cancellation),
            token).ConfigureAwait(false);
    }

    private static string ServiceFor(string host) => host.ToLowerInvariant() switch
    {
        var value when Domain(value, "roblox.com") || Domain(value, "rbxcdn.com") => "Roblox",
        var value when Domain(value, "googlevideo.com") => YouTubeTransfer,
        var value when Domain(value, "youtube.com") || Domain(value, "youtu.be") || Domain(value, "ytimg.com") => "YouTube",
        var value when Domain(value, "discord.com") || Domain(value, "discord.gg") || Domain(value, "discord.media") ||
            Domain(value, "discordapp.com") => "Discord",
        _ => "Другие сайты"
    };

    internal static bool Domain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private sealed record Health(int Failures, DateTimeOffset RetryAfter)
    {
        internal static Health After(int failures, bool alternatePassed = false)
        {
            int delay = failures < 2 ? 0 : Math.Min(120, 25 << Math.Min(3, failures - 2));
            return new(Math.Min(failures, 8), DateTimeOffset.UtcNow.AddSeconds(alternatePassed ? Math.Max(60, delay) : delay));
        }
    }
}
