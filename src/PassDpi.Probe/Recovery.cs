namespace PassDpi.Probe;

public enum CheckResult
{
    Works,
    /// <summary>Nothing opens even with the engine off. Says nothing about the profile, so never drop it for this.</summary>
    NoInternet,
    /// <summary>The Internet works but the profile doesn't.</summary>
    NotWorking,
}

public enum RetryKind
{
    /// <summary>Waiting for the Internet to come back, or for another GoodbyeDPI to close (cheap check).</summary>
    Check,
    /// <summary>The engine couldn't be started (for example, antivirus locked a file).</summary>
    Start,
    /// <summary>A full test found nothing that works.</summary>
    Test,
}

/// <summary>
/// When to try again after something went wrong. There is always a next attempt: protection must come back by
/// itself. Timers run only while something is wrong, so the healthy idle state stays free of polling.
/// </summary>
public static class Recovery
{
    private static readonly int[] CheckSeconds = { 5, 10, 20, 30, 60 };
    private static readonly int[] StartSeconds = { 5, 10, 30, 60 };
    private static readonly int[] TestSeconds = { 60, 300, 900, 1800 };

    /// <summary>An engine that ran at least this long before crashing counts as healthy.</summary>
    public static readonly TimeSpan StableRun = TimeSpan.FromMinutes(5);

    /// <param name="attempt">0 for the first retry; the last delay repeats forever.</param>
    public static TimeSpan Delay(RetryKind kind, int attempt)
    {
        var steps = kind switch { RetryKind.Check => CheckSeconds, RetryKind.Start => StartSeconds, _ => TestSeconds };
        return TimeSpan.FromSeconds(steps[Math.Clamp(attempt, 0, steps.Length - 1)]);
    }

    /// <summary>Restart delay after the n-th crash in a row (1-based): 2 s, 4 s, 8 s… up to one minute, never giving up.</summary>
    public static TimeSpan CrashDelay(int crashesInARow) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Clamp(crashesInARow, 1, 10))));
}
