using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Ronet.Network;

public static class ConnectProxy
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length != 4 || !int.TryParse(args[1], out int directIndex) ||
            !int.TryParse(args[2], out int happIndex) || directIndex == happIndex ||
            !int.TryParse(args[3], out int port) || port is < 1024 or > 65535 ||
            Find(directIndex) is not { } direct || Find(happIndex) is not { } happ)
        {
            Console.Error.WriteLine("Usage: ronet-probe proxy <active direct IPv4 interface> <active Happ IPv4 interface> <port 1024-65535>");
            return 2;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };
        var routing = new Routing(new());
        Console.CancelKeyPress += cancel;
        try
        {
            await ListenAsync(port, (host, token) => routing.ConnectRoutesAsync(
                Routing.Domain(host, "roblox.com") || Routing.Domain(host, "rbxcdn.com") ? [direct, happ] : [happ],
                host, host, token), boundPort => Console.WriteLine($"CONNECT proxy listening on 127.0.0.1:{boundPort}"),
                Console.WriteLine, stop.Token).ConfigureAwait(false);
            return 0;
        }
        catch (SocketException error) { Console.Error.WriteLine(error.Message); return 1; }
        finally { Console.CancelKeyPress -= cancel; }

        static Adapter? Find(int index)
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
                adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.GetIPProperties().GetIPv4Properties()?.Index == index);
            return adapter is null ? null : new(adapter.Id, adapter.Name, index, null, [], [], adapter.Id);
        }
    }

    internal static async Task ListenAsync(int port, Func<string, CancellationToken, Task<(Socket Socket, string Route)>> connect,
        Action<int> onListening, Action<string> report, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var listener = new TcpListener(IPAddress.Loopback, port);
        using var slots = new SemaphoreSlim(128);
        var clients = new HashSet<Task>();
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            listener.Start();
            onListening(((IPEndPoint)listener.LocalEndpoint).Port);
            while (!stop.IsCancellationRequested)
            {
                await slots.WaitAsync(stop.Token).ConfigureAwait(false);
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false); }
                catch { slots.Release(); throw; }
                clients.RemoveWhere(task => task.IsCompleted);
                clients.Add(HandleClientAsync(client, connect, slots, report, stop.Token));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            listener.Stop();
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private static async Task HandleClientAsync(TcpClient client,
        Func<string, CancellationToken, Task<(Socket Socket, string Route)>> connect,
        SemaphoreSlim slots, Action<string> report, CancellationToken stop)
    {
        using (client)
        {
            string? host = null;
            try
            {
                using var stream = client.GetStream();
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(stop);
                setup.CancelAfter(TimeSpan.FromSeconds(24));
                host = await ReadHostAsync(stream, setup.Token).ConfigureAwait(false);
                if (host is null)
                {
                    await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"u8.ToArray(), setup.Token).ConfigureAwait(false);
                    return;
                }

                (Socket Socket, string Route) connection;
                try { connection = await connect(host, setup.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidDataException or SocketException)
                {
                    report($"{host} · {error.Message}");
                    await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"u8.ToArray(), setup.Token).ConfigureAwait(false);
                    return;
                }

                using var upstream = connection.Socket;
                report($"{host} · {connection.Route} · {upstream.RemoteEndPoint}");
                await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), setup.Token).ConfigureAwait(false);
                using var remote = new NetworkStream(upstream, ownsSocket: false);
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(stop);
                relay.CancelAfter(TimeSpan.FromMinutes(2));
                var upload = CopyAsync(stream, remote, upstream, relay);
                var download = CopyAsync(remote, stream, client.Client, relay);
                if (!(await Task.WhenAny(upload, download).ConfigureAwait(false)).IsCompletedSuccessfully)
                    await relay.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(upload, download).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                if (!stop.IsCancellationRequested)
                    report($"{host ?? "CONNECT"} · {(error is OperationCanceledException ? "Истекло время ожидания." : error.Message)}");
            }
            catch (Exception error)
            {
                if (!stop.IsCancellationRequested)
                    report($"{host ?? "CONNECT"} · ошибка соединения · {error.GetType().Name}");
            }
            finally { slots.Release(); }
        }
    }

    private static async Task<string?> ReadHostAsync(NetworkStream stream, CancellationToken token)
    {
        // Preserve any TLS bytes the client sent immediately after its header.
        var header = new byte[8192];
        for (int i = 0; i < header.Length; i++)
        {
            if (await stream.ReadAsync(header.AsMemory(i, 1), token).ConfigureAwait(false) == 0) return null;
            if (i < 3 || !header.AsSpan(i - 3, 4).SequenceEqual("\r\n\r\n"u8)) continue;
            string request = Encoding.ASCII.GetString(header, 0, Array.IndexOf(header, (byte)'\r'));
            string[] parts = request.Split(' ');
            if (parts.Length != 3 || parts[0] != "CONNECT" || parts[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
                !parts[1].EndsWith(":443", StringComparison.Ordinal)) return null;
            string host = parts[1][..^4].TrimEnd('.');
            return Uri.CheckHostName(host) == UriHostNameType.Dns ? host : null;
        }
        return null;
    }

    private static async Task CopyAsync(Stream from, Stream to, Socket destination, CancellationTokenSource relay)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, relay.Token).ConfigureAwait(false)) != 0)
            {
                relay.CancelAfter(TimeSpan.FromMinutes(2));
                await to.WriteAsync(buffer.AsMemory(0, read), relay.Token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        destination.Shutdown(SocketShutdown.Send);
    }
}
