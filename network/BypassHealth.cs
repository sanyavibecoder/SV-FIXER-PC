namespace Ronet.Network;

public sealed class BypassHealth(TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private static readonly TimeSpan MinimumSpacing = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    private HashSet<string> previous = [];
    private string? context;
    private long? lastSample;
    private long? lastRepair;

    public IReadOnlySet<string>? Observe(string contextKey, IReadOnlyList<ProbeResult> results)
    {
        if (context != contextKey)
        {
            ResetSamples();
            context = contextKey;
        }
        if (!results.Any(result => result.Passed && IsControl(result)))
        {
            ResetSamples();
            return null;
        }

        var failures = results.Where(result => !IsControl(result) && !result.Unmeasured &&
            result.Stage is ProbeStage.Tcp or ProbeStage.Tls or ProbeStage.Quic or ProbeStage.Http or ProbeStage.Transfer &&
            result.Failure is Failure.Timeout or Failure.Refused or Failure.Tls or Failure.Unknown)
            .Select(result => result.Scenario).ToHashSet();
        if (failures.Count == 0)
        {
            ResetSamples();
            return null;
        }
        if (lastSample is long sampled && time.GetElapsedTime(sampled) < MinimumSpacing) return null;

        var repeated = failures.Intersect(previous).ToHashSet();
        previous = failures;
        lastSample = time.GetTimestamp();
        if (repeated.Count == 0 || (lastRepair is long repaired && time.GetElapsedTime(repaired) < Cooldown))
            return null;

        lastRepair = time.GetTimestamp();
        ResetSamples();
        return repeated;
    }

    public void ResetSamples()
    {
        previous.Clear();
        lastSample = null;
    }

    private static bool IsControl(ProbeResult result) =>
        result.Scenario.StartsWith("Контроль · ", StringComparison.Ordinal);
}
