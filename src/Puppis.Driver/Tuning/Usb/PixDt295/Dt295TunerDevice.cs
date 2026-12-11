using System.Diagnostics;

using Microsoft.Extensions.Logging;

using Puppis.Driver.Descrambling;
using Puppis.Driver.Transport;
using Puppis.Driver.Tuning.Dvb;
using Puppis.Driver.Tuning.Usb.Bridge;

namespace Puppis.Driver.Tuning.Usb.PixDt295;

public sealed class Dt295TunerDevice : IRetunableTunerDevice, ISignalQualitySource
{
    public static readonly UsbModel Model = new(0x06B8, 0x103B);

    public const string ProductName = "PIXELA PIX-DT295";

    public const byte Interface = 0;

    private const string Hardware = "PIX-DT295";

    private readonly Dt295Bridge bridge;
    private readonly DevicePacing pacing;
    private readonly TimeSpan bytePatience;
    private readonly Action<Dt295Bridge>? keep;
    private readonly ILogger? logger;
    private readonly Lock gate = new();
    private Dt295Stream stream;
    private string channel;
    private long lossesBefore;
    private long leftOutBefore;
    private bool closed;
    private bool faulted;
    private Action<SignalQuality>? summary;

    private Dt295TunerDevice(
        Dt295Bridge bridge,
        Dt295Stream stream,
        DevicePacing pacing,
        TimeSpan bytePatience,
        string channel,
        Action<Dt295Bridge>? keep,
        ILogger? logger
    )
    {
        this.logger = logger;
        this.bridge = bridge;
        this.stream = stream;
        this.pacing = pacing;
        this.bytePatience = bytePatience;
        this.channel = channel;
        this.keep = keep;
    }

    public long Overflows => lossesBefore + stream.Losses;

    public long PaddingLeftOut => leftOutBefore + stream.PaddingLeftOut;

    public ISignalQualitySource? Quality => this;

    public bool IsOpen => !Volatile.Read(ref closed);

    public ISmartCardService CardService() => bridge.CardService();

    public static Dt295TunerDevice Open(
        IUsbHost host,
        string path,
        DvbChannel channel,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger = null,
        string knownHandler = Dt295Startup.HandlerAtPowerOn
    )
    {
        var stages = new StageTimes(pacing.Clock);

        return Start(
            Dt295Bridge.Open(host, path, pacing, logger, knownHandler, stages),
            channel,
            pacing,
            bytePatience,
            logger,
            null,
            stages
        );
    }

    public static Dt295TunerDevice Start(
        Dt295Bridge bridge,
        DvbChannel channel,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger,
        Action<Dt295Bridge>? keep,
        StageTimes? stages = null,
        TunerOpening? opening = null,
        CancellationToken stopping = default
    )
    {
        long started = Stopwatch.GetTimestamp();
        StageTimes marked = stages ?? Counting(bridge, pacing);
        string what = opening?.On(Hardware) ?? $"{bridge.Path} on {TunerOpening.ChannelName(channel)}";

        try
        {
            stopping.ThrowIfCancellationRequested();
            Tune(bridge, channel, marked, bridge.ReadyingTheStream(marked), stopping);
            bridge.Frontend.AwaitErrorFreePackets(marked);
            stopping.ThrowIfCancellationRequested();
            Dt295Stream stream = bridge.StartStream(marked, PaddingOf(channel));
            var device = new Dt295TunerDevice(bridge, stream, pacing, bytePatience, Describe(channel), keep, logger);
            device.SayItOpened(Stopwatch.GetElapsedTime(started), marked, what);

            return device;
        }
        catch (DvbDeviceException failed) when (failed.Failure is TuningFailure.NoLock)
        {
            try
            {
                StageTimes.Carry(failed, marked);
                logger?.LogInformation("{Opening}: gave up without a lock after {Stages}.", what, marked);
            }
            finally
            {
                LetGo(bridge, keep, faulted: false, logger);
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            try
            {
                logger?.LogDebug("{Opening}: stopped after {Stages}, as nobody waits for it any more.", what, marked);
            }
            finally
            {
                LetGo(bridge, keep, faulted: false, logger);
            }

            throw;
        }
        catch (Exception failed)
        {
            try
            {
                StageTimes.Carry(failed, marked);
            }
            finally
            {
                LetGo(bridge, keep, faulted: true, logger);
            }

            throw;
        }
    }

    private static StageTimes Counting(Dt295Bridge bridge, DevicePacing pacing)
    {
        var stages = new StageTimes(pacing.Clock);
        bridge.Count(stages);

        return stages;
    }

    public void Retune(DvbChannel next, TunerOpening opening, CancellationToken stopping)
    {
        StageTimes marked = Counting(bridge, pacing);
        string what = opening.On(Hardware);

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
        }

        try
        {
            stopping.ThrowIfCancellationRequested();

            if (!bridge.StopStream())
            {
                throw DvbFailure.Refused($"{bridge.Path}: the stream from {channel} could not be stopped, so the tuner is not tuned again.");
            }

            marked.Mark("stream stopped");
            Tune(bridge, next, marked, bridge.ReadyingTheStream(marked), stopping);
            bridge.Frontend.AwaitErrorFreePackets(marked);
            stopping.ThrowIfCancellationRequested();
            Dt295Stream started = bridge.StartStream(marked, PaddingOf(next));
            lossesBefore += stream.Losses;
            leftOutBefore += stream.PaddingLeftOut;
            stream = started;
            channel = Describe(next);
            logger?.LogInformation("{Opening}: tuned again on the open tuner and streaming in {Stages}.", what, marked);
        }
        catch (DvbDeviceException failed) when (failed.Failure is TuningFailure.NoLock)
        {
            logger?.LogInformation("{Opening}: gave up tuning again without a lock after {Stages}.", what, marked);

            throw;
        }
        catch (OperationCanceledException)
        {
            logger?.LogDebug("{Opening}: stopped tuning again after {Stages}, as nobody waits for it any more.", what, marked);

            throw;
        }
        catch (Exception failed)
        {
            Volatile.Write(ref faulted, true);
            StageTimes.Carry(failed, marked);

            throw;
        }
    }

    internal static void LetGo(Dt295Bridge bridge, Action<Dt295Bridge>? keep, bool faulted, ILogger? logger)
    {
        Exception? unrested = null;
        Exception? unclosed = null;

        try
        {
            bool stopped = bridge.StopStream();

            if (!faulted && stopped && keep is not null && bridge.Rest())
            {
                keep(bridge);

                return;
            }
        }
        catch (Exception failed) when (failed is not OutOfMemoryException)
        {
            unrested = failed;
        }

        try
        {
            bridge.Close();
        }
        catch (Exception failed) when (failed is not OutOfMemoryException)
        {
            unclosed = failed;
        }

        if (unrested is not null)
        {
            logger?.LogWarning(
                unrested,
                "devices['{DeviceId}'] at {Path}: the tuner could not be put to rest, so it is closed.",
                bridge.DeviceId,
                bridge.Path
            );
        }

        if (unclosed is not null)
        {
            logger?.LogWarning(
                unclosed,
                "devices['{DeviceId}'] at {Path}: closing the tuner failed, and nothing more is done to it.",
                bridge.DeviceId,
                bridge.Path
            );
        }
    }

    internal static void Tune(
        Dt295Bridge bridge,
        DvbChannel channel,
        StageTimes? stages = null,
        TuneWaits? waits = null,
        CancellationToken stopping = default
    )
    {
        Dt295Frontend frontend = bridge.Frontend;
        bool locked = channel switch
        {
            TerrestrialChannel terrestrial => frontend.TuneTerrestrial(
                DvbFrequency.TerrestrialHertz(terrestrial.PhysicalChannel),
                stages,
                waits,
                stopping
            ),
            BroadcastSatelliteChannel broadcast => frontend.TuneSatellite(
                DvbFrequency.BroadcastSatelliteKilohertz(broadcast.Slot),
                broadcast.TransportStreamId,
                bridge.Path,
                stages,
                stopping
            ),
            CommunicationSatelliteChannel communication => frontend.TuneSatellite(
                DvbFrequency.CommunicationSatelliteKilohertz(communication.Slot),
                null,
                bridge.Path,
                stages,
                stopping
            ),
            _ => throw DvbFailure.Refused($"{bridge.Path}: {channel} is not a channel this tuner receives."),
        };

        if (!locked)
        {
            throw DvbFailure.NoLock(
                $"{bridge.Path}: the demodulator did not synchronise on {Describe(channel)}. Nothing was received, so no bytes will follow."
            );
        }
    }

    public SignalQuality Measure()
    {
        SignalQuality quality = Measured();
        Interlocked.Exchange(ref summary, null)?.Invoke(quality);

        return quality;
    }

    private SignalQuality Measured()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);

            try
            {
                return QualityOf(bridge.Frontend);
            }
            catch (DvbDeviceException)
            {
                faulted = true;

                throw;
            }
        }
    }

    internal static SignalQuality QualityOf(Dt295Frontend frontend)
    {
        bool before = frontend.Locked();
        CarrierToNoise ratio = frontend.CarrierToNoise(before);
        bool after = frontend.Locked();

        return new SignalQuality(
            new LockWindow(Dt295Signal.StatusOf(before), Dt295Signal.StatusOf(after)),
            ratio,
            new PostViterbiErrors(SignalReading.NotImplementedByThisTuner, [])
        );
    }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref closed))
        {
            throw Dt295Stream.Closing(cancellationToken);
        }

        Dt295Stream reading = stream;
        long leftOut = reading.PaddingLeftOut;
        byte[] taken;

        try
        {
            taken = reading.Take(count, bytePatience, cancellationToken);
        }
        catch (DvbDeviceException)
        {
            Volatile.Write(ref faulted, true);

            throw;
        }

        return taken.Length > 0
            ? taken
            : throw NothingArrived(reading.PaddingLeftOut - leftOut, cancellationToken);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            closed = true;
        }

        LetGo(bridge, keep, Volatile.Read(ref faulted) || stream.Faulted, logger);
    }

    private static MultiplexFramePadding? PaddingOf(DvbChannel channel) =>
        channel is TerrestrialChannel ? new MultiplexFramePadding() : null;

    private static string Describe(DvbChannel channel) =>
        channel switch
        {
            TerrestrialChannel terrestrial => $"terrestrial channel {terrestrial.PhysicalChannel}",
            BroadcastSatelliteChannel broadcast => $"BS slot {broadcast.Slot}",
            CommunicationSatelliteChannel communication => $"CS slot {communication.Slot}",
            _ => channel.ToString(),
        };

    private Exception NothingArrived(long nullPackets, CancellationToken cancellationToken)
    {
        string waited = $"{bytePatience.TotalSeconds:0.#} seconds";
        string arrived = nullPackets > 0 ? $"only null packets ({nullPackets}) arrived" : "no transport stream arrived";
        bool locked;

        try
        {
            lock (gate)
            {
                if (closed)
                {
                    return Dt295Stream.Closing(cancellationToken);
                }

                locked = bridge.Frontend.Locked();
            }
        }
        catch (DvbDeviceException)
        {
            Volatile.Write(ref faulted, true);

            return DvbFailure.Refused(
                $"{bridge.Path}: {arrived} on {channel} within {waited}, and the demodulator would not say whether it is still locked."
            );
        }

        return locked
            ? DvbFailure.LockedWithoutData($"{bridge.Path}: the demodulator is locked on {channel} and {arrived} within {waited}.")
            : DvbFailure.NoLock($"{bridge.Path}: {arrived} on {channel} within {waited}, and the demodulator is no longer locked.");
    }

    private void SayItOpened(TimeSpan took, StageTimes stages, string what)
    {
        if (logger is null)
        {
            return;
        }

        logger.LogInformation("{Opening}: opened and streaming in {Stages}.", what, stages);
        summary = quality =>
            logger.LogInformation(
                "devices['{DeviceId}'] at {Path}: started, tuned to {Channel} and streaming after {Milliseconds:0} ms; locked {Locked}, C/N {Ratio}.",
                bridge.DeviceId,
                bridge.Path,
                channel,
                took.TotalMilliseconds,
                quality.HasLock,
                quality.CarrierToNoise.TryGetDecibels(out double decibels) ? $"{decibels:0.0} dB" : "not measured"
            );
    }
}
