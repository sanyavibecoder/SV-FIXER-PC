using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Ronet.Network;

public sealed record EngineStrategy(string Id, string Version, IReadOnlyList<string> Arguments,
    IReadOnlyList<string> RequiredFiles, string Protocols, string Limitations)
{
    public string Family { get; init; } = "";
    public BypassTargets Targets { get; init; }
    public string[] DomainExceptions { get; init; } = [];
}

public sealed class EngineManager(string storage, string bundled, Action<string> log, string? elevationExecutable = null,
    bool portableLauncher = false) : IAsyncDisposable
{
    public const string PackageVersion = "zapret-" + WinwsVersion;
    public const string WinwsVersion = "72.9";
    public static IReadOnlyList<EngineStrategy> Strategies => BypassProfiles.Catalog;

    private static readonly Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["winws.exe"] = "AFFB4F69D2EA302A7ABCCD5325D81826E140DDAE014F1E070BC4A6C0DD555188",
        ["WinDivert.dll"] = "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2",
        ["WinDivert64.sys"] = "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2",
        ["cygwin1.dll"] = "103104A52E5293CE418944725DF19E2BF81AD9269B9A120D71D39028E821499B",
        [BypassProfiles.FakeTls] = "936C2BEE4CFB80AA3C426B2DCBCC834B3FBCD1ADB17172959DC569C73A14275C",
        [BypassProfiles.Quic] = "F4589C57749F956BB30538197A521D7005F8B0A8723B4707E72405E51DDAC50A",
        [BypassProfiles.Tls4pda] = "EEFEAF09DDE8D69B1F176212541F63C68B314A33A335ECED99A8A29F17254DA8",
        [BypassProfiles.DiscordUdp] = "2FE18B3BD20807D36704D0B072092EE49AE84EDCA907A4420AB9A0F0F28FDDCF",
        [BypassProfiles.Stun] = "9CD5469309780CA56C0BD97266524A48C7EE529D02C3179CFECB20B260A59641",
        [BypassProfiles.Sferum] = "E6DD8D724EECC6A7340BF64E2EBEC81C60BC4E078C6F702B4B6BA9BF184180AD"
    };
    private readonly SemaphoreSlim gate = new(1);
    private readonly SemaphoreSlim operations = new(1);
    private Run? active;
    private readonly bool useBroker = elevationExecutable is not null && !IsAdministrator();
    private EngineBroker.Client? broker;
    private EngineStrategy? remoteStrategy;
    private bool cleaned;
    private int remoteInterface;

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
    public event Action<string, int>? Exited;

    public Task StartAsync(string strategyId, CancellationToken token) =>
        ExclusiveAsync(() => StartCoreAsync(strategyId, token), token);

    public Task StopAsync() => ExclusiveAsync(StopCoreAsync, CancellationToken.None);

    private DnsForwarder? forwarder;

    private async Task StopForwarderAsync()
    {
        if (forwarder is null) return;
        await forwarder.DisposeAsync().ConfigureAwait(false);
        forwarder = null;
    }

    private string DnsBackup => DnsFix.BackupFile(Path.GetDirectoryName(Path.GetFullPath(storage))!);

    /// <summary>Puts public DNS on the direct adapter so Roblox images load; needs the engine (and its broker) started first.</summary>
    public Task ApplyDnsFixAsync(CancellationToken token) => ExclusiveAsync(() => DnsCoreAsync("dns-apply", token), token);

    /// <summary>Puts the user's own DNS back; a no-op when nothing was changed.</summary>
    public Task RestoreDnsFixAsync() => ExclusiveAsync(() => DnsCoreAsync("dns-restore", CancellationToken.None), CancellationToken.None);

    /// <summary>Маршруты российских сетей мимо туннеля, пока обход работает; список уже должен лежать в папке данных.</summary>
    public Task ApplyRuRoutesAsync(CancellationToken token) => ExclusiveAsync(() => RuCoreAsync("ru-apply", token), token);

    public Task RemoveRuRoutesAsync() => ExclusiveAsync(() => RuCoreAsync("ru-remove", CancellationToken.None), CancellationToken.None);

    internal async Task RuCoreAsync(string command, CancellationToken token)
    {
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
            string directory = Path.GetDirectoryName(Path.GetFullPath(storage))!;
            await Task.Run(() =>
            {
                if (command == "ru-apply") log($"Маршруты России напрямую: {RuRoutes.Apply(directory)} сетей.");
                else RuRoutes.Remove(directory);
            }, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task DnsCoreAsync(string command, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useBroker)
            {
                // Without a broker nothing elevated changed DNS in this run, and a broker restores on its own exit.
                if (broker is null)
                {
                    if (command == "dns-restore") return;
                    throw new InvalidOperationException("Сначала включи обход.");
                }
                await SendToBrokerAsync(command, token).ConfigureAwait(false);
                return;
            }
            string backup = DnsBackup;
            if (command == "dns-apply")
            {
                // The forwarder answers over HTTPS; if port 53 is taken, plain public DNS is still better than nothing.
                if (forwarder is null)
                    try { forwarder = DnsForwarder.Start(); }
                    catch (System.Net.Sockets.SocketException error) { log($"Локальный DNS не запущен: {error.Message}"); }
                bool? local = forwarder is null ? null : forwarder.HasIPv6;
                try { await Task.Run(() => DnsFix.Apply(backup, local), token).ConfigureAwait(false); }
                catch
                {
                    await StopForwarderAsync().ConfigureAwait(false);
                    throw;
                }
                return;
            }
            try { await Task.Run(() => DnsFix.Restore(backup), token).ConfigureAwait(false); }
            finally { await StopForwarderAsync().ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }

    internal async Task VerifyBundledAsync(CancellationToken token) =>
        DisposeFiles(await VerifyAsync(bundled, token).ConfigureAwait(false));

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
            CleanupLegacyStorage();
            if (useBroker)
            {
                if (BypassProfiles.Find(strategyId) is null)
                    throw new ArgumentException("Неизвестная стратегия zapret.", nameof(strategyId));
                if (broker is null)
                {
                    broker = await EngineBroker.LaunchAsync(elevationExecutable!, portableLauncher, token).ConfigureAwait(false);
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
            if (active is { } exited) { active = null; exited.Dispose(); }

            var strategy = BypassProfiles.Find(strategyId) ?? throw new ArgumentException("Неизвестная стратегия.", nameof(strategyId));
            CheckPrerequisites();
            int? iface = ResolveInterface();

            var (source, sourceFiles) = await OpenSelectedAsync(token).ConfigureAwait(false);
            string package;
            try { package = await StageForLaunchAsync(source, sourceFiles, token).ConfigureAwait(false); }
            finally { DisposeFiles(sourceFiles); }
            List<FileStream>? files = null;
            Run? run = null;
            try
            {
                files = await VerifyAsync(package, token).ConfigureAwait(false);
                var validationFiles = await VerifyAsync(package, token).ConfigureAwait(false);
                await ValidateArgumentsAsync(package, strategy, iface, validationFiles, token).ConfigureAwait(false);
                run = LaunchExclusive(package, strategy, iface, files) with { PrivateDirectory = package };
                var wait = run.Process.WaitForExitAsync(token);
                var startup = Task.Delay(800, token);
                if (await Task.WhenAny(wait, startup).ConfigureAwait(false) == wait)
                {
                    await wait.ConfigureAwait(false);
                    throw new InvalidOperationException($"winws завершился при запуске, код {run.Process.ExitCode}.");
                }
                await startup.ConfigureAwait(false);
                active = run;
                _ = ObserveExitAsync(run);
                log($"{PackageVersion}, {strategy.Id}, PID {run.Process.Id}, iface {(iface?.ToString() ?? "none")}");
            }
            catch
            {
                if (run is null)
                {
                    if (files is not null) DisposeFiles(files);
                    RemovePackageDirectory(package);
                }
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
            active = null;
            if (run is not null) await run.StopAsync().ConfigureAwait(false);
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

    internal void CheckPrerequisites()
    {
        if (!useBroker && !IsAdministrator())
            throw new InvalidOperationException("Для запуска WinDivert откройте SV FIXER PC с правами администратора.");
        string? conflict = FindConflict();
        if (conflict is not null) throw new InvalidOperationException($"Обнаружен возможный конфликт: {conflict}.");
    }

    private async Task<EngineBroker.Reply> SendToBrokerAsync(string command, CancellationToken token)
    {
        EngineBroker.Reply reply;
        try { reply = await broker!.SendAsync(command, token).ConfigureAwait(false); }
        catch
        {
            CloseBroker();
            throw;
        }
        Volatile.Write(ref remoteStrategy, BypassProfiles.Find(reply.Strategy));
        Volatile.Write(ref remoteInterface, reply.Strategy is null ? 0 : reply.InterfaceIndex ?? 0);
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
                string? previous = Current?.Id;
                int exitCode;
                try { exitCode = (await SendToBrokerAsync("status", CancellationToken.None).ConfigureAwait(false)).ExitCode; }
                catch (Exception error)
                {
                    log($"Помощник WinDivert отключился: {error.Message}");
                    exitCode = -1;
                }
                if (previous is not null && Current is null) Exited?.Invoke(previous, exitCode);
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
        client?.Dispose();
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private async Task<(string, List<FileStream>)> OpenSelectedAsync(CancellationToken token) =>
        (bundled, await VerifyAsync(bundled, token).ConfigureAwait(false));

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
                        Guid.TryParseExact(directory.Name[^32..], "N", out _)) RemovePackageDirectory(directory.FullName);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<List<FileStream>> VerifyAsync(string directory, CancellationToken token)
    {
        var files = new List<FileStream>();
        try
        {
            foreach (var (file, expected) in hashes)
            {
                var stream = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.Read, FileShare.Read,
                    8192, FileOptions.Asynchronous);
                files.Add(stream);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                if (actual != expected) throw new IOException($"SHA-256 не совпадает для {file}.");
            }
            return files;
        }
        catch { DisposeFiles(files); throw; }
    }

    private static async Task<string> StageForLaunchAsync(string source, List<FileStream> files, CancellationToken token)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string directory = Path.Combine(windows, "Temp", "SV-FIXER-PC-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { administrators, system })
            security.AddAccessRule(new(account, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).Create(security);
        try
        {
            foreach (var file in files)
            {
                string name = Path.GetRelativePath(source, file.Name);
                if (!hashes.ContainsKey(name)) throw new IOException("Неизвестный файл пакета.");
                await using var target = new FileStream(Path.Combine(directory, name), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous);
                file.Position = 0;
                await file.CopyToAsync(target, token).ConfigureAwait(false);
            }
            return directory;
        }
        catch
        {
            RemovePackageDirectory(directory);
            throw;
        }
    }

    private static bool RemovePackageDirectory(string directory)
    {
        try
        {
            foreach (string file in hashes.Keys) File.Delete(Path.Combine(directory, file));
            Directory.Delete(directory);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task ValidateArgumentsAsync(string directory, EngineStrategy strategy, int? iface, List<FileStream> files, CancellationToken token)
    {
        Run? run = null;
        try
        {
            run = Launch(directory, strategy, iface, files, dryRun: true);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            await run.Process.WaitForExitAsync(budget.Token).ConfigureAwait(false);
            if (run.Process.ExitCode != 0)
                throw new IOException($"Проверка {strategy.Id} завершилась с кодом {run.Process.ExitCode}.");
        }
        finally
        {
            if (run is null) DisposeFiles(files);
            else await run.StopAsync().ConfigureAwait(false);
        }
    }

    private Run Launch(string directory, EngineStrategy strategy, int? iface, List<FileStream> files, bool dryRun)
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
            return new(strategy, process, job.Transfer(), files) { InterfaceIndex = iface is > 0 ? iface : null };
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
            throw;
        }
    }

    private Run LaunchExclusive(string directory, EngineStrategy strategy, int? iface, List<FileStream> files)
    {
        using var mutex = new Mutex(false, @"Global\SV-FIXER-PC-winws-launch");
        bool entered;
        try { entered = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { entered = true; }
        if (!entered) throw new InvalidOperationException("Другой экземпляр SV FIXER PC запускает zapret.");
        try
        {
            CheckPrerequisites();
            return Launch(directory, strategy, iface, files, dryRun: false);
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
            active = null;
            int code = run.Process.ExitCode;
            run.Dispose();
            log($"winws неожиданно завершился, код {code}.");
            Exited?.Invoke(run.Strategy.Id, code);
        }
        finally { gate.Release(); }
    }

    private static string? FindConflict()
    {
        foreach (string name in new[] { "winws", "winws2", "goodbyedpi" })
        {
            var matches = Process.GetProcessesByName(name);
            foreach (var process in matches) process.Dispose();
            if (matches.Length > 0) return name;
        }
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        foreach (string name in services?.GetSubKeyNames() ?? [])
        {
            using var service = services!.OpenSubKey(name);
            if (service?.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) is string path &&
                new[] { "winws.exe", "winws2.exe", "goodbyedpi.exe" }.Any(exe => path.Contains(exe, StringComparison.OrdinalIgnoreCase)))
                return $"зарегистрированная служба {name}";
        }
        return null;
    }

    private static void DisposeFiles(List<FileStream> files)
    {
        foreach (var file in files) file.Dispose();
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

    private sealed record Run(EngineStrategy Strategy, Process Process, SafeFileHandle Job, List<FileStream> Files) : IDisposable
    {
        internal string? PrivateDirectory { get; init; }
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
            DisposeFiles(Files);
            if (PrivateDirectory is not null) RemovePackageDirectory(PrivateDirectory);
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
