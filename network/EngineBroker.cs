using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Ronet.Network;

public static class EngineBroker
{
    public const string Mode = "--engine-broker";
    private const string Prefix = "SV-FIXER-PC-engine-";
    private const string PreparePackageCommand = "prepare-package";
    private const string ClearPackageCommand = "clear-package";
    internal const string RuApplyPrefix = "ru-apply ";
    /// <summary>Имя, под которым portable-лаунчер распаковывает и запускает приложение.</summary>
    public const string PortableAppName = "SV-FIXER-PC-app.exe";
    internal sealed record Reply(string? Strategy, long? CpuTicks, string? Error, int? InterfaceIndex = null,
        ProtectedDnsStatus? Dns = null, EngineExit? LastExit = null, string[]? Events = null,
        ConflictDiagnostics.OwnProcess? OwnProcess = null, string[]? ConflictLines = null);

    internal sealed class EventBuffer
    {
        private readonly Queue<string> messages = new();

        internal void Add(string message)
        {
            lock (messages)
            {
                if (messages.Count >= 48) messages.Dequeue();
                messages.Enqueue(message.Length > 400 ? message[..400] + "…" : message);
            }
        }

        internal string[] Drain()
        {
            lock (messages)
            {
                string[] batch = messages.ToArray();
                messages.Clear();
                return batch;
            }
        }
    }

    internal static async Task<Client> LaunchAsync(string executable, bool portableLauncher, CancellationToken token)
    {
        string name = Prefix + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
            info.ArgumentList.Add(Mode);
            info.ArgumentList.Add(name);
            info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var launch = Task.Run(() => Process.Start(info) ?? throw new IOException("Не удалось запустить помощник WinDivert."));
            try { process = await launch.WaitAsync(token).ConfigureAwait(false); }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException("Запуск помощника отменён в Windows.", error);
            }
            catch (OperationCanceledException)
            {
                _ = launch.ContinueWith(task =>
                {
                    if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    else _ = task.Exception;
                }, TaskScheduler.Default);
                throw;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(portableLauncher ? 35 : 10));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ||
                (pid != process.Id && (!portableLauncher || !IsPortableChild(pid, (uint)process.Id))))
                throw new IOException("Не удалось подтвердить процесс помощника WinDivert.");
            return new(pipe, process);
        }
        catch
        {
            pipe.Dispose();
            process?.Dispose();
            throw;
        }
    }

    internal static bool IsPortableChild(uint pid, uint parent)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot.IsInvalid) return false;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) return false;
        do
        {
            if (entry.Id == pid)
                return entry.Parent == parent &&
                    string.Equals(entry.Executable, PortableAppName, StringComparison.OrdinalIgnoreCase);
        } while (Process32NextW(snapshot, ref entry));
        return false;
    }

    public static bool MayHaveEngineCache() => EnginePackage.MayHavePersistentCache();

    public static Task PrepareEngineCacheAsync(string bundled, string executable, bool portableLauncher,
        Action<string> log, CancellationToken token) =>
        MaintainEngineCacheAsync(PreparePackageCommand, bundled, executable, portableLauncher, log, token);

    public static Task ClearEngineCacheAsync(string executable, bool portableLauncher, Action<string> log, CancellationToken token) =>
        MaintainEngineCacheAsync(ClearPackageCommand, "", executable, portableLauncher, log, token);

    private static async Task MaintainEngineCacheAsync(string command, string bundled, string executable,
        bool portableLauncher, Action<string> log, CancellationToken token)
    {
        if (Environment.IsPrivilegedProcess)
        {
            if (command == PreparePackageCommand)
                await EnginePackage.PrepareAsync(bundled, log, token).ConfigureAwait(false);
            else await EnginePackage.ClearAsync(log, token).ConfigureAwait(false);
            return;
        }

        using var client = await LaunchAsync(executable, portableLauncher, token).ConfigureAwait(false);
        var reply = await client.SendAsync(command, token).ConfigureAwait(false);
        if (reply.Events is { } messages)
            foreach (string message in messages) log(message);
        if (reply.Error is not null) throw new IOException(reply.Error);
    }

    public static async Task<int> RunAsync(string[] args, string storage, string bundled)
    {
        if (args.Length != 3 || !args[1].StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[1][Prefix.Length..], "N", out _) ||
            !uint.TryParse(args[2], out uint parent) || parent == 0)
            return 2;

        try
        {
            using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != parent)
                return 2;
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true);
            var events = new EventBuffer();
            EngineManager? engine = null;
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } command)
                {
                    string? error = null;
                    try
                    {
                        bool ruCommand = IsRuCommand(command);
                        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(ruCommand ? 45 : 15));
                        if (command == PreparePackageCommand)
                            await EnginePackage.PrepareAsync(bundled, events.Add, budget.Token).ConfigureAwait(false);
                        else if (command == ClearPackageCommand)
                            await EnginePackage.ClearAsync(events.Add, budget.Token).ConfigureAwait(false);
                        else if (command == "verify-package")
                            await EnginePackage.VerifyBundledAsync(bundled, budget.Token).ConfigureAwait(false);
                        else
                        {
                            engine ??= new EngineManager(storage, bundled, events.Add, brokerCapturesConflicts: true);
                            if (command == "stop") await engine.StopAsync().ConfigureAwait(false);
                            else if (command.StartsWith("start ", StringComparison.Ordinal) &&
                                BypassProfiles.Find(command[6..]) is not null)
                                await engine.StartAsync(command[6..], budget.Token).ConfigureAwait(false);
                            else if (command is "dns-apply" or "dns-restore")
                            {
                                using var dnsBudget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                                await engine.DnsCoreAsync(command, dnsBudget.Token).ConfigureAwait(false);
                            }
                            else if (ruCommand) await engine.RuCoreAsync(command, budget.Token).ConfigureAwait(false);
                            else if (command != "status") error = "Неизвестная команда помощника.";
                        }
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or
                        InvalidOperationException or Win32Exception or OperationCanceledException or InvalidDataException or JsonException or FormatException)
                    {
                        error = failure.Message;
                    }
                    var reply = engine is null ? new Reply(null, null, error, Events: events.Drain()) :
                        await engine.BrokerReplyAsync(error, events).ConfigureAwait(false);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(reply)).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);
                }
            }
            finally { if (engine is not null) await engine.DisposeAsync().ConfigureAwait(false); }
            return 0;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static bool IsRuCommand(string command) => command is "ru-apply" or "ru-remove" ||
        command.StartsWith(RuApplyPrefix, StringComparison.Ordinal);

    internal sealed class Client(NamedPipeServerStream pipe, Process process) : IDisposable
    {
        private readonly StreamReader reader = new(pipe, leaveOpen: true);
        private readonly StreamWriter writer = new(pipe, leaveOpen: true);

        internal async Task<Reply> SendAsync(string command, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(IsRuCommand(command) ? 55 : command switch
            {
                "dns-apply" or "dns-restore" => 75,
                "stop" => 55,
                _ => 20
            }));
            await writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
            await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
            string line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) ??
                throw new IOException("Помощник WinDivert отключился.");
            return JsonSerializer.Deserialize<Reply>(line) ?? throw new IOException("Некорректный ответ помощника WinDivert.");
        }

        public void Dispose()
        {
            pipe.Dispose();
            reader.Dispose();
            try { writer.Dispose(); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally { process.Dispose(); }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
