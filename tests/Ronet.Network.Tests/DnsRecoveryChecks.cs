using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Ronet.Network;

internal static class DnsRecoveryChecks
{
    internal static async Task RunAsync()
    {
        CheckSchedulerErrors();
        Guid id = new("06d5efdf-1dd8-46ff-b861-c99ded19077c");
        Guid generation = new("bd9c6378-c5c7-4334-a167-f5d14518defa");
        const string noNameInCommand = "never-interpolate-adapter-display-name";
        var saved = new DnsFix.Saved(id.ToString("B"), noNameInCommand, [], ["2606:4700:4700::1111", "2001:4860:4860::8888"], true, true);
        var definition = DnsRecoveryTask.BuildDefinition(saved, generation, 123, 456, Environment.SystemDirectory);
        var ns = definition.Name.Namespace;
        var action = definition.Element(ns + "Actions")!.Element(ns + "Exec")!;
        string arguments = action.Element(ns + "Arguments")!.Value;
        string installedScript = Decode(arguments.Split(' ')[^1]);
        Check(definition.Descendants(ns + "UserId").Single().Value == "S-1-5-18" &&
            definition.Descendants(ns + "BootTrigger").Any() && definition.Descendants(ns + "LogonTrigger").Any() &&
            definition.Descendants(ns + "RestartOnFailure").Any() &&
            definition.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value == "false" &&
            definition.Descendants(ns + "StopIfGoingOnBatteries").Single().Value == "false" &&
            definition.Descendants(ns + "RunOnlyIfNetworkAvailable").Single().Value == "false", "Recovery must run without a session, network or AC power.");
        Check(action.Element(ns + "Command")!.Value == Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") &&
            action.Element(ns + "WorkingDirectory")!.Value == Environment.SystemDirectory && arguments.Contains("-NoProfile", StringComparison.Ordinal) &&
            installedScript.Contains(@"Global\" + DnsRecoveryTask.TaskName(id.ToString("D")), StringComparison.Ordinal) &&
            installedScript.Contains(generation.ToString("N"), StringComparison.Ordinal) &&
            !installedScript.Contains(noNameInCommand, StringComparison.Ordinal), "The task must use a built-in interpreter and embed only validated recovery data.");
        Check(Reject(saved with { Id = id.ToString() + "';exit 7" }) &&
            Reject(saved with { V6 = ["::1';exit 7"] }) && Reject(saved with { V6 = ["8.8.8.8"] }) &&
            Reject(saved with { ChangeV4 = false, ChangeV6 = false }), "Malformed input must never survive task construction.");
        Check(DnsFix.IsLocalOnly(["127.0.0.1"], v6: false) && DnsFix.IsLocalOnly(["0:0:0:0:0:0:0:1"], v6: true) &&
            !DnsFix.IsLocalOnly(["127.0.0.1", "1.1.1.1"], v6: false) &&
            DnsFix.ShouldRestoreFamily(["127.0.0.1"], [], v6: false, changed: true) &&
            !DnsFix.ShouldRestoreFamily(["1.1.1.1"], ["9.9.9.9"], v6: false, changed: true) &&
            !DnsFix.ShouldRestoreFamily(["::1"], ["2606:4700:4700::1111"], v6: true, changed: false),
            "Restore must preserve replacement settings and untouched address families.");

        bool Reject(DnsFix.Saved candidate)
        {
            try { _ = DnsRecoveryTask.BuildDefinition(candidate, generation, 123, 456, Environment.SystemDirectory); }
            catch (InvalidDataException) { return true; }
            return false;
        }

        // Parse the complete production command. Evaluate only its function definitions plus mocks.
        // The entry point that opens Task Scheduler and the real DNS changes are never run.
        string parserCheck = """
            $tokens=$null
            $errors=$null
            $null=[System.Management.Automation.Language.Parser]::ParseInput([Console]::In.ReadToEnd(), [ref]$tokens, [ref]$errors)
            if ($errors.Count) { throw ($errors | Out-String) }
            """;
        await RunPowerShellAsync(parserCheck, installedScript);
        await RunPowerShellAsync(DnsRecoveryTask.RecoveryFunctions + "\n" + Fixture);
    }

    private static void CheckSchedulerErrors()
    {
        const int missingFile = unchecked((int)0x80070002);
        const int missingTask = unchecked((int)0x8004130F);
        const int accessDenied = unchecked((int)0x80070005);
        const int missingDirectory = unchecked((int)0x80070003);
        const string step = "Регистрация восстановления DNS";
        const string name = "test-task";
        const string owned = "SV FIXER PC DNS recovery bd9c6378c5c74334a167f5d14518defa";
        Exception mappedMissing = Marshal.GetExceptionForHR(missingFile)!;
        Check(mappedMissing is FileNotFoundException, "COM's file-not-found code must be exercised as the mapped CLR exception.");
        foreach (var error in new[] { mappedMissing, new COMException("Missing task", missingTask) })
        {
            var noTask = new DnsRecoveryFolderFixture(lookupError: error);
            Check(DnsRecoveryTask.TryGetDescription(noTask, name) is null, "A missing task must allow first-time registration.");
            DnsRecoveryTask.RemoveTask(noTask, name, CancellationToken.None);
            Check(noTask.DeleteCalls == 0, "An absent task must already count as removed.");

            var disappears = new DnsRecoveryFolderFixture(owned, deleteError: error);
            DnsRecoveryTask.RemoveTask(disappears, name, CancellationToken.None);
            Check(disappears.DeleteCalls == 1, "A task removed between the lookup and deletion must count as removed.");
        }
        foreach (int code in new[] { accessDenied, missingDirectory })
        {
            Exception error = Marshal.GetExceptionForHR(code)!;
            Check(ReferenceEquals(Capture(() => DnsRecoveryTask.TryGetDescription(new DnsRecoveryFolderFixture(lookupError: error), name)), error),
                "GetTask errors other than missing task must reach the caller.");
            Check(ReferenceEquals(Capture(() => DnsRecoveryTask.RemoveTask(new DnsRecoveryFolderFixture(owned, deleteError: error),
                name, CancellationToken.None)), error), "DeleteTask errors other than missing task must reach the caller.");
        }

        var unreadable = new DnsRecoveryFolderFixture(owned, definitionError: mappedMissing);
        Check(ReferenceEquals(Capture(() => DnsRecoveryTask.TryGetDescription(unreadable, name)), mappedMissing),
            "A missing file while reading an existing task definition must fail closed.");
        var foreign = new DnsRecoveryFolderFixture("Another application's task");
        Check(Capture(() => DnsRecoveryTask.RemoveTask(foreign, name, CancellationToken.None)) is InvalidOperationException &&
            foreign.DeleteCalls == 0, "Only SV FIXER PC recovery tasks can be removed.");

        // Real scheduler lookup only. The random name avoids acquiring or changing a real task.
        string absent = DnsRecoveryTask.TaskName(Guid.NewGuid().ToString("D"));
        DnsRecoveryTask.WithScheduler(step, folder =>
        {
            Check(DnsRecoveryTask.TryGetDescription(folder, absent) is null, "Windows must report an absent task as absent.");
            DnsRecoveryTask.RemoveTask(folder, absent, CancellationToken.None);
        });
        var wrapped = Capture(() => DnsRecoveryTask.WithScheduler(step, _ => throw mappedMissing));
        Check(wrapped is InvalidOperationException && ReferenceEquals(wrapped.InnerException, mappedMissing) &&
            wrapped.Message.Contains(step, StringComparison.Ordinal) && wrapped.Message.Contains("0x80070002", StringComparison.Ordinal),
            "An unexpected mapped COM failure must include the scheduler stage and original code.");
        var unrelated = new InvalidDataException("Invalid task data");
        Check(ReferenceEquals(Capture(() => DnsRecoveryTask.WithScheduler(step, _ => throw unrelated)), unrelated),
            "Local validation errors must retain their own context.");

        static Exception Capture(Action action)
        {
            try { action(); }
            catch (Exception error) { return error; }
            throw new InvalidOperationException("Expected an error from the scheduler fixture.");
        }
    }

    private static async Task RunPowerShellAsync(string script, string? input = null)
    {
        var process = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Encode("$ErrorActionPreference='Stop'\n" + script) })
            process.ArgumentList.Add(argument);
        process.RedirectStandardInput = input is not null;
        using var child = Process.Start(process) ?? throw new InvalidOperationException("Could not start recovery fixture.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (input is not null)
            {
                await child.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                child.StandardInput.Close();
            }
            await child.WaitForExitAsync(timeout.Token);
            Check(child.ExitCode == 0, $"PowerShell recovery fixture failed. {await stdout} {await stderr}");
        }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill();
            throw;
        }
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.Unicode.GetBytes(value));
    private static string Decode(string value) => Encoding.Unicode.GetString(Convert.FromBase64String(value));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private const string Fixture = """
        $PSModuleAutoLoadingPreference='None'
        $method=New-DnsInterop
        $type=$method.GetParameters()[1].ParameterType.GetElementType()
        $value=[Activator]::CreateInstance($type)
        $offset=[System.Runtime.InteropServices.Marshal]::OffsetOf($type,'NameServer').ToInt32()
        $expected=if ([IntPtr]::Size -eq 8) {24} else {20}
        if ($offset -ne $expected) { throw 'Invalid native DNS settings layout.' }
        $process=[System.Diagnostics.Process]::GetCurrentProcess()
        try {
            $started=$process.StartTime.ToUniversalTime().ToFileTimeUtc()
            if (!(Test-LiveOwner $PID $started) -or (Test-LiveOwner $PID ($started-1)) -or (Test-LiveOwner 2147483647 $started)) {
                throw 'Live-owner check must match PID and start time.'
            }
        } finally { $process.Dispose() }
        $script:operations=[System.Collections.Generic.List[string]]::new()
        $script:current=@{ipv4='127.0.0.1';ipv6='::1'}
        $script:generation='current'
        $script:ownerLive=$true
        $script:adapterReady=$true
        $folder=[pscustomobject]@{}
        function Get-RecoveryDefinition { return $script:generation }
        function Test-LiveOwner { return $script:ownerLive }
        function Get-StaticDns($adapter, $ipv6) { if ($ipv6) { return $script:current.ipv6 }; return $script:current.ipv4 }
        function Get-DnsInterfaceIndex($adapter, $ipv6) {
            if (!$script:adapterReady -and $ipv6) { throw 'adapter not ready' }
            return 204
        }
        function Reset-Dns($index, $ipv6) {
            if ($index -ne 204 -or $ipv6) { throw 'Wrong DHCP interface or family.' }
            $script:operations.Add('dhcp-v4')
            $script:current.ipv4=''
        }
        function Set-StaticDns($adapter, $ipv6, $servers) {
            if ($adapter -ne $id -or !$ipv6) { throw 'Wrong static interface or family.' }
            $script:operations.Add('static-v6')
            $script:current.ipv6=$servers.Replace(',', ' ')
        }
        function Clear-RecoveryCache { $script:operations.Add('flush') }
        $folder.PSObject.Members.Add([System.Management.Automation.PSScriptMethod]::new('DeleteTask', {$script:operations.Add('delete')}))
        $id=[guid]'06d5efdf-1dd8-46ff-b861-c99ded19077c'
        $servers='2606:4700:4700::1111,2001:4860:4860::8888'
        Invoke-Recovery $folder 'task' 'current' 123 456 $id $true '' $true $servers
        $script:ownerLive=$false
        Invoke-Recovery $folder 'task' 'obsolete' 123 456 $id $true '' $true $servers
        if ($script:operations.Count -ne 0) { throw 'Live owner or stale task could change DNS.' }
        $script:adapterReady=$false
        $failed=$false
        try { Invoke-Recovery $folder 'task' 'current' 123 456 $id $true '' $true $servers }
        catch { $failed=$true }
        if (!$failed -or ($script:operations -join ',') -ne 'dhcp-v4') { throw 'Missing adapter did not leave recovery pending.' }
        $script:current.ipv4='9.9.9.9'
        $script:adapterReady=$true
        $script:operations.Clear()
        Invoke-Recovery $folder 'task' 'current' 123 456 $id $true '' $true $servers
        if (($script:operations -join ',') -ne 'static-v6,flush,delete' -or $script:current.ipv4 -ne '9.9.9.9') {
            throw 'Retry did not preserve the manually replaced family.'
        }
        $script:operations.Clear()
        $script:current.ipv4='127.0.0.1'
        $script:current.ipv6='::1,2606:4700:4700::1111'
        Invoke-Recovery $folder 'task' 'current' 123 456 $id $false '' $true $servers
        if (($script:operations -join ',') -ne 'flush,delete' -or $script:current.ipv4 -ne '127.0.0.1' -or
            $script:current.ipv6 -ne '::1,2606:4700:4700::1111') { throw 'Untouched family or mixed custom DNS was changed.' }
        """;
}

// Public so the same dynamic binder used for Windows COM can access these test members.
public sealed class DnsRecoveryFolderFixture(string description = "", Exception? lookupError = null,
    Exception? deleteError = null, Exception? definitionError = null)
{
    public int DeleteCalls { get; private set; }

    public DnsRecoveryTaskFixture GetTask(string name) =>
        lookupError is not null ? throw lookupError : new(description, definitionError);

    public void DeleteTask(string name, int flags)
    {
        DeleteCalls++;
        if (deleteError is not null) throw deleteError;
    }
}

public sealed class DnsRecoveryTaskFixture(string description, Exception? definitionError)
{
    public DnsRecoveryDefinitionFixture Definition => definitionError is not null ? throw definitionError : new(description);
}

public sealed record DnsRecoveryDefinitionFixture(string Description)
{
    public DnsRecoveryDefinitionFixture RegistrationInfo => this;
}
