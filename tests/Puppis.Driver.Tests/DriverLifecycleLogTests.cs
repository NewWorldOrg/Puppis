using System.Net;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Events;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class DriverLifecycleLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string root = Directory.CreateTempSubdirectory("puppis-lifecycle-").FullName;

    private readonly CapturingLogger<DriverLifecycle> log = new();

    private readonly DriverStopRequest stopRequest = new();

    private readonly DriverHello hello = new(DriverProtocol.Version, "boot-1", ["recording", "live"]) { Version = "1.2.3" };

    public void Dispose() => Directory.Delete(root, recursive: true);

    private DriverConfiguration Configuration =>
        new(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", root)],
            0,
            new TunerSettings(TunerBackend.Fake),
            [new DeviceSettings("adapter0", DeviceKind.Terrestrial), new DeviceSettings("adapter1", DeviceKind.Satellite)]
        );

    private TunerSessionManager Manager() =>
        new(
            Configuration,
            new ScriptedTunerDeviceFactory(),
            new ManualTimeProvider(Start),
            new CapturingLogger<TunerSessionManager>(),
            recordingWriters: new CountingRecordingWriterFactory()
        );

    private DriverLifecycle Lifecycle(
        TunerSessionManager manager,
        DriverHello? greeting = null,
        ILogger<DriverLifecycle>? logger = null
    ) =>
        new(manager, new DriverEventHub(), greeting ?? hello, Configuration, stopRequest, logger ?? log);

    private sealed class WritingThrough(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }

    private static void Begin(TunerSessionManager manager, string sessionId, SessionPurpose purpose) =>
        Assert.True(
            manager
                .Begin(
                    new StartSessionRequest
                    {
                        SessionId = SessionId.Parse(sessionId),
                        Purpose = purpose,
                        Tuning = new TuningRequest(TunerKind.Terrestrial, 55),
                        OutputRoot = purpose is SessionPurpose.Recording ? "primary" : null,
                        EndsAt = purpose is SessionPurpose.Recording ? Start.AddHours(1) : null,
                        RecordingId = purpose is SessionPurpose.Recording ? $"k-{sessionId}" : null,
                    }
                )
                .TryGetSession(out _)
        );

    [Fact]
    public async Task TheDriverSaysWhatItIsOnceItHasStarted()
    {
        using DriverLifecycle lifecycle = Lifecycle(Manager());

        await lifecycle.StartedAsync(CancellationToken.None);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("1.2.3", line.Values["Version"]);
        Assert.Equal("boot-1", line.Values["InstanceId"]);
        Assert.Equal(DriverProtocol.Version, line.Values["Protocol"]);
        Assert.Equal(2, line.Values["TunerCount"]);
        Assert.Equal("adapter0 (Terrestrial), adapter1 (Satellite)", line.Values["Tuners"]);
        Assert.Equal("recording, live", line.Values["Capabilities"]);
        Assert.StartsWith("The driver 1.2.3 started as boot-1; ", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADriverBuiltWithoutAVersionSaysSoRatherThanLeavingAHole()
    {
        using DriverLifecycle lifecycle = Lifecycle(Manager(), hello with { Version = null });

        await lifecycle.StartedAsync(CancellationToken.None);

        Assert.Equal("of an unknown version", Assert.Single(log.Entries).Values["Version"]);
    }

    [Fact]
    public async Task TheDriverSaysWhatAskedItToStopAndWhatWasRunningAndThenThatItHasStopped()
    {
        TunerSessionManager manager = Manager();
        using DriverLifecycle lifecycle = Lifecycle(manager);
        Begin(manager, "viewer", SessionPurpose.Live);
        Begin(manager, "rec", SessionPurpose.Recording);
        stopRequest.Record("SIGTERM");

        await lifecycle.StoppingAsync(CancellationToken.None).WaitAsync(Patience);

        CapturedLine stopping = Assert.Single(log.Saying("The driver is stopping"));
        Assert.Equal(LogLevel.Information, stopping.Level);
        Assert.Equal("it was asked to by SIGTERM", stopping.Values["Why"]);
        Assert.Equal(2, stopping.Values["SessionCount"]);
        Assert.Equal(1, stopping.Values["RecordingCount"]);
        Assert.Empty(log.Saying("The driver has stopped"));

        await lifecycle.StoppedAsync(CancellationToken.None);

        CapturedLine stopped = Assert.Single(log.Saying("The driver has stopped"));
        Assert.Equal(LogLevel.Information, stopped.Level);
        Assert.Equal(2, log.Entries.Count);
    }

    [Fact]
    public async Task ADriverStoppingWithoutHavingBeenAskedToSaysThat()
    {
        using DriverLifecycle lifecycle = Lifecycle(Manager());

        await lifecycle.StoppingAsync(CancellationToken.None).WaitAsync(Patience);

        CapturedLine stopping = Assert.Single(log.Saying("The driver is stopping"));
        Assert.Equal("its host is stopping without the driver having been asked to", stopping.Values["Why"]);
        Assert.Equal(0, stopping.Values["SessionCount"]);
        Assert.Equal(0, stopping.Values["RecordingCount"]);
    }

    [Fact]
    public async Task ADriverThatCouldNotWriteThatItIsStoppingStillStopsItsSessionsAndLetsItsReadersGo()
    {
        var picky = new RefusingToWrite<DriverLifecycle>("The driver is stopping");
        TunerSessionManager manager = Manager();
        Begin(manager, "s-1", SessionPurpose.Live);
        TunerSession session = Assert.Single(manager.Sessions);
        using DriverLifecycle lifecycle = Lifecycle(manager, logger: picky);

        Exception thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lifecycle.StoppingAsync(CancellationToken.None).WaitAsync(Patience)
        );

        Assert.Same(picky.Thrown, thrown);
        await session.Completion.WaitAsync(Patience);
        Assert.True(lifecycle.StreamsDetaching.IsCancellationRequested);
    }

    [Fact]
    public async Task ARestartThatWasAcceptedStillStopsTheDriverWhenItCouldNotBeWrittenDown()
    {
        var picky = new RefusingToWrite<DriverLifecycle>("A restart was asked for");
        await using DriverUnderTest driver = await DriverUnderTest.Start(
            reshapeServices: services => services.AddSingleton<ILoggerProvider>(new WritingThrough(picky))
        );
        using HttpClient client = driver.Client();
        using var soon = new CancellationTokenSource(Patience);

        await Record.ExceptionAsync(() => client.PostAsync(DriverEndpoints.Restart, null, soon.Token));

        Assert.True(
            SpinWait.SpinUntil(
                () => driver.Service<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested,
                Patience
            ),
            "The driver was never told to stop."
        );
        Assert.Equal(DriverStopRequest.RestartOverTheApi, driver.Service<DriverStopRequest>().AskedBy);
    }

    [Fact]
    public async Task ARestartAskedForOverTheApiIsWrittenWhenItIsAcceptedAndIsTheReasonTheDriverGivesForStopping()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        using var soon = new CancellationTokenSource(Patience);
        DriverLogBook book = driver.Service<DriverLogBook>();

        using HttpResponseMessage response = await client.PostAsync(DriverEndpoints.Restart, null, soon.Token);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        await driver.BeginStop().WaitAsync(Patience);

        DriverLogLineDto asked = Assert.Single(Lines(book), line => line.Message.StartsWith("A restart was asked for over the API", StringComparison.Ordinal));
        Assert.Equal(DriverLogLevel.Information, asked.Level);

        DriverLogLineDto stopping = Assert.Single(Lines(book), line => line.Message.StartsWith("The driver is stopping", StringComparison.Ordinal));
        Assert.Contains("because it was asked to by a restart over the API;", stopping.Message, StringComparison.Ordinal);
        Assert.True(asked.Seq < stopping.Seq);
    }

    [Fact]
    public async Task ARestartRefusedBecauseARecordingIsRunningLeavesNoLineAboutARestart()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        using var soon = new CancellationTokenSource(Patience);

        using HttpResponseMessage recording = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(DriverUnderTest.Recording("rec", DateTimeOffset.UtcNow.AddHours(1))),
            soon.Token
        );
        Assert.Equal(HttpStatusCode.Created, recording.StatusCode);

        using HttpResponseMessage response = await client.PostAsync(DriverEndpoints.Restart, null, soon.Token);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(Lines(driver.Service<DriverLogBook>()), line => line.Message.StartsWith("A restart was asked for", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRunningDriverWritesItsVersionItsBootIdAndItsTunersOnceWhenItStarts()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        DriverHello greeting = driver.Service<DriverHello>();

        DriverLogLineDto started = Assert.Single(
            Lines(driver.Service<DriverLogBook>()),
            line => line.Category == typeof(DriverLifecycle).FullName
        );

        Assert.Equal(DriverLogLevel.Information, started.Level);
        Assert.Contains($"started as {greeting.InstanceId}; protocol {DriverProtocol.Version}; ", started.Message, StringComparison.Ordinal);
        Assert.Contains(DriverCapabilities.Logs, started.Message, StringComparison.Ordinal);

        foreach (DeviceSettings device in driver.Configuration.Devices ?? [])
        {
            Assert.Contains(device.Id!, started.Message, StringComparison.Ordinal);
        }
    }

    private static IReadOnlyList<DriverLogLineDto> Lines(DriverLogBook book) => book.After(0, DriverLogBook.Capacity);
}
