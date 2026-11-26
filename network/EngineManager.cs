using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Ronet.Network;

public sealed record EngineStrategy(string Id, string Version, IReadOnlyList<string> Arguments,
    IReadOnlyList<string> RequiredFiles, string Protocols, string Limitations)
{
    public string Family { get; init; } = "";
    public BypassTargets Targets { get; init; }
    public string[] DomainExceptions { get; init; } = [];
}

public sealed record EngineExit(string Strategy, int? Code, string Reason, DateTimeOffset At, bool Unexpected = false);

public sealed class EngineManager(string storage, string bundled, Action<string> log, string? elevationExecutable = null,
    bool portableLauncher = false) : IAsyncDisposable
{
    internal EngineManager(string storage, string bundled, Action<string> log, bool brokerCapturesConflicts)
        : this(storage, bundled, log) => this.brokerCapturesConflicts = brokerCapturesConflicts;

    public const string PackageVersion = "zapret-" + WinwsVersion;
    public const string WinwsVersion = "72.9";
    public static IReadOnlyList<EngineStrategy> Strategies => BypassProfiles.Catalog;

    private readonly SemaphoreSlim gate = new(1);
    private readonly SemaphoreSlim operations = new(1);
    private Run? active;
    private readonly bool useBroker = elevationExecutable is not null && !IsAdministrator();
    private EngineBroker.Client? broker;
    private EngineStrategy? remoteStrategy;
    private bool cleaned;
    private int remoteInterface;
    private EngineExit? lastExit;
    private EngineExit? lastBrokerExit;
    private ProtectedDnsStatus? remoteDns;
    private ConflictDiagnostics.OwnProcess? localProcess;
    private ConflictDiagnostics.OwnProcess? remoteProcess;
    private string[]? brokerConflictLines;
    private readonly bool brokerCapturesConflicts;

    /// <summary>Interface index (--wf-iface) the running winws is bound to, or null when it is unbound or not running.
    /// Restart the engine when the direct adapter's IPv4 index differs from this.</summary>
    public int? BoundInterfaceIndex => useBroker ? (Volatile.Read(ref remoteInterface) is > 0 and var bound ? bound : null) : Volatile.Read(ref active)?.InterfaceIndex;

    public static string[] BuildArguments(EngineStrategy strategy, int? interfaceIndex, bool dryRun)
    {
        var args = new List<string>();
        if (dryRun) args.Add("--dry-run");
        if (interfaceIndex is > 0) args.Add("--wf-iface=" + interfaceIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        args.AddRange(strategy.Arguments);
        return [.. args];
    }

    public static bool IsValidInterfaceArgument(string argument) =>
        argument.StartsWith("--wf-iface=", StringComparison.Ordinal) && argument.Length > 11 && argument.Length <= 21 &&
        argument.AsSpan(11).IndexOfAnyExceptInRange('0', '9') < 0;

    private int? ResolveInterface()
    {
        int? index;
        try { index = NetworkDiscovery.Read(null).Direct?.IPv4; }
        catch (Exception error) when (error is System.Net.NetworkInformation.NetworkInformationException or InvalidOperationException)
        {
            index = null;
            log($"winws: не удалось определить адаптер: {error.Message}");
        }
        if (index is not > 0) { log("winws: прямой адаптер не найден, запуск без --wf-iface"); return null; }
        return index;
    }

    public EngineStrategy? Current => useBroker ? Volatile.Read(ref remoteStrategy) : Volatile.Read(ref active)?.Strategy;
    public EngineExit? LastExit => Volatile.Read(ref lastExit);
    public event Action<EngineExit>? Exited;

    /// <summary>Read a fresh inventory using the UI process's current Windows permissions.</summary>
    public (string? BlockingMessage, string[] Lines) ConflictReport()
    {
        var snapshot = ConflictDiagnostics.Read(OwnEngineProcess());
        return (snapshot.BlockingMessage(), snapshot.ReportLines("отчёт для поддержки"));
    }

    private ConflictDiagnostics.OwnProcess? OwnEngineProcess() =>
        useBroker ? Volatile.Read(ref remoteProcess) : Volatile.Read(ref localProcess);

    public Task StartAsync(string strategyId, CancellationToken token) =>
        ExclusiveAsync(() => StartCoreAsync(strategyId, token), token);

    public Task StopAsync() => ExclusiveAsync(StopCoreAsync, CancellationToken.None);

    private DnsForwarder? forwarder;
    private DnsFix.Target? dnsTarget;
    private string? dnsError;

    private async Task StopForwarderAsync()
    {
        if (forwarder is null) return;
        await forwarder.DisposeAsync().ConfigureAwait(false);
        forwarder = null;
        dnsTarget = null;
    }

    private string DnsBackup => DnsFix.BackupFile(Path.GetDirectoryName(Path.GetFullPath(storage))!);

    /// <summary>Points the direct adapter at the local DoH listener while the engine is running.</summary>
    public Task ApplyDnsFixAsync(CancellationToken token) => ExclusiveAsync(() => DnsCoreAsync("dns-apply", token), token);

    /// <summary>Puts the user's own DNS back; a no-op when nothing was changed.</summary>
    public Task RestoreDnsFixAsync(CancellationToken token = default) =>
        ExclusiveAsync(() => DnsCoreAsync("dns-restore", token), token);

    public async Task<ProtectedDnsStatus> DnsStatusAsync(CancellationToken token)
    {
        if (useBroker) return Volatile.Read(ref remoteDns) ?? new(false, false, false, File.Exists(DnsBackup), null, null);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return ReadLocalDnsStatus(); }
        finally { gate.Release(); }
    }

    internal async Task<EngineBroker.Reply> BrokerReplyAsync(string? commandError, EngineBroker.EventBuffer events)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Observe the exit even if the process wait continuation has yet to take the gate.
            if (active is { } run && run.Process.HasExited) await HandleLocalExitAsync(run).ConfigureAwait(false);
            string[]? conflictLines = brokerConflictLines;
            brokerConflictLines = null;
            return new(Current?.Id, active?.Process.TotalProcessorTime.Ticks, commandError, BoundInterfaceIndex,
                ReadLocalDnsStatus(), LastExit, events.Drain(), localProcess, conflictLines);
        }
        finally { gate.Release(); }
    }

    private ProtectedDnsStatus ReadLocalDnsStatus()
    {
        bool configured = false;
        string? error = dnsError;
        if (dnsTarget is { } target)
        {
            try
            {
                var direct = NetworkDiscovery.Read(null);
                configured = direct.Happ is null && direct.Direct is { } adapter && adapter.Id == target.Id &&
                    adapter.IPv4 == target.IPv4 && adapter.IPv6 == target.IPv6 && DnsFix.IsConfigured(target);
            }
            catch (NetworkInformationException failure)
            {
                error ??= $"Чтение DNS адаптера {target.Name}, код Windows {failure.NativeErrorCode}: {failure.Message}";
            }
        }
        return new(forwarder?.HasIPv4 == true, forwarder?.HasIPv6 == true, configured,
            File.Exists(DnsBackup), dnsTarget?.Name, error);
    }

    private readonly RuRoutes.Session ruRoutes = new();
    private string? lastRuRouteReport;

    /// <summary>Маршруты российских сайтов мимо туннеля, пока обход работает.</summary>
    public Task ApplyRuRoutesAsync(CancellationToken token) => ApplyRuRoutesAsync([], token);

    public Task ApplyRuRoutesAsync(string[] domains, CancellationToken token)
    {
        var hosts = RuRoutes.ParseDomains(string.Join(',', domains));
        string command = hosts.Length == 0 ? "ru-apply" : EngineBroker.RuApplyPrefix + string.Join(',', hosts);
        return ExclusiveAsync(() => RuCoreAsync(command, token), token);
    }

    public Task RemoveRuRoutesAsync() => ExclusiveAsync(() => RuCoreAsync("ru-remove", CancellationToken.None), CancellationToken.None);

    internal async Task RuCoreAsync(string command, CancellationToken token)
    {
        string[] domains = command.StartsWith(EngineBroker.RuApplyPrefix, StringComparison.Ordinal)
            ? RuRoutes.ParseDomains(command[EngineBroker.RuApplyPrefix.Length..]) : [];
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useBroker)
            {
                if (broker is null)
                {
                    if (command == "ru-remove") return;
                    throw new InvalidOperationException("Сначала включи обход.");
                }
                await SendToBrokerAsync(command, token).ConfigureAwait(false);
                return;
            }
            if (command == "ru-remove")
            {
                await Task.Run(ruRoutes.Remove, token).ConfigureAwait(false);
                lastRuRouteReport = null;
                return;
            }
            if (Current is null) throw new InvalidOperationException("Сначала включи обход.");

            string directory = Path.GetDirectoryName(Path.GetFullPath(storage))!;
            string report = await Task.Run(() => ruRoutes.ApplyAsync(directory, domains, token), token).ConfigureAwait(false);
            if (lastRuRouteReport == report) return;
            lastRuRouteReport = report;
            log("[Российские сайты напрямую] " + report);
        }
        finally { gate.Release(); }
    }

    private async Task RestoreRuRoutesOnStopAsync()
    {
        try { await Task.Run(ruRoutes.Remove).ConfigureAwait(false); }
        catch (Win32Exception error) { log("[Восстановление маршрутов] " + error.Message); }
        lastRuRouteReport = null;
    }

    internal async Task DnsCoreAsync(string command, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useBroker)
            {
                // An earlier session may have died while Windows still pointed at its loopback listener.
                // Recovery must work without starting winws (including when another bypass conflicts).
                bool recoveryOnly = false;
                if (broker is null)
                {
                    if (command != "dns-restore") throw new InvalidOperationException("Сначала включи обход.");
                    if (!File.Exists(DnsBackup)) return;
                    log("Восстановление DNS прошлого сеанса: запускаю помощник с правами администратора без включения обхода.");
                    broker = await EngineBroker.LaunchAsync(elevationExecutable!, portableLauncher, token).ConfigureAwait(false);
                    recoveryOnly = true;
                }
                try { await SendToBrokerAsync(command, token).ConfigureAwait(false); }
                finally { if (recoveryOnly) CloseBroker(); }
                return;
            }
            await ChangeLocalDnsAsync(command, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task ChangeLocalDnsAsync(string command, CancellationToken token)
    {
        string backup = DnsBackup;
        try
        {
            if (command == "dns-restore")
            {
                if (File.Exists(backup)) RequireDnsPrivileges();
                if (await DnsFix.RestoreAsync(backup, token).ConfigureAwait(false))
                    log("Исходные настройки DNS восстановлены.");
                await StopForwarderAsync().ConfigureAwait(false);
                dnsError = null;
                return;
            }

            if (Current is null) throw new InvalidOperationException("Защищённый DNS: сначала включи обход.");
            RequireDnsPrivileges();
            var target = DnsFix.SelectAdapter();
            forwarder ??= DnsForwarder.Start(DnsForwarder.Upstreams, DnsForwarder.DnsPort,
                target.IPv4 is not null, target.IPv6 is not null);
            forwarder.RequireListeners(target.IPv4 is not null, target.IPv6 is not null);
            // Keep the listener available if rollback fails and Windows can still point at it.
            if (dnsTarget != target || !DnsFix.IsConfigured(target))
            {
                await forwarder.VerifyUpstreamAsync(token).ConfigureAwait(false);
                dnsTarget = target;
                await DnsFix.ApplyAsync(backup, target, token).ConfigureAwait(false);
                log("Аварийное восстановление DNS подготовлено: Windows вернёт исходные настройки после перезапуска, даже без запуска фиксера.");
            }
            dnsError = null;
            log($"Защищённый DNS настроен на адаптере {target.Name}, локальный сервер: " +
                string.Join(", ", new[] { target.IPv4 is null ? null : "127.0.0.1", target.IPv6 is null ? null : "::1" }.OfType<string>()) + ".");
        }
        catch (Exception error)
        {
            dnsError = error.Message;
            if (!File.Exists(backup)) await StopForwarderAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void RequireDnsPrivileges()
    {
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Изменение DNS: права администратора отсутствуют, код Windows 5.");
    }

    internal async Task<T> ExclusiveAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { operations.Release(); }
    }

    private Task ExclusiveAsync(Func<Task> work, CancellationToken token) => ExclusiveAsync(async () =>
    {
        await work().ConfigureAwait(false);
        return true;
    }, token);

    internal async Task StartCoreAsync(string strategyId, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useBroker) CleanupLegacyStorage();
            var timing = Stopwatch.StartNew();
            if (useBroker)
            {
                if (BypassProfiles.Find(strategyId) is null)
                    throw new ArgumentException("Неизвестная стратегия zapret.", nameof(strategyId));
                if (broker is null)
                {
                    broker = await EngineBroker.LaunchAsync(elevationExecutable!, portableLauncher, token).ConfigureAwait(false);
                    log($"Запуск помощника WinDivert и запрос Windows: {timing.ElapsedMilliseconds} мс.");
                    _ = ObserveBrokerAsync(broker);
                }
                await SendToBrokerAsync("start " + strategyId, token).ConfigureAwait(false);
                if (Current?.Id != strategyId) throw new IOException("Помощник не подтвердил запуск winws.");
                log($"{PackageVersion}, {strategyId}, отдельный процесс WinDivert");
                return;
            }
            if (active is { } running && !running.Process.HasExited)
            {
                if (running.Strategy.Id == strategyId) return;
                throw new InvalidOperationException("Остановите текущую стратегию zapret перед переключением.");
            }
            if (active is { } exited) await HandleLocalExitAsync(exited).ConfigureAwait(false);

            var strategy = BypassProfiles.Find(strategyId) ?? throw new ArgumentException("Неизвестная стратегия.", nameof(strategyId));
            CheckPrerequisites();
            int? iface = ResolveInterface();
            long prerequisitesMs = timing.ElapsedMilliseconds;
            var package = await EnginePackage.OpenAsync(bundled, log, token).ConfigureAwait(false);
            long packageMs = timing.ElapsedMilliseconds;
            Run? run = null;
            try
            {
                await ValidateArgumentsAsync(package.Directory, strategy, iface, token).ConfigureAwait(false);
                long validationMs = timing.ElapsedMilliseconds;
                run = LaunchExclusive(package, strategy, iface);
                long launchMs = timing.ElapsedMilliseconds;
                var wait = run.Process.WaitForExitAsync(token);
                var startup = Task.Delay(800, token);
                if (await Task.WhenAny(wait, startup).ConfigureAwait(false) == wait)
                {
                    await wait.ConfigureAwait(false);
                    string reason = $"winws завершился при запуске, код {run.Process.ExitCode}.";
                    Volatile.Write(ref lastExit, new(strategy.Id, run.Process.ExitCode, reason, DateTimeOffset.Now));
                    throw new InvalidOperationException(reason);
                }
                await startup.ConfigureAwait(false);
                DateTimeOffset? started = null;
                try { started = run.Process.StartTime; }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
                Volatile.Write(ref localProcess, new(run.Process.Id, Environment.ProcessId, started, run.InterfaceIndex));
                active = run;
                _ = ObserveExitAsync(run);
                log($"{PackageVersion}, {strategy.Id}, PID {run.Process.Id}, iface {(iface?.ToString() ?? "none")}");
                log($"Запуск winws за {timing.ElapsedMilliseconds} мс. Адаптер и конфликты {prerequisitesMs} мс, " +
                    $"пакет {packageMs - prerequisitesMs} мс, проверка аргументов {validationMs - packageMs} мс, " +
                    $"запуск процесса {launchMs - validationMs} мс, наблюдение {timing.ElapsedMilliseconds - launchMs} мс.");
            }
            catch
            {
                if (run is null) package.Dispose();
                else await run.StopAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal async Task StopCoreAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (useBroker)
            {
                if (broker is not null) await SendToBrokerAsync("stop", CancellationToken.None).ConfigureAwait(false);
                return;
            }
            var run = active;
            if (run is not null && run.Process.HasExited)
            {
                await HandleLocalExitAsync(run).ConfigureAwait(false);
                return;
            }
            active = null;
            Volatile.Write(ref localProcess, null);
            try { if (run is not null) await run.StopAsync().ConfigureAwait(false); }
            finally { await RestoreRuRoutesOnStopAsync().ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }

    internal async Task<TimeSpan?> CpuTimeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (useBroker)
                return broker is not null && (await SendToBrokerAsync("status", CancellationToken.None).ConfigureAwait(false)).CpuTicks is long ticks
                    ? TimeSpan.FromTicks(ticks) : null;
            return active is { } run && !run.Process.HasExited ? run.Process.TotalProcessorTime : null;
        }
        catch (InvalidOperationException) { return null; }
        finally { gate.Release(); }
    }

    internal void CheckPrerequisites(string context = "перед запуском")
    {
        if (!useBroker && !IsAdministrator())
            throw new InvalidOperationException("Для запуска WinDivert откройте SV FIXER PC с правами администратора.");
        var snapshot = ConflictDiagnostics.Read(OwnEngineProcess());
        string? conflict = snapshot.BlockingMessage();
        if (conflict is null && (context != "перед запуском" ||
            (snapshot.Processes.Count == 0 && snapshot.Services.Count == 0 && snapshot.Errors.Count == 0))) return;
        LogConflicts(snapshot.ReportLines(context));
        if (conflict is not null) throw new InvalidOperationException(conflict);
    }

    private void LogConflicts(string[] lines)
    {
        if (brokerCapturesConflicts)
            brokerConflictLines = brokerConflictLines is null ? lines : [.. brokerConflictLines, .. lines];
        else
            foreach (string line in lines) log(line);
    }

    private async Task<EngineBroker.Reply> SendToBrokerAsync(string command, CancellationToken token)
    {
        EngineBroker.Reply reply;
        try { reply = await broker!.SendAsync(command, token).ConfigureAwait(false); }
        catch (Exception error)
        {
            string? previous = Current?.Id;
            CloseBroker();
            if (previous is not null)
            {
                string operation = command.Split(' ', 2)[0];
                string reason = $"Помощник WinDivert, команда {operation}: {error.Message}";
                RecordExit(new(previous, null, reason, DateTimeOffset.Now, Unexpected: command != "stop"));
            }
            throw;
        }
        Volatile.Write(ref remoteStrategy, BypassProfiles.Find(reply.Strategy));
        Volatile.Write(ref remoteInterface, reply.Strategy is null ? 0 : reply.InterfaceIndex ?? 0);
        Volatile.Write(ref remoteDns, reply.Dns);
        Volatile.Write(ref remoteProcess, reply.OwnProcess);
        if (reply.Events is { } messages)
            foreach (string message in messages) log(message);
        if (reply.ConflictLines is { } conflictLines)
            foreach (string line in conflictLines) log(line);
        if (reply.LastExit is { } exit && exit != lastBrokerExit)
        {
            lastBrokerExit = exit;
            // Startup errors are returned to the caller and have their own recovery path.
            if (exit.Unexpected) RecordExit(exit);
            else Volatile.Write(ref lastExit, exit);
        }
        if (reply.Error is not null) throw new InvalidOperationException(reply.Error);
        return reply;
    }

    private async Task ObserveBrokerAsync(EngineBroker.Client observed)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (broker != observed) return;
                try { await SendToBrokerAsync("status", CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error)
                {
                    log($"Помощник WinDivert отключился: {error.Message}");
                }
                if (broker != observed) return;
            }
            finally { gate.Release(); }
        }
    }

    private void CloseBroker()
    {
        var client = broker;
        broker = null;
        Volatile.Write(ref remoteStrategy, null);
        Volatile.Write(ref remoteInterface, 0);
        Volatile.Write(ref remoteDns, null);
        Volatile.Write(ref remoteProcess, null);
        lastBrokerExit = null;
        client?.Dispose();
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void CleanupLegacyStorage()
    {
        if (cleaned) return;
        cleaned = true;
        try
        {
            var root = new DirectoryInfo(storage);
            if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                try
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (entry is FileInfo { Name: "selected.txt" } or FileInfo { Extension: ".tmp" }) entry.Delete();
                    else if (entry is DirectoryInfo { Name.Length: > 33 } directory && directory.Name[^33] == '-' &&
                        Guid.TryParseExact(directory.Name[^32..], "N", out _)) EnginePackage.RemoveLegacyStoragePackage(directory.FullName);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private async Task ValidateArgumentsAsync(string directory, EngineStrategy strategy, int? iface, CancellationToken token)
    {
        var run = Launch(directory, strategy, iface, dryRun: true);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            await run.Process.WaitForExitAsync(budget.Token).ConfigureAwait(false);
            if (run.Process.ExitCode != 0)
                throw new IOException($"Проверка {strategy.Id} завершилась с кодом {run.Process.ExitCode}.");
        }
        finally { await run.StopAsync().ConfigureAwait(false); }
    }

    private Run Launch(string directory, EngineStrategy strategy, int? iface, bool dryRun)
    {
        using var job = WindowsJob.Create();
        var info = new ProcessStartInfo(Path.Combine(directory, "winws.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment.Clear();
        info.Environment["SystemRoot"] = windows;
        info.Environment["PATH"] = Path.Combine(windows, "System32");
        info.Environment["TEMP"] = info.Environment["TMP"] = directory;
        foreach (string argument in BuildArguments(strategy, iface, dryRun)) info.ArgumentList.Add(argument);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) log($"winws: {e.Data}"); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) log($"winws: {e.Data}"); };
        try
        {
            process.Start();
            try { job.Assign(process); }
            catch (Win32Exception) when (dryRun && process.HasExited) { }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new(strategy, process, job.Transfer()) { InterfaceIndex = iface is > 0 ? iface : null };
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
            throw;
        }
    }

    private Run LaunchExclusive(EnginePackage.Lease package, EngineStrategy strategy, int? iface)
    {
        using var mutex = new Mutex(false, @"Global\SV-FIXER-PC-winws-launch");
        bool entered;
        try { entered = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { entered = true; }
        if (!entered)
        {
            var snapshot = ConflictDiagnostics.Read(OwnEngineProcess());
            LogConflicts(snapshot.ReportLines("одновременный запуск"));
            throw new InvalidOperationException("Другой экземпляр SV FIXER PC запускает zapret. Подождите и повторите. Подробности в журнале.");
        }
        try
        {
            CheckPrerequisites("непосредственно перед запуском winws");
            return Launch(package.Directory, strategy, iface, dryRun: false) with { Package = package };
        }
        finally { mutex.ReleaseMutex(); }
    }

    private async Task ObserveExitAsync(Run run)
    {
        try { await run.Process.WaitForExitAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { return; }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (active != run) return;
            await HandleLocalExitAsync(run).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task HandleLocalExitAsync(Run run)
    {
        RecordLocalExit(run);
        await RestoreRuRoutesOnStopAsync().ConfigureAwait(false);
        if (forwarder is null) return;
        try
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ChangeLocalDnsAsync("dns-restore", restore.Token).ConfigureAwait(false);
        }
        catch (Exception error) { log($"DNS после остановки winws: {error.Message}"); }
    }

    private void RecordLocalExit(Run run)
    {
        active = null;
        Volatile.Write(ref localProcess, null);
        int code = run.Process.ExitCode;
        run.Dispose();
        RecordExit(new(run.Strategy.Id, code, $"winws неожиданно завершился, код {code}.", DateTimeOffset.Now, Unexpected: true));
    }

    private void RecordExit(EngineExit exit)
    {
        Volatile.Write(ref lastExit, exit);
        log(exit.Reason);
        if (exit.Unexpected) Exited?.Invoke(exit);
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally
        {
            // The elevated side (the broker, or the app itself when run as administrator) never leaves DNS changed behind.
            if (!useBroker)
            {
                try { await DnsCoreAsync("dns-restore", CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception or InvalidDataException or System.Text.Json.JsonException)
                {
                    log($"DNS не восстановлен: {error.Message}");
                }
            }
            await gate.WaitAsync().ConfigureAwait(false);
            try { CloseBroker(); }
            finally { gate.Release(); }
        }
    }

    private sealed record Run(EngineStrategy Strategy, Process Process, SafeFileHandle Job) : IDisposable
    {
        internal EnginePackage.Lease? Package { get; init; }
        internal int? InterfaceIndex { get; init; }
        internal async Task StopAsync()
        {
            Job.Dispose();
            try { await Process.WaitForExitAsync().ConfigureAwait(false); }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            Job.Dispose();
            Process.Dispose();
            Package?.Dispose();
        }
    }

    private sealed class WindowsJob(SafeFileHandle handle) : IDisposable
    {
        private bool transferred;

        internal static WindowsJob Create()
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION. LimitFlags is at offset 16.
            byte[] limits = new byte[IntPtr.Size == 8 ? 144 : 112];
            limits[17] = 0x20; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle, 9, limits, (uint)limits.Length))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            return new(handle);
        }

        internal void Assign(Process process)
        {
            if (!AssignProcessToJobObject(handle, process.SafeHandle)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal SafeFileHandle Transfer()
        {
            transferred = true;
            return handle;
        }

        public void Dispose() { if (!transferred) handle.Dispose(); }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int type, byte[] data, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    }
}
