using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Ronet.Network;

if (args.FirstOrDefault() == EngineBroker.Mode)
    return await EngineBroker.RunAsync(args, AppContext.BaseDirectory, AppContext.BaseDirectory);

if (args is ["--process-fixture", var mode])
{
    if (mode == "wait")
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        return 0;
    }
    Console.OutputEncoding = Encoding.UTF8;
    Console.Error.Write(new string('ы', 128 * 1024));
    Console.Out.Write("Отказано в доступе.");
    return 5;
}

if (args is ["--check-engine-cache", var bundledEngine])
{
    await EngineCacheChecks.RunAsync(bundledEngine);
    return 0;
}

if (args is ["--check-catalog", var package])
{
    string directory = Path.GetFullPath(package);
    var mixed = new[] { BypassProfiles.Default, BypassProfiles.All }.SelectMany(targets =>
        Enum.GetValues<BypassTargets>().SelectMany(target => BypassProfiles.Variants(BypassProfiles.For(targets)[0], target)));
    var custom = BypassProfiles.For(BypassProfiles.All)
        .Select(strategy => BypassProfiles.WithExceptions(strategy, ["www.youtube.com", "discord.com"]));
    var strategies = BypassProfiles.Catalog.Concat(mixed).Concat(custom).DistinctBy(strategy => strategy.Id).ToArray();
    foreach (var strategy in strategies)
    {
        using var timeoutPerProfile = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var info = new ProcessStartInfo(Path.Combine(directory, "winws.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Test the argument parser under the caller's token without prompting for UAC.
        info.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
        info.ArgumentList.Add("--dry-run");
        foreach (string argument in strategy.Arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start dry-run.");
        var stdout = process.StandardOutput.ReadToEndAsync(timeoutPerProfile.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeoutPerProfile.Token);
        try { await process.WaitForExitAsync(timeoutPerProfile.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); throw; }
        Check(process.ExitCode == 0, $"{strategy.Id} dry-run failed: {await stderr} {await stdout}");
    }
    Console.WriteLine($"winws accepted {strategies.Length} standard and mixed profiles in dry-run.");
    return 0;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
EngineCacheChecks.CheckIdentityAndAccess();
await CheckDohFallbackAsync(timeout.Token);
await CheckDnsForwarderAsync();
await CheckDnsAddressFallbackAsync(timeout.Token);
await CheckProtectedDnsAsync(timeout.Token);
CheckDnsPolicy();
await CheckDnsProcessAsync();
await CheckProxyAsync(timeout.Token);
await CheckRoutingAsync(timeout.Token);
await TcpConnectionRaceChecks.RunAsync(timeout.Token);
await CheckPortConflictAsync();
CheckValidation();
CheckSystemProfile();
CheckDiscordVoiceProfiles();
CheckRecovery();
CheckBypassHealth();
CheckTelegramBridge();
CheckRuRoutes();
await CheckBrokerAsync(timeout.Token);
ConflictDiagnosticsChecks.Run();
StrategyTunerChecks.Run();
YouTubeDiagnosticsChecks.Run();
JournalChecks.Run();
RobloxExtensionChecks.Run();
await DnsRecoveryChecks.RunAsync();
Console.WriteLine("Network regression checks passed.");
if (args.Contains("--live-dns")) await CheckLiveDnsForwarderAsync();
return 0;

static void CheckSystemProfile()
{
    var old = JsonSerializer.Deserialize<NetworkProfile>(
        """{"HappFallback":true,"PreferHappForYouTube":true,"Doh":["https://dns.example/dns 192.0.2.1"]}""")!;
    var standalone = old.ForSystemBypass();
    Check(!standalone.HappFallback && !standalone.PreferHappForYouTube && standalone.Doh is null,
        "Legacy proxy settings must not carry over into system bypass.");
    Check(standalone.Targets == BypassProfiles.Default && standalone.Mode == BypassMode.Standard,
        "A legacy profile must default to standard standalone bypass.");
    var youtube = BypassProfiles.For(BypassTargets.YouTube);
    Check(youtube.Length > 2 && youtube.All(item => item.Arguments.All(arg =>
        !arg.Contains("discord", StringComparison.OrdinalIgnoreCase) && !arg.Contains("roblox", StringComparison.OrdinalIgnoreCase))),
        "A YouTube-only profile must exclude Discord and game rules.");
    Check(BypassProfiles.For(BypassTargets.Roblox).All(item =>
        item.Arguments.SkipWhile(arg => !arg.StartsWith("--filter-udp=49152", StringComparison.Ordinal))
            .TakeWhile(arg => arg != "--new").Contains("--ipset-ip=128.116.0.0/17")),
        "Roblox game UDP rules must restrict destination networks.");
    var basis = BypassProfiles.For(BypassProfiles.Default)[0];
    var mixture = BypassProfiles.Variants(basis, BypassTargets.Discord).First();
    Check(BypassProfiles.Find(mixture.Id)?.Arguments.SequenceEqual(mixture.Arguments) == true &&
        mixture.Arguments.Count(arg => arg.StartsWith("--wf-", StringComparison.Ordinal)) == 2,
        "The privileged process must reconstruct a mixed strategy with one shared capture.");
    var bound = EngineManager.BuildArguments(mixture, 20, dryRun: true);
    Check(bound[0] == "--dry-run" && bound[1] == "--wf-iface=20" && bound.Skip(2).SequenceEqual(mixture.Arguments) &&
        !EngineManager.BuildArguments(mixture, null, dryRun: false).Any(arg => arg.StartsWith("--wf-iface", StringComparison.Ordinal)),
        "winws must be bound to the direct adapter index when known and unbound otherwise.");
    Check(EngineManager.IsValidInterfaceArgument("--wf-iface=20") && !EngineManager.IsValidInterfaceArgument("--wf-iface=") &&
        !EngineManager.IsValidInterfaceArgument("--wf-iface=2.0") && !EngineManager.IsValidInterfaceArgument("--wf-iface=-1") &&
        !EngineManager.IsValidInterfaceArgument("--wf-iface=20 --x"), "--wf-iface must accept digits only.");
    Check(BypassProfiles.Find("mix-3-99") is null && BypassProfiles.Find("mix-03-01") is null,
        "The broker must reject invalid and noncanonical mixed profile IDs.");
    var first = BypassProfiles.For(BypassProfiles.All);
    Check(first[0].Family == "seqovl-4pda" && first[1].Family == "seqovl-alt2" && first[2].Family == "fakedsplit",
        "Flowseal families must be tried first.");
    string line(string id) => string.Join(' ', BypassProfiles.Find(id)!.Arguments);
    Check(line("seqovl-4pda-3").Contains("--dpi-desync-split-seqovl=568 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=tls_clienthello_4pda_to.bin") &&
        line("seqovl-4pda-3").Contains("--ip-id=zero --dpi-desync=multisplit --dpi-desync-split-seqovl=681") &&
        line("seqovl-alt2-3").Contains("--dpi-desync-split-seqovl=652 --dpi-desync-split-pos=2") &&
        line("fakedsplit-3").Contains("--dpi-desync=fake,fakedsplit --dpi-desync-repeats=6 --dpi-desync-fooling=ts --dpi-desync-fakedsplit-pattern=0x00") &&
        line("seqovl-4pda-3").Contains("--dpi-desync-fake-discord=ACTIVE_DISCORD_UDP.bin --dpi-desync-fake-stun=ACTIVE_DISCORD_UDP.bin"),
        "Flowseal family arguments must match upstream general*.bat.");
    Check(BypassProfiles.Catalog.All(item => item.Arguments.Count(arg => arg.StartsWith("--filter-tcp=", StringComparison.Ordinal) ||
            arg.StartsWith("--filter-udp=", StringComparison.Ordinal)) ==
        item.Arguments.Count(arg => arg.StartsWith("--ipset-exclude-ip=", StringComparison.Ordinal))),
        "Every rule must keep the local network guard.");
    Check(BypassProfiles.Catalog.All(item => !item.Arguments.Any(arg => arg.Contains("rbxcdn", StringComparison.Ordinal))),
        "rbxcdn.com must not be desynchronised.");
    var wide = BypassProfiles.Variants(BypassProfiles.Find("seqovl-4pda-3")!, BypassTargets.Discord)
        .First(item => item.Id.EndsWith("a", StringComparison.Ordinal) || item.Id.EndsWith("b", StringComparison.Ordinal));
    Check(BypassProfiles.Find(wide.Id)?.Id == wide.Id && BypassProfiles.Find("mix-3-0a") is not null && BypassProfiles.Find("mix-3-01") is not null,
        "Mixed ids must keep old digits and accept base-36 family characters.");
    var excepted = BypassProfiles.WithExceptions(mixture, BypassProfiles.ParseExceptions("YouTube.COM.\r\ndiscord.com youtube.com"));
    Check(BypassProfiles.Find(excepted.Id)?.Arguments.SequenceEqual(excepted.Arguments) == true &&
        excepted.Arguments.Count(arg => arg == "--hostlist-exclude-domains=discord.com,youtube.com") ==
        excepted.Arguments.Count(arg => arg.StartsWith("--hostlist-domains=", StringComparison.Ordinal)),
        "Domain exceptions must round-trip through the broker and apply to every domain-scoped rule.");
    Check(BypassProfiles.Variants(excepted, BypassTargets.Discord).All(item =>
        item.DomainExceptions.SequenceEqual(excepted.DomainExceptions)),
        "Changing strategy for one service must preserve exceptions.");
    Check(BypassProfiles.Find(mixture.Id + "~https://example.test") is null &&
        BypassProfiles.Find(mixture.Id + "~*.example.test") is null,
        "The broker must reject URL and wildcard arguments.");
    Check(excepted.Arguments.Count(arg => arg.StartsWith("--ipset-exclude-ip=", StringComparison.Ordinal)) ==
        excepted.Arguments.Count(arg => arg.StartsWith("--filter-tcp=", StringComparison.Ordinal) ||
            arg.StartsWith("--filter-udp=", StringComparison.Ordinal)), "Every flow rule must exclude local ranges.");
    var adapter = new Adapter("test", "test", 1, null, [], [], "scope");
    var now = DateTimeOffset.UtcNow;
    var saved = standalone with { Validations = new() { [NetworkProfile.StrategyKey(adapter, mixture.Targets)] =
        standalone.Validate(adapter, mixture, now) } };
    Check(saved.IsValidated(adapter, mixture, now) && !saved.IsValidated(adapter, youtube[0], now),
        "A profile verified for multiple services must not certify a different service set.");
}

static void CheckDiscordVoiceProfiles()
{
    var profiles = BypassProfiles.Catalog.Concat(new[]
    {
        BypassProfiles.Find("mix-7-081")!,
        BypassProfiles.Find("mix-15-018a")!,
        BypassProfiles.Find("mix-5-08")!
    });
    foreach (var profile in profiles)
    {
        bool discord = profile.Targets.HasFlag(BypassTargets.Discord);
        bool roblox = profile.Targets.HasFlag(BypassTargets.Roblox);
        string expectedCapture = (discord, roblox) switch
        {
            (true, true) => "--wf-udp=443,19294-19344,49152-65535",
            (true, false) => "--wf-udp=443,19294-19344,50000-65535",
            (false, true) => "--wf-udp=443,49152-65535",
            _ => "--wf-udp=443"
        };
        Check(profile.Arguments.Single(arg => arg.StartsWith("--wf-udp=", StringComparison.Ordinal)) == expectedCapture,
            $"{profile.Id}: capture must cover Discord voice ports without duplicating the Roblox range.");

        var legacy = UdpRule(profile, "19294-19344,50000-50100");
        var extended = UdpRule(profile, "50101-65535");
        if (!discord)
        {
            Check(legacy.Length == 0 && extended.Length == 0, $"{profile.Id}: Discord voice rules must be target-scoped.");
            continue;
        }
        Check(legacy.Contains("--filter-l7=discord,stun") && legacy.Contains("--dpi-desync-fake-stun=ACTIVE_DISCORD_UDP.bin"),
            $"{profile.Id}: keep STUN and Discord handling on the original voice ports.");
        Check(extended.Single(arg => arg.StartsWith("--filter-l7=", StringComparison.Ordinal)) == "--filter-l7=discord" &&
            extended.Contains("--dpi-desync=fake") && extended.Contains("--dpi-desync-fake-discord=ACTIVE_DISCORD_UDP.bin") &&
            extended.All(arg => !arg.StartsWith("--dpi-desync-any-protocol", StringComparison.Ordinal)),
            $"{profile.Id}: the additional range must handle Discord IP discovery only.");
        var excluded = extended.Single(arg => arg.StartsWith("--ipset-exclude-ip=", StringComparison.Ordinal)).Split('=')[1].Split(',');
        Check(excluded.Contains("192.168.0.0/16") && excluded.Contains("128.116.0.0/17"),
            $"{profile.Id}: extended Discord rule must exclude LAN and Roblox destinations.");
        if (roblox)
            Check(UdpRule(profile, "49152-65535").Contains("--ipset-ip=128.116.0.0/17"),
                $"{profile.Id}: Roblox keeps its own destination-scoped high-port rule.");
    }

    static string[] UdpRule(EngineStrategy profile, string ports) => profile.Arguments
        .SkipWhile(arg => arg != "--filter-udp=" + ports).TakeWhile(arg => arg != "--new").ToArray();
}

static void CheckDnsPolicy()
{
    Check(DnsPolicy.Matches("TR.RbxCdn.com.", "tr.rbxcdn.com") &&
        !DnsPolicy.Matches("test.tr.rbxcdn.com", "tr.rbxcdn.com"), "An NRPT FQDN must match only the exact host.");
    Check(DnsPolicy.Matches("tr.rbxcdn.com", ".RbxCdn.com.") &&
        DnsPolicy.Matches("rbxcdn.com", ".rbxcdn.com") &&
        !DnsPolicy.Matches("notrbxcdn.com", ".rbxcdn.com"), "NRPT suffixes must match on label boundaries.");
    Check(DnsPolicy.Matches("tr.rbxcdn.com", ".") && DnsPolicy.Matches("www.youtube.com", "www") &&
        !DnsPolicy.Matches("www.youtube.com", "ww"), "Default and flat-host prefix rules must match correctly.");

    var local = DnsPolicy.ParseRule("local", new[] { "tr.rbxcdn.com", ".not-a-match.test" }, "8.8.8.8; invalid",
        "Roblox DNS", "line one\r\nline two");
    var group = DnsPolicy.ParseRule("group", ".DISCORD.com, unrelated.test", new[] { "2001:db8::53", "2001:db8::53" }, null, null);
    string[] report = DnsPolicy.Describe(["www.youtube.com", "tr.rbxcdn.com", "discord.com"], [local, group], ["read failure"]);
    Check(report.Any(line => line.Contains("tr.rbxcdn.com") && line.Contains("local") && line.Contains("8.8.8.8")) &&
        report.Any(line => line.Contains("discord.com") && line.Contains("group") && line.Contains("2001:db8::53")) &&
        report.Any(line => line.Contains("line one line two")) && report.Contains("read failure") &&
        report.All(line => !line.Contains("unrelated.test") && !line.Contains(".not-a-match.test") && !line.Contains("invalid")),
        "The report must show matching namespaces, source, servers, metadata and partial read errors.");
    Check(group.Servers.Length == 1 && DnsPolicy.Describe(["www.youtube.com"], [local], []).Length == 2,
        "DNS server lists must be deduplicated, and unrelated rules must not be reported.");
}

static async Task CheckDohFallbackAsync(CancellationToken token)
{
    var adapter = new Adapter("test", "test", 1, 1, [], [], "test");
    var resolver = new DnsResolver(["https://bad.test/dns 127.0.0.1", "https://good.test/dns 127.0.0.1"],
        (_, endpoint) => new DnsHandler(endpoint.Url.Host == "good.test"));
    var addresses = await resolver.ResolveAsync(adapter, "example.test", token);
    Check(addresses.SequenceEqual([IPAddress.Parse("192.0.2.10")]),
        "Invalid DNS data must use the next resolver and preserve a working address family.");
}

static async Task CheckProxyAsync(CancellationToken token)
{
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    using var origin = new TcpListener(IPAddress.Loopback, 0);
    origin.Start();
    var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var proxy = ConnectProxy.ListenAsync(0, ConnectAsync, port => ready.SetResult(port), _ => { }, stop.Token);
    try
    {
        int port = await ready.Task.WaitAsync(token);
        using (var bad = await SendConnectAsync(port, "dns.test"))
        {
            string rejected = await ReadHeaderAsync(bad.GetStream(), token);
            Check(rejected.StartsWith("HTTP/1.1 502 "), "A malformed DNS reply must produce a CONNECT failure.");
        }
        using (var unexpected = await SendConnectAsync(port, "fault.test"))
        {
            int bytes = await unexpected.GetStream().ReadAsync(new byte[1], token);
            Check(bytes == 0, "An unexpected client fault must close that client.");
        }
        using var good = await SendConnectAsync(port, "good.test");
        using var server = await origin.AcceptTcpClientAsync(token);
        string accepted = await ReadHeaderAsync(good.GetStream(), token);
        Check(accepted.StartsWith("HTTP/1.1 200 "), "A subsequent client must still establish a tunnel.");
        await good.GetStream().WriteAsync("request"u8.ToArray(), token);
        await server.GetStream().WriteAsync("response"u8.ToArray(), token);
        var receivedRequest = new byte[7];
        var receivedResponse = new byte[8];
        await server.GetStream().ReadExactlyAsync(receivedRequest, token);
        await good.GetStream().ReadExactlyAsync(receivedResponse, token);
        Check(receivedRequest.AsSpan().SequenceEqual("request"u8) &&
            receivedResponse.AsSpan().SequenceEqual("response"u8), "CONNECT must relay bytes in both directions.");
        var diagnostics = new Diagnostics(new Routing(new()));
        var results = await diagnostics.RunThroughProxyAsync(port, null, token);
        Check(results.Any(result => result.Scenario == Diagnostics.YouTubeSite &&
            result.Stage == ProbeStage.Proxy && result.Failure == Failure.Refused),
            "An HTTP 502 from the proxy must be reported at the CONNECT stage.");
        await stop.CancelAsync();
        await proxy.WaitAsync(token);
    }
    finally
    {
        await stop.CancelAsync();
        await proxy.WaitAsync(token);
    }

    async Task<(Socket Socket, string Route)> ConnectAsync(string host, CancellationToken ct)
    {
        if (host == "dns.test") throw new InvalidDataException("Malformed DNS reply.");
        if (host == "fault.test") throw new InvalidOperationException("Unexpected client failure.");
        if (host != "good.test") throw new IOException("Test proxy refuses external destinations.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(origin.LocalEndpoint, ct);
            return (socket, "loopback");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    async Task<TcpClient> SendConnectAsync(int port, string host)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n"), token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken token)
{
    var header = new byte[1024];
    for (int i = 0; i < header.Length; i++)
    {
        await stream.ReadExactlyAsync(header.AsMemory(i, 1), token);
        if (i >= 3 && header.AsSpan(i - 3, 4).SequenceEqual("\r\n\r\n"u8))
            return Encoding.ASCII.GetString(header, 0, i + 1);
    }
    throw new InvalidDataException("Response header too long.");
}

static void CheckValidation()
{
    var legacy = JsonSerializer.Deserialize<NetworkProfile>("""{"Strategies":{"network":"multisplit"}}""")!;
    var strategy = EngineManager.Strategies[0];
    var adapter = new Adapter("test", "test", 1, null, ["192.0.2.1"], [], "network");
    var now = DateTimeOffset.UtcNow;
    Check(!legacy.IsValidated(adapter, strategy, now), "Legacy preferences must not count as verified evidence.");
    var profile = legacy with { Validations = new() { [adapter.NetworkKey] = legacy.Validate(adapter, strategy, now) } };
    Check(profile.IsValidated(adapter, strategy, now), "Fresh matching evidence must count.");
    Check(!profile.IsValidated(adapter, strategy, now.AddDays(7)), "Expired evidence must not count.");
    Check(!profile.IsValidated(adapter, strategy with { Version = "updated" }, now), "Engine updates must invalidate evidence.");
    Check(!profile.IsValidated(adapter with { Addresses = ["192.0.2.2"] }, strategy, now),
        "Changed adapter addresses must invalidate evidence.");
}

static async Task CheckRoutingAsync(CancellationToken token)
{
    var direct = new Adapter("direct", "Direct", 1, null, ["192.0.2.1"], [], "direct");
    var happ = new Adapter("happ", "Happ", 2, null, ["192.0.2.2"], [], "happ");
    NetworkSnapshot current = new([direct], direct, happ);
    var routing = new Routing(new(), null, _ => current, (adapter, host, _, _) =>
    {
        if (adapter == direct && host == "bad.test")
            throw new RouteException(ProbeStage.Dns, Failure.Dns, "Test DNS failure.");
        return Task.FromResult(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
    });

    for (int i = 0; i < 2; i++)
    {
        var fallback = await routing.ConnectAsync("bad.test", token);
        using var socket = fallback.Socket;
        Check(fallback.Route == happ.Name, "DNS failure must use the permitted fallback.");
    }
    var good = await routing.ConnectAsync("good.test", token);
    using (good.Socket)
        Check(good.Route == direct.Name, "The fallback for a broken hostname must not affect other hostnames.");

    var measured = routing.Snapshot;
    var now = DateTimeOffset.UtcNow;
    Check(routing.RecordDiagnostics(measured,
    [
        new(Diagnostics.DiscordGateway, "Прямой · Direct", ProbeStage.Tls, Failure.Timeout, TimeSpan.Zero, now, ""),
        new(Diagnostics.DiscordGateway, "Happ · Happ", ProbeStage.Complete, Failure.None, TimeSpan.Zero, now, "")
    ]), "Measurements on the current network must be accepted.");
    var discord = await routing.ConnectAsync("discord.com", token);
    using (discord.Socket)
        Check(discord.Route == happ.Name, "A measured TLS failure must prefer the verified fallback immediately.");

    current = new([], null, happ);
    Check(routing.Refresh(), "Loss of the physical adapter must be detected.");
    current = new([direct], direct, happ);
    Check(routing.Refresh(), "Reconnection must be detected.");
    Check(!routing.RecordDiagnostics(measured, []),
        "Measurements taken before a disconnect must be rejected even after reconnecting to the same network.");
}

static async Task CheckPortConflictAsync()
{
    using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    occupied.Start();
    int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
    await using var session = new ConnectionSession(new Routing(new()), port, _ => { });
    await session.StartAsync();
    Check(session.Status.State == ConnectionState.Error, "An occupied port must be reported as a start error.");
    occupied.Stop();
    await session.StartAsync();
    Check(session.IsRunning, "The session must be restartable after releasing the occupied port.");
    await session.StopAsync();
    Check(session.Status.State == ConnectionState.Stopped, "The restarted listener must stop cleanly.");
}

static void CheckRecovery()
{
    var clock = new TestClock();
    var recovery = new EngineRecovery(clock);
    recovery.Started();
    recovery.ScheduleAfterExit("strategy");
    foreach (int seconds in new[] { 5, 10, 20 })
    {
        clock.Now += TimeSpan.FromSeconds(seconds - 1);
        Check(recovery.BeginIfDue(true) is null, "Recovery must wait for its deadline.");
        clock.Now += TimeSpan.FromSeconds(1);
        Check(recovery.BeginIfDue(false) is null, "Recovery must wait for an available adapter.");
        Check(recovery.BeginIfDue(true) == "strategy", "Recovery must retry after the deadline.");
        recovery.StartFailed("strategy");
    }
    Check(recovery.Strategy is null, "Recovery must stop after three consecutive failures.");
}

static void CheckBypassHealth()
{
    var clock = new TestClock();
    var health = new BypassHealth(clock);
    ProbeResult Control(bool passed) => new("Контроль · test", "test", passed ? ProbeStage.Complete : ProbeStage.Tcp,
        passed ? Failure.None : Failure.Timeout, TimeSpan.Zero, clock.Now, "");
    ProbeResult Failed(string scenario) => new(scenario, "test", ProbeStage.Tls, Failure.Timeout, TimeSpan.Zero, clock.Now, "");
    var discord = Failed(Diagnostics.DiscordGateway);
    var youtube = Failed(Diagnostics.YouTubeSite);
    Check(health.Observe("profile", [Control(true), discord]) is null, "One failure must not restart the engine.");
    Check(health.Observe("profile", [Control(true), discord]) is null, "Immediate duplicate checks must not count.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("profile", [Control(false), discord]) is null, "A wider outage must not start a repair.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("profile", [Control(true), discord]) is null, "A failed control must clear the failure streak.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("profile", [Control(true), youtube]) is null, "Different failing scenarios must not count as repeats.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("profile", [Control(true), youtube])?.SetEquals([Diagnostics.YouTubeSite]) == true,
        "Two spaced failures with a healthy control must repair the affected scenario.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("changed", [Control(true), discord]) is null, "A changed route must clear the failure streak.");
    clock.Now += TimeSpan.FromSeconds(30);
    Check(health.Observe("changed", [Control(true), discord]) is null, "A second repair must wait through the cooldown.");
    clock.Now += TimeSpan.FromMinutes(10);
    Check(health.Observe("changed", [Control(true), discord])?.SetEquals([Diagnostics.DiscordGateway]) == true,
        "Persistent failures may be repaired again after the cooldown.");
}

static async Task CheckBrokerAsync(CancellationToken token)
{
    await CheckPeerAsync(Environment.ProcessId, expectedCode: 0);
    await CheckPeerAsync(int.MaxValue, expectedCode: 2);

    async Task CheckPeerAsync(int claimedParent, int expectedCode)
    {
        string name = "SV-FIXER-PC-engine-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(DnsHandler).Assembly.Location);
        info.ArgumentList.Add(EngineBroker.Mode);
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(claimedParent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var worker = Process.Start(info) ?? throw new IOException("Could not start broker test worker.");
        await pipe.WaitForConnectionAsync(token);
        if (expectedCode == 0)
        {
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            await writer.WriteLineAsync("start unknown".AsMemory(), token);
            await writer.FlushAsync(token);
            var denied = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(denied.Error is not null && denied.Strategy is null, "Broker must reject unknown strategies.");

            await writer.WriteLineAsync("status".AsMemory(), token);
            await writer.FlushAsync(token);
            var status = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(status.Error is null && status.Strategy is null, "Broker must report its idle status.");
            Check(status.Dns is { IPv4Listener: false, IPv6Listener: false, Configured: false, Error: null } &&
                status.Events is { Length: 0 }, "Idle DNS and the event batch must cross the named pipe.");

            await writer.WriteLineAsync("dns-apply".AsMemory(), token);
            await writer.FlushAsync(token);
            var dns = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(dns.Error?.Contains("сначала включи обход", StringComparison.Ordinal) == true &&
                dns.Dns is { IPv4Listener: false, IPv6Listener: false, Configured: false } && dns.Dns.Error == dns.Error,
                "A rejected DNS command must preserve the error and leave the reported listener off.");

            await writer.WriteLineAsync("dns-restore".AsMemory(), token);
            await writer.FlushAsync(token);
            var restored = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(restored.Error is null && restored.Strategy is null &&
                restored.Dns is { IPv4Listener: false, IPv6Listener: false, RestorePending: false, Error: null },
                "Recovery must work through an idle broker without launching winws or a DNS listener.");

            await writer.WriteLineAsync("ru-apply https://example.ru".AsMemory(), token);
            await writer.FlushAsync(token);
            var invalidRoute = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(invalidRoute.Error?.Contains("доменные имена", StringComparison.Ordinal) == true && invalidRoute.Strategy is null,
                "The broker must reject malformed domains before applying routes.");

            await writer.WriteLineAsync("ru-apply example.ru".AsMemory(), token);
            await writer.FlushAsync(token);
            var idleRoute = JsonSerializer.Deserialize<EngineBroker.Reply>((await reader.ReadLineAsync(token))!)!;
            Check(idleRoute.Error == "Сначала включи обход." && idleRoute.Strategy is null,
                "The broker must recognize a valid list and require an active engine.");
        }
        pipe.Disconnect();
        await worker.WaitForExitAsync(token);
        Check(worker.ExitCode == expectedCode, "Broker must validate its parent PID and exit on disconnect.");
    }
}

static async Task CheckProtectedDnsAsync(CancellationToken token)
{
    var v6Only = new DnsFix.Target("test", "IPv6", null, 8);
    Check(v6Only.Matches([IPAddress.IPv6Loopback]) && !v6Only.Matches([IPAddress.Loopback]),
        "An IPv6-only adapter must use ::1 and does not require IPv4.");
    var dualStack = v6Only with { IPv4 = 8 };
    Check(dualStack.Matches([IPAddress.Loopback, IPAddress.IPv6Loopback]) &&
        !dualStack.Matches([IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("1.1.1.1")]),
        "Protected DNS requires the local servers without a plaintext fallback.");

    using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        { ExclusiveAddressUse = true };
    occupied.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    occupied.Listen(1);
    int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;
    try
    {
        await using var forwarder = DnsForwarder.Start([], port);
        throw new Exception("A TCP port conflict must block DoH setup.");
    }
    catch (InvalidOperationException error)
    {
        Check(error.Message.Contains($"TCP 127.0.0.1:{port}", StringComparison.Ordinal) &&
            error.Message.Contains("код Windows", StringComparison.Ordinal), "The bind error must include the endpoint and Windows code.");
    }
    using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
    udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
    if (Socket.OSSupportsIPv6)
    {
        await using var v6Forwarder = DnsForwarder.Start([], port, requireV4: false, requireV6: true);
        Check(v6Forwarder.HasIPv6 && !v6Forwarder.HasIPv4, "An IPv4 conflict must not prevent an IPv6-only listener.");
        try
        {
            await v6Forwarder.VerifyUpstreamAsync(token);
            throw new Exception("A bind alone must not pass the upstream check.");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("Проверка DoH", StringComparison.Ordinal), "The upstream failure must identify the stage.");
        }
    }

    var events = new EngineBroker.EventBuffer();
    for (int i = 0; i < 50; i++) events.Add($"winws: {i}");
    var exit = new EngineExit("test", 9, "неожиданная остановка", DateTimeOffset.Now, Unexpected: true);
    var original = new EngineBroker.Reply(null, null, "Отказано в доступе.", Dns: new(false, false, false, true, "test", "код Windows 5"),
        LastExit: exit, Events: events.Drain());
    var copy = JsonSerializer.Deserialize<EngineBroker.Reply>(JsonSerializer.Serialize(original));
    Check(copy is not null && copy.Dns == original.Dns && copy.LastExit == exit && copy.Error == original.Error &&
        copy.Events is { Length: 48 } && copy.Events[0] == "winws: 2" && events.Drain().Length == 0,
        "Replies must retain the DNS, exit and error details and deliver each bounded batch of logs once.");
}

static async Task CheckDnsProcessAsync()
{
    var result = await DnsFix.RunProcessAsync(Fixture("output"), TimeSpan.FromSeconds(10), CancellationToken.None);
    Check(result.Code == 5 && result.Stdout == "Отказано в доступе." && result.Stderr == new string('ы', 128 * 1024),
        "Both redirected pipes must be drained concurrently and decoded with the configured encoding.");
    var elapsed = Stopwatch.StartNew();
    try
    {
        await DnsFix.RunProcessAsync(Fixture("wait"), TimeSpan.FromMilliseconds(500), CancellationToken.None);
        throw new Exception("A child keeping both pipes open must time out.");
    }
    catch (TimeoutException)
    {
        Check(elapsed.Elapsed < TimeSpan.FromSeconds(5), "Timeout must bound the process and both pipe reads.");
    }

    static ProcessStartInfo Fixture(string mode)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(DnsHandler).Assembly.Location);
        info.ArgumentList.Add("--process-fixture");
        info.ArgumentList.Add(mode);
        return info;
    }
}

static void CheckTelegramBridge()
{
    // NIST SP 800-38A F.5.1 CTR-AES128, fed in uneven chunks
    byte[] key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
    byte[] iv = Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
    byte[] data = Convert.FromHexString("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51");
    using (var ctr = new TelegramBridge.Ctr(key, iv))
    {
        int[] cuts = [0, 3, 3, 17, 18, 32];
        for (int i = 1; i < cuts.Length; i++) ctr.Apply(data.AsSpan(cuts[i - 1], cuts[i] - cuts[i - 1]));
    }
    Check(Convert.ToHexStringLower(data) == "874d6191b620e3261bef6864990db6ce9806f66b7970fdff8617187bb9fffdff", "CTR keystream differs from the NIST vector");

    // A long stream across keystream refills and a counter carry matches a block-at-a-time reference
    byte[] carryIv = Convert.FromHexString("000000000000000000000000fffffffe");
    byte[] longData = new byte[5000];
    new Random(11).NextBytes(longData);
    byte[] expected = (byte[])longData.Clone();
    using (var aes = System.Security.Cryptography.Aes.Create())
    {
        aes.Key = key;
        byte[] counter = (byte[])carryIv.Clone();
        for (int offset = 0; offset < expected.Length; offset += 16)
        {
            byte[] block = aes.EncryptEcb(counter, System.Security.Cryptography.PaddingMode.None);
            for (int i = 0; i < 16 && offset + i < expected.Length; i++) expected[offset + i] ^= block[i];
            for (int k = 15; k >= 0 && ++counter[k] == 0; k--) { }
        }
    }
    using (var ctr = new TelegramBridge.Ctr(key, carryIv))
    {
        int position = 0;
        foreach (int size in new[] { 1, 15, 511, 512, 513, 1000, 7, 2441 })
        {
            ctr.Apply(longData.AsSpan(position, size));
            position += size;
        }
        Check(position == longData.Length && longData.AsSpan().SequenceEqual(expected), "CTR keystream differs across refills");
    }

    byte[] secret = TelegramBridge.NewSecret();
    Check(secret.Length == 16, "secret must be 16 bytes");
    byte[] init = new byte[64];
    new Random(7).NextBytes(init);
    init[56] = init[57] = init[58] = init[59] = 0xDD;
    init[60] = 2;
    init[61] = 0;
    byte[] plain = (byte[])init.Clone();
    byte[] rawKey = System.Security.Cryptography.SHA256.HashData([.. init.AsSpan(8, 32), .. secret]);
    using (var enc = new TelegramBridge.Ctr(rawKey, init.AsSpan(40, 16))) enc.Apply(plain);
    Array.Copy(plain, 56, init, 56, 8);
    using (var hello = TelegramBridge.ParseClient(init, secret))
    {
        Check(hello is { Dc: 2, Tag: 0xDD }, "client handshake was not parsed as dc 2 with tag dd");
        var relay = TelegramBridge.RelayInit(hello!.Plain, hello.Dc);
        Check(relay.Length == 64 && relay[0] != 0xEF, "relay header is malformed");
    }
    Check(TelegramBridge.ParseClient(init, TelegramBridge.NewSecret()) is null, "handshake with a wrong secret was accepted");
    Check(TelegramBridge.Link([0xAB, 0x01], 1234) == "tg://proxy?server=127.0.0.1&port=1234&secret=ddab01", "unexpected tg link");
    Check(TelegramBridge.Link(secret).StartsWith("tg://proxy?server=127.0.0.1&port=21441&secret=dd") && TelegramBridge.Link(secret).Length == 48 + 32, "unexpected default tg link");
}

static void CheckRuRoutes()
{
    Check(System.Runtime.InteropServices.Marshal.SizeOf<RuRoutes.MibIpForwardRow2>() == 104, "MIB_IPFORWARD_ROW2 must be 104 bytes");
    var parsed = RuRoutes.Parse(string.Join(Environment.NewLine, "5.3.0.0/16", "10.0.0.0/8", "192.168.1.0/24", "5.3.0.1/16", "8.8.8.0/7", "1.2.3.0/4", "abc/24", "::1/128", "31.13.64.0/18"));
    Check(parsed.Count == 2, "only valid public IPv4 networks must be accepted, got " + parsed.Count);
    Check(parsed[0] == (0x05030000u, 16), "unexpected first network");
    var row = RuRoutes.Row(7, IPAddress.Parse("192.168.0.1"), 0x05030000u, 16);
    Check(row.InterfaceIndex == 7 && row.DestinationPrefix.PrefixLength == 16 && row.DestinationPrefix.Prefix.Family == 2, "unexpected route row");
    Check(row.DestinationPrefix.Prefix.V4Address == BitConverter.ToUInt32([5, 3, 0, 0], 0), "prefix must be in network byte order");
    Check(row.NextHop.V4Address == BitConverter.ToUInt32([192, 168, 0, 1], 0), "gateway must be in network byte order");

    var domains = RuRoutes.ParseDomains("Example.RU.\r\nпример.рф, example.ru\twww.sber.ru");
    Check(domains.SequenceEqual(["example.ru", "www.sber.ru", "xn--e1afmkfd.xn--p1ai"]),
        "Additional names must be normalized, IDN-encoded and deduplicated.");
    foreach (string invalid in new[] { "https://example.ru", "example.ru:80", "*.example.ru", "example..ru", "-bad.ru",
                 "127.0.0.1", "[::1]", "localhost", "example.ru/path", new string('x', 4097),
                 string.Join('\n', Enumerable.Range(1, 17).Select(i => $"www{i}.example.ru")) })
    {
        try { RuRoutes.ParseDomains(invalid); }
        catch (FormatException) { continue; }
        throw new InvalidOperationException("Invalid additional domain list was accepted.");
    }
    var defaults = RuRoutes.HostsFor([]);
    var hosts = RuRoutes.HostsFor(domains);
    Check(defaults.Contains("esia.gosuslugi.ru") && defaults.All(hosts.Contains) && hosts.Count(host => host == "www.sber.ru") == 1 &&
        hosts.Except(defaults).SequenceEqual(["example.ru", "xn--e1afmkfd.xn--p1ai"]),
        "Route resolution must retain the default hosts and only add explicitly listed names.");
    Check(RuRoutes.HostsFor(RuRoutes.ParseDomains(" ")).SequenceEqual(defaults) && !RuRoutes.PublicAddress(IPAddress.Loopback),
        "Clearing the list must restore the default resolution set, with non-public answers excluded.");

    string directory = Path.Combine(Path.GetTempPath(), "sv-fixer-ru-routes-" + Guid.NewGuid().ToString("N"));
    var profiles = new Profiles(directory);
    Check(profiles.Load().RuDirectDomains.Length == 0, "Existing profiles default to no additional domains.");
    try
    {
        profiles.Save(new NetworkProfile(DomainExceptions: ["youtube.com"], RuDirect: false) { RuDirectDomains = domains });
        var profile = profiles.Load().ForSystemBypass();
        Check(!profile.RuDirect && profile.RuDirectDomains.SequenceEqual(domains) && profile.DomainExceptions!.SequenceEqual(["youtube.com"]),
            "Additional direct domains must be persisted independently of bypass exceptions and the activation switch.");
    }
    finally
    {
        File.Delete(Path.Combine(directory, "network.json"));
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task CheckDnsForwarderAsync()
{
    // Offline: every upstream refuses, so the client still gets an answer (SERVFAIL) with its own ID, over UDP and TCP.
    DnsForwarder.Upstream[] dead = [new("dead.invalid", [IPAddress.Loopback])];
    await using (var forwarder = DnsForwarder.Start(dead, 53531))
    {
        byte[] answer = await AskUdpAsync(53531, "tr.rbxcdn.com", 0x1234);
        Check(answer[0] == 0x12 && answer[1] == 0x34 && (answer[2] & 0x80) != 0 && (answer[3] & 15) == 2,
            "A forwarder without upstreams must answer SERVFAIL with the client's ID.");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, 53531);
        var stream = tcp.GetStream();
        byte[] query = Query("www.youtube.com", 0x4321);
        await stream.WriteAsync((byte[])[(byte)(query.Length >> 8), (byte)query.Length, .. query]);
        byte[] length = new byte[2];
        await stream.ReadExactlyAsync(length);
        byte[] reply = new byte[length[0] << 8 | length[1]];
        await stream.ReadExactlyAsync(reply);
        Check(reply[0] == 0x43 && reply[1] == 0x21, "The TCP answer must carry the client's ID.");
    }
}

static async Task CheckDnsAddressFallbackAsync(CancellationToken token)
{
    var cloudflare = new DnsForwarder.Upstream("cloudflare.test", []);
    var google = new DnsForwarder.Upstream("google.test", []);
    byte[] question = Query("Tr.Rbxcdn.com", 0x1234);
    byte[] questionOwner = [0xc0, 0x0c];
    byte[] aliasOwner = [3, (byte)'c', (byte)'d', (byte)'n', 0xc0, 0x0f]; // cdn.Rbxcdn.com
    byte[] v4 = [192, 0, 2, 10];
    byte[] v6 = IPAddress.Parse("2001:db8::10").GetAddressBytes();
    byte[] cname = Record(questionOwner, 5, aliasOwner);
    byte[] address = Record(aliasOwner, 1, v4);
    byte[] aaaa = Record(aliasOwner, 28, v6);
    byte[] unrelated = Record([4, (byte)'n', (byte)'o', (byte)'p', (byte)'e', 0xc0, 0x0f], 1, v4);
    byte[] soa = Record([0xc0, 0x0f], 6,
        [0xc0, 0x0f, 0xc0, 0x0f, 0, 0, 0, 1, 0, 0, 0, 60, 0, 0, 0, 60, 0, 0, 0, 60, 0, 0, 0, 30]);
    List<string> tried = [];
    bool checkingAssets = false;
    await using (var forwarder = new DnsForwarder([cloudflare, google], createHandler: upstream =>
        new DnsReplyHandler(query =>
        {
            if (!checkingAssets)
                return upstream == google ? Reply(query, 0, [Record(questionOwner, 1, v4)]) : Reply(query, 0, []);
            tried.Add(upstream.Host);
            return upstream == google ? Reply(query, 0, [], [soa]) : Reply(query, 0, [cname, address]);
        })))
    {
        await forwarder.VerifyUpstreamAsync(token);
        checkingAssets = true;
        var answer = await forwarder.AnswerAsync(question);
        Check(answer?.SequenceEqual(Reply(question, 0, [cname, address])) == true &&
            tried.SequenceEqual([google.Host, cloudflare.Host]),
            "Preferred Google NODATA must fall through to the address on the next upstream.");
        tried.Clear();
        await forwarder.AnswerAsync(question);
        Check(tried.SequenceEqual([cloudflare.Host]), "The successful upstream must become preferred.");
    }

    var aaaaQuestion = Query("Tr.Rbxcdn.com", 0x4567, 28);
    await CheckFallbackAsync(aaaaQuestion, query => Reply(query, 3, [cname], [soa]),
        query => Reply(query, 0, [aaaa, cname]), "AAAA must fall through NXDOMAIN and follow a CNAME regardless of record order.");
    await CheckFallbackAsync(question, query => Reply(query, 0, [cname]),
        query => Reply(query, 0, [cname, address]), "A CNAME-only answer must not stop fallback.");
    await CheckFallbackAsync(question, query => Reply(query, 0, [cname, unrelated]),
        query => Reply(query, 0, [cname, address]), "An unrelated address must not stop fallback.");
    await CheckFallbackAsync(question, query => Reply(query, 0, [Record(questionOwner, 5, questionOwner)]),
        query => Reply(query, 0, [cname, address]), "An alias cycle must not stop fallback.");
    await CheckFallbackAsync(question, _ => Reply(question, 0, [cname, address]),
        query => Reply(query, 0, [cname, address]), "The upstream response must match the zero wire ID.");
    await CheckFallbackAsync(question, _ => Reply(Query("bad.rbxcdn.com", 0), 0, [cname, address]),
        query => Reply(query, 0, [cname, address]), "The upstream response must match the question name.");
    tried.Clear();
    await using (var negatives = new DnsForwarder([google, cloudflare], createHandler: upstream => new DnsReplyHandler(query =>
    {
        tried.Add(upstream.Host);
        return upstream == google ? Reply(query, 0, [cname], [soa]) : Reply(query, 3, [], [soa]);
    })))
    {
        byte[]? answer = await negatives.AnswerAsync(question);
        Check(answer?.SequenceEqual(Reply(question, 0, [cname], [soa])) == true &&
            tried.SequenceEqual([google.Host, cloudflare.Host]),
            "When no upstream resolves the name, preserve the first usable negative answer and its TTL.");
    }

    async Task CheckFallbackAsync(byte[] query, Func<byte[], byte[]> first, Func<byte[], byte[]> second, string message)
    {
        tried.Clear();
        await using var forwarder = new DnsForwarder([google, cloudflare], createHandler: upstream => new DnsReplyHandler(wire =>
        {
            tried.Add(upstream.Host);
            return upstream == google ? first(wire) : second(wire);
        }));
        byte[]? answer = await forwarder.AnswerAsync(query);
        Check(answer?.SequenceEqual(second(query)) == true && DnsForwarder.HasAddressAnswer(query, answer) &&
            tried.SequenceEqual([google.Host, cloudflare.Host]), message);
    }

    static byte[] Reply(byte[] query, byte code, byte[][] answers, byte[][]? authority = null)
    {
        byte[] reply = [.. query, .. answers.SelectMany(record => record), .. (authority ?? []).SelectMany(record => record)];
        reply[2] = 0x81;
        reply[3] = (byte)(0x80 | code);
        reply[7] = (byte)answers.Length;
        reply[9] = (byte)(authority?.Length ?? 0);
        return reply;
    }

    static byte[] Record(byte[] owner, byte type, byte[] data) =>
        [.. owner, 0, type, 0, 1, 0, 0, 0, 60, 0, (byte)data.Length, .. data];
}

static async Task CheckLiveDnsForwarderAsync()
{
    for (int i = 0; i < DnsForwarder.Upstreams.Length; i++)
    {
        var upstream = DnsForwarder.Upstreams[i];
        await using var single = DnsForwarder.Start([upstream], 53540 + i);
        byte[] reply = await AskUdpAsync(53540 + i, "tr.rbxcdn.com", 9);
        Console.WriteLine($"DoH {upstream.Host}: RCODE {reply[3] & 15}, records {reply[6] << 8 | reply[7]}");
    }
    // Live: the real DoH servers resolve the names providers break.
    await using var real = DnsForwarder.Start(DnsForwarder.Upstreams, 53532);
    await real.VerifyUpstreamAsync(CancellationToken.None);
    foreach (string host in new[] { "tr.rbxcdn.com", "www.youtube.com", "discord.com" })
    {
        byte[] answer = await AskUdpAsync(53532, host, 7);
        int count = answer[6] << 8 | answer[7];
        Check(DnsForwarder.HasAddressAnswer(Query(host, 7), answer), $"DoH forwarder did not resolve {host}.");
        Console.WriteLine($"DoH forwarder: {host} -> {count} records");
    }

}

static async Task<byte[]> AskUdpAsync(int port, string host, ushort id)
{
    using var udp = new UdpClient(AddressFamily.InterNetwork);
    udp.Connect(IPAddress.Loopback, port);
    await udp.SendAsync(Query(host, id));
    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    return (await udp.ReceiveAsync(wait.Token)).Buffer;
}

static byte[] Query(string host, ushort id, byte type = 1)
{
    var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
    foreach (string label in host.Split('.')) { bytes.Add((byte)label.Length); bytes.AddRange(Encoding.ASCII.GetBytes(label)); }
    bytes.AddRange([0, 0, type, 0, 1]);
    return [.. bytes];
}

sealed class DnsReplyHandler(Func<byte[], byte[]> reply) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var query = await request.Content!.ReadAsByteArrayAsync(token);
        var content = new ByteArrayContent(reply(query));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        return new(HttpStatusCode.OK) { Content = content };
    }
}

sealed class DnsHandler(bool valid) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var query = await request.Content!.ReadAsByteArrayAsync(token);
        byte[] response = valid && query[^3] == 1
            ? [..query, 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 10]
            : [0];
        if (response.Length > 1)
        {
            response[2] = 0x81;
            response[3] = 0x80;
            response[7] = 1;
        }
        var content = new ByteArrayContent(response);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        return new(HttpStatusCode.OK) { Content = content };
    }
}

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Now.Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

