using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Ipc;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class EndpointBoundaryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private sealed class RecordedLifetime : IHttpRequestLifetimeFeature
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

    private sealed class ResponseUnderWay : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class DetectorThatBreaksOnceTheDriverIsUp : ITunerDetector
    {
        private int asked;

        public IReadOnlyList<TunerDetection> Detect() =>
            Interlocked.Increment(ref asked) is 1
                ? []
                : throw new InvalidOperationException("the bus could not be listed");
    }

    private static (HttpContext Context, RecordedLifetime Lifetime, MemoryStream Body) Asked(
        string method,
        string path,
        IHttpResponseFeature? response = null
    )
    {
        var lifetime = new RecordedLifetime();
        var body = new MemoryStream();
        var features = new FeatureCollection();

        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = method, Path = path, QueryString = "?reason=unseen" });
        features.Set(response ?? new HttpResponseFeature());
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
        features.Set<IHttpRequestLifetimeFeature>(lifetime);

        return (new DefaultHttpContext(features), lifetime, body);
    }

    [Fact]
    public async Task AnExceptionNoEndpointCaughtIsWrittenOnceWithTheRequestAndAnsweredAsAProblem()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        var thrown = new InvalidOperationException("the table was read while it was being changed");
        (HttpContext context, RecordedLifetime lifetime, MemoryStream body) = Asked("DELETE", "/sessions/s-1");

        await EndpointBoundary.InvokeAsync(context, _ => throw thrown, log);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(thrown, line.Exception);
        Assert.Equal("{Method} {Path} failed unexpectedly.", line.Template);
        Assert.Equal("DELETE", line.Values["Method"]);
        Assert.Equal("/sessions/s-1", line.Values["Path"]);
        Assert.DoesNotContain("unseen", line.Message, StringComparison.Ordinal);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.False(lifetime.Aborted);

        DriverProblem? problem = JsonSerializer.Deserialize(body.ToArray(), DriverJson.Context.DriverProblem);

        Assert.NotNull(problem);
        Assert.Equal(EndpointBoundary.Title, problem.Title);
        Assert.DoesNotContain(thrown.Message, string.Join(" ", problem.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestThatIsAnsweredLeavesNoLine()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        (HttpContext context, RecordedLifetime _, MemoryStream _) = Asked("GET", "/health");

        await EndpointBoundary.InvokeAsync(
            context,
            answered =>
            {
                answered.Response.StatusCode = StatusCodes.Status204NoContent;

                return Task.CompletedTask;
            },
            log
        );

        Assert.Empty(log.Entries);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task ACallerThatWentAwayLeavesNoLineAndNoAnswer()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        (HttpContext context, RecordedLifetime lifetime, MemoryStream body) = Asked("POST", "/sessions");

        lifetime.Abort();

        await EndpointBoundary.InvokeAsync(
            context,
            gone => Task.FromCanceled(gone.RequestAborted),
            log
        );

        Assert.Empty(log.Entries);
        Assert.Equal(0, body.Length);
    }

    [Fact]
    public async Task ACancellationTheCallerDidNotCauseIsAFailureLikeAnyOther()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        (HttpContext context, RecordedLifetime _, MemoryStream _) = Asked("POST", "/sessions");

        await EndpointBoundary.InvokeAsync(context, _ => throw new OperationCanceledException("something inside gave up"), log);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<OperationCanceledException>(line.Exception);
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
    }

    [Fact]
    public async Task AnAnswerAlreadyUnderWayIsCutOffRatherThanAnsweredTwice()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        var thrown = new IOException("the stream broke");
        (HttpContext context, RecordedLifetime lifetime, MemoryStream body) = Asked("GET", "/sessions/s-1/stream", new ResponseUnderWay());

        await EndpointBoundary.InvokeAsync(context, _ => throw thrown, log);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(thrown, line.Exception);
        Assert.True(lifetime.Aborted);
        Assert.Equal(0, body.Length);
    }

    [Fact]
    public async Task ARequestTheServerCouldNotReadIsLeftToTheServer()
    {
        var log = new CapturingLogger<EndpointBoundaryTests>();
        (HttpContext context, RecordedLifetime _, MemoryStream _) = Asked("POST", "/sessions");

        await Assert.ThrowsAsync<BadHttpRequestException>(
            () => EndpointBoundary.InvokeAsync(context, _ => throw new BadHttpRequestException("the body was too long"), log)
        );

        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task TheRunningDriverAnswersAnEndpointThatBrokeWithAProblemAndWritesTheOneLine()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(
            reshapeServices: services => services.AddSingleton<ITunerDetector>(new DetectorThatBreaksOnceTheDriverIsUp())
        );
        using HttpClient client = driver.Client();
        using var soon = new CancellationTokenSource(Patience);

        using HttpResponseMessage response = await client.GetAsync(DriverEndpoints.DevicesDetected, soon.Token);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        DriverProblem? problem = await DriverUnderTest.Read(response, DriverJson.Context.DriverProblem);

        Assert.NotNull(problem);
        Assert.Equal(EndpointBoundary.Title, problem.Title);

        using HttpResponseMessage asked = await client.GetAsync(DriverEndpoints.Logs, soon.Token);
        DriverLogsDto? logs = await DriverUnderTest.Read(asked, DriverJson.Context.DriverLogsDto);

        Assert.NotNull(logs);

        DriverLogLineDto line = Assert.Single(logs.Lines, line => line.Level is DriverLogLevel.Error or DriverLogLevel.Critical);

        Assert.Equal(typeof(EndpointBoundary).FullName, line.Category);
        Assert.Equal($"GET {DriverEndpoints.DevicesDetected} failed unexpectedly.", line.Message);
        Assert.Contains("the bus could not be listed", line.Exception, StringComparison.Ordinal);
    }
}
