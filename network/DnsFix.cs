using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Ronet.Network;

public sealed record ProtectedDnsStatus(bool IPv4Listener, bool IPv6Listener, bool Configured,
    bool RestorePending, string? Adapter, string? Error);

public static class DnsFix
{
    internal sealed record Saved(string Id, string Name, string[] V4, string[] V6, bool? ChangeV4 = null, bool? ChangeV6 = null);
    internal sealed record Target(string Id, string Name, int? IPv4, int? IPv6)
    {
        internal bool Matches(IEnumerable<IPAddress> servers)
        {
            var addresses = servers.ToArray();
            return (IPv4 is not null || IPv6 is not null) &&
                (IPv4 is null || addresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                    .SequenceEqual([IPAddress.Loopback])) &&
                (IPv6 is null || addresses.Where(address => address.AddressFamily == AddressFamily.InterNetworkV6)
                    .SequenceEqual([IPAddress.IPv6Loopback]));
        }
    }

    public static string BackupFile(string dataDirectory) => Path.Combine(dataDirectory, "dns-backup.json");

    internal static Target SelectAdapter()
    {
        var snapshot = NetworkDiscovery.Read(null);
        if (snapshot.Happ is not null)
            throw new InvalidOperationException("Выбор адаптера: включён Happ.");
        if (snapshot.Direct is not { } adapter || (adapter.IPv4 is null && adapter.IPv6 is null))
            throw new InvalidOperationException("Выбор адаптера: нет Wi-Fi или Ethernet с IP-адресом.");
        return new(adapter.Id, adapter.Name, adapter.IPv4, adapter.IPv6);
    }

    internal static bool IsConfigured(Target target)
    {
        var network = Find(target.Id);
        return network is { OperationalStatus: OperationalStatus.Up } &&
            target.Matches(network.GetIPProperties().DnsAddresses);
    }

    internal static async Task ApplyAsync(string backup, Target target, CancellationToken token)
    {
        var saved = ReadBackup(backup);
        if (saved is not null && (saved.Id != target.Id || saved.ChangeV4 is null || saved.ChangeV6 is null))
        {
            await RestoreAsync(backup, token).ConfigureAwait(false);
        }
        await WithRecoveryLockAsync(target.Id, () => ApplyCoreAsync(backup, target, token), token).ConfigureAwait(false);
    }

    // Mutex ownership is thread-affine. Keep the worker on the same thread through async I/O and release.
    private static Task<T> WithRecoveryLockAsync<T>(string id, Func<Task<T>> work, CancellationToken token) => Task.Run(() =>
    {
        using var lease = DnsRecoveryTask.Acquire(id, token);
        return work().GetAwaiter().GetResult();
    }, token);

    private static async Task<bool> ApplyCoreAsync(string backup, Target target, CancellationToken token)
    {
        var saved = ReadBackup(backup);
        if (saved is not null && (saved.Id != target.Id || saved.ChangeV4 is null || saved.ChangeV6 is null))
            throw new InvalidOperationException("Резервная копия DNS изменилась во время настройки. Повтори включение обхода.");
        if (Find(target.Id) is null)
            throw new InvalidOperationException($"Выбор адаптера: {target.Name} больше недоступен.");

        bool changeV4 = (saved is not null && saved.ChangeV4 != false) || target.IPv4 is not null;
        bool changeV6 = (saved is not null && saved.ChangeV6 != false) || target.IPv6 is not null;
        // Write the original settings before touching Windows. Existing backups without flags cover both families.
        if (saved is null || (saved.ChangeV4 == false && changeV4) || (saved.ChangeV6 == false && changeV6))
        {
            var current = new Saved(target.Id, target.Name,
                saved is not null && saved.ChangeV4 != false ? saved.V4 : StaticServers(target.Id, v6: false),
                saved is not null && saved.ChangeV6 != false ? saved.V6 : StaticServers(target.Id, v6: true),
                changeV4, changeV6);
            if ((saved?.ChangeV4 != true && changeV4 && IsLocalOnly(current.V4, v6: false)) ||
                (saved?.ChangeV6 != true && changeV6 && IsLocalOnly(current.V6, v6: true)))
                throw new InvalidOperationException("Адаптер уже использует локальный DNS, но исходные настройки не сохранены. Нельзя безопасно заменить DNS другого приложения.");
            SaveBackup(backup, current);
            saved = current;
        }
        if ((changeV4 && IsLocalOnly(saved!.V4, v6: false)) ||
            (changeV6 && IsLocalOnly(saved!.V6, v6: true)))
            throw new InvalidOperationException("Резервная копия содержит только локальный DNS. Нельзя гарантировать восстановление сети после выключения компьютера.");
        try
        {
            // Register the independent boot repair BEFORE the first persistent adapter change.
            // It contains the original addresses, so it survives a crash, power loss or a moved portable EXE.
            await DnsRecoveryTask.RegisterAsync(saved!, token).ConfigureAwait(false);
            if (target.IPv4 is { } v4) await SetAsync("ipv4", v4, ["127.0.0.1"], token).ConfigureAwait(false);
            if (target.IPv6 is { } v6) await SetAsync("ipv6", v6, ["::1"], token).ConfigureAwait(false);
            await FlushAsync(token).ConfigureAwait(false);
            if (!IsConfigured(target))
                throw new InvalidOperationException($"Проверка адаптера {target.Name}: Windows не подтвердила локальные DNS-серверы.");
        }
        catch (Exception error)
        {
            try
            {
                using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await RestoreCoreAsync(backup, saved!, rollback.Token).ConfigureAwait(false);
            }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException($"{error.Message} Откат DNS: {rollbackError.Message}", error);
            }
            throw;
        }
        return true;
    }

    internal static async Task<bool> RestoreAsync(string backup, CancellationToken token)
    {
        var saved = ReadBackup(backup);
        if (saved is null) return false;
        return await WithRecoveryLockAsync(saved.Id, async () =>
        {
            var current = ReadBackup(backup);
            if (current is null) return false;
            if (current.Id != saved.Id)
                throw new InvalidOperationException("Резервная копия DNS изменилась во время восстановления.");
            return await RestoreCoreAsync(backup, current, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    private static async Task<bool> RestoreCoreAsync(string backup, Saved saved, CancellationToken token)
    {
        var network = Find(saved.Id) ??
            throw new InvalidOperationException($"Восстановление DNS: адаптер {saved.Name} недоступен, сохранена резервная копия.");
        try
        {
            bool v4 = await RestoreFamilyAsync(network, saved.V4, v6: false, saved.ChangeV4 != false, token).ConfigureAwait(false);
            bool v6 = await RestoreFamilyAsync(network, saved.V6, v6: true, saved.ChangeV6 != false, token).ConfigureAwait(false);
            if (v4 || v6) await FlushAsync(token).ConfigureAwait(false);
            // A failed restore leaves both recovery mechanisms available for the next attempt.
            await DnsRecoveryTask.RemoveAsync(saved.Id, token).ConfigureAwait(false);
            File.Delete(backup);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Восстановление DNS на {saved.Name}: {error.Message}", error);
        }
    }

    private static async Task<bool> RestoreFamilyAsync(NetworkInterface network, string[] saved, bool v6, bool changed,
        CancellationToken token)
    {
        if (!ShouldRestoreFamily(StaticServers(network.Id, v6), saved, v6, changed)) return false;
        string family = v6 ? "ipv6" : "ipv4";
        var properties = network.GetIPProperties();
        int? index = v6 ? properties.GetIPv6Properties()?.Index : properties.GetIPv4Properties()?.Index;
        if (index is null)
            throw new InvalidOperationException($"Недоступен интерфейс {family}.");
        token.ThrowIfCancellationRequested();
        if (saved.Length == 0)
            await SetAsync(family, index.Value, saved, token).ConfigureAwait(false);
        else
            RestoreStaticServers(network.Id, saved, v6);
        if (!StaticServers(network.Id, v6).SequenceEqual(saved))
            throw new InvalidOperationException($"Windows не подтвердила настройки {family}, интерфейс #{index}.");
        return true;
    }

    internal static bool IsLocalOnly(string[] servers, bool v6) => servers.Length == 1 &&
        IPAddress.TryParse(servers[0], out var address) && address.Equals(v6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);

    // Boot repair or another application may already have restored/replaced DNS. Do not overwrite it.
    internal static bool ShouldRestoreFamily(string[] current, string[] saved, bool v6, bool changed) =>
        changed && !current.SequenceEqual(saved) && IsLocalOnly(current, v6);

    private static void RestoreStaticServers(string id, string[] servers, bool v6)
    {
        var settings = new DnsInterfaceSettings
        {
            Version = 1,
            Flags = 2UL | (v6 ? 1UL : 0), // DNS_SETTING_NAMESERVER | DNS_SETTING_IPV6
            NameServer = string.Join(",", servers)
        };
        uint error = SetInterfaceDnsSettings(Guid.Parse(id), ref settings);
        if (error != 0) throw new Win32Exception(unchecked((int)error),
            $"Восстановление списка DNS {(v6 ? "IPv6" : "IPv4")}, код Windows {error}.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DnsInterfaceSettings
    {
        public uint Version;
        public ulong Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Domain;
        [MarshalAs(UnmanagedType.LPWStr)] public string? NameServer;
        [MarshalAs(UnmanagedType.LPWStr)] public string? SearchList;
        public uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProfileNameServer;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint SetInterfaceDnsSettings(Guid adapter, ref DnsInterfaceSettings settings);

    private static Saved? ReadBackup(string path)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) ??
                throw new InvalidDataException("Пустая резервная копия.");
            if (!Guid.TryParse(saved.Id, out _) || saved.V4 is null || saved.V6 is null ||
                saved.V4.Any(value => !IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) ||
                saved.V6.Any(value => !IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6))
                throw new InvalidDataException("Некорректная резервная копия DNS. Настройки сети не изменены.");
            return saved;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"Чтение резервной копии DNS: {error.Message}", error);
        }
    }

    private static void SaveBackup(string path, Saved saved)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Запись резервной копии DNS: {error.Message}", error);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static NetworkInterface? Find(string id) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.Id == id);

    // An empty NameServer means Windows takes the addresses from the network.
    private static string[] StaticServers(string id, bool v6)
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\{(v6 ? "Tcpip6" : "Tcpip")}\Parameters\Interfaces\{id}");
        string value = key?.GetValue("NameServer") as string ?? "";
        return value.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(server => IPAddress.TryParse(server, out var address) ? address : null)
            .OfType<IPAddress>()
            .Where(address => address.AddressFamily == (v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork))
            .Select(address => address.ToString()).ToArray();
    }

    private static async Task SetAsync(string family, int index, string[] servers, CancellationToken token)
    {
        string name = "name=" + index.ToString(CultureInfo.InvariantCulture);
        if (servers.Length == 0)
        {
            await RunAsync("netsh.exe", $"{family}, интерфейс #{index}, DNS из сети", token,
                "interface", family, "set", "dnsservers", name, "source=dhcp").ConfigureAwait(false);
            return;
        }
        string[] valid = servers.Select(server => IPAddress.Parse(server).ToString()).ToArray();
        await RunAsync("netsh.exe", $"{family}, интерфейс #{index}, основной DNS", token,
            "interface", family, "set", "dnsservers", name, "source=static", "address=" + valid[0],
            "validate=no").ConfigureAwait(false);
        for (int i = 1; i < valid.Length; i++)
            await RunAsync("netsh.exe", $"{family}, интерфейс #{index}, дополнительный DNS", token,
                "interface", family, "add", "dnsservers", name, "address=" + valid[i],
                "index=" + (i + 1).ToString(CultureInfo.InvariantCulture), "validate=no").ConfigureAwait(false);
    }

    private static Task FlushAsync(CancellationToken token) =>
        RunAsync("ipconfig.exe", "очистка кэша DNS", token, "/flushdns");

    private static async Task RunAsync(string tool, string step, CancellationToken token, params string[] arguments)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) ?? Encoding.UTF8;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        string context = $"{step}, {tool}, права администратора: {(Environment.IsPrivilegedProcess ? "да" : "нет")}";
        try
        {
            var (code, stdout, stderr) = await RunProcessAsync(info, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            if (code != 0)
            {
                string output = string.Join(" ", (stdout + "\n" + stderr)
                    .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                throw new InvalidOperationException($"{context}, код выхода {code}. {output}".TrimEnd());
            }
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException($"{context}, код Windows {error.NativeErrorCode}. {error.Message}", error);
        }
        catch (TimeoutException error)
        {
            throw new InvalidOperationException($"{context}. {error.Message}", error);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException($"{context}: операция прервана.", error, token);
        }
    }

    internal static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo info, TimeSpan limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить процесс.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        var output = Task.WhenAll(stdout, stderr);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await output.WaitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            _ = output.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"Нет ответа за {limit.TotalSeconds:g} с.");
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetOEMCP();
}
