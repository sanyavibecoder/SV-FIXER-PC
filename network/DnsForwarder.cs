using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Ronet.Network;

/// <summary>
/// Local DNS server on 127.0.0.1:53 and [::1]:53 that answers over DNS-over-HTTPS. Russian providers intercept plain
/// DNS on port 53 (even to 1.1.1.1) and break names such as tr.rbxcdn.com or www.youtube.com; HTTPS they cannot rewrite.
/// Each DoH server is reached by a fixed IP, so the forwarder never needs DNS itself.
/// </summary>
public sealed class DnsForwarder : IAsyncDisposable
{
    internal sealed record Upstream(string Host, IPAddress[] Addresses)
    {
        public Uri Url { get; } = new($"https://{Host}/dns-query");
    }

    // Yandex last: it works inside Russia when foreign resolvers are blocked and does not filter YouTube or Roblox.
    internal static readonly Upstream[] Upstreams =
    [
        new("cloudflare-dns.com", [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("1.0.0.1")]),
        new("dns.google", [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4")]),
        new("dns.quad9.net", [IPAddress.Parse("9.9.9.9"), IPAddress.Parse("149.112.112.112")]),
        new("common.dot.dns.yandex.net", [IPAddress.Parse("77.88.8.8"), IPAddress.Parse("77.88.8.1")])
    ];

    private readonly CancellationTokenSource stop = new();
    private readonly List<Socket> sockets = [];
    private readonly List<Task> loops = [];
    private readonly HttpClient[] clients;
    private int preferred;

    public bool HasIPv6 { get; private set; }

    private DnsForwarder(Upstream[] upstreams)
    {
        clients = upstreams.Select(upstream => new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            ConnectCallback = (context, token) => ConnectAsync(upstream.Addresses, context.DnsEndPoint.Port, token)
        })
        {
            BaseAddress = upstream.Url,
            Timeout = TimeSpan.FromSeconds(4),
            MaxResponseContentBufferSize = 65535
        }).ToArray();
    }

    /// <summary>Starts listening; throws SocketException when port 53 on 127.0.0.1 is already taken.</summary>
    public static DnsForwarder Start() => Start(Upstreams, 53);

    internal static DnsForwarder Start(Upstream[] upstreams, int port)
    {
        var forwarder = new DnsForwarder(upstreams);
        try
        {
            forwarder.Listen(IPAddress.Loopback, port);
            try
            {
                forwarder.Listen(IPAddress.IPv6Loopback, port);
                forwarder.HasIPv6 = true;
            }
            catch (SocketException error) { Trace.WriteLine($"DNS [::1]:{port} недоступен: {error.Message}"); }
            return forwarder;
        }
        catch
        {
            forwarder.Shutdown();
            throw;
        }
    }

    private void Listen(IPAddress address, int port)
    {
        var udp = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        sockets.Add(udp);
        // Without this a client that went away makes the next ReceiveFrom on Windows fail with ConnectionReset.
        udp.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        udp.Bind(new IPEndPoint(address, port));
        var tcp = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        sockets.Add(tcp);
        tcp.Bind(new IPEndPoint(address, port));
        tcp.Listen(64);
        loops.Add(Task.Run(() => UdpLoopAsync(udp)));
        loops.Add(Task.Run(() => TcpLoopAsync(tcp)));
    }

    private async Task UdpLoopAsync(Socket udp)
    {
        var any = new IPEndPoint(udp.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        byte[] buffer = new byte[4096];
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try { received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            byte[] query = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
            var client = received.RemoteEndPoint;
            _ = Task.Run(async () =>
            {
                byte[]? answer = await AnswerAsync(query).ConfigureAwait(false);
                if (answer is null) return;
                // A UDP answer over 512 bytes is cut with TC set, so Windows asks again over TCP.
                if (answer.Length > 512 && !HasEdns(query)) answer = Truncated(query);
                try { await udp.SendToAsync(answer, SocketFlags.None, client, stop.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is SocketException or ObjectDisposedException or OperationCanceledException) { }
            });
        }
    }

    private async Task TcpLoopAsync(Socket listener)
    {
        while (!stop.IsCancellationRequested)
        {
            Socket connection;
            try { connection = await listener.AcceptAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = Task.Run(async () =>
            {
                using var stream = new NetworkStream(connection, ownsSocket: true);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                byte[] length = new byte[2];
                try
                {
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(10));
                        await stream.ReadExactlyAsync(length, idle.Token).ConfigureAwait(false);
                        byte[] query = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
                        await stream.ReadExactlyAsync(query, idle.Token).ConfigureAwait(false);
                        byte[]? answer = await AnswerAsync(query).ConfigureAwait(false);
                        if (answer is null) return;
                        byte[] framed = new byte[answer.Length + 2];
                        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)answer.Length);
                        answer.CopyTo(framed, 2);
                        await stream.WriteAsync(framed, idle.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or
                    EndOfStreamException or ObjectDisposedException) { }
            });
        }
    }

    /// <summary>Sends the query to the DoH servers, the last one that answered first; SERVFAIL when none answers.</summary>
    internal async Task<byte[]?> AnswerAsync(byte[] query)
    {
        if (query.Length < 12 || (query[2] & 0x80) != 0) return null;
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(query);
        // RFC 8484 asks for ID 0 so answers cache well; the client's ID is put back on the answer.
        byte[] wire = (byte[])query.Clone();
        wire[0] = wire[1] = 0;
        int first = Volatile.Read(ref preferred);
        byte[]? partial = null;
        for (int i = 0; i < clients.Length; i++)
        {
            int index = (first + i) % clients.Length;
            try
            {
                // Quad9 and Yandex answer only over HTTP/2; DefaultRequestVersion does not apply to a hand-built request.
                using var request = new HttpRequestMessage(HttpMethod.Post, "")
                {
                    Content = new ByteArrayContent(wire),
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                request.Headers.Accept.ParseAdd("application/dns-message");
                using var response = await clients[index].SendAsync(request, stop.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/dns-message")
                    continue;
                byte[] answer = await response.Content.ReadAsByteArrayAsync(stop.Token).ConfigureAwait(false);
                if (answer.Length < 12 || !answer.AsSpan(12).StartsWith(Question(query))) continue;
                // A server that cannot resolve at all (SERVFAIL, REFUSED) is skipped in favour of the next one.
                if ((answer[3] & 15) is 2 or 5) continue;
                BinaryPrimitives.WriteUInt16BigEndian(answer, id);
                // An alias with no address and no SOA is a chain the server failed to follow (seen for tr.rbxcdn.com).
                if (Incomplete(query, answer))
                {
                    partial ??= answer;
                    continue;
                }
                Volatile.Write(ref preferred, index);
                return answer;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException or SocketException)
            {
                if (stop.IsCancellationRequested) return null;
            }
        }
        return partial ?? Failure(query, 2);
    }

    internal static bool Incomplete(byte[] query, byte[] answer)
    {
        int questionEnd = 12 + Question(query).Length;
        if (questionEnd < 16 || questionEnd > query.Length) return false;
        ushort type = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(questionEnd - 4));
        if (type is not (1 or 28) || (answer[3] & 15) != 0) return false;
        int records = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(6));
        int authority = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(8));
        if (records == 0 || authority > 0) return false;
        int offset = questionEnd;
        bool alias = false;
        for (int i = 0; i < records; i++)
        {
            while (offset < answer.Length && answer[offset] != 0 && answer[offset] < 192) offset += answer[offset] + 1;
            offset += offset < answer.Length && answer[offset] >= 192 ? 2 : 1;
            if (offset + 10 > answer.Length) return false;
            ushort recordType = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(offset));
            if (recordType == type) return false;
            alias |= recordType == 5;
            offset += 10 + BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(offset + 8));
        }
        return alias;
    }

    /// <summary>For the support report: asks every DoH server directly for the name and says what came back.</summary>
    public static async Task<string[]> ProbeAsync(string host, CancellationToken token)
    {
        var query = new List<byte> { 0, 7, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in host.Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        query.AddRange([0, 0, 1, 0, 1]);
        byte[] wire = [.. query];
        return await Task.WhenAll(Upstreams.Select(async upstream =>
        {
            var forwarder = new DnsForwarder([upstream]);
            var clock = Stopwatch.StartNew();
            using var registration = token.Register(forwarder.stop.Cancel);
            try
            {
                byte[]? answer = await forwarder.AnswerAsync(wire).ConfigureAwait(false);
                long ms = clock.ElapsedMilliseconds;
                if (answer is null) return $"{upstream.Host}: нет ответа, {ms} мс";
                int rcode = answer[3] & 15;
                int records = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(6));
                string verdict = rcode == 2 ? "недоступен (нет соединения по HTTPS)" :
                    rcode != 0 ? $"ошибка DNS, код {rcode}" :
                    Incomplete(wire, answer) ? "только псевдоним, без адреса" :
                    records == 0 ? "пустой ответ" : $"работает, записей {records}";
                return $"{upstream.Host}: {verdict}, {ms} мс";
            }
            finally { forwarder.Shutdown(); }
        })).ConfigureAwait(false);
    }

    private static ReadOnlySpan<byte> Question(byte[] query)
    {
        int offset = 12;
        while (offset < query.Length && query[offset] != 0)
        {
            if (query[offset] >= 192) { offset += 1; break; }
            offset += query[offset] + 1;
        }
        return query.AsSpan(12, Math.Min(offset + 5, query.Length) - 12);
    }

    private static bool HasEdns(byte[] query) => query.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(10)) > 0;

    private static byte[] Truncated(byte[] query)
    {
        byte[] answer = Failure(query, 0);
        answer[2] |= 0x02;
        return answer;
    }

    // Header and question only, with QR set and the given RCODE.
    private static byte[] Failure(byte[] query, int rcode)
    {
        var question = Question(query);
        byte[] answer = new byte[12 + question.Length];
        query.AsSpan(0, 4).CopyTo(answer);
        answer[2] = (byte)(0x80 | (query[2] & 0x01));
        answer[3] = (byte)(0x80 | rcode);
        answer[5] = 1;
        question.CopyTo(answer.AsSpan(12));
        return answer;
    }

    private static async ValueTask<Stream> ConnectAsync(IPAddress[] addresses, int port, CancellationToken token)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException error)
            {
                socket.Dispose();
                last = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private void Shutdown()
    {
        stop.Cancel();
        foreach (var socket in sockets) socket.Dispose();
        foreach (var client in clients) client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (stop.IsCancellationRequested) return;
        Shutdown();
        try { await Task.WhenAll(loops).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }
}
