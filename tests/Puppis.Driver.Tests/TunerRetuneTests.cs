using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;
using Puppis.Driver.Tuning.Usb;
using Puppis.Driver.Tuning.Usb.PixDt295;

namespace Puppis.Driver.Tests;

public sealed class TunerRetuneTests : IDisposable
{
    private const string UsbPath = "/dev/bus/usb/001/005";

    private const FrontendStatus Locked =
        FrontendStatus.Signal | FrontendStatus.Carrier | FrontendStatus.Viterbi | FrontendStatus.Sync | FrontendStatus.Lock;

    private static readonly DeviceSettings UsbTuner = new("usb1-2", DeviceKind.Terrestrial, UsbPath);

    private static readonly DeviceSettings DvbTuner = new("adapter0", DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0");

    private static readonly TuningRequest Channel22 = new(TunerKind.Terrestrial, 22);

    private static readonly TuningRequest Channel27 = new(TunerKind.Terrestrial, 27);

    private readonly CancellationTokenSource stopping = new();

    private int armed;

    public void Dispose() => stopping.Dispose();

    private static DriverConfiguration Configuration(TunerBackend backend, DeviceSettings device) =>
        new(
            OutputRoots: [new OutputRootSettings("primary", "/srv/recordings")],
            Tuner: new TunerSettings(backend),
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

    private static ITunerDevice Open(ITunerDeviceFactory factory, DeviceSettings device, TuningRequest tuning) =>
        factory.Create(device, tuning, null, HeadHold.EveryProgramme, SessionPurpose.Live, CancellationToken.None);

    private static ITunerDevice Retune(ITunerDeviceFactory factory, ITunerDevice held, DeviceSettings device, TuningRequest tuning, CancellationToken token = default) =>
        factory.Retune(held, device, tuning, null, HeadHold.EveryProgramme, SessionPurpose.Live, token);

    private (TunerDeviceFactory Factory, ScriptedDvbSystemCalls Calls) Pt3(IDescramblerFactory? descramblers = null)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var calls = new ScriptedDvbSystemCalls(clock);
        calls.ReportStatus(Locked);

        return (TunerDeviceFactory.Using(Configuration(TunerBackend.Dvb, DvbTuner), clock, calls, descramblers), calls);
    }

    private (TunerDeviceFactory Factory, FakeDt295 Fake) Dt295()
    {
        FakeDt295 fake = FakeDt295.Locking();
        fake.Broadcasting = true;
        var clock = new SteppedClock(UsbTestSupport.Start);

        return (
            TunerDeviceFactory.Using(
                Configuration(TunerBackend.Usb, UsbTuner),
                new FakeDt295Host(fake),
                new DevicePacing(clock, span => SleptFor(clock.Advance, span)),
                null,
                fake.HandlerHash()
            ),
            fake
        );
    }

    private (TunerDeviceFactory Factory, FakeUsbHost Host, FakeBridge Bridge, FakeChip Demodulator) CechZd1()
    {
        (FakeChip demodulator, FakeChip tuner) = UsbTestSupport.LockingChips();
        FakeBridge bridge = UsbTestSupport.BridgeWith(demodulator, tuner);
        var host = new FakeUsbHost(bridge);
        var clock = new ManualTimeProvider(UsbTestSupport.Start);

        return (
            TunerDeviceFactory.Using(
                Configuration(TunerBackend.Usb, UsbTuner),
                host,
                new DevicePacing(clock, span => SleptFor(clock.Advance, span))
            ),
            host,
            bridge,
            demodulator
        );
    }

    [Fact]
    public void APt3IsRetunedOnTheNodesItAlreadyHasOpenAndWhatTheChannelBeforeLeftInTheReaderIsThrownAway()
    {
        (TunerDeviceFactory factory, ScriptedDvbSystemCalls calls) = Pt3();
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);
        int opened = calls.Opened.Count;
        calls.Deliver([0x47, 22]);
        calls.Made.Clear();

        ITunerDevice retuned = Retune(factory, held, DvbTuner, Channel27);
        calls.Deliver([0x47, 27]);

        Assert.Same(held, retuned);
        Assert.Equal(opened, calls.Opened.Count);
        Assert.Empty(calls.Closed);
        Assert.Equal("tune", calls.Made[0]);
        Assert.Equal(DvbTuning.PropertiesFor(new TerrestrialChannel(27)).Bytes, calls.PropertiesSet[^1].Bytes);
        Assert.Equal([0x47, 27], retuned.Read(188, CancellationToken.None));
    }

    [Fact]
    public void APt3ThatCannotBeTunedAgainIsOpenedAfresh()
    {
        (TunerDeviceFactory factory, ScriptedDvbSystemCalls calls) = Pt3();
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);
        calls.RefusePropertySetWith = Errno.NoSuchDevice;

        TunerNotRetunedException refused = Assert.Throws<TunerNotRetunedException>(() => Retune(factory, held, DvbTuner, Channel27));

        Assert.IsType<DvbDeviceException>(refused.InnerException);
    }

    [Fact]
    public void APt3ThatDoesNotLockOnTheNewChannelIsOpenedAfreshRatherThanRefused()
    {
        (TunerDeviceFactory factory, ScriptedDvbSystemCalls calls) = Pt3();
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);
        calls.ReportStatus(FrontendStatus.Signal);

        TunerNotRetunedException refused = Assert.Throws<TunerNotRetunedException>(() => Retune(factory, held, DvbTuner, Channel27));

        Assert.Equal(TuningFailure.NoLock, Assert.IsType<DvbDeviceException>(refused.InnerException).Failure);
    }

    [Fact]
    public void APt3RetuneNobodyWaitsForStopsWaitingForTheLock()
    {
        (TunerDeviceFactory factory, ScriptedDvbSystemCalls calls) = Pt3();
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);
        calls.ReportStatus(FrontendStatus.Signal);
        calls.Resting = stopping.Cancel;

        Assert.ThrowsAny<OperationCanceledException>(() => Retune(factory, held, DvbTuner, Channel27, stopping.Token));

        Assert.True(calls.StatusReads < 10);
    }

    [Fact]
    public void APt3ReadThroughTheCardStartsTheCardAfresh()
    {
        var cards = new RenewingCards();
        (TunerDeviceFactory factory, _) = Pt3(cards);
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);

        Retune(factory, held, DvbTuner, Channel27);

        Assert.Equal(1, cards.Opened);
        Assert.Equal([HeadHold.EveryProgramme], cards.Renewals);
    }

    [Fact]
    public void ATunerAlreadyClosedIsNotRetuned()
    {
        (TunerDeviceFactory factory, _) = Pt3();
        ITunerDevice held = Open(factory, DvbTuner, Channel22);
        held.Dispose();

        Assert.Throws<TunerNotRetunedException>(() => Retune(factory, held, DvbTuner, Channel27));
    }

    [Fact]
    public void ASyntheticTunerIsOpenedAfreshForEveryChannel()
    {
        using var factory = new TunerDeviceFactory(Configuration(TunerBackend.Fake, DvbTuner), TimeProvider.System);
        using ITunerDevice held = Open(factory, DvbTuner, Channel22);

        Assert.Throws<TunerNotRetunedException>(() => Retune(factory, held, DvbTuner, Channel27));
    }

    [Fact]
    public void AFactoryThatSaysNothingOpensEveryChannelAfresh()
    {
        ITunerDeviceFactory factory = new OpensOnly();

        Assert.Throws<TunerNotRetunedException>(() => Retune(factory, new FakeTunerDevice(22), DvbTuner, Channel27));
    }

    [Fact]
    public void ADt295IsRetunedWithoutPuttingItToRestOrSwitchingTheCardOff()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = Dt295();
        using ITunerDevice held = Open(factory, UsbTuner, Channel22);
        held.Read(188, CancellationToken.None);
        fake.Writes.Clear();

        ITunerDevice retuned = Retune(factory, held, UsbTuner, Channel27);

        Assert.Same(held, retuned);
        Assert.False(fake.Disposed);
        Assert.Empty(fake.WordsWrittenTo(CardUart.Power));
        Assert.NotEqual(0u, fake.Word(CardUart.Power));
        Assert.NotEmpty(retuned.Read(188, CancellationToken.None));
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatDoesNotLockOnTheNewChannelIsNoLockAndIsKeptOnceClosed()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = Dt295();
        ITunerDevice held = Open(factory, UsbTuner, Channel22);
        fake.Demodulator[0x80] = 0xAF;

        DvbDeviceException refused = Assert.Throws<DvbDeviceException>(() => Retune(factory, held, UsbTuner, Channel27));
        held.Dispose();

        Assert.Equal(TuningFailure.NoLock, refused.Failure);
        Assert.True(factory.IsKeptOpen(UsbTuner));
        fake.Demodulator[0x80] = 0x04;
        using ITunerDevice next = Open(factory, UsbTuner, Channel27);
        Assert.NotEmpty(next.Read(188, CancellationToken.None));
        factory.Dispose();
    }

    [Fact]
    public void ADt295ThatFailsToStopItsStreamIsClosedRatherThanKept()
    {
        (TunerDeviceFactory factory, FakeDt295 fake) = Dt295();
        ITunerDevice held = Open(factory, UsbTuner, Channel22);
        fake.FailingWrite = address => address == CopyProgram.CaptureRunning;

        Assert.ThrowsAny<Exception>(() => Retune(factory, held, UsbTuner, Channel27));
        fake.FailingWrite = null;
        held.Dispose();

        Assert.False(factory.IsKeptOpen(UsbTuner));
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1IsRetunedWithoutOpeningUsbAgainOrPuttingItToSleep()
    {
        (TunerDeviceFactory factory, FakeUsbHost host, FakeBridge bridge, FakeChip demodulator) = CechZd1();
        using ITunerDevice held = Open(factory, UsbTuner, Channel22);
        int searches = demodulator.WritesTo(355).Count;
        demodulator.Written.Clear();

        ITunerDevice retuned = Retune(factory, held, UsbTuner, Channel27);
        bridge.Transfers.Enqueue(UsbTestSupport.Units(4));

        Assert.Same(held, retuned);
        Assert.Equal(1, host.Opened);
        Assert.False(bridge.Disposed);
        Assert.NotEmpty(demodulator.WritesTo(355));
        Assert.True(searches > 0);
        Assert.Equal(188, retuned.Read(188, CancellationToken.None).Length);
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1ThatDoesNotLockOnTheNewChannelIsNoLockAndIsKeptOnceClosed()
    {
        (TunerDeviceFactory factory, FakeUsbHost host, _, FakeChip demodulator) = CechZd1();
        ITunerDevice held = Open(factory, UsbTuner, Channel22);
        demodulator.Answer(1284, 0x0001);

        DvbDeviceException refused = Assert.Throws<DvbDeviceException>(() => Retune(factory, held, UsbTuner, Channel27));
        held.Dispose();

        Assert.Equal(TuningFailure.NoLock, refused.Failure);
        Assert.True(factory.IsKeptOpen(UsbTuner));
        Assert.Equal(1, host.Opened);
        factory.Dispose();
    }

    [Fact]
    public void ACechZd1IsNotAskedForASatelliteChannel()
    {
        (TunerDeviceFactory factory, _, _, _) = CechZd1();
        using ITunerDevice held = Open(factory, UsbTuner, Channel22);

        TuneParams satellite = TuneParams.Cs110(2);

        Assert.Throws<DvbDeviceException>(() =>
            factory.Retune(held, UsbTuner, satellite.ToLegacyRequest(), satellite, HeadHold.EveryProgramme, SessionPurpose.Live, CancellationToken.None)
        );
        factory.Dispose();
    }

    public static TheoryData<string> UsbTuners() => ["dt295", "cech-zd1"];

    [Theory]
    [MemberData(nameof(UsbTuners))]
    public void AUsbRetuneNobodyWaitsForStopsAndLeavesTheTunerKeptOnceClosed(string tuner)
    {
        TunerDeviceFactory factory = tuner is "dt295" ? Dt295().Factory : CechZd1().Factory;
        ITunerDevice held = Open(factory, UsbTuner, Channel22);
        StopAtTheNextWait();

        Assert.ThrowsAny<OperationCanceledException>(() => Retune(factory, held, UsbTuner, Channel27, stopping.Token));
        held.Dispose();

        Assert.True(factory.IsKeptOpen(UsbTuner));
        Volatile.Write(ref armed, 0);
        using ITunerDevice next = Open(factory, UsbTuner, Channel27);
        Assert.NotNull(next);
        factory.Dispose();
    }

    private sealed class OpensOnly : ITunerDeviceFactory
    {
        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
            new FakeTunerDevice(tuning.PhysicalChannel);
    }

    private sealed class RenewingCards : IDescramblerFactory
    {
        public int Opened { get; private set; }

        public List<HeadHold> Renewals { get; } = [];

        public bool Unscrambles => true;

        public CardIdentity? CardInHand => null;

        public IDescrambler? Open(HeadHold hold)
        {
            Opened++;

            return new Renewing(this);
        }

        private sealed class Renewing(RenewingCards cards) : IDescrambler
        {
            public byte[] Descramble(ReadOnlySpan<byte> stream) => stream.ToArray();

            public byte[] WhatItCouldNotRead() => [];

            public IDescrambler? Afresh(HeadHold hold)
            {
                cards.Renewals.Add(hold);

                return new Renewing(cards);
            }

            public void Dispose() { }
        }
    }
}
