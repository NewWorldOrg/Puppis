namespace Puppis.Driver.Tests;

public sealed class HeldContinuations : SynchronizationContext
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> held = new();
    private readonly SemaphoreSlim arrived = new(0);

    private int ran;

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (gate)
        {
            held.Enqueue((d, state));
        }

        arrived.Release();
    }

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public override SynchronizationContext CreateCopy() => this;

    public Task<T> Begin<T>(Func<Task<T>> work)
    {
        Task<T>? begun = null;
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            begun = work();
        })
        {
            IsBackground = true,
        };

        thread.Start();
        Assert.True(thread.Join(Deadlock), "The work did not hand back a task.");

        return begun!;
    }

    public void RunWhatIsHeld()
    {
        while (RunOne())
        { }
    }

    public void RunWhatArrivesNext()
    {
        int ranBefore = ran;

        RunUntil(() => ran > ranBefore);
        RunWhatIsHeld();
    }

    public void RunUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow + Deadlock;

        while (!done())
        {
            if (RunOne())
            {
                continue;
            }

            TimeSpan left = deadline - DateTime.UtcNow;

            Assert.True(left > TimeSpan.Zero && arrived.Wait(left), "Nothing more arrived for this work to go on with.");
        }
    }

    public void RunUntilSet(ManualResetEventSlim reached)
    {
        DateTime deadline = DateTime.UtcNow + Deadlock;

        while (!reached.IsSet)
        {
            if (RunOne())
            {
                continue;
            }

            TimeSpan left = deadline - DateTime.UtcNow;
            int woken = left > TimeSpan.Zero
                ? WaitHandle.WaitAny([arrived.AvailableWaitHandle, reached.WaitHandle], left)
                : WaitHandle.WaitTimeout;

            Assert.True(woken != WaitHandle.WaitTimeout, "Nothing more arrived for this work to go on with.");

            if (woken is 0)
            {
                arrived.Wait(0);
            }
        }
    }

    private bool RunOne()
    {
        (SendOrPostCallback Callback, object? State) next;

        lock (gate)
        {
            if (!held.TryDequeue(out next))
            {
                return false;
            }
        }

        SynchronizationContext? before = Current;

        SetSynchronizationContext(this);

        try
        {
            next.Callback(next.State);
        }
        finally
        {
            SetSynchronizationContext(before);
            ran++;
        }

        return true;
    }
}

public static class SteppedClockElsewhere
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    public static void AdvanceElsewhere(this SteppedTimeProvider clock, TimeSpan by)
    {
        var thread = new Thread(() => clock.Advance(by)) { IsBackground = true };

        thread.Start();
        Assert.True(thread.Join(Deadlock), "Advancing the clock did not come back.");
    }
}
