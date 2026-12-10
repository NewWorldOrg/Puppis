using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Diagnostics;
using Puppis.Driver.Ipc;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;
using Puppis.Driver.Transport;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class MarkedTunerDevice : ITunerDevice
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim allowed = new(0);
    private readonly SemaphoreSlim parked = new(0);

    private long reads;
    private long parks;
    private int seen;

    public long Reads => Interlocked.Read(ref reads);

    public long Parks => Interlocked.Read(ref parks);

    public long Overflows { get; set; }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref parks);
        parked.Release();
        allowed.Wait(cancellationToken);

        long taken = Interlocked.Increment(ref reads);
        byte[] packet = new byte[TsPacketReader.PacketLength];

        packet[0] = 0x47;
        packet[1] = 0x01;
        packet[2] = 0x00;
        packet[3] = (byte)(0x10 | (taken % 16));

        for (int offset = 4; offset < packet.Length; offset++)
        {
            packet[offset] = (byte)taken;
        }

        return packet;
    }

    public static int MarkOf(byte[] packet) => packet[4];

    public bool Disposed { get; private set; }

    public void Allow(int chunks) => allowed.Release(chunks);

    public void AwaitParkedBefore(int read)
    {
        while (seen < read)
        {
            Assert.True(
                parked.Wait(Deadlock),
                $"Nothing settled before read {seen + 1}; the tuner is being read by nobody."
            );

            seen++;
        }
    }

    public void Dispose() => Disposed = true;
}

public sealed class SeatedTunerDevice(SessionSubscription seat) : ITunerDevice
{
    public long Overflows { get; set; }

    public byte[] Read(int count, CancellationToken cancellationToken) =>
        seat.Reader.ReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    public void Dispose() { }
}

public sealed class BlockingTunerDeviceFactory(ITunerDevice device) : ITunerDeviceFactory
{
    private readonly SemaphoreSlim asked = new(0);
    private readonly SemaphoreSlim released = new(0);

    public ITunerDevice Create(DeviceSettings settings, TuningRequest tuning, TuneParams? tune, HeadHold hold)
    {
        asked.Release();
        released.Wait();

        return device;
    }

    public void AwaitAsking(TimeSpan within) =>
        Assert.True(asked.Wait(within), "Nothing ever asked this factory to open a tuner.");

    public void LetGo() => released.Release();
}

public sealed class RecallingRecordingWriter(string path) : IRecordingWriter
{
    private readonly SemaphoreSlim written = new(0);
    private readonly Lock gate = new();
    private readonly List<int> marks = [];

    private long bytesWritten;

    public string Path { get; } = path;

    public long BytesWritten => Interlocked.Read(ref bytesWritten);

    public IReadOnlyList<int> Marks
    {
        get
        {
            lock (gate)
            {
                return [.. marks];
            }
        }
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            marks.Add(bytes[4]);
        }

        Interlocked.Add(ref bytesWritten, bytes.Length);
        written.Release();
    }

    public void AwaitChunks(int count, TimeSpan within)
    {
        for (int taken = 0; taken < count; taken++)
        {
            Assert.True(
                written.Wait(within),
                $"The recording was handed {taken} chunks and never the {count} it was waiting for."
            );
        }
    }

    public void Dispose() { }
}

public sealed class RecallingRecordingWriterFactory : IRecordingWriterFactory
{
    public RecallingRecordingWriter? Last { get; private set; }

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        Last = new RecallingRecordingWriter(
            System.IO.Path.Combine(recordingsDirectory, $"{recordingId}.ts")
        );

        return Last;
    }
}

public sealed class FailOnCueRecordingWriter(string path) : IRecordingWriter
{
    private long bytesWritten;
    private int failing;

    public string Path { get; } = path;

    public long BytesWritten => Interlocked.Read(ref bytesWritten);

    public bool Disposed { get; private set; }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (Volatile.Read(ref failing) is 1)
        {
            throw new IOException("No space left on device");
        }

        Interlocked.Add(ref bytesWritten, bytes.Length);
    }

    public void FailFromHereOn() => Volatile.Write(ref failing, 1);

    public void Dispose() => Disposed = true;
}

public sealed class OneBrittleRecordingWriterFactory(string brittleRecordingId)
    : IRecordingWriterFactory
{
    public FailOnCueRecordingWriter? Brittle { get; private set; }

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        string path = System.IO.Path.Combine(recordingsDirectory, $"{recordingId}.ts");

        if (recordingId != brittleRecordingId)
        {
            return new CountingRecordingWriter(path);
        }

        Brittle = new FailOnCueRecordingWriter(path);

        return Brittle;
    }
}

public sealed class SeatSwapTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan NoPatience = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan FarLongerThanThisTestWaits = TimeSpan.FromMinutes(5);

    private readonly string root = Directory.CreateTempSubdirectory("carina-seat-").FullName;
    private readonly ManualTimeProvider clock = new(Start);

    public void Dispose() => Directory.Delete(root, recursive: true);

    private DriverConfiguration Configuration =>
        new(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", root)],
            6,
            new TunerSettings(TunerBackend.Fake),
            [
                new DeviceSettings("adapter0", DeviceKind.Terrestrial),
                new DeviceSettings("adapter1", DeviceKind.Terrestrial),
            ]
        );

    private TunerSessionManager Manager(
        ITunerDeviceFactory? devices = null,
        IRecordingWriterFactory? writers = null,
        TimeSpan? handOverLimit = null
    ) =>
        new(
            Configuration,
            devices ?? new ScriptedTunerDeviceFactory(),
            clock,
            NullLogger<TunerSessionManager>.Instance,
            recordingWriters: writers,
            handOverLimit: handOverLimit
        );

    private static StartSessionRequest Request(string sessionId, SessionPurpose purpose) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = purpose,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 55, 50001),
            OutputRoot = purpose is SessionPurpose.Recording ? "primary" : null,
            RecordingId = purpose is SessionPurpose.Recording ? $"k-{sessionId}" : null,
            EndsAt = Start.AddHours(1),
        };

    private static TunerSession Started(TunerSessionManager manager, StartSessionRequest request)
    {
        SessionStart start = manager.Begin(request);

        Assert.True(start.TryGetSession(out TunerSession? session), start.Detail);

        return session;
    }

    private static bool IsHeldBy(TunerSessionManager manager, string sessionId) =>
        manager.Allocations().Any(tuner => tuner.Holder == SessionId.Parse(sessionId));

    private static void StopAll(params TunerSession[] sessions)
    {
        foreach (TunerSession session in sessions)
        {
            session.Stop();
        }

        foreach (TunerSession session in sessions)
        {
            session.WaitForEnd(Deadlock);
        }
    }

    private TunerSession Watching(ITunerDevice device, TimeProvider? on = null) =>
        new(
            SessionId.Parse("watching"),
            SessionPurpose.Live,
            "adapter0",
            device,
            Start,
            Start.AddHours(1),
            on ?? clock,
            chunkSize: TsPacketReader.PacketLength
        );

    [Fact]
    public async Task ASessionToldToReadElsewhereLeavesTheTunerAloneFromThereOn()
    {
        var device = new MarkedTunerDevice();
        using TunerSession watching = Watching(device);
        using var seats = new SessionBroadcaster();

        SessionSubscription viewer = watching.Broadcaster.Subscribe(SubscriberKind.Viewer);

        watching.Start();
        device.AwaitParkedBefore(1);
        device.Allow(1);
        device.AwaitParkedBefore(2);

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);
        int waitingBefore = clock.Waiting;
        Task<bool> handOver = watching.ReadFromInsteadAsync(new SeatedTunerDevice(seat), null, seat, Deadlock);

        Assert.Equal(waitingBefore + 1, clock.Waiting);
        Assert.False(handOver.IsCompleted);
        Assert.Equal(1, device.Reads);
        Assert.Equal(2, device.Parks);

        device.Allow(1);

        Assert.True(await handOver.WaitAsync(Deadlock));

        seats.Publish(Marked(9));

        Assert.Equal([1, 2, 9], Taken(viewer, 3));
        Assert.Equal(2, device.Reads);
        Assert.True(device.Disposed);
    }

    [Fact]
    public void ASessionThatWillNotComeOutOfItsReadKeepsTheTuner()
    {
        var device = new HeldOpenTunerDevice();
        using TunerSession watching = Watching(device);
        using var seats = new SessionBroadcaster();

        watching.Start();

        Assert.True(device.Reading.Wait(Deadlock));

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);

        Assert.False(
            watching.ReadFromInstead(new SeatedTunerDevice(seat), null, seat, NoPatience)
        );
        Assert.Equal(SessionState.Active, watching.State);
        Assert.Null(watching.RidesOn);

        device.LetGo();

        Assert.True(watching.ReadFromInstead(new SeatedTunerDevice(seat), null, seat, Deadlock));
    }

    [Fact]
    public async Task ASessionThatHasEndedTurnsANewStreamDownRatherThanSittingOnIt()
    {
        var device = new ScriptedTunerDevice();
        TunerSession watching = Watching(device);
        using var seats = new SessionBroadcaster();

        watching.Start();
        watching.Stop();
        watching.WaitForEnd(Deadlock);

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);
        Task<bool> handOver = Task.Run(() =>
            watching.ReadFromInstead(
                new SeatedTunerDevice(seat),
                null,
                seat,
                FarLongerThanThisTestWaits
            )
        );

        Assert.False(await handOver.WaitAsync(Deadlock));

        watching.Dispose();
    }

    [Fact]
    public async Task TheHandOverIsAnsweredWhenTheReaderMovesAndNotWhenPatienceRunsOut()
    {
        var clockOfItsOwn = new SteppedTimeProvider(Start);
        var device = new MarkedTunerDevice();
        using TunerSession watching = Watching(device, clockOfItsOwn);
        using var seats = new SessionBroadcaster();

        watching.Start();
        device.AwaitParkedBefore(1);

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);
        Task<bool> handOver = Task.Run(() =>
            watching.ReadFromInstead(
                new SeatedTunerDevice(seat),
                null,
                seat,
                FarLongerThanThisTestWaits
            )
        );

        clockOfItsOwn.AwaitSomethingWaitingOnTheClock(Deadlock);
        device.Allow(1);

        Assert.True(await handOver.WaitAsync(Deadlock));
        Assert.Equal(Start, clockOfItsOwn.GetUtcNow());
    }

    [Fact]
    public void WhatTheNewSeatDropsIsWhatTheSessionReports()
    {
        var device = new ScriptedTunerDevice();
        using TunerSession watching = Watching(device);
        using var seats = new SessionBroadcaster(viewerCapacity: 1);

        watching.Start();

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);

        seats.Publish(Marked(1));
        seats.Publish(Marked(2));
        seats.Publish(Marked(3));

        Assert.Equal(2, seat.DroppedChunks);
        Assert.Equal(0, watching.DroppedChunks);

        Assert.True(watching.ReadFromInstead(new SeatedTunerDevice(seat), null, seat, Deadlock));

        Assert.Equal(2, watching.DroppedChunks);
    }

    [Fact]
    public void TheOverflowsASessionHasAlreadySeenSurviveTheChangeOfSeat()
    {
        var device = new ScriptedTunerDevice { Overflows = 4 };
        using TunerSession watching = Watching(device);
        using var seats = new SessionBroadcaster();

        watching.Start();
        device.Overflows = 7;

        Assert.Equal(3, watching.DeviceOverflows);

        SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);
        var replacement = new SeatedTunerDevice(seat) { Overflows = 10 };

        Assert.True(watching.ReadFromInstead(replacement, null, seat, Deadlock));

        Assert.Equal(3, watching.DeviceOverflows);

        replacement.Overflows = 12;

        Assert.Equal(5, watching.DeviceOverflows);
    }

    [Fact]
    public async Task ASecondAskToReadElsewhereIsTurnedDownWhileTheFirstIsStillWaiting()
    {
        var clockOfItsOwn = new SteppedTimeProvider(Start);
        var device = new MarkedTunerDevice();
        using TunerSession watching = Watching(device, clockOfItsOwn);
        using var first = new SessionBroadcaster();
        using var second = new SessionBroadcaster();

        SessionSubscription viewer = watching.Broadcaster.Subscribe(SubscriberKind.Viewer);

        watching.Start();
        device.AwaitParkedBefore(1);

        SessionSubscription firstSeat = first.Subscribe(SubscriberKind.Piggyback);
        Task<bool> asked = Task.Run(() =>
            watching.ReadFromInstead(
                new SeatedTunerDevice(firstSeat),
                null,
                firstSeat,
                FarLongerThanThisTestWaits
            )
        );

        clockOfItsOwn.AwaitSomethingWaitingOnTheClock(Deadlock);

        SessionSubscription secondSeat = second.Subscribe(SubscriberKind.Piggyback);
        Task<bool> askedAgain = Task.Run(() =>
            watching.ReadFromInstead(
                new SeatedTunerDevice(secondSeat),
                null,
                secondSeat,
                FarLongerThanThisTestWaits
            )
        );

        Assert.False(await askedAgain.WaitAsync(Deadlock));

        device.Allow(1);

        Assert.True(await asked.WaitAsync(Deadlock));

        first.Publish(Marked(7));
        second.Publish(Marked(8));

        Assert.Equal([1, 7], Taken(viewer, 2));
    }

    [Fact]
    public async Task NoHandOverIsEverSettledByMoreThanOneOfTheClaimsRacingForIt()
    {
        const int racers = 4;
        const int handOvers = 1_000;

        SettledOnce[] settled =
        [
            .. Enumerable.Range(0, handOvers).Select(_ => new SettledOnce()),
        ];

        int arrived = 0;
        int go = 0;
        int settledThem = 0;

        Task[] racing =
        [
            .. Enumerable.Range(0, racers)
                .Select(_ =>
                    Task.Factory.StartNew(
                        () =>
                        {
                            int mine = 0;

                            for (int handOver = 0; handOver < handOvers; handOver++)
                            {
                                Interlocked.Increment(ref arrived);

                                while (Volatile.Read(ref go) <= handOver)
                                {
                                    Thread.SpinWait(1);
                                }

                                if (settled[handOver].TrySettle())
                                {
                                    mine++;
                                }
                            }

                            Interlocked.Add(ref settledThem, mine);
                        },
                        TaskCreationOptions.LongRunning
                    )
                ),
        ];

        for (int handOver = 0; handOver < handOvers; handOver++)
        {
            while (Volatile.Read(ref arrived) < (handOver + 1) * racers)
            {
                Thread.SpinWait(1);
            }

            Volatile.Write(ref go, handOver + 1);
        }

        await Task.WhenAll(racing).WaitAsync(Deadlock);

        Assert.Equal(handOvers, settledThem);
        Assert.All(settled, one => Assert.True(one.IsSettled));
    }

    [Fact]
    public void WhoeverIsTooLateToSettleWaitsForTheOneThatGotThereFirst()
    {
        var settled = new SettledOnce();

        Assert.True(settled.TrySettle());

        bool? lateSettled = null;
        var late = new Thread(() => lateSettled = settled.SettleUnlessAnotherAlreadyHas()) { IsBackground = true };

        late.Start();

        Assert.True(SpinWait.SpinUntil(() => late.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Deadlock));
        Assert.Null(lateSettled);

        settled.HasFinished();

        Assert.True(late.Join(Deadlock));
        Assert.False(lateSettled);
    }

    [Fact]
    public async Task TheFirstToSettleWaitsForNobody()
    {
        var settled = new SettledOnce();

        Task<bool> first = Task.Run(settled.SettleUnlessAnotherAlreadyHas);

        Assert.True(await first.WaitAsync(Deadlock));
        Assert.True(settled.IsSettled);
    }

    [Fact]
    public void AHandOverIsEitherTakenUpOrGivenUpAndNeverBoth()
    {
        using TunerSession theOneItWouldReadThrough = Watching(new ScriptedTunerDevice());

        for (int round = 0; round < 200; round++)
        {
            var device = new MarkedTunerDevice();

            device.Allow(100_000);

            using TunerSession watching = Watching(device);
            using var seats = new SessionBroadcaster();

            watching.Start();
            device.AwaitParkedBefore(1);

            SessionSubscription seat = seats.Subscribe(SubscriberKind.Piggyback);

            bool takenUp = watching.ReadFromInstead(
                new SeatedTunerDevice(seat),
                theOneItWouldReadThrough,
                seat,
                TimeSpan.Zero
            );

            Assert.Equal(takenUp, watching.RidesOn is not null);

            watching.Stop();
            watching.WaitForEnd(Deadlock);
        }
    }

    [Fact]
    public void ARecordingArrivingOnAWatchedChannelTakesTheTunerAndTheWatcherRidesOnIt()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));
        TunerSession recording = Started(manager, Request("s-2", SessionPurpose.Recording));

        Assert.Equal(watching.DeviceId, recording.DeviceId);
        Assert.Same(recording, watching.RidesOn);
        Assert.Null(recording.RidesOn);
        Assert.Equal([SubscriberKind.Piggyback], recording.Broadcaster.KindsInUse);
        Assert.Empty(watching.Broadcaster.KindsInUse);

        StopAll(recording, watching);
    }

    [Fact]
    public void TheRecordingThatTookTheTunerKeepsTheWindowItAskedForAndCanBeGivenMore()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(
            manager,
            Request("s-1", SessionPurpose.Live) with { EndsAt = Start.AddMinutes(30) }
        );
        TunerSession recording = Started(
            manager,
            Request("s-2", SessionPurpose.Recording) with { EndsAt = Start.AddMinutes(60) }
        );

        Assert.Equal(Start.AddMinutes(60), recording.EndsAt);

        SessionExtension longer = manager.Extend(
            recording.SessionId,
            new ExtendSessionRequest { EndsAt = Start.AddMinutes(90) }
        );

        Assert.Equal(SessionExtendOutcome.Extended, longer.Outcome);
        Assert.Equal(Start.AddMinutes(90), recording.EndsAt);
        Assert.Equal(
            Start.AddMinutes(90),
            SessionViews.Of(recording, new DriverHello(DriverProtocol.Version, "instance", [])).EndsAt
        );

        StopAll(recording, watching);
    }

    [Fact]
    public void TheWatcherHandedDownIsNotToldItsSessionEnded()
    {
        var hello = new DriverHello(DriverProtocol.Version, "instance", []);
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));

        SessionSubscription viewer = watching.Broadcaster.Subscribe(SubscriberKind.Viewer);

        TunerSession recording = Started(manager, Request("s-2", SessionPurpose.Recording));

        Assert.Same(recording, watching.RidesOn);
        Assert.Equal(SessionState.Active, watching.State);
        Assert.Equal(SessionStopReason.Running, watching.StopReason);
        Assert.False(watching.Concluded);
        Assert.Null(watching.FailureCause);
        Assert.False(viewer.IsDisconnected);
        Assert.Equal(1, watching.Broadcaster.SubscriberCount);

        SessionSnapshot snapshot = SessionViews.Of(watching, hello);

        Assert.Equal(SessionId.Parse("s-1"), snapshot.SessionId);
        Assert.Equal(SessionState.Active, snapshot.State);
        Assert.Equal("adapter0", snapshot.DeviceId);
        Assert.False(snapshot.Concluded);
        Assert.Contains(
            SessionViews.All(manager, hello),
            listed => listed.SessionId == watching.SessionId && listed.State is SessionState.Active
        );

        StopAll(recording, watching);
    }

    [Fact]
    public async Task NoByteOfTheStreamIsReadTwiceOrLostWhenTheSeatChangesHands()
    {
        var device = new MarkedTunerDevice();
        var writers = new RecallingRecordingWriterFactory();
        TunerSessionManager manager = Manager(new OneTunerDeviceFactory(device), writers);

        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));
        SessionSubscription viewer = watching.Broadcaster.Subscribe(SubscriberKind.Viewer);

        device.AwaitParkedBefore(1);
        device.Allow(2);
        device.AwaitParkedBefore(3);

        int waitingBefore = clock.Waiting;
        Task<SessionStart> begun = manager.BeginAsync(Request("s-2", SessionPurpose.Recording));

        Assert.True(SpinWait.SpinUntil(() => clock.Waiting > waitingBefore, Deadlock));
        Assert.True(IsHeldBy(manager, "s-2"));
        Assert.False(begun.IsCompleted);
        Assert.Equal(2, device.Reads);
        Assert.Equal(3, device.Parks);

        while (watching.RidesOn is null)
        {
            long parks = device.Parks;

            device.Allow(1);

            Assert.True(SpinWait.SpinUntil(() => watching.RidesOn is not null || device.Parks > parks, Deadlock));
        }

        SessionStart start = await begun.WaitAsync(Deadlock);

        Assert.True(start.TryGetSession(out TunerSession? recording), start.Detail);
        Assert.Same(recording, watching.RidesOn);

        int lastTheWatcherTook = (int)device.Reads;

        device.Allow(2);

        Assert.NotNull(writers.Last);
        writers.Last.AwaitChunks(2, Deadlock);

        IReadOnlyList<int> recorded = writers.Last.Marks;
        int[] unbroken = [.. Enumerable.Range(recorded[0], recorded.Count)];
        int[] everythingTheTunerGave = [.. Enumerable.Range(1, recorded[^1])];

        Assert.Equal(lastTheWatcherTook + 1, recorded[0]);
        Assert.Equal(unbroken, recorded);
        Assert.Equal(everythingTheTunerGave, Taken(viewer, recorded[^1]));

        StopAll(recording, watching);
    }

    [Fact]
    public void AnotherRecordingArrivingLaterRidesOnTheOneHoldingTheTuner()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));
        TunerSession recording = Started(manager, Request("s-2", SessionPurpose.Recording));
        TunerSession second = Started(manager, Request("s-3", SessionPurpose.Recording));

        Assert.Same(recording, second.RidesOn);
        Assert.Same(recording, watching.RidesOn);
        Assert.Null(recording.RidesOn);
        Assert.Equal(
            [SubscriberKind.Piggyback, SubscriberKind.Recording],
            recording.Broadcaster.KindsInUse.OrderBy(kind => kind).ToArray()
        );

        StopAll(second, recording, watching);
    }

    [Fact]
    public async Task TheDrainStopsTheWatcherAndLeavesTheRecordingRunning()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));
        TunerSession recording = Started(manager, Request("s-2", SessionPurpose.Recording));

        Task draining = manager.DrainAsync(CancellationToken.None);

        watching.WaitForEnd(Deadlock);

        Assert.Equal(SessionState.Stopped, watching.State);
        Assert.Equal(SessionState.Active, recording.State);
        Assert.False(draining.IsCompleted);

        clock.Advance(TimeSpan.FromHours(2));

        await draining.WaitAsync(Deadlock);

        Assert.Equal(SessionState.Stopped, recording.State);
        Assert.Equal(SessionStopReason.EndTimeReached, recording.StopReason);
    }

    [Fact]
    public void TheRecordingIsRefusedWhenTheWatcherWillNotComeOutOfItsRead()
    {
        var device = new HeldOpenTunerDevice();
        var writers = new CountingRecordingWriterFactory();
        TunerSessionManager manager = Manager(
            new OneTunerDeviceFactory(device),
            writers,
            handOverLimit: NoPatience
        );

        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));

        Assert.True(device.Reading.Wait(Deadlock));

        SessionStart refused = manager.Begin(Request("s-2", SessionPurpose.Recording));

        Assert.Equal(SessionRefusal.DeviceBusy, refused.Refusal);
        Assert.Contains("s-1", refused.Detail, StringComparison.Ordinal);
        Assert.Null(watching.RidesOn);
        Assert.Equal(SessionState.Active, watching.State);
        Assert.False(manager.TryGet(SessionId.Parse("s-2"), out _));
        Assert.Single(manager.Sessions);
        Assert.Equal(1, writers.Opened);
        Assert.NotNull(writers.Last);
        Assert.True(
            writers.Last.Disposed,
            "The recording that was turned away left its file open behind it."
        );

        SessionStart again = manager.Begin(Request("s-2", SessionPurpose.Recording));

        Assert.Equal(SessionRefusal.DeviceBusy, again.Refusal);

        device.LetGo();
        StopAll(watching);
    }

    [Fact]
    public void NothingIsTakenFromAnybodyWhileTheDriverIsShuttingDown()
    {
        var device = new HeldOpenTunerDevice();
        TunerSessionManager manager = Manager(new OneTunerDeviceFactory(device));
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));

        manager.EnterDraining();

        SessionStart refused = manager.Begin(Request("s-2", SessionPurpose.Recording));

        Assert.Equal(SessionRefusal.Draining, refused.Refusal);
        Assert.Null(watching.RidesOn);
        Assert.Equal(SessionState.Active, watching.State);

        device.LetGo();
        StopAll(watching);
    }

    [Fact]
    public async Task TwoRecordingsArrivingAtOnceLeaveOneHoldingTheTunerAndOneRidingOnIt()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));

        using var both = new Barrier(2);

        Task<SessionStart>[] begun = [.. new[] { "s-2", "s-3" }
            .Select(sessionId =>
                Task.Run(() =>
                {
                    both.SignalAndWait();

                    return manager.Begin(Request(sessionId, SessionPurpose.Recording));
                })
            )];

        SessionStart[] started = await Task.WhenAll(begun);

        TunerSession[] running = [.. started.Select(start => start.Session).OfType<TunerSession>()];

        Assert.NotEmpty(running);
        Assert.Equal(1, running.Count(session => session.RidesOn is null));

        TunerSession holder = running.Single(session => session.RidesOn is null);

        Assert.Same(holder, watching.RidesOn);
        Assert.All(running, session => Assert.NotSame(watching, session.RidesOn));
        Assert.Equal(SessionState.Active, watching.State);

        StopAll([.. running, watching]);
    }

    [Fact]
    public void EveryRecordingInItsTurnTakesTheTunerFromTheWatcherOnIt()
    {
        var device = new ScriptedTunerDevice();
        var tuners = new OneTunerDeviceFactory(device);
        var writers = new CountingRecordingWriterFactory();
        TunerSessionManager manager = Manager(tuners, writers);

        for (int round = 0; round < 30; round++)
        {
            TunerSession watching = Started(
                manager,
                Request($"w-{round}", SessionPurpose.Live)
            );
            TunerSession recording = Started(
                manager,
                Request($"r-{round}", SessionPurpose.Recording)
            );

            Assert.Null(recording.RidesOn);
            Assert.Same(recording, watching.RidesOn);
            Assert.Equal(watching.DeviceId, recording.DeviceId);

            StopAll(watching, recording);
        }

        Assert.Equal(30, writers.Opened);
        Assert.Equal(1, tuners.Created);
        Assert.False(device.Disposed);
    }

    [Fact]
    public void TheWatcherHandedDownKeepsTheWindowItAskedForPastTheRecording()
    {
        var hello = new DriverHello(DriverProtocol.Version, "instance", []);
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(
            manager,
            Request("s-1", SessionPurpose.Live) with { EndsAt = Start.AddHours(1) }
        );
        TunerSession recording = Started(
            manager,
            Request("s-2", SessionPurpose.Recording) with { EndsAt = Start.AddMinutes(20) }
        );

        Assert.Equal(Start.AddHours(1), watching.EndsAt);
        Assert.Equal(Start.AddHours(1), SessionViews.Of(watching, hello).EndsAt);
        Assert.Equal(Start.AddMinutes(20), recording.EndsAt);

        StopAll(recording, watching);
    }

    [Fact]
    public void TheWatcherHandedDownKeepsItsOwnWindowWhenThatIsTheShorterOne()
    {
        TunerSessionManager manager = Manager();
        TunerSession watching = Started(
            manager,
            Request("s-1", SessionPurpose.Live) with { EndsAt = Start.AddMinutes(20) }
        );
        TunerSession recording = Started(
            manager,
            Request("s-2", SessionPurpose.Recording) with { EndsAt = Start.AddHours(1) }
        );

        Assert.Equal(Start.AddMinutes(20), watching.EndsAt);
        Assert.Equal(Start.AddHours(1), recording.EndsAt);

        StopAll(recording, watching);
    }

    [Fact]
    public void TheWatcherIsNotEndedAsARecordingThatCouldNotBeWritten()
    {
        var diagnostics = new DiagnosticsStore(clock);
        var manager = new TunerSessionManager(
            Configuration,
            new ScriptedTunerDeviceFactory(),
            clock,
            NullLogger<TunerSessionManager>.Instance,
            diagnostics: diagnostics,
            recordingWriters: new BrittleRecordingWriterFactory()
        );

        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));
        TunerSession recording = Started(manager, Request("s-2", SessionPurpose.Recording));

        recording.WaitForEnd(Deadlock);
        watching.WaitForEnd(Deadlock);

        Assert.Equal(SessionStopReason.RecordingFailed, recording.StopReason);
        Assert.NotEqual(SessionStopReason.RecordingFailed, watching.StopReason);
        Assert.DoesNotContain(
            "did not take the stream",
            watching.FailureCause?.Message ?? string.Empty,
            StringComparison.Ordinal
        );
        Assert.Contains(
            diagnostics.Snapshot(),
            entry =>
                entry.Reason is DiagnosticReason.RecordingWriteFailed
                && entry.SessionId == recording.SessionId
        );
        Assert.DoesNotContain(
            diagnostics.Snapshot(),
            entry =>
                entry.Reason is DiagnosticReason.RecordingWriteFailed
                && entry.SessionId == watching.SessionId
        );
    }

    [Fact]
    public async Task TheRecordingWaitsForTheWatcherToBeReadingBeforeTakingItsSeat()
    {
        var tuners = new BlockingTunerDeviceFactory(new ScriptedTunerDevice());
        TunerSessionManager manager = Manager(tuners, handOverLimit: Deadlock);

        Task<SessionStart> watcher = Task.Run(() =>
            manager.BeginAsync(Request("s-1", SessionPurpose.Live))
        );

        tuners.AwaitAsking(Deadlock);

        int waitingBefore = clock.Waiting;
        Task<SessionStart> taker = Task.Run(() =>
            manager.BeginAsync(Request("s-2", SessionPurpose.Recording))
        );

        Assert.True(SpinWait.SpinUntil(() => clock.Waiting > waitingBefore, Deadlock));
        Assert.True(IsHeldBy(manager, "s-2"));
        Assert.False(taker.IsCompleted);

        tuners.LetGo();

        SessionStart watched = await watcher.WaitAsync(Deadlock);
        SessionStart took = await taker.WaitAsync(Deadlock);

        Assert.True(watched.TryGetSession(out TunerSession? watching), watched.Detail);
        Assert.True(took.TryGetSession(out TunerSession? recording), took.Detail);
        Assert.Same(recording, watching.RidesOn);

        StopAll(recording, watching);
    }

    [Fact]
    public async Task TheRecordingIsRefusedWhenTheTunerNeverBecomesReadyToBeTakenOver()
    {
        TimeSpan patience = TimeSpan.FromMinutes(10);
        var clockOfItsOwn = new SteppedTimeProvider(Start);
        var tuners = new BlockingTunerDeviceFactory(new ScriptedTunerDevice());
        var manager = new TunerSessionManager(
            Configuration,
            tuners,
            clockOfItsOwn,
            NullLogger<TunerSessionManager>.Instance,
            handOverLimit: patience
        );

        Task<SessionStart> watcher = Task.Run(() =>
            manager.BeginAsync(Request("s-1", SessionPurpose.Live))
        );

        tuners.AwaitAsking(Deadlock);

        int waitingBefore = clockOfItsOwn.Waiting;
        Task<SessionStart> taker = Task.Run(() =>
            manager.BeginAsync(Request("s-2", SessionPurpose.Recording))
        );

        Assert.True(SpinWait.SpinUntil(() => clockOfItsOwn.Waiting > waitingBefore, Deadlock));
        clockOfItsOwn.Advance(patience - TimeSpan.FromSeconds(1));

        Assert.Equal(waitingBefore + 1, clockOfItsOwn.Waiting);
        Assert.False(taker.IsCompleted);

        clockOfItsOwn.Advance(TimeSpan.FromSeconds(2));

        SessionStart refused = await taker.WaitAsync(Deadlock);

        Assert.Equal(SessionRefusal.DeviceUnavailable, refused.Refusal);
        Assert.Contains("s-1", refused.Detail, StringComparison.Ordinal);
        Assert.False(manager.TryGet(SessionId.Parse("s-2"), out _));

        tuners.LetGo();

        SessionStart watched = await watcher.WaitAsync(Deadlock);

        Assert.True(watched.TryGetSession(out TunerSession? watching), watched.Detail);

        StopAll(watching);
    }

    [Fact]
    public async Task TheHandOverIsGivenUpWhenTheLimitTheDriverWasGivenRunsOutAndNotBefore()
    {
        var patience = TimeSpan.FromMinutes(10);
        var clockOfItsOwn = new SteppedTimeProvider(Start);
        var device = new HeldOpenTunerDevice();
        var manager = new TunerSessionManager(
            Configuration,
            new OneTunerDeviceFactory(device),
            clockOfItsOwn,
            NullLogger<TunerSessionManager>.Instance,
            handOverLimit: patience
        );

        TunerSession watching = Started(manager, Request("s-1", SessionPurpose.Live));

        Assert.True(device.Reading.Wait(Deadlock));

        int waitingBefore = clockOfItsOwn.Waiting;
        Task<SessionStart> taker = Task.Run(() =>
            manager.BeginAsync(Request("s-2", SessionPurpose.Recording))
        );

        Assert.True(SpinWait.SpinUntil(() => clockOfItsOwn.Waiting > waitingBefore, Deadlock));
        clockOfItsOwn.Advance(patience - TimeSpan.FromSeconds(1));

        Assert.Equal(waitingBefore + 1, clockOfItsOwn.Waiting);
        Assert.False(taker.IsCompleted);

        clockOfItsOwn.Advance(TimeSpan.FromSeconds(2));

        SessionStart refused = await taker.WaitAsync(Deadlock);

        Assert.Equal(SessionRefusal.DeviceBusy, refused.Refusal);
        Assert.Contains(patience.ToString(), refused.Detail, StringComparison.Ordinal);

        device.LetGo();
        StopAll(watching);
    }

    [Fact]
    public void ARecordingRidingOnAnotherIsNotEndedByTheHostsOwnWriteFailure()
    {
        var writers = new OneBrittleRecordingWriterFactory("k-s-1");
        var diagnostics = new DiagnosticsStore(clock);
        var manager = new TunerSessionManager(
            Configuration,
            new ScriptedTunerDeviceFactory(),
            clock,
            NullLogger<TunerSessionManager>.Instance,
            diagnostics: diagnostics,
            recordingWriters: writers
        );

        TunerSession host = Started(manager, Request("s-1", SessionPurpose.Recording));
        TunerSession rider = Started(manager, Request("s-2", SessionPurpose.Recording));

        Assert.Same(host, rider.RidesOn);
        Assert.Contains(SubscriberKind.Recording, host.Broadcaster.KindsInUse);
        Assert.NotNull(writers.Brittle);

        writers.Brittle.FailFromHereOn();

        host.WaitForEnd(Deadlock);

        Assert.Equal(SessionStopReason.RecordingFailed, host.StopReason);

        StopAll(rider);

        Assert.Equal(SessionState.Stopped, rider.State);
        Assert.Null(rider.FailureCause);
        Assert.DoesNotContain(
            diagnostics.Snapshot(),
            entry => entry.SessionId == rider.SessionId
        );
    }

    [Fact]
    public void TheWatcherHandedDownTakesTheTunerBackWhenTheRecordingEnds()
    {
        TunerSessionManager manager = Manager(writers: new CountingRecordingWriterFactory());
        TunerSession watching = Started(
            manager,
            Request("s-1", SessionPurpose.Live) with { EndsAt = Start.AddHours(1) }
        );
        TunerSession recording = Started(
            manager,
            Request("s-2", SessionPurpose.Recording) with { EndsAt = Start.AddMinutes(20) }
        );

        Assert.Same(recording, watching.RidesOn);
        Assert.Equal(Start.AddHours(1), watching.EndsAt);

        clock.Advance(TimeSpan.FromMinutes(21));

        recording.WaitForEnd(Deadlock);

        Assert.Equal(SessionState.Stopped, recording.State);
        Assert.Equal(SessionStopReason.EndTimeReached, recording.StopReason);

        StopAll(watching);

        Assert.Equal(SessionState.Stopped, watching.State);
        Assert.Equal(SessionStopReason.Requested, watching.StopReason);
        Assert.Null(watching.FailureCause);
    }

    [Fact]
    public void ASessionCutOffFromTheStreamItRodeTakesUpWhatItWasOfferedInstead()
    {
        using var host = new TunerSession(
            SessionId.Parse("host"),
            SessionPurpose.Live,
            "adapter0",
            new ScriptedTunerDevice(),
            Start,
            Start.AddHours(1),
            clock
        );

        SessionSubscription seat = host.Broadcaster.Subscribe(SubscriberKind.Piggyback);
        var replacement = new MarkedTunerDevice();

        using TunerSession watching = Watching(new PiggybackTunerDevice(host, seat));

        watching.Start();

        Assert.True(watching.ReadFromInsteadOnceThisStreamEnds(replacement, null, null));

        host.Broadcaster.Close(null, SessionStopReason.EndTimeReached);

        replacement.AwaitParkedBefore(1);

        Assert.Equal(SessionState.Active, watching.State);

        StopAll(watching);

        Assert.Equal(SessionState.Stopped, watching.State);
        Assert.Null(watching.FailureCause);
    }

    [Fact]
    public void ASessionCutOffFromTheStreamItRodeWithNothingOfferedEndsIncomplete()
    {
        using var host = new TunerSession(
            SessionId.Parse("host"),
            SessionPurpose.Live,
            "adapter0",
            new ScriptedTunerDevice(),
            Start,
            Start.AddHours(1),
            clock
        );

        SessionSubscription seat = host.Broadcaster.Subscribe(SubscriberKind.Piggyback);

        using TunerSession watching = Watching(new PiggybackTunerDevice(host, seat));

        watching.Start();
        host.Broadcaster.Close(null, SessionStopReason.Unspecified);
        watching.WaitForEnd(Deadlock);

        Assert.Equal(SessionState.Failed, watching.State);
        Assert.Contains(
            "incomplete",
            watching.FailureCause?.Message ?? string.Empty,
            StringComparison.Ordinal
        );
    }

    private static byte[] Marked(byte mark)
    {
        byte[] packet = new byte[TsPacketReader.PacketLength];

        packet[0] = 0x47;
        packet[4] = mark;

        return packet;
    }

    private static IReadOnlyList<int> Taken(SessionSubscription seat, int count)
    {
        var marks = new List<int>();

        for (int taken = 0; taken < count; taken++)
        {
            byte[] chunk = seat
                .Reader.ReadAsync()
                .AsTask()
                .WaitAsync(Deadlock)
                .GetAwaiter()
                .GetResult();

            marks.Add(MarkedTunerDevice.MarkOf(chunk));
        }

        return marks;
    }
}
