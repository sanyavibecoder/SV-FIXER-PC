using System.Net;
using System.Security;
using Microsoft.Win32;

namespace Ronet.Network;

public static class DnsPolicy
{
    private static readonly (string Source, string Path)[] RegistryRoots =
    [
        ("локальное правило", @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig"),
        ("групповая политика", @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig")
    ];

    internal sealed record Rule(string Source, string[] Namespaces, IPAddress[] Servers, string? Name, string? Comment);

    public static string[] ReportLines(IReadOnlyList<string> hosts)
    {
        var rules = new List<Rule>();
        var errors = new List<string>();
        foreach (var (source, path) in RegistryRoots)
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var root = machine.OpenSubKey(path);
                if (root is null) continue;
                bool incomplete = false;
                foreach (string keyName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(keyName);
                        if (key is null) continue;
                        rules.Add(ParseRule(source, key.GetValue("Name"), key.GetValue("GenericDNSServers"),
                            key.GetValue("DisplayName"), key.GetValue("Comment")));
                    }
                    catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
                    {
                        incomplete = true;
                    }
                }
                if (incomplete) errors.Add($"Часть правил ({source}) прочитать не удалось.");
            }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
            {
                errors.Add($"Не удалось прочитать правила ({source}).");
            }
        }
        return Describe(hosts, rules, errors);
    }

    internal static Rule ParseRule(string source, object? namespaces, object? servers, object? name, object? comment) =>
        new(source, ReadList(namespaces),
            ReadList(servers).Select(value => IPAddress.TryParse(value, out var address) ? address : null)
                .OfType<IPAddress>().Distinct().ToArray(), name as string, comment as string);

    internal static bool Matches(string host, string dnsNamespace)
    {
        string value = dnsNamespace.Trim();
        if (value == ".") return true;
        value = value.TrimEnd('.');
        host = host.Trim().TrimEnd('.');
        if (value.Length == 0 || host.Length == 0) return false;
        if (value[0] == '.')
            return host.Equals(value[1..], StringComparison.OrdinalIgnoreCase) || host.EndsWith(value, StringComparison.OrdinalIgnoreCase);
        if (!value.Contains('.') && !dnsNamespace.TrimEnd().EndsWith('.'))
        {
            // NRPT also accepts a flat host name as a prefix rule.
            int labelEnd = host.IndexOf('.');
            return (labelEnd < 0 ? host.AsSpan() : host.AsSpan(0, labelEnd)).Equals(value, StringComparison.OrdinalIgnoreCase);
        }
        return host.Equals(value, StringComparison.OrdinalIgnoreCase);
    }

    internal static string[] Describe(IReadOnlyList<string> hosts, IReadOnlyList<Rule> rules, IReadOnlyList<string> errors)
    {
        var lines = new List<string>
        {
            "Настроенные правила NRPT по данным реестра Windows. Применение правил к запросам не проверялось."
        };
        bool hasServerOverride = false;
        foreach (string host in hosts)
        {
            foreach (var rule in rules)
            {
                string[] matches = rule.Namespaces.Where(value => Matches(host, value)).ToArray();
                if (matches.Length == 0) continue;
                string servers = rule.Servers.Length > 0 ? string.Join(", ", rule.Servers.AsEnumerable()) : "явный DNS-сервер не указан";
                lines.Add($"{host} — {rule.Source}, область {string.Join(", ", matches)}, {servers}.");
                hasServerOverride |= rule.Servers.Any(server => !IPAddress.IsLoopback(server));
                if (!string.IsNullOrWhiteSpace(rule.Name)) lines.Add("Имя правила: " + OneLine(rule.Name));
                if (!string.IsNullOrWhiteSpace(rule.Comment)) lines.Add("Комментарий: " + OneLine(rule.Comment));
            }
        }
        if (lines.Count == 1 && errors.Count == 0) lines.Add("Совпадающих правил для проверенных имён нет.");
        if (hasServerOverride) lines.Add("Правило с указанным сервером может направить запрос мимо DNS адаптера.");
        lines.AddRange(errors);
        return [.. lines];
    }

    private static string[] ReadList(object? value)
    {
        string[] entries = value switch
        {
            string text => [text],
            string[] texts => texts,
            _ => []
        };
        return entries.SelectMany(text => text.Split([',', ';', ' ', '\r', '\n', '\t'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string OneLine(string value) =>
        string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
}
