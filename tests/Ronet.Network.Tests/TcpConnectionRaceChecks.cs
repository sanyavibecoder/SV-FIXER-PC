using System.Net;
using System.Net.Sockets;
using Ronet.Network;

internal static class TcpConnectionRaceChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var preferredSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            using Socket preferred = await TcpConnectionRace.ConnectAsync("localhost", port,
                [IPAddress.IPv6Loopback, IPAddress.Loopback], (address, _, _) =>
                    address.AddressFamily == AddressFamily.InterNetworkV6 ? Task.FromResult(preferredSocket) :
                        throw new InvalidOperationException("IPv4 started before the preferred IPv6 address completed."), token);
            if (!ReferenceEquals(preferredSocket, preferred))
                throw new InvalidOperationException("The preferred IPv6 socket did not win the TCP race.");

            bool firstCanceled = false;
            using Socket fallback = await TcpConnectionRace.ConnectAsync("localhost", port,
                [IPAddress.IPv6Loopback, IPAddress.Loopback], async (address, destinationPort, cancellation) =>
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        return await TcpConnectionRace.ConnectSystemAsync(address, destinationPort, cancellation);
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
                    finally { firstCanceled = cancellation.IsCancellationRequested; }
                    throw new InvalidOperationException("The stalled address should be canceled.");
                }, token);
            if (!firstCanceled || fallback.RemoteEndPoint is not IPEndPoint { AddressFamily: AddressFamily.InterNetwork })
                throw new InvalidOperationException("TCP fallback did not use IPv4 and cancel the stalled IPv6 attempt.");

            using Socket afterRefusal = await TcpConnectionRace.ConnectAsync("localhost", port,
                [IPAddress.IPv6Loopback, IPAddress.Loopback], (address, destinationPort, cancellation) =>
                    address.AddressFamily == AddressFamily.InterNetwork
                        ? TcpConnectionRace.ConnectSystemAsync(address, destinationPort, cancellation)
                        : Task.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused)), token);
            if (afterRefusal.RemoteEndPoint is not IPEndPoint { AddressFamily: AddressFamily.InterNetwork })
                throw new InvalidOperationException("TCP fallback did not continue after IPv6 refused the connection.");

            using var lateSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var lateHandle = lateSocket.SafeHandle;
            using Socket winner = await TcpConnectionRace.ConnectAsync("localhost", port,
                [IPAddress.IPv6Loopback, IPAddress.Loopback], async (address, destinationPort, cancellation) =>
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        return await TcpConnectionRace.ConnectSystemAsync(address, destinationPort, cancellation);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = cancellation.Register(() => release.SetResult());
                    await release.Task;
                    return lateSocket;
                }, token);
            if (!lateHandle.IsClosed || winner.SafeHandle.IsClosed)
                throw new InvalidOperationException("A losing TCP socket was retained or the winner was disposed.");

            try
            {
                using Socket unexpected = await TcpConnectionRace.ConnectAsync("localhost", port,
                    [IPAddress.IPv6Loopback, IPAddress.Loopback], async (address, _, cancellation) =>
                    {
                        if (address.AddressFamily == AddressFamily.InterNetwork)
                            throw new SocketException((int)SocketError.ConnectionRefused);
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                        throw new InvalidOperationException("The stalled address should time out.");
                    }, token, TimeSpan.FromSeconds(1));
                throw new InvalidOperationException("No TCP candidate should connect.");
            }
            catch (RouteException error) when (error.Stage == ProbeStage.Tcp && error.Failure == Failure.Timeout &&
                error.Message.Contains("IPv6") && error.Message.Contains("IPv4") && error.Message.Contains("ConnectionRefused")) { }

            try
            {
                using Socket unexpected = await TcpConnectionRace.ConnectAsync("localhost", port,
                    [IPAddress.IPv6Loopback, IPAddress.Loopback], (_, _, _) =>
                        Task.FromException<Socket>(new SocketException((int)SocketError.ConnectionRefused)), token);
                throw new InvalidOperationException("All TCP candidates refused the connection.");
            }
            catch (RouteException error) when (error.Stage == ProbeStage.Tcp && error.Failure == Failure.Refused) { }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                using Socket unexpected = await TcpConnectionRace.ConnectAsync("localhost", port,
                    [IPAddress.Loopback], (_, _, _) =>
                    {
                        stop.Cancel();
                        return Task.FromException<Socket>(new SocketException((int)SocketError.ConnectionAborted));
                    }, stop.Token);
                throw new InvalidOperationException("TCP caller cancellation should be propagated.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
        }
        finally { listener.Stop(); }
    }
}
