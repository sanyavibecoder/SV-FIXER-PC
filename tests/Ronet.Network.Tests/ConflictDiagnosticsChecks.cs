using System.Text.Json;
using Ronet.Network;
using static Ronet.Network.ConflictDiagnostics;

internal static class ConflictDiagnosticsChecks
{
    internal static void Run()
    {
        DateTimeOffset now = new(2026, 11, 14, 1, 2, 3, TimeSpan.Zero);
        var own = new OwnProcess(123, 456, now, InterfaceIndex: 20);
        var entry = new ProcessEntry(123, 456, "winws.exe");
        var denied = WindowsError(5);
        var details = new ProcessDetails(null, now, denied, null);
        Check(IsOwn(entry, details, own), "Known PID, parent and start time must identify this instance.");
        Check(!IsOwn(entry, details with { Started = now.AddSeconds(1) }, own) &&
            !IsOwn(entry with { ParentPid = 100 }, details, own) &&
            !IsOwn(entry, details with { Gone = true }, own), "Reused or ended PIDs must not be classified as our engine.");
        string? ownedVersion = MatchedEngineVersion(entry, details, own);
        Check(ownedVersion == EngineManager.PackageVersion &&
            MatchedEngineVersion(entry, details with { Started = null }, own) is null &&
            MatchedEngineVersion(entry, details, own with { Started = null }) is null &&
            MatchedEngineVersion(entry, details with { Started = now.AddSeconds(1) }, own) is null &&
            MatchedEngineVersion(entry, details with { Gone = true }, own) is null &&
            MatchedEngineVersion(entry with { Name = "winws2.exe" }, details, own) is null &&
            MatchedEngineVersion(entry with { ParentPid = 100 }, details, own) is null,
            "The pinned package version needs a verified live winws identity, even when its file is unreadable.");
        CheckFileVersion();

        const string binary = @"C:\Program Files\Other DPI\winws2.exe";
        Check(ServiceExecutable("\"" + binary + "\" --token=private") == binary &&
            ServiceExecutable(binary + " --token=private") == binary &&
            ServiceExecutable("wrapper --exec winws2.exe") is null &&
            ServiceExecutable("wrapper token=private winws2.exe") is null,
            "Journalable SCM paths must exclude service arguments.");
        Check(IsCandidateService("SomeService", binary, driver: false, knownPid: false) &&
            IsCandidateService("wrapper", @"C:\Tools\wrapper.exe", driver: false, knownPid: true) &&
            !IsCandidateService("wrapper", @"C:\Tools\winws.exe.backup", driver: false, knownPid: false) &&
            IsCandidateService("WinDivert2.2", null, driver: true, knownPid: false),
            "Services and drivers must be recognized by exact executable name, known PID or WinDivert identity.");

        CheckServiceConfiguration(binary);

        var ownCandidate = new ProcessCandidate(entry, details, new(456, 1, "SV-FIXER-PC-app.exe"),
            new(@"C:\Portable\SV-FIXER-PC-app.exe", now.AddMinutes(-1), null, null), null, null, "путь недоступен",
            Own: true, InterfaceIndex: 20, EnginePackageVersion: ownedVersion);
        var ended = ownCandidate with
        {
            Process = new(124, 17, "winws2.exe"), Details = details with { Gone = true }, Own = false,
            InterfaceIndex = null, EnginePackageVersion = null
        };
        var external = ownCandidate with
        {
            Process = new(125, 789, "goodbyedpi.exe"), Version = "2.3.4", VersionError = null,
            Parent = null, ParentDetails = null, ParentError = "родителя уже нет в снимке процессов",
            Own = false, InterfaceIndex = null, EnginePackageVersion = null
        };
        var stopped = new ServiceCandidate("OtherBypass", "Other bypass", 1, 0, 3, binary, null, Driver: false, Own: false);
        var driver = new ServiceCandidate("WinDivert2.2", "WinDivert2.2", 4, 0, 3, @"\SystemRoot\WinDivert64.sys", null,
            Driver: true, Own: false);
        var snapshot = new Snapshot(now, 400, true, [ownCandidate, ended], [stopped, driver], []);
        Check(snapshot.BlockingMessage() is null, "Our process, an exited process, a stopped service and a driver do not block.");
        Check((snapshot with { Processes = [ownCandidate, ended, external] }).BlockingMessage()?.Contains("PID 125") == true,
            "Access denied for process details must not hide an active competing process.");
        string? serviceOnly = (snapshot with { Services = [stopped with { State = 4, Pid = 127 }, driver] }).BlockingMessage();
        Check(serviceOnly is not null && serviceOnly.Contains("«Other bypass» (OtherBypass), PID 127") && serviceOnly.Contains("services.msc"),
            "A live competing service must give its Windows display name, service key and an actionable message.");
        CheckZapretService(snapshot, external, driver);

        string[] lines = (snapshot with { Processes = [ownCandidate, ended, external], Errors = [denied] })
            .ReportLines("перед запуском");
        string report = string.Join('\n', lines);
        Check(report.Contains("PID 125") && report.Contains("код Windows 5") && report.Contains("родителя уже нет") &&
            report.Contains(@"C:\Portable\SV-FIXER-PC-app.exe") && report.Contains("WinDivert2.2") && report.Contains("остановлена") &&
            report.Contains("движок этого экземпляра") && report.Contains("интерфейс #20") &&
            report.Contains("по запросу") && report.Contains(binary),
            "Details must distinguish the local engine, ended processes, permissions and service/driver state.");
        Check(lines.Count(line => line.Contains("версия движка")) == 1 &&
            report.Contains($"PID 123, версия движка (пакет SV FIXER PC): {ownedVersion}") &&
            report.Contains("PID 123, версия файла Windows: путь недоступен") &&
            report.Contains("PID 125, версия файла Windows: 2.3.4"),
            "The package version and independent Windows file metadata must have distinct attribution.");
        var reply = new EngineBroker.Reply(null, null, "Конфликт", OwnProcess: own, ConflictLines: lines);
        var copy = JsonSerializer.Deserialize<EngineBroker.Reply>(JsonSerializer.Serialize(reply));
        Check(copy is not null && copy.OwnProcess == own && copy.ConflictLines?.SequenceEqual(lines) == true,
            "Broker replies must retain identity and conflict lines separately from the regular event batch.");
    }

    private static void CheckFileVersion()
    {
        var misleading = new FileNotFoundException();
        Check(ExplainFileVersionError(misleading, () => throw new UnauthorizedAccessException()).Contains("нет прав на чтение") &&
            ExplainFileVersionError(misleading, () => { }).Contains("ресурс версии Windows не найден") &&
            ExplainFileVersionError(misleading, () => throw new DirectoryNotFoundException()).Contains("файл по указанному пути не найден"),
            "An ambiguous Windows version lookup must distinguish access denied, missing metadata and path missing.");

        string file = Path.GetTempFileName();
        try
        {
            var noMetadata = ReadFileVersion(file);
            var missing = ReadFileVersion(file + ".missing");
            var versioned = ReadFileVersion(typeof(object).Assembly.Location);
            Check(noMetadata.Version is null && noMetadata.Error?.Contains("версии Windows") == true &&
                missing.Version is null && missing.Error?.Contains("файл по указанному пути не найден") == true &&
                !string.IsNullOrWhiteSpace(versioned.Version) && versioned.Error is null,
                "The version reader must preserve available metadata and describe known missing resources and paths.");
        }
        finally { File.Delete(file); }
    }

    private static void CheckServiceConfiguration(string binary)
    {
        var good = new ServiceConfiguration(binary, 3);
        Check(ResolveServiceConfiguration(good, () => throw new InvalidOperationException("Read unnecessary registry values")) == good,
            "A successful SCM query must keep the SCM result.");
        var failure = new ServiceConfiguration(null, null, 1734);
        var fromRegistry = ResolveServiceConfiguration(failure, () => ($"\"{binary}\" --token=private", 2));
        Check(fromRegistry is { FromRegistry: true, StartMode: 2, Error: 1734 } && fromRegistry.Path == binary,
            "A failed SCM query must retain its error and recover only the executable and start type from the registry.");
        var unrelated = ResolveServiceConfiguration(failure, () => (@"C:\Tools\other.exe --file=winws.exe", 3));
        Check(!IsCandidateService("OtherService", unrelated.Path, driver: false, knownPid: false),
            "An executable mentioned only in service arguments must not cause a conflict.");
        Check(ResolveServiceConfiguration(failure, () => (null, 300)) == failure,
            "An unknown registry start type must not be rendered as valid configuration.");
    }

    private static void CheckZapretService(Snapshot snapshot, ProcessCandidate template, ServiceCandidate driver)
    {
        const int pid = 3492;
        const string path = @"C:\Users\example\Desktop\zapret-discord-youtube-1.10.3\bin\winws.exe";
        var process = template with { Process = new(pid, 700, "winws.exe") };
        var service = new ServiceCandidate("zapret", "zapret", 4, pid, 2, path, WindowsError(1734),
            Driver: false, Own: false, RegistryConfiguration: true);
        var reported = snapshot with { Processes = [process], Services = [service, driver] };
        string? message = reported.BlockingMessage();
        Check(message is not null && message.Contains("служба «zapret», winws.exe, PID 3492") &&
            message.Contains("services.msc") && message.Contains("Файл из настроек службы: " + path) &&
            message.IndexOf("services.msc", StringComparison.Ordinal) < message.IndexOf(path, StringComparison.Ordinal),
            "The active service must be named before the file path and give a Windows Services instruction.");
        var report = string.Join('\n', reported.ReportLines("отчёт"));
        Check(report.Contains("исполняемый файл (из реестра)") && report.Contains("режим запуска (из реестра)") &&
            report.Contains("конфигурация SCM: код Windows 1734"),
            "The report must distinguish configured registry values from the SCM error.");
        Check((reported with { Services = [service with { State = 1 }, driver] }).BlockingMessage()?.Contains("services.msc") == false &&
            (reported with { Services = [service with { Pid = 99 }, driver] }).BlockingMessage()?.Contains("services.msc") == false &&
            (reported with { Services = [service, service with { Name = "another-service" }, driver] })
                .BlockingMessage()?.Contains("services.msc") == false,
            "A stopped service, unrelated PID or ambiguous shared PID must not supply process ownership.");
        Check((reported with { Processes = [process with { Own = true }], Services = [service with { Own = true }, driver] })
            .BlockingMessage() is null, "The application's own engine must not become a conflicting service match.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
