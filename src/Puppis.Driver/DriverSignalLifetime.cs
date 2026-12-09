using System.Runtime.InteropServices;

using Microsoft.Extensions.Hosting;

namespace Puppis.Driver;

public sealed class DriverSignalLifetime(IHostApplicationLifetime lifetime, DriverStopRequest stopRequest)
    : IHostLifetime, IDisposable
{
    private static readonly PosixSignal[] Stopping = [PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT];

    private readonly List<PosixSignalRegistration> registrations = [];

    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        foreach (PosixSignal signal in Stopping)
        {
            registrations.Add(PosixSignalRegistration.Create(signal, Handle));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Stop(PosixSignal signal)
    {
        stopRequest.Record(Name(signal));
        lifetime.StopApplication();
    }

    public void Dispose()
    {
        foreach (PosixSignalRegistration registration in registrations)
        {
            registration.Dispose();
        }

        registrations.Clear();
    }

    private void Handle(PosixSignalContext context)
    {
        context.Cancel = true;
        Stop(context.Signal);
    }

    private static string Name(PosixSignal signal) =>
        signal switch
        {
            PosixSignal.SIGTERM => nameof(PosixSignal.SIGTERM),
            PosixSignal.SIGINT => nameof(PosixSignal.SIGINT),
            PosixSignal.SIGQUIT => nameof(PosixSignal.SIGQUIT),
            _ => $"signal {(int)signal}",
        };
}
