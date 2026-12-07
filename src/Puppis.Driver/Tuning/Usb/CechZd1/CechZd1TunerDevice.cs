using System.Diagnostics;

using Microsoft.Extensions.Logging;

using Puppis.Driver.Transport;
using Puppis.Driver.Tuning.Dvb;
using Puppis.Driver.Tuning.Usb.Bridge;

namespace Puppis.Driver.Tuning.Usb.CechZd1;

public sealed class CechZd1TunerDevice : IRetunableTunerDevice, ISignalQualitySource
{
    public static readonly UsbModel Model = new(0x054C, 0x04B2);

    public const string ProductName = "Sony CECH-ZD1";

    public const byte Interface = 0;

    public static readonly TimeSpan TransferPatience = TimeSpan.FromMilliseconds(300);

    private const string Hardware = "CECH-ZD1";

    private readonly CechZd1Standby.KeptTuner kept;
    private readonly TurnTakingConnection usb;
    private readonly CechZd1Frontend frontend;
    private readonly TransportCapture capture;
    private readonly DevicePacing pacing;
    private readonly TimeSpan bytePatience;
    private readonly CechZd1Standby? standby;
    private readonly CaptureUnpacker unpacker = new();
    private readonly List<byte> packets = [];
    private readonly byte[] transfer = new byte[TransportCapture.TransferBytes];
    private IUsbBulkReader reader;
    private ILogger? logger;
    private string deviceId;
    private bool broken;
    private long opened;
    private long hertz;
    private bool firstBytesReported;
    private bool closed;

    private CechZd1TunerDevice(
        CechZd1Standby.KeptTuner kept,
        IUsbBulkReader reader,
        DevicePacing pacing,
        TimeSpan bytePatience,
        CechZd1Standby? standby
    )
    {
        this.kept = kept;
        usb = kept.Usb;
        frontend = kept.Frontend;
        capture = kept.Capture;
        this.reader = reader;
        this.pacing = pacing;
        this.bytePatience = bytePatience;
        this.standby = standby;
        deviceId = usb.Path;
    }

    public long Overflows => unpacker.Realignments;

    public ISignalQualitySource? Quality => this;

    public static void Recognise(IUsbHost host, string path)
    {
        UsbModel model = host.ModelAt(path);

        if (model != Model)
        {
            throw DvbFailure.Refused(
                $"{path}: the device there is {model}, not the {Model} tuner this backend drives."
            );
        }
    }

    public static CechZd1TunerDevice Open(
        IUsbHost host,
        string path,
        long hertz,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger = null,
        CechZd1Standby? standby = null,
        TunerOpening? opening = null,
        CancellationToken stopping = default
    )
    {
        Recognise(host, path);
        var named = new Naming(opening?.DeviceId ?? path, opening?.On(Hardware) ?? $"{path} on {hertz / 1000} kHz");

        if (standby?.Take(path) is { } kept)
        {
            try
            {
                return WakeAndTune(kept, hertz, pacing, bytePatience, logger, standby, named, stopping);
            }
            catch (DvbDeviceException fault)
            {
                logger?.LogWarning(
                    fault,
                    "devices['{DeviceId}'] at {Path}: the tuner kept open since the last session did not lock, so it is started afresh; the attempt took {Stages}.",
                    named.DeviceId,
                    path,
                    StageTimes.CarriedBy(fault) ?? "a time that was not measured"
                );
            }
        }

        stopping.ThrowIfCancellationRequested();

        return StartAndTune(host, path, hertz, pacing, bytePatience, logger, standby, named, stopping);
    }

    public static void OpenAndClose(IUsbHost host, string path, CechZd1Standby? standby = null)
    {
        Recognise(host, path);

        if (standby?.Holds(path) is true)
        {
            standby.Check(path);

            return;
        }

        host.Open(path, Interface).Dispose();
    }

    private static CechZd1TunerDevice StartAndTune(
        IUsbHost host,
        string path,
        long hertz,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger,
        CechZd1Standby? standby,
        Naming named,
        CancellationToken stopping
    )
    {
        long started = Stopwatch.GetTimestamp();
        var usb = new TurnTakingConnection(host.Open(path, Interface));
        CechZd1Frontend? frontend = null;

        try
        {
            stopping.ThrowIfCancellationRequested();
            var memory = new BridgeMemory(usb);
            var stages = new OpeningStages(started, memory);
            BridgeStartup.Start(memory, pacing);
            stages.Mark("bridge");
            var i2c = new BridgeI2c(memory);
            frontend = new CechZd1Frontend(new Dib8000Bus(i2c), new Dib0090Bus(i2c), pacing, path);
            frontend.Initialise();
            stages.Mark("frontend");
            var kept = new CechZd1Standby.KeptTuner(path, usb, memory, frontend, new TransportCapture(memory));

            return Tune(kept, hertz, pacing, bytePatience, logger, standby, stages, "started", named, stopping);
        }
        catch (Exception failed) when (failed is not OperationCanceledException || frontend is null)
        {
            SleepAndRelease(frontend, usb);

            throw;
        }
    }

    private static CechZd1TunerDevice WakeAndTune(
        CechZd1Standby.KeptTuner kept,
        long hertz,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger,
        CechZd1Standby standby,
        Naming named,
        CancellationToken stopping
    )
    {
        var stages = new OpeningStages(Stopwatch.GetTimestamp(), kept.Memory);

        try
        {
            return Tune(kept, hertz, pacing, bytePatience, logger, standby, stages, "woken", named, stopping);
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            SleepAndRelease(kept.Frontend, kept.Usb);

            throw;
        }
    }

    internal static void SleepAndRelease(CechZd1Frontend? frontend, TurnTakingConnection usb)
    {
        try
        {
            if (frontend is not null)
            {
                Quietly(frontend.Sleep);
                Quietly(() => frontend.Demodulator.LedGreen());
            }
        }
        finally
        {
            usb.Dispose();
        }
    }

    private static CechZd1TunerDevice Tune(
        CechZd1Standby.KeptTuner kept,
        long hertz,
        DevicePacing pacing,
        TimeSpan bytePatience,
        ILogger? logger,
        CechZd1Standby? standby,
        OpeningStages stages,
        string how,
        Naming named,
        CancellationToken stopping
    )
    {
        string what = named.Opening;
        StopIfNobodyWaits(kept, standby, stopping, what, prepared: false);
        kept.Capture.Prepare();
        stages.Mark("capture");
        var tune = new StageTimes(kept.Frontend.Pacing.Clock);
        tune.Count(() => kept.Memory.Requests, kept.Frontend.Pacing);

        if (TuneOrCarryTheStages(kept, hertz, tune) is SearchOutcome.Failed)
        {
            DvbDeviceException unlocked = DvbFailure.NoLock(
                $"{kept.Path}: the demodulator did not synchronise on {hertz / 1000} kHz. Nothing was received, so no bytes will follow."
            );
            StageTimes.Carry(unlocked, tune);
            logger?.LogInformation("{Opening}: the tune that did not lock took {Stages}.", what, tune);

            throw unlocked;
        }

        stages.Mark("tune");
        StopIfNobodyWaits(kept, standby, stopping, what, prepared: true);
        IUsbBulkReader reader = kept.Usb.ReadBulk(
            TransportCapture.Endpoint,
            TransportCapture.TransferBytes,
            TransportCapture.TransfersInFlight
        );
        kept.Capture.Start();
        stages.Mark("start");
        var device = new CechZd1TunerDevice(kept, reader, pacing, bytePatience, standby);
        device.logger = logger;
        device.deviceId = named.DeviceId;
        device.opened = stages.Started;
        device.hertz = hertz;
        device.Report(logger, hertz, stages, how);
        logger?.LogInformation("{Opening}: the tune of the {How} tuner took {Stages}.", what, how, tune);

        return device;
    }

    private static void StopIfNobodyWaits(
        CechZd1Standby.KeptTuner kept,
        CechZd1Standby? standby,
        CancellationToken stopping,
        string what,
        bool prepared
    )
    {
        if (!stopping.IsCancellationRequested)
        {
            return;
        }

        bool stopped = false;

        try
        {
            stopped = !prepared || Quietly(kept.Capture.Stop);
        }
        finally
        {
            if (!stopped)
            {
                kept.Usb.Dispose();
            }
        }

        if (stopped)
        {
            Rest(kept, standby);
        }

        throw new OperationCanceledException($"{what}: stopped, as nobody waits for it any more.", stopping);
    }

    private static SearchOutcome TuneOrCarryTheStages(CechZd1Standby.KeptTuner kept, long hertz, StageTimes tune)
    {
        try
        {
            return kept.Frontend.Tune(hertz, tune);
        }
        catch (DvbDeviceException failed)
        {
            StageTimes.Carry(failed, tune);

            throw;
        }
    }

    internal static void Rest(CechZd1Standby.KeptTuner kept, CechZd1Standby? standby, List<Exception>? failures = null)
    {
        bool asleep = false;

        try
        {
            asleep = Quietly(() => kept.Frontend.Demodulator.LedGreen(), failures) & Quietly(kept.Frontend.Sleep, failures);
        }
        finally
        {
            if (!asleep || standby is null)
            {
                kept.Usb.Dispose();
            }
        }

        if (asleep && standby is not null)
        {
            standby.Keep(kept);
        }
    }

    public void Retune(DvbChannel channel, TunerOpening opening, CancellationToken stopping)
    {
        if (channel is not TerrestrialChannel terrestrial)
        {
            throw DvbFailure.Refused($"{usb.Path}: the usb tuner receives terrestrial broadcasting only, and it was asked to tune to a satellite.");
        }

        long next = DvbFrequency.TerrestrialHertz(terrestrial.PhysicalChannel);
        string what = opening.On(Hardware);
        using HeldTurn turn = usb.TakeTurn();
        ObjectDisposedException.ThrowIf(closed, this);
        stopping.ThrowIfCancellationRequested();
        var stages = new OpeningStages(Stopwatch.GetTimestamp(), kept.Memory);

        try
        {
            if (!(Quietly(capture.Stop) & Quietly(reader.Dispose)))
            {
                throw DvbFailure.Refused($"{usb.Path}: the capture on {hertz / 1000} kHz could not be stopped, so the tuner is not tuned again.");
            }

            packets.Clear();
            unpacker.Forget();
            capture.Prepare();
            stages.Mark("capture");
            stopping.ThrowIfCancellationRequested();
            var tune = new StageTimes(frontend.Pacing.Clock);
            tune.Count(() => kept.Memory.Requests, frontend.Pacing);

            if (TuneOrCarryTheStages(kept, next, tune) is SearchOutcome.Failed)
            {
                logger?.LogInformation("{Opening}: tuning again did not lock and took {Stages}.", what, tune);

                throw DvbFailure.NoLock(
                    $"{usb.Path}: the demodulator did not synchronise on {next / 1000} kHz. Nothing was received, so no bytes will follow."
                );
            }

            stages.Mark("tune");
            stopping.ThrowIfCancellationRequested();
            reader = usb.ReadBulk(TransportCapture.Endpoint, TransportCapture.TransferBytes, TransportCapture.TransfersInFlight);
            capture.Start();
            stages.Mark("start");
        }
        catch (Exception failed) when (failed is not (OperationCanceledException or OutOfMemoryException) && !IsNoLock(failed))
        {
            broken = true;

            throw;
        }

        hertz = next;
        opened = stages.Started;
        firstBytesReported = false;
        Report(logger, next, stages, "tuned again");
    }

    private static bool IsNoLock(Exception failed) => failed is DvbDeviceException { Failure: TuningFailure.NoLock };

    public SignalQuality Measure() => CechZd1Signal.QualityOf(ReadSignalWhileOpen());

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = pacing.Now + bytePatience;

        while (packets.Count < TsPacketReader.PacketLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int arrived = reader.Take(transfer, TransferPatience);

            if (arrived > 0)
            {
                unpacker.Unpack(transfer.AsSpan(0, arrived), packets);
                ReportFirstBytes(arrived);
            }
            else if (pacing.Now >= deadline)
            {
                throw NothingArrived();
            }
        }

        int whole = Math.Max(count / TsPacketReader.PacketLength, 1) * TsPacketReader.PacketLength;
        int taking = Math.Min(packets.Count / TsPacketReader.PacketLength * TsPacketReader.PacketLength, whole);
        byte[] delivered = new byte[taking];
        packets.CopyTo(0, delivered, 0, taking);
        packets.RemoveRange(0, taking);

        return delivered;
    }

    public void Dispose()
    {
        using HeldTurn turn = usb.TakeTurn();

        if (closed)
        {
            return;
        }

        closed = true;
        long began = Stopwatch.GetTimestamp();
        List<Exception> failures = [];
        bool letGo = false;

        try
        {
            StopAndRestOrClose(failures);
            letGo = true;
        }
        finally
        {
            if (!letGo)
            {
                usb.Dispose();
            }
        }

        SayWhatWouldNotStop(failures);
        logger?.LogInformation(
            "devices['{DeviceId}'] at {Path}: closing took {Milliseconds:0} ms; the tuner is {State}.",
            deviceId,
            usb.Path,
            Stopwatch.GetElapsedTime(began).TotalMilliseconds,
            standby?.Holds(usb.Path) is true ? "kept asleep for the next session" : "closed"
        );
    }

    private void StopAndRestOrClose(List<Exception> failures)
    {
        bool stopped = Quietly(capture.Stop, failures) & Quietly(reader.Dispose, failures);

        if (stopped && !broken)
        {
            Rest(kept, standby, failures);
        }
        else
        {
            usb.Dispose();
        }
    }

    private void SayWhatWouldNotStop(List<Exception> failures)
    {
        if (failures.Count is 0)
        {
            return;
        }

        logger?.LogWarning(
            failures.Count is 1
                ? failures[0]
                : new AggregateException("More than one step failed; every step was still run.", failures),
            "devices['{DeviceId}'] at {Path}: the tuner could not be stopped and put to sleep as it was closed, so it is closed rather than kept asleep for the next session.",
            deviceId,
            usb.Path
        );
    }

    private SignalRegisters ReadSignalWhileOpen()
    {
        using HeldTurn turn = usb.TakeTurn();
        ObjectDisposedException.ThrowIf(closed, this);

        return frontend.ReadSignal();
    }

    private SignalRegisters ReadSignal()
    {
        using HeldTurn turn = usb.TakeTurn();

        return frontend.ReadSignal();
    }

    private DvbDeviceException NothingArrived()
    {
        string waited = $"{bytePatience.TotalSeconds:0.#} seconds";
        SignalRegisters registers;

        try
        {
            registers = ReadSignal();
        }
        catch (DvbDeviceException)
        {
            return DvbFailure.Refused(
                $"{usb.Path}: no transport stream arrived on {hertz / 1000} kHz within {waited}, and the demodulator would not say whether it is still locked."
            );
        }

        return CechZd1Signal.LockedWithData(registers.StatusAfter)
            ? DvbFailure.LockedWithoutData(
                $"{usb.Path}: the demodulator is locked on {hertz / 1000} kHz and no transport stream arrived within {waited}."
            )
            : DvbFailure.NoLock(
                $"{usb.Path}: no transport stream arrived on {hertz / 1000} kHz within {waited}, and the demodulator is no longer locked (0x{registers.StatusAfter:X4})."
            );
    }

    private void ReportFirstBytes(int arrived)
    {
        if (firstBytesReported)
        {
            return;
        }

        firstBytesReported = true;
        logger?.LogInformation(
            "devices['{DeviceId}'] at {Path}: the first bulk read, {Bytes} bytes, arrived {Seconds:0.000} s after the tuner was opened.",
            deviceId,
            usb.Path,
            arrived,
            Stopwatch.GetElapsedTime(opened).TotalSeconds
        );
    }

    private void Report(ILogger? logger, long hertz, OpeningStages stages, string how)
    {
        if (logger is null)
        {
            return;
        }

        logger.LogInformation(
            "devices['{DeviceId}'] at {Path}: {How} and tuned in {Stages}.",
            deviceId,
            usb.Path,
            how,
            stages
        );

        if (SignalForTheLine(logger, hertz) is not { } registers)
        {
            return;
        }

        double? decibels = CechZd1Signal.Decibels(
            CechZd1Signal.Expand(registers.Signal),
            CechZd1Signal.Expand(registers.Noise)
        );
        logger.LogInformation(
            "devices['{DeviceId}'] at {Path} locked on {Kilohertz} kHz: status 0x{Status:X4}, signal {Strength:0.0} dBm, C/N {CarrierToNoise:0.0} dB.",
            deviceId,
            usb.Path,
            hertz / 1000,
            registers.StatusAfter,
            CechZd1Signal.StrengthDbm(registers.Strength),
            decibels
        );
    }

    private SignalRegisters? SignalForTheLine(ILogger logger, long hertz)
    {
        try
        {
            return frontend.ReadSignal();
        }
        catch (DvbDeviceException unread)
        {
            logger.LogWarning(
                unread,
                "devices['{DeviceId}'] at {Path} is tuned to {Kilohertz} kHz, and its signal could not be read for the line that says how it locked; the tuner is used as it is.",
                deviceId,
                usb.Path,
                hertz / 1000
            );

            return null;
        }
    }

    internal static bool Quietly(Action action, List<Exception>? failures = null)
    {
        try
        {
            action();

            return true;
        }
        catch (Exception failed) when (failed is DvbDeviceException or ObjectDisposedException)
        {
            failures?.Add(failed);

            return false;
        }
    }

    private sealed record Naming(string DeviceId, string Opening);
}

internal sealed class OpeningStages(long started, BridgeMemory memory)
{
    private readonly List<string> marks = [];
    private long last = started;
    private long requests = memory.Requests;

    public long Started { get; } = started;

    public void Mark(string stage)
    {
        long now = Stopwatch.GetTimestamp();
        long sent = memory.Requests;
        marks.Add($"{stage} {Stopwatch.GetElapsedTime(last, now).TotalMilliseconds:0} ms/{sent - requests} requests");
        last = now;
        requests = sent;
    }

    public override string ToString() =>
        $"{Stopwatch.GetElapsedTime(Started).TotalMilliseconds:0} ms in all ({string.Join(", ", marks)})";
}
