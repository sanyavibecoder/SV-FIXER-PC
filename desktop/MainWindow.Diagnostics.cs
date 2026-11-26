using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Ronet.Network;

namespace ronet111;

public partial class MainWindow
{
    private const string YouTubePlayback = "Видео на YouTube";
    private static readonly ManualScenario[] ManualScenarios =
    [
        new(YouTubePlayback, "Включи любое видео в браузере на пару минут и перемотай его.", SupportReport.YouTubePlayback),
        new("Игра в Roblox", "Зайди в любую игру через Roblox Player.", SupportReport.RobloxPlayer),
        new("Вход в Discord", "Открой Discord и список каналов.", SupportReport.DiscordLogin),
        new("Голос в Discord", "Зайди в голосовой канал и проверь, что тебя слышно и ты слышишь.", SupportReport.DiscordVoice),
        new("Telegram", "Открой Telegram и пролистай пару чатов.")
    ];

    private ProbeResult[] results = [];
    private SupportReport.ReportedCheck[] previousReportChecks = [];
    private SupportReport.CheckRun? latestReportRun;
    private SupportReport.CheckRun? backgroundReportRun;
    private SupportReport.CheckRun? detailedReportRun;
    private SupportReport.CheckRun? videoReportRun;
    private CheckLog? lastBackgroundCheck;
    private readonly Dictionary<string, ManualResult> manualResults = [];

    private void InitializeDiagnostics()
    {
        ManualChoice.ItemsSource = ManualScenarios;
        ManualChoice.SelectedIndex = 0;
    }

    // Report failed probes and name the features they checked.
    private (string? Title, string Detail) SummarizeFailures()
    {
        var failures = results.Where(result => !result.Unmeasured && !result.Passed && !IsControlCheck(result)).ToArray();
        if (failures.Length == 0) return (null, "");
        var groups = failures.GroupBy(result => ServiceOf(result.Scenario)).ToArray();
        string label = failures.Length == 1 ? "Сбой проверки " : "Сбои проверок ";
        string title = groups.Length switch
        {
            1 => label + groups[0].Key,
            2 => label + groups[0].Key + ", " + groups[1].Key,
            _ => $"{label}{groups[0].Key} и ещё {groups.Length - 1}"
        };
        var detail = groups.Select(group => group.Key + ": " + string.Join(", ", group
            .GroupBy(result => PartName(result.Scenario) + " (" + ReasonName(result.Failure) + ")")
            .Select(part => part.Key).Distinct())).ToArray();
        return (title, string.Join("; ", detail) + ".");
    }

    private static string ServiceOf(string scenario)
    {
        int at = scenario.IndexOf(" · ", StringComparison.Ordinal);
        return at > 0 ? scenario[..at] : scenario;
    }

    private static string PartName(string scenario)
    {
        string part = scenario.IndexOf(" · ", StringComparison.Ordinal) is var at and >= 0 ? scenario[(at + 3)..] : scenario;
        return scenario switch
        {
            Diagnostics.RobloxAssets => "картинки и иконки",
            Diagnostics.RobloxApi => "API картинок",
            Diagnostics.DiscordGateway => "Gateway API (HTTPS)",
            Diagnostics.YouTubeMedia => "фрагмент видео по TCP",
            Diagnostics.YouTubeQuic => "сайт по HTTP/3",
            _ => part switch
            {
                "медиаданные" => "видео",
                "страница видео" => "страница видео",
                "голос" => "голос",
                _ => part
            }
        };
    }

    private static string ReasonName(Failure failure) => failure switch
    {
        Failure.NoNetwork => "нет сети",
        Failure.Dns => "ошибка DNS",
        Failure.Timeout => "таймаут",
        Failure.Refused => "соединение сброшено",
        Failure.Certificate => "ошибка сертификата",
        Failure.Tls => "ошибка TLS",
        Failure.Http => "ошибка HTTP",
        Failure.Content => "неверный ответ",
        _ => "сбой"
    };

    private static bool IsControlCheck(ProbeResult result) =>
        result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal);

    private static string SummarizeChecks(ProbeResult[] measured)
    {
        var services = measured.Where(result => !IsControlCheck(result)).ToArray();
        var failed = services.Where(result => !result.Passed && !result.Unmeasured)
            .Select(result => ServiceOf(result.Scenario)).Distinct().ToArray();
        string outcome = failed.Length > 0 ? $"Сбой проверки сервисов ({string.Join(", ", failed)})." :
            services.Any(result => result.Passed) ? "Измеренные проверки прошли." :
            "Доступность сервисов не измерена.";
        var controls = measured.Where(result => IsControlCheck(result) && !result.Passed && !result.Unmeasured)
            .Select(result => PartName(result.Scenario)).ToArray();
        string summary = "Проверка завершена. " + outcome;
        if (controls.Length > 0) summary += $" Сбой контроля сети ({string.Join(", ", controls)}).";
        if (services.Any(result => result.Scenario == Diagnostics.YouTubeMedia && result.Unmeasured))
            summary += " Загрузка фрагмента видео YouTube по TCP не проверена.";
        if (services.Any(result => result.Scenario != Diagnostics.YouTubeMedia && result.Unmeasured && !SupportReport.IsManualCheck(result)))
            summary += " Часть автоматических сценариев осталась без результата.";
        if (services.Any(result => result.Unmeasured && SupportReport.IsManualCheck(result)))
            summary += " Есть сценарии для ручной проверки.";
        return summary;
    }

    private void SetPendingCheckSummary(string message) =>
        SetStatusText(CheckSummary, results.Length == 0 ? message : message + " Ниже показаны результаты предыдущей проверки.");

    private sealed record CheckFailure(string Scenario, string Route, ProbeStage Stage, Failure Code, string Reason)
    {
        internal static CheckFailure From(ProbeResult result) =>
            new(result.Scenario, result.Route, result.Stage, result.Failure, result.Reason);
    }

    private sealed record CheckLog(int Passed, int Unmeasured, HashSet<CheckFailure> Failures);

    private void LogChecks(ProbeResult[] measured, bool background)
    {
        var failed = measured.Where(result => !result.Passed && !result.Unmeasured).ToArray();
        var outcome = new CheckLog(measured.Count(result => result.Passed), measured.Count(result => result.Unmeasured),
            failed.Select(CheckFailure.From).ToHashSet());
        var previous = background ? lastBackgroundCheck : null;
        if (background) lastBackgroundCheck = outcome;
        if (previous is not null && previous.Passed == outcome.Passed && previous.Unmeasured == outcome.Unmeasured &&
            previous.Failures.SetEquals(outcome.Failures)) return;

        string recovered = previous?.Failures.Count > 0 && failed.Length == 0 && previous.Failures.All(failure =>
            measured.Any(result => result.Passed && result.Scenario == failure.Scenario)) ? " Проверки восстановились." : "";
        AddEvent($"[Проверка] {(background ? "Фоновая" : "Ручная")}: прошли {outcome.Passed}, " +
            $"сбои {failed.Length}, не измерено {outcome.Unmeasured}.{recovered}");
        foreach (var result in failed)
        {
            if (previous?.Failures.Contains(CheckFailure.From(result)) == true) continue;
            AddEvent($"[Проверка] {Plain(result.Scenario)}, {Plain(result.Route)}, {StageName(result.Stage)}, " +
                $"{ReasonName(result.Failure)}, {result.Elapsed.TotalMilliseconds:0} мс. {Plain(result.Reason)}");
        }
    }

    // Network messages use " · " as a separator; on screen it reads better as plain punctuation.
    private static string Plain(string text)
    {
        int first = text.IndexOf(" · ", StringComparison.Ordinal);
        if (first >= 0) text = text[..first] + ": " + text[(first + 3)..].Replace(" · ", ", ");
        return text.Replace(" — ", ", ").Replace("—", ",").Replace("  /  ", ", ");
    }

    private static string FormatResult(ProbeResult result)
    {
        string stage = result.Stage switch
        {
            ProbeStage.Adapter => "адаптера",
            ProbeStage.Dns => "DNS",
            ProbeStage.Tcp => "TCP",
            ProbeStage.Proxy => "CONNECT",
            ProbeStage.Quic => "QUIC",
            ProbeStage.Tls => "TLS",
            ProbeStage.Http => "HTTP",
            ProbeStage.Content => "содержимого",
            ProbeStage.Transfer => "передачи",
            _ => ""
        };
        string failure = result.Failure switch
        {
            Failure.Timeout => "тайм-аут",
            Failure.Refused => "отказ подключения",
            Failure.Certificate => "ошибка сертификата",
            Failure.Unknown => "причину определить не удалось",
            _ => ""
        };
        string scenario = result.Scenario switch
        {
            Diagnostics.YouTubeMedia => "YouTube, фрагмент видео по TCP",
            Diagnostics.YouTubeQuic => "YouTube, сайт по HTTP/3",
            _ => Plain(result.Scenario)
        };
        string outcome = result.Passed ? (result.Scenario == Diagnostics.YouTubeMedia ? "фрагмент загружен" : "работает") :
            result.Unmeasured ? "не проверено" :
            $"сбой на этапе {stage}" + (failure.Length == 0 ? "" : $", {failure}");
        return $"{scenario} ({Plain(result.Route)}): {outcome}, {result.Elapsed.TotalMilliseconds:F0} мс\n{Plain(result.Reason)}";
    }

    private void ClearResults()
    {
        bool stale = checkStop is not null || results.Length != 0 || previousReportChecks.Length != 0 || manualResults.Count != 0;
        InvalidateReportRuns();
        results = [];
        manualResults.Clear();
        ShowManualResult();
        DiagnosticResults.ItemsSource = null;
        ExportStatus.Visibility = Visibility.Collapsed;
        SetStatusText(CheckSummary, stale ? "Результаты больше не актуальны. Запусти проверку снова." :
            "Проверять можно и с выключенным обходом.");
        RenderState();
    }

    private void RememberReportRun(ProbeResult[] measured, bool background, bool hadVideo, string networkSignature, string? strategyId)
    {
        var run = new SupportReport.CheckRun(measured, new(networkSignature, strategyId), DateTimeOffset.UtcNow, background);
        if (latestReportRun is { } latest && latest.Context != run.Context) InvalidateReportRuns();
        latestReportRun = run;
        if (background) backgroundReportRun = run;
        else detailedReportRun = run;
        if (hadVideo && measured.Any(result => result.Scenario == Diagnostics.YouTubeMedia)) videoReportRun = run;
    }

    private void InvalidateReportRuns()
    {
        if (latestReportRun is not null)
        {
            var (current, expired) = SupportReport.SelectChecks(latestReportRun, detailedReportRun, videoReportRun, DateTimeOffset.UtcNow);
            previousReportChecks = [.. current, .. expired];
        }
        latestReportRun = null;
        backgroundReportRun = null;
        detailedReportRun = null;
        videoReportRun = null;
    }

    private void ExportDiagnostics(object sender, RoutedEventArgs e)
    {
        var report = new
        {
            SchemaVersion = 1,
            ExportedAt = DateTimeOffset.UtcNow,
            DnsMode = "Windows",
            DirectDefaultPath = routing.Snapshot.HasDirectDefaultPath,
            Strategy = engine.Current?.Id.Split('~', 2)[0],
            EngineVersion = engine.Current?.Version,
            Results = results.Select(result => new
            {
                result.Scenario,
                result.Route,
                Stage = result.Stage.ToString(),
                Failure = result.Failure.ToString(),
                result.Passed,
                result.Unmeasured,
                ElapsedMs = result.Elapsed.TotalMilliseconds,
                result.MeasuredAt,
                result.Reason
            }).ToArray(),
            Manual = manualResults.ToDictionary(pair => pair.Key, pair => pair.Value.Text)
        };
        var picker = new SaveFileDialog { FileName = "sv-fixer-pc-diagnostics.json", Filter = "JSON (*.json)|*.json" };
        if (picker.ShowDialog(this) != true) return;
        ExportStatus.Text = "";
        ExportStatus.Visibility = Visibility.Visible;
        try
        {
            File.WriteAllText(picker.FileName, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            SetStatusText(ExportStatus, "Отчёт сохранён.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatusText(ExportStatus, $"Не удалось сохранить отчёт. {error.Message}");
        }
    }

    // Отчёт для поддержки: обычный текст, собранный приложением и очищенный в SupportReport.
    // Сверху короткий итог с готовыми выводами, ниже факты, по которым их можно перепроверить.
    private async Task<string> BuildSupportReportAsync()
    {
        ProtectedDnsStatus dnsStatus;
        using (var statusBudget = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try { dnsStatus = await engine.DnsStatusAsync(statusBudget.Token); }
            catch (Exception error)
            {
                dnsStatus = new(false, false, false, File.Exists(DnsFix.BackupFile(DataDirectory)), null,
                    $"Статус защищённого DNS недоступен: {error.Message}");
            }
        }
        var network = routing.Snapshot;
        var current = engine.Current;
        var boundInterface = engine.BoundInterfaceIndex;
        var lastExit = engine.LastExit;
        var context = new SupportReport.DiagnosticContext(network.Signature, current?.Id);
        var (reportChecks, expiredChecks) = SupportReport.SelectChecks(latestReportRun, detailedReportRun, videoReportRun, DateTimeOffset.UtcNow);
        var staleChecks = previousReportChecks;
        if (latestReportRun is { } latest && latest.Context != context)
        {
            staleChecks = [.. reportChecks, .. staleChecks];
            reportChecks = [];
        }
        var backgroundRun = backgroundReportRun?.Context == context ? backgroundReportRun : null;
        var detailedRun = detailedReportRun?.Context == context ? detailedReportRun : null;
        var currentMarks = manualResults.Where(pair => pair.Value.Context == context).ToDictionary();
        int manualPassed = currentMarks.Values.Count(result => result.Passed);
        int manualFailed = currentMarks.Count - manualPassed;
        string[] manual = ManualScenarios.Select(scenario =>
        {
            var mark = currentMarks.GetValueOrDefault(scenario.Name);
            string instruction = (latestReportRun?.Context == context ?
                results.FirstOrDefault(result => result.Scenario == scenario.ProbeScenario)?.Reason : null) ??
                scenario.Instructions;
            return $"{scenario.Name}: {mark?.Text ?? "не отмечено. " + instruction}";
        }).ToArray();
        bool running = current is not null;
        bool checksYouTube = (current?.Targets ?? Targets).HasFlag(BypassTargets.YouTube);
        string[] hosts = ["www.youtube.com", "tr.rbxcdn.com", "discord.com"];
        var policy = Task.Run(() => DnsPolicy.ReportLines(hosts));
        var conflicts = Task.Run(engine.ConflictReport);

        // Живые проверки DNS прямо сейчас: системный DNS (что видят браузер и Roblox) и каждый DoH-сервер напрямую.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var system = hosts.Select(async host =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var addresses = await System.Net.Dns.GetHostAddressesAsync(host, budget.Token);
                int v4 = addresses.Count(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                return (host, ok: v4 > 0, text: $"{host}: {(v4 > 0 ? $"есть адрес IPv4 ({v4})" : "нет адреса IPv4")}, {clock.ElapsedMilliseconds} мс");
            }
            catch (Exception error) when (error is System.Net.Sockets.SocketException or OperationCanceledException)
            {
                string why = error is OperationCanceledException ? "нет ответа за 6 с" : error.Message.TrimEnd('.');
                return (host, ok: false, text: $"{host}: ошибка, {why}, {clock.ElapsedMilliseconds} мс");
            }
        }).ToArray();
        var doh = DnsForwarder.ProbeAsync("tr.rbxcdn.com", budget.Token);
        var local = new List<Task<string>>();
        if (dnsStatus.IPv4Listener) local.Add(DnsForwarder.ProbeLocalAsync("tr.rbxcdn.com", System.Net.IPAddress.Loopback, budget.Token));
        if (dnsStatus.IPv6Listener) local.Add(DnsForwarder.ProbeLocalAsync("tr.rbxcdn.com", System.Net.IPAddress.IPv6Loopback, budget.Token));
        var systemDns = await Task.WhenAll(system);
        var localLines = await Task.WhenAll(local);
        string[] dohLines;
        try { dohLines = await doh; }
        catch (OperationCanceledException) { dohLines = ["нет ответа за 6 с"]; }

        var conflict = await conflicts;
        var summary = new List<string>();
        if (!running && conflict.BlockingMessage is { } blocker) summary.Add(blocker);
        if (!running) summary.Add("Обход выключен. Живые проверки DNS запущены в этом состоянии.");
        if (network.Happ is not null) summary.Add("Включён Happ: трафик идёт через VPN, защищённый DNS не включается.");
        if (running && profile.RobloxDns && !dnsStatus.Configured)
            summary.Add("Настройка защищённого DNS включена. Адаптер с локальным DoH сейчас не подтверждён.");
        var broken = systemDns.Where(item => !item.ok).Select(item => item.host).ToArray();
        if (broken.Length > 0)
            summary.Add($"Системный DNS сейчас не даёт адрес: {string.Join(", ", broken)}.");
        if (dohLines.All(line => !line.Contains("работает", StringComparison.Ordinal)))
            summary.Add("Прямые запросы к DoH-серверам не вернули адрес tr.rbxcdn.com.");
        var (passed, failedCount, unmeasuredCount) = SupportReport.CountChecks(reportChecks);
        summary.Add($"Автоматические проверки сети и сервисов: прошло {passed}, сбои {failedCount}, не измерено {unmeasuredCount}.");
        var failed = reportChecks.Select(check => check.Result).Where(result => !result.Unmeasured && !result.Passed)
            .Select(result => CheckName(result.Scenario)).ToArray();
        if (failed.Length > 0) summary.Add("Не прошли: " + string.Join("; ", failed) + ".");
        var unmeasured = reportChecks.Select(check => check.Result).Where(result => result.Unmeasured)
            .Select(result => CheckName(result.Scenario)).ToArray();
        if (unmeasured.Length > 0) summary.Add("Не измерено автоматически: " + string.Join("; ", unmeasured) + ".");
        summary.Add($"Ручные сценарии: проверено {manualPassed + manualFailed}, работает {manualPassed}, " +
            $"сбои {manualFailed}, без отметки {ManualScenarios.Length - manualPassed - manualFailed}.");

        var app = new List<string>
        {
            "Версия: " + Installation.CurrentVersion,
            "Windows: " + RuntimeInformation.OSDescription,
            "Время отчёта: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            "Запущено от администратора: " + (Environment.IsPrivilegedProcess ? "да" : "нет"),
            "Установлено: " + (Installation.InstalledExe is { } installed ? "да, " + installed : "нет, запуск без установки"),
            "Запущенный файл: " + (App.PortableLauncher ?? Environment.ProcessPath ?? "-"),
            "Сеанс журнала: " + journal.Session,
            "Файл журнала: " + journal.FilePath,
            "Обход: " + (running ? "включён" : "выключен"),
            "Стратегия: " + (current?.Id.Split('~', 2)[0] ?? "-") + ", режим " + ModeName(profile.Mode),
            "Версия пакета движка по данным приложения: " + EngineManager.PackageVersion,
            "Сообщение: " + (engineMessage.Length > 0 ? engineMessage : "-"),
            "Ошибка: " + (engineError ?? "нет")
        };
        if (running && boundInterface is { } bound) app.Add($"Интерфейс запущенного движка: #{bound}.");
        if (lastExit is not null)
        {
            app.Add($"Последнее завершение работы движка в {lastExit.At.ToLocalTime():dd.MM.yyyy HH:mm:ss}, стратегия {lastExit.Strategy}.");
            app.Add(lastExit.Reason);
        }
        var net = new List<string>(network.ReportLines())
        {
            "Настройка защищённого DNS: " + (profile.RobloxDns ? "включена" : "выключена"),
            $"Локальный DoH-сервер: IPv4 {(dnsStatus.IPv4Listener ? "слушает" : "выключен")}, IPv6 {(dnsStatus.IPv6Listener ? "слушает" : "выключен")}",
            "DNS адаптера указывает на локальный DoH: " + (dnsStatus.Configured ? $"да, {dnsStatus.Adapter}" : "не подтверждено"),
            "Резервная копия DNS: " + (dnsStatus.RestorePending ? "есть" : "нет")
        };
        if (dnsStatus.Error is { } dnsError) net.Add("Последняя ошибка DNS: " + dnsError);
        var dns = new List<string> { "Ответы DNS-клиента Windows:" };
        dns.AddRange(systemDns.Select(item => "  " + item.text));
        if (localLines.Length > 0)
        {
            dns.Add("Запрос tr.rbxcdn.com через локальный DoH-сервер:");
            dns.AddRange(localLines.Select(line => "  " + line));
        }
        dns.Add("DoH-серверы напрямую, запрос tr.rbxcdn.com:");
        dns.AddRange(dohLines.Select(line => "  " + line));
        var checkLines = new List<string>
        {
            RunStatus("Фоновая проверка", backgroundRun),
            RunStatus("Подробная проверка, запущенная пользователем", detailedRun)
        };
        if (reportChecks.Length == 0) checkLines.Add("Текущих результатов автоматических проверок нет.");
        checkLines.AddRange(reportChecks.Select(FormatCheck));
        if (reportChecks.Length == 0 || checksYouTube && !HasMeasurement(Diagnostics.YouTubeQuic))
            checkLines.Add("Откройте «Проверка соединения» и нажмите «Запустить проверку». Для замера сайта YouTube по HTTP/3 требуется поддержка QUIC в Windows и .NET.");
        if (checksYouTube && !HasMeasurement(Diagnostics.YouTubeMedia))
        {
            checkLines.Add("Для замера фрагмента YouTube по TCP вставьте ссылку на видео или свежий URL запроса видеопотока в поле «Ссылка на видео YouTube (необязательно)» и нажмите «Запустить проверку».");
            checkLines.Add("Чтобы найти URL потока, откройте в браузере F12 → «Сеть», обновите страницу и скопируйте адрес свежего запроса videoplayback с типом video/ или параметром mime=video.");
        }
        var previousCheckLines = new List<string>();
        if (expiredChecks.Length > 0)
        {
            previousCheckLines.Add($"Сохранённые подробные замеры и проверки фрагмента YouTube старше {SupportReport.RetainedDetailAge.TotalMinutes:0} минут:");
            previousCheckLines.AddRange(expiredChecks.Select(FormatCheck));
        }
        if (staleChecks.Length > 0)
        {
            previousCheckLines.Add("Результаты до смены состояния или сброса проверок:");
            previousCheckLines.AddRange(staleChecks.Select(FormatCheck));
        }
        if (previousCheckLines.Count == 0) previousCheckLines.Add("Устаревших результатов в этом сеансе нет.");
        var journalLines = Events.Items.Cast<object>().Select(item => item.ToString() ?? "").ToArray();
        return SupportReport.Build(
        [
            ("Итог", summary), ("Приложение", app), ("Процессы, службы и конфликты", conflict.Lines),
            ("Сеть", net), ("DNS сейчас", dns), ("Политика DNS Windows", await policy),
            ("Автоматические проверки сети и сервисов", checkLines),
            ("Предыдущие проверки (устарели)", previousCheckLines),
            ("Ручная проверка", ["Чтобы сохранить результат, откройте «Проверка соединения», выберите сценарий в разделе «Ручная проверка» и отметьте «Работает» или «Не работает».", .. manual]),
            ("Журнал", journalLines)
        ]);

        bool HasMeasurement(string scenario) =>
            reportChecks.Any(check => check.Result.Scenario == scenario && !check.Result.Unmeasured);

        static string RunStatus(string label, SupportReport.CheckRun? run) => run is null
            ? $"{label}: для текущего маршрута и стратегии ещё нет результата."
            : $"{label}: последняя завершена {run.CompletedAt.ToLocalTime():dd.MM.yyyy HH:mm:ss}.";

        static string FormatCheck(SupportReport.ReportedCheck check)
        {
            var result = check.Result;
            string status = result.Passed ? "прошло" : result.Unmeasured ? "не измерено" :
                $"СБОЙ на этапе {StageName(result.Stage)} ({ReasonName(result.Failure)})";
            return $"{CheckName(result.Scenario)} ({Plain(result.Route)}, {(check.Background ? "фоновая" : "подробная")}): {status}" +
                (result.Elapsed > TimeSpan.Zero ? $", {result.Elapsed.TotalMilliseconds:0} мс" : "") +
                $", {(result.Unmeasured ? "попытка" : "проверено")} в {result.MeasuredAt.ToLocalTime():dd.MM.yyyy HH:mm:ss}. {Plain(result.Reason)}";
        }

        static string CheckName(string scenario) => scenario is Diagnostics.DiscordGateway or Diagnostics.YouTubeQuic or Diagnostics.YouTubeMedia
            ? $"{ServiceOf(scenario)}, {PartName(scenario)}" : Plain(scenario);
        static string Plain(string text) => text.Replace(" · ", ", ");
    }

    private static string ModeName(BypassMode mode) => mode switch
    {
        BypassMode.Automatic => "автоматический",
        BypassMode.Standard => "стандартный",
        BypassMode.Compatibility => "совместимость",
        BypassMode.Extended => "расширенный",
        _ => "ручной"
    };

    private static string StageName(ProbeStage stage) => stage switch
    {
        ProbeStage.Adapter => "выбора адаптера",
        ProbeStage.Dns => "DNS",
        ProbeStage.Tcp => "TCP-соединения",
        ProbeStage.Tls => "TLS",
        ProbeStage.Http => "HTTP",
        ProbeStage.Content => "проверки содержимого",
        ProbeStage.Transfer => "загрузки",
        ProbeStage.Proxy => "прокси",
        ProbeStage.Quic => "QUIC",
        _ => stage.ToString()
    };

    private void ShowManualResult(object sender, SelectionChangedEventArgs e) => ShowManualResult();

    private void ShowManualResult()
    {
        if (ManualChoice.SelectedItem is not ManualScenario scenario) return;
        ManualInstructions.Text = scenario.Instructions;
        SetStatusText(ManualStatus, manualResults.GetValueOrDefault(scenario.Name)?.Text ?? "Не проверено");
    }

    private void SaveManualResult(object sender, RoutedEventArgs e)
    {
        if (engineStop is not null || ManualChoice.SelectedItem is not ManualScenario scenario) return;
        var button = (Button)sender;
        string outcome = $"{button.Content}, отмечено в {DateTime.Now:HH:mm}";
        manualResults[scenario.Name] = new(outcome, button.Tag is "Прошло", new(routing.Snapshot.Signature, engine.Current?.Id));
        ShowManualResult();
        RenderState();
        AddEvent($"{scenario.Name}: {outcome}");
    }

    private sealed record ManualScenario(string Name, string Instructions, string? ProbeScenario = null);
    private sealed record ManualResult(string Text, bool Passed, SupportReport.DiagnosticContext Context);
}
