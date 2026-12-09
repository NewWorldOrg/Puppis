using System.Runtime.InteropServices;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class DriverSignalLifetimeTests : IDisposable
{
    private static readonly TimeSpan Ample = TimeSpan.FromSeconds(60);

    private readonly string root = DriverUnderTest.NewRoot();

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void TheHostListensForTheStoppingSignalsThroughTheDriverAloneSoNoOtherHandlerCanStopItFirst()
    {
        IHost host = Host(new DriverStopRequest());
        using (host)
        {
            Assert.IsType<DriverSignalLifetime>(host.Services.GetRequiredService<IHostLifetime>());
            Assert.Single(host.Services.GetServices<IHostLifetime>());
        }
    }

    [Theory]
    [InlineData(PosixSignal.SIGTERM, "SIGTERM")]
    [InlineData(PosixSignal.SIGINT, "SIGINT")]
    [InlineData(PosixSignal.SIGQUIT, "SIGQUIT")]
    public async Task ASignalIsRecordedBeforeTheStopBeginsAndTheStopLineAndTheExitCodeSaySo(PosixSignal signal, string named)
    {
        DriverStopRequest stopRequest = new();
        IHost host = Host(stopRequest);
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        DriverLogBook book = host.Services.GetRequiredService<DriverLogBook>();
        DriverSignalLifetime signals = Assert.IsType<DriverSignalLifetime>(host.Services.GetRequiredService<IHostLifetime>());
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string? askedWhenTheStopBegan = null;
        using CancellationTokenRegistration whenStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using CancellationTokenRegistration whenStopping = lifetime.ApplicationStopping.Register(
            () => askedWhenTheStopBegan = stopRequest.AskedBy
        );
        using StringWriter error = new();

        Task<int> running = DriverHost.RunAsync(host, DriverUnderTest.ConfigurationIn(root), stopRequest, error);
        await Task.WhenAny(started.Task, running).WaitAsync(Ample);
        signals.Stop(signal);
        int exitCode = await running.WaitAsync(Ample);

        Assert.True(started.Task.IsCompletedSuccessfully, error.ToString());
        Assert.Equal(named, askedWhenTheStopBegan);
        Assert.Equal(DriverStartup.ExitCodeFor(stopWasAsked: true), exitCode);
        DriverLogLineDto stopping = Assert.Single(
            book.After(0, DriverLogBook.Capacity),
            line => line.Message.StartsWith("The driver is stopping because", StringComparison.Ordinal)
        );
        Assert.StartsWith($"The driver is stopping because it was asked to by {named};", stopping.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondSignalLeavesTheFirstAsTheReason()
    {
        DriverStopRequest stopRequest = new();
        IHost host = Host(stopRequest);
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        DriverSignalLifetime signals = Assert.IsType<DriverSignalLifetime>(host.Services.GetRequiredService<IHostLifetime>());
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration whenStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using StringWriter error = new();

        Task<int> running = DriverHost.RunAsync(host, DriverUnderTest.ConfigurationIn(root), stopRequest, error);
        await Task.WhenAny(started.Task, running).WaitAsync(Ample);
        signals.Stop(PosixSignal.SIGTERM);
        signals.Stop(PosixSignal.SIGINT);
        await running.WaitAsync(Ample);

        Assert.Equal("SIGTERM", stopRequest.AskedBy);
    }

    private IHost Host(DriverStopRequest stopRequest)
    {
        DriverUnderTest.ClearTheInheritedUrls();
        DriverHostResult built = DriverHost.Create([], DriverUnderTest.ConfigurationIn(root), stopRequest: stopRequest);
        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));

        return host;
    }
}
