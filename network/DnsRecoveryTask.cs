using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Xml.Linq;

namespace Ronet.Network;

internal static class DnsRecoveryTask
{
    private const string Prefix = "SV-FIXER-PC-DNS-";
    private const string RecoveryDescription = "SV FIXER PC DNS recovery ";
    private const string Security = "O:BAG:SYD:P(A;;GA;;;SY)(A;;GA;;;BA)";
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int TaskNotFound = unchecked((int)0x8004130F);
    private static readonly XNamespace TaskSchema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    internal static string TaskName(string adapterId) => Prefix + ParseAdapter(adapterId).ToString("N");
    private static string MutexName(string adapterId) => @"Global\" + TaskName(adapterId);

    /// <summary>Exclusive transaction for an interface. Dispose on the same thread that acquired the lock.</summary>
    internal static IDisposable Acquire(string adapterId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var security = new MutexSecurity();
        security.SetSecurityDescriptorSddlForm(Security);
        var mutex = MutexAcl.Create(false, MutexName(adapterId), out _, security);
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try { if (mutex.WaitOne(100)) return new Lease(mutex); }
                catch (AbandonedMutexException) { return new Lease(mutex); }
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(20))
                    throw new InvalidOperationException("Процесс восстановления DNS занят более 20 секунд.");
            }
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    internal static Task RegisterAsync(DnsFix.Saved saved, CancellationToken token) => Task.Run(() =>
    {
        using var owner = Process.GetCurrentProcess();
        string name = TaskName(saved.Id);
        string xml = BuildDefinition(saved, Guid.NewGuid(), owner.Id, owner.StartTime.ToUniversalTime().ToFileTimeUtc(),
            Environment.SystemDirectory).ToString(SaveOptions.DisableFormatting);
        WithScheduler("Регистрация восстановления DNS при запуске Windows", folder =>
        {
            dynamic root = folder;
            if (TryGetDescription(folder, name) is { } description && !IsRecoveryTask(description))
                throw new InvalidOperationException("В планировщике уже есть другая задача с таким именем.");
            token.ThrowIfCancellationRequested();
            const int createOrUpdateNoPrincipalAce = 0x06 | 0x10;
            const int serviceAccount = 5;
            object task = root.RegisterTask(name, xml, createOrUpdateNoPrincipalAce, "SYSTEM", null, serviceAccount, Security);
            Release(task);
        });
    }, token);

    internal static Task RemoveAsync(string adapterId, CancellationToken token) => Task.Run(() =>
    {
        string name = TaskName(adapterId);
        WithScheduler("Удаление задачи восстановления DNS", root => RemoveTask(root, name, token));
    }, token);

    internal static void RemoveTask(object root, string name, CancellationToken token)
    {
        if (TryGetDescription(root, name) is not { } description) return;
        if (!IsRecoveryTask(description))
            throw new InvalidOperationException("Задача с таким именем не принадлежит SV FIXER PC.");
        token.ThrowIfCancellationRequested();
        try { ((dynamic)root).DeleteTask(name, 0); }
        catch (Exception error) when (MissingTask(error)) { }
    }

    internal static string? TryGetDescription(object root, string name)
    {
        object task;
        try { task = ((dynamic)root).GetTask(name); }
        catch (Exception error) when (MissingTask(error)) { return null; }
        object? definition = null, info = null;
        try
        {
            definition = ((dynamic)task).Definition;
            info = ((dynamic)definition).RegistrationInfo;
            return (string?)((dynamic)info).Description ?? "";
        }
        finally
        {
            Release(info);
            Release(definition);
            Release(task);
        }
    }

    private static bool IsRecoveryTask(string description) =>
        description.StartsWith(RecoveryDescription, StringComparison.Ordinal) &&
        Guid.TryParseExact(description[RecoveryDescription.Length..], "N", out _);

    // COM interop maps HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) to FileNotFoundException.
    private static bool MissingTask(Exception error) => error.HResult is FileNotFound or TaskNotFound;

    internal static void WithScheduler(string step, Action<object> work)
    {
        object? service = null, root = null;
        try
        {
            var scheduler = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true) ??
                throw new InvalidOperationException("Планировщик заданий Windows недоступен.");
            service = Activator.CreateInstance(scheduler) ?? throw new InvalidOperationException("Планировщик заданий Windows недоступен.");
            ((dynamic)service).Connect();
            root = ((dynamic)service).GetFolder(@"\");
            work(root);
        }
        // The scheduler returns both COMException and mapped CLR exceptions with Win32 HRESULTs.
        catch (Exception error) when (error is COMException || (error.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            throw new InvalidOperationException($"{step}: код Windows 0x{error.HResult:X8}. {error.Message}", error);
        }
        finally
        {
            Release(root);
            Release(service);
        }
    }

    private static void Release(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
    }

    internal static XElement BuildDefinition(DnsFix.Saved saved, Guid generation, int owner, long ownerStarted, string systemDirectory)
    {
        string script = BuildScript(saved, generation, owner, ownerStarted);
        string arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        if (arguments.Length >= 30000) throw new InvalidDataException("Список DNS слишком длинный для задачи восстановления.");
        return new XElement(TaskSchema + "Task", new XAttribute("version", "1.2"),
            Node("RegistrationInfo", Node("Description", RecoveryDescription + generation.ToString("N"))),
            Node("Triggers", Node("BootTrigger", Node("Enabled", "true")),
                Node("LogonTrigger", Node("Enabled", "true"))),
            Node("Principals", Node("Principal", new XAttribute("id", "Recovery"), Node("UserId", "S-1-5-18"),
                Node("RunLevel", "HighestAvailable"))),
            Node("Settings", Node("MultipleInstancesPolicy", "IgnoreNew"),
                Node("DisallowStartIfOnBatteries", "false"), Node("StopIfGoingOnBatteries", "false"),
                Node("StartWhenAvailable", "true"), Node("RunOnlyIfNetworkAvailable", "false"),
                Node("Enabled", "true"), Node("ExecutionTimeLimit", "PT3M"),
                Node("RestartOnFailure", Node("Interval", "PT1M"), Node("Count", "5"))),
            Node("Actions", new XAttribute("Context", "Recovery"), Node("Exec",
                Node("Command", Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")),
                Node("Arguments", arguments), Node("WorkingDirectory", systemDirectory))));

        static XElement Node(string name, params object[] contents) => new(TaskSchema + name, contents);
    }

    private static Guid ParseAdapter(string id) =>
        (Guid.TryParseExact(id, "B", out Guid adapter) || Guid.TryParseExact(id, "D", out adapter)) && adapter != Guid.Empty
            ? adapter : throw new InvalidDataException("Неверный идентификатор адаптера в копии DNS.");

    private static string Addresses(string[] servers, bool ipv6)
    {
        if (servers is null || servers.Length > 64)
            throw new InvalidDataException("Неверный список исходных DNS-серверов.");
        var family = ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var output = new string[servers.Length];
        for (int i = 0; i < servers.Length; i++)
        {
            if (!IPAddress.TryParse(servers[i], out var address) || address.AddressFamily != family)
                throw new InvalidDataException("Некорректный адрес в списке исходных DNS-серверов.");
            output[i] = address.ToString();
        }
        return string.Join(',', output);
    }

    private static string BuildScript(DnsFix.Saved saved, Guid generation, int owner, long ownerStarted)
    {
        Guid adapter = ParseAdapter(saved.Id);
        string v4 = saved.ChangeV4 == true ? Addresses(saved.V4, ipv6: false) : "";
        string v6 = saved.ChangeV6 == true ? Addresses(saved.V6, ipv6: true) : "";
        if (saved.ChangeV4 is null || saved.ChangeV6 is null || (!saved.ChangeV4.Value && !saved.ChangeV6.Value) ||
            generation == Guid.Empty || owner <= 0 || ownerStarted <= 0)
            throw new InvalidDataException("Неполные данные задачи восстановления DNS.");
        string changeV4 = saved.ChangeV4.Value ? "$true" : "$false";
        string changeV6 = saved.ChangeV6.Value ? "$true" : "$false";
        return $$"""
            $ErrorActionPreference='Stop'
            $ProgressPreference='SilentlyContinue'
            $PSModuleAutoLoadingPreference='None'
            {{RecoveryFunctions}}
            $security=[System.Security.AccessControl.MutexSecurity]::new()
            $security.SetSecurityDescriptorSddlForm('{{Security}}')
            $created=$false
            $mutex=[System.Threading.Mutex]::new($false,'{{MutexName(saved.Id)}}',[ref]$created,$security)
            $locked=$false
            try {
                try { $locked=$mutex.WaitOne(20000) }
                catch [System.Threading.AbandonedMutexException] { $locked=$true }
                if (!$locked) { throw 'DNS recovery is busy.' }
                $scheduler=[Activator]::CreateInstance([type]::GetTypeFromProgID('Schedule.Service',$true))
                $scheduler.Connect()
                $folder=$scheduler.GetFolder('\')
                Invoke-Recovery $folder '{{TaskName(saved.Id)}}' '{{RecoveryDescription}}{{generation:N}}' {{owner.ToString(CultureInfo.InvariantCulture)}} ([long]{{ownerStarted.ToString(CultureInfo.InvariantCulture)}}) ([guid]'{{adapter:D}}') {{changeV4}} '{{v4}}' {{changeV6}} '{{v6}}'
            } finally {
                if ($locked) { $mutex.ReleaseMutex() }
                $mutex.Dispose()
            }
            """;
    }

    // Reflection.Emit keeps SYSTEM interop in memory instead of compiling in a temporary directory.
    internal const string RecoveryFunctions = """
        function Get-RecoveryDefinition($folder, [string]$name) {
            try { $task=$folder.GetTask($name) }
            catch {
                $code=$_.Exception.GetBaseException().HResult
                if ($code -eq -2147024894 -or $code -eq -2147216625) { return $null }
                throw
            }
            return $task.Definition.RegistrationInfo.Description
        }
        function Test-LiveOwner([int]$ownerId, [long]$started) {
            try { $process=[System.Diagnostics.Process]::GetProcessById($ownerId) }
            catch [System.ArgumentException] { return $false }
            try {
                try { return !$process.HasExited -and $process.StartTime.ToUniversalTime().ToFileTimeUtc() -eq $started }
                catch [System.InvalidOperationException] { return $false }
            } finally { $process.Dispose() }
        }
        function Get-StaticDns([guid]$adapter, [bool]$ipv6) {
            $stack=if ($ipv6) {'Tcpip6'} else {'Tcpip'}
            $key=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Services\'+$stack+'\Parameters\Interfaces\'+$adapter.ToString('B'))
            if ($null -eq $key) { throw 'DNS interface registry key is unavailable.' }
            try { return [string]$key.GetValue('NameServer','') }
            finally { $key.Dispose() }
        }
        function Get-DnsInterfaceIndex([guid]$adapter, [bool]$ipv6) {
            foreach ($entry in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
                $candidate=[guid]::Empty
                if (![guid]::TryParse($entry.Id,[ref]$candidate) -or $candidate -ne $adapter) { continue }
                $properties=$entry.GetIPProperties()
                $family=if ($ipv6) {$properties.GetIPv6Properties()} else {$properties.GetIPv4Properties()}
                if ($null -ne $family -and $family.Index -gt 0) { return $family.Index }
            }
            throw 'DNS interface is unavailable.'
        }
        function New-DnsInterop {
            $assemblyName=[System.Reflection.AssemblyName]::new('SvFixerDnsRecovery')
            $module=[AppDomain]::CurrentDomain.DefineDynamicAssembly($assemblyName,'Run').DefineDynamicModule('Native')
            $config=$module.DefineType('DnsSettings','Public, SequentialLayout, Sealed',[ValueType])
            $fields=[ordered]@{Version=[uint32];Flags=[uint64];Domain=[IntPtr];NameServer=[IntPtr];SearchList=[IntPtr];RegistrationEnabled=[uint32];RegisterAdapterName=[uint32];EnableLLMNR=[uint32];QueryAdapterName=[uint32];ProfileNameServer=[IntPtr]}
            foreach ($field in $fields.Keys) { $null=$config.DefineField($field,$fields[$field],'Public') }
            $configType=$config.CreateType()
            $native=$module.DefineType('NativeDns','Public')
            $dll=[IO.Path]::Combine([Environment]::SystemDirectory,'iphlpapi.dll')
            $method=$native.DefinePInvokeMethod('SetInterfaceDnsSettings',$dll,'Public,Static,PinvokeImpl','Standard',[uint32],[type[]]@([guid],$configType.MakeByRefType()),'Winapi','Unicode')
            $method.SetImplementationFlags('PreserveSig')
            return $native.CreateType().GetMethod('SetInterfaceDnsSettings')
        }
        function Set-StaticDns([guid]$adapter, [bool]$ipv6, [string]$servers) {
            $method=New-DnsInterop
            $configType=$method.GetParameters()[1].ParameterType.GetElementType()
            $value=[Activator]::CreateInstance($configType)
            $allocation=[System.Runtime.InteropServices.Marshal]::StringToHGlobalUni($servers)
            try {
                $configType.GetField('Version').SetValue($value,[uint32]1)
                $configType.GetField('Flags').SetValue($value,[uint64](2+[int]$ipv6))
                $configType.GetField('NameServer').SetValue($value,$allocation)
                $code=$method.Invoke($null,[object[]]@($adapter,$value))
                if ($code -ne 0) { throw [System.ComponentModel.Win32Exception]::new([int]$code) }
            } finally { [System.Runtime.InteropServices.Marshal]::FreeHGlobal($allocation) }
        }
        function Reset-Dns([int]$index, [bool]$ipv6) {
            $family=if ($ipv6) {'ipv6'} else {'ipv4'}
            $netsh=[IO.Path]::Combine([Environment]::SystemDirectory,'netsh.exe')
            $null=& $netsh interface $family set dnsservers ('name='+$index) source=dhcp
            if ($LASTEXITCODE -ne 0) { throw ('netsh exit code '+$LASTEXITCODE) }
        }
        function Restore-Family([guid]$adapter, [bool]$ipv6, [string]$servers) {
            $loopback=if ($ipv6) {'::1'} else {'127.0.0.1'}
            $current=(Get-StaticDns $adapter $ipv6).Trim()
            $address=$null
            if (![System.Net.IPAddress]::TryParse($current,[ref]$address) -or $address.ToString() -cne $loopback) { return }
            $index=Get-DnsInterfaceIndex $adapter $ipv6
            if ($servers) { Set-StaticDns $adapter $ipv6 $servers }
            else { Reset-Dns $index $ipv6 }
            $restored=(Get-StaticDns $adapter $ipv6).Trim()
            $normalized=if ($restored) {
                @(foreach ($server in ($restored -split '[,\s]+')) { [System.Net.IPAddress]::Parse($server).ToString() }) -join ','
            } else { '' }
            if ($normalized -cne $servers) { throw 'Windows did not confirm the original DNS servers.' }
        }
        function Clear-RecoveryCache {
            $ipconfig=[IO.Path]::Combine([Environment]::SystemDirectory,'ipconfig.exe')
            $null=& $ipconfig /flushdns
            if ($LASTEXITCODE -ne 0) { throw ('ipconfig exit code '+$LASTEXITCODE) }
        }
        function Invoke-Recovery($folder, [string]$name, [string]$generation, [int]$ownerId, [long]$started, [guid]$adapter,
                                 [bool]$changeV4, [string]$v4, [bool]$changeV6, [string]$v6) {
            if ((Get-RecoveryDefinition $folder $name) -cne $generation -or (Test-LiveOwner $ownerId $started)) { return }
            $failure=$null
            if ($changeV4) {
                try { Restore-Family $adapter $false $v4 }
                catch { $failure=$_ }
            }
            if ($changeV6) {
                try { Restore-Family $adapter $true $v6 }
                catch { $failure=$_ }
            }
            if ($null -ne $failure) { throw $failure }
            Clear-RecoveryCache
            $folder.DeleteTask($name,0)
        }
        """;

    private sealed class Lease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }
}
