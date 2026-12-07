using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class DriverRunTests : IDisposable
{
    private static readonly TimeSpan Ample = TimeSpan.FromSeconds(60);

    private readonly string root = DriverUnderTest.NewRoot();

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task ADriverThatRunsKeepsWhatItStartedWithInItsLogAndEndsCleanlyWhenItWasAskedToStop()
    {
        DriverUnderTest.ClearTheInheritedUrls();
        DriverConfiguration configuration = DriverUnderTest.ConfigurationIn(root);
        DriverHostResult built = DriverHost.Create([], configuration);
        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));
        DriverLogBook book = host.Services.GetRequiredService<DriverLogBook>();
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration whenStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        var stop = new DriverStopRequest();
        using StringWriter error = new();

        Task<int> running = DriverHost.RunAsync(host, configuration, stop, error);
        await Task.WhenAny(started.Task, running).WaitAsync(Ample);
        stop.Record("the test");
        lifetime.StopApplication();
        int exitCode = await running.WaitAsync(Ample);

        Assert.True(started.Task.IsCompletedSuccessfully, error.ToString());
        Assert.Equal(0, exitCode);
        IReadOnlyList<DriverLogLineDto> announced =
        [
            .. book.After(0, DriverLogBook.Capacity).Where(line => line.Category == typeof(DriverStartup).FullName),
        ];
        Assert.Contains(
            announced,
            line => line.Level is DriverLogLevel.Information
                && line.Message.StartsWith("The tuners are driven by the Fake backend, and a stop the driver is asked for may take ", StringComparison.Ordinal)
        );
        Assert.Contains(
            announced,
            line => line.Level is DriverLogLevel.Warning && line.Message.StartsWith("tuner.backend is fake:", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task ADriverThatStopsWithoutBeingAskedEndsWithTheExitCodeOfAnEarlyStop()
    {
        DriverUnderTest.ClearTheInheritedUrls();
        DriverConfiguration configuration = DriverUnderTest.ConfigurationIn(root);
        DriverHostResult built = DriverHost.Create([], configuration);
        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using CancellationTokenRegistration whenStarted = lifetime.ApplicationStarted.Register(lifetime.StopApplication);
        using StringWriter error = new();

        int exitCode = await DriverHost.RunAsync(host, configuration, new DriverStopRequest(), error).WaitAsync(Ample);

        Assert.Equal(DriverStartup.StoppedEarlyExitCode, exitCode);
    }
}
