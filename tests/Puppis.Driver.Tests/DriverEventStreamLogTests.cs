using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Events;
using Puppis.Driver.Ipc;

namespace Puppis.Driver.Tests;

public sealed class DriverEventStreamLogTests
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(20);

    private readonly DriverEventHub hub = new();

    private readonly CapturingLogger<DriverEventStreamLogTests> log = new();

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource aborting = new();

        public CancellationToken RequestAborted
        {
            get => aborting.Token;
            set { }
        }

        public void Abort() => aborting.Cancel();
    }

    private sealed class TakesNothing : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private static (HttpContext Context, Lifetime Lifetime) Asked(Stream body)
    {
        var lifetime = new Lifetime();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = "GET", Path = DriverEndpoints.Events });
        features.Set<IHttpResponseFeature>(new HttpResponseFeature());
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
        features.Set<IHttpRequestLifetimeFeature>(lifetime);

        return (new DefaultHttpContext(features), lifetime);
    }

    private void AwaitTheListener() =>
        Assert.True(SpinWait.SpinUntil(() => hub.ListenerCount is 1, Deadlock), "Nobody came to listen.");

    [Fact]
    public async Task AListenerThatDoesNotTakeEventsInTimeIsDisconnectedWithAWarningThatSaysHowLongItWasGiven()
    {
        (HttpContext context, Lifetime _) = Asked(new TakesNothing());
        TimeSpan patience = TimeSpan.FromMilliseconds(50);

        Task listening = DriverEventStream.Invoke(context, hub, patience, log);
        AwaitTheListener();
        hub.Signal(DriverEvents.Sessions);
        await listening.WaitAsync(Deadlock);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Null(line.Exception);
        Assert.Equal(patience, line.Values["Patience"]);
        Assert.EndsWith("and was disconnected.", line.Message, StringComparison.Ordinal);
        Assert.Equal(0, hub.ListenerCount);
    }

    [Fact]
    public async Task AListenerThatClosedTheConnectionLeavesNoLine()
    {
        (HttpContext context, Lifetime lifetime) = Asked(new TakesNothing());

        Task listening = DriverEventStream.Invoke(context, hub, Deadlock, log);
        AwaitTheListener();
        hub.Signal(DriverEvents.Sessions);
        lifetime.Abort();
        await listening.WaitAsync(Deadlock);

        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task AListenerLetGoBecauseTheDriverIsStoppingLeavesNoLine()
    {
        (HttpContext context, Lifetime _) = Asked(new MemoryStream());

        Task listening = DriverEventStream.Invoke(context, hub, Deadlock, log);
        AwaitTheListener();
        hub.CloseAll();
        await listening.WaitAsync(Deadlock);

        Assert.Empty(log.Entries);
    }
}
