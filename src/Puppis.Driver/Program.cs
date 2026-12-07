using System.Runtime.InteropServices;

using Puppis.Driver;
using Puppis.Driver.Configuration;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;

string? configurationPath = DriverStartup.ConfigurationPath();

if (args is ["--shutdown-budget"])
{
    if (
        !DriverStartup.TryReadConfiguration(
            () => DriverConfigurationReader.ReadFile(configurationPath, checkTheFilesystem: false),
            Console.Error,
            configurationPath,
            out DriverConfiguration? planned,
            out int unplanned
        )
    )
    {
        return unplanned;
    }

    Console.Out.WriteLine(DriverShutdownBudget.From(planned).TotalSeconds);
    return 0;
}

if (
    !DriverStartup.TryReadConfiguration(
        () => DriverConfigurationReader.ReadFile(configurationPath),
        Console.Error,
        configurationPath,
        out DriverConfiguration? configuration,
        out int unusable
    )
)
{
    return unusable;
}

if (args is ["--probe"])
{
    return await DriverProbe.RunAsync(configuration, Console.Out);
}

DriverStartup.Announce(configuration, Console.Out);

var stopRequest = new DriverStopRequest();
using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(
    PosixSignal.SIGTERM,
    _ => stopRequest.Record(nameof(PosixSignal.SIGTERM))
);
using PosixSignalRegistration sigint = PosixSignalRegistration.Create(
    PosixSignal.SIGINT,
    _ => stopRequest.Record(nameof(PosixSignal.SIGINT))
);
using PosixSignalRegistration sigquit = PosixSignalRegistration.Create(
    PosixSignal.SIGQUIT,
    _ => stopRequest.Record(nameof(PosixSignal.SIGQUIT))
);

DriverHostResult built = DriverHost.Create(
    args,
    configuration,
    configurationPath: configurationPath,
    stopRequest: stopRequest,
    stateDirectory: DriverStartup.StateDirectory()
);
if (!built.TryGetHost(out IHost? host))
{
    return built.Refusal is DriverHostRefusal.Configuration
        ? DriverStartup.ReportUnusableConfiguration(built.Problems, Console.Error)
        : DriverStartup.ReportUnusableSocket(built.Problems, Console.Error);
}

using (host)
{
    ILoggerFactory loggers = host.Services.GetRequiredService<ILoggerFactory>();
    using ProcessBoundary boundary = ProcessBoundary.Watch(loggers);

    DriverStartup.Announce(configuration, loggers.CreateLogger(typeof(DriverStartup)));

    try
    {
        await host.RunAsync();
    }
    catch (Exception error)
    {
        boundary.HostFailed(error);

        return DriverStartup.ReportFailure(error, Console.Error);
    }
}

return DriverStartup.ExitCodeFor(stopRequest.WasAsked);
