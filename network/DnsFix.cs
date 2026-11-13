using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;

namespace Ronet.Network;

/// <summary>
/// Roblox images (rbxcdn.com) and YouTube often fail because the provider's DNS answers badly, and providers also
/// intercept plain DNS to public servers. While the bypass runs, the direct adapter points at the local
/// <see cref="DnsForwarder"/> (DNS over HTTPS), with Cloudflare as the fallback; the previous servers are saved first
/// and put back on stop. Runs with administrator rights (inside the broker).
/// </summary>
public static class DnsFix
{
    private static readonly string[] PublicV4 = ["1.1.1.1", "1.0.0.1"];
    private static readonly string[] PublicV6 = ["2606:4700:4700::1111", "2606:4700:4700::1001"];

    internal sealed record Saved(string Id, string Name, string[] V4, string[] V6);

    public static string BackupFile(string dataDirectory) => Path.Combine(dataDirectory, "dns-backup.json");

    /// <summary>Public DNS is on and the original servers still have to be put back.</summary>
    public static bool Pending(string backup) => File.Exists(backup);

    /// <param name="local">Local DoH forwarder listening: on 127.0.0.1 (null), and on [::1] too (true).</param>
    public static void Apply(string backup, bool? local = null)
    {
        var snapshot = NetworkDiscovery.Read(null);
        // Other tunnels (Teredo, a second VPN) do not matter here: DNS is set on the Wi-Fi/Ethernet adapter only.
        if (snapshot.Direct is not { } adapter)
            throw new InvalidOperationException("Нет адаптера Wi-Fi или Ethernet, DNS не меняется.");
        if (snapshot.Happ is not null)
            throw new InvalidOperationException("Включён Happ, DNS не меняется.");
        string[] v4 = local is null ? PublicV4 : ["127.0.0.1", PublicV4[0]];
        string[] v6 = local is true ? ["::1", PublicV6[0]] : PublicV6;
        var network = Find(adapter.Id) ?? throw new InvalidOperationException("Сетевой адаптер не найден.");
        // A backup left for another adapter (the network changed) is put back first, so no adapter keeps our DNS.
        if (File.Exists(backup) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(backup))?.Id != network.Id)
            Restore(backup);
        // The first backup holds the user's own servers; a repeated apply must not overwrite it with ours.
        if (!File.Exists(backup))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            var saved = new Saved(network.Id, network.Name, StaticServers(network.Id, v6: false), StaticServers(network.Id, v6: true));
            File.WriteAllText(backup, JsonSerializer.Serialize(saved));
        }
        try
        {
            if (Index(network, v6: false) is { } v4Index) Set("ipv4", v4Index, v4);
            if (Index(network, v6: true) is { } v6Index) Set("ipv6", v6Index, v6);
            Flush();
        }
        catch
        {
            TryRestore(backup);
            throw;
        }
        var now = Find(network.Id)?.GetIPProperties().DnsAddresses.Select(address => address.ToString()) ?? [];
        if (!now.Contains(v4[0]))
        {
            TryRestore(backup);
            throw new InvalidOperationException("Не удалось применить публичный DNS.");
        }
    }

    public static void Restore(string backup)
    {
        if (!File.Exists(backup)) return;
        var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(backup)) ??
            throw new InvalidDataException("Копия настроек DNS повреждена.");
        // The adapter may be gone (unplugged); its settings stay in the registry, so the backup is simply dropped.
        if (Find(saved.Id) is { } network)
        {
            if (Index(network, v6: false) is { } v4) Set("ipv4", v4, saved.V4);
            if (Index(network, v6: true) is { } v6) Set("ipv6", v6, saved.V6);
            Flush();
        }
        File.Delete(backup);
    }

    private static void TryRestore(string backup)
    {
        try { Restore(backup); }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or InvalidDataException or JsonException)
        {
            Trace.WriteLine($"DNS не восстановлен: {error.Message}");
        }
    }

    private static NetworkInterface? Find(string id) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.Id == id);

    private static int? Index(NetworkInterface network, bool v6)
    {
        try
        {
            var properties = network.GetIPProperties();
            return v6 ? properties.GetIPv6Properties()?.Index : properties.GetIPv4Properties()?.Index;
        }
        catch (NetworkInformationException) { return null; }
    }

    // Servers typed by hand live in the registry; an empty value means they come from DHCP (the provider).
    private static string[] StaticServers(string id, bool v6)
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Services\{(v6 ? "Tcpip6" : "Tcpip")}\Parameters\Interfaces\{id}");
        string value = key?.GetValue("NameServer") as string ?? "";
        return value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Where(server => IPAddress.TryParse(server, out var address) &&
                address.AddressFamily == (v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork))
            .ToArray();
    }

    // Only addresses parsed as IPs and a numeric index ever reach netsh.
    private static void Set(string family, int index, string[] servers)
    {
        string name = "name=" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (servers.Length == 0)
        {
            Netsh("interface", family, "set", "dnsservers", name, "source=dhcp");
            return;
        }
        string[] valid = servers.Select(server => IPAddress.Parse(server).ToString()).ToArray();
        Netsh("interface", family, "set", "dnsservers", name, "source=static", "address=" + valid[0], "register=primary", "validate=no");
        for (int i = 1; i < valid.Length; i++)
            Netsh("interface", family, "add", "dnsservers", name, "address=" + valid[i],
                "index=" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "validate=no");
    }

    private static void Flush() => Run("ipconfig.exe", "/flushdns");

    private static void Netsh(params string[] arguments) => Run("netsh.exe", arguments);

    private static void Run(string tool, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Не удалось запустить {tool}.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(15000))
        {
            process.Kill();
            throw new InvalidOperationException($"{tool} не ответил за 15 секунд.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{tool}: {output.Trim()}");
    }
}
