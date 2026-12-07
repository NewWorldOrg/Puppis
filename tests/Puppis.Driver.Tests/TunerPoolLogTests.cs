using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class TunerPoolLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    private static readonly TuningKey Here = new(TunerKind.Terrestrial, 55, 0);

    private static readonly (string, bool)[] OneTuner = [("adapter0", true)];

    private static readonly (string, bool)[] TwoTuners = [("adapter0", true), ("adapter1", true)];

    private readonly CapturingLogger<TunerPool> log = new();

    private static readonly TuningKey Elsewhere = new(TunerKind.Terrestrial, 57, 0);

    private static PoolRequest Wanting(string sessionId, params string[] candidates) =>
        new(SessionId.Parse(sessionId), SessionPurpose.Live, Here, null, candidates);

    private static void Settle(TunerPool pool, string sessionId, ITunerDevice device, SessionPurpose purpose = SessionPurpose.Live)
    {
        PoolGrant grant = pool.Acquire(Wanting(sessionId, "adapter0") with { Purpose = purpose });

        Assert.Equal(PoolVerdict.Granted, grant.Verdict);
        Assert.True(pool.Tuned(grant.DeviceId, grant.Holder, device));
        pool.Ready(grant.DeviceId, grant.Holder);
    }

    private sealed class WillNotClose : ITunerDevice
    {
        public InvalidOperationException Thrown { get; } = new("the frontend would not close");

        public long Overflows => 0;

        public byte[] Read(int count, CancellationToken cancellationToken) => [];

        public void Dispose() => throw Thrown;
    }

    private sealed class RefusingToWrite(string partOfTheMessage) : ILogger
    {
        private readonly ConcurrentQueue<CapturedLine> entries = new();

        public InvalidOperationException Thrown { get; } = new("the log could not be written");

        public IReadOnlyList<CapturedLine> Entries => [.. entries];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            string message = formatter(state, exception);

            if (message.Contains(partOfTheMessage, StringComparison.Ordinal))
            {
                throw Thrown;
            }

            entries.Enqueue(new CapturedLine(logLevel, message, exception, new Dictionary<string, object?>(StringComparer.Ordinal)));
        }
    }

    [Fact]
    public void AStepThatFailsAfterAChangeReachesTheCallerAndIsNotAlsoWrittenByThePool()
    {
        var thrown = new InvalidOperationException("the device could not be let go");
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, _ => throw thrown, log);

        Assert.Same(thrown, Assert.Throws<InvalidOperationException>(() => pool.Turn("adapter0", false)));

        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Equal(TunerAllocationState.Disabled, pool.StateOf("adapter0"));
    }

    [Fact]
    public void TwoStepsThatFailAfterOneChangeReachTheCallerTogetherOnceEveryStepHasRun()
    {
        var thrown = new InvalidOperationException("the device could not be let go");
        var picky = new RefusingToWrite("is not plugged in");
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, _ => throw thrown, picky);

        AggregateException both = Assert.Throws<AggregateException>(() => pool.Looked("adapter0", false));

        Assert.Equal([picky.Thrown, thrown], both.InnerExceptions);
        Assert.Empty(picky.Entries);
        Assert.Equal(TunerAllocationState.Absent, pool.StateOf("adapter0"));
    }

    [Fact]
    public void AStepThatFailsWhereTheCallerIsNotToldIsWrittenByThePoolWithItsException()
    {
        var picky = new RefusingToWrite("was chosen for");
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, TwoTuners, logger: picky);

        PoolGrant grant = pool.Acquire(Wanting("s-1", "adapter0", "adapter1"));

        Assert.Equal(PoolVerdict.Granted, grant.Verdict);

        CapturedLine line = Assert.Single(picky.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(picky.Thrown, line.Exception);
        Assert.Contains("A step after a change to the tuners failed", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATunerThatFailsToCloseLeavesAWarningThatNamesItAndCarriesTheException()
    {
        var device = new WillNotClose();
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, logger: log);
        Settle(pool, "s-1", device);
        pool.Leave(SessionId.Parse("s-1"));

        pool.Turn("adapter0", false);

        CapturedLine line = Assert.Single(log.Saying("Closing the tuner"));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Same(device.Thrown, line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.EndsWith("it is treated as closed.", line.Message, StringComparison.Ordinal);
        Assert.Equal(TunerAllocationState.Disabled, pool.StateOf("adapter0"));
    }

    [Fact]
    public void AChangeTheTableRefusesIsWrittenWithTheTunerItsStateAndTheEventAsValues()
    {
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, logger: log);
        Settle(pool, "guide", new FakeTunerDevice(55), SessionPurpose.Survey);
        pool.Acquire(Wanting("claimant", "adapter0") with { Tuning = Elsewhere });

        pool.Ready("adapter0", SessionId.Parse("claimant"));

        Assert.Equal(1, pool.RefusedTransitions);

        CapturedLine line = Assert.Single(log.Saying("cannot take"));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(TunerAllocationState.HandingOver, line.Values["State"]);
        Assert.Equal(TunerAllocationEvent.Established, line.Values["Event"]);
        Assert.EndsWith("the change was refused.", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATunerSeenUnpluggedLeavesOneWarningHoweverOftenItIsLookedAt()
    {
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, logger: log);

        pool.Looked("adapter0", false);
        pool.Looked("adapter0", false);
        pool.Looked("adapter0", false);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Contains("is not plugged in", line.Template, StringComparison.Ordinal);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
    }

    [Fact]
    public void ATunerSeenAgainLeavesOneInformationLine()
    {
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, logger: log);
        pool.Looked("adapter0", false);

        pool.Looked("adapter0", true);
        pool.Looked("adapter0", true);

        CapturedLine line = Assert.Single(log.Saying("is plugged in again"));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(2, log.Entries.Count);
    }

    [Fact]
    public void ATunerThatWasPluggedInAllAlongLeavesNoLineWhenItIsLookedAt()
    {
        using var pool = new TunerPool(new ManualTimeProvider(Start), Grace, OneTuner, logger: log);

        pool.Looked("adapter0", true);

        Assert.Empty(log.Entries);
    }

    [Fact]
    public void ASweepThatFailsOnItsTimerIsWrittenOnceWithItsExceptionAndDoesNotEscapeTheTimer()
    {
        var clock = new SteppedTimeProvider(Start);
        var picky = new RefusingToWrite("Closing the tuner");
        using var pool = new TunerPool(clock, Grace, OneTuner, logger: picky);
        Settle(pool, "s-1", new WillNotClose());
        pool.Leave(SessionId.Parse("s-1"));

        clock.Advance(Grace + TimeSpan.FromSeconds(1));

        CapturedLine line = Assert.Single(picky.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(picky.Thrown, line.Exception);
        Assert.Contains("sweep of the tuners nobody is on failed", line.Message, StringComparison.Ordinal);
        Assert.False(pool.IsLingering("adapter0"));
    }
}
