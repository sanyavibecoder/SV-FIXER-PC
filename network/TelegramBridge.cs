using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Buffers;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ronet.Network;

public sealed class TelegramBridge(string domain, byte[] secret, Action<string> log, int port = TelegramBridge.DefaultPort) : IAsyncDisposable
{
    public const int DefaultPort = 21441;
    public const string DefaultDomain = "teneighty.bet";
    private const int MaxClients = 128;

    private static readonly Dictionary<int, string> DcIps = new()
    {
        [1] = "149.154.175.50", [2] = "149.154.167.51", [3] = "149.154.175.100",
        [4] = "149.154.167.91", [5] = "149.154.171.5", [203] = "91.105.192.100"
    };

    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim slots = new(MaxClients, MaxClients);
    private readonly ConcurrentDictionary<Task, byte> tasks = new();
    private readonly ConcurrentDictionary<IDisposable, byte> open = new();
    private TcpListener? listener;
    private Task? acceptLoop;
    private int disposed;

    public int Port { get; } = port;
    public bool IsRunning => listener is not null && !stop.IsCancellationRequested;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(16);

    public static string Link(byte[] secret, int port = DefaultPort) =>
        $"tg://proxy?server=127.0.0.1&port={port}&secret=dd{Convert.ToHexStringLower(secret)}";

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (listener is not null) throw new InvalidOperationException("Telegram: прокси уже запущен");
        var l = new TcpListener(IPAddress.Loopback, Port) { ExclusiveAddressUse = true };
        try { l.Start(64); }
        catch (SocketException e)
        {
            l.Stop();
            throw new InvalidOperationException(e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                ? $"Telegram: порт {Port} занят другой программой"
                : $"Telegram: не удалось открыть порт {Port}, {e.Message}", e);
        }
        listener = l;
        acceptLoop = Task.Run(() => AcceptAsync(l));
        log($"Telegram: прокси запущен на 127.0.0.1:{Port}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        bool wasRunning = listener is not null;
        stop.Cancel();
        try { listener?.Stop(); } catch { }
        foreach (var item in open.Keys) try { item.Dispose(); } catch { }
        try { if (acceptLoop is not null) await acceptLoop.ConfigureAwait(false); } catch { }
        try { await Task.WhenAll(tasks.Keys).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        if (wasRunning) log("Telegram: прокси остановлен");
        stop.Dispose();
    }

    private async Task AcceptAsync(TcpListener l)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (stop.IsCancellationRequested) { break; }
            catch (SocketException) { await Task.Delay(100).ConfigureAwait(false); continue; }
            if (!slots.Wait(0)) { client.Dispose(); continue; }
            var task = Task.Run(() => HandleAsync(client));
            tasks[task] = 0;
            _ = task.ContinueWith(t => { tasks.TryRemove(t, out _); slots.Release(); }, TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        open[client] = 0;
        Ws? ws = null;
        int dc = 0;
        try
        {
            client.NoDelay = true;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            var cs = client.GetStream();
            var init = new byte[64];
            using (var hs = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                hs.CancelAfter(TimeSpan.FromSeconds(15));
                await cs.ReadExactlyAsync(init, hs.Token).ConfigureAwait(false);
            }
            using var hello = ParseClient(init, secret);
            if (hello is null) { log("Telegram: неверное рукопожатие, проверьте секрет в ссылке"); return; }
            dc = hello.Dc;
            int id = Math.Abs(dc);
            if (!DcIps.TryGetValue(id, out string? dcIp)) { log($"Telegram: DC {dc} не поддерживается"); return; }

            var relay = RelayInit(hello.Plain, dc);
            using var tgEnc = new Ctr(relay.AsSpan(8, 32), relay.AsSpan(40, 16));
            tgEnc.Apply(new byte[64]);
            var rrev = relay.AsSpan(8, 48).ToArray();
            Array.Reverse(rrev);
            using var tgDec = new Ctr(rrev.AsSpan(0, 32), rrev.AsSpan(32, 16));

            string host = "tg." + domain;
            bool viaWorker = true;
            try { ws = await Ws.ConnectAsync(host, $"/apiws?dst={dcIp}", stop.Token).ConfigureAwait(false); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.HostNotFound)
            {
                viaWorker = false;
                host = $"kws{id}.{domain}";
                ws = await Ws.ConnectAsync(host, "/apiws", stop.Token).ConfigureAwait(false);
            }
            open[ws] = 0;
            await ws.SendAsync(relay, 0, relay.Length).ConfigureAwait(false);

            var split = viaWorker ? null : new Splitter(hello.Tag);
            var link = ws;
            var down = Task.Run(async () =>
            {
                try
                {
                    while (await link.ReadAsync().ConfigureAwait(false) is { } p)
                    {
                        tgDec.Apply(p);
                        hello.Encrypt.Apply(p);
                        await cs.WriteAsync(p).ConfigureAwait(false);
                    }
                }
                catch { }
            });
            var up = Task.Run(async () =>
            {
                try
                {
                    var buf = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        while (true)
                        {
                            int n = await cs.ReadAsync(buf).ConfigureAwait(false);
                            if (n <= 0) break;
                            hello.Decrypt.Apply(buf.AsSpan(0, n));
                            if (split is null)
                            {
                                // SendAsync copies into its own frame before returning, so the read buffer is reused in place.
                                tgEnc.Apply(buf.AsSpan(0, n));
                                await link.SendAsync(buf, 0, n).ConfigureAwait(false);
                            }
                            else foreach (var packet in split.Feed(buf.AsSpan(0, n)))
                            {
                                tgEnc.Apply(packet);
                                await link.SendAsync(packet, 0, packet.Length).ConfigureAwait(false);
                            }
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf); }
                }
                catch { }
            });
            await Task.WhenAny(up, down).ConfigureAwait(false);
            client.Dispose();
            ws.Dispose();
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            if (ws is null && dc != 0)
                log($"Telegram: DC {dc} недоступен, {(e is OperationCanceledException ? "timeout" : e.Message)}");
        }
        catch { }
        finally
        {
            open.TryRemove(client, out _);
            client.Dispose();
            if (ws is not null) { open.TryRemove(ws, out _); ws.Dispose(); }
        }
    }

    internal sealed class ClientHello(int dc, byte tag, byte[] plain, Ctr decrypt, Ctr encrypt) : IDisposable
    {
        internal int Dc { get; } = dc;
        internal byte Tag { get; } = tag;
        internal byte[] Plain { get; } = plain;
        internal Ctr Decrypt { get; } = decrypt;
        internal Ctr Encrypt { get; } = encrypt;

        public void Dispose() { Decrypt.Dispose(); Encrypt.Dispose(); }
    }

    // key = sha256(prekey + secret), IV from the header; the reverse for our replies
    internal static ClientHello? ParseClient(byte[] init, byte[] secret)
    {
        if (init.Length != 64) return null;
        var decrypt = new Ctr(Sha256(init.AsSpan(8, 32), secret), init.AsSpan(40, 16));
        var rev = init.AsSpan(8, 48).ToArray();
        Array.Reverse(rev);
        var encrypt = new Ctr(Sha256(rev.AsSpan(0, 32), secret), rev.AsSpan(32, 16));
        var d = (byte[])init.Clone();
        decrypt.Apply(d);
        byte tag = d[56];
        if (tag is not (0xEF or 0xEE or 0xDD) || d[57] != tag || d[58] != tag || d[59] != tag)
        {
            decrypt.Dispose();
            encrypt.Dispose();
            return null;
        }
        return new ClientHello((short)(d[60] | d[61] << 8), tag, d, decrypt, encrypt);
    }

    private static byte[] Sha256(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var all = new byte[a.Length + b.Length];
        a.CopyTo(all);
        b.CopyTo(all.AsSpan(a.Length));
        return SHA256.HashData(all);
    }

    private static readonly byte[][] Forbidden =
    [
        "HEAD"u8.ToArray(), "POST"u8.ToArray(), "GET "u8.ToArray(), "OPTI"u8.ToArray(),
        [0xEE, 0xEE, 0xEE, 0xEE], [0xDD, 0xDD, 0xDD, 0xDD], [0x16, 0x03, 0x01, 0x02]
    ];

    // a fresh obfuscated2 header for the Telegram side, with the client's protocol tag and dc through its own keystream
    internal static byte[] RelayInit(byte[] clientPlain, int dc)
    {
        var r = new byte[64];
        while (true)
        {
            RandomNumberGenerator.Fill(r);
            if (r[0] == 0xEF) continue;
            if (Forbidden.Any(f => r.AsSpan(0, 4).SequenceEqual(f))) continue;
            if (r[4] == 0 && r[5] == 0 && r[6] == 0 && r[7] == 0) continue;
            break;
        }
        var ks = new byte[64];
        using (var ctr = new Ctr(r.AsSpan(8, 32), r.AsSpan(40, 16))) ctr.Apply(ks);
        byte[] tail = [clientPlain[56], clientPlain[57], clientPlain[58], clientPlain[59], (byte)dc, (byte)(dc >> 8), r[62], r[63]];
        for (int i = 0; i < 8; i++) r[56 + i] = (byte)(tail[i] ^ ks[56 + i]);
        return r;
    }

    // AES-CTR over a big-endian 128-bit counter, keystream kept across calls
    internal sealed class Ctr : IDisposable
    {
        // Keystream is produced 32 blocks per AES call instead of one block per 16 bytes.
        private const int Blocks = 32;
        private readonly Aes aes = Aes.Create();
        private readonly byte[] counter = new byte[16];
        private readonly byte[] counters = new byte[16 * Blocks];
        private readonly byte[] keystream = new byte[16 * Blocks];
        private int used = 16 * Blocks;

        internal Ctr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
        {
            aes.Key = key.ToArray();
            iv.CopyTo(counter);
        }

        internal void Apply(Span<byte> data)
        {
            while (data.Length > 0)
            {
                if (used == keystream.Length) Refill();
                int n = Math.Min(data.Length, keystream.Length - used);
                Xor(data[..n], keystream.AsSpan(used, n));
                used += n;
                data = data[n..];
            }
        }

        private void Refill()
        {
            for (int b = 0; b < Blocks; b++)
            {
                counter.CopyTo(counters, b * 16);
                for (int k = 15; k >= 0 && ++counter[k] == 0; k--) { }
            }
            aes.EncryptEcb(counters, keystream, PaddingMode.None);
            used = 0;
        }

        private static void Xor(Span<byte> data, ReadOnlySpan<byte> key)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated)
                for (; i + Vector<byte>.Count <= data.Length; i += Vector<byte>.Count)
                    (new Vector<byte>(data[i..]) ^ new Vector<byte>(key[i..])).CopyTo(data[i..]);
            for (; i < data.Length; i++) data[i] ^= key[i];
        }

        public void Dispose() => aes.Dispose();
    }

    // cuts the client's plaintext into whole transport packets, one per WebSocket frame (kws fallback only)
    internal sealed class Splitter(byte tag)
    {
        private byte[] dec = new byte[65536];
        private int size;

        internal List<byte[]> Feed(ReadOnlySpan<byte> d)
        {
            if (size + d.Length > dec.Length) Array.Resize(ref dec, Math.Max(dec.Length * 2, size + d.Length));
            d.CopyTo(dec.AsSpan(size));
            size += d.Length;
            var packets = new List<byte[]>();
            int pos = 0;
            while (PacketLen(pos) is { } len)
            {
                if (len <= 0 || len > 16 << 20) { packets.Add(dec.AsSpan(pos, size - pos).ToArray()); pos = size; break; }
                if (size - pos < len) break;
                packets.Add(dec.AsSpan(pos, len).ToArray());
                pos += len;
            }
            if (pos > 0)
            {
                Buffer.BlockCopy(dec, pos, dec, 0, size - pos);
                size -= pos;
            }
            return packets;
        }

        private int? PacketLen(int p)
        {
            int U(int i) => dec[p + i];
            if (tag == 0xEF)
            {
                if (size - p < 1) return null;
                int b = U(0) & 0x7F;
                if (b < 0x7F) return 1 + b * 4;
                if (size - p < 4) return null;
                return 4 + (U(1) | U(2) << 8 | U(3) << 16) * 4;
            }
            if (size - p < 4) return null;
            return 4 + ((U(0) | U(1) << 8 | U(2) << 16 | U(3) << 24) & 0x7FFFFFFF);
        }
    }

    // minimal RFC 6455 client: binary frames only, masked as a client must
    internal sealed class Ws : IDisposable
    {
        private const long MaxFrame = 4L << 20;
        private static readonly byte[] Warmup = "GET /__down?bytes=1 HTTP/1.1\r\nHost: speed.cloudflare.com\r\n\r\n"u8.ToArray();
        private static readonly HttpClient Doh = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
        private static readonly ConcurrentDictionary<string, (long At, IPAddress[] Addresses)> DnsCache = new();

        private readonly Stream stream;
        private readonly byte[] buf = new byte[32768];
        private readonly byte[] maskBuf = new byte[4];
        private readonly SemaphoreSlim gate = new(1, 1);
        private int pos, len;

        private Ws(Stream stream) => this.stream = stream;

        internal static async Task<Ws> ConnectAsync(string host, string path, CancellationToken stop)
        {
            // plain ws:// on port 80 first, Host with a trailing dot (it dodges the ISP's Host match); wss:// as fallback
            try { return await ConnectAsync(host, path, true, stop).ConfigureAwait(false); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.HostNotFound) { throw; }
            catch (Exception) when (!stop.IsCancellationRequested) { return await ConnectAsync(host, path, false, stop).ConfigureAwait(false); }
        }

        private static async Task<Ws> ConnectAsync(string host, string path, bool plain, CancellationToken stop)
        {
            var ip = (await Resolve4Async(host, stop).ConfigureAwait(false))[0];
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            Stream? s = null;
            try
            {
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(8));
                    await socket.ConnectAsync(ip, plain ? 80 : 443, connect.Token).ConfigureAwait(false);
                }
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                s = new NetworkStream(socket, true);
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(stop);
                hs.CancelAfter(TimeSpan.FromSeconds(10));
                if (!plain)
                {
                    var ssl = new SslStream(s, false);
                    s = ssl;
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, hs.Token).ConfigureAwait(false);
                }
                var ws = new Ws(s);
                if (plain)
                {
                    // the DPI classifies a connection by its first request; Cloudflare routes each keep-alive request by its own Host
                    await s.WriteAsync(Warmup, hs.Token).ConfigureAwait(false);
                    string warm = await ws.ReadHeadAsync(hs.Token).ConfigureAwait(false);
                    if (!warm.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                        throw new IOException("warm-up: " + warm.Split("\r\n")[0]);
                    var m = Regex.Match(warm, @"(?im)^content-length:\s*(\d+)");
                    if (m.Success && int.Parse(m.Groups[1].Value) is > 0 and var skip)
                        await ws.SkipAsync(skip, hs.Token).ConfigureAwait(false);
                }
                string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                string req = $"GET {path} HTTP/1.1\r\nHost: {(plain ? host + "." : host)}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: binary\r\n\r\n";
                await s.WriteAsync(Encoding.Latin1.GetBytes(req), hs.Token).ConfigureAwait(false);
                string status = (await ws.ReadHeadAsync(hs.Token).ConfigureAwait(false)).Split("\r\n")[0];
                if (!status.Contains(" 101")) throw new IOException($"{host}: {status}");
                return ws;
            }
            catch
            {
                if (s is not null) s.Dispose(); else socket.Dispose();
                throw;
            }
        }

        internal async Task SendAsync(byte[] b, int off, int count, int opcode = 0x2)
        {
            int ext = count < 126 ? 0 : count < 65536 ? 2 : 8;
            int total = 2 + ext + 4 + count;
            var f = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                f[0] = (byte)(0x80 | opcode);
                int i = 2;
                if (ext == 0) f[1] = (byte)(0x80 | count);
                else if (ext == 2) { f[1] = 0x80 | 126; f[2] = (byte)(count >> 8); f[3] = (byte)count; i = 4; }
                else { f[1] = 0x80 | 127; for (int k = 0; k < 8; k++) f[2 + k] = (byte)((long)count >> (56 - 8 * k)); i = 10; }
                Span<byte> mask = stackalloc byte[4];
                RandomNumberGenerator.Fill(mask);
                mask.CopyTo(f.AsSpan(i));
                i += 4;
                for (int k = 0; k < count; k++) f[i + k] = (byte)(b[off + k] ^ mask[k & 3]);
                await gate.WaitAsync().ConfigureAwait(false);
                try { await stream.WriteAsync(f.AsMemory(0, total)).ConfigureAwait(false); }
                finally { gate.Release(); }
            }
            finally { ArrayPool<byte>.Shared.Return(f); }
        }

        // next data payload, or null when the server closed; pings are answered here
        internal async Task<byte[]?> ReadAsync()
        {
            while (true)
            {
                int b0 = await ByteAsync(true).ConfigureAwait(false);
                if (b0 < 0) return null;
                int b1 = await ByteAsync(false).ConfigureAwait(false);
                long n = b1 & 0x7F;
                if (n == 126) { int hi = await ByteAsync(false).ConfigureAwait(false); n = (hi << 8) | await ByteAsync(false).ConfigureAwait(false); }
                else if (n == 127) { n = 0; for (int k = 0; k < 8; k++) n = (n << 8) | (byte)await ByteAsync(false).ConfigureAwait(false); }
                var mask = maskBuf;
                bool masked = (b1 & 0x80) != 0;
                if (masked) await ReadExactAsync(mask, CancellationToken.None).ConfigureAwait(false);
                if (n < 0 || n > MaxFrame) throw new IOException($"frame of {n} bytes");
                var p = new byte[n];
                await ReadExactAsync(p, CancellationToken.None).ConfigureAwait(false);
                if (masked) for (int k = 0; k < p.Length; k++) p[k] ^= mask[k & 3];
                switch (b0 & 0x0F)
                {
                    case 0 or 1 or 2: if (p.Length > 0) return p; break;
                    case 8: return null;
                    case 9: await SendAsync(p, 0, p.Length, 0xA).ConfigureAwait(false); break;
                }
            }
        }

        private async ValueTask<int> FillAsync(CancellationToken token)
        {
            if (pos < len) return len - pos;
            pos = 0;
            len = await stream.ReadAsync(buf, token).ConfigureAwait(false);
            return len;
        }

        // eofOk: -1 at a frame boundary, otherwise a closed stream is an error
        private async ValueTask<int> ByteAsync(bool eofOk)
        {
            if (await FillAsync(CancellationToken.None).ConfigureAwait(false) <= 0)
                return eofOk ? -1 : throw new EndOfStreamException();
            return buf[pos++];
        }

        private async Task ReadExactAsync(byte[] dst, CancellationToken token)
        {
            int off = 0;
            while (off < dst.Length)
            {
                int avail = await FillAsync(token).ConfigureAwait(false);
                if (avail <= 0) throw new EndOfStreamException();
                int c = Math.Min(avail, dst.Length - off);
                Buffer.BlockCopy(buf, pos, dst, off, c);
                pos += c;
                off += c;
            }
        }

        private Task SkipAsync(int n, CancellationToken token) => ReadExactAsync(new byte[n], token);

        private async Task<string> ReadHeadAsync(CancellationToken token)
        {
            var sb = new StringBuilder();
            uint last = 0; // the last four bytes read, compared with CRLF CRLF
            while (last != 0x0D0A0D0A)
            {
                if (await FillAsync(token).ConfigureAwait(false) <= 0) throw new EndOfStreamException("no HTTP response");
                last = (last << 8) | buf[pos];
                sb.Append((char)buf[pos++]);
                if (sb.Length > 8192) throw new IOException("HTTP head too long");
            }
            return sb.ToString();
        }

        public void Dispose() { try { stream.Dispose(); } catch { } }

        // IPv4 only, DoH first: the system resolver keeps negative answers for a record added later
        private static async Task<IPAddress[]> Resolve4Async(string host, CancellationToken token)
        {
            long now = Environment.TickCount64;
            if (DnsCache.TryGetValue(host, out var hit) && now - hit.At < 300_000) return hit.Addresses;
            var found = new List<IPAddress>();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A");
                request.Headers.TryAddWithoutValidation("accept", "application/dns-json");
                using var response = await Doh.SendAsync(request, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                if (json.RootElement.TryGetProperty("Answer", out var answers))
                    foreach (var a in answers.EnumerateArray())
                        if (a.TryGetProperty("type", out var t) && t.GetInt32() == 1 && a.TryGetProperty("data", out var d) &&
                            IPAddress.TryParse(d.GetString(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                            found.Add(ip);
            }
            catch (Exception) when (!token.IsCancellationRequested) { }
            if (found.Count == 0)
            {
                try { found.AddRange((await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false)).Where(a => a.AddressFamily == AddressFamily.InterNetwork)); }
                catch (SocketException) { }
            }
            if (found.Count == 0) throw new SocketException((int)SocketError.HostNotFound);
            var result = found.ToArray();
            DnsCache[host] = (now, result);
            return result;
        }
    }
}
