using Puppis.Contracts;
using Puppis.Driver.Reception;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class RetuneAllocationTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 21, 0, 0, TimeSpan.Zero);

    private static readonly TuningKey Here = new(TunerKind.Terrestrial, 55, 0);

    private static readonly TuningKey There = new(TunerKind.Terrestrial, 57, 0);

    private static readonly TunerRefusal NoLock = new(SessionRefusal.NoLock, "no lock");

    private static readonly TunerRefusal Stopped = new(SessionRefusal.DeviceUnavailable, "the retune was stopped");

    private readonly ManualTimeProvider clock = new(Start);

    private TunerPool Pool(Func<string, TuningKey, ReceptionStanding>? reception = null, params string[] tuners) =>
        new(clock, TimeSpan.FromSeconds(5), [.. (tuners.Length is 0 ? ["first"] : tuners).Select(tuner => (tuner, true))], reception: reception);

    private static PoolRequest Asking(string sessionId, TuningKey tuning, string? replacing = null, params string[] tuners) =>
        new(SessionId.Parse(sessionId), SessionPurpose.Live, tuning, null, tuners.Length is 0 ? ["first"] : tuners)
        {
            Replacing = replacing is null ? null : SessionId.Parse(replacing),
        };

    private static ClosableTunerDevice Watched(TunerPool pool, string sessionId, string tuner = "first", string? rider = null, params string[] tuners)
    {
        PoolGrant grant = pool.Acquire(Asking(sessionId, Here, null, tuners));
        Assert.Equal(tuner, grant.DeviceId);

        if (rider is not null)
        {
            Assert.Equal(PoolVerdict.Shared, pool.Acquire(Asking(rider, Here, null, tuners)).Verdict);
        }

        OpenTicket ticket = pool.StartOpening(tuner, grant.Holder)!;
        var device = new ClosableTunerDevice();
        pool.Opened(ticket, device);
        pool.Ready(tuner, grant.Holder);

        return device;
    }

    [Fact]
    public void TheTunerTheReplacedSessionLeftIsHandedOnOpenToBeTunedAgain()
    {
        TunerPool pool = Pool();
        ClosableTunerDevice held = Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));
        Assert.Equal(TunerAllocationState.Ready, pool.StateOf("first"));

        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "old"));
        OpenTicket ticket = pool.StartOpening("first", grant.Holder)!;

        Assert.Equal(PoolVerdict.Granted, grant.Verdict);
        Assert.True(grant.NeedsTuning);
        Assert.True(ticket.Starts);
        Assert.Same(held, ticket.Retuning);
        Assert.False(held.Disposed);
        Assert.Equal(TunerAllocationState.Tuning, pool.StateOf("first"));
        Assert.Null(pool.DeviceOf("first"));

        pool.Opened(ticket, held);
        pool.Ready("first", grant.Holder);

        Assert.Equal(TunerAllocationState.InUse, pool.StateOf("first"));
        Assert.Same(held, pool.DeviceOf("first"));
        Assert.False(held.Disposed);
        Assert.Equal(0, pool.RefusedTransitions);
    }

    [Fact]
    public void ATunerSomeoneElseLeftIsClosedAndOpenedAfreshAsBefore()
    {
        TunerPool pool = Pool();
        ClosableTunerDevice held = Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));

        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "stranger"));
        Assert.True(SpinWait.SpinUntil(() => held.Disposed, TimeSpan.FromSeconds(5)));
        OpenTicket ticket = pool.StartOpening("first", grant.Holder)!;

        Assert.Null(ticket.Retuning);
    }

    [Fact]
    public void ATunerSomeoneStillReadsIsNotRetunedAndAnotherIsChosenAsBefore()
    {
        TunerPool pool = Pool(null, "first", "second");
        ClosableTunerDevice held = Watched(pool, "old", "first", "rider", "first", "second");
        Assert.True(pool.HandTheTunerOn(SessionId.Parse("old"), SessionId.Parse("rider")));
        pool.Leave(SessionId.Parse("old"));

        PoolGrant grant = pool.Acquire(Asking("new", There, "old", "first", "second"));

        Assert.Equal("second", grant.DeviceId);
        Assert.Null(pool.StartOpening("second", grant.Holder)!.Retuning);
        Assert.Equal(TunerAllocationState.InUse, pool.StateOf("first"));
        Assert.False(held.Disposed);
    }

    [Fact]
    public void AFreeTunerThatReceivesTheNewChannelTwoDecibelsBetterIsChosenInstead()
    {
        TunerPool pool = Pool(
            (tuner, tuning) => new ReceptionStanding(20, 20, tuner is "second" && tuning == There ? 22.0 : 20.0, Start),
            "first",
            "second"
        );
        Watched(pool, "old", "first", null, "first", "second");
        pool.Leave(SessionId.Parse("old"));

        PoolGrant grant = pool.Acquire(Asking("new", There, "old", "first", "second"));

        Assert.Equal("second", grant.DeviceId);
        Assert.Null(pool.StartOpening("second", grant.Holder)!.Retuning);
    }

    [Fact]
    public void AFreeTunerUnderTwoDecibelsBetterDoesNotTakeThePlaceOfTheRetune()
    {
        TunerPool pool = Pool(
            (tuner, tuning) => new ReceptionStanding(20, 20, tuner is "second" && tuning == There ? 21.9 : 20.0, Start),
            "first",
            "second"
        );
        ClosableTunerDevice held = Watched(pool, "old", "first", null, "first", "second");
        pool.Leave(SessionId.Parse("old"));

        PoolGrant grant = pool.Acquire(Asking("new", There, "old", "first", "second"));

        Assert.Equal("first", grant.DeviceId);
        Assert.Same(held, pool.StartOpening("first", grant.Holder)!.Retuning);
    }

    [Fact]
    public void AReplacementForTheSameChannelTakesTheTunerBackWithoutTuningIt()
    {
        TunerPool pool = Pool();
        ClosableTunerDevice held = Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));

        PoolGrant grant = pool.Acquire(Asking("new", Here, replacing: "old"));

        Assert.False(grant.NeedsTuning);
        Assert.Same(held, pool.DeviceOf("first"));
    }

    [Fact]
    public void AReplacementThatLeavesBeforeTheRetuneStartsClosesTheTunerItHeld()
    {
        TunerPool pool = Pool();
        ClosableTunerDevice held = Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));
        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "old"));

        pool.Abandon("first", grant.Holder);

        Assert.True(SpinWait.SpinUntil(() => held.Disposed, TimeSpan.FromSeconds(5)));
        Assert.Equal(TunerAllocationState.Free, pool.StateOf("first"));
        Assert.False(pool.IsLingering("first"));
        Assert.Equal(0, pool.RefusedTransitions);
    }

    [Fact]
    public void ARetuneEveryoneLeftIsToldToStopAndLeavesTheTunerFree()
    {
        TunerPool pool = Pool();
        Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));
        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "old"));
        OpenTicket ticket = pool.StartOpening("first", grant.Holder)!;

        pool.Abandon("first", grant.Holder);

        Assert.True(ticket.Stopping.IsCancellationRequested);

        pool.OpenFailed(ticket, Stopped, new OperationCanceledException(ticket.Stopping));

        Assert.Equal(TunerAllocationState.Free, pool.StateOf("first"));
        Assert.True(pool.IsQuiet("first"));
        Assert.False(pool.IsLingering("first"));
        Assert.Equal(0, pool.RefusedTransitions);
    }

    [Fact]
    public async Task ARetuneThatDoesNotLockIsRefusedAndHoldsTheChannelBackAsAnOpenWould()
    {
        TunerPool pool = Pool();
        Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));
        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "old"));
        OpenTicket ticket = pool.StartOpening("first", grant.Holder)!;

        pool.OpenFailed(ticket, NoLock, new DvbDeviceException("no lock", TuningFailure.NoLock));

        Assert.Equal(NoLock, await ticket.Outcome);
        Assert.Equal(TunerAllocationState.Free, pool.StateOf("first"));
        Assert.True(pool.IsLingering("first"));
        Assert.Equal(0, pool.RefusedTransitions);
    }

    [Fact]
    public void ARecordingTakesATunerWaitingToBeRetunedAndItsDeviceIsClosed()
    {
        TunerPool pool = Pool();
        ClosableTunerDevice held = Watched(pool, "old");
        pool.Leave(SessionId.Parse("old"));
        PoolGrant grant = pool.Acquire(Asking("new", There, replacing: "old"));

        PoolGrant recording = pool.Acquire(
            new PoolRequest(SessionId.Parse("rec"), SessionPurpose.Recording, Here, null, ["first"])
        );

        Assert.Equal(PoolVerdict.Granted, recording.Verdict);
        Assert.Contains(grant.Holder, recording.Displaced);
        Assert.False(held.Disposed);

        pool.Leave(grant.Holder);

        Assert.True(SpinWait.SpinUntil(() => held.Disposed, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, pool.RefusedTransitions);
    }
}
