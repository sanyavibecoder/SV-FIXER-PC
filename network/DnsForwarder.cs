using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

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
        new("cloudflare-dns.com", [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("1.0.0.1"),
            IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("2606:4700:4700::1001")]),
        new("dns.google", [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4"),
            IPAddress.Parse("2001:4860:4860::8888"), IPAddress.Parse("2001:4860:4860::8844")]),
        new("dns.quad9.net", [IPAddress.Parse("9.9.9.9"), IPAddress.Parse("149.112.112.112"),
            IPAddress.Parse("2620:fe::fe"), IPAddress.Parse("2620:fe::9")]),
        new("common.dot.dns.yandex.net", [IPAddress.Parse("77.88.8.8"), IPAddress.Parse("77.88.8.1")])
    ];

    private readonly CancellationTokenSource stop = new();
    private readonly List<Socket> sockets = [];
    private readonly List<Task> loops = [];
    private readonly HttpClient[] clients;
    private int preferred;

    private readonly record struct DnsQuestion(string Name, ushort Type, ushort Class, int End)
    {
        internal bool IsAddress => Class == 1 && Type is 1 or 28;
    }

    private enum AddressAnswer { Invalid, Negative, Partial, Address }

    public bool HasIPv4 { get; private set; }
    public bool HasIPv6 { get; private set; }
    internal string? IPv4Error { get; private set; }
    internal string? IPv6Error { get; private set; }

    internal DnsForwarder(Upstream[] upstreams, bool preferIPv6 = false,
        Func<Upstream, HttpMessageHandler>? createHandler = null)
    {
        clients = upstreams.Select(upstream => new HttpClient(createHandler?.Invoke(upstream) ?? new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            ConnectCallback = (context, token) => ConnectAsync(upstream.Addresses.OrderByDescending(address =>
                (address.AddressFamily == AddressFamily.InterNetworkV6) == preferIPv6), context.DnsEndPoint.Port, token)
        })
        {
            BaseAddress = upstream.Url,
            Timeout = TimeSpan.FromSeconds(4),
            MaxResponseContentBufferSize = 65535
        }).ToArray();
    }

    internal const int DnsPort = 53;

    internal static DnsForwarder Start(Upstream[] upstreams, int port, bool requireV4 = true, bool requireV6 = false)
    {
        var forwarder = new DnsForwarder(upstreams, preferIPv6: requireV6 && !requireV4);
        try
        {
            forwarder.IPv4Error = forwarder.TryListen(IPAddress.Loopback, port);
            forwarder.IPv6Error = forwarder.TryListen(IPAddress.IPv6Loopback, port);
            forwarder.HasIPv4 = forwarder.IPv4Error is null;
            forwarder.HasIPv6 = forwarder.IPv6Error is null;
            forwarder.RequireListeners(requireV4, requireV6);
            return forwarder;
        }
        catch
        {
            forwarder.Shutdown();
            throw;
        }
    }

    internal void RequireListeners(bool requireV4, bool requireV6)
    {
        if (requireV4 && !HasIPv4) throw new InvalidOperationException(IPv4Error);
        if (requireV6 && !HasIPv6) throw new InvalidOperationException(IPv6Error);
    }

    private string? TryListen(IPAddress address, int port)
    {
        var endpoint = new IPEndPoint(address, port);
        Socket? udp = null;
        Socket? tcp = null;
        string protocol = "UDP";
        try
        {
            udp = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
            // Ignore ICMP errors from clients that went away.
            udp.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            udp.Bind(endpoint);
            protocol = "TCP";
            tcp = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            tcp.Bind(endpoint);
            tcp.Listen(64);
        }
        catch (SocketException error)
        {
            udp?.Dispose();
            tcp?.Dispose();
            string rights = Environment.IsPrivilegedProcess ? "да" : "нет";
            return $"Запуск локального DNS, {protocol} {endpoint}, права администратора: {rights}, код Windows {error.NativeErrorCode}. {error.Message}";
        }
        sockets.Add(udp);
        sockets.Add(tcp);
        loops.Add(Task.Run(() => UdpLoopAsync(udp)));
        loops.Add(Task.Run(() => TcpLoopAsync(tcp)));
        return null;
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
                if (answer.Length > 512 && !HasEdns(query))
                {
                    answer = Failure(query, ReadQuestion(query)!.Value.End, 0);
                    answer[2] |= 0x02;
                }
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

    /// <summary>Tries the preferred DoH server first. For A and AAAA, an address takes priority over a negative answer.</summary>
    internal async Task<byte[]?> AnswerAsync(byte[] query)
    {
        if (ReadQuestion(query) is not { } question || (query[2] & 0x80) != 0) return null;
        // RFC 8484 asks for ID 0 so answers cache well; the client's ID is put back on the answer.
        byte[] wire = (byte[])query.Clone();
        wire[0] = wire[1] = 0;
        int first = Volatile.Read(ref preferred);
        byte[]? negative = null;
        byte[]? partial = null;
        for (int i = 0; i < clients.Length; i++)
        {
            int index = (first + i) % clients.Length;
            byte[]? answer = await QueryUpstreamAsync(index, question, wire, stop.Token).ConfigureAwait(false);
            if (stop.IsCancellationRequested) return null;
            if (answer is null) continue;
            if (question.IsAddress)
            {
                var quality = ReadAddressAnswer(question, answer);
                if (quality != AddressAnswer.Address)
                {
                    if (quality == AddressAnswer.Negative) negative ??= answer;
                    if (quality == AddressAnswer.Partial) partial ??= answer;
                    continue;
                }
            }
            Volatile.Write(ref preferred, index);
            return RestoreQuestion(answer);
        }
        return (negative ?? partial) is { } best ? RestoreQuestion(best) : Failure(query, question.End, 2);

        byte[] RestoreQuestion(byte[] answer)
        {
            query.AsSpan(0, 2).CopyTo(answer);
            query.AsSpan(12, question.End - 12).CopyTo(answer.AsSpan(12));
            return answer;
        }
    }

    internal async Task VerifyUpstreamAsync(CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        probe.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] query = AddressQuery("example.com", 0);
        var question = ReadQuestion(query)!.Value;
        var pending = clients.Select((_, index) => TryAddressAsync(index)).ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(completed);
            if (await completed.ConfigureAwait(false) is not { } index) continue;
            probe.Cancel();
            await Task.WhenAll(pending).ConfigureAwait(false);
            Volatile.Write(ref preferred, index);
            return;
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Проверка DoH: ни один сервер не вернул адрес example.com за 5 с.");

        async Task<int?> TryAddressAsync(int index)
        {
            byte[]? answer = await QueryUpstreamAsync(index, question, query, probe.Token).ConfigureAwait(false);
            return answer is not null && ReadAddressAnswer(question, answer) == AddressAnswer.Address ? index : null;
        }
    }

    private async Task<byte[]?> QueryUpstreamAsync(int index, DnsQuestion question, byte[] wire, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "")
            {
                Content = new ByteArrayContent(wire),
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            request.Headers.Accept.ParseAdd("application/dns-message");
            using var response = await clients[index].SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/dns-message")
                return null;
            byte[] answer = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (!MatchesResponse(question, wire, answer) || (answer[3] & 15) is 2 or 5) return null;
            return answer;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or SocketException)
        {
            return null;
        }
    }

    internal static bool HasAddressAnswer(byte[] query, byte[] answer) =>
        ReadQuestion(query) is { IsAddress: true } question && MatchesResponse(question, query, answer) &&
        ReadAddressAnswer(question, answer) == AddressAnswer.Address;

    private static bool MatchesResponse(DnsQuestion question, byte[] query, byte[] answer) =>
        ReadQuestion(answer) == question && (answer[2] & 0x80) != 0 &&
        (answer[2] & 0x78) == (query[2] & 0x78) && answer[0] == query[0] && answer[1] == query[1];

    private static AddressAnswer ReadAddressAnswer(DnsQuestion question, byte[] answer)
    {
        if ((answer[2] & 0x02) != 0) return AddressAnswer.Partial;
        int code = answer[3] & 15;
        if (code is not (0 or 3)) return AddressAnswer.Invalid;
        int records = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(6));
        int offset = question.End;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < records; i++)
        {
            if (!TryReadName(answer, ref offset, out string owner) || offset + 10 > answer.Length) return AddressAnswer.Invalid;
            ushort recordType = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(offset));
            ushort recordClass = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(offset + 2));
            int length = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(offset + 8));
            int data = offset + 10;
            offset = data + length;
            if (offset > answer.Length) return AddressAnswer.Invalid;
            if (recordClass != question.Class) continue;
            if (recordType == question.Type && length == (question.Type == 1 ? 4 : 16)) addresses.Add(owner);
            if (recordType == 5)
            {
                if (!TryReadName(answer, ref data, out string target) || data != offset ||
                    (!aliases.TryAdd(owner, target) && aliases[owner] != target)) return AddressAnswer.Invalid;
            }
        }
        if (code == 3 || records == 0) return AddressAnswer.Negative;
        string name = question.Name;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(name))
        {
            if (addresses.Contains(name)) return AddressAnswer.Address;
            if (!aliases.TryGetValue(name, out string? target))
                return BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(8)) > 0 ? AddressAnswer.Negative :
                    seen.Count > 1 ? AddressAnswer.Partial : AddressAnswer.Invalid;
            name = target;
        }
        return AddressAnswer.Invalid;
    }

    /// <summary>For the support report: asks every DoH server directly for the name and says what came back.</summary>
    public static async Task<string[]> ProbeAsync(string host, CancellationToken token)
    {
        byte[] wire = AddressQuery(host, 7);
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
                    !HasAddressAnswer(wire, answer) ? "ответ без адреса" : $"работает, записей {records}";
                return $"{upstream.Host}: {verdict}, {ms} мс";
            }
            finally { forwarder.Shutdown(); }
        })).ConfigureAwait(false);
    }

    public static async Task<string> ProbeLocalAsync(string host, IPAddress address, CancellationToken token)
    {
        var endpoint = new IPEndPoint(address, DnsPort);
        try
        {
            using var udp = new UdpClient(address.AddressFamily);
            udp.Connect(endpoint);
            ushort id = (ushort)Random.Shared.Next(65536);
            byte[] query = AddressQuery(host, id);
            await udp.SendAsync(query, token).ConfigureAwait(false);
            byte[] answer = (await udp.ReceiveAsync(token).ConfigureAwait(false)).Buffer;
            if (!MatchesResponse(ReadQuestion(query)!.Value, query, answer))
                return $"{endpoint}, {host}: некорректный ответ.";
            int code = answer[3] & 15;
            return code != 0 ? $"{endpoint}, {host}: ошибка DNS, код {code}." :
                !HasAddressAnswer(query, answer)
                    ? $"{endpoint}, {host}: ответ без адреса." : $"{endpoint}, {host}: DoH ответил.";
        }
        catch (SocketException error) { return $"{endpoint}, {host}: код Windows {error.NativeErrorCode}, {error.Message}"; }
        catch (OperationCanceledException) { return $"{endpoint}, {host}: нет ответа за отведённое время."; }
    }

    private static byte[] AddressQuery(string host, ushort id)
    {
        var query = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in host.Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        query.AddRange([0, 0, 1, 0, 1]);
        return [.. query];
    }

    private static DnsQuestion? ReadQuestion(byte[] message)
    {
        if (message.Length < 17 || BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(4)) != 1) return null;
        int offset = 12;
        if (!TryReadName(message, ref offset, out string name) || offset + 4 > message.Length) return null;
        return new(name, BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset)),
            BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset + 2)), offset + 4);
    }

    private static bool TryReadName(byte[] message, ref int offset, out string name)
    {
        var labels = new StringBuilder();
        int position = offset;
        bool compressed = false;
        int pointers = 0;
        name = "";
        while (position < message.Length)
        {
            int length = message[position++];
            if (length == 0)
            {
                if (!compressed) offset = position;
                name = labels.ToString();
                return true;
            }
            if (length >= 192)
            {
                if (position >= message.Length || ++pointers > 128) return false;
                int pointer = ((length & 63) << 8) | message[position++];
                if (pointer < 12 || pointer >= position - 2) return false;
                if (!compressed) offset = position;
                position = pointer;
                compressed = true;
                continue;
            }
            if (length > 63 || position + length > message.Length || labels.Length + length + 1 > 254) return false;
            labels.Append((char)length);
            for (int i = 0; i < length; i++)
            {
                char value = (char)message[position++];
                labels.Append(value is >= 'A' and <= 'Z' ? (char)(value + ('a' - 'A')) : value);
            }
        }
        return false;
    }

    private static bool HasEdns(byte[] query) => query.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(10)) > 0;

    // Header and question only, with QR set and the given RCODE.
    private static byte[] Failure(byte[] query, int questionEnd, int rcode)
    {
        byte[] answer = new byte[questionEnd];
        query.AsSpan(0, 4).CopyTo(answer);
        answer[2] = (byte)(0x80 | (query[2] & 0x01));
        answer[3] = (byte)(0x80 | rcode);
        answer[5] = 1;
        query.AsSpan(12, questionEnd - 12).CopyTo(answer.AsSpan(12));
        return answer;
    }

    private static async ValueTask<Stream> ConnectAsync(IEnumerable<IPAddress> addresses, int port, CancellationToken token)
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
