using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Logs;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Reception;

public sealed class IdleReceptionMeasurer(
    DriverConfiguration configuration,
    TunerSessionManager manager,
    ReceptionBook book,
    IReceptionProbeFactory probes,
    TimeProvider clock,
    ILogger<IdleReceptionMeasurer> logger,
    TimeSpan? betweenReadings = null,
    TimeSpan? restBeforeMeasuring = null,
    TimeSpan? betweenMeasurements = null,
    TimeSpan? looksEvery = null
) : IHostedService, IDisposable
{
    public const int Readings = 5;

    public static readonly TimeSpan RestBeforeMeasuring = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan BetweenMeasurements = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan BetweenReadings = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan LooksEvery = TimeSpan.FromSeconds(5);

    private const string Looking = "looking";

    private const string Starting = "starting";

    private readonly bool enabled = configuration.Tuner?.MeasureWhileIdle ?? TunerSettings.DefaultMeasureWhileIdle;
    private readonly TimeSpan readingGap = betweenReadings ?? BetweenReadings;
    private readonly TimeSpan rest = restBeforeMeasuring ?? RestBeforeMeasuring;
    private readonly TimeSpan gap = betweenMeasurements ?? BetweenMeasurements;
    private readonly TimeSpan looking = looksEvery ?? LooksEvery;
    private readonly Lock gate = new();
    private readonly Dictionary<string, DateTimeOffset> couldNotBeOpened = new(StringComparer.Ordinal);
    private readonly HashSet<string> gaveNoReadings = new(StringComparer.Ordinal);
    private readonly LastingFailures failing = new();
    private readonly CancellationTokenSource stopRequested = new();
    private ITimer? timer;
    private Task running = Task.CompletedTask;
    private DateTimeOffset? lastEndedAt;
    private bool measuring;
    private bool stopping;
    private long interrupted;
    private long finished;
    private long startedByItself;

    public long Interrupted => Interlocked.Read(ref interrupted);

    public long Finished => Interlocked.Read(ref finished);

    public long StartedByItself => Interlocked.Read(ref startedByItself);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!enabled)
        {
            logger.LogInformation("tuner.measureWhileIdle is off, so no tuner is measured while it is not in use.");

            return Task.CompletedTask;
        }

        timer = clock.CreateTimer(
            TimerBoundary.Around(() => StartMeasuringIfSomethingIsDue(clock.GetUtcNow()), SayLookingFailed),
            null,
            looking,
            looking
        );

        return Task.CompletedTask;
    }

    private void StartMeasuringIfSomethingIsDue(DateTimeOffset now)
    {
        if (!MayTakeTheTurn(now))
        {
            return;
        }

        bool due = Due(now).Any();
        SayLookingPasses();

        if (!due)
        {
            return;
        }

        lock (gate)
        {
            if (stopping || !running.IsCompleted)
            {
                return;
            }

            Interlocked.Increment(ref startedByItself);
            running = Task.Factory.StartNew(
                MeasureQuietly,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }
    }

    private void SayLookingFailed(Exception failed)
    {
        if (!failing.IsNew(Looking, failed))
        {
            logger.LogDebug("Looking for an idle tuner to measure failed again in the way already written.");

            return;
        }

        logger.LogError(
            failed,
            "Looking for an idle tuner to measure failed in a way nothing foresaw; it is looked for again every {Seconds:0} s, without another line until the failure changes or a look passes.",
            looking.TotalSeconds
        );
    }

    private void SayLookingPasses()
    {
        if (failing.Passed(Looking))
        {
            logger.LogInformation("Looking for an idle tuner to measure passes again.");
        }
    }

    private void MeasureQuietly() =>
        TimerBoundary.Run(
            () =>
            {
                MeasureIfDue();
                SayStartingPasses();
            },
            SayStartingFailed
        );

    private void SayStartingFailed(Exception failed)
    {
        if (!failing.IsNew(Starting, failed))
        {
            logger.LogDebug("Starting to measure an idle tuner failed again in the way already written.");

            return;
        }

        logger.LogError(
            failed,
            "Starting to measure an idle tuner failed in a way nothing foresaw; it is tried again at every look, without another line until the failure changes or a start passes."
        );
    }

    private void SayStartingPasses()
    {
        if (failing.Passed(Starting))
        {
            logger.LogInformation("Starting to measure an idle tuner passes again.");
        }
    }

    public IdleMeasurement? MeasureIfDue()
    {
        DateTimeOffset now = clock.GetUtcNow();

        if (!TakeTheTurn(now))
        {
            return null;
        }

        try
        {
            return MeasureOne(now);
        }
        finally
        {
            lock (gate)
            {
                measuring = false;
            }
        }
    }

    private bool MayTakeTheTurn(DateTimeOffset now)
    {
        lock (gate)
        {
            return enabled && !stopping && !measuring && (lastEndedAt is not { } ended || now - ended >= gap);
        }
    }

    private bool TakeTheTurn(DateTimeOffset now)
    {
        lock (gate)
        {
            if (!MayTakeTheTurn(now))
            {
                return false;
            }

            measuring = true;

            return true;
        }
    }

    private IdleMeasurement? MeasureOne(DateTimeOffset now)
    {
        foreach ((DeviceSettings device, TuningKey channel, TuneParams tune) in Due(now))
        {
            if (manager.BeginMeasuring(device.Id!, channel) is { } ticket)
            {
                return MeasureOrLeaveItAlone(device, channel, tune, ticket);
            }
        }

        return null;
    }

    private IdleMeasurement MeasureOrLeaveItAlone(DeviceSettings device, TuningKey channel, TuneParams tune, MeasuringTicket ticket)
    {
        try
        {
            return Measure(device, channel, tune, ticket);
        }
        catch (Exception failed) when (failed is not OutOfMemoryException)
        {
            lock (gate)
            {
                couldNotBeOpened[device.Id!] = clock.GetUtcNow();
            }

            Interlocked.Increment(ref finished);
            logger.LogError(
                failed,
                "Measuring the tuner {DeviceId} on {Channel} while nobody was on it failed in a way nothing foresaw, so it is not measured again for {Hours} hours.",
                device.Id,
                channel,
                ReceptionBook.RetryAfter.TotalHours
            );

            return new IdleMeasurement(device.Id!, channel, IdleMeasurementEnd.Failed);
        }
    }

    private IEnumerable<(DeviceSettings Device, TuningKey Channel, TuneParams Tune)> Due(DateTimeOffset now)
    {
        IReadOnlyList<TuningKey> known = book.Known();

        foreach (RestingTuner resting in manager.RestingTuners().Where(tuner => now - tuner.Since >= rest))
        {
            if (DeviceNamed(resting.DeviceId) is not { } device || IsLeftAlone(resting.DeviceId, now))
            {
                continue;
            }

            foreach (TuningKey channel in known)
            {
                if (
                    Receives(device, channel)
                    && channel.AsTune() is { } tune
                    && book.IsDue(resting.DeviceId, ReceptionChannel.Of(channel), now)
                )
                {
                    yield return (device, channel, tune);

                    break;
                }
            }
        }
    }

    private bool IsLeftAlone(string deviceId, DateTimeOffset now)
    {
        lock (gate)
        {
            return couldNotBeOpened.TryGetValue(deviceId, out DateTimeOffset at) && now - at < ReceptionBook.RetryAfter;
        }
    }

    private DeviceSettings? DeviceNamed(string deviceId) =>
        (configuration.Devices ?? []).FirstOrDefault(device => string.Equals(device?.Id, deviceId, StringComparison.Ordinal));

    private static bool Receives(DeviceSettings device, TuningKey channel) =>
        (device.Kind, channel.Kind) is (DeviceKind.Terrestrial, TunerKind.Terrestrial) or (DeviceKind.Satellite, TunerKind.Satellite);

    private IdleMeasurement Measure(DeviceSettings device, TuningKey channel, TuneParams tune, MeasuringTicket ticket)
    {
        using CancellationTokenSource stoppingEitherWay = CancellationTokenSource.CreateLinkedTokenSource(
            ticket.Stopping,
            stopRequested.Token
        );
        Reading reading = Reading.Interrupted;
        bool undisturbed = false;

        try
        {
            reading = Read(device, tune, stoppingEitherWay.Token);
        }
        finally
        {
            undisturbed = manager.EndMeasuring(
                ticket,
                reading.End is IdleMeasurementEnd.DeviceFailed ? reading.Cause : null
            );

            lock (gate)
            {
                lastEndedAt = clock.GetUtcNow();
            }
        }

        Reading landed = undisturbed ? reading : Reading.Interrupted;
        IdleMeasurement measurement = Conclude(device.Id!, channel, landed);

        Interlocked.Increment(ref measurement.End is IdleMeasurementEnd.Interrupted ? ref interrupted : ref finished);
        SayWhetherItsSignalCouldBeRead(measurement, landed);
        Say(measurement);

        return measurement;
    }

    private sealed record Reading(
        IdleMeasurementEnd End,
        bool Locked = false,
        double? CarrierToNoise = null,
        Exception? Cause = null,
        DvbDeviceException? NothingRead = null,
        bool SomethingRead = false
    )
    {
        public static readonly Reading Interrupted = new(IdleMeasurementEnd.Interrupted);
    }

    private Reading Read(DeviceSettings device, TuneParams tune, CancellationToken stopping)
    {
        IReceptionProbe probe;

        try
        {
            stopping.ThrowIfCancellationRequested();
            probe = probes.Tune(device, tune, stopping);
        }
        catch (DvbDeviceException channel) when (channel.Failure is TuningFailure.NoLock or TuningFailure.LockedWithoutData)
        {
            return new Reading(IdleMeasurementEnd.Kept);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return Reading.Interrupted;
        }
        catch (Exception failed) when (failed is DvbDeviceException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return Stopped(stopping) ?? new Reading(IdleMeasurementEnd.NotOpened, Cause: failed);
        }

        using (probe)
        {
            try
            {
                return ReadTheSignal(probe, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return Reading.Interrupted;
            }
            catch (Exception failed) when (failed is DvbDeviceException or IOException or ObjectDisposedException)
            {
                return Stopped(stopping) ?? new Reading(IdleMeasurementEnd.DeviceFailed, Cause: failed);
            }
        }
    }

    private static Reading? Stopped(CancellationToken stopping) =>
        stopping.IsCancellationRequested ? Reading.Interrupted : null;

    private Reading ReadTheSignal(IReceptionProbe probe, CancellationToken stopping)
    {
        List<SignalQuality> read = [];
        DvbDeviceException? unread = null;

        for (int reading = 0; reading < Readings; reading++)
        {
            stopping.ThrowIfCancellationRequested();

            if (Measured(probe, ref unread) is { } quality)
            {
                read.Add(quality);
            }

            if (reading < Readings - 1 && stopping.WaitHandle.WaitOne(readingGap))
            {
                return Reading.Interrupted;
            }
        }

        bool locked = read.Count is 0 || read.Exists(quality => quality.HasLock);

        return new Reading(
            IdleMeasurementEnd.Kept,
            locked,
            locked ? Median.Of(CarrierToNoiseOf(read)) : null,
            NothingRead: read.Count is 0 ? unread : null,
            SomethingRead: read.Count > 0
        );
    }

    private static SignalQuality? Measured(IReceptionProbe probe, ref DvbDeviceException? unread)
    {
        try
        {
            return probe.Measure();
        }
        catch (DvbDeviceException failed)
        {
            unread = failed;

            return null;
        }
    }

    private static IEnumerable<double> CarrierToNoiseOf(List<SignalQuality> read)
    {
        foreach (SignalQuality quality in read.Where(quality => quality.HasLock))
        {
            if (quality.CarrierToNoise.TryGetDecibels(out double decibels))
            {
                yield return decibels;
            }
        }
    }

    private IdleMeasurement Conclude(string deviceId, TuningKey channel, Reading reading)
    {
        ReceptionChannel on = ReceptionChannel.Of(channel);
        DateTimeOffset now = clock.GetUtcNow();

        switch (reading.End)
        {
            case IdleMeasurementEnd.Kept:
                bool kept = book.Note(
                    deviceId,
                    on,
                    new ReceptionResult(now, reading.Locked, reading.CarrierToNoise),
                    () => manager.IsReceivedOnAnotherTuner(on, deviceId)
                );

                return new IdleMeasurement(
                    deviceId,
                    channel,
                    kept ? IdleMeasurementEnd.Kept : IdleMeasurementEnd.ThrownAway,
                    reading.CarrierToNoise
                );
            case IdleMeasurementEnd.NotOpened:
                lock (gate)
                {
                    couldNotBeOpened[deviceId] = now;
                }

                SayItCouldNotBeOpenedAndLookForIt(deviceId, channel, reading.Cause);

                break;
        }

        return new IdleMeasurement(deviceId, channel, reading.End);
    }

    private void SayItCouldNotBeOpenedAndLookForIt(string deviceId, TuningKey channel, Exception? cause)
    {
        try
        {
            logger.LogWarning(
                cause,
                "The tuner {DeviceId} could not be opened to be measured on {Channel}, so it is not measured again for {Hours} hours.",
                deviceId,
                channel,
                ReceptionBook.RetryAfter.TotalHours
            );
        }
        finally
        {
            manager.LookAgainAt(deviceId);
        }
    }

    private void SayWhetherItsSignalCouldBeRead(IdleMeasurement measurement, Reading reading)
    {
        if (reading.End is not IdleMeasurementEnd.Kept)
        {
            return;
        }

        bool nothingRead = reading.NothingRead is not null;
        bool changed = false;

        lock (gate)
        {
            if (nothingRead)
            {
                changed = gaveNoReadings.Add(measurement.DeviceId);
            }
            else if (reading.SomethingRead)
            {
                changed = gaveNoReadings.Remove(measurement.DeviceId);
            }
        }

        if (!changed)
        {
            return;
        }

        if (nothingRead)
        {
            logger.LogWarning(
                reading.NothingRead,
                "The tuner {DeviceId} locked on {Channel} while nobody was on it, and none of the {Readings} readings of its signal could be read, so it is written down as locked with no carrier to noise; this is not written again until its signal has been read.",
                measurement.DeviceId,
                measurement.Channel,
                Readings
            );

            return;
        }

        logger.LogInformation(
            "The signal of the tuner {DeviceId} could be read again while it was measured on {Channel}.",
            measurement.DeviceId,
            measurement.Channel
        );
    }

    private void Say(IdleMeasurement measurement)
    {
        if (measurement.End is IdleMeasurementEnd.Kept)
        {
            logger.LogInformation(
                "The tuner {DeviceId} was measured on {Channel} while nobody was on it, and its record there is now: {Standing}.",
                measurement.DeviceId,
                measurement.Channel,
                book.StandingOf(measurement.DeviceId, ReceptionChannel.Of(measurement.Channel))
            );

            return;
        }

        logger.LogDebug(
            "Measuring the tuner {DeviceId} on {Channel} while nobody was on it ended as {End}.",
            measurement.DeviceId,
            measurement.Channel,
            measurement.End
        );
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task last;

        lock (gate)
        {
            stopping = true;
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            last = running;
        }

        await stopRequested.CancelAsync();

        try
        {
            await last.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The measurement of an idle tuner had not stopped when the driver gave up waiting for it.");
        }
    }

    public void Dispose()
    {
        timer?.Dispose();
        stopRequested.Dispose();
    }
}
