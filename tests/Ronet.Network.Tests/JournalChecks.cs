using System.Security.Cryptography;
using System.Text;
using ronet111;
using Ronet.Network;

internal static class JournalChecks
{
    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "sv-fixer-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "journal.log");
        string previous = path + ".previous";
        DateTimeOffset time = new(2026, 11, 14, 1, 2, 3, TimeSpan.Zero);
        var first = new DiagnosticJournal(path, "first", () => time);
        var second = new DiagnosticJournal(path, "second", () => time.AddMinutes(1));
        try
        {
            string[] written = first.Append("запуск\r\n\nсекреты token=abc123");
            second.Append("остановка");
            string[] loaded = second.Load();
            Check(written.Length == 2 && loaded.Length == 3 && loaded[0].Contains("[first] запуск") &&
                loaded[^1].Contains("[second] остановка") && !File.ReadAllText(path).Contains("abc123"),
                "Journal must preserve the previous session and redact before saving.");

            string longMessage = new string('я', SupportReport.MaxLine * 2);
            string[] limited = second.Append(longMessage);
            Check(limited[0].Length == SupportReport.MaxLine && second.Load()[^1] == limited[0],
                "Timestamps and session markers must fit inside the same line limit used when restoring history.");
            Check(first.Clear() && !File.Exists(path) && !File.Exists(previous), "Clearing must delete both segments.");
            Parallel.For(0, 32, i => first.Append($"параллельное событие {i}"));
            Check(first.Load().Length == 32, "Concurrent appends on one journal must preserve complete entries.");

            for (int i = 0; i < 6; i++)
                second.Append(string.Join('\n', Enumerable.Range(0, 100).Select(n => $"{i:D2}-{n:D2} " + new string('a', 950))));
            Check(new FileInfo(path).Length <= DiagnosticJournal.MaxFileBytes &&
                new FileInfo(previous).Length <= DiagnosticJournal.MaxFileBytes &&
                second.Load().Length <= DiagnosticJournal.DisplayLimit && second.Load()[^1].Contains("05-99"),
                "Rotation must retain only two bounded files and show the newest events.");
            Check(second.Clear() && second.Load().Length == 0, "Clearing a rotated journal must remove all history.");

            string oversized = new string('я', DiagnosticJournal.MaxFileBytes) + "\nцелая запись без конца";
            File.WriteAllText(path, oversized);
            File.WriteAllText(previous, oversized);
            Check(second.Load().Length == 2, "Tail reads must discard the cut prefix and preserve complete text.");
            second.Append("новое событие");
            Check(new FileInfo(path).Length <= DiagnosticJournal.MaxFileBytes &&
                new FileInfo(previous).Length <= DiagnosticJournal.MaxFileBytes &&
                second.Load()[^1].Contains("новое событие"), "Appending must repair oversized segments and separate an incomplete line.");

            string blocked = Path.Combine(directory, "not-a-folder");
            File.WriteAllText(blocked, "fixture");
            var failed = new DiagnosticJournal(Path.Combine(blocked, "journal.log"));
            Check(failed.Append("ошибка хранения", out string? storageError).Length == 1 && storageError is not null,
                "A storage failure must leave a displayable entry and surface the error.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
        CheckPrivacyAndReport();
        CheckDiagnosticReport();
    }

    private static void CheckPrivacyAndReport()
    {
        const string raw = """username=x C:\Users\x\Vendor Tool\winws.exe D:/Profiles/x/Other/config.json C:\Users\another\Vendor\GoodbyeDPI.exe token="test secret" Bearer abc.123 secret=hidden api_key='example key'""";
        string clean = SupportReport.Clean(raw, @"D:\Profiles\x", "x", "workstation");
        Check(clean.Contains(@"C:\Users\<пользователь>\Vendor Tool\winws.exe") &&
            clean.Contains("%USERPROFILE%/Other/config.json") && clean.Contains(@"C:\Users\<пользователь>\Vendor\GoodbyeDPI.exe") &&
            !clean.Contains("username=x") && !clean.Contains("test secret") && !clean.Contains("abc.123") &&
            !clean.Contains("secret=hidden") && !clean.Contains("example key"), "Paths, short account names and secrets must be redacted selectively.");
        Check(!SupportReport.Clean("""token="a truncated secret""").Contains("truncated secret"),
            "A quoted credential cut off by a log source must still be hidden.");
        const string ipv6 = "Шлюзы:2001:db8:1234:5678:9abc:def0:123:4567, [2001:db8::2]:443;" +
            "fe80::deaf:beef%12, fd12::2%Ethernet_2, ::ffff:198.51.100.42, [2001:db8::3%25eth0].";
        Check(SupportReport.Clean(ipv6, "", "", "") == "Шлюзы:<IPv6 скрыт>, [<IPv6 скрыт>]:443;" +
            "<IPv6 скрыт>, <IPv6 скрыт>, <IPv6 скрыт>, [<IPv6 скрыт>].",
            "IPv6 redaction must remove full, compressed, mapped and scoped addresses while keeping delimiters.");
        const string diagnostic = "2026-11-14 01:02:03.123 +02:00, aa:bb:cc:dd:ee:ff, HTTP:443, " +
            "::1, 2606:4700:4700:0:0:0:0:1111, 2620:FE::FE, 8.8.8.8, 192.168.1.1";
        Check(SupportReport.Clean(diagnostic, "", "", "") == diagnostic,
            "Timestamps, MAC addresses, loopback, known DNS resolvers and local IPv4 must remain readable.");
        Check(SupportReport.Build([("DNS", new[] { "NRPT: 2001:db8::4." })]).Contains("<IPv6 скрыт>."),
            "The report must redact IPv6 addresses immediately before sentence punctuation.");
        Check(SupportReport.Build([("Проверки", new[] { "", "\t" })]).Contains("== Проверки ==\nНет данных."),
            "A section with no displayable content must say so.");
        string line = new string('я', SupportReport.MaxLine - 2) + "🙂закрытие";
        string limited = SupportReport.Clean(line);
        Check(limited.EndsWith('…') && !limited.Any(char.IsSurrogate), "Truncation must not leave half a surrogate pair.");
        string report = SupportReport.Build([("Журнал", Enumerable.Repeat(line, 250))]);
        const string marker = "\nКонтрольная сумма: ";
        int footer = report.LastIndexOf(marker, StringComparison.Ordinal);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(report[..footer])))[..16].ToLowerInvariant();
        Check(Encoding.UTF8.GetByteCount(report) <= SupportReport.MaxBytes && !report.Contains('�') &&
            report.Contains("[отчёт обрезан по размеру]") && report.EndsWith(marker + hash + "\n", StringComparison.Ordinal),
            "UTF-8 report limits must include the footer and preserve a valid checksum.");
    }

    private static void CheckDiagnosticReport()
    {
        var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        const string route = "Маршрут Windows";
        const string tls = "YouTube · TLS 1.2";
        var site = new ProbeResult(Diagnostics.YouTubeSite, route, ProbeStage.Complete, Failure.None,
            TimeSpan.FromMilliseconds(42), now, "Страница подтверждена.");
        var media = site with { Scenario = Diagnostics.YouTubeMedia, Stage = ProbeStage.Transfer,
            Failure = Failure.Timeout, MeasuredAt = now.AddMinutes(-5), Reason = "Поток остановился." };
        var tlsResult = site with { Scenario = tls, MeasuredAt = now.AddMinutes(-5) };
        var skippedMedia = Diagnostics.Unchecked(Diagnostics.YouTubeMedia, route, "Нужна ссылка.");
        var unavailableQuic = Diagnostics.Unchecked(Diagnostics.YouTubeQuic, route, "QUIC не поддерживается.");
        var context = new SupportReport.DiagnosticContext("wi-fi", "strategy");
        var detailed = new SupportReport.CheckRun([site with { Stage = ProbeStage.Tls, Failure = Failure.Timeout }, media, tlsResult],
            context, now.AddMinutes(-5), Background: false);
        var background = new SupportReport.CheckRun([site, skippedMedia, unavailableQuic,
            site with { Scenario = SupportReport.YouTubePlayback }, site with { Scenario = SupportReport.RobloxPlayer },
            site with { Scenario = SupportReport.DiscordLogin }, site with { Scenario = SupportReport.DiscordVoice }],
            context, now, Background: true);

        var selected = SupportReport.SelectChecks(background, detailed, detailed, now);
        Check(SupportReport.CountChecks(selected.Current) == (2, 1, 1) && selected.Expired.Length == 0 &&
            selected.Current.Any(check => check is { Background: true, Result: var result } && result == site) &&
            selected.Current.Any(check => check is { Background: false, Result: var result } && result == media),
            "Use the latest overlapping check, retain actual detailed measurements and exclude manual scenarios from automatic totals.");

        var expired = SupportReport.SelectChecks(background, detailed, detailed, now.AddMinutes(11));
        Check(SupportReport.CountChecks(expired.Current) == (1, 0, 2) &&
            expired.Expired.Select(check => check.Result).SequenceEqual([media, tlsResult]) &&
            expired.Current.Any(check => check.Result == skippedMedia),
            "Expired detail must keep its original timestamp outside the current counts and restore the background media status.");
        var noVideo = SupportReport.SelectChecks(background, detailed, null, now);
        Check(noVideo.Current.Any(check => check.Result == skippedMedia) &&
            !noVideo.Current.Any(check => check.Result == media),
            "Only a detailed run with a video URL can replace a skipped background media check.");
        var detailedOnOtherRoute = detailed with { Context = context with { NetworkSignature = "ethernet" } };
        var detailedWithOtherStrategy = detailed with { Context = context with { StrategyId = null } };
        var otherRoute = SupportReport.SelectChecks(background, detailedOnOtherRoute, detailedOnOtherRoute, now);
        var otherStrategy = SupportReport.SelectChecks(background, detailedWithOtherStrategy, detailedWithOtherStrategy, now);
        Check(otherRoute.Current.All(check => check.Background) && otherStrategy.Current.All(check => check.Background),
            "Detailed data from a different network or engine strategy must stay out of current checks.");
        var reset = SupportReport.SelectChecks(null, detailed, detailed, now);
        Check(SupportReport.CountChecks(reset.Current) == (0, 0, 0) && reset.Expired.Length == 0,
            "The report must not promote detailed results when there is no completed run in the current context.");

        var latestTls = tlsResult with { MeasuredAt = now };
        var foregroundWithoutVideo = new SupportReport.CheckRun([site, skippedMedia, latestTls], context, now, Background: false);
        var foregroundReport = SupportReport.SelectChecks(foregroundWithoutVideo, foregroundWithoutVideo, detailed, now);
        var backgroundReport = SupportReport.SelectChecks(background, foregroundWithoutVideo, detailed, now.AddMinutes(1));
        Check(foregroundReport.Current.Any(check => check.Result == media) &&
            backgroundReport.Current.Any(check => check.Result == media) &&
            backgroundReport.Current.Any(check => check.Result == latestTls),
            "The original explicit media attempt must survive foreground runs without a URL and later background checks.");
        var mediaExpired = SupportReport.SelectChecks(background, foregroundWithoutVideo, detailed, now.AddMinutes(11));
        Check(mediaExpired.Expired.Select(check => check.Result).SequenceEqual([media]) &&
            mediaExpired.Current.Any(check => check.Result == skippedMedia) &&
            mediaExpired.Current.Any(check => check.Result == latestTls),
            "The retained media timestamp must expire independently of more recent detailed checks.");
        var explicitExpired = SupportReport.SelectChecks(detailed, detailed, detailed, now.AddMinutes(11));
        Check(explicitExpired.Expired.Any(check => check.Result == media) &&
            explicitExpired.Current.All(check => check.Result.Scenario != Diagnostics.YouTubeMedia),
            "An old explicit media attempt must age out even when no newer check was completed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
