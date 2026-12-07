using System.Net;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Usb.CechZd1;

namespace Puppis.Driver.Tests;

public sealed class TunerPresenceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("carina-presence-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void AFrontendIsPresentWhileItsNodeIsThere()
    {
        string frontend = Path.Combine(root, "frontend0");
        File.WriteAllText(frontend, string.Empty);
        var device = new DeviceSettings("adapter0.frontend0", DeviceKind.Terrestrial, frontend);

        Assert.True(new DvbPresence().IsPresent(device, new TunerHardwareDto { DevicePath = frontend }));

        File.Delete(frontend);

        Assert.False(new DvbPresence().IsPresent(device, new TunerHardwareDto { DevicePath = frontend }));
    }

    [Fact]
    public void AUsbTunerIsPresentWhileItsPortHoldsTheSameModel()
    {
        var presence = new UsbPresence(root);
        var device = new DeviceSettings("usb1-2", DeviceKind.Terrestrial);

        Assert.False(presence.IsPresent(device, new TunerHardwareDto { UsbPort = "1-2" }));

        Port("1-2", CechZd1TunerDevice.Model.VendorId, CechZd1TunerDevice.Model.ProductId);

        Assert.True(presence.IsPresent(device, new TunerHardwareDto { UsbPort = "1-2" }));
    }

    [Fact]
    public void APortHoldingAnotherDeviceDoesNotCountAsTheTuner()
    {
        Port("1-2", 0x1234, 0x5678);

        Assert.False(
            new UsbPresence(root).IsPresent(
                new DeviceSettings("usb1-2", DeviceKind.Terrestrial),
                new TunerHardwareDto { UsbPort = "1-2" }
            )
        );
    }

    [Fact]
    public void AUsbTunerNeverDetectedIsLookedForAtThePortItsIdNames()
    {
        Port("1-2", CechZd1TunerDevice.Model.VendorId, CechZd1TunerDevice.Model.ProductId);

        Assert.True(
            new UsbPresence(root).IsPresent(new DeviceSettings("usb1-2", DeviceKind.Terrestrial), new TunerHardwareDto())
        );
    }

    private void Port(string port, ushort vendor, ushort product)
    {
        string directory = Path.Combine(root, port);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "idVendor"), $"{vendor:x4}\n");
        File.WriteAllText(Path.Combine(directory, "idProduct"), $"{product:x4}\n");
    }
}

public sealed class TunerPatrolTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly DriverConfiguration Configuration = new(
        "/run/carina/driver.sock",
        [new OutputRootSettings("primary", "/srv/recordings")],
        6,
        new TunerSettings(TunerBackend.Dvb),
        [
            new DeviceSettings("adapter0.frontend0", DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0"),
            new DeviceSettings("adapter1.frontend0", DeviceKind.Terrestrial, "/dev/dvb/adapter1/frontend0"),
        ]
    );

    [Fact]
    public void AnIdleTunerFoundInItsPlaceIsMarkedSeenNow()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();

        clock.Advance(TimeSpan.FromMinutes(1));
        Patrol(book, presence, clock, busy: []).Walk();

        TunerHardwareDto hardware = book.For(Configuration.Devices![0]);
        Assert.True(hardware.Present);
        Assert.Equal(Start.AddMinutes(1), hardware.LastSeenAt);
    }

    [Fact]
    public void AnIdleTunerGoneFromItsPlaceIsMarkedMissingAndKeepsWhenItWasLastSeen()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        TunerPatrol patrol = Patrol(book, presence, clock, busy: []);

        patrol.Walk();
        presence.Missing.Add("adapter0.frontend0");
        clock.Advance(TimeSpan.FromMinutes(1));
        patrol.Walk();

        TunerHardwareDto hardware = book.For(Configuration.Devices![0]);
        Assert.False(hardware.Present);
        Assert.Equal(Start, hardware.LastSeenAt);
    }

    [Fact]
    public void ATunerPluggedBackInIsPresentAgain()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        TunerPatrol patrol = Patrol(book, presence, clock, busy: []);

        presence.Missing.Add("adapter0.frontend0");
        patrol.Walk();
        presence.Missing.Clear();
        patrol.Walk();

        Assert.True(book.For(Configuration.Devices![0]).Present);
    }

    [Fact]
    public void ATunerASessionHoldsIsNotLookedAt()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();

        Patrol(book, presence, clock, busy: ["adapter0.frontend0"]).Walk();

        Assert.Equal(["adapter1.frontend0"], presence.Asked);
        Assert.Null(book.For(Configuration.Devices![0]).Present);
    }

    [Fact]
    public void ADetectionCountsAsSeeingTheTuner()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);

        book.Remember([
            new TunerDetection(
                "adapter0.frontend0",
                [DeviceKind.Terrestrial],
                DeviceDetection.Busy,
                null,
                "/dev/dvb/adapter0/frontend0"
            ),
        ]);

        TunerHardwareDto hardware = book.For(Configuration.Devices![0]);
        Assert.True(hardware.Present);
        Assert.Equal(Start, hardware.LastSeenAt);
    }

    [Fact]
    public void ATunerThatCannotBeLookedForDoesNotStopThePatrolOrTheDriver()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        presence.Throwing.Add("adapter0.frontend0");

        Patrol(book, presence, clock, busy: []).Walk();

        Assert.Null(book.For(Configuration.Devices![0]).Present);
        Assert.True(book.For(Configuration.Devices![1]).Present);
    }

    [Fact]
    public void ATunerThatCannotBeLookedForIsWrittenAsAWarningWithItsException()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        presence.Throwing.Add("adapter0.frontend0");
        var log = new CapturingLogger<TunerPatrol>();

        new TunerPatrol(Configuration, book, presence, () => [], clock, log).Walk();

        CapturedLine failed = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, failed.Level);
        Assert.IsType<ArgumentException>(failed.Exception);
        Assert.Equal("adapter0.frontend0", failed.Values["DeviceId"]);
        Assert.Equal(TunerPatrol.Interval, failed.Values["Interval"]);
    }

    [Fact]
    public void WhatFollowsFromLookingAtOneTunerFailingIsWrittenWithItsExceptionAndTheOtherTunersAreStillLookedFor()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        var log = new CapturingLogger<TunerPatrol>();
        var broken = new InvalidOperationException("synthetic: what follows from the look failed in a way nothing foresaw");
        List<string> followed = [];
        var patrol = new TunerPatrol(
            Configuration,
            book,
            presence,
            () => [],
            clock,
            log,
            (device, _) =>
            {
                followed.Add(device.Id!);

                if (device.Id == "adapter0.frontend0")
                {
                    throw broken;
                }
            }
        );

        patrol.Walk();

        Assert.Equal(["adapter0.frontend0", "adapter1.frontend0"], followed);
        Assert.True(book.For(Configuration.Devices![1]).Present);
        CapturedLine failed = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.Same(broken, failed.Exception);
        Assert.StartsWith("Looking for the tuner {DeviceId} failed part way,", failed.Template, StringComparison.Ordinal);
        Assert.Equal("adapter0.frontend0", failed.Values["DeviceId"]);
        Assert.Equal(TunerPatrol.Interval, failed.Values["Interval"]);
    }

    [Fact]
    public void ATunerThatKeepsFailingToBeLookedForIsWrittenOnceAndOnceMoreWhenItCanBeLookedForAgain()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var presence = new ScriptedPresence();
        presence.Throwing.Add("adapter0.frontend0");
        var log = new CapturingLogger<TunerPatrol>();
        var patrol = new TunerPatrol(Configuration, book, presence, () => [], clock, log);

        patrol.Walk();
        patrol.Walk();
        patrol.Walk();

        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], log.Entries.Select(entry => entry.Level));
        Assert.All(log.Entries, entry => Assert.Equal("adapter0.frontend0", entry.Values["DeviceId"]));
        Assert.Null(log.Entries[1].Exception);

        presence.Throwing.Clear();
        patrol.Walk();
        patrol.Walk();

        CapturedLine again = log.Entries[^1];
        Assert.Equal(4, log.Entries.Count);
        Assert.Equal(LogLevel.Information, again.Level);
        Assert.Equal("The tuner {DeviceId} can be looked for again.", again.Template);
        Assert.Equal("adapter0.frontend0", again.Values["DeviceId"]);

        presence.Throwing.Add("adapter0.frontend0");
        patrol.Walk();

        Assert.Equal(LogLevel.Warning, log.Entries[^1].Level);
    }

    [Fact]
    public void WhatFollowsFromALookThatKeepsFailingIsWrittenOnceAgainWhenTheFailureChangesAndOnceMoreWhenItPasses()
    {
        var clock = new ManualTimeProvider(Start);
        var book = new TunerHardwareBook(Configuration, clock);
        var log = new CapturingLogger<TunerPatrol>();
        Exception? broken = new InvalidOperationException("synthetic: what follows from the look failed in a way nothing foresaw");
        var patrol = new TunerPatrol(
            Configuration,
            book,
            new ScriptedPresence(),
            () => [],
            clock,
            log,
            (device, _) =>
            {
                if (device.Id == "adapter0.frontend0" && broken is not null)
                {
                    throw broken;
                }
            }
        );

        patrol.Walk();
        patrol.Walk();
        broken = new InvalidOperationException("synthetic: another way nothing foresaw");
        patrol.Walk();

        Assert.Equal([LogLevel.Error, LogLevel.Debug, LogLevel.Error], log.Entries.Select(entry => entry.Level));
        Assert.Same(broken, log.Entries[2].Exception);
        Assert.Null(log.Entries[1].Exception);
        Assert.All(log.Entries, entry => Assert.Equal("adapter0.frontend0", entry.Values["DeviceId"]));

        broken = null;
        patrol.Walk();
        patrol.Walk();

        Assert.Equal(4, log.Entries.Count);
        Assert.Equal(LogLevel.Information, log.Entries[3].Level);
        Assert.Equal("Looking for the tuner {DeviceId} passes again.", log.Entries[3].Template);
        Assert.Equal("adapter0.frontend0", log.Entries[3].Values["DeviceId"]);
    }

    [Fact]
    public void ThePatrolGoesRoundOnceAMinute()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), TunerPatrol.Interval);
    }

    private static TunerPatrol Patrol(
        TunerHardwareBook book,
        ITunerPresence presence,
        TimeProvider clock,
        IReadOnlyList<string> busy
    ) =>
        new(Configuration, book, presence, () => busy, clock);

    private sealed class ScriptedPresence : ITunerPresence
    {
        public HashSet<string> Missing { get; } = new(StringComparer.Ordinal);

        public List<string> Asked { get; } = [];

        public HashSet<string> Throwing { get; } = new(StringComparer.Ordinal);

        public bool IsPresent(DeviceSettings device, TunerHardwareDto hardware)
        {
            Asked.Add(device.Id!);

            if (Throwing.Contains(device.Id!))
            {
                throw new ArgumentException("synthetic: a path that cannot be built");
            }

            return !Missing.Contains(device.Id!);
        }
    }
}

public sealed class TunerPresenceApiTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ATunerSaysWhetherItIsThereAndWhenItWasLastSeen()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();

        using HttpResponseMessage response = await client.GetAsync(
            DriverEndpoints.Tuners,
            new CancellationTokenSource(Patience).Token
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        IReadOnlyList<TunerSnapshot>? tuners = await DriverUnderTest.Read(
            response,
            DriverJson.Context.IReadOnlyListTunerSnapshot
        );

        Assert.All(tuners ?? [], tuner =>
        {
            Assert.True(tuner.Hardware?.Present);
            Assert.NotNull(tuner.Hardware?.LastSeenAt);
        });
    }
}
