using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ronet.Network;

if (args.FirstOrDefault() is "benchmark" or "benchmark-compare")
    return await Benchmark.RunAsync(args);

if (args.FirstOrDefault() == "diagnose")
{
    int proxyPort = 0;
    int videoIndex = 1;
    bool useProxy = args.ElementAtOrDefault(1) == "--proxy";
    bool validPort = !useProxy || (int.TryParse(args.ElementAtOrDefault(2), out proxyPort) && proxyPort is > 0 and <= 65535);
    if (useProxy) videoIndex = 3;
    Uri? watch = null;
    if (!validPort || args.Length > videoIndex + 1 || (args.Length == videoIndex + 1 &&
        (!Uri.TryCreate(args[videoIndex], UriKind.Absolute, out watch) || !Diagnostics.IsVideoUrl(watch))))
    {
        Console.Error.WriteLine("Usage: ronet-probe diagnose [--proxy <loopback port>] [YouTube watch URL or fresh googlevideo URL]");
        return 2;
    }
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    try
    {
        var profiles = new Profiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ronet111"));
        var profile = profiles.Load().ForSystemBypass();
        var routing = new Routing(profile);
        var diagnostics = new Diagnostics(routing);
        var results = useProxy
            ? await diagnostics.RunThroughProxyAsync(proxyPort, watch, stop.Token)
            : await diagnostics.RunSystemAsync(profile.Targets, watch, stop.Token, detailed: true,
                exceptions: profile.DomainExceptions);
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions
        {
            WriteIndented = true, Converters = { new JsonStringEnumConverter() }
        }));
        return results.Any(result => result.Passed && result.Scenario.StartsWith("Контроль · ")) ? 0 : 1;
    }
    catch (OperationCanceledException) { return 130; }
    catch (Exception error) when (error is IOException or JsonException or FormatException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(error.Message);
        return 2;
    }
}

return args.Length > 0 && args[0] == "proxy"
    ? await ConnectProxy.RunAsync(args)
    : await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    bool compare = args.Length == 5 && args[0] == "compare";
    bool fetch = args.Length == 6 && args[0] == "fetch";
    int offset = compare || fetch ? 1 : 0;
    int fallbackIndex = 0;
    if (!(compare || fetch || args.Length == 3) ||
        !ParseIndex(args[offset], out int primaryIndex) ||
        (offset == 1 && (!ParseIndex(args[2], out fallbackIndex) || fallbackIndex == primaryIndex)) ||
        !IPAddress.TryParse(args[^ (fetch ? 3 : 2)], out var destination) ||
        destination.AddressFamily != AddressFamily.InterNetwork ||
        !Uri.TryCreate(args[^ (fetch ? 2 : 1)], UriKind.Absolute, out var url) ||
        url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0)
    {
        Console.Error.WriteLine("""
            ronet-probe <interface> <IPv4> <HTTPS URL>
            ronet-probe compare <direct interface> <Happ interface> <IPv4> <HTTPS URL>
            ronet-probe fetch <direct interface> <Happ interface> <IPv4> <HTTPS URL> <output file>
            """);
        return 2;
    }

    var primary = FindAdapter(primaryIndex);
    var fallback = offset == 1 ? FindAdapter(fallbackIndex) : null;
    if (primary is null || (offset == 1 && fallback is null))
    {
        Console.Error.WriteLine("All selected interfaces must be active and support IPv4.");
        return 2;
    }

    if (compare)
    {
        var results = await Task.WhenAll(
            RequestAsync(primaryIndex, primary.Name, destination, url),
            RequestAsync(fallbackIndex, fallback!.Name, destination, url));
        foreach (var result in results)
            Console.WriteLine(result.Report);
        return results.All(result => result.Body is not null) ? 0 : 1;
    }

    var selected = await RequestAsync(primaryIndex, primary.Name, destination, url);
    Console.WriteLine(selected.Report);
    if (fetch && selected.Body is null)
    {
        selected = await RequestAsync(fallbackIndex, fallback!.Name, destination, url);
        Console.WriteLine(selected.Report);
    }

    if (selected.Body is null)
        return 1;
    if (fetch)
    {
        try
        {
            await using var output = new FileStream(args[^1], FileMode.CreateNew);
            await output.WriteAsync(selected.Body);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
    return 0;
}

static bool ParseIndex(string value, out int index) => int.TryParse(value, out index) && index > 0;

static NetworkInterface? FindAdapter(int index) =>
    NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
        adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.GetIPProperties().GetIPv4Properties()?.Index == index);

static async Task<(byte[]? Body, string Report)> RequestAsync(
    int index, string adapter, IPAddress destination, Uri url)
{
    string route = $"{index} ({adapter})";
    string? connection = null;
    using var handler = new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = await InterfaceSocket.ConnectAsync(
                index, destination, context.DnsEndPoint.Port, cancellationToken);
            connection = $"{socket.LocalEndPoint} -> {socket.RemoteEndPoint}";
            return new NetworkStream(socket, ownsSocket: true);
        }
    };

    using var client = new HttpClient(handler)
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    };
    var elapsed = Stopwatch.StartNew();
    try
    {
        using var response = await client.GetAsync(url);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        string report = $"{route} | {connection} | HTTP {(int)response.StatusCode} " +
            $"{response.Content.Headers.ContentType}, {body.Length} bytes, {elapsed.ElapsedMilliseconds} ms";
        if (!response.IsSuccessStatusCode)
            return (null, report);
        return (body, $"{report} | SHA-256 {Convert.ToHexString(SHA256.HashData(body))}");
    }
    catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
    {
        string stage = connection is null ? "TCP connect" : "HTTPS";
        return (null, $"{route} | {stage} failed after {elapsed.ElapsedMilliseconds} ms: {error.GetBaseException().Message}");
    }
}
