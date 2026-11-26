using System.Net;
using System.Net.Sockets;

namespace Ronet.Network;

internal static class TcpConnectionRace
{
    private static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(250);

    internal static async Task<Socket> ConnectAsync(string host, int port, IEnumerable<IPAddress> addresses,
        Func<IPAddress, int, CancellationToken, Task<Socket>> connect, CancellationToken token,
        TimeSpan? timeout = null)
    {
        token.ThrowIfCancellationRequested();
        // Keep the resolver's preferred family first, then alternate between families.
        var ordered = addresses.Distinct().GroupBy(address => address.AddressFamily)
            .SelectMany(group => group.Take(4).Select((address, index) => (address, index)))
            .OrderBy(item => item.index).Select(item => item.address).ToArray();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        var attempts = ordered.Select((address, index) => AttemptAsync(address, index)).ToList();
        List<(IPAddress Address, SocketError? Error)> failures = [];
        Socket? winner = null;
        try
        {
            while (attempts.Count > 0)
            {
                var completed = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(completed);
                var (socket, address, error) = await completed.ConfigureAwait(false);
                if (socket is not null)
                {
                    if (!budget.IsCancellationRequested) return winner = socket;
                    socket.Dispose();
                }
                failures.Add((address, error));
            }
            token.ThrowIfCancellationRequested();
            bool timedOut = budget.IsCancellationRequested || failures.Any(failure => failure.Error == SocketError.TimedOut);
            bool refused = failures.Count > 0 && failures.All(failure => failure.Error == SocketError.ConnectionRefused);
            string details = string.Join(", ", failures.Select(failure =>
                $"{(failure.Address.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6")} " +
                $"{new IPEndPoint(failure.Address, port)} ({failure.Error?.ToString() ?? "тайм-аут"})"));
            throw new RouteException(ProbeStage.Tcp, timedOut ? Failure.Timeout : refused ? Failure.Refused : Failure.Unknown,
                $"TCP {host}:{port} · {(details.Length > 0 ? details : "нет подходящих адресов")}");
        }
        finally
        {
            try
            {
                try { await budget.CancelAsync().ConfigureAwait(false); }
                finally { await Task.WhenAll(attempts).ConfigureAwait(false); }
            }
            catch
            {
                winner?.Dispose();
                throw;
            }
            finally
            {
                foreach (var attempt in attempts)
                    if (attempt.IsCompletedSuccessfully) attempt.Result.Socket?.Dispose();
            }
        }

        async Task<(Socket? Socket, IPAddress Address, SocketError? Error)> AttemptAsync(IPAddress address, int index)
        {
            try
            {
                await Task.Delay(index * AttemptDelay, budget.Token).ConfigureAwait(false);
                return (await connect(address, port, budget.Token).ConfigureAwait(false), address, null);
            }
            catch (SocketException error) { return (null, address, error.SocketErrorCode); }
            catch (OperationCanceledException) when (budget.IsCancellationRequested) { return (null, address, null); }
        }
    }

    internal static async Task<Socket> ConnectSystemAsync(IPAddress address, int port, CancellationToken token)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
