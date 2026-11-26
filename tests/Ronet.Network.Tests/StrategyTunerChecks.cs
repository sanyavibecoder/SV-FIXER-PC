using Ronet.Network;

internal static class StrategyTunerChecks
{
    internal static void Run()
    {
        var current = BypassProfiles.WithExceptions(BypassProfiles.Find("fake-split-7")!, ["example.com"]);
        var candidates = StrategyTuner.RepairCandidates(current,
            [Diagnostics.YouTubeSite, Diagnostics.YouTubeMedia, Diagnostics.RobloxAssets, "Контроль · Google"]).ToArray();
        var early = candidates.Take(8).Select(Choices).ToArray();
        Require(early.Any(parts => parts[0] != '1') && early.Any(parts => parts[2] != '1'),
            "The ordinary repair budget must reach both failing services.");
        Require(Choices(candidates[0])[0] != '1' && Choices(candidates[1])[2] != '1',
            "A second failing service must get a candidate even with little time remaining.");
        Require(candidates.All(candidate => Choices(candidate)[1] == '1' &&
            Choices(candidate).Count(value => value != '1') == 1),
            "Repair variants must retain the working Discord rules and change one service at a time.");
        Require(candidates.Select(candidate => candidate.Id).Distinct().Count() == candidates.Length,
            "Several failed checks of one service must not consume duplicate candidate slots.");
        Require(candidates.All(candidate => candidate.DomainExceptions.SequenceEqual(current.DomainExceptions) &&
            BypassProfiles.Find(candidate.Id)?.Arguments.SequenceEqual(candidate.Arguments) == true),
            "Repair candidates must preserve exclusions and remain reconstructable by the broker.");
        Require(!StrategyTuner.RepairCandidates(current, ["Контроль · Google", "Неизвестная проверка"]).Any(),
            "Unrelated checks must not generate service changes.");
    }

    private static string Choices(EngineStrategy strategy) => strategy.Id.Split('~')[0].Split('-')[2];

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
