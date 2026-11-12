namespace Ronet.Network;

public sealed class EngineRecovery(TimeProvider? clock = null)
{
    private const int MaxAttempts = 3;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private long? lastStart;
    private int attempts;

    public string? Strategy { get; private set; }
    public DateTimeOffset NextAttempt { get; private set; }

    public void Reset()
    {
        Strategy = null;
        attempts = 0;
        lastStart = null;
    }

    public void Started()
    {
        Strategy = null;
        lastStart = time.GetTimestamp();
    }

    public void ScheduleAfterExit(string strategy)
    {
        if (lastStart is long started && time.GetElapsedTime(started) >= TimeSpan.FromMinutes(2))
            attempts = 0;
        Schedule(strategy);
    }

    public string? BeginIfDue(bool hasAdapter)
    {
        if (!hasAdapter || Strategy is not { } strategy || time.GetUtcNow() < NextAttempt) return null;
        attempts++;
        Strategy = null;
        return strategy;
    }

    public void StartFailed(string strategy) => Schedule(strategy);

    private void Schedule(string strategy)
    {
        Strategy = attempts < MaxAttempts ? strategy : null;
        NextAttempt = time.GetUtcNow().AddSeconds(5 * (1 << attempts));
    }
}
