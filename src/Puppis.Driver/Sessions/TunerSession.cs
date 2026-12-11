using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Diagnostics;
using Puppis.Driver.Recording;
using Puppis.Driver.Transport;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Sessions;

public sealed record SignalQualityWatch(
    TimeSpan Interval,
    Action<TunerSession, SignalQualitySample>? LockLost = null
);

public sealed class TunerSession : IDisposable
{
    public const int DefaultChunkSize = TsPacketReader.PacketLength * 100;
    public const long FaultReportInterval = 1000;

    private sealed class Handover(
        ITunerDevice replacement,
        TunerSession? host,
        SessionSubscription? seat,
        bool onlyOnceTheStreamEnds
    )
    {
        private readonly SettledOnce settled = new();

        public ITunerDevice Replacement { get; } = replacement;

        public bool OnlyOnceTheStreamEnds { get; } = onlyOnceTheStreamEnds;

        public TunerSession? Host { get; } = host;

        public SessionSubscription? Seat { get; } = seat;

        public Task TakenUp => settled.Finished;

        public bool TryTakeUp() => settled.TrySettle();

        public void HasBeenTakenUp() => settled.HasFinished();

        public bool TryGiveUp() => settled.SettleUnlessAnotherAlreadyHas();
    }

    private readonly SignalQualityReader? quality;
    private readonly IRecordingWriter? recordingWriter;
    private readonly TimeProvider timeProvider;
    private readonly ILogger? logger;
    private readonly DiagnosticsStore? diagnostics;
    private readonly TsPacketReader packetReader = new();
    private readonly long createdAt;
    private readonly int chunkSize;
    private readonly Lock gate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource completion = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly ManualResetEventSlim seatIsMine;

    private ITunerDevice device;
    private SessionSubscription? seat;
    private long overflowsBefore;
    private long overflowsCarried;
    private Handover? handover;

    private Thread? loop;
    private SessionState state;
    private SessionStopReason stopReason;
    private Exception? failureCause;
    private Exception? firstFault;
    private string? takenBecause;
    private long faultCount;
    private long endsAtTicks;
    private long firstWrittenAtTicks;
    private long discardedBytes;
    private long resyncs;
    private long bytesRead;
    private int finished;
    private long headHandedOnAt;
    private volatile bool headHandedOn;

    public TunerSession(
        SessionId sessionId,
        SessionPurpose purpose,
        string deviceId,
        ITunerDevice device,
        DateTimeOffset startedAt,
        DateTimeOffset endsAt,
        TimeProvider timeProvider,
        IRecordingWriter? recordingWriter = null,
        int chunkSize = DefaultChunkSize,
        ILogger? logger = null,
        string? outputRoot = null,
        string? recordingId = null,
        DiagnosticsStore? diagnostics = null,
        SignalQualityWatch? watch = null,
        TuneParams? tune = null,
        TunerSession? ridesOn = null,
        SessionSubscription? seat = null,
        int demuxBufferBytes = TunerSettings.DefaultDemuxBufferBytes,
        bool takesTheSeatFromAnother = false
    )
    {
        if (endsAt <= startedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endsAt),
                $"A session ends after it starts; got {endsAt:O} against {startedAt:O}."
            );
        }

        SessionId = sessionId;
        Purpose = purpose;
        DeviceId = deviceId;
        Tune = tune;
        OutputRoot = outputRoot;
        RecordingId = recordingId;
        RidesOn = ridesOn;
        this.seat = seat;
        StartedAt = startedAt;
        endsAtTicks = endsAt.UtcTicks;
        this.device = device;
        overflowsBefore = device.Overflows;
        this.recordingWriter = recordingWriter;
        this.timeProvider = timeProvider;
        createdAt = timeProvider.GetTimestamp();
        this.chunkSize = chunkSize;
        this.logger = logger;
        this.diagnostics = diagnostics;
        state = SessionState.Requested;
        stopReason = SessionStopReason.Running;
        seatIsMine = new ManualResetEventSlim(!takesTheSeatFromAnother);
        Broadcaster = new SessionBroadcaster(
            surveyBlockLimit: SessionPurposes.ReadsEveryPacket(purpose)
                ? SessionBroadcaster.DefaultSurveyBlockLimit
                : TimeSpan.Zero,
            report: RecordFault,
            recordingBlockLimit: purpose is SessionPurpose.Recording
                ? TimeSpan.Zero
                : RecordingBackPressure.WithinTheDemuxWindow(demuxBufferBytes),
            viewerFallingBehind: NoteViewerLoss,
            readerCutOff: NoteTheReaderCutOff
        );

        if (watch is not null && device.Quality is { } source)
        {
            quality = new SignalQualityReader(
                source,
                timeProvider,
                watch.Interval,
                sample => ReportLostLock(sample, watch.LockLost),
                RecordFault
            );
        }
    }

    public SessionId SessionId { get; }

    public SessionPurpose Purpose { get; }

    public string DeviceId { get; }

    public string? OutputRoot { get; }

    public string? RecordingId { get; }

    public TunerSession? RidesOn { get; private set; }

    public TuneParams? Tune { get; }

    public DateTimeOffset StartedAt { get; }

    public TimeSpan SinceCreated => timeProvider.GetElapsedTime(createdAt);

    public TimeSpan? SinceTheHeadWasHandedOn =>
        headHandedOn ? timeProvider.GetElapsedTime(Volatile.Read(ref headHandedOnAt)) : null;

    public DateTimeOffset EndsAt => new(Interlocked.Read(ref endsAtTicks), TimeSpan.Zero);

    public SessionState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    public SessionStopReason StopReason
    {
        get
        {
            lock (gate)
            {
                return stopReason;
            }
        }
    }

    public Exception? FailureCause
    {
        get
        {
            lock (gate)
            {
                return failureCause;
            }
        }
    }

    public Exception? FirstFault
    {
        get
        {
            lock (gate)
            {
                return firstFault;
            }
        }
    }

    public long FaultCount => Interlocked.Read(ref faultCount);

    public long DroppedChunks
    {
        get
        {
            lock (gate)
            {
                return seat?.DroppedChunks ?? 0;
            }
        }
    }

    public IReadOnlyList<ViewerLoss> ViewerLosses => Broadcaster.ViewerLosses;

    public long DiscardedBytes => Interlocked.Read(ref discardedBytes);

    public long Resyncs => Interlocked.Read(ref resyncs);

    public long DeviceOverflows
    {
        get
        {
            lock (gate)
            {
                return overflowsCarried + Math.Max(0, device.Overflows - overflowsBefore);
            }
        }
    }

    public SignalQualitySample? Quality => quality?.Latest;

    public IReadOnlyList<double> CarrierToNoiseReadings => quality?.CarrierToNoiseReadings ?? [];

    public bool HasHeldTheLock => quality?.HasHeldTheLock ?? false;

    public long LockLosses => quality?.LockLosses ?? 0;

    public bool Concluded => completion.Task.IsCompleted;

    public SessionBroadcaster Broadcaster { get; }

    public ContinuityCounterTracker Counters { get; } = new();

    public SessionCounters StreamCounts() =>
        Counters.Snapshot() with
        {
            DiscardedBytes = DiscardedBytes,
            Resyncs = Resyncs,
            DeviceOverflows = DeviceOverflows,
            LockLosses = LockLosses,
        };

    public long BytesRecorded => recordingWriter?.BytesWritten ?? 0;

    public DateTimeOffset? AppendedAfter => recordingWriter?.AppendedAfter;

    public DateTimeOffset? FirstWrittenAt
    {
        get
        {
            long ticks = Interlocked.Read(ref firstWrittenAtTicks);

            return ticks is 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public string? RecordingPath => recordingWriter?.Path;

    public Task Completion => completion.Task;

    public event Action<TunerSession>? Ended;

    public event Action<TunerSession>? Ending;

    public void Start()
    {
        lock (gate)
        {
            if (state is not SessionState.Requested)
            {
                throw new InvalidOperationException(
                    $"A session starts once; '{SessionId}' is already {state}."
                );
            }

            state = SessionState.Active;
        }

        var thread = new Thread(Run) { IsBackground = true, Name = $"session-{SessionId}" };

        try
        {
            thread.Start();
        }
        catch (Exception error)
        {
            Finish(SessionState.Failed, SessionStopReason.DeviceFailed, error);
            throw;
        }

        loop = thread;
    }

    public bool Extend(DateTimeOffset newEndsAt)
    {
        lock (gate)
        {
            if (state is not (SessionState.Requested or SessionState.Active))
            {
                return false;
            }

            if (newEndsAt.UtcTicks <= endsAtTicks)
            {
                return false;
            }

            Interlocked.Exchange(ref endsAtTicks, newEndsAt.UtcTicks);

            return true;
        }
    }

    public async Task<bool> ReadFromInsteadAsync(
        ITunerDevice replacement,
        TunerSession? host,
        SessionSubscription? takenSeat,
        TimeSpan within
    )
    {
        if (Offer(replacement, host, takenSeat, onlyOnceTheStreamEnds: false) is not { } asked)
        {
            return false;
        }

        if (await AnsweredAsync(asked.TakenUp, within) || !asked.TryGiveUp())
        {
            return true;
        }

        lock (gate)
        {
            if (ReferenceEquals(handover, asked))
            {
                handover = null;
            }
        }

        return false;
    }

    public bool ReadFromInsteadOnceThisStreamEnds(
        ITunerDevice replacement,
        TunerSession? host,
        SessionSubscription? takenSeat
    ) => Offer(replacement, host, takenSeat, onlyOnceTheStreamEnds: true) is not null;

    private Handover? Offer(
        ITunerDevice replacement,
        TunerSession? host,
        SessionSubscription? takenSeat,
        bool onlyOnceTheStreamEnds
    )
    {
        ArgumentNullException.ThrowIfNull(replacement);

        var asked = new Handover(replacement, host, takenSeat, onlyOnceTheStreamEnds);

        lock (gate)
        {
            if (state is not SessionState.Active || handover is not null)
            {
                return null;
            }

            handover = asked;

            return asked;
        }
    }

    private bool AnotherStreamIsWaiting()
    {
        lock (gate)
        {
            return handover is not null;
        }
    }

    private async Task<bool> AnsweredAsync(Task takenUp, TimeSpan within)
    {
        try
        {
            await takenUp.WaitAsync(within, timeProvider);

            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void TheSeatIsYours() => seatIsMine.Set();

    public void Preempt(string because)
    {
        lock (gate)
        {
            takenBecause = because;
        }

        Stop(SessionStopReason.Preempted);
    }

    public void Stop(SessionStopReason reason = SessionStopReason.Requested)
    {
        lock (gate)
        {
            if (state is SessionState.Active or SessionState.Requested)
            {
                state = SessionState.Stopping;
                stopReason = reason;
            }
        }

        stopping.Cancel();
    }

    public void WaitForEnd(TimeSpan timeout) => loop?.Join(timeout);

    public void Dispose()
    {
        Stop();

        if (loop is null)
        {
            Finish(SessionState.Stopped, SessionStopReason.Requested, null);

            return;
        }

        if (loop.Join(TimeSpan.FromSeconds(5)))
        {
            return;
        }

        RecordFault(
            new TimeoutException(
                $"The session '{SessionId}' had not released the device '{DeviceId}' five seconds after it was asked to stop."
            )
        );
    }

    private void Run()
    {
        CancellationToken token = stopping.Token;

        try
        {
            seatIsMine.Wait(token);

            bool afterACut = false;

            while (!token.IsCancellationRequested && timeProvider.GetUtcNow() < EndsAt)
            {
                byte[] chunk;
                ITunerDevice reading;

                try
                {
                    reading = Reading(afterACut);
                    chunk = reading.Read(chunkSize, token);
                    afterACut = false;
                }
                catch (StreamCutException) when (AnotherStreamIsWaiting())
                {
                    afterACut = true;

                    continue;
                }

                Interlocked.Add(ref bytesRead, chunk.Length);

                if (chunk.Length is 0)
                {
                    throw new EndOfStreamException(
                        $"The device '{DeviceId}' returned no bytes, so the stream is incomplete."
                    );
                }

                bool carriesEveryProgramme = reading.CarriesEveryProgramme;
                bool takesIt = carriesEveryProgramme || Purpose is SessionPurpose.Live;

                if (takesIt)
                {
                    WriteOut(chunk);
                    NoteTheHead();
                }

                Measure(chunk, takesIt, carriesEveryProgramme);

                quality?.ReadIfDue();
            }

            Conclude(ReasonForEnd(token));
        }
        catch (RecordingWriteException error)
        {
            Finish(
                SessionState.Failed,
                SessionStopReason.RecordingFailed,
                error.InnerException ?? error
            );
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Conclude(ReasonForEnd(token));
        }
        catch (StreamCutException cut) when (
            cut.Reason is SessionStopReason.EndTimeReached && cut.InnerException is null
        )
        {
            Conclude(SessionStopReason.EndTimeReached);
        }
        catch (StreamCutException cut)
        {
            Finish(
                SessionState.Failed,
                cut.Reason is SessionStopReason.Running
                    ? SessionStopReason.Unspecified
                    : cut.Reason,
                cut
            );
        }
        catch (DvbDeviceException channel) when (
            channel.Failure is TuningFailure.NoLock or TuningFailure.LockedWithoutData
        )
        {
            Finish(SessionState.Failed, SessionStopReason.Unspecified, channel);
        }
        catch (Exception error)
        {
            Finish(SessionState.Failed, SessionStopReason.DeviceFailed, error);
        }
    }

    private void NoteTheHead()
    {
        if (headHandedOn)
        {
            return;
        }

        Volatile.Write(ref headHandedOnAt, timeProvider.GetTimestamp());
        headHandedOn = true;
    }

    private ITunerDevice Reading(bool afterACut)
    {
        ITunerDevice? previous = null;
        ITunerDevice current;

        lock (gate)
        {
            if (handover is { } asked && (afterACut || !asked.OnlyOnceTheStreamEnds))
            {
                if (asked.TryTakeUp())
                {
                    previous = device;
                    overflowsCarried += Math.Max(0, previous.Overflows - overflowsBefore);
                    overflowsBefore = asked.Replacement.Overflows;
                    device = asked.Replacement;
                    seat = asked.Seat;
                    RidesOn = asked.Host;
                    asked.HasBeenTakenUp();
                }

                handover = null;
            }

            current = device;
        }

        previous?.Dispose();

        return current;
    }

    private void DisposeDevice()
    {
        ITunerDevice current;

        lock (gate)
        {
            current = device;
        }

        current.Dispose();
    }

    private void WriteOut(byte[] chunk)
    {
        if (recordingWriter is null)
        {
            return;
        }

        try
        {
            recordingWriter.Write(chunk);
        }
        catch (Exception error)
        {
            throw new RecordingWriteException(error);
        }

        if (Interlocked.Read(ref firstWrittenAtTicks) is 0)
        {
            Interlocked.CompareExchange(ref firstWrittenAtTicks, timeProvider.GetUtcNow().UtcTicks, 0);
        }
    }

    private SessionStopReason ReasonForEnd(CancellationToken token)
    {
        if (!token.IsCancellationRequested)
        {
            return SessionStopReason.EndTimeReached;
        }

        lock (gate)
        {
            return stopReason is SessionStopReason.Running
                ? SessionStopReason.Requested
                : stopReason;
        }
    }

    private void Conclude(SessionStopReason reason)
    {
        if (CutShort(reason) is { } cause)
        {
            Finish(SessionState.Failed, reason, cause);

            return;
        }

        Finish(SessionState.Stopped, reason, null);
    }

    private Exception? CutShort(SessionStopReason reason)
    {
        if (reason is SessionStopReason.DrainCapReached)
        {
            return new OperationCanceledException(
                $"The shutdown grace period ran out while '{SessionId}' was still recording."
            );
        }

        if (reason is not SessionStopReason.Preempted)
        {
            return null;
        }

        lock (gate)
        {
            return new OperationCanceledException(
                takenBecause
                    ?? $"The tuner '{DeviceId}' was taken from '{SessionId}' for something more important, so its stream ends here and is incomplete."
            );
        }
    }

    private void Measure(byte[] chunk, bool counted, bool carriesEveryProgramme)
    {
        try
        {
            if (counted)
            {
                Count(chunk);
            }

            Broadcaster.Publish(chunk, carriesEveryProgramme, stopping.Token);
        }
        catch (Exception error)
        {
            RecordFault(error);
        }
    }

    private void Count(byte[] chunk)
    {
        foreach (TsPacket packet in packetReader.Read(chunk))
        {
            Counters.Observe(packet);
        }

        Interlocked.Exchange(ref discardedBytes, packetReader.DiscardedBytes);
        Interlocked.Exchange(ref resyncs, packetReader.ResyncCount);
    }

    private void ReportLostLock(
        SignalQualitySample sample,
        Action<TunerSession, SignalQualitySample>? tell
    )
    {
        diagnostics?.Report(
            DiagnosticReason.TuningLost,
            $"The frontend serving '{SessionId}' on '{DeviceId}' is no longer locked as of {sample.LockReadAt:O}, so what this session is reading is no longer the channel it asked for.",
            DeviceId,
            SessionId
        );

        logger?.LogWarning(
            "Session {SessionId} on {DeviceId} lost the lock on its frontend and is still running.",
            SessionId.Value,
            DeviceId
        );

        tell?.Invoke(this, sample);
    }

    private void NoteViewerLoss(ViewerLoss loss) =>
        logger?.LogWarning(
            "Session {SessionId} on {DeviceId} has thrown away {ChunksDropped} chunk(s) of the "
                + "stream for live reader {Wire}, which is not taking them fast enough; what that "
                + "reader is carrying has holes in it from here on.",
            SessionId.Value,
            DeviceId,
            loss.ChunksDropped,
            loss.Wire
        );

    private void NoteTheReaderCutOff(SessionSubscription reader, TimeSpan limit)
    {
        if (reader.Kind is SubscriberKind.Recording)
        {
            return;
        }

        if (limit <= TimeSpan.Zero)
        {
            logger?.LogWarning(
                "Session {SessionId} on {DeviceId} disconnected a {Kind} reader whose buffer filled up; this session does not wait for a reader, so what that reader carried ends here.",
                SessionId.Value,
                DeviceId,
                SubscriberKinds.NameOf(reader.Kind)
            );

            return;
        }

        logger?.LogWarning(
            "Session {SessionId} on {DeviceId} disconnected a {Kind} reader that did not take the stream within {Limit}; what that reader carried ends here.",
            SessionId.Value,
            DeviceId,
            SubscriberKinds.NameOf(reader.Kind),
            limit
        );
    }

    private void RecordFault(Exception error)
    {
        long seen = CountFault(error);

        if (seen is 1 || seen % FaultReportInterval is 0)
        {
            logger?.LogWarning(
                error,
                "Session {SessionId} on {DeviceId} has met {FaultCount} faults that did not stop it; its measurements are unreliable.",
                SessionId.Value,
                DeviceId,
                seen
            );
        }
    }

    private long CountFault(Exception error)
    {
        long seen = Interlocked.Increment(ref faultCount);

        lock (gate)
        {
            firstFault ??= error;
        }

        if (seen is 1)
        {
            diagnostics?.Report(
                DiagnosticReason.MeasurementFaulted,
                error.Message,
                DeviceId,
                SessionId
            );
        }

        return seen;
    }

    private void Finish(SessionState outcome, SessionStopReason reason, Exception? cause)
    {
        if (Interlocked.Exchange(ref finished, 1) is 1)
        {
            return;
        }

        lock (gate)
        {
            state = SessionState.Stopping;
            stopReason = reason;
        }

        RaiseEnding();

        var causes = new List<Exception>();
        if (cause is not null)
        {
            causes.Add(cause);
        }

        Exception? writerFault = Close(() => recordingWriter?.Dispose());
        if (writerFault is not null)
        {
            causes.Add(writerFault);
        }

        Exception? deviceFault = Close(DisposeDevice);
        if (deviceFault is not null)
        {
            causes.Add(deviceFault);
        }

        bool failed = causes.Count > 0;
        SessionStopReason ending = ReasonFor(reason, cause, writerFault, deviceFault);

        Exception? closeFault = Close(
            () => Broadcaster.Close(failed ? Combine(causes) : null, ending)
        );

        lock (gate)
        {
            state = failed ? SessionState.Failed : outcome;
            stopReason = ending;
            failureCause = failed ? Combine(causes) : null;
        }

        if (closeFault is not null)
        {
            RecordFault(closeFault);
        }

        ReportDiagnostic();

        RaiseEnded();

        ReportOutcome();

        completion.TrySetResult();
    }

    private void ReportDiagnostic()
    {
        if (diagnostics is null)
        {
            return;
        }

        DiagnosticReason reason = StopReason switch
        {
            SessionStopReason.RecordingFailed => DiagnosticReason.RecordingWriteFailed,
            SessionStopReason.DeviceFailed => DiagnosticReason.DeviceFaulted,
            SessionStopReason.DrainCapReached => DiagnosticReason.RecordingCutShort,
            _ => DiagnosticReason.Unspecified,
        };

        if (reason is DiagnosticReason.Unspecified)
        {
            return;
        }

        diagnostics.Report(
            reason,
            FailureCause?.Message
                ?? $"The session '{SessionId}' ended ({SessionStopReasonConverter.WireName(StopReason)}).",
            DeviceId,
            SessionId
        );
    }

    private void ReportOutcome()
    {
        if (logger is null)
        {
            return;
        }

        string purpose = SessionPurposeConverter.WireName(Purpose);

        if (RecordingId is { } recordingId)
        {
            ReportTheOutcomeOfTheRecording(logger, purpose, recordingId);
        }
        else
        {
            ReportTheOutcome(logger, purpose);
        }

        if (FaultCount > 0)
        {
            logger.LogWarning(
                "Session {SessionId} met {FaultCount} faults that did not stop it.",
                SessionId.Value,
                FaultCount
            );
        }
    }

    private const string WhatWasCounted =
        " ({Packets} packets, {TransportErrors} transport errors, {Drops} drops, {Duplicates} duplicates, {Discontinuities} discontinuities, {ScrambledPackets} scrambled packets, {DiscardedBytes} discarded bytes, {Resyncs} resyncs, {DeviceOverflows} device overflows, {LockLosses} lock losses)";

    private static object?[] CountsOf(SessionCounters counted) =>
        [
            counted.Packets,
            counted.TransportErrors,
            counted.Drops,
            counted.Duplicates,
            counted.Discontinuities,
            counted.ScrambledPackets,
            counted.DiscardedBytes,
            counted.Resyncs,
            counted.DeviceOverflows,
            counted.LockLosses,
        ];

    private void ReportTheOutcome(ILogger log, string purpose)
    {
        long read = Interlocked.Read(ref bytesRead);
        SessionCounters counted = StreamCounts();

        if (StopReason is SessionStopReason.DrainCapReached)
        {
            log.LogError(
                FailureCause,
                "Session {SessionId} ({Purpose}) on {DeviceId} was cut short by shutdown after reading {BytesRead} bytes from the tuner"
                    + WhatWasCounted
                    + " and is marked failed.",
                [SessionId.Value, purpose, DeviceId, read, .. CountsOf(counted)]
            );

            return;
        }

        if (StopReason is SessionStopReason.Preempted)
        {
            log.LogWarning(
                FailureCause is OperationCanceledException { StackTrace: null } ? null : FailureCause,
                "Session {SessionId} ({Purpose}) on {DeviceId} gave its tuner up after reading {BytesRead} bytes from it"
                    + WhatWasCounted
                    + ": {Detail}",
                [SessionId.Value, purpose, DeviceId, read, .. CountsOf(counted), FailureCause?.Message]
            );

            return;
        }

        if (State is SessionState.Failed)
        {
            log.LogError(
                FailureCause,
                "Session {SessionId} ({Purpose}) on {DeviceId} failed ({StopReason}) after reading {BytesRead} bytes from the tuner"
                    + WhatWasCounted
                    + ".",
                [SessionId.Value, purpose, DeviceId, StopReason, read, .. CountsOf(counted)]
            );

            return;
        }

        log.Log(
            StreamHealth.IsPoor(read, counted) ? LogLevel.Warning : LogLevel.Information,
            "Session {SessionId} ({Purpose}) on {DeviceId} ended ({StopReason}) after reading {BytesRead} bytes from the tuner"
                + WhatWasCounted
                + ".",
            [SessionId.Value, purpose, DeviceId, StopReason, read, .. CountsOf(counted)]
        );
    }

    private void ReportTheOutcomeOfTheRecording(ILogger log, string purpose, string recordingId)
    {
        long recorded = BytesRecorded;
        SessionCounters counted = StreamCounts();

        if (StopReason is SessionStopReason.DrainCapReached)
        {
            log.LogError(
                FailureCause,
                "Session {SessionId} ({Purpose}) on {DeviceId} was cut short by shutdown after {BytesRecorded} bytes of the recording {RecordingId}"
                    + WhatWasCounted
                    + " and is marked failed.",
                [SessionId.Value, purpose, DeviceId, recorded, recordingId, .. CountsOf(counted)]
            );

            return;
        }

        if (State is SessionState.Failed)
        {
            log.LogError(
                FailureCause,
                "Session {SessionId} ({Purpose}) on {DeviceId} failed ({StopReason}) after {BytesRecorded} bytes of the recording {RecordingId}"
                    + WhatWasCounted
                    + ".",
                [SessionId.Value, purpose, DeviceId, StopReason, recorded, recordingId, .. CountsOf(counted)]
            );

            return;
        }

        log.Log(
            StreamHealth.IsPoor(recorded, counted) ? LogLevel.Warning : LogLevel.Information,
            "Session {SessionId} ({Purpose}) on {DeviceId} ended ({StopReason}) after {BytesRecorded} bytes of the recording {RecordingId}"
                + WhatWasCounted
                + ".",
            [SessionId.Value, purpose, DeviceId, StopReason, recorded, recordingId, .. CountsOf(counted)]
        );
    }

    private static SessionStopReason ReasonFor(
        SessionStopReason reason,
        Exception? cause,
        Exception? writerFault,
        Exception? deviceFault
    )
    {
        if (cause is not null)
        {
            return reason;
        }

        if (writerFault is not null)
        {
            return SessionStopReason.RecordingFailed;
        }

        return deviceFault is not null ? SessionStopReason.DeviceFailed : reason;
    }

    private void RaiseEnded() => Raise(Ended);

    private void RaiseEnding() => Raise(Ending);

    private void Raise(Action<TunerSession>? handlers)
    {
        if (handlers is null)
        {
            return;
        }

        List<Exception> broke = [];

        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<TunerSession>)handler)(this);
            }
            catch (Exception error)
            {
                CountFault(error);
                broke.Add(error);
            }
        }

        foreach (Exception error in broke)
        {
            logger?.LogError(
                error,
                "Session {SessionId} on {DeviceId} was ending, and a step that follows from it failed; the steps after it still ran.",
                SessionId.Value,
                DeviceId
            );
        }
    }

    private static Exception? Close(Action close)
    {
        try
        {
            close();

            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static Exception Combine(List<Exception> causes) =>
        causes.Count is 1 ? causes[0] : new AggregateException(causes);
}
