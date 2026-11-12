using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace Ronet.Network;

internal sealed class DnsResolver(string[]? servers, Func<int, DohEndpoint, HttpMessageHandler>? createHandler = null)
{
    private readonly DohEndpoint[] endpoints = servers?.Select(DohEndpoint.Parse).ToArray() ?? [];
    private readonly ConcurrentDictionary<(string Network, string Host, ushort Type), Answer> cache = new();

    internal string Description => endpoints.Length == 0 ? "системный DNS (маршрут Windows)" : "DoH через выбранный адаптер";

    internal async Task<IPAddress[]> ResolveAsync(Adapter route, string host, CancellationToken token)
    {
        if (endpoints.Length == 0)
            return (await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false))
                .Where(address => route.Index(address.AddressFamily) is not null).ToArray();

        string name = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        Task<IPAddress[]> a = route.IPv4 is null ? Task.FromResult(Array.Empty<IPAddress>()) : QueryTypeAsync(route, name, 1, token);
        Task<IPAddress[]> aaaa = route.IPv6 is null ? Task.FromResult(Array.Empty<IPAddress>()) : QueryTypeAsync(route, name, 28, token);
        try { await Task.WhenAll(a, aaaa).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested && (a.IsCompletedSuccessfully || aaaa.IsCompletedSuccessfully) &&
            error is HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            if (!(a.IsCompletedSuccessfully && a.Result.Length > 0) && !(aaaa.IsCompletedSuccessfully && aaaa.Result.Length > 0))
                throw;
        }
        token.ThrowIfCancellationRequested();
        return (aaaa.IsCompletedSuccessfully ? aaaa.Result : []).Concat(a.IsCompletedSuccessfully ? a.Result : []).ToArray();
    }

    internal void Clear() => cache.Clear();

    private async Task<IPAddress[]> QueryTypeAsync(Adapter route, string name, ushort type, CancellationToken token)
    {
        var key = (route.Signature, name, type);
        if (cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Addresses;
        cache.TryRemove(key, out _);
        Exception? lastError = null;
        bool emptyAnswer = false;
        foreach (var endpoint in endpoints)
        {
            int? index = route.Index(endpoint.Bootstrap.AddressFamily);
            if (index is null) continue;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMilliseconds(1200));
            using var client = new HttpClient(createHandler?.Invoke(index.Value, endpoint) ?? new SocketsHttpHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ConnectCallback = async (context, ct) => new NetworkStream(await InterfaceSocket.ConnectAsync(
                    index.Value, endpoint.Bootstrap, context.DnsEndPoint.Port, ct).ConfigureAwait(false), ownsSocket: true)
            }) { MaxResponseContentBufferSize = 65535 };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url)
            {
                Content = new ByteArrayContent(BuildQuery(name, type))
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            request.Headers.Accept.ParseAdd("application/dns-message");
            try
            {
                using var response = await client.SendAsync(request, budget.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "application/dns-message")
                    throw new InvalidDataException("Неожиданный тип ответа DoH.");
                var answer = ParseAnswer(await response.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false), name, type);
                if (answer.Addresses.Length == 0)
                {
                    emptyAnswer = true;
                    continue;
                }
                if (answer.Expires > DateTimeOffset.UtcNow)
                {
                    if (cache.Count >= 1024) cache.Clear();
                    cache[key] = answer;
                }
                return answer.Addresses;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or SocketException)
            {
                lastError = error is OperationCanceledException ? new TimeoutException("Истекло время ответа DoH.", error) : error;
            }
        }
        token.ThrowIfCancellationRequested();
        if (emptyAnswer) return [];
        throw new IOException(lastError?.Message ?? "У DoH нет настроенного IP подходящего семейства для этого адаптера.", lastError);
    }

    private static byte[] BuildQuery(string host, ushort type)
    {
        using var bytes = new MemoryStream();
        bytes.Write([0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (string label in host.Split('.'))
        {
            if (label.Length is < 1 or > 63 || host.Length > 253)
                throw new InvalidDataException("Недопустимое имя DNS.");
            bytes.WriteByte((byte)label.Length);
            bytes.Write(Encoding.ASCII.GetBytes(label));
        }
        bytes.Write([0, 0, (byte)type, 0, 1]);
        return bytes.ToArray();
    }

    private sealed record Answer(IPAddress[] Addresses, DateTimeOffset Expires);

    private static Answer ParseAnswer(byte[] packet, string host, ushort type)
    {
        if (packet.Length < 12 || Read16(0) != 0 || (Read16(2) & 0xfa00) != 0x8000 || Read16(4) != 1)
            throw new InvalidDataException("Некорректный заголовок DNS.");
        int offset = 12;
        if (ReadName(ref offset) != host || Read16(offset) != type || Read16(offset + 2) != 1)
            throw new InvalidDataException("Ответ DoH относится к другому запросу.");
        offset += 4;
        int status = Read16(2) & 15;
        if (status == 3) return new([], DateTimeOffset.MinValue);
        if (status != 0) throw new InvalidDataException($"DNS вернул RCODE {status}.");

        var aliases = new Dictionary<string, (string Name, uint Ttl)>(StringComparer.Ordinal);
        var addresses = new List<(string Name, IPAddress Address, uint Ttl)>();
        for (int i = 0; i < Read16(6); i++)
        {
            string name = ReadName(ref offset);
            if (offset + 10 > packet.Length) throw new InvalidDataException("Усечённый заголовок записи DNS.");
            ushort recordType = Read16(offset);
            ushort recordClass = Read16(offset + 2);
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(offset + 4, 4));
            int length = Read16(offset + 8);
            offset += 10;
            if (offset + length > packet.Length) throw new InvalidDataException("Усечённая запись DNS.");
            if (recordClass == 1 && recordType == type && length == (type == 1 ? 4 : 16))
                addresses.Add((name, new IPAddress(packet.AsSpan(offset, length)), ttl));
            if (recordClass == 1 && recordType == 5)
            {
                int aliasOffset = offset;
                string canonical = ReadName(ref aliasOffset);
                if (aliasOffset != offset + length) throw new InvalidDataException("Некорректная запись CNAME.");
                aliases[name] = (canonical, ttl);
            }
            offset += length;
        }
        uint cacheTtl = 3600;
        for (int i = 0; aliases.TryGetValue(host, out var alias); i++)
        {
            if (i >= 16) throw new InvalidDataException("Цикл CNAME.");
            host = alias.Name;
            cacheTtl = Math.Min(cacheTtl, alias.Ttl);
        }
        var matches = addresses.Where(item => item.Name == host).ToArray();
        return matches.Length == 0 ? new([], DateTimeOffset.MinValue) :
            new(matches.Select(item => item.Address).Distinct().ToArray(),
                DateTimeOffset.UtcNow.AddSeconds(Math.Min(cacheTtl, matches.Min(item => item.Ttl))));

        ushort Read16(int position)
        {
            if (position + 2 > packet.Length) throw new InvalidDataException("Усечённый ответ DNS.");
            return BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(position, 2));
        }

        string ReadName(ref int position)
        {
            var labels = new List<string>();
            int cursor = position;
            bool jumped = false;
            for (int i = 0; i < 128 && cursor < packet.Length; i++)
            {
                int size = packet[cursor++];
                if (size >= 192 && cursor < packet.Length)
                {
                    int target = ((size & 63) << 8) | packet[cursor++];
                    if (target >= cursor - 2) break;
                    if (!jumped) position = cursor;
                    jumped = true;
                    cursor = target;
                    continue;
                }
                if (size > 63 || cursor + size > packet.Length) break;
                if (size == 0)
                {
                    if (!jumped) position = cursor;
                    return string.Join('.', labels).ToLowerInvariant();
                }
                labels.Add(Encoding.ASCII.GetString(packet, cursor, size));
                cursor += size;
            }
            throw new InvalidDataException("Некорректное имя в ответе DNS.");
        }
    }
}
