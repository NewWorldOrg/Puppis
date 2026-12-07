using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

using Puppis.Driver.Configuration;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class ProcessBoundaryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private sealed class OneLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public List<string> Categories { get; } = [];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            Categories.Add(categoryName);

            return logger;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void AnExceptionNobodyCaughtIsWrittenAsCriticalWithTheExceptionBeforeTheProcessEnds()
    {
        var log = new CapturingLogger<ProcessBoundaryTests>();
        var loggers = new OneLoggerFactory(log);
        var thrown = new InvalidOperationException("a timer threw");

        using ProcessBoundary boundary = ProcessBoundary.Watch(loggers);

        boundary.Unhandled(this, new UnhandledExceptionEventArgs(thrown, isTerminating: true));

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Critical, line.Level);
        Assert.Same(thrown, line.Exception);
        Assert.Equal([typeof(ProcessBoundary).FullName!], loggers.Categories);
    }

    [Fact]
    public void AHostThatEndedOnAFailureIsWrittenAsCriticalWithTheExceptionAndTheExitCode()
    {
        var log = new CapturingLogger<ProcessBoundaryTests>();
        var thrown = new IOException("the socket could not be given its permissions");

        using ProcessBoundary boundary = ProcessBoundary.Watch(new OneLoggerFactory(log));

        boundary.HostFailed(thrown);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Critical, line.Level);
        Assert.Same(thrown, line.Exception);
        Assert.Equal(DriverStartup.StoppedEarlyExitCode, line.Values["ExitCode"]);
    }

    [Fact]
    public void ATaskThatFailedWithNobodyLookingIsWrittenAsAnErrorWithItsException()
    {
        var log = new CapturingLogger<ProcessBoundaryTests>();

        using ProcessBoundary boundary = ProcessBoundary.Watch(new OneLoggerFactory(log));

        LeaveATaskThatFailed("the forgotten task broke");

        DateTimeOffset deadline = DateTimeOffset.UtcNow + Patience;

        while (!Written(log, "the forgotten task broke") && DateTimeOffset.UtcNow < deadline)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        CapturedLine line = Assert.Single(log.Entries, entry => entry.Exception?.ToString().Contains("the forgotten task broke", StringComparison.Ordinal) is true);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<AggregateException>(line.Exception);
    }

    [Fact]
    public void ABoundaryThatWasLetGoWritesNothingMore()
    {
        var log = new CapturingLogger<ProcessBoundaryTests>();

        ProcessBoundary.Watch(new OneLoggerFactory(log)).Dispose();

        LeaveATaskThatFailed("after the boundary was let go");

        for (int round = 0; round < 5; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.DoesNotContain(log.Entries, entry => entry.Exception?.ToString().Contains("after the boundary was let go", StringComparison.Ordinal) is true);
    }

    private static bool Written(CapturingLogger<ProcessBoundaryTests> log, string what) =>
        log.Entries.Any(entry => entry.Exception?.ToString().Contains(what, StringComparison.Ordinal) is true);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveATaskThatFailed(string why)
    {
        Task failed = Task.Run(() => throw new InvalidOperationException(why));

        ((IAsyncResult)failed).AsyncWaitHandle.WaitOne();
    }
}
