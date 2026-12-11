using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class SessionLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private static readonly TuningKey Here = new(TunerKind.Terrestrial, 55, TuningKey.WholeStream);

    private readonly string root = Directory.CreateTempSubdirectory("puppis-session-log-").FullName;

    private readonly ManualTimeProvider clock = new(Start);

    private readonly CapturingLogger<TunerSessionManager> log = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private DriverConfiguration Configuration(int shutdownGraceHours = 6) =>
        new(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", root)],
            shutdownGraceHours,
            new TunerSettings(TunerBackend.Fake),
            [new DeviceSettings("adapter0", DeviceKind.Terrestrial)]
        );

    private TunerSessionManager Manager(
        ITunerDeviceFactory? factory = null,
        IRecordingWriterFactory? writers = null,
        TimeSpan? letGoLimit = null,
        ITunerDeviceCheck? check = null,
        TimeSpan? tunerGrace = null,
        int shutdownGraceHours = 6,
        TimeSpan? hardStopLimit = null,
        ILogger<TunerSessionManager>? logger = null
    ) =>
        new(
            Configuration(shutdownGraceHours),
            factory ?? new ScriptedTunerDeviceFactory(),
            clock,
            logger ?? log,
            hardStopLimit: hardStopLimit,
            recordingWriters: writers ?? new CountingRecordingWriterFactory(),
            tunerGrace: tunerGrace,
            letGoLimit: letGoLimit,
            handOverLimit: Deadlock,
            deviceCheck: check
        );

    private static StartSessionRequest Request(string sessionId, SessionPurpose purpose, int channel = 55) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = purpose,
            Tuning = new TuningRequest(TunerKind.Terrestrial, channel, 50001),
            OutputRoot = purpose is SessionPurpose.Recording ? "primary" : null,
            EndsAt = purpose is SessionPurpose.Recording ? Start.AddHours(1) : null,
            RecordingId = purpose is SessionPurpose.Recording ? $"k-{sessionId}" : null,
        };

    private static TunerSession Started(TunerSessionManager manager, string sessionId, SessionPurpose purpose, int channel = 55)
    {
        SessionStart start = manager.Begin(Request(sessionId, purpose, channel));

        Assert.True(start.TryGetSession(out TunerSession? session), $"{start.Refusal}: {start.Detail}");

        return session;
    }

    private static async Task<TunerSession> EndedAsync(TunerSession session)
    {
        await session.Completion.WaitAsync(Deadlock);

        return session;
    }

    private static async Task StoppedAsync(params TunerSession[] sessions)
    {
        foreach (TunerSession session in sessions)
        {
            session.Stop();
            await session.Completion.WaitAsync(Deadlock);
        }
    }

    private CapturedLine TheLineAbout(string partOfTheTemplate, string sessionId) =>
        Assert.Single(log.Saying(partOfTheTemplate), line => Equals(line.Values["SessionId"], sessionId));

    private static string Counted(SessionCounters counted) =>
        $"({counted.Packets} packets, {counted.TransportErrors} transport errors, {counted.Drops} drops, "
        + $"{counted.Duplicates} duplicates, {counted.Discontinuities} discontinuities, "
        + $"{counted.ScrambledPackets} scrambled packets, {counted.DiscardedBytes} discarded bytes, "
        + $"{counted.Resyncs} resyncs, {counted.DeviceOverflows} device overflows, {counted.LockLosses} lock losses)";

    private static void CarriesTheCounts(SessionCounters counted, CapturedLine line)
    {
        Assert.Equal(counted.Packets, line.Values["Packets"]);
        Assert.Equal(counted.TransportErrors, line.Values["TransportErrors"]);
        Assert.Equal(counted.Drops, line.Values["Drops"]);
        Assert.Equal(counted.Duplicates, line.Values["Duplicates"]);
        Assert.Equal(counted.Discontinuities, line.Values["Discontinuities"]);
        Assert.Equal(counted.ScrambledPackets, line.Values["ScrambledPackets"]);
        Assert.Equal(counted.DiscardedBytes, line.Values["DiscardedBytes"]);
        Assert.Equal(counted.Resyncs, line.Values["Resyncs"]);
        Assert.Equal(counted.DeviceOverflows, line.Values["DeviceOverflows"]);
        Assert.Equal(counted.LockLosses, line.Values["LockLosses"]);
    }

    private static byte[] APacketMarkedAsATransportError()
    {
        byte[] packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = 0x81;
        packet[3] = 0x10;

        return packet;
    }

    private sealed class HandsOutOverAndOver(byte[] pattern) : ITunerDeviceFactory
    {
        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
            new Repeating(pattern);

        private sealed class Repeating(byte[] pattern) : ITunerDevice
        {
            private int offset;

            public long Overflows => 0;

            public byte[] Read(int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte[] bytes = new byte[count];
                for (int index = 0; index < count; index++)
                {
                    bytes[index] = pattern[offset];
                    offset = (offset + 1) % pattern.Length;
                }

                return bytes;
            }

            public void Dispose() { }
        }
    }

    private sealed class OpensNothing(Exception failure) : ITunerDeviceFactory
    {
        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
            throw failure;
    }

    private sealed class ReadsButWillNotClose(int channel) : ITunerDevice
    {
        private readonly FakeTunerDevice inner = new(channel);

        public long Overflows => inner.Overflows;

        public byte[] Read(int count, CancellationToken cancellationToken) => inner.Read(count, cancellationToken);

        public void Dispose()
        {
            inner.Dispose();

            throw new IOException("the frontend would not close");
        }
    }

    private sealed class OpensWhatWillNotClose : ITunerDeviceFactory
    {
        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
            new ReadsButWillNotClose(tuning.PhysicalChannel);
    }

    private sealed class CountsWhatItGives : ITunerDeviceFactory
    {
        private long given;

        public long Given => Interlocked.Read(ref given);

        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
            new Counted(this, tuning.PhysicalChannel);

        private sealed class Counted(CountsWhatItGives owner, int channel) : ITunerDevice
        {
            private readonly FakeTunerDevice inner = new(channel);

            public long Overflows => inner.Overflows;

            public byte[] Read(int count, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte[] bytes = inner.Read(count, cancellationToken);
                Interlocked.Add(ref owner.given, bytes.Length);

                return bytes;
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class NothingToCheck : ITunerDeviceCheck
    {
        public void Check(DeviceSettings device)
        {
        }
    }

    [Fact]
    public void ATunerThatDoesNotLockLeavesAWarningThatCarriesTheExceptionAndSaysWhoAskedForWhat()
    {
        TunerSessionManager manager = Manager(new FailingChannelDeviceFactory([55]));

        SessionStart refused = manager.Begin(Request("s-1", SessionPurpose.Live));

        Assert.Equal(SessionRefusal.NoLock, refused.Refusal);

        CapturedLine line = TheLineAbout("could not be opened", "s-1");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(TuningFailure.NoLock, Assert.IsType<DvbDeviceException>(line.Exception).Failure);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(Here, line.Values["Channel"]);
        Assert.Equal("live", line.Values["Purpose"]);
        Assert.Equal(SessionRefusal.NoLock, line.Values["Refusal"]);
        Assert.EndsWith("the request is refused.", line.Message, StringComparison.Ordinal);
        Assert.Empty(log.Saying("started on"));
    }

    [Fact]
    public void ATunerThatCannotBeOpenedAtAllLeavesAnErrorThatCarriesTheException()
    {
        var failure = new IOException("the frontend could not be opened");
        TunerSessionManager manager = Manager(new OpensNothing(failure));

        SessionStart refused = manager.Begin(Request("s-1", SessionPurpose.Recording));

        Assert.Equal(SessionRefusal.DeviceUnavailable, refused.Refusal);

        CapturedLine line = TheLineAbout("could not be opened", "s-1");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(failure, line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal("recording", line.Values["Purpose"]);
        Assert.Equal(SessionRefusal.DeviceUnavailable, line.Values["Refusal"]);
        Assert.Equal("a time that was not measured", line.Values["Stages"]);
        Assert.EndsWith("the request is refused.", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATunerThatCouldNotBeOpenedSaysWhereTheTimeOfTheAttemptWentWhenItsFailureCarriesThat()
    {
        var failure = new IOException("the frontend could not be opened");
        StageTimes.Carry(failure, "bridge 12.0 ms, frontend 340.0 ms");
        TunerSessionManager manager = Manager(new OpensNothing(failure));

        manager.Begin(Request("s-1", SessionPurpose.Recording));

        CapturedLine line = TheLineAbout("could not be opened", "s-1");
        Assert.Same(failure, line.Exception);
        Assert.Equal("bridge 12.0 ms, frontend 340.0 ms", line.Values["Stages"]);
    }

    [Fact]
    public void AScanThatFindsNothingOnAChannelIsOnlyADebugLineBecauseThatIsWhatAScanIsFor()
    {
        TunerSessionManager manager = Manager(new FailingChannelDeviceFactory([55]));

        SessionStart refused = manager.Begin(Request("scan-1", SessionPurpose.Scan));

        Assert.Equal(SessionRefusal.NoLock, refused.Refusal);

        CapturedLine line = TheLineAbout("could not be opened", "scan-1");
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.IsType<DvbDeviceException>(line.Exception);
    }

    [Fact]
    public async Task ASessionThatStartsSaysWhatItIsWhereItReadsAndUntilWhen()
    {
        TunerSessionManager manager = Manager();

        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);

        CapturedLine line = TheLineAbout("started on", "s-1");
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("live", line.Values["Purpose"]);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(Here, line.Values["Channel"]);
        Assert.Equal(session.EndsAt, line.Values["EndsAt"]);
        Assert.Equal("the tuner was opened afresh", line.Values["How"]);
        Assert.False(line.Values.ContainsKey("RecordingId"));
        Assert.EndsWith(" until 2026-08-14T01:00:00.0000000+00:00; the tuner was opened afresh.", line.Message, StringComparison.Ordinal);

        await StoppedAsync(session);
    }

    [Fact]
    public async Task ARecordingThatStartsNamesTheRecordingAndWhereItIsWritten()
    {
        TunerSessionManager manager = Manager();

        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        CapturedLine line = TheLineAbout("started on", "s-1");
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal("recording", line.Values["Purpose"]);
        Assert.Equal("k-s-1", line.Values["RecordingId"]);
        Assert.Equal("primary", line.Values["OutputRoot"]);
        Assert.Equal(session.EndsAt, line.Values["EndsAt"]);
        Assert.Contains(" until 2026-08-13T22:00:00.0000000+00:00, writing the recording k-s-1 under primary; ", line.Message, StringComparison.Ordinal);

        await StoppedAsync(session);
    }

    [Fact]
    public async Task ASessionThatReadsThroughAnotherSaysWhichOne()
    {
        TunerSessionManager manager = Manager();
        TunerSession host = Started(manager, "host", SessionPurpose.Live);

        TunerSession rider = Started(manager, "rider", SessionPurpose.Live);

        Assert.Same(host, rider.RidesOn);

        CapturedLine line = TheLineAbout("started on", "rider");
        Assert.Equal("it reads the stream through", line.Values["How"]);
        Assert.Equal("host", line.Values["Other"]);
        Assert.EndsWith(" until 2026-08-14T01:00:00.0000000+00:00; it reads the stream through session host.", line.Message, StringComparison.Ordinal);

        await StoppedAsync(rider, host);
    }

    [Fact]
    public async Task ARecordingThatTakesTheTunerFromAViewerSaysWhomItTookItFrom()
    {
        TunerSessionManager manager = Manager();
        TunerSession viewer = Started(manager, "viewer", SessionPurpose.Live);

        TunerSession recording = Started(manager, "rec", SessionPurpose.Recording);

        Assert.Null(recording.RidesOn);

        CapturedLine line = TheLineAbout("started on", "rec");
        Assert.Equal("it took the tuner over from", line.Values["How"]);
        Assert.Equal("viewer", line.Values["Other"]);
        Assert.Equal("k-rec", line.Values["RecordingId"]);
        Assert.EndsWith(
            " until 2026-08-13T22:00:00.0000000+00:00, writing the recording k-rec under primary; it took the tuner over from session viewer.",
            line.Message,
            StringComparison.Ordinal
        );

        await StoppedAsync(viewer, recording);
    }

    [Fact]
    public async Task ASessionOnATunerLeftOpenOnItsChannelSaysTheTunerWasAlreadyOpen()
    {
        TunerSessionManager manager = Manager(tunerGrace: TimeSpan.FromMinutes(5));

        await StoppedAsync(Started(manager, "first", SessionPurpose.Live));

        TunerSession second = Started(manager, "second", SessionPurpose.Live);

        Assert.Equal("the tuner was already open on this channel", TheLineAbout("started on", "second").Values["How"]);

        await StoppedAsync(second);
    }

    [Fact]
    public async Task ASessionAskedToRunPastWhatItsPurposeIsGivenSaysBothEndsAsUtcTimesHoweverTheRequestWroteItsOwn()
    {
        TunerSessionManager manager = Manager();
        var asked = new DateTimeOffset(2026, 8, 14, 8, 0, 0, TimeSpan.FromHours(9));

        SessionStart start = manager.Begin(Request("guide", SessionPurpose.Survey) with { EndsAt = asked });

        Assert.True(start.TryGetSession(out TunerSession? session), $"{start.Refusal}: {start.Detail}");

        CapturedLine line = TheLineAbout("asked to run until", "guide");
        Assert.Equal(asked, line.Values["Asked"]);
        Assert.Equal(session.EndsAt, line.Values["Granted"]);
        Assert.Equal(
            "Session guide asked to run until 2026-08-13T23:00:00.0000000+00:00 and was cut to 2026-08-13T21:30:00.0000000+00:00.",
            line.Message
        );

        await StoppedAsync(session);
    }

    [Fact]
    public async Task ARecordingGivenALaterEndSaysTheNewEndAsAUtcTime()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        SessionExtension longer = manager.Extend(
            session.SessionId,
            new ExtendSessionRequest { EndsAt = new DateTimeOffset(2026, 8, 14, 8, 0, 0, TimeSpan.FromHours(9)) }
        );

        Assert.Equal(SessionExtendOutcome.Extended, longer.Outcome);

        CapturedLine line = TheLineAbout("now runs until", "s-1");
        Assert.Equal(session.EndsAt, line.Values["EndsAt"]);
        Assert.Equal("Session s-1 now runs until 2026-08-13T23:00:00.0000000+00:00.", line.Message);

        await StoppedAsync(session);
    }

    [Fact]
    public async Task AViewingHeldNoFurtherThanItsWindowSaysBothEndsAsUtcTimesHoweverTheRequestWroteItsOwn()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);
        var asked = new DateTimeOffset(2026, 8, 14, 16, 0, 0, TimeSpan.FromHours(9));

        clock.Advance(TimeSpan.FromMinutes(30));
        SessionExtension held = manager.Extend(session.SessionId, new ExtendSessionRequest { EndsAt = asked });

        Assert.Equal(SessionExtendOutcome.Extended, held.Outcome);

        CapturedLine line = TheLineAbout("asked to be held until", "s-1");
        Assert.Equal(asked, line.Values["Asked"]);
        Assert.Equal(session.EndsAt, line.Values["Granted"]);
        Assert.Equal(
            "Session s-1 asked to be held until 2026-08-14T07:00:00.0000000+00:00 and was cut to 2026-08-14T01:30:00.0000000+00:00.",
            line.Message
        );

        await StoppedAsync(session);
    }

    [Theory]
    [InlineData(SessionPurpose.Live, "live")]
    [InlineData(SessionPurpose.Survey, "survey")]
    public async Task ASessionThatWritesNoRecordingSaysAsItEndsHowManyBytesItReadFromTheTuner(SessionPurpose purpose, string named)
    {
        var factory = new CountsWhatItGives();
        TunerSessionManager manager = Manager(factory);
        TunerSession session = Started(manager, "s-1", purpose);

        Assert.True(SpinWait.SpinUntil(() => factory.Given > 0, Deadlock), "The session read nothing from its tuner.");
        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        Assert.Equal(0, session.BytesRecorded);
        Assert.Equal(factory.Given, line.Values["BytesRead"]);
        Assert.False(line.Values.ContainsKey("BytesRecorded"));
        Assert.Equal(
            $"Session s-1 ({named}) on adapter0 ended (Requested) after reading {factory.Given} bytes from the tuner {Counted(session.StreamCounts())}.",
            line.Message
        );
    }

    [Fact]
    public async Task ASessionThatWasStoppedSaysWhatItWasAndHowItEnded()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);

        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("live", line.Values["Purpose"]);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(SessionStopReason.Requested, line.Values["StopReason"]);
        Assert.False(line.Values.ContainsKey("RecordingId"));
    }

    [Fact]
    public async Task ARecordingThatEndsNamesTheRecording()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        Assert.Equal("recording", line.Values["Purpose"]);
        Assert.Equal("k-s-1", line.Values["RecordingId"]);
        Assert.Equal(session.BytesRecorded, line.Values["BytesRecorded"]);
        Assert.False(line.Values.ContainsKey("BytesRead"));
        Assert.EndsWith(
            $" after {session.BytesRecorded} bytes of the recording k-s-1 {Counted(session.StreamCounts())}.",
            line.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ARecordingOfASoundStreamEndsAsInformationAndSaysWhatItCounted()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        Assert.True(SpinWait.SpinUntil(() => session.BytesRecorded > 0, Deadlock), "The recording wrote nothing.");
        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        SessionCounters counted = session.StreamCounts();
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.True(counted.Packets > 0, "The session counted no packets.");
        Assert.Equal(0, counted.TransportErrors);
        CarriesTheCounts(counted, line);
        Assert.Equal(
            $"Session s-1 (recording) on adapter0 ended (Requested) after {session.BytesRecorded} bytes of the recording k-s-1 {Counted(counted)}.",
            line.Message
        );
    }

    [Theory]
    [InlineData(SessionPurpose.Recording, "BytesRecorded")]
    [InlineData(SessionPurpose.Live, "BytesRead")]
    public async Task ASessionWhoseTunerGaveMoreTransportErrorsThanSoundPacketsEndsAsAWarningThatSaysSo(
        SessionPurpose purpose,
        string bytesNamed
    )
    {
        TunerSessionManager manager = Manager(new HandsOutOverAndOver(APacketMarkedAsATransportError()));
        TunerSession session = Started(manager, "s-1", purpose);

        Assert.True(
            SpinWait.SpinUntil(() => session.StreamCounts().TransportErrors > 0, Deadlock),
            "The session counted no transport errors."
        );
        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        SessionCounters counted = session.StreamCounts();
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal(0, counted.Packets);
        Assert.IsType<long>(line.Values[bytesNamed]);
        CarriesTheCounts(counted, line);
        Assert.EndsWith($" {Counted(counted)}.", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordingWhoseTunerGaveBytesThatAreNotPacketsEndsAsAWarningThatSaysHowManyWereDiscarded()
    {
        TunerSessionManager manager = Manager(new HandsOutOverAndOver([0x00]));
        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        Assert.True(
            SpinWait.SpinUntil(() => session.StreamCounts().DiscardedBytes > 0, Deadlock),
            "The session discarded nothing."
        );
        await StoppedAsync(session);

        CapturedLine line = TheLineAbout("ended (", "s-1");
        SessionCounters counted = session.StreamCounts();
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.True(counted.DiscardedBytes * 2 > session.BytesRecorded, "Most of what was written should have been discarded.");
        Assert.Equal(session.BytesRecorded, line.Values["BytesRecorded"]);
        CarriesTheCounts(counted, line);
    }

    [Fact]
    public async Task ARecordingThatCouldNotBeWrittenSaysWhichRecordingAndThatTheWritingFailed()
    {
        TunerSessionManager manager = Manager(writers: new BrittleRecordingWriterFactory());

        TunerSession session = await EndedAsync(Started(manager, "s-1", SessionPurpose.Recording));

        Assert.Equal(SessionState.Failed, session.State);

        CapturedLine line = TheLineAbout("failed (", "s-1");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal("No space left on device", Assert.IsType<IOException>(line.Exception).Message);
        CarriesTheCounts(session.StreamCounts(), line);
        Assert.Equal("recording", line.Values["Purpose"]);
        Assert.Equal(SessionStopReason.RecordingFailed, line.Values["StopReason"]);
        Assert.Equal("k-s-1", line.Values["RecordingId"]);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
    }

    [Fact]
    public async Task AViewingThatLostItsTunerSaysThatTheDeviceFailed()
    {
        TunerSessionManager manager = Manager(new ScriptedTunerDeviceFactory(failAfterReads: 3));

        TunerSession session = await EndedAsync(Started(manager, "s-1", SessionPurpose.Live));

        CapturedLine line = TheLineAbout("failed (", "s-1");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(session.FailureCause, line.Exception);
        Assert.Equal("live", line.Values["Purpose"]);
        Assert.Equal(SessionStopReason.DeviceFailed, line.Values["StopReason"]);
        Assert.False(line.Values.ContainsKey("RecordingId"));
        Assert.Equal(3L * TunerSession.DefaultChunkSize, line.Values["BytesRead"]);
        Assert.False(line.Values.ContainsKey("BytesRecorded"));
        CarriesTheCounts(session.StreamCounts(), line);
        Assert.EndsWith(
            $" failed (DeviceFailed) after reading {3L * TunerSession.DefaultChunkSize} bytes from the tuner {Counted(session.StreamCounts())}.",
            line.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ASessionThatGaveItsTunerToSomethingMoreImportantLeavesOneWarningAndNoError()
    {
        TunerSessionManager manager = Manager();
        TunerSession guide = Started(manager, "guide", SessionPurpose.Survey);

        TunerSession recording = Started(manager, "rec", SessionPurpose.Recording, channel: 57);
        await EndedAsync(guide);

        Assert.Equal(SessionStopReason.Preempted, guide.StopReason);

        CapturedLine line = TheLineAbout("gave its tuner up", "guide");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("survey", line.Values["Purpose"]);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(guide.FailureCause!.Message, line.Values["Detail"]);
        Assert.IsType<long>(line.Values["BytesRead"]);
        Assert.False(line.Values.ContainsKey("BytesRecorded"));
        CarriesTheCounts(guide.StreamCounts(), line);
        Assert.StartsWith(
            $"Session guide (survey) on adapter0 gave its tuner up after reading {line.Values["BytesRead"]} bytes from it {Counted(guide.StreamCounts())}: ",
            line.Message,
            StringComparison.Ordinal
        );

        Assert.DoesNotContain(log.Entries, entry => entry.Level is LogLevel.Error);
        Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.Empty(log.Saying("is being cut off"));

        await StoppedAsync(recording);
    }

    [Fact]
    public async Task ARecordingCutShortByShutdownNamesTheRecordingAndCarriesTheException()
    {
        TunerSessionManager manager = Manager(shutdownGraceHours: 0, hardStopLimit: Deadlock);
        TunerSession session = Started(manager, "s-1", SessionPurpose.Recording);

        await manager.StopAsync(CancellationToken.None).WaitAsync(Deadlock);

        Assert.Equal(SessionStopReason.DrainCapReached, session.StopReason);

        CapturedLine line = TheLineAbout("was cut short by shutdown", "s-1");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(session.FailureCause, line.Exception);
        Assert.Equal("recording", line.Values["Purpose"]);
        Assert.Equal("k-s-1", line.Values["RecordingId"]);
        CarriesTheCounts(session.StreamCounts(), line);
    }

    [Fact]
    public async Task TheCountOfFaultsThatDidNotStopASessionIsWrittenWithoutTheExceptionItsOwnLineAlreadyCarried()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);
        var thrown = new InvalidOperationException("a listener broke");

        session.Ended += _ => throw thrown;
        await StoppedAsync(session);

        CapturedLine asItHappened = TheLineAbout("a step that follows from it failed", "s-1");
        Assert.Same(thrown, asItHappened.Exception);

        CapturedLine counted = TheLineAbout("met {FaultCount} faults that did not stop it.", "s-1");
        Assert.Equal(LogLevel.Warning, counted.Level);
        Assert.Null(counted.Exception);
        Assert.Equal(1L, counted.Values["FaultCount"]);
    }

    [Fact]
    public async Task ASessionThatHadNotEndedWhenTheWaitForItRanOutLeavesAWarning()
    {
        var factory = new HeldOpenForOneDeviceFactory("adapter0");
        var real = new TunerSessionManager(
            Configuration(),
            factory,
            TimeProvider.System,
            log,
            letGoLimit: TimeSpan.FromMilliseconds(50)
        );
        TunerSession session = Started(real, "s-1", SessionPurpose.Live);
        Assert.True(factory.Held.Reading.Wait(Deadlock));

        SessionStopOutcome outcome = await real.StopAsync(SessionId.Parse("s-1"), "the viewer left", CancellationToken.None);

        Assert.Equal(SessionStopOutcome.Stopping, outcome);

        CapturedLine line = TheLineAbout("had not ended", "s-1");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(TimeSpan.FromMilliseconds(50), line.Values["Limit"]);

        factory.Held.LetGo();
        await EndedAsync(session);
    }

    [Fact]
    public async Task ACallerThatStoppedWaitingForASessionToEndLeavesNoWarning()
    {
        var factory = new HeldOpenForOneDeviceFactory("adapter0");
        var manager = new TunerSessionManager(Configuration(), factory, TimeProvider.System, log, letGoLimit: Deadlock);
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);
        Assert.True(factory.Held.Reading.Wait(Deadlock));
        using var leaving = new CancellationTokenSource();

        Task<SessionStopOutcome> stopping = manager.StopAsync(SessionId.Parse("s-1"), "the viewer left", leaving.Token);
        await leaving.CancelAsync();

        Assert.Equal(SessionStopOutcome.Stopping, await stopping.WaitAsync(Deadlock));
        Assert.Empty(log.Saying("had not ended"));

        factory.Held.LetGo();
        await EndedAsync(session);
    }

    [Fact]
    public void ATunerFaultedForNotReceivingTwoChannelsCarriesTheLastFailureOnItsLine()
    {
        TunerSessionManager manager = Manager(new FailingChannelDeviceFactory([55, 57]), check: new NothingToCheck());

        manager.Begin(Request("s-1", SessionPurpose.Live, 55));
        manager.Begin(Request("s-2", SessionPurpose.Live, 57));

        CapturedLine line = Assert.Single(log.Saying("one after another"));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(TuningFailure.NoLock, Assert.IsType<DvbDeviceException>(line.Exception).Failure);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(Start + FaultedTunerRecheck.Intervals[0], line.Values["NextTryAt"]);
        Assert.EndsWith(" it is tried again at 2026-08-13T21:01:00.0000000+00:00.", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATunerFaultedWithNothingSetToTryItAgainCarriesTheLastFailureOnItsError()
    {
        TunerSessionManager manager = Manager(new FailingChannelDeviceFactory([55, 57]));

        manager.Begin(Request("s-1", SessionPurpose.Live, 55));
        manager.Begin(Request("s-2", SessionPurpose.Live, 57));

        CapturedLine line = Assert.Single(log.Saying("one after another"));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<DvbDeviceException>(line.Exception);
    }

    [Fact]
    public async Task AReaderTheSessionStoppedWaitingForLeavesAWarningNamingTheSessionAndTheKindOfReader()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);

        Assert.True(session.Broadcaster.TrySubscribe(SubscriberKind.Survey, out SessionSubscription? reader));
        Assert.True(SpinWait.SpinUntil(() => log.Saying("disconnected a {Kind} reader").Count > 0, Deadlock));
        Assert.True(reader.IsDisconnected);

        CapturedLine line = TheLineAbout("disconnected a {Kind} reader", "s-1");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal("survey", line.Values["Kind"]);

        await StoppedAsync(session);
    }

    [Fact]
    public async Task AReaderOfAGuideSessionThatDidNotTakeTheStreamInTimeLeavesAWarningWithTheLimit()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "guide", SessionPurpose.Survey);

        Assert.True(session.Broadcaster.TrySubscribe(SubscriberKind.Survey, out SessionSubscription? reader));
        Assert.True(SpinWait.SpinUntil(() => log.Saying("did not take the stream within").Count > 0, Deadlock));
        Assert.True(reader.IsDisconnected);

        CapturedLine line = TheLineAbout("did not take the stream within", "guide");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal("survey", line.Values["Kind"]);
        Assert.Equal(SessionBroadcaster.DefaultSurveyBlockLimit, line.Values["Limit"]);

        await StoppedAsync(session);
    }

    [Fact]
    public void ARecordingReadingThroughASessionAndCutOffForBeingSlowLeavesNoWarningOnThatSessionBecauseItsOwnEndSaysSo()
    {
        using var host = new TunerSession(
            SessionId.Parse("host"),
            SessionPurpose.Live,
            "adapter0",
            new ScriptedTunerDevice(),
            Start,
            Start.AddHours(1),
            clock,
            logger: log,
            demuxBufferBytes: 1
        );

        Assert.True(host.Broadcaster.TrySubscribe(SubscriberKind.Recording, out SessionSubscription? seat));
        host.Start();

        Assert.True(SpinWait.SpinUntil(() => seat.FellBehind && host.Broadcaster.SubscriberCount is 0, Deadlock));
        host.Stop();
        host.WaitForEnd(Deadlock);

        Assert.Empty(log.Saying("disconnected a {Kind} reader"));
    }

    [Fact]
    public void ATunerTurnedOffAndOnOverTheApiLeavesOneLineForEachChangeAndNoneWhenNothingChanged()
    {
        TunerSessionManager manager = Manager();

        Assert.True(manager.Turn("adapter0", disabled: true));
        Assert.True(manager.Turn("adapter0", disabled: true));
        Assert.True(manager.Turn("adapter0", disabled: false));
        Assert.True(manager.Turn("adapter0", disabled: false));

        IReadOnlyList<CapturedLine> lines = log.Saying("over the API");
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Equal(LogLevel.Information, line.Level));
        Assert.All(lines, line => Assert.Equal("adapter0", line.Values["DeviceId"]));
        Assert.Equal(["disabled", "enabled"], lines.Select(line => line.Values["Change"]));
    }

    [Fact]
    public void ATunerThisDriverDoesNotHaveLeavesNoLineWhenItIsTurnedOff()
    {
        TunerSessionManager manager = Manager();

        Assert.False(manager.Turn("adapter9", disabled: true));

        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task AStepAfterTheEndOfASessionThatFailsIsWrittenOnceWithItsExceptionEvenWhenTheSessionHadAlreadyMetAFault()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);
        var first = new InvalidOperationException("a listener broke as the session was ending");
        var second = new InvalidOperationException("the tuner could not be given back");

        session.Ending += _ => throw first;
        session.Ended += _ => throw second;
        await StoppedAsync(session);

        CapturedLine line = Assert.Single(log.Entries, entry => ReferenceEquals(entry.Exception, second));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal(
            "Session {SessionId} on {DeviceId} was ending, and a step that follows from it failed; the steps after it still ran.",
            line.Template
        );
        Assert.Equal("s-1", line.Values["SessionId"]);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Single(log.Entries, entry => ReferenceEquals(entry.Exception, first));
        Assert.Equal(2L, session.FaultCount);
        Assert.Empty(log.Saying("its measurements are unreliable"));
    }

    [Fact]
    public async Task AFailureOfTheTableAsASessionEndsIsWrittenOnceWithItsExceptionEvenWhenTheSessionHadAlreadyMetAFault()
    {
        var picky = new RefusingToWrite<TunerSessionManager>("Closing the tuner");
        TunerSessionManager manager = Manager(new OpensWhatWillNotClose(), tunerGrace: TimeSpan.Zero, logger: picky);
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);

        session.Ending += _ => throw new InvalidOperationException("a listener broke as the session was ending");
        await StoppedAsync(session);

        CapturedLine line = Assert.Single(picky.Entries, entry => ReferenceEquals(entry.Exception, picky.Thrown));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("a step that follows from it failed", line.Template, StringComparison.Ordinal);
        Assert.Equal("s-1", line.Values["SessionId"]);
        Assert.Equal(0, Assert.Single(manager.Allocations()).Closing);
    }

    [Fact]
    public async Task AnOpenWhoseFailureCouldNotBeWrittenDownStillRefusesTheRequestAndLetsTheTunerGo()
    {
        var picky = new RefusingToWrite<TunerSessionManager>("could not be opened on");
        TunerSessionManager manager = Manager(new OpensNothing(new IOException("the frontend could not be opened")), logger: picky);

        SessionStart refused = await manager.BeginAsync(Request("s-1", SessionPurpose.Live)).WaitAsync(Deadlock);

        Assert.Equal(SessionRefusal.DeviceUnavailable, refused.Refusal);
        Assert.NotEqual(TunerAllocationState.Tuning, Assert.Single(manager.Allocations()).State);
    }

    [Fact]
    public async Task ShutdownStillStopsEverySessionWhenItCouldNotWriteThatItAskedThemTo()
    {
        var picky = new RefusingToWrite<TunerSessionManager>("was asked to stop");
        TunerSessionManager manager = Manager(logger: picky);
        TunerSession one = Started(manager, "s-1", SessionPurpose.Live);
        TunerSession other = Started(manager, "s-2", SessionPurpose.Live);

        Exception thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.StopAsync(CancellationToken.None).WaitAsync(Deadlock)
        );

        Assert.Same(picky.Thrown, thrown);
        await Task.WhenAll(one.Completion, other.Completion).WaitAsync(Deadlock);
        Assert.Equal(SessionStopReason.Requested, one.StopReason);
        Assert.Equal(SessionStopReason.Requested, other.StopReason);
    }

    [Fact]
    public async Task ShutdownSaysOfEachSessionItStopsThatItWasTheDriverThatAskedItTo()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Started(manager, "s-1", SessionPurpose.Live);

        await manager.StopAsync(CancellationToken.None).WaitAsync(Deadlock);

        CapturedLine asked = TheLineAbout("was asked to stop", "s-1");
        Assert.Equal(LogLevel.Information, asked.Level);
        Assert.Equal("the driver is stopping", asked.Values["Reason"]);
        Assert.Equal(SessionStopReason.Requested, session.StopReason);
    }
}
