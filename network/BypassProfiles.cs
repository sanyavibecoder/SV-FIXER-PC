namespace Ronet.Network;

[Flags]
public enum BypassTargets { YouTube = 1, Discord = 2, Roblox = 4, Sites = 8 }

public enum BypassMode { Automatic, Standard, Compatibility, Extended, Manual }

public static class BypassProfiles
{
    public const BypassTargets Default = BypassTargets.YouTube | BypassTargets.Discord;
    public const BypassTargets All = Default | BypassTargets.Roblox | BypassTargets.Sites;
    internal const string Quic = "quic_initial_www_google_com.bin";
    internal const string FakeTls = "tls_clienthello_www_google_com.bin";
    internal const string Tls4pda = "tls_clienthello_4pda_to.bin";
    internal const string DiscordUdp = "ACTIVE_DISCORD_UDP.bin";
    internal const string Stun = "stun.bin";
    internal const string Sferum = "tls_clienthello_www_sferum_ru.bin";
    private const string VoiceLow = "19294-19344";
    private const string Voice = VoiceLow + ",50000-50100";
    private const string VoiceExtended = "50101-65535";
    private const string DiscordTls = "2053,2083,2087,2096,8443";
    private const string Game = "49152-65535";
    private const string RobloxNetwork = "128.116.0.0/17";
    private const string LocalNetworks = "--ipset-exclude-ip=0.0.0.0/8,10.0.0.0/8,127.0.0.0/8,169.254.0.0/16," +
        "172.16.0.0/12,192.168.0.0/16,100.64.0.0/10,224.0.0.0/4,::1/128,fc00::/7,fe80::/10,ff00::/8";
    public const int ExceptionLimit = 512;
    // Index in this array is part of persisted "mix-" ids (one base-36 char per part): only ever append.
    private static readonly string[] families =
        ["multisplit", "fake-split", "fake-disorder", "fake-quic", "split-overlap", "fake-ts", "fake-hello", "fake-autottl",
         "seqovl-4pda", "seqovl-alt2", "fakedsplit"];
    // Order in which the auto-tuner tries families: Flowseal's most widely working ones first.
    private static readonly string[] tryOrder =
        ["seqovl-4pda", "seqovl-alt2", "fakedsplit", "multisplit", "fake-split", "fake-disorder", "fake-quic",
         "split-overlap", "fake-ts", "fake-hello", "fake-autottl"];
    private static char Encode(string family) => "0123456789abcdefghijklmnopqrstuvwxyz"[Array.IndexOf(families, family)];
    private static int Decode(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'z' ? c - 'a' + 10 : -1;
    private static readonly BypassTargets[] services =
        [BypassTargets.YouTube, BypassTargets.Discord, BypassTargets.Roblox, BypassTargets.Sites];

    // 120 strategies with their argument lists: built on first use, not at startup.
    private static readonly Lazy<IReadOnlyList<EngineStrategy>> catalog = new(() => Array.AsReadOnly(
        Enumerable.Range(1, (int)All).SelectMany(mask => tryOrder.Select(family => Build((BypassTargets)mask, family))).ToArray()));

    public static IReadOnlyList<EngineStrategy> Catalog => catalog.Value;

    public static EngineStrategy[] For(BypassTargets targets) =>
        Catalog.Where(strategy => strategy.Targets == targets).ToArray();

    public static EngineStrategy? Find(string? id)
    {
        if (id is null || id.Length > 33 + ExceptionLimit) return null;
        int separator = id.IndexOf('~');
        if (separator < 0) return FindBase(id);
        var basis = FindBase(id[..separator]);
        if (basis is null) return null;
        try
        {
            var strategy = WithExceptions(basis, ParseExceptions(id[(separator + 1)..]));
            return strategy.Id == id ? strategy : null;
        }
        catch (FormatException) { return null; }
    }

    private static EngineStrategy? FindBase(string id)
    {
        if (id.Length > 32) return null;
        // Uniform ids are "family-mask"; build just that one instead of materialising the whole catalog.
        int dash = id.LastIndexOf('-');
        if (dash > 0 && Array.IndexOf(families, id[..dash]) >= 0 && int.TryParse(id[(dash + 1)..], out int uniformMask) &&
            uniformMask is >= 1 and <= (int)All)
        {
            var uniform = Build((BypassTargets)uniformMask, id[..dash]);
            if (uniform.Id == id) return uniform;
        }
        var parts = id.Split('-');
        if (parts is not ["mix", var mask, var choices] ||
            !int.TryParse(mask, out int raw) || raw is < 1 or > (int)All) return null;
        var targets = (BypassTargets)raw;
        var selected = services.Where(service => targets.HasFlag(service)).ToArray();
        if (choices.Length != selected.Length || choices.Any(value => Decode(value) is var d && (d < 0 || d >= families.Length)))
            return null;
        var result = Compose(targets, selected.Select((target, i) => Build(target, families[Decode(choices[i])])).ToArray());
        return result.Id == id ? result : null;
    }

    public static string[] ParseExceptions(string text)
    {
        if (text.Length > 1024) throw new FormatException("Список исключений слишком длинный.");
        var domains = text.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(domain => domain.TrimEnd('.').ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (domains.Length > 16 || domains.Any(domain => domain.Length > 253 || !domain.Contains('.') ||
            !domain.Any(char.IsAsciiLetter) ||
            domain.Split('.').Any(label => label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-') ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))))
            throw new FormatException("Укажите до 16 доменов латиницей, без URL, портов и звёздочек.");
        if (string.Join(',', domains).Length > ExceptionLimit)
            throw new FormatException("Список исключений длиннее 512 символов.");
        return domains;
    }

    public static EngineStrategy WithExceptions(EngineStrategy basis, string[] exceptions)
    {
        if (exceptions.Length == 0) return basis;
        var domains = ParseExceptions(string.Join(',', exceptions));
        if (domains.Length == 0) return basis;
        string list = string.Join(',', domains);
        var args = basis.Arguments.SelectMany(arg => arg.StartsWith("--hostlist-domains=", StringComparison.Ordinal)
            ? new[] { arg, "--hostlist-exclude-domains=" + list } : [arg]).ToArray();
        return basis with { Id = basis.Id + "~" + list, Arguments = Array.AsReadOnly(args), DomainExceptions = domains };
    }

    internal static IEnumerable<EngineStrategy> Variants(EngineStrategy current, BypassTargets target)
    {
        var selected = services.Where(service => current.Targets.HasFlag(service)).ToArray();
        int index = Array.IndexOf(selected, target);
        if (index < 0 || selected.Length < 2) yield break;
        string basis = current.Id.Split('~', 2)[0];
        var parts = selected.Select((service, i) => Build(service, basis.StartsWith("mix-", StringComparison.Ordinal)
            ? families[Decode(basis[(basis.LastIndexOf('-') + 1 + i)])] : current.Family)).ToArray();
        foreach (string family in tryOrder)
        {
            if (family == parts[index].Family) continue;
            var variant = (EngineStrategy[])parts.Clone();
            variant[index] = Build(target, family);
            yield return WithExceptions(Compose(current.Targets, variant), current.DomainExceptions);
        }
    }

    private static EngineStrategy Compose(BypassTargets targets, EngineStrategy[] parts)
    {
        if (parts.All(part => part.Family == parts[0].Family)) return Build(targets, parts[0].Family);
        var args = Capture(targets);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) args.Add("--new");
            args.AddRange(parts[i].Arguments.Skip(2));
        }
        string id = $"mix-{(int)targets}-{string.Concat(parts.Select(part => Encode(part.Family)))}";
        return new(id, EngineManager.WinwsVersion, args.AsReadOnly(),
            Array.AsReadOnly(parts.SelectMany(part => part.RequiredFiles).Distinct().ToArray()),
            "Раздельные правила для сервисов", "Голос и игровые соединения требуют проверки в приложениях.")
        { Family = "Смешанный", Targets = targets };
    }

    private static List<string> Capture(BypassTargets targets)
    {
        bool discord = targets.HasFlag(BypassTargets.Discord);
        bool games = targets.HasFlag(BypassTargets.Roblox);
        // Roblox's capture already includes the high Discord ports.
        string voiceCapture = discord ? "," + VoiceLow + (games ? "" : ",50000-65535") : "";
        return ["--wf-tcp=80,443" + (discord ? "," + DiscordTls : "") +
            (games ? "," + Game : ""), "--wf-udp=443" + voiceCapture + (games ? "," + Game : "")];
    }

    private static EngineStrategy Build(BypassTargets targets, string family)
    {
        bool youtube = targets.HasFlag(BypassTargets.YouTube);
        bool discord = targets.HasFlag(BypassTargets.Discord);
        bool games = targets.HasFlag(BypassTargets.Roblox);
        bool sites = targets.HasFlag(BypassTargets.Sites);
        List<string> hosts = [];
        if (youtube) hosts.Add("youtube.com,youtu.be,googlevideo.com,ytimg.com,youtubei.googleapis.com," +
            "youtube.googleapis.com,youtube-nocookie.com,youtubeembeddedplayer.googleapis.com,youtubekids.com," +
            "yt3.ggpht.com,yt4.ggpht.com,ggpht.com,yt3.googleusercontent.com,jnn-pa.googleapis.com,ytimg.l.google.com," +
            "wide-youtube.l.google.com,youtube-ui.l.google.com,yt-video-upload.l.google.com");
        if (discord) hosts.Add("discord.com,discord.gg,discord.media,discordapp.com,discordapp.net,discordcdn.com," +
            "dis.gd,discord.app,discord.co,discord.gift,discord.gifts,discord-activities.com,discordactivities.com," +
            "discord-attachments-uploads-prd.storage.googleapis.com,discordsays.com,discordstatus.com,discord.design," +
            "discord.dev,discord.new,discord.store,discord.status,discordmerch.com,discordpartygames.com,discordsez.com");
        if (games) hosts.Add("roblox.com,robloxlabs.com");
        if (sites) hosts.Add("t.me,telegram.org");
        string domains = "--hostlist-domains=" + string.Join(",", hosts);
        var args = Capture(targets);
        List<string> files = [];
        bool fakeTls = family is "fake-split" or "fake-disorder" or "fake-ts" or "fake-hello" or "fake-autottl";
        bool extraQuic = family is "fake-disorder" or "fake-quic";
        string split = family == "fake-disorder" ? "multidisorder" : "multisplit";
        string[] tls = family switch
        {
            "seqovl-4pda" => ["--dpi-desync=multisplit", "--dpi-desync-split-seqovl=568", "--dpi-desync-split-pos=1",
                "--dpi-desync-split-seqovl-pattern=" + Tls4pda],
            "seqovl-alt2" => ["--dpi-desync=multisplit", "--dpi-desync-split-seqovl=652", "--dpi-desync-split-pos=2",
                "--dpi-desync-split-seqovl-pattern=" + FakeTls],
            "fakedsplit" => ["--dpi-desync=fake,fakedsplit", "--dpi-desync-repeats=6", "--dpi-desync-fooling=ts",
                "--dpi-desync-fakedsplit-pattern=0x00", "--dpi-desync-fake-tls=" + Stun,
                "--dpi-desync-fake-tls=" + FakeTls, "--dpi-desync-fake-http=" + Sferum],
            "split-overlap" => ["--dpi-desync=multisplit", "--dpi-desync-split-pos=1",
                "--dpi-desync-split-seqovl=681", "--dpi-desync-split-seqovl-pattern=" + FakeTls],
            "fake-hello" => ["--dpi-desync=fake,multidisorder", "--dpi-desync-split-pos=1,midsld",
                "--dpi-desync-fooling=badseq", "--dpi-desync-fake-tls=!", "--dpi-desync-fake-tls=" + FakeTls,
                "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com"],
            "fake-autottl" => ["--dpi-desync=fake,multisplit", "--dpi-desync-split-pos=1,midsld",
                "--dpi-desync-fooling=badseq", "--dpi-desync-autottl=-1:3-20", "--dpi-desync-fake-tls=" + FakeTls],
            _ when fakeTls => [$"--dpi-desync=fake,{split}", "--dpi-desync-split-pos=1,midsld",
                "--dpi-desync-fooling=" + (family == "fake-ts" ? "ts" : "badseq"), "--dpi-desync-fake-tls=" + FakeTls],
            _ => [$"--dpi-desync={split}", "--dpi-desync-split-pos=1,midsld"]
        };
        if (fakeTls || family is "split-overlap" or "seqovl-alt2" or "fakedsplit" or "seqovl-4pda") files.Add(FakeTls);
        if (family == "seqovl-4pda") files.Add(Tls4pda);
        if (family == "fakedsplit") files.AddRange([Stun, Sferum]);
        // Flowseal sends Google/YouTube TLS through a dedicated rule with a zeroed IP ID and the Google ClientHello pattern.
        string[] google = family switch
        {
            "seqovl-4pda" => ["--ip-id=zero", "--dpi-desync=multisplit", "--dpi-desync-split-seqovl=681",
                "--dpi-desync-split-pos=1", "--dpi-desync-split-seqovl-pattern=" + FakeTls],
            "seqovl-alt2" => ["--ip-id=zero", ..tls],
            "fakedsplit" => ["--ip-id=zero", "--dpi-desync=fake,fakedsplit", "--dpi-desync-repeats=6",
                "--dpi-desync-fooling=ts", "--dpi-desync-fakedsplit-pattern=0x00", "--dpi-desync-fake-tls=" + FakeTls],
            _ => []
        };
        if (discord)
        {
            // Flowseal: the same ACTIVE_DISCORD_UDP.bin fake for both Discord voice and STUN.
            args.AddRange(["--filter-udp=" + Voice, "--filter-l7=discord,stun", "--dpi-desync=fake",
                "--dpi-desync-fake-discord=" + DiscordUdp, "--dpi-desync-fake-stun=" + DiscordUdp,
                "--dpi-desync-repeats=6", "--new"]);
            // Discord's voice server provides the UDP port. Extend IP discovery only because STUN is shared.
            args.AddRange(["--filter-udp=" + VoiceExtended, "--filter-l7=discord", "--dpi-desync=fake",
                "--dpi-desync-fake-discord=" + DiscordUdp, "--dpi-desync-repeats=6", "--new"]);
            args.AddRange(["--filter-tcp=" + DiscordTls, "--hostlist-domains=discord.media",
                ..(google.Length != 0 ? google.Skip(1) : tls), "--new"]);
            files.Add(DiscordUdp);
        }
        args.AddRange(["--filter-udp=443", domains, "--filter-l7=quic", "--dpi-desync=fake",
            "--dpi-desync-fake-quic=" + Quic, "--dpi-desync-repeats=" + (extraQuic ? "11" : "6"), "--new"]);
        files.Add(Quic);
        List<string> googleRule = youtube && google.Length != 0 ?
            ["--filter-tcp=443", "--hostlist-domains=" + hosts[0], .. google, "--new"] : [];
        args.AddRange(["--filter-tcp=80", domains, "--dpi-desync=multisplit", "--dpi-desync-split-pos=method+2", "--new",
            ..googleRule,
            "--filter-tcp=443", domains, ..tls]);
        if (games)
        {
            // Restrict this experimental rule to the verified Roblox IPv4 allocation.
            const string roblox = "--ipset-ip=" + RobloxNetwork;
            args.AddRange(["--new", "--filter-tcp=" + Game, roblox, "--dpi-desync=multisplit",
                "--dpi-desync-any-protocol=1", "--dpi-desync-cutoff=n3", "--dpi-desync-split-pos=1",
                "--new", "--filter-udp=" + Game, roblox, "--dpi-desync=fake", "--dpi-desync-any-protocol=1",
                "--dpi-desync-fake-unknown-udp=" + Quic, "--dpi-desync-repeats=12", "--dpi-desync-cutoff=n2"]);
        }
        // Give every per-flow rule the same destination safety boundary.
        var guarded = args.SelectMany(arg => arg.StartsWith("--filter-tcp=", StringComparison.Ordinal) ||
            arg.StartsWith("--filter-udp=", StringComparison.Ordinal)
                ? new[] { arg, arg == "--filter-udp=" + VoiceExtended ? LocalNetworks + "," + RobloxNetwork : LocalNetworks }
                : [arg]).ToArray();
        return new($"{family}-{(int)targets}", EngineManager.WinwsVersion, Array.AsReadOnly(guarded), files.AsReadOnly(),
            "HTTP, TLS, QUIC" + (discord ? ", Discord UDP" : "") + (games ? ", Roblox TCP/UDP IPv4" : ""),
            games ? "Игровой режим Roblox экспериментальный. Проверьте вход в игру вручную." :
                "Голос Discord и воспроизведение видео проверяются отдельно.")
        { Family = family, Targets = targets };
    }
}
