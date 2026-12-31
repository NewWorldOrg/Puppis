using Microsoft.Extensions.Hosting;

namespace Puppis.Driver.Disks;

public sealed class RecordingDisksStartup(RecordingDisks disks) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        disks.Look();

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
