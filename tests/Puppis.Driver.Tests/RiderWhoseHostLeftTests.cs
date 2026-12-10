using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Reception;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class RiderWhoseHostLeftTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan HandOver = TimeSpan.FromSeconds(10);

    private const int Wanted = 33;

    private const int Elsewhere = 35;

    private const string DecidedAgain = "is decided again";

    private readonly SteppedTimeProvider clock = new(Start);
    private readonly ReceptionBook book = new();
    private readonly MeasuredHardware hardware = new();
    private readonly CapturingLogger<TunerSessionManager> log = new();
    private readonly ManualResetEventSlim closing = new(false);
    private readonly ManualResetEventSlim closeMayEnd = new(false);

    private static DriverConfiguration Configured(params string[] devices) =>
        new(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", Path.GetTempPath())],
            6,
            new TunerSettings(TunerBackend.Fake),
            [.. devices.Select(id => new DeviceSettings(id, DeviceKind.Terrestrial))]
        );

    private TunerSessionManager Manager(params string[] devices) =>
        new(
            Configured(devices),
            hardware,
            clock,
            log,
            tunerGrace: TimeSpan.Zero,
            handOverLimit: HandOver,
            deviceCheck: hardware,
            reception: book,
            recordingWriters: new CountingRecordingWriterFactory()
        );

    private static StartSessionRequest Asking(string sessionId, int channel = Wanted, string? deviceId = null) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Live,
            Tuning = new TuningRequest(TunerKind.Terrestrial, channel, 50001),
            DeviceId = deviceId,
        };

    private void Prefer(string deviceId)
    {
        foreach (string tuner in new[] { "north", "south" })
        {
            book.Note(
                tuner,
                ReceptionChannel.Of(new TuningKey(TunerKind.Terrestrial, Wanted, 0)),
                new ReceptionResult(clock.GetUtcNow(), true, tuner == deviceId ? 30 : 10),
                () => false
            );
        }
    }

    private static async Task<TunerSession> StartedAsync(Task<SessionStart> starting)
    {
        SessionStart start = await starting.WaitAsync(Deadlock);

        Assert.True(start.TryGetSession(out TunerSession? session), $"{start.Refusal}: {start.Detail}");

        return session;
    }

    private static async Task<SessionStart> RefusedAsync(Task<SessionStart> starting)
    {
        SessionStart start = await starting.WaitAsync(Deadlock);

        Assert.False(start.TryGetSession(out _), "The request was served.");

        return start;
    }

    private async Task<TunerSession> ACloseThatHangsOnAsync(TunerSessionManager manager, string deviceId)
    {
        TunerSession before = await StartedAsync(manager.BeginAsync(Asking("before", Elsewhere, deviceId)));

        hardware.WhileClosing = closed =>
        {
            if (closed == deviceId)
            {
                closing.Set();
                closeMayEnd.Wait(Deadlock);
            }
        };
        before.Stop();
        await Task.Run(() => Assert.True(closing.Wait(Deadlock)));

        return before;
    }

    private async Task LetTheCloseEndAsync(TunerSession before)
    {
        hardware.WhileClosing = null;
        closeMayEnd.Set();
        await before.Completion.WaitAsync(Deadlock);
    }

    private (ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) HoldTheNextOpen()
    {
        var reached = new ManualResetEventSlim(false);
        var mayEnd = new ManualResetEventSlim(false);

        hardware.WhileCreating = _ =>
        {
            hardware.WhileCreating = null;
            reached.Set();
            mayEnd.Wait(Deadlock);
        };

        return (reached, mayEnd);
    }

    private static async Task LetTheOpenEndAsync((ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) held)
    {
        await Task.Run(() => Assert.True(held.Reached.Wait(Deadlock)));
        held.MayEnd.Set();
    }

    private TunerAllocationView On(TunerSessionManager manager, string deviceId) =>
        manager.Allocations().Single(tuner => tuner.DeviceId == deviceId);

    private int TimesDecidedAgain(string sessionId) =>
        log.Lines.Count(line => line.Contains($"Session {sessionId} ", StringComparison.Ordinal) && line.Contains(DecidedAgain, StringComparison.Ordinal));

    private static async Task StopAsync(params TunerSession[] sessions)
    {
        foreach (TunerSession session in sessions)
        {
            session.Stop();
            await session.Completion.WaitAsync(Deadlock);
        }
    }

    [Fact]
    public async Task ARiderWhoseHostStopsBeforeTheRideBeginsTakesTheTunerItselfRatherThanBeingRefused()
    {
        TunerSessionManager manager = Manager("north");
        HeldContinuations leaderTurns = new();
        HeldContinuations riderTurns = new();
        (ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) held = HoldTheNextOpen();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider")));

        Assert.Equal(2, On(manager, "north").Sinks.Count);

        await LetTheOpenEndAsync(held);
        leaderTurns.RunUntil(() => leading.IsCompleted);
        TunerSession leader = await StartedAsync(leading);
        await StopAsync(leader);

        riderTurns.RunUntil(() => riding.IsCompleted);
        TunerSession rider = await StartedAsync(riding);

        Assert.Equal("north", rider.DeviceId);
        Assert.Null(rider.RidesOn);
        Assert.Equal(1, TimesDecidedAgain("rider"));
        Assert.Empty(hardware.Overlaps);

        await StopAsync(rider);
    }

    [Fact]
    public async Task TwoRidersWhoseWaitsEndBeforeTheirHostMovesAllEndOnOneOpenOfAnotherTuner()
    {
        Prefer("north");
        TunerSessionManager manager = Manager("north", "south");
        TunerSession before = await ACloseThatHangsOnAsync(manager, "north");
        HeldContinuations leaderTurns = new();
        HeldContinuations firstTurns = new();
        HeldContinuations secondTurns = new();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> first = firstTurns.Begin(() => manager.BeginAsync(Asking("first")));
        Task<SessionStart> second = secondTurns.Begin(() => manager.BeginAsync(Asking("second")));

        Assert.Equal(3, On(manager, "north").Sinks.Count);

        clock.AdvanceElsewhere(HandOver);
        firstTurns.RunUntil(() => first.IsCompleted);
        secondTurns.RunUntil(() => second.IsCompleted);
        leaderTurns.RunUntil(() => leading.IsCompleted);

        TunerSession firstRider = await StartedAsync(first);
        TunerSession secondRider = await StartedAsync(second);
        TunerSession leader = await StartedAsync(leading);

        Assert.Equal("south", firstRider.DeviceId);
        Assert.Null(firstRider.RidesOn);
        Assert.Same(firstRider, secondRider.RidesOn);
        Assert.Same(firstRider, leader.RidesOn);
        Assert.Equal(1, hardware.Happened.Count(what => what is "opened south 33"));
        Assert.Empty(hardware.Overlaps);
        Assert.Equal(1, TimesDecidedAgain("first"));
        Assert.Equal(1, TimesDecidedAgain("second"));
        Assert.Equal(Start + HandOver, clock.GetUtcNow());

        await StopAsync(secondRider, leader, firstRider);
        await LetTheCloseEndAsync(before);
    }

    [Fact]
    public async Task ARiderWhoseHostIsItselfRefusedIsRefusedOnlyWhenItsOwnTurnFindsNoTunerEither()
    {
        Prefer("north");
        TunerSessionManager manager = Manager("north", "south");
        TunerSession other = await StartedAsync(manager.BeginAsync(Asking("other", Elsewhere, "south")));
        TunerSession before = await ACloseThatHangsOnAsync(manager, "north");
        HeldContinuations leaderTurns = new();
        HeldContinuations riderTurns = new();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider")));

        clock.AdvanceElsewhere(HandOver);
        riderTurns.RunUntil(() => riding.IsCompleted);
        leaderTurns.RunUntil(() => leading.IsCompleted);

        SessionStart riderRefused = await RefusedAsync(riding);
        SessionStart leaderRefused = await RefusedAsync(leading);

        Assert.Equal(SessionRefusal.NoDeviceFree, riderRefused.Refusal);
        Assert.Equal(SessionRefusal.NoDeviceFree, leaderRefused.Refusal);
        Assert.Equal(1, TimesDecidedAgain("rider"));
        Assert.Empty(On(manager, "north").Sinks);
        Assert.Equal([SessionId.Parse("other")], On(manager, "south").Sinks);

        await StopAsync(other);
        await LetTheCloseEndAsync(before);
    }

    [Fact]
    public async Task ARiderWhoseRequestIsWithdrawnWhileItsRideFallsThroughIsNotDecidedAgain()
    {
        Prefer("north");
        TunerSessionManager manager = Manager("north", "south");
        TunerSession before = await ACloseThatHangsOnAsync(manager, "north");
        HeldContinuations leaderTurns = new();
        HeldContinuations riderTurns = new();
        using var withdrawn = new CancellationTokenSource();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider"), withdrawn.Token));

        clock.AdvanceElsewhere(HandOver);
        await withdrawn.CancelAsync();
        riderTurns.RunWhatIsHeld();

        Assert.True(riding.IsCanceled, $"{riding.Status}");
        Assert.Equal([SessionId.Parse("leader")], On(manager, "north").Sinks);
        Assert.Equal(0, TimesDecidedAgain("rider"));

        leaderTurns.RunUntil(() => leading.IsCompleted);
        TunerSession leader = await StartedAsync(leading);

        Assert.Equal("south", leader.DeviceId);
        Assert.Equal([SessionId.Parse("leader")], On(manager, "south").Sinks);

        await StopAsync(leader);
        await LetTheCloseEndAsync(before);
    }

    [Fact]
    public async Task ARiderWhoseHostStoppedIsRefusedWhenEveryTunerIsTakenByTheTimeItIsDecidedAgain()
    {
        TunerSessionManager manager = Manager("north");
        HeldContinuations leaderTurns = new();
        HeldContinuations riderTurns = new();
        (ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) held = HoldTheNextOpen();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider")));

        await LetTheOpenEndAsync(held);
        leaderTurns.RunUntil(() => leading.IsCompleted);
        await StopAsync(await StartedAsync(leading));
        TunerSession other = await StartedAsync(manager.BeginAsync(Asking("other", Elsewhere)));

        riderTurns.RunUntil(() => riding.IsCompleted);
        SessionStart refused = await RefusedAsync(riding);

        Assert.Equal(SessionRefusal.NoDeviceFree, refused.Refusal);
        Assert.Equal(1, TimesDecidedAgain("rider"));
        Assert.Equal([SessionId.Parse("other")], On(manager, "north").Sinks);

        await StopAsync(other);
    }

    [Fact]
    public async Task ARiderDecidedAgainWaitsNoLongerInAllThanItsFirstRideWouldHave()
    {
        TunerSessionManager manager = Manager("north");
        HeldContinuations leaderTurns = new();
        HeldContinuations riderTurns = new();
        HeldContinuations otherTurns = new();
        (ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) leaderOpen = HoldTheNextOpen();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider")));

        await LetTheOpenEndAsync(leaderOpen);
        leaderTurns.RunUntil(() => leading.IsCompleted);
        clock.AdvanceElsewhere(HandOver / 2);
        await StopAsync(await StartedAsync(leading));
        (ManualResetEventSlim Reached, ManualResetEventSlim MayEnd) otherOpen = HoldTheNextOpen();
        Task<SessionStart> another = otherTurns.Begin(() => manager.BeginAsync(Asking("other")));
        otherTurns.RunUntil(() => otherOpen.Reached.IsSet);

        riderTurns.RunWhatArrivesNext();

        Assert.False(riding.IsCompleted);
        Assert.Equal(1, TimesDecidedAgain("rider"));
        Assert.Contains(SessionId.Parse("rider"), On(manager, "north").Sinks);

        clock.AdvanceElsewhere(HandOver / 2);
        riderTurns.RunWhatIsHeld();

        Assert.True(riding.IsCompleted, $"The rider was still waiting at {clock.GetUtcNow():O}, the end of the wait its first ride was allowed.");
        Assert.Equal(SessionRefusal.NoDeviceFree, (await RefusedAsync(riding)).Refusal);
        Assert.Equal(Start + HandOver, clock.GetUtcNow());

        await LetTheOpenEndAsync(otherOpen);
        otherTurns.RunUntil(() => another.IsCompleted);
        await StopAsync(await StartedAsync(another));
    }

    [Fact]
    public async Task ARiderIsDecidedAgainOnlySoManyTimesBeforeItIsRefused()
    {
        TunerSessionManager manager = Manager("north", "south", "east");
        using var opensMayEnd = new ManualResetEventSlim(false);
        hardware.WhileCreating = _ => opensMayEnd.Wait(Deadlock);
        HeldContinuations hostTurns = new();
        HeldContinuations riderTurns = new();
        string[] tuners = ["north", "south", "east"];

        Task<SessionStart>[] hosts = [.. tuners.Select(tuner => hostTurns.Begin(() => manager.BeginAsync(Asking($"{tuner}-host", Wanted, tuner))))];
        Task<SessionStart> riding = riderTurns.Begin(() => manager.BeginAsync(Asking("rider")));

        clock.AdvanceElsewhere(HandOver);
        riderTurns.RunUntil(() => riding.IsCompleted);

        SessionStart refused = await RefusedAsync(riding);

        Assert.Equal(SessionRefusal.DeviceUnavailable, refused.Refusal);
        Assert.Contains("'east-host' that 'rider' would have ridden on the device 'east' is not reading it", refused.Detail, StringComparison.Ordinal);
        Assert.Equal(TunerSessionManager.RidesDecidedAgain, TimesDecidedAgain("rider"));
        Assert.All(tuners, tuner => Assert.DoesNotContain(SessionId.Parse("rider"), On(manager, tuner).Sinks));

        hardware.WhileCreating = null;
        opensMayEnd.Set();
        hostTurns.RunUntil(() => hosts.All(host => host.IsCompleted));

        foreach (Task<SessionStart> host in hosts)
        {
            await StopAsync(await StartedAsync(host));
        }
    }

    [Fact]
    public async Task ARecordingWhoseWaitToTakeTheSeatEndsBeforeTheOneItTakesItFromMovesTakesAnotherTunerRatherThanBeingRefused()
    {
        Prefer("north");
        TunerSessionManager manager = Manager("north", "south");
        TunerSession before = await ACloseThatHangsOnAsync(manager, "north");
        HeldContinuations leaderTurns = new();
        HeldContinuations recorderTurns = new();

        Task<SessionStart> leading = leaderTurns.Begin(() => manager.BeginAsync(Asking("leader")));
        Task<SessionStart> recording = recorderTurns.Begin(() => manager.BeginAsync(Recording("recorder")));

        Assert.Equal(SessionId.Parse("recorder"), On(manager, "north").Holder);
        Assert.Equal(2, On(manager, "north").Sinks.Count);

        clock.AdvanceElsewhere(HandOver);
        recorderTurns.RunUntil(() => recording.IsCompleted);
        leaderTurns.RunUntil(() => leading.IsCompleted);

        TunerSession recorder = await StartedAsync(recording);
        TunerSession leader = await StartedAsync(leading);

        Assert.Equal("south", recorder.DeviceId);
        Assert.Null(recorder.RidesOn);
        Assert.Same(recorder, leader.RidesOn);
        Assert.Equal(1, hardware.Happened.Count(what => what is "opened south 33"));
        Assert.Empty(hardware.Overlaps);
        Assert.Equal(1, TimesDecidedAgain("recorder"));

        await StopAsync(leader, recorder);
        await LetTheCloseEndAsync(before);
    }

    private static StartSessionRequest Recording(string sessionId) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Recording,
            Tuning = new TuningRequest(TunerKind.Terrestrial, Wanted, 50001),
            OutputRoot = "primary",
            RecordingId = $"k-{sessionId}",
            EndsAt = Start.AddHours(1),
        };
}
