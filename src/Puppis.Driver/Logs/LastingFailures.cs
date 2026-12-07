namespace Puppis.Driver.Logs;

public sealed class LastingFailures
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Lasting> lasting = new(StringComparer.Ordinal);
    private readonly int atMost;
    private readonly TimeSpan? forgottenAfter;
    private readonly TimeProvider clock;
    private long heard;

    public LastingFailures(int atMost = int.MaxValue, TimeSpan? forgottenAfter = null, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(atMost, 1);

        this.atMost = atMost;
        this.forgottenAfter = forgottenAfter;
        this.clock = clock ?? TimeProvider.System;
    }

    public int Remembered
    {
        get
        {
            lock (gate)
            {
                return lasting.Count;
            }
        }
    }

    public static string ReasonOf(Exception failed) => $"{failed.GetType().FullName}: {failed.Message}";

    public bool IsNew(string about, Exception failed) => IsNew(about, ReasonOf(failed));

    public bool IsNew(string about, string reason)
    {
        lock (gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            ForgetTheQuiet(now);
            bool same = lasting.TryGetValue(about, out Lasting? before) && string.Equals(before.Reason, reason, StringComparison.Ordinal);

            if (before is null && lasting.Count >= atMost)
            {
                lasting.Remove(lasting.MinBy(remembered => remembered.Value.Heard).Key);
            }

            lasting[about] = new Lasting(reason, ++heard, now);

            return !same;
        }
    }

    public bool Passed(string about)
    {
        lock (gate)
        {
            ForgetTheQuiet(clock.GetUtcNow());

            return lasting.Remove(about);
        }
    }

    private void ForgetTheQuiet(DateTimeOffset now)
    {
        if (forgottenAfter is not { } window)
        {
            return;
        }

        foreach (string quiet in lasting.Where(remembered => now - remembered.Value.At >= window).Select(remembered => remembered.Key).ToList())
        {
            lasting.Remove(quiet);
        }
    }

    private sealed record Lasting(string Reason, long Heard, DateTimeOffset At);
}
