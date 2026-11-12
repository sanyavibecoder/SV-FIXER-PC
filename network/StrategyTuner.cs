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
        bool keepResult = false;
        try
        {
            if (incumbent is null) await engine.StopCoreAsync().ConfigureAwait(false);
            log(incumbent is null ? "Подбор · замеры без движка." : "Восстановление · проверка текущего профиля.");
            var first = await MeasureAsync().ConfigureAwait(false);
            var repeat = await MeasureAsync().ConfigureAwait(false);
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
                var scoped = failed.Select(TargetOf).Where(target => target != 0).Distinct()
                    .SelectMany(target => BypassProfiles.Variants(incumbent, target)).ToList();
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
                    strategy = remaining.SelectMany(target => BypassProfiles.Variants(best.Strategy, target))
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
                    var enabled = await MeasureAsync().ConfigureAwait(false);
                    if (Regressed(enabled) || !enabled.Any(result => result.Passed && failed.Contains(result.Scenario)))
                        continue;
                    var confirmed = await MeasureAsync().ConfigureAwait(false);
                    var after = await engine.CpuTimeAsync().ConfigureAwait(false);
                    if (Regressed(confirmed) || before is null || after is null || engine.Current?.Id != strategy.Id)
                        continue;
                    var gains = enabled.Where(result => result.Passed && failed.Contains(result.Scenario) &&
                        confirmed.Any(other => other.Scenario == result.Scenario && other.Passed)).ToArray();
                    var scenarios = gains.Select(result => result.Scenario).ToHashSet();
                    if (scenarios.Count == 0 || (preserve is not null && !preserve.IsSubsetOf(scenarios))) continue;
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
            var baseline = await MeasureAsync().ConfigureAwait(false);
            if (Regressed(baseline) || baseline.Any(result => result.Passed && failed.Contains(result.Scenario)))
                return new(null, "Исходное подключение изменилось во время подбора. Повторите проверку.");
            if (incumbent is not null) await engine.StopCoreAsync().ConfigureAwait(false);

            foreach (var candidate in Ranked())
            {
                await engine.StartCoreAsync(candidate.Strategy.Id, token).ConfigureAwait(false);
                var final = await MeasureAsync().ConfigureAwait(false);
                var gains = final.Where(result => result.Passed && failed.Contains(result.Scenario))
                    .Select(result => result.Scenario).ToHashSet();
                if (engine.Current?.Id == candidate.Strategy.Id && !Regressed(final) && candidate.Gains.IsSubsetOf(gains))
                {
                    keepResult = true;
                    return new(candidate.Strategy.Id, $"{candidate.Strategy.Family} · подтверждено улучшений: {gains.Count} из {failed.Count}.");
                }
                await engine.StopCoreAsync().ConfigureAwait(false);
            }
            return new(null, "После перезапуска улучшение не подтвердилось. Предыдущий режим сохранён.");

            bool Regressed(ProbeResult[] results) => passed.Any(scenario =>
                !results.Any(result => result.Scenario == scenario && result.Passed));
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

        async Task<ProbeResult[]> MeasureAsync()
        {
            ConfirmNetwork();
            var results = await diagnostics.RunSystemAsync(targets, watch, token, exceptions: exceptions).ConfigureAwait(false);
            ConfirmNetwork();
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
