using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Events;
using Puppis.Driver.Sessions;

namespace Puppis.Driver;

public sealed class DriverLifecycle(
    TunerSessionManager manager,
    DriverEventHub hub,
    DriverHello hello,
    DriverConfiguration configuration,
    DriverStopRequest stopRequest,
    ILogger<DriverLifecycle> logger
) : IHostedLifecycleService, IDisposable
{
    private readonly CancellationTokenSource detaching = new();

    public CancellationToken StreamsDetaching => detaching.Token;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        try
        {
            SayItIsStopping();
        }
        finally
        {
            await DrainAndDetachAsync(cancellationToken);
        }
    }

    private void SayItIsStopping()
    {
        IReadOnlyCollection<TunerSession> running = manager.Sessions;

        logger.LogInformation(
            "The driver is stopping because {Why}; {SessionCount} sessions are running, {RecordingCount} of them recordings.",
            stopRequest.AskedBy is { } by
                ? $"it was asked to by {by}"
                : "its host is stopping without the driver having been asked to",
            running.Count,
            running.Count(session => session.Purpose is SessionPurpose.Recording)
        );
    }

    private async Task DrainAndDetachAsync(CancellationToken cancellationToken)
    {
        try
        {
            await manager.DrainAsync(cancellationToken);
        }
        finally
        {
            hub.CloseAll();
            manager.DetachEverySubscriber();
            detaching.Cancel();
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DeviceSettings> tuners = configuration.Devices ?? [];

        logger.LogInformation(
            "The driver {Version} started as {InstanceId}; protocol {Protocol}; {TunerCount} tuners declared: {Tuners}; capabilities: {Capabilities}.",
            hello.Version ?? "of an unknown version",
            hello.InstanceId,
            hello.ProtocolVersion,
            tuners.Count,
            string.Join(", ", tuners.Select(tuner => $"{tuner.Id} ({tuner.Kind})")),
            string.Join(", ", hello.Capabilities)
        );

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("The driver has stopped.");

        return Task.CompletedTask;
    }

    public void Dispose() => detaching.Dispose();
}
