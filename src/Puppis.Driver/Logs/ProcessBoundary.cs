using Microsoft.Extensions.Logging;

using Puppis.Driver.Configuration;

namespace Puppis.Driver.Logs;

public sealed class ProcessBoundary : IDisposable
{
    private readonly ILogger logger;

    private ProcessBoundary(ILogger logger)
    {
        this.logger = logger;

        AppDomain.CurrentDomain.UnhandledException += Unhandled;
        TaskScheduler.UnobservedTaskException += Unobserved;
    }

    public static ProcessBoundary Watch(ILoggerFactory loggers) =>
        new(loggers.CreateLogger(typeof(ProcessBoundary)));

    public void Unhandled(object sender, UnhandledExceptionEventArgs thrown) =>
        logger.LogCritical(
            thrown.ExceptionObject as Exception,
            "An exception nobody caught reached the outside of the process; the driver stops here."
        );

    public void Unobserved(object? sender, UnobservedTaskExceptionEventArgs forgotten) =>
        logger.LogError(
            forgotten.Exception,
            "A task failed and nobody looked at how it ended; the driver carries on."
        );

    public void HostFailed(Exception failure) =>
        logger.LogCritical(
            failure,
            "The driver stopped on a failure it could not carry on from; it exits with {ExitCode}.",
            DriverStartup.StoppedEarlyExitCode
        );

    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= Unhandled;
        TaskScheduler.UnobservedTaskException -= Unobserved;
    }
}
