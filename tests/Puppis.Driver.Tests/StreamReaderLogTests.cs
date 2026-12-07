using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class StreamReaderLogTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly ManualTimeProvider clock = new(new DateTimeOffset(2026, 8, 13, 21, 0, 0, TimeSpan.Zero));

    private readonly CapturingLogger<TunerSessionManager> log = new();

    private readonly List<TunerSession> started = [];

    public void Dispose()
    {
        foreach (TunerSession session in started)
        {
            session.Dispose();
        }
    }

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource aborting = new();

        public CancellationToken RequestAborted
        {
            get => aborting.Token;
            set { }
        }

        public bool Aborted { get; private set; }

        public void Abort()
        {
            Aborted = true;
            aborting.Cancel();
        }
    }

    private sealed class Body : MemoryStream
    {
        private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;
        private long taken;

        public long Taken => Interlocked.Read(ref taken);

        public Exception? BreaksWith { get; init; }

        public bool HoldsEveryWriteAfterTheFirst { get; init; }

        public bool HasBytes => Volatile.Read(ref writes) > 0;

        public void LetTheRestThrough() => open.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref writes) > 1 && BreaksWith is { } broken)
            {
                throw broken;
            }

            if (Volatile.Read(ref writes) > 1 && HoldsEveryWriteAfterTheFirst)
            {
                await open.Task.WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Add(ref taken, buffer.Length);
        }
    }

    private sealed class Response(Body body) : HttpResponseFeature
    {
        public override bool HasStarted => body.HasBytes;
    }

    private TunerSessionManager Manager()
    {
        var configuration = new DriverConfiguration(
            "/run/carina/driver.sock",
            [],
            6,
            new TunerSettings(TunerBackend.Fake),
            [new DeviceSettings("adapter0", DeviceKind.Terrestrial)]
        );

        return new TunerSessionManager(configuration, new ScriptedTunerDeviceFactory(), clock, log);
    }

    private TunerSession Begin(TunerSessionManager manager, string sessionId)
    {
        SessionStart start = manager.Begin(
            new StartSessionRequest
            {
                SessionId = SessionId.Parse(sessionId),
                Purpose = SessionPurpose.Live,
                Tuning = new TuningRequest(TunerKind.Terrestrial, 55),
            }
        );

        Assert.True(start.TryGetSession(out TunerSession? session), start.Detail);
        started.Add(session);

        return session;
    }

    private static (HttpContext Context, Lifetime Lifetime) Ask(Body body, string sessionId, string? subscriber = null)
    {
        var lifetime = new Lifetime();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(
            new HttpRequestFeature
            {
                Method = "GET",
                Path = $"{DriverEndpoints.Sessions}/{sessionId}/stream",
                QueryString = subscriber is null ? string.Empty : $"?{DriverEndpoints.SubscriberQuery}={subscriber}",
            }
        );
        features.Set<IHttpResponseFeature>(new Response(body));
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
        features.Set<IHttpRequestLifetimeFeature>(lifetime);

        var context = new DefaultHttpContext(features);
        context.Request.RouteValues["id"] = sessionId;

        return (context, lifetime);
    }

    private static void AwaitBytes(Body body) =>
        Assert.True(SpinWait.SpinUntil(() => body.HasBytes, Patience), "Nothing of the stream reached the reader.");

    private CapturedLine TheReaderLeft(string sessionId)
    {
        CapturedLine line = Assert.Single(log.Saying("reader left the stream"), line => Equals(line.Values["SessionId"], sessionId));

        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.True(Assert.IsType<double>(line.Values["Seconds"]) >= 0);

        return line;
    }

    [Fact]
    public async Task AReaderWhoseSessionWasStoppedLeavesALineSayingHowTheSessionEnded()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        session.Stop();
        await streaming.WaitAsync(Patience);

        CapturedLine line = TheReaderLeft("s-1");
        Assert.Equal("viewer", line.Values["Kind"]);
        Assert.Equal("the session ended (requested)", line.Values["Why"]);
        Assert.False(lifetime.Aborted);
        Assert.True(body.Taken > 0);
        Assert.Equal(body.Taken, line.Values["BytesSent"]);
        Assert.Matches(
            $@"^The viewer reader left the stream of session s-1 on adapter0 after \d+\.\d s, having been sent {body.Taken} bytes: the session ended \(requested\)\.$",
            line.Message
        );
    }

    [Fact]
    public async Task AReaderThatClosedTheConnectionLeavesALineSayingItWasTheReader()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        lifetime.Abort();
        await streaming.WaitAsync(Patience);

        CapturedLine line = TheReaderLeft("s-1");
        Assert.Equal("the reader closed the connection", line.Values["Why"]);
        Assert.Equal(SessionState.Active, session.State);
    }

    [Fact]
    public async Task AReaderCutLooseBecauseTheDriverIsStoppingLeavesALineSayingSo()
    {
        TunerSessionManager manager = Manager();
        Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");
        using var detaching = new CancellationTokenSource();

        Task streaming = SessionStreamHandler.Invoke(context, manager, streamsDetaching: detaching.Token, logger: log);
        AwaitBytes(body);
        await detaching.CancelAsync();
        await streaming.WaitAsync(Patience);

        Assert.Equal("the driver is shutting down", TheReaderLeft("s-1").Values["Why"]);
        Assert.True(lifetime.Aborted);
    }

    [Fact]
    public async Task AReaderWhoseSessionFailedLeavesALineThatNamesHowTheSessionEndedAndIsCutOff()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        session.Broadcaster.Close(new IOException("the tuning was lost"), SessionStopReason.DeviceFailed);
        await streaming.WaitAsync(Patience);

        Assert.Equal("the session ended (deviceFailed)", TheReaderLeft("s-1").Values["Why"]);
        Assert.True(lifetime.Aborted);
    }

    [Fact]
    public async Task AReaderTheSessionCutOffForBeingSlowLeavesALineSayingTheDriverDisconnectedIt()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body { HoldsEveryWriteAfterTheFirst = true };
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1", DriverEndpoints.SurveySubscriber);

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        Assert.True(SpinWait.SpinUntil(() => session.Broadcaster.SubscriberCount is 0, Patience));
        body.LetTheRestThrough();
        await streaming.WaitAsync(Patience);

        CapturedLine line = TheReaderLeft("s-1");
        Assert.Equal("survey", line.Values["Kind"]);
        Assert.Equal("the driver disconnected it for not taking the stream fast enough", line.Values["Why"]);
        Assert.True(lifetime.Aborted);
    }

    [Fact]
    public async Task AReaderWhoseSessionFailedWhileTheDriverWasWaitingToStopIsToldHowTheSessionEndedAndNotThatTheDriverIsStopping()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        Assert.True(manager.TryEnterDrainingUnlessRecording(out _));
        session.Broadcaster.Close(new IOException("the tuning was lost"), SessionStopReason.DeviceFailed);
        await streaming.WaitAsync(Patience);

        Assert.Equal("the session ended (deviceFailed)", TheReaderLeft("s-1").Values["Why"]);
        Assert.True(lifetime.Aborted);
    }

    [Fact]
    public async Task AReaderCutOffForBeingSlowWhileTheDriverWasWaitingToStopIsToldItWasSlowAndNotThatTheDriverIsStopping()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body { HoldsEveryWriteAfterTheFirst = true };
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1", DriverEndpoints.SurveySubscriber);

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        Assert.True(manager.TryEnterDrainingUnlessRecording(out _));
        Assert.True(SpinWait.SpinUntil(() => session.Broadcaster.SubscriberCount is 0, Patience));
        body.LetTheRestThrough();
        await streaming.WaitAsync(Patience);

        Assert.Equal(
            "the driver disconnected it for not taking the stream fast enough",
            TheReaderLeft("s-1").Values["Why"]
        );
        Assert.True(lifetime.Aborted);
    }

    [Fact]
    public async Task AReaderTheStoppingDriverCutLooseFromASessionThatIsStillRunningIsToldTheDriverIsStopping()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var body = new Body();
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        Task streaming = SessionStreamHandler.Invoke(context, manager, logger: log);
        AwaitBytes(body);
        Assert.True(manager.TryEnterDrainingUnlessRecording(out _));
        manager.DetachEverySubscriber();
        await streaming.WaitAsync(Patience);

        Assert.Equal("the driver is shutting down", TheReaderLeft("s-1").Values["Why"]);
        Assert.True(lifetime.Aborted);
        Assert.Equal(SessionState.Active, session.State);
    }

    [Fact]
    public async Task AFailureTheStreamDidNotExpectReachesTheBoundaryWhichWritesItOnceAndCutsTheConnection()
    {
        TunerSessionManager manager = Manager();
        TunerSession session = Begin(manager, "s-1");
        var broken = new InvalidOperationException("the response could not be written");
        var body = new Body { BreaksWith = broken };
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");
        var boundary = new CapturingLogger<StreamReaderLogTests>();

        await EndpointBoundary
            .InvokeAsync(context, inner => SessionStreamHandler.Invoke(inner, manager, logger: log), boundary)
            .WaitAsync(Patience);

        CapturedLine line = Assert.Single(boundary.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(broken, line.Exception);
        Assert.Equal("GET", line.Values["Method"]);
        Assert.Equal($"{DriverEndpoints.Sessions}/s-1/stream", line.Values["Path"]);
        Assert.True(lifetime.Aborted);
        Assert.Empty(log.Saying("reader left the stream"));
        Assert.Equal(0, session.Broadcaster.SubscriberCount);
        Assert.Equal(SessionState.Active, session.State);
    }

    [Fact]
    public async Task AFailureTheStreamDidNotExpectIsNotSwallowedByTheHandlerItself()
    {
        TunerSessionManager manager = Manager();
        Begin(manager, "s-1");
        var broken = new InvalidOperationException("the response could not be written");
        var body = new Body { BreaksWith = broken };
        (HttpContext context, Lifetime lifetime) = Ask(body, "s-1");

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SessionStreamHandler.Invoke(context, manager, logger: log).WaitAsync(Patience)
        );

        Assert.Same(broken, thrown);
        Assert.False(lifetime.Aborted);
    }

    [Fact]
    public async Task AClientThatHangsUpOnTheRunningDriverLeavesTheLineAboutTheReaderAndNothingAboutAFailure()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        using var soon = new CancellationTokenSource(Patience);

        using HttpResponseMessage created = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(DriverUnderTest.Live("watched-one")),
            soon.Token
        );

        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);

        await HangUpAfterTheFirstPacketAsync(driver, "watched-one", soon.Token);

        DriverLogBook book = driver.Service<DriverLogBook>();

        Assert.True(
            SpinWait.SpinUntil(() => LinesOf(book).Any(line => line.Message.Contains("reader left the stream", StringComparison.Ordinal)), Patience),
            "The driver never wrote that the reader had left."
        );

        DriverLogLineDto left = Assert.Single(LinesOf(book), line => line.Message.Contains("reader left the stream", StringComparison.Ordinal));

        Assert.Equal(DriverLogLevel.Information, left.Level);
        Assert.Equal(typeof(SessionStreamHandler).FullName, left.Category);
        Assert.Matches(
            @"^The viewer reader left the stream of session watched-one on \S+ after \d+\.\d s, having been sent \d+ bytes: the reader closed the connection\.$",
            left.Message
        );
        Assert.DoesNotContain(LinesOf(book), line => line.Level is DriverLogLevel.Error or DriverLogLevel.Critical);
    }

    private static IReadOnlyList<DriverLogLineDto> LinesOf(DriverLogBook book) => book.After(0, DriverLogBook.Capacity);

    private static async Task HangUpAfterTheFirstPacketAsync(DriverUnderTest driver, string sessionId, CancellationToken soon)
    {
        using HttpClient reader = driver.Client();
        using HttpResponseMessage streaming = await reader.GetAsync(
            $"{DriverEndpoints.Session(SessionId.Parse(sessionId))}/stream",
            HttpCompletionOption.ResponseHeadersRead,
            soon
        );

        Assert.Equal(System.Net.HttpStatusCode.OK, streaming.StatusCode);

        await using Stream body = await streaming.Content.ReadAsStreamAsync(soon);
        byte[] packet = new byte[188];
        await body.ReadExactlyAsync(packet, soon);
    }
}
