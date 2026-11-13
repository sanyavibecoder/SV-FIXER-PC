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
await CheckDohFallbackAsync(timeout.Token);
await CheckDnsForwarderAsync(args.Contains("--live-dns"));
await CheckProxyAsync(timeout.Token);
await CheckRoutingAsync(timeout.Token);
await CheckPortConflictAsync();
CheckValidation();
CheckSystemProfile();
CheckRecovery();
CheckBypassHealth();
CheckTelegramBridge();
CheckRuRoutes();
await CheckBrokerAsync(timeout.Token);
Console.WriteLine("Network regression checks passed.");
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
        }
        pipe.Disconnect();
        await worker.WaitForExitAsync(token);
        Check(worker.ExitCode == expectedCode, "Broker must validate its parent PID and exit on disconnect.");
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
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task CheckDnsForwarderAsync(bool live)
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
    byte[] question = Query("tr.rbxcdn.com", 1);
    byte[] aliasOnly = [.. question, 0xc0, 0x0c, 0, 5, 0, 1, 0, 0, 0, 60, 0, 2, 0xc0, 0x0c];
    aliasOnly[2] = 0x81; aliasOnly[3] = 0x80; aliasOnly[7] = 1;
    Check(DnsForwarder.Incomplete(question, aliasOnly), "A CNAME without an address must count as an incomplete answer.");
    byte[] withAddress = [.. aliasOnly, 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 1];
    withAddress[7] = 2;
    Check(!DnsForwarder.Incomplete(question, withAddress), "A CNAME followed by an address is a full answer.");
    if (!live) return;
    for (int i = 0; i < DnsForwarder.Upstreams.Length; i++)
    {
        var upstream = DnsForwarder.Upstreams[i];
        await using var single = DnsForwarder.Start([upstream], 53540 + i);
        byte[] reply = await AskUdpAsync(53540 + i, "tr.rbxcdn.com", 9);
        Console.WriteLine($"DoH {upstream.Host}: RCODE {reply[3] & 15}, records {reply[6] << 8 | reply[7]}");
    }
    // Live: the real DoH servers resolve the names providers break.
    await using var real = DnsForwarder.Start(DnsForwarder.Upstreams, 53532);
    foreach (string host in new[] { "tr.rbxcdn.com", "www.youtube.com", "discord.com" })
    {
        byte[] answer = await AskUdpAsync(53532, host, 7);
        int count = answer[6] << 8 | answer[7];
        Check((answer[3] & 15) == 0 && count > 0, $"DoH forwarder did not resolve {host}.");
        Console.WriteLine($"DoH forwarder: {host} -> {count} records");
    }

    static async Task<byte[]> AskUdpAsync(int port, string host, ushort id)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(IPAddress.Loopback, port);
        await udp.SendAsync(Query(host, id));
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return (await udp.ReceiveAsync(wait.Token)).Buffer;
    }

    static byte[] Query(string host, ushort id)
    {
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in host.Split('.')) { bytes.Add((byte)label.Length); bytes.AddRange(Encoding.ASCII.GetBytes(label)); }
        bytes.AddRange([0, 0, 1, 0, 1]);
        return [.. bytes];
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

