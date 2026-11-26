using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ronet.Network;

namespace ronet111;

/// <summary>
/// Отчёт для поддержки: только обычный текст. Приложение само собирает его из своих данных и чистит,
/// поэтому в него нельзя подсунуть исполняемое содержимое: управляющие символы и скрытые знаки убираются,
/// длина строк и общий размер ограничены, личные данные (имя пользователя, компьютера, IP) скрываются.
/// </summary>
internal static partial class SupportReport
{
    internal const int MaxBytes = 128 * 1024;
    internal const int MaxLine = 1200;
    internal static readonly TimeSpan RetainedDetailAge = TimeSpan.FromMinutes(15);

    internal const string YouTubePlayback = "YouTube · устойчивое воспроизведение";
    internal const string RobloxPlayer = "Roblox · игровой клиент";
    internal const string DiscordLogin = "Discord · авторизация и соединение приложения";
    internal const string DiscordVoice = "Discord · голос";

    internal sealed record DiagnosticContext(string NetworkSignature, string? StrategyId);
    internal sealed record CheckRun(ProbeResult[] Results, DiagnosticContext Context,
        DateTimeOffset CompletedAt, bool Background);
    internal sealed record ReportedCheck(ProbeResult Result, bool Background);

    internal static bool IsManualCheck(ProbeResult result) =>
        result.Scenario is YouTubePlayback or RobloxPlayer or DiscordLogin or DiscordVoice;

    internal static (ReportedCheck[] Current, ReportedCheck[] Expired) SelectChecks(CheckRun? latest, CheckRun? detailed,
        CheckRun? video, DateTimeOffset now)
    {
        if (latest is null) return ([], []);
        var current = latest.Results.Where(result => !IsManualCheck(result))
            .Select(result => new ReportedCheck(result, latest.Background)).ToList();
        var expired = new List<ReportedCheck>();

        // Runs without a video URL can only report a skipped media check.
        if (video?.Context == latest.Context &&
            video.Results.FirstOrDefault(result => result.Scenario == Diagnostics.YouTubeMedia) is { } media)
        {
            int index = IndexOf(media);
            bool latestIsVideo = ReferenceEquals(latest, video);
            if (latestIsVideo || index < 0 || current[index].Result.Unmeasured)
            {
                var check = new ReportedCheck(media, video.Background);
                if (IsExpired(media))
                {
                    if (latestIsVideo && index >= 0) current.RemoveAt(index);
                    expired.Add(check);
                }
                else if (index >= 0) current[index] = check;
                else current.Add(check);
            }
        }

        if (latest.Background && detailed?.Context == latest.Context)
        {
            foreach (var detail in detailed.Results.Where(result => result.Scenario != Diagnostics.YouTubeMedia && !IsManualCheck(result)))
            {
                if (IndexOf(detail) >= 0) continue;
                var check = new ReportedCheck(detail, Background: false);
                if (IsExpired(detail)) expired.Add(check);
                else current.Add(check);
            }
        }
        return ([.. current], [.. expired]);

        int IndexOf(ProbeResult result) =>
            current.FindIndex(check => check.Result.Scenario == result.Scenario && check.Result.Route == result.Route);

        bool IsExpired(ProbeResult result) => now - result.MeasuredAt > RetainedDetailAge;
    }

    internal static (int Passed, int Failed, int Unmeasured) CountChecks(ReportedCheck[] checks)
    {
        int passed = checks.Count(check => check.Result.Passed);
        int unmeasured = checks.Count(check => check.Result.Unmeasured);
        return (passed, checks.Length - passed - unmeasured, unmeasured);
    }

    [GeneratedRegex(@"\b(\d{1,3}\.\d{1,3}\.\d{1,3})\.\d{1,3}\b")]
    private static partial Regex Ipv4();

    private static readonly Regex Ipv6Candidate =
        new(@"[0-9A-Fa-f]*:[0-9A-Fa-f:.]*(?:%[\p{L}\p{N}_.~-]+)?", RegexOptions.NonBacktracking);

    [GeneratedRegex(@"(?i)([a-z]:[\\/](?:Users|Documents and Settings)[\\/])[^\\/\r\n""<>]+")]
    private static partial Regex UserDirectory();

    [GeneratedRegex(@"(?i)(\b(?:secret|password|passwd|token|access_token|api_key|apikey)[""']?\s*[=:]\s*)(?:""[^""]*(?:""|$)|'[^']*(?:'|$)|[^\s&;""'<>]+)")]
    private static partial Regex SecretValue();

    [GeneratedRegex(@"(?i)(\b(?:Bearer|Basic)\s+)[A-Za-z0-9+/=_\-.]+")]
    private static partial Regex AuthorizationValue();

    [GeneratedRegex(@"(?i)(\b(?:user(?:name)?|пользователь)\s*[=:]\s*)([^\s;,]+)")]
    private static partial Regex LabeledUser();

    /// <summary>Собирает итоговый текст: заголовок, разделы, контрольная сумма в конце.</summary>
    internal static string Build(IEnumerable<(string Title, IEnumerable<string> Lines)> sections)
    {
        const string truncated = "\n[отчёт обрезан по размеру]\n";
        const string checksum = "\nКонтрольная сумма: ";
        int available = MaxBytes - Encoding.UTF8.GetByteCount(truncated + checksum) - 17;
        var body = new StringBuilder();
        Append("SV FIXER PC, отчёт для поддержки\n");
        foreach (var (title, lines) in sections)
        {
            if (!Append("\n== " + Clean(title) + " ==\n")) break;
            bool hasContent = false;
            foreach (string line in lines)
            {
                foreach (string part in line.Split('\n'))
                {
                    string clean = Clean(part);
                    if (clean.Length == 0) continue;
                    if (!Append(clean + "\n")) goto Finish;
                    hasContent = true;
                }
            }
            if (!hasContent && !Append("Нет данных.\n")) break;
        }

    Finish:
        string text = body.ToString();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        return text + checksum + hash + "\n";

        bool Append(string line)
        {
            int bytes = Encoding.UTF8.GetByteCount(line);
            if (bytes > available)
            {
                body.Append(truncated);
                return false;
            }
            available -= bytes;
            body.Append(line);
            return true;
        }
    }

    /// <summary>Одна строка без управляющих и скрытых символов, без личных данных, не длиннее MaxLine.</summary>
    internal static string Clean(string value, int limit = MaxLine) =>
        Clean(value, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.UserName, Environment.MachineName, limit);

    internal static string Clean(string value, string profile, string user, string machine, int limit = MaxLine)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c == '\t') builder.Append(' ');
            else if (char.IsControl(c) || IsHidden(c)) continue;
            else builder.Append(c);
        }
        string text = builder.ToString().Trim();
        if (profile.Length > 3)
        {
            string path = Regex.Escape(profile.TrimEnd('\\', '/')).Replace(@"\\", @"[\\/]");
            text = Regex.Replace(text, path + @"(?=[\\/\s""'<>]|$)", "%USERPROFILE%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        text = UserDirectory().Replace(text, "$1<пользователь>");
        text = AuthorizationValue().Replace(text, "$1<скрыто>");
        text = SecretValue().Replace(text, "$1<скрыто>");
        text = LabeledUser().Replace(text, match => match.Groups[2].Value.Equals(user, StringComparison.OrdinalIgnoreCase)
            ? match.Groups[1].Value + "<пользователь>" : match.Value);
        text = RedactIpv6(text);
        text = Hide(text, user, "<пользователь>");
        text = Hide(text, machine, "<компьютер>");
        text = Ipv4().Replace(text, match => Shown(match.Value) ? match.Value : match.Groups[1].Value + ".x");
        return LimitLine(text, limit);
    }

    internal static string LimitLine(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit <= 0) return "";
        int end = limit - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

    // Локальные адреса и известные публичные DNS ничего не говорят о человеке, а для разбора нужны целиком.
    private static readonly HashSet<string> PublicDns =
        ["1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112", "77.88.8.8", "77.88.8.1"];

    private static readonly HashSet<IPAddress> PublicDnsV6 =
        [IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("2606:4700:4700::1001"),
            IPAddress.Parse("2001:4860:4860::8888"), IPAddress.Parse("2001:4860:4860::8844"),
            IPAddress.Parse("2620:fe::fe"), IPAddress.Parse("2620:fe::9")];

    private static string RedactIpv6(string text) => Ipv6Candidate.Replace(text, match =>
    {
        ReadOnlySpan<char> token = match.ValueSpan;
        int end = match.Index + token.Length;
        if (end < text.Length && IsWordCharacter(text[end])) return match.Value;

        // Сохраняем двоеточие подписи «DNS:адрес» и точки в конце предложения.
        int start = match.Index > 0 && IsWordCharacter(text[match.Index - 1]) ? token.IndexOf(':') + 1 : 0;
        ReadOnlySpan<char> trimmed = token.TrimEnd('.');
        ReadOnlySpan<char> literal = trimmed[start..];
        int scope = literal.IndexOf('%');
        if (scope >= 0) literal = literal[..scope];

        // 45 символов хватает для IPv6 с IPv4 в конце. Парсер отличает адреса от времени и MAC.
        if (literal.Length > 45 || literal.IndexOf(':') == literal.LastIndexOf(':') ||
            !IPAddress.TryParse(literal, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
            return match.Value;

        // Даже локальный IPv6 может раскрывать идентификатор устройства. Оставляем только общие адреса.
        bool shown = address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any) ||
            PublicDnsV6.Contains(address) || (address.IsIPv4MappedToIPv6 && Shown(address.MapToIPv4().ToString()));
        ReadOnlySpan<char> replacement = shown ? literal : "<IPv6 скрыт>";
        return string.Concat(token[..start], replacement, token[trimmed.Length..]);
    });

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';

    private static bool Shown(string address)
    {
        if (PublicDns.Contains(address)) return true;
        var parts = address.Split('.').Select(part => int.TryParse(part, out int value) ? value : -1).ToArray();
        return parts[0] is 127 or 10 || (parts[0] == 192 && parts[1] == 168) ||
            (parts[0] == 172 && parts[1] is >= 16 and <= 31) || (parts[0] == 169 && parts[1] == 254);
    }

    private static string Hide(string text, string secret, string replacement) =>
        secret.Length < 3 ? text :
            Regex.Replace(text, @"(?<![\p{L}\p{N}_-])" + Regex.Escape(secret) + @"(?![\p{L}\p{N}_-])",
                replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Невидимые знаки и переключатели направления текста, которыми можно подменить вид строки.
    private static bool IsHidden(char c) =>
        c is '​' or '‌' or '‍' or '‎' or '‏' or '⁠' or '﻿' or '­' ||
        c is >= '‪' and <= '‮' || c is >= '⁦' and <= '⁩';
}
