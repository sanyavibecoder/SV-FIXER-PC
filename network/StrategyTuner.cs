namespace Ronet.Network;

public sealed record TuneResult(string? Strategy, string Explanation);

public sealed class StrategyTuner(EngineManager engine, Routing routing, Action<string> log)
{
    private readonly Diagnostics diagnostics = new(routing);

    public Task<TuneResult> TuneAsync(BypassTargets targets, string? saved, Uri? watch, bool extended,
        CancellationToken cancellationToken, IReadOnlySet<string>? repair = null, string[]? exceptions = null) =>
        engine.ExclusiveAsync(() => TuneCoreAsync(targets, saved, watch, extended, repair, exceptions ?? [], cancellationToken),
            cancellationToken);

    private async Task<TuneResult> TuneCoreAsync(BypassTargets targets, string? saved, Uri? watch,
        bool extended, IReadOnlySet<string>? repair, string[] exceptions, CancellationToken cancellationToken)
    {
        routing.Refresh();
        var network = routing.Snapshot;
        if (!network.HasDirectDefaultPath)
            return new(null, "Для подбора нужен прямой маршрут Windows без активного туннеля. Стратегию можно запустить вручную.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(extended ? 8 : 4));
        var token = budget.Token;
        string? previous = engine.Current?.Id;
        var incumbent = repair is null ? null : BypassProfiles.Find(previous);
        if (repair is not null && incumbent?.Targets != targets)
            return new(null, "Активная стратегия изменилась. Восстановление пропущено.");
        bool repairVideo = repair?.SetEquals([Diagnostics.YouTubeMedia]) == true;
        bool keepResult = false;
        try
        {
            if (incumbent is null) await engine.StopCoreAsync().ConfigureAwait(false);
            log(incumbent is null ? "Подбор · замеры без движка." : "Восстановление · проверка текущего профиля.");
            var first = await MeasureAsync("исходная проверка").ConfigureAwait(false);
            var repeat = await MeasureAsync("повтор исходной проверки").ConfigureAwait(false);
            var passed = first.Where(result => result.Passed &&
                repeat.Any(other => other.Scenario == result.Scenario && other.Passed))
                .Select(result => result.Scenario).ToHashSet();
            var failed = first.Where(result => !result.Passed && !result.Unmeasured &&
                !IsControl(result) && (repair is null || repair.Contains(result.Scenario)) && !passed.Contains(result.Scenario) &&
                repeat.Any(other => other.Scenario == result.Scenario && !other.Passed && !other.Unmeasured))
                .Select(result => result.Scenario).ToHashSet();
            if (!first.Any(result => IsControl(result) && result.Passed &&
                repeat.Any(other => other.Scenario == result.Scenario && other.Passed)))
                return new(null, "Контрольные ресурсы нестабильны. Результат подбора недостоверен.");
            if (failed.Count == 0)
            {
                if (repairVideo)
                {
                    if (first.Concat(repeat).FirstOrDefault(result => result.Scenario == Diagnostics.YouTubeMedia && result.Unmeasured)
                        is { } unavailable)
                        return new(null, "Загрузка фрагмента видео по TCP подтверждена не во всех проверках. " + unavailable.Reason);
                    string outcome = passed.Contains(Diagnostics.YouTubeMedia)
                        ? "Фрагмент видео загрузился по TCP в обеих проверках."
                        : "Сбой загрузки фрагмента видео по TCP не повторился.";
                    return new(null, outcome + " Текущая стратегия сохранена. Проверьте воспроизведение в браузере.");
                }
                if (incumbent is not null) return new(null, "Сбой больше не воспроизводится. Текущий профиль сохранён.");
                keepResult = first.Concat(repeat).Where(result => !IsControl(result))
                    .All(result => result.Passed || result.Unmeasured);
                return new(null, keepResult ? "Измеренные сценарии доступны без обхода." :
                    "Повторяемого сбоя не обнаружено. Предыдущий режим сохранён.");
            }

            if (incumbent is not null) await engine.StopCoreAsync().ConfigureAwait(false);
            engine.CheckPrerequisites();
            List<(EngineStrategy Strategy, HashSet<string> Gains, double Delay, long Cpu)> candidates = [];
            var uniform = BypassProfiles.For(targets).Select(item => BypassProfiles.WithExceptions(item, exceptions)).ToList();
            if (incumbent is not null)
            {
                var scoped = RepairCandidates(incumbent, failed).ToList();
                if (scoped.Count != 0) uniform = scoped;
                uniform.RemoveAll(item => item.Id == incumbent.Id);
            }
            if (incumbent is null && BypassProfiles.Find(saved) is { } savedStrategy && savedStrategy.Targets == targets &&
                savedStrategy.DomainExceptions.SequenceEqual(exceptions))
            {
                uniform.RemoveAll(item => item.Id == savedStrategy.Id);
                uniform.Insert(0, savedStrategy);
            }
            var pending = new Queue<EngineStrategy>(uniform);
            HashSet<string> tried = [];
            var search = System.Diagnostics.Stopwatch.StartNew();
            bool previousWasVariant = false;
            while (tried.Count < (extended ? 16 : 8) &&
                (tried.Count == 0 || search.Elapsed < TimeSpan.FromMinutes(extended ? 5 : 2)))
            {
                token.ThrowIfCancellationRequested();
                EngineStrategy? strategy = null;
                HashSet<string>? preserve = null;
                if (candidates.Count > 0 && (pending.Count == 0 || (!previousWasVariant && tried.Count >= 2)))
                {
                    var best = Ranked().First();
                    var remaining = failed.Except(best.Gains).Select(TargetOf).Where(target => target != 0).Distinct();
                    strategy = InterleaveVariants(best.Strategy, remaining)
                        .FirstOrDefault(item => !tried.Contains(item.Id));
                    if (strategy is not null) preserve = best.Gains;
                }
                previousWasVariant = strategy is not null;
                if (strategy is null && !pending.TryDequeue(out strategy)) break;
                if (!tried.Add(strategy.Id)) continue;
                log($"Подбор · {strategy.Family} ({strategy.Id})");
                try
                {
                    await engine.StartCoreAsync(strategy.Id, token).ConfigureAwait(false);
                    var before = await engine.CpuTimeAsync().ConfigureAwait(false);
                    var enabled = await MeasureAsync("кандидат " + strategy.Id).ConfigureAwait(false);
                    if (Regressed(enabled))
                    {
                        LogRegression(strategy.Id, enabled);
                        continue;
                    }
                    if (!enabled.Any(result => result.Passed && failed.Contains(result.Scenario)))
                    {
                        log($"Подбор · {strategy.Id} отклонён: ни один исходный сбой не устранён.");
                        continue;
                    }
                    var confirmed = await MeasureAsync("подтверждение " + strategy.Id).ConfigureAwait(false);
                    var after = await engine.CpuTimeAsync().ConfigureAwait(false);
                    if (Regressed(confirmed))
                    {
                        LogRegression(strategy.Id, confirmed);
                        continue;
                    }
                    if (before is null || after is null || engine.Current?.Id != strategy.Id)
                    {
                        log($"Подбор · {strategy.Id} отклонён: работа движка не подтверждена на всём замере.");
                        continue;
                    }
                    var gains = enabled.Where(result => result.Passed && failed.Contains(result.Scenario) &&
                        confirmed.Any(other => other.Scenario == result.Scenario && other.Passed)).ToArray();
                    var scenarios = gains.Select(result => result.Scenario).ToHashSet();
                    if (scenarios.Count == 0 || (preserve is not null && !preserve.IsSubsetOf(scenarios)))
                    {
                        log($"Подбор · {strategy.Id} отклонён: улучшение не повторилось или потеряны улучшения предыдущего кандидата.");
                        continue;
                    }
                    log($"Подбор · {strategy.Id}: дважды прошли {string.Join(", ", scenarios)}; ранее работавшие проверки сохранены.");
                    candidates.Add((strategy, scenarios,
                        gains.Average(result => result.Elapsed.TotalMilliseconds),
                        (after.Value - before.Value).Ticks));
                    if (!extended && gains.Length == failed.Count) break;
                }
                finally { await engine.StopCoreAsync().ConfigureAwait(false); }
            }

            if (candidates.Count == 0)
                return new(null, "Повторяемого улучшения не найдено. Предыдущий режим сохранён.");
            if (incumbent is not null) await engine.StartCoreAsync(incumbent.Id, token).ConfigureAwait(false);
            var baseline = await MeasureAsync("повтор исходного подключения").ConfigureAwait(false);
            if (Regressed(baseline) || failed.Any(scenario => !baseline.Any(result =>
                result.Scenario == scenario && !result.Passed && !result.Unmeasured)))
                return new(null, "Исходное подключение изменилось во время подбора. Повторите проверку.");
            if (incumbent is not null) await engine.StopCoreAsync().ConfigureAwait(false);

            foreach (var candidate in Ranked())
            {
                await engine.StartCoreAsync(candidate.Strategy.Id, token).ConfigureAwait(false);
                var final = await MeasureAsync("итог " + candidate.Strategy.Id).ConfigureAwait(false);
                var gains = final.Where(result => result.Passed && failed.Contains(result.Scenario))
                    .Select(result => result.Scenario).ToHashSet();
                if (engine.Current?.Id == candidate.Strategy.Id && !Regressed(final) && candidate.Gains.IsSubsetOf(gains))
                {
                    keepResult = true;
                    string explanation = repairVideo
                        ? "Новая стратегия прошла проверку загрузки фрагмента видео по TCP. Проверьте воспроизведение и перемотку в браузере."
                        : $"{candidate.Strategy.Family} · подтверждено улучшений: {gains.Count} из {failed.Count}.";
                    return new(candidate.Strategy.Id, explanation);
                }
                log($"Подбор · {candidate.Strategy.Id} отклонён при итоговой проверке: улучшения или ранее работавшие проверки не сохранились.");
                await engine.StopCoreAsync().ConfigureAwait(false);
            }
            return new(null, "После перезапуска улучшение не подтвердилось. Предыдущий режим сохранён.");

            bool Regressed(ProbeResult[] results) => passed.Any(scenario =>
                !results.Any(result => result.Scenario == scenario && result.Passed));
            void LogRegression(string strategy, ProbeResult[] results) =>
                log($"Подбор · {strategy} отклонён: перестали проходить {string.Join(", ", passed.Where(scenario =>
                    !results.Any(result => result.Scenario == scenario && result.Passed)))}.");
            IEnumerable<(EngineStrategy Strategy, HashSet<string> Gains, double Delay, long Cpu)> Ranked() =>
                candidates.OrderByDescending(item => item.Gains.Count)
                    .ThenBy(item => Math.Floor(item.Delay / 50)).ThenBy(item => item.Cpu).ThenBy(item => item.Delay);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return new(null, "Истёк лимит подбора. Предыдущий режим сохранён.");
        }
        finally
        {
            if (!keepResult && engine.Current?.Id != previous)
            {
                await engine.StopCoreAsync().ConfigureAwait(false);
                if (previous is not null)
                {
                    using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await engine.StartCoreAsync(previous, restore.Token).ConfigureAwait(false);
                }
            }
        }

        async Task<ProbeResult[]> MeasureAsync(string phase)
        {
            ConfirmNetwork();
            var results = await diagnostics.RunSystemAsync(targets, watch, token, exceptions: exceptions).ConfigureAwait(false);
            ConfirmNetwork();
            foreach (var result in results.Where(result => !result.Unmeasured))
                log($"Подбор · {phase} · {result.Scenario}: {(result.Passed ? "прошло" : "сбой")}, " +
                    $"{result.Stage}/{result.Failure}, {result.Elapsed.TotalMilliseconds:0} мс. {result.Reason}");
            return results;
        }

        void ConfirmNetwork()
        {
            token.ThrowIfCancellationRequested();
            routing.Refresh();
            if (routing.Snapshot.Signature != network.Signature || !routing.Snapshot.HasDirectDefaultPath)
                throw new InvalidOperationException("Маршрут Windows изменился во время подбора.");
        }
    }

    // Give each failing service a turn before exhausting the limited candidate budget.
    // Variants change only that service, keeping the other service rules intact.
    internal static IEnumerable<EngineStrategy> RepairCandidates(EngineStrategy current, IEnumerable<string> failed) =>
        InterleaveVariants(current, failed.Select(TargetOf));

    private static IEnumerable<EngineStrategy> InterleaveVariants(EngineStrategy current, IEnumerable<BypassTargets> targets)
    {
        var groups = targets.Where(target => target != 0).Distinct()
            .Select(target => BypassProfiles.Variants(current, target).ToArray()).ToArray();
        for (int round = 0; groups.Any(group => round < group.Length); round++)
            foreach (var group in groups)
                if (round < group.Length) yield return group[round];
    }

    private static bool IsControl(ProbeResult result) =>
        result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal);

    private static BypassTargets TargetOf(string scenario) => scenario.Split(" · ", 2)[0] switch
    {
        "YouTube" => BypassTargets.YouTube,
        "Discord" => BypassTargets.Discord,
        "Roblox" => BypassTargets.Roblox,
        "Telegram" => BypassTargets.Sites,
        _ => 0
    };
}
