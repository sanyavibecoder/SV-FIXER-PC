using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Ronet.Network;

internal static class ConflictDiagnostics
{
    internal sealed record OwnProcess(int Pid, int ParentPid, DateTimeOffset? Started, int? InterfaceIndex = null);
    internal sealed record ProcessEntry(int Pid, int ParentPid, string Name);
    internal sealed record ProcessDetails(string? Path, DateTimeOffset? Started, string? PathError,
        string? StartError, bool Gone = false);
    internal sealed record ProcessCandidate(ProcessEntry Process, ProcessDetails Details, ProcessEntry? Parent,
        ProcessDetails? ParentDetails, string? ParentError, string? Version, string? VersionError, bool Own,
        int? InterfaceIndex = null, string? EnginePackageVersion = null);
    internal sealed record ServiceCandidate(string Name, string DisplayName, uint State, int Pid, uint? StartMode,
        string? Path, string? ConfigurationError, bool Driver, bool Own, bool RegistryConfiguration = false);
    internal sealed record ServiceConfiguration(string? Path, uint? StartMode, int? Error = null, bool FromRegistry = false);

    internal sealed record Snapshot(DateTimeOffset At, int ScannerPid, bool Elevated,
        IReadOnlyList<ProcessCandidate> Processes, IReadOnlyList<ServiceCandidate> Services, IReadOnlyList<string> Errors)
    {
        internal string? BlockingMessage()
        {
            var processes = Processes.Where(candidate => !candidate.Own && !candidate.Details.Gone).ToArray();
            var services = Services.Where(candidate => !candidate.Driver && !candidate.Own && IsActive(candidate.State)).ToArray();
            foreach (var process in processes)
            {
                var matchingServices = services.Where(service => service.Pid > 0 && service.Pid == process.Process.Pid).ToArray();
                if (matchingServices is [var associated]) return ServiceMessage(associated, process);
            }
            if (processes.Length > 0)
            {
                var first = processes[0];
                string count = processes.Length > 1 ? $" и ещё {processes.Length - 1}" : "";
                return WithPath($"Конфликт: {first.Process.Name}, PID {first.Process.Pid}{count}. Остановите другой обход и повторите.",
                    first.Details.Path);
            }
            return services.Length > 0 ? ServiceMessage(services[0], null) : null;

            static string ServiceMessage(ServiceCandidate service, ProcessCandidate? process)
            {
                string identity = string.IsNullOrWhiteSpace(service.DisplayName) ||
                    string.Equals(service.DisplayName, service.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"«{service.Name}»" : $"«{service.DisplayName}» ({service.Name})";
                string pid = service.Pid > 0 ? $", PID {service.Pid}" : "";
                string executable = process is not null ? $", {process.Process.Name}" : "";
                return WithPath($"Конфликт: служба {identity}{executable}{pid}. Остановите её в «Службах» (services.msc) и повторите запуск.",
                    process?.Details.Path ?? service.Path,
                    configuredPath: process?.Details.Path is null);
            }

            static string WithPath(string message, string? path, bool configuredPath = false) =>
                string.IsNullOrWhiteSpace(path) ? message :
                    message + $"\n{(configuredPath ? "Файл из настроек службы" : "Файл")}: {path}";
        }

        internal string[] ReportLines(string context)
        {
            var lines = new List<string>
            {
                $"Проверка конфликтов ({context}) в {At:dd.MM.yyyy HH:mm:ss zzz}, PID проверки {ScannerPid}, " +
                $"права администратора {(Elevated ? "есть" : "нет")}.",
                $"Процессы: {Processes.Count}. Службы: {Services.Count(service => !service.Driver)}. " +
                $"Драйверы WinDivert: {Services.Count(service => service.Driver)}."
            };
            foreach (var candidate in Processes)
            {
                var process = candidate.Process;
                var details = candidate.Details;
                string status = candidate.Own ? "движок этого экземпляра" :
                    details.Gone ? "завершился во время проверки" : "кандидат на конфликт";
                lines.Add($"{process.Name}, PID {process.Pid}, {status}.");
                if (candidate.InterfaceIndex is { } index) lines.Add($"  PID {process.Pid}, интерфейс #{index}.");
                Append($"  PID {process.Pid}, файл", details.Path ?? details.PathError);
                Append($"  PID {process.Pid}, запуск", details.Started?.ToString("dd.MM.yyyy HH:mm:ss zzz") ?? details.StartError);
                Append($"  PID {process.Pid}, версия движка (пакет SV FIXER PC)", candidate.EnginePackageVersion);
                Append($"  PID {process.Pid}, версия файла Windows", candidate.Version ?? candidate.VersionError);
                if (candidate.Parent is { } parent)
                {
                    lines.Add($"  PID {process.Pid}, родитель: {parent.Name}, PID {parent.Pid}.");
                    Append($"  Родитель PID {parent.Pid}, файл", candidate.ParentDetails?.Path ?? candidate.ParentDetails?.PathError);
                }
                else Append($"  PID {process.Pid}, родитель PID {process.ParentPid}", candidate.ParentError);
            }
            foreach (var service in Services)
            {
                string type = service.Driver ? "Драйвер WinDivert" : "Служба";
                string status = service.Driver ? "сведения о регистрации" : service.Own ? "PID этого экземпляра" :
                    IsActive(service.State) ? "кандидат на конфликт" : "сведения о регистрации";
                Append(type, $"{service.Name}, {StateName(service.State)}, PID {(service.Pid > 0 ? service.Pid.ToString() : "не назначен")}, {status}.");
                if (service.DisplayName != service.Name) Append($"  {service.Name}, отображаемое имя", service.DisplayName);
                string source = service.RegistryConfiguration ? " (из реестра)" : "";
                Append($"  {service.Name}, режим запуска{source}", service.StartMode is { } start ? StartModeName(start) : null);
                Append($"  {service.Name}, исполняемый файл{source}", service.Path);
                Append($"  {service.Name}, конфигурация SCM", service.ConfigurationError);
            }
            foreach (string error in Errors) Append("Ограничение проверки", error);
            return [.. lines];

            void Append(string label, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                // Send whole fields so the journal can redact them before applying its display limit.
                lines.Add(label + ": " + string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim());
            }
        }
    }

    internal static Snapshot Read(OwnProcess? own)
    {
        var errors = new List<string>();
        DateTimeOffset at = DateTimeOffset.Now;
        var entries = ReadProcesses(errors);
        var processes = entries.Values.Where(entry => IsCandidateExecutable(entry.Name))
            .OrderBy(entry => entry.Pid).Select(entry => DescribeProcess(entry, entries, at, own)).ToArray();
        var services = ReadServices(processes, errors);
        return new(at, Environment.ProcessId, Environment.IsPrivilegedProcess, processes, services, errors);
    }

    private static ProcessCandidate DescribeProcess(ProcessEntry entry, Dictionary<int, ProcessEntry> entries,
        DateTimeOffset at, OwnProcess? own)
    {
        var details = InspectProcess(entry.Pid, at);
        ProcessEntry? parent = null;
        ProcessDetails? parentDetails = null;
        string? parentError = null;
        if (details.Gone)
            parentError = "сведения о родителе относятся к снимку до завершения процесса";
        else if (entry.ParentPid <= 0)
            parentError = "Windows не указала родителя";
        else if (entry.ParentPid == entry.Pid || !entries.TryGetValue(entry.ParentPid, out parent))
            parentError = "родителя уже нет в снимке процессов";
        else
        {
            parentDetails = InspectProcess(parent.Pid, at);
            if (parentDetails.Gone || (details.Started is { } started && parentDetails.Started > started))
            {
                parent = null;
                parentDetails = null;
                parentError = "родитель завершился или его PID был назначен более новому процессу";
            }
        }
        var (version, versionError) = ReadFileVersion(details.Path);
        bool isOwn = IsOwn(entry, details, own);
        return new(entry, details, parent, parentDetails, parentError, version, versionError, isOwn,
            isOwn ? own?.InterfaceIndex : null, MatchedEngineVersion(entry, details, own));
    }

    internal static bool IsOwn(ProcessEntry entry, ProcessDetails details, OwnProcess? own) =>
        own is not null && !details.Gone && entry.Pid == own.Pid && entry.ParentPid == own.ParentPid &&
        (details.Started is null || own.Started is null || details.Started == own.Started);

    internal static string? MatchedEngineVersion(ProcessEntry entry, ProcessDetails details, OwnProcess? own) =>
        IsOwn(entry, details, own) && details.Started is { } started && started == own?.Started &&
        entry.Name.Equals("winws.exe", StringComparison.OrdinalIgnoreCase)
            ? EngineManager.PackageVersion : null;

    private static Dictionary<int, ProcessEntry> ReadProcesses(List<string> errors)
    {
        var results = new Dictionary<int, ProcessEntry>();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
        {
            errors.Add("Снимок процессов: " + WindowsError(Marshal.GetLastWin32Error()));
            return results;
        }
        var entry = new NativeProcessEntry { Size = (uint)Marshal.SizeOf<NativeProcessEntry>() };
        bool available = Process32FirstW(snapshot, ref entry);
        while (available)
        {
            int pid = (int)entry.Id;
            results[pid] = new(pid, (int)entry.Parent, entry.Executable);
            available = Process32NextW(snapshot, ref entry);
        }
        int error = Marshal.GetLastWin32Error();
        if (error != 18) errors.Add("Перечисление процессов: " + WindowsError(error));
        return results;
    }

    private static ProcessDetails InspectProcess(int pid, DateTimeOffset snapshotAt)
    {
        using var process = OpenProcess(0x1000, false, (uint)pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            return new(null, null, WindowsError(error), WindowsError(error), Gone: error is 87 or 1168);
        }
        DateTimeOffset? started = null;
        string? startError = null;
        if (GetProcessTimes(process, out long created, out long exited, out _, out _))
        {
            started = DateTimeOffset.FromFileTime(created);
            if (started > snapshotAt) return new(null, null, "PID назначен новому процессу", "PID назначен новому процессу", Gone: true);
            if (exited != 0) return new(null, started, "процесс завершился во время проверки", null, Gone: true);
        }
        else startError = WindowsError(Marshal.GetLastWin32Error());
        var path = new StringBuilder(32768);
        uint size = (uint)path.Capacity;
        return QueryFullProcessImageNameW(process, 0, path, ref size)
            ? new(path.ToString(), started, null, startError)
            : new(null, started, WindowsError(Marshal.GetLastWin32Error()), startError);
    }

    internal static (string? Version, string? Error) ReadFileVersion(string? path)
    {
        if (path is null) return (null, "путь к файлу недоступен");
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "версия сетевого файла не читалась");
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.FileVersion)
                ? (null, "в файле нет метаданных версии Windows") : (info.FileVersion, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            return (null, ExplainFileVersionError(error, () =>
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }));
        }
    }

    internal static string ExplainFileVersionError(Exception error, Action checkReadAccess)
    {
        // FileVersionInfo can report "file not found" when the caller has no read access to a protected package.
        if (error is FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 2 or 3 })
        {
            try
            {
                checkReadAccess();
                return "файл доступен для чтения, ресурс версии Windows не найден";
            }
            catch (Exception accessError) when (accessError is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = accessError;
            }
        }
        return error switch
        {
            UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } =>
                "у процесса проверки нет прав на чтение файла",
            FileNotFoundException or DirectoryNotFoundException => "файл по указанному пути не найден при проверке",
            Win32Exception failure => WindowsError(failure.NativeErrorCode),
            IOException => $"ошибка чтения файла, HRESULT 0x{error.HResult:X8}",
            _ => "путь к файлу некорректен"
        };
    }

    private static ServiceCandidate[] ReadServices(ProcessCandidate[] processes, List<string> errors)
    {
        // The SCM handle only grants enumeration. The per-service handles only grant configuration reads.
        using var manager = OpenSCManagerW(null, null, 0x0005); // CONNECT | ENUMERATE_SERVICE
        if (manager.IsInvalid)
        {
            errors.Add("Диспетчер служб: " + WindowsError(Marshal.GetLastWin32Error()));
            return [];
        }
        var byPid = processes.Where(candidate => !candidate.Details.Gone).ToDictionary(candidate => candidate.Process.Pid);
        var wrapperPids = processes.Where(candidate => !candidate.Own && candidate.Parent is not null)
            .Select(candidate => candidate.Process.ParentPid).ToHashSet();
        var results = new List<ServiceCandidate>();
        var unavailable = new Dictionary<int, int>();
        const int bufferSize = 256 * 1024;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            uint resume = 0;
            int entrySize = Marshal.SizeOf<NativeServiceEntry>();
            while (true)
            {
                bool done = EnumServicesStatusExW(manager, 0, 0x003B, 3, buffer, bufferSize,
                    out _, out int count, ref resume, null); // DRIVER | WIN32, all states
                int error = done ? 0 : Marshal.GetLastWin32Error();
                if (!done && (error != 234 || count == 0))
                {
                    errors.Add("Перечисление служб и драйверов: " + WindowsError(error));
                    break;
                }
                for (int i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<NativeServiceEntry>(IntPtr.Add(buffer, i * entrySize));
                    string name = Marshal.PtrToStringUni(entry.Name) ?? "";
                    string display = Marshal.PtrToStringUni(entry.DisplayName) ?? name;
                    bool driver = (entry.Type & 0x0B) != 0;
                    byPid.TryGetValue((int)entry.Pid, out var process);
                    var config = ResolveServiceConfiguration(ReadServiceConfiguration(manager, name), () => ReadRegistryConfiguration(name));
                    if (!IsCandidateService(name, config.Path, driver, process is not null || wrapperPids.Contains((int)entry.Pid)))
                    {
                        if (config.Error is { } code && !config.FromRegistry)
                            unavailable[code] = unavailable.GetValueOrDefault(code) + 1;
                        continue;
                    }
                    results.Add(new(name, display, entry.State, (int)entry.Pid, config.StartMode, config.Path,
                        config.Error is { } failure ? WindowsError(failure) : config.Path is null ? "путь к файлу не определён" : null,
                        driver, process?.Own == true, config.FromRegistry));
                }
                if (done) break;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        foreach (var (code, count) in unavailable.OrderBy(item => item.Key))
            errors.Add($"Конфигурация {count} неклассифицированных служб или драйверов недоступна: {WindowsError(code)}");
        return results.OrderBy(service => service.Driver).ThenBy(service => service.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ServiceConfiguration ReadServiceConfiguration(ServiceHandle manager, string name)
    {
        using var service = OpenServiceW(manager, name, 1); // SERVICE_QUERY_CONFIG
        if (service.IsInvalid) return new(null, null, Marshal.GetLastWin32Error());
        // QueryServiceConfigW documents an 8 KiB limit. A full-size buffer avoids a probe/read race.
        const int bufferSize = 8192;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (!QueryServiceConfigW(service, buffer, bufferSize, out _))
                return new(null, null, Marshal.GetLastWin32Error());
            var config = Marshal.PtrToStructure<NativeServiceConfig>(buffer);
            return new(ServiceExecutable(Marshal.PtrToStringUni(config.BinaryPath)), config.StartType);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static ServiceConfiguration ResolveServiceConfiguration(ServiceConfiguration scm,
        Func<(string? ImagePath, int? StartMode)> readRegistry)
    {
        if (scm.Error is null) return scm;
        var (imagePath, startMode) = readRegistry();
        string? path = ServiceExecutable(imagePath);
        uint? start = startMode is >= 0 and <= 4 ? (uint)startMode.Value : null;
        return path is null && start is null ? scm : new(path, start, scm.Error, FromRegistry: true);
    }

    private static (string? ImagePath, int? StartMode) ReadRegistryConfiguration(string name)
    {
        if (name.Length == 0 || name.Contains('\\') || name.Contains('/')) return (null, null);
        try
        {
            using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return (service?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                service?.GetValue("Start") as int?);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return (null, null);
        }
    }

    internal static string? ServiceExecutable(string? imagePath)
    {
        string path = imagePath?.Trim() ?? "";
        if (path.Length == 0) return null;
        if (path[0] == '"')
        {
            int closing = path.IndexOf('"', 1);
            return closing > 1 ? SafePath(path[1..closing]) : null;
        }
        // SCM may store an unquoted executable path with spaces. Stop at the first executable extension
        // or at an argument marker so command-line parameters never reach the journal.
        for (int index = 0; index < path.Length; index++)
        {
            if (char.IsWhiteSpace(path[index]) && index + 1 < path.Length && path[index + 1] is '-' or '/' or '"') return null;
            if (path[index] != '.' || index + 4 > path.Length ||
                (index + 4 < path.Length && !char.IsWhiteSpace(path[index + 4]))) continue;
            ReadOnlySpan<char> extension = path.AsSpan(index, 4);
            if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || extension.Equals(".sys", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".com", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                return SafePath(path[..(index + 4)]);
        }
        return null;

        // Ambiguous strings and credential-bearing URLs are not safe to report as executable paths.
        static string? SafePath(string candidate) =>
            candidate.Contains('=') || candidate.Contains("://", StringComparison.Ordinal) ||
            (candidate.Contains(' ') && !candidate.Contains('\\') && !candidate.Contains('/')) ? null : candidate;
    }

    internal static bool IsCandidateExecutable(string? path)
    {
        string? name = Path.GetFileName(path);
        return name?.Equals("winws.exe", StringComparison.OrdinalIgnoreCase) == true ||
            name?.Equals("winws2.exe", StringComparison.OrdinalIgnoreCase) == true ||
            name?.Equals("goodbyedpi.exe", StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static bool IsCandidateService(string name, string? path, bool driver, bool knownPid)
    {
        if (driver)
            return name.StartsWith("WinDivert", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path)?.StartsWith("WinDivert", StringComparison.OrdinalIgnoreCase) == true;
        return knownPid || IsCandidateExecutable(path) || IsCandidateExecutable(name) || IsCandidateExecutable(name + ".exe");
    }

    private static bool IsActive(uint state) => state is >= 2 and <= 7;

    private static string StateName(uint state) => state switch
    {
        1 => "остановлена",
        2 => "запускается",
        3 => "останавливается",
        4 => "работает",
        5 => "возобновляется",
        6 => "переходит на паузу",
        7 => "на паузе",
        _ => $"код состояния SCM {state}"
    };

    private static string StartModeName(uint mode) => mode switch
    {
        0 => "загрузчик",
        1 => "системный",
        2 => "автоматический",
        3 => "по запросу",
        4 => "отключён",
        _ => $"код запуска SCM {mode}"
    };

    internal static string WindowsError(int code) => $"код Windows {code}, {new Win32Exception(code).Message}";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeProcessEntry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeServiceEntry
    {
        public IntPtr Name, DisplayName;
        public uint Type, State, Accepted, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint, Pid, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeServiceConfig
    {
        public uint Type, StartType, ErrorControl;
        public IntPtr BinaryPath, LoadOrderGroup;
        public uint Tag;
        public IntPtr Dependencies, Account, DisplayName;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref NativeProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref NativeProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(ServiceHandle manager, int infoLevel, uint type, uint state, IntPtr buffer,
        int size, out int needed, out int returned, ref uint resume, string? group);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(ServiceHandle service, IntPtr buffer, int size, out int needed);
}
