using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class SessionReplacementTests : IDisposable
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private readonly string root = Directory.CreateTempSubdirectory("puppis-replacement-").FullName;

    private readonly RetuningFactory factory = new();

    private readonly CapturingLogger<TunerSessionManager> log = new();

    private readonly List<TunerSessionManager> managers = [];

    private readonly TunerSessionManager manager;

    public SessionReplacementTests()
    {
        manager = ManagerWriting(log);
    }

    private TunerSessionManager ManagerWriting(ILogger<TunerSessionManager> logger)
    {
        var made = new TunerSessionManager(
            new DriverConfiguration(
                "/run/carina/driver.sock",
                [new OutputRootSettings("primary", root)],
                6,
                new TunerSettings(TunerBackend.Fake),
                [new DeviceSettings("first", DeviceKind.Terrestrial), new DeviceSettings("second", DeviceKind.Terrestrial)]
            ),
            factory,
            TimeProvider.System,
            logger,
            handOverLimit: Deadlock
        );
        managers.Add(made);

        return made;
    }

    public void Dispose()
    {
        foreach (TunerSession session in managers.SelectMany(made => made.Sessions))
        {
            session.Stop();
            session.Completion.Wait(Deadlock);
        }

        Directory.Delete(root, recursive: true);
    }

    private static StartSessionRequest Live(string sessionId, int channel, string? replaces = null) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Live,
            Tuning = new TuningRequest(TunerKind.Terrestrial, channel, 50001),
            ReplacesSessionId = replaces is null ? null : SessionId.Parse(replaces),
        };

    private async Task<TunerSession> Started(StartSessionRequest request)
    {
        SessionStart start = await manager.BeginAsync(request).WaitAsync(Deadlock);

        Assert.True(start.TryGetSession(out TunerSession? session), $"{start.Refusal}: {start.Detail}");

        return session;
    }

    [Fact]
    public async Task AReplacementOnATunerOnlyTheReplacedSessionUsedIsTunedAgainWithoutClosingTheDevice()
    {
        TunerSession old = await Started(Live("old", 55));

        TunerSession replacement = await Started(Live("new", 57, replaces: "old"));

        Assert.Equal(SessionState.Stopped, old.State);
        Assert.Equal("first", replacement.DeviceId);
        Assert.Equal(1, factory.Opens);
        Assert.Equal(["first 57"], factory.Retunes);
        Assert.False(factory.Opened.Single().Disposed);
    }

    [Fact]
    public async Task AReplacementOfASessionAlreadyStoppedRetunesTheTunerItLeftOpen()
    {
        TunerSession old = await Started(Live("old", 55));
        Assert.Equal(SessionStopOutcome.Stopped, await manager.StopAsync(old.SessionId, "the viewer switched", CancellationToken.None).WaitAsync(Deadlock));

        TunerSession replacement = await Started(Live("new", 57, replaces: "old"));

        Assert.Equal("first", replacement.DeviceId);
        Assert.Equal(1, factory.Opens);
        Assert.Equal(["first 57"], factory.Retunes);
    }

    [Fact]
    public async Task AReplacementOfAStoppedSessionWhoseTunerWasTakenSinceIsServedAsAnyOther()
    {
        TunerSession old = await Started(Live("old", 55));
        await manager.StopAsync(old.SessionId, "the viewer switched", CancellationToken.None).WaitAsync(Deadlock);
        TunerSession other = await Started(Live("other", 56) with { DeviceId = "first" });

        TunerSession replacement = await Started(Live("new", 57, replaces: "old"));

        Assert.Equal("first", other.DeviceId);
        Assert.Equal("second", replacement.DeviceId);
        Assert.Empty(factory.Retunes);
    }

    [Fact]
    public async Task AReplacementWhileSomeoneElseWatchesTheSameChannelStopsOnlyTheReplacedSessionAndTakesAnotherTuner()
    {
        TunerSession old = await Started(Live("old", 55));
        TunerSession other = await Started(Live("other", 55));

        TunerSession replacement = await Started(Live("new", 57, replaces: "old"));

        Assert.Equal(SessionState.Stopped, old.State);
        Assert.Equal(SessionState.Active, other.State);
        Assert.Equal("first", other.DeviceId);
        Assert.Equal("second", replacement.DeviceId);
        Assert.Empty(factory.Retunes);
    }

    [Fact]
    public async Task ATunerThatFailsToBeTunedAgainIsClosedAndOpenedAfresh()
    {
        await Started(Live("old", 55));
        factory.RetuneFails = new IOException("the device stopped answering");

        TunerSession replacement = await Started(Live("new", 57, replaces: "old"));

        Assert.Equal("first", replacement.DeviceId);
        Assert.Equal(2, factory.Opens);
        Assert.True(factory.Opened[0].Disposed);
        Assert.False(factory.Opened[1].Disposed);
    }

    [Fact]
    public async Task ATunerThatFailsToBeTunedAgainLeavesOneWarningWithItsExceptionAndHowLongTheAttemptTook()
    {
        await Started(Live("old", 55));
        var failure = new IOException("the device stopped answering");
        StageTimes.Carry(failure, "stream stopped 1.0 ms/2 requests");
        factory.RetuneFails = failure;

        await Started(Live("new", 57, replaces: "old"));

        CapturedLine warning = Assert.Single(log.Saying("could not be tuned to {Channel} while it was open"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Same(failure, warning.Exception);
        Assert.Equal("first", warning.Values["DeviceId"]);
        Assert.Equal("new", warning.Values["SessionId"]);
        Assert.Equal("stream stopped 1.0 ms/2 requests", warning.Values["Stages"]);
    }

    [Fact]
    public async Task ATunerThatFailsToBeTunedAgainWithoutItsTimesBeingTakenSaysTheyWereNotMeasured()
    {
        await Started(Live("old", 55));
        factory.RetuneFails = new IOException("the device stopped answering");

        await Started(Live("new", 57, replaces: "old"));

        Assert.Equal(
            "a time that was not measured",
            Assert.Single(log.Saying("could not be tuned to {Channel} while it was open")).Values["Stages"]
        );
    }

    [Fact]
    public async Task ATunerThatFailsToBeTunedAgainIsClosedEvenWhenTheWarningCannotBeWritten()
    {
        var refusing = new RefusingToWrite<TunerSessionManager>("while it was open");
        TunerSessionManager writing = ManagerWriting(refusing);
        SessionStart old = await writing.BeginAsync(Live("old", 55)).WaitAsync(Deadlock);
        Assert.True(old.TryGetSession(out _), $"{old.Refusal}: {old.Detail}");
        factory.RetuneFails = new IOException("the device stopped answering");

        SessionStart replacement = await writing.BeginAsync(Live("new", 57, replaces: "old")).WaitAsync(Deadlock);

        Assert.False(replacement.TryGetSession(out _));
        Assert.True(factory.Opened[0].Disposed);
    }

    [Fact]
    public async Task ANewChannelThatDoesNotLockIsRefusedAsAnOpenWouldBeAndTheOldOneIsNotTakenUpAgain()
    {
        TunerSession old = await Started(Live("old", 55));
        factory.RetuneFails = new DvbDeviceException("the demodulator did not synchronise", TuningFailure.NoLock);

        SessionStart start = await manager.BeginAsync(Live("new", 57, replaces: "old")).WaitAsync(Deadlock);

        Assert.Equal(SessionRefusal.NoLock, start.Refusal);
        Assert.Equal(SessionState.Stopped, old.State);
        Assert.Equal(1, factory.Opens);
        Assert.True(factory.Opened[0].Disposed);
        Assert.DoesNotContain(manager.Sessions, session => session.State is SessionState.Active);
    }

    [Fact]
    public async Task ARetuneWhoseCallerGaveUpIsStoppedAndLeavesTheTunerFree()
    {
        await Started(Live("old", 55));
        factory.RetuneWaits = true;
        using var leaving = new CancellationTokenSource();

        Task<SessionStart> given = manager.BeginAsync(Live("new", 57, replaces: "old"), leaving.Token);
        Assert.True(factory.RetuneBegan.Wait(Deadlock));
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(Deadlock));
        Assert.True(SpinWait.SpinUntil(() => factory.Opened[0].Disposed, Deadlock));
        Assert.True(SpinWait.SpinUntil(
            () => manager.Allocations().Single(view => view.DeviceId == "first") is { State: TunerAllocationState.Free, InFlight: 0, Closing: 0 },
            Deadlock
        ));
    }

    [Fact]
    public async Task AReplacementNamingASessionThatIsNotLiveLeavesItRunning()
    {
        TunerSession survey = await Started(
            new StartSessionRequest
            {
                SessionId = SessionId.Parse("survey"),
                Purpose = SessionPurpose.Survey,
                Tuning = new TuningRequest(TunerKind.Terrestrial, 55, 50001),
            }
        );

        TunerSession replacement = await Started(Live("new", 57, replaces: "survey"));

        Assert.Equal(SessionState.Active, survey.State);
        Assert.Equal("second", replacement.DeviceId);
        Assert.Empty(factory.Retunes);
    }

    [Fact]
    public async Task AReplacementNamingNoRunningSessionIsServedAsAnyOther()
    {
        TunerSession replacement = await Started(Live("new", 57, replaces: "ghost"));

        Assert.Equal("first", replacement.DeviceId);
        Assert.Empty(factory.Retunes);
    }

    private sealed class RetuningFactory : ITunerDeviceFactory
    {
        private readonly ConcurrentQueue<string> retunes = new();
        private readonly List<ClosableTunerDevice> opened = [];
        private readonly Lock gate = new();

        public Exception? RetuneFails { get; set; }

        public bool RetuneWaits { get; set; }

        public ManualResetEventSlim RetuneBegan { get; } = new();

        public IReadOnlyList<string> Retunes => [.. retunes];

        public IReadOnlyList<ClosableTunerDevice> Opened
        {
            get
            {
                lock (gate)
                {
                    return [.. opened];
                }
            }
        }

        public int Opens => Opened.Count;

        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold)
        {
            var created = new ClosableTunerDevice();

            lock (gate)
            {
                opened.Add(created);
            }

            return created;
        }

        public ITunerDevice Retune(
            ITunerDevice held,
            DeviceSettings device,
            TuningRequest tuning,
            TuneParams? tune,
            HeadHold hold,
            SessionPurpose? purpose,
            CancellationToken stopping
        )
        {
            RetuneBegan.Set();

            if (RetuneWaits)
            {
                Task.Delay(Deadlock, stopping).GetAwaiter().GetResult();
            }

            if (RetuneFails is { } failure)
            {
                throw failure;
            }

            retunes.Enqueue($"{device.Id} {tuning.PhysicalChannel}");

            return held;
        }
    }
}
