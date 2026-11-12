namespace Ronet.Network;

public enum ConnectionState { Stopped, Starting, EngineRunning, Available, Partial, Error, Stopping }
public sealed record ConnectionStatus(ConnectionState State, string Detail);

public sealed class ConnectionSession(Routing routing, int port, Action<string> log) : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly Diagnostics diagnostics = new(routing);
    private CancellationTokenSource? running;
    private Task? listener;
    private int listeningPort;
    private bool proxyNeedsRecheck;
    private ConnectionStatus status = new(ConnectionState.Stopped, "Запустите прокси, затем откройте отдельный браузер.");

    public event Action? Changed;
    public ConnectionStatus Status { get { lock (sync) return status; } }
    public bool IsRunning => Status.State is ConnectionState.EngineRunning or ConnectionState.Available or ConnectionState.Partial;
    public bool NeedsRecheck { get { lock (sync) return proxyNeedsRecheck || routing.NeedsRecheck; } }

    public void InvalidateDiagnostics()
    {
        lock (sync)
        {
            if (status.State is ConnectionState.Available or ConnectionState.Partial)
                SetStatus(new(ConnectionState.EngineRunning, "Маршрут изменился. Проверка доступности обновляется."));
        }
    }

    public Task StartAsync()
    {
        lock (sync)
        {
            if (running is not null) return Task.CompletedTask;
            var stop = new CancellationTokenSource();
            running = stop;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetStatus(new(ConnectionState.Starting, "Запускается локальный прокси."));
            listener = Task.Run(() => RunAsync(stop, ready));
            return ready.Task;
        }
    }

    public async Task StopAsync()
    {
        Task? task;
        lock (sync)
        {
            if (running is null) return;
            SetStatus(new(ConnectionState.Stopping, "Закрываются соединения прокси."));
            running.Cancel();
            task = listener;
        }
        if (task is not null) await task.ConfigureAwait(false);
    }

    public async Task<ProbeResult[]> DiagnoseAsync(bool compareHapp, Uri? watch, CancellationToken token)
    {
        CancellationTokenSource linked;
        CancellationTokenSource? session;
        var network = routing.Snapshot;
        int proxyPort;
        lock (sync)
        {
            session = running;
            proxyPort = IsRunning ? listeningPort : 0;
            linked = session is null ? CancellationTokenSource.CreateLinkedTokenSource(token) :
                CancellationTokenSource.CreateLinkedTokenSource(token, session.Token);
        }
        using (linked)
        {
            var measured = await diagnostics.RunAsync(network, compareHapp, watch, linked.Token).ConfigureAwait(false);
            lock (sync)
            {
                if (running != session)
                    throw new OperationCanceledException(linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                if (!routing.RecordDiagnostics(network, measured))
                    throw new OperationCanceledException(linked.Token);
            }
            var proxy = proxyPort != 0
                ? await diagnostics.RunThroughProxyAsync(proxyPort, watch, linked.Token).ConfigureAwait(false) : [];
            lock (sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (running != session || routing.Snapshot.Generation != network.Generation)
                    throw new OperationCanceledException(linked.Token);
                if (proxyPort != 0 && IsRunning)
                {
                    var checks = proxy.Where(result => result.Scenario is Diagnostics.YouTubeSite or Diagnostics.YouTubeMedia
                        or Diagnostics.RobloxSite or Diagnostics.RobloxApi or Diagnostics.RobloxAssets or Diagnostics.DiscordGateway).ToArray();
                    bool available = checks.Any(check => check.Passed);
                    bool partial = checks.Any(check => !check.Passed && !check.Unmeasured);
                    bool unmeasured = checks.Any(check => check.Unmeasured);
                    proxyNeedsRecheck = partial;
                    SetStatus(new(available && !partial ? ConnectionState.Available :
                        available ? ConnectionState.Partial : ConnectionState.EngineRunning,
                        available && unmeasured ? "Часть HTTPS-сценариев ещё не измерена. См. диагностику." :
                        available ? "Проверены HTTPS-сценарии через локальный прокси. Результаты приведены в диагностике." :
                            "Прокси слушает локальный порт. Доступность сервисов не подтверждена."));
                }
            }
            return [..measured, ..proxy];
        }
    }

    private async Task RunAsync(CancellationTokenSource stop, TaskCompletionSource ready)
    {
        string? failure = null;
        try
        {
            await ConnectProxy.ListenAsync(port, routing.ConnectAsync, boundPort =>
            {
                lock (sync)
                {
                    if (stop.IsCancellationRequested) return;
                    listeningPort = boundPort;
                    SetStatus(new(ConnectionState.EngineRunning, $"Локальный прокси слушает 127.0.0.1:{boundPort}."));
                    ready.TrySetResult();
                }
                log($"Прокси запущен · 127.0.0.1:{boundPort}");
            }, log, stop.Token).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error.Message; }
        finally
        {
            lock (sync)
            {
                running = null;
                listeningPort = 0;
                proxyNeedsRecheck = false;
                stop.Dispose();
                SetStatus(failure is null ? new(ConnectionState.Stopped, "Прокси остановлен.") :
                    new(ConnectionState.Error, $"Ошибка прокси · {failure}"));
                ready.TrySetResult();
            }
            if (failure is not null) log($"Ошибка прокси · {failure}");
        }
    }

    private void SetStatus(ConnectionStatus value)
    {
        status = value;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
