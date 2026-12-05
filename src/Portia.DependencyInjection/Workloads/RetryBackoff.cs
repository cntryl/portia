namespace Cntryl.Portia;

static class RetryBackoff
{
    internal static void Validate(TimeSpan initialDelay, TimeSpan maxDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(initialDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay, initialDelay);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxDelay, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
    }

    internal static TimeSpan Delay(TimeSpan initialDelay, TimeSpan maxDelay, int attempt)
    {
        var ceiling = Math.Min(maxDelay.Ticks, Math.ScaleB(initialDelay.Ticks, Math.Min(attempt - 1, 63)));
        return TimeSpan.FromTicks((long)(ceiling * (0.5 + Random.Shared.NextDouble() * 0.5)));
    }
}
