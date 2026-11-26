using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ronet.Network;

public sealed record DohEndpoint(Uri Url, IPAddress Bootstrap)
{
    public static DohEndpoint Parse(string value)
    {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !Uri.TryCreate(parts[0], UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
            !IPAddress.TryParse(parts[1], out var address))
            throw new FormatException("Формат DoH — HTTPS-адрес и IP сервера через пробел.");
        return new(url, address);
    }
}

public sealed record NetworkProfile(string? AdapterId = null, bool HappFallback = true,
    bool PreferHappForRoblox = false, string[]? Doh = null,
    Dictionary<string, string>? Strategies = null, bool PreferHappForYouTube = true,
    Dictionary<string, StrategyValidation>? Validations = null,
    BypassMode Mode = BypassMode.Standard, BypassTargets Targets = BypassProfiles.Default,
    string? ManualFamily = null, string[]? DomainExceptions = null, bool RobloxDns = true, bool RuDirect = true)
{
    public string[] RuDirectDomains { get; init; } = [];

    public NetworkProfile ForSystemBypass() => this with
    {
        AdapterId = null,
        Doh = null,
        HappFallback = false,
        PreferHappForYouTube = false,
        PreferHappForRoblox = false,
        Mode = Enum.IsDefined(Mode) ? Mode : BypassMode.Standard,
        Targets = Targets != 0 && (Targets & ~BypassProfiles.All) == 0 ? Targets : BypassProfiles.Default,
        DomainExceptions = BypassProfiles.ParseExceptions(string.Join(',', DomainExceptions ?? [])),
        RuDirectDomains = RuRoutes.ParseDomains(string.Join(',', RuDirectDomains ?? []))
    };

    public bool IsValidated(Adapter adapter, EngineStrategy strategy, DateTimeOffset now) =>
        (Validations?.GetValueOrDefault(StrategyKey(adapter, strategy.Targets)) ??
            Validations?.GetValueOrDefault(adapter.NetworkKey)) is { } evidence &&
        evidence.Strategy == strategy.Id && now >= evidence.MeasuredAt &&
        now - evidence.MeasuredAt < TimeSpan.FromDays(7) &&
        evidence.Fingerprint == StrategyFingerprint(adapter, strategy);

    public static string StrategyKey(Adapter adapter, BypassTargets targets) => $"{adapter.NetworkKey}|targets:{(int)targets}";

    public StrategyValidation Validate(Adapter adapter, EngineStrategy strategy, DateTimeOffset now) =>
        new(strategy.Id, StrategyFingerprint(adapter, strategy), now);

    private string StrategyFingerprint(Adapter adapter, EngineStrategy strategy)
    {
        string inputs = string.Join('\n', new[] { "system-bypass-v1", adapter.Signature, EngineManager.PackageVersion,
            strategy.Version, strategy.Id }.Concat(strategy.Arguments).Concat(Doh ?? []));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inputs)));
    }

    public static readonly string[] DefaultDoh = [
        "https://cloudflare-dns.com/dns-query 1.1.1.1",
        "https://dns.google/dns-query 8.8.8.8",
        "https://cloudflare-dns.com/dns-query 2606:4700:4700::1111",
        "https://dns.google/dns-query 2001:4860:4860::8888"
    ];
}

public sealed record StrategyValidation(string Strategy, string Fingerprint, DateTimeOffset MeasuredAt);

public sealed class Profiles(string directory)
{
    private string PathToProfile => Path.Combine(directory, "network.json");

    public NetworkProfile Load()
    {
        if (!File.Exists(PathToProfile)) return new();
        var profile = JsonSerializer.Deserialize<NetworkProfile>(File.ReadAllText(PathToProfile)) ?? new();
        if (profile.Doh is { Length: 0 or > 4 } || profile.Doh?.Any(string.IsNullOrWhiteSpace) == true)
            throw new FormatException("Укажите от одного до четырёх серверов DoH.");
        foreach (string line in profile.Doh ?? []) DohEndpoint.Parse(line);
        return profile;
    }

    public void Save(NetworkProfile profile)
    {
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, PathToProfile, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
