using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;
using Puppis.Driver.Tuning.Usb;
using Puppis.Driver.Tuning.Usb.CechZd1;
using Puppis.Driver.Tuning.Usb.PixDt295;

namespace Puppis.Driver.Tests;

public sealed class UsbTunerLogTests : IDisposable
{
    private const string NamedByItsId = "devices['{DeviceId}'] at {Path}";

    private static readonly DeviceSettings Zd1 = new("tuner-zd1", DeviceKind.Terrestrial, "/dev/bus/usb/001/002");

    private static readonly DeviceSettings Dt295 = new("tuner-dt295", DeviceKind.Terrestrial, "/dev/bus/usb/001/005");

    private static readonly TuningRequest Channel22 = new(TunerKind.Terrestrial, 22);

    private static readonly TuningRequest Channel27 = new(TunerKind.Terrestrial, 27);

    private readonly CancellationTokenSource stopping = new();

    private readonly CapturingLogger<TunerDeviceFactory> log = new();

    private int armed;

    public void Dispose() => stopping.Dispose();

    private static DriverConfiguration Configuration(DeviceSettings device) =>
        new(
            OutputRoots: [new OutputRootSettings("primary", "/srv/recordings")],
            Tuner: new TunerSettings(TunerBackend.Usb),
            Devices: [device]
        );

    private void SleptFor(Action<TimeSpan> advance, TimeSpan span)
    {
        advance(span);

        if (Volatile.Read(ref armed) is 1)
        {
            stopping.Cancel();
        }
    }

    private void StopAtTheNextWait() => Volatile.Write(ref armed, 1);

    private static ITunerDevice Open(ITunerDeviceFactory factory, DeviceSettings device, TuningRequest tuning, CancellationToken token = default) =>
        factory.Create(device, tuning, null, HeadHold.EveryProgramme, SessionPurpose.Live, token);

    private static ITunerDevice Retune(ITunerDeviceFactory factory, ITunerDevice held, DeviceSettings device, TuningRequest tuning, CancellationToken token = default) =>
        factory.Retune(held, device, tuning, null, HeadHold.EveryProgramme, SessionPurpose.Live, token);

    private (TunerDeviceFactory Factory, FakeBridge Bridge, FakeChip Demodulator, Unforeseen Usb) CechZd1(ILogger? logger = null)
    {
        (FakeChip demodulator, FakeChip tuner) = UsbTestSupport.LockingChips();
        FakeBridge bridge = UsbTestSupport.BridgeWith(demodulator, tuner);
        var usb = new Unforeseen(bridge);
        var clock = new ManualTimeProvider(UsbTestSupport.Start);

        return (
            TunerDeviceFactory.Using(
                Configuration(Zd1),
                new HostOf(usb),
                new DevicePacing(clock, span => SleptFor(clock.Advance, span)),
                logger: logger ?? log
            ),
            bridge,
            demodulator,
            usb
        );
    }

    private (TunerDeviceFactory Factory, FakeDt295 Fake) PixDt295(ILogger? logger = null, bool locking = true)
    {
        FakeDt295 fake = locking ? FakeDt295.Locking() : new FakeDt295();
        fake.Broadcasting = locking;
        var clock = new SteppedClock(UsbTestSupport.Start);

        return (
            TunerDeviceFactory.Using(
                Configuration(Dt295),
                new FakeDt295Host(fake),
                new DevicePacing(clock, span => SleptFor(clock.Advance, span)),
                null,
                fake.HandlerHash(),
                logger ?? log
            ),
            fake
        );
    }

    private IReadOnlyList<CapturedLine> NamingTheTuner =>
        [.. log.Entries.Where(entry => entry.Template.StartsWith(NamedByItsId, StringComparison.Ordinal))];

    [Fact]
    public void EveryLineACechZd1WritesByItsPathAlsoNamesTheTunerByItsId()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, _) = CechZd1();

        using (ITunerDevice device = Open(factory, Zd1, Channel22))
        {
            bridge.Transfers.Enqueue(UsbTestSupport.Units(4));
            device.Read(188, CancellationToken.None);
        }

        factory.Dispose();

        Assert.Equal(
            [
                $"{NamedByItsId}: {{How}} and tuned in {{Stages}}.",
                $"{NamedByItsId} locked on {{Kilohertz}} kHz: status 0x{{Status:X4}}, signal {{Strength:0.0}} dBm, C/N {{CarrierToNoise:0.0}} dB.",
                $"{NamedByItsId}: the first bulk read, {{Bytes}} bytes, arrived {{Seconds:0.000}} s after the tuner was opened.",
                $"{NamedByItsId}: closing took {{Milliseconds:0}} ms; the tuner is {{State}}.",
            ],
            NamingTheTuner.Select(entry => entry.Template)
        );
        Assert.All(
            NamingTheTuner,
            entry =>
            {
                Assert.Equal(LogLevel.Information, entry.Level);
                Assert.Equal("tuner-zd1", entry.Values["DeviceId"]);
                Assert.Equal(bridge.Path, entry.Values["Path"]);
            }
        );
        Assert.DoesNotContain(log.Entries, entry => entry.Message.StartsWith(bridge.Path, StringComparison.Ordinal));
    }

    [Fact]
    public void ACechZd1WhoseSignalCannotBeReadForTheLineIsStillOpenedAndLeavesAWarningWithTheException()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, FakeChip demodulator, _) = CechZd1();
        var unread = new DvbDeviceException("synthetic: the signal registers were not acknowledged", TuningFailure.DeviceUnusable);
        demodulator.Answers[542] = () => throw unread;

        using (ITunerDevice device = Open(factory, Zd1, Channel22))
        {
            bridge.Transfers.Enqueue(UsbTestSupport.Units(4));
            Assert.Equal(188, device.Read(188, CancellationToken.None).Length);
        }

        factory.Dispose();

        CapturedLine warning = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.Equal(
            $"{NamedByItsId} is tuned to {{Kilohertz}} kHz, and its signal could not be read for the line that says how it locked; the tuner is used as it is.",
            warning.Template
        );
        Assert.Same(unread, warning.Exception);
        Assert.Equal("tuner-zd1", warning.Values["DeviceId"]);
        Assert.DoesNotContain(log.Entries, entry => entry.Template.Contains(" locked on {Kilohertz} kHz", StringComparison.Ordinal));
    }

    [Fact]
    public void ACechZd1ThatCannotBePutToSleepAsItIsClosedLeavesOneWarningWithWhatFailedAndIsClosed()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, _) = CechZd1();
        ITunerDevice device = Open(factory, Zd1, Channel22);
        bridge.NotAcknowledging = true;

        device.Dispose();

        CapturedLine warning = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.Equal(
            $"{NamedByItsId}: the tuner could not be stopped and put to sleep as it was closed, so it is closed rather than kept asleep for the next session.",
            warning.Template
        );
        Assert.All(Assert.IsType<AggregateException>(warning.Exception).InnerExceptions, failed => Assert.IsType<DvbDeviceException>(failed));
        Assert.Equal("tuner-zd1", warning.Values["DeviceId"]);
        Assert.Equal("closed", log.Saying("closing took")[^1].Values["State"]);
        Assert.True(bridge.Disposed);
        Assert.False(factory.IsKeptOpen(Zd1));
        bridge.NotAcknowledging = false;
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1ClosedCleanlyLeavesNoWarningAndIsKeptAsleep()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, _) = CechZd1();

        Open(factory, Zd1, Channel22).Dispose();

        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Equal("kept asleep for the next session", log.Saying("closing took")[^1].Values["State"]);
        Assert.False(bridge.Disposed);
        factory.Dispose();
    }

    [Fact]
    public void AClosingStepOfACechZd1ThatFailsInAWayNothingForesawIsNotSwallowedAndTheTunerIsStillLetGoOf()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, Unforeseen usb) = CechZd1();
        ITunerDevice device = Open(factory, Zd1, Channel22);
        var broken = new InvalidOperationException("synthetic: a state nothing foresaw");
        usb.Throws = broken;

        Assert.Same(broken, Assert.Throws<InvalidOperationException>(device.Dispose));

        Assert.True(bridge.Disposed);
        Assert.False(factory.IsKeptOpen(Zd1));
        usb.Throws = null;
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1ThatFailsToBeTunedAgainCarriesWhereItsTimeWentAndWritesNoLineOfItsOwn()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, _) = CechZd1();
        ITunerDevice held = Open(factory, Zd1, Channel22);
        int before = log.Entries.Count;
        bridge.NotAcknowledging = true;

        DvbDeviceException failed = Assert.Throws<DvbDeviceException>(() => Retune(factory, held, Zd1, Channel27));

        Assert.NotEqual(TuningFailure.NoLock, failed.Failure);
        Assert.False(string.IsNullOrEmpty(StageTimes.CarriedBy(failed)));
        Assert.DoesNotContain(log.Entries.Skip(before), entry => entry.Level >= LogLevel.Information);
        bridge.NotAcknowledging = false;
        held.Dispose();
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatFailsToBeTunedAgainCarriesWhereItsTimeWentAndLeavesOnlyTheWarningOfTheStepThatFailed()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295();
        ITunerDevice held = Open(factory, Dt295, Channel22);
        int before = log.Entries.Count;
        fake.FailingWrite = address => address == CopyProgram.CaptureRunning;

        DvbDeviceException failed = Assert.Throws<DvbDeviceException>(() => Retune(factory, held, Dt295, Channel27));

        Assert.False(string.IsNullOrEmpty(StageTimes.CarriedBy(failed)));
        CapturedLine step = Assert.Single(log.Entries.Skip(before), entry => entry.Level >= LogLevel.Information);
        Assert.Equal(LogLevel.Warning, step.Level);
        Assert.Equal($"{NamedByItsId}: {{Steps}} failed as {{When}}; the steps after it were still run.", step.Template);
        Assert.Equal("tuner-dt295", step.Values["DeviceId"]);
        Assert.Equal("stopping the capture", step.Values["Steps"]);
        Assert.Equal("its stream was stopped", step.Values["When"]);
        Assert.IsType<DvbDeviceException>(step.Exception);
        fake.FailingWrite = null;
        held.Dispose();
        factory.Dispose();
    }

    [Fact]
    public void ADt295OpeningNobodyWaitsForIsWrittenBelowTheLevelThatIsKept()
    {
        (TunerDeviceFactory factory, _) = PixDt295();
        StopAtTheNextWait();

        Assert.ThrowsAny<OperationCanceledException>(() => Open(factory, Dt295, Channel22, stopping.Token));

        CapturedLine stopped = Assert.Single(log.Saying("as nobody waits for it any more"));
        Assert.Equal(LogLevel.Debug, stopped.Level);
        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        Volatile.Write(ref armed, 0);
        factory.Dispose();
    }

    [Fact]
    public void ADt295TunedAgainForNobodyIsWrittenBelowTheLevelThatIsKept()
    {
        (TunerDeviceFactory factory, _) = PixDt295();
        ITunerDevice held = Open(factory, Dt295, Channel22);
        StopAtTheNextWait();

        Assert.ThrowsAny<OperationCanceledException>(() => Retune(factory, held, Dt295, Channel27, stopping.Token));

        CapturedLine stopped = Assert.Single(log.Saying("stopped tuning again after {Stages}, as nobody waits for it any more"));
        Assert.Equal(LogLevel.Debug, stopped.Level);
        Volatile.Write(ref armed, 0);
        held.Dispose();
        factory.Dispose();
    }

    [Fact]
    public void ADt295KeptOpenThatCannotBeReadIsOpenedAfreshAndLeavesAWarningWithTheException()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295();
        Open(factory, Dt295, Channel22).Dispose();
        bool failed = false;
        fake.FailingRead = reached => reached == CopyProgram.HookAt && !failed && (failed = true);

        using (ITunerDevice device = Open(factory, Dt295, Channel22))
        {
            Assert.NotEmpty(device.Read(188 * 10, CancellationToken.None));
        }

        CapturedLine warning = Assert.Single(log.Saying("the tuner kept open could not be read"));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal(
            $"{NamedByItsId}: the tuner kept open could not be read to see whether it is as it was left, so it is closed and opened afresh.",
            warning.Template
        );
        Assert.IsType<DvbDeviceException>(warning.Exception);
        Assert.Equal("tuner-dt295", warning.Values["DeviceId"]);
        factory.Dispose();
    }

    [Fact]
    public void ADt295KeptOpenIsClosedEvenWhenTheWarningThatItCouldNotBeReadCannotBeWritten()
    {
        var refusing = new RefusingToWrite<TunerDeviceFactory>("could not be read to see whether it is as it was left");
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295(refusing);
        Open(factory, Dt295, Channel22).Dispose();
        bool failed = false;
        fake.FailingRead = reached => reached == CopyProgram.HookAt && !failed && (failed = true);

        Assert.Same(refusing.Thrown, Assert.Throws<InvalidOperationException>(() => Open(factory, Dt295, Channel22)));

        Assert.True(fake.Disposed);
        Assert.False(factory.IsKeptOpen(Dt295));
        factory.Dispose();
    }

    [Fact]
    public void ADt295WhoseStreamStopsForAReasonOfAnotherKindCarriesThatReasonInside()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295();
        ITunerDevice device = Open(factory, Dt295, Channel22);
        var broke = new IOException("synthetic: the bulk endpoint stalled");
        fake.BulkThrows = broke;

        DvbDeviceException stopped = Assert.Throws<DvbDeviceException>(() => ReadUntilItStops(device));

        Assert.Same(broke, stopped.InnerException);
        fake.BulkThrows = null;
        device.Dispose();
        factory.Dispose();
    }

    [Fact]
    public void TheSummaryOfADt295NamesTheTunerByItsId()
    {
        (TunerDeviceFactory factory, _) = PixDt295();

        using (ITunerDevice device = Open(factory, Dt295, Channel22))
        {
            device.Quality!.Measure();
            device.Quality!.Measure();
        }

        CapturedLine summary = Assert.Single(log.Saying("started, tuned to {Channel} and streaming after"));
        Assert.StartsWith(NamedByItsId, summary.Template, StringComparison.Ordinal);
        Assert.Equal("tuner-dt295", summary.Values["DeviceId"]);
        Assert.Equal(Dt295.DevicePath, summary.Values["Path"]);
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1ThatDidNotLockIsLetGoOfEvenWhenPuttingItToSleepFailsInAWayNothingForesaw()
    {
        var broken = new InvalidOperationException("synthetic: a state nothing foresaw");
        Unforeseen? connection = null;
        var arming = new DoingOn("the tune that did not lock took", () => connection!.Throws = broken, log);
        (TunerDeviceFactory factory, FakeBridge bridge, FakeChip demodulator, Unforeseen usb) = CechZd1(arming);
        connection = usb;
        NeverLocks(demodulator);

        Assert.Same(broken, Assert.Throws<InvalidOperationException>(() => Open(factory, Zd1, Channel22)));

        Assert.True(bridge.Disposed);
        usb.Throws = null;
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1KeptAsleepThatDidNotLockIsLetGoOfEvenWhenPuttingItToSleepFailsInAWayNothingForesaw()
    {
        var broken = new InvalidOperationException("synthetic: a state nothing foresaw");
        Unforeseen? connection = null;
        var arming = new DoingOn("the tune that did not lock took", () => connection!.Throws = broken, log);
        (TunerDeviceFactory factory, FakeBridge bridge, FakeChip demodulator, Unforeseen usb) = CechZd1(arming);
        connection = usb;
        Open(factory, Zd1, Channel22).Dispose();
        Assert.True(factory.IsKeptOpen(Zd1));
        NeverLocks(demodulator);

        Assert.Same(broken, Assert.Throws<InvalidOperationException>(() => Open(factory, Zd1, Channel22)));

        Assert.True(bridge.Disposed);
        usb.Throws = null;
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1NobodyWaitsForIsLetGoOfEvenWhenItsCaptureCannotBeStoppedInAWayNothingForesaw()
    {
        var broken = new InvalidOperationException("synthetic: a state nothing foresaw");
        (TunerDeviceFactory factory, FakeBridge bridge, _, Unforeseen usb) = CechZd1();
        bool failing = false;
        usb.ThrowsAtAWrite = (setup, data) =>
        {
            uint address = FakeBridge.AddressOf(setup);

            if (address == TransportCapture.FirstCore)
            {
                stopping.Cancel();
            }

            failing |= stopping.IsCancellationRequested && address == 0xD02010 && data.Contains((byte)0x04);

            return failing ? broken : null;
        };

        Assert.Same(broken, Assert.Throws<InvalidOperationException>(() => Open(factory, Zd1, Channel22, stopping.Token)));

        Assert.True(bridge.Disposed);
        usb.ThrowsAtAWrite = null;
        factory.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACechZd1KeptAsleepThatDoesNotAnswerAMeasurementIsLetGoOfEvenWhenPuttingItToSleepFailsInAWayNothingForesaw(bool nobodyWaits)
    {
        var broken = new InvalidOperationException("synthetic: a state nothing foresaw");
        Unforeseen? connection = null;
        var arming = new DoingOn(
            "did not answer while its reception was being measured",
            () =>
            {
                connection!.Throws = broken;

                if (nobodyWaits)
                {
                    stopping.Cancel();
                }
            },
            log
        );
        (TunerDeviceFactory factory, FakeBridge bridge, _, Unforeseen usb) = CechZd1(arming);
        connection = usb;
        Open(factory, Zd1, Channel22).Dispose();
        Assert.True(factory.IsKeptOpen(Zd1));
        bridge.NotAcknowledging = true;

        Assert.Same(broken, Assert.Throws<InvalidOperationException>(() => factory.Tune(Zd1, TuneParams.Terrestrial(22), stopping.Token)));

        Assert.True(bridge.Disposed);
        CapturedLine unanswered = Assert.Single(log.Saying("did not answer while its reception was being measured"));
        Assert.Equal("tuner-zd1", unanswered.Values["DeviceId"]);
        Assert.IsType<DvbDeviceException>(unanswered.Exception);
        usb.Throws = null;
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1KeptAsleepThatDoesNotLockIsNamedByItsIdWhenItIsStartedAfresh()
    {
        (TunerDeviceFactory factory, FakeBridge bridge, _, _) = CechZd1();
        Open(factory, Zd1, Channel22).Dispose();
        Assert.True(factory.IsKeptOpen(Zd1));
        bridge.NotAcknowledging = true;

        Assert.Throws<DvbDeviceException>(() => Open(factory, Zd1, Channel22));

        CapturedLine afresh = Assert.Single(log.Saying("kept open since the last session did not lock"));
        Assert.Equal(LogLevel.Warning, afresh.Level);
        Assert.Equal("tuner-zd1", afresh.Values["DeviceId"]);
        Assert.Equal(Zd1.DevicePath, afresh.Values["Path"]);
        Assert.IsType<DvbDeviceException>(afresh.Exception);
        Assert.Contains(" ms", Assert.IsType<string>(afresh.Values["Stages"]), StringComparison.Ordinal);
        bridge.NotAcknowledging = false;
        factory.Dispose();
    }

    [Theory]
    [InlineData(false, "gave up without a lock")]
    [InlineData(true, "as nobody waits for it any more")]
    public void ADt295WhoseOpeningIsGivenUpIsLetGoOfEvenWhenTheLineThatSaysSoCannotBeWritten(bool locking, string line)
    {
        var refusing = new RefusingToWrite<TunerDeviceFactory>(line);
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295(refusing, locking);

        if (locking)
        {
            StopAtTheNextWait();
        }

        Assert.Same(refusing.Thrown, Assert.Throws<InvalidOperationException>(() => Open(factory, Dt295, Channel22, stopping.Token)));

        Assert.True(fake.Disposed || factory.IsKeptOpen(Dt295));
        Volatile.Write(ref armed, 0);
        factory.Dispose();
    }

    [Fact]
    public void ADt295WhoseOpeningFailsCarriesWhereItsTimeWentAndWritesNoLineOfItsOwnAboutGivingUp()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295();
        fake.FailingWrite = address => address == CopyProgram.CaptureRunning;

        DvbDeviceException failed = Assert.Throws<DvbDeviceException>(() => Open(factory, Dt295, Channel22));

        Assert.NotEqual(TuningFailure.NoLock, failed.Failure);
        Assert.False(string.IsNullOrEmpty(StageTimes.CarriedBy(failed)));
        Assert.Empty(log.Saying("gave up after"));
        fake.FailingWrite = null;
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatCanNeitherBePutToRestNorClosedLeavesTwoWarningsThatCarryTheirExceptions()
    {
        var refusing = new RefusingToWrite<TunerDeviceFactory>("the steps after it were still run");
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295(refusing);
        ITunerDevice device = Open(factory, Dt295, Channel22);
        fake.BeforeWrite = _ => throw new InvalidOperationException("synthetic: a state nothing foresaw");

        device.Dispose();

        CapturedLine unrested = Assert.Single(refusing.Saying("the tuner could not be put to rest, so it is closed"));
        Assert.Equal(LogLevel.Warning, unrested.Level);
        Assert.Same(refusing.Thrown, unrested.Exception);
        Assert.Equal("tuner-dt295", unrested.Values["DeviceId"]);
        CapturedLine unclosed = Assert.Single(refusing.Saying("closing the tuner failed, and nothing more is done to it"));
        Assert.Equal(LogLevel.Warning, unclosed.Level);
        Assert.Same(refusing.Thrown, unclosed.Exception);
        Assert.Equal("tuner-dt295", unclosed.Values["DeviceId"]);
        Assert.True(fake.Disposed);
        fake.BeforeWrite = null;
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatCannotBePutToRestIsClosedEvenWhenTheWarningThatSaysSoCannotBeWritten()
    {
        var unwritten = new InvalidOperationException("synthetic: the line could not be written");
        bool refusing = false;
        var picky = new DoingOn(
            "devices['tuner-dt295'] at",
            () =>
            {
                if (refusing)
                {
                    throw unwritten;
                }
            },
            log
        );
        (TunerDeviceFactory factory, FakeDt295 fake) = PixDt295(picky);
        ITunerDevice device = Open(factory, Dt295, Channel22);
        fake.BeforeWrite = _ => throw new InvalidOperationException("synthetic: a state nothing foresaw");
        refusing = true;

        Assert.Same(unwritten, Assert.Throws<InvalidOperationException>(device.Dispose));

        Assert.True(fake.Disposed);
        refusing = false;
        fake.BeforeWrite = null;
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatDidNotLockCarriesWhereItsTimeWentToWhoeverRefusesTheSession()
    {
        (TunerDeviceFactory factory, _) = PixDt295(locking: false);

        DvbDeviceException unlocked = Assert.Throws<DvbDeviceException>(() => Open(factory, Dt295, Channel22));

        Assert.Equal(TuningFailure.NoLock, unlocked.Failure);
        Assert.Contains(" ms", StageTimes.CarriedBy(unlocked), StringComparison.Ordinal);
        Assert.Single(log.Saying("gave up without a lock after"));
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1ThatDidNotLockCarriesWhereItsTimeWentToWhoeverRefusesTheSession()
    {
        (TunerDeviceFactory factory, _, FakeChip demodulator, _) = CechZd1();
        NeverLocks(demodulator);

        DvbDeviceException unlocked = Assert.Throws<DvbDeviceException>(() => Open(factory, Zd1, Channel22));

        Assert.Equal(TuningFailure.NoLock, unlocked.Failure);
        Assert.Contains(" ms", StageTimes.CarriedBy(unlocked), StringComparison.Ordinal);
        Assert.Single(log.Saying("the tune that did not lock took"));
        factory.Dispose();
    }

    private static void NeverLocks(FakeChip demodulator)
    {
        demodulator.Answer(1284, 0x0001, 0x0001, 0x0001, 0x0002);
        demodulator.Answer(Dib8000.Status, 0x0000);
    }

    private static void ReadUntilItStops(ITunerDevice device)
    {
        for (int read = 0; read < 10_000; read++)
        {
            device.Read(188 * 64, CancellationToken.None);
        }
    }

    private sealed class Unforeseen(FakeBridge bridge) : IUsbConnection
    {
        public Exception? Throws { get; set; }

        public Func<UsbSetup, byte[], Exception?>? ThrowsAtAWrite { get; set; }

        public string Path => bridge.Path;

        public int ControlIn(UsbSetup setup, Span<byte> data, TimeSpan timeout) =>
            Throws is { } failure ? throw failure : bridge.ControlIn(setup, data, timeout);

        public void ControlOut(UsbSetup setup, ReadOnlySpan<byte> data, TimeSpan timeout)
        {
            if ((Throws ?? ThrowsAtAWrite?.Invoke(setup, data.ToArray())) is { } failure)
            {
                throw failure;
            }

            bridge.ControlOut(setup, data, timeout);
        }

        public IUsbBulkReader ReadBulk(byte endpoint, int transferBytes, int transfersInFlight) =>
            bridge.ReadBulk(endpoint, transferBytes, transfersInFlight);

        public void Dispose() => bridge.Dispose();
    }

    private sealed class DoingOn(string partOfTheMessage, Action then, ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            inner.Log(logLevel, eventId, state, exception, formatter);

            if (formatter(state, exception).Contains(partOfTheMessage, StringComparison.Ordinal))
            {
                then();
            }
        }
    }

    private sealed class HostOf(IUsbConnection usb) : IUsbHost
    {
        public IReadOnlyList<UsbDeviceNode> List() => [];

        public UsbModel ModelAt(string path) => CechZd1TunerDevice.Model;

        public IUsbConnection Open(string path, byte interfaceNumber) => usb;
    }
}
