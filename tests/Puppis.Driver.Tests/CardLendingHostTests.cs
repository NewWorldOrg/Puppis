using System.Net;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Puppis.Contracts;
using Puppis.Driver.CardLending;
using Puppis.Driver.Configuration;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class CardLendingHostTests : IDisposable
{
    private readonly string root = DriverUnderTest.NewRoot();

    public CardLendingHostTests() => DriverUnderTest.ClearTheInheritedUrls();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string KeyFile(UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        string path = Path.Combine(root, "lending.key");
        File.WriteAllText(path, "a household key long enough to be a key 0123\n");
        File.SetUnixFileMode(path, mode);

        return path;
    }

    private DriverConfiguration Lending(string keyFile) =>
        DriverUnderTest.ConfigurationIn(root) with
        {
            CardLending = new CardLendingSettings(
                Lend: new LendSettings("127.0.0.1", Port: 0, HostNames: ["lender.example"], KeyFile: keyFile)
            ),
        };

    [Fact]
    public void ADriverThatDoesNotLendOpensNoLendingPort()
    {
        DriverHostResult built = DriverHost.Create([], DriverUnderTest.ConfigurationIn(root));
        Assert.True(built.TryGetHost(out IHost? host));

        using (host)
        {
            Assert.Null(host.Services.GetService(typeof(CardLendingServer)));
        }
    }

    [Fact]
    public async Task ADriverThatLendsServesLendingAndNothingElseOnItsOwnPort()
    {
        DriverHostResult built = DriverHost.Create([], Lending(KeyFile()));
        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));

        using (host)
        {
            await host.StartAsync();

            try
            {
                CardLendingServer server = (CardLendingServer)host.Services.GetService(typeof(CardLendingServer))!;
                using HttpClient client = new(new SocketsHttpHandler { UseProxy = false });

                Assert.Equal(HttpStatusCode.OK, (await Post(client, server.Bound!, LendingProtocol.ChallengePath)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await Post(client, server.Bound!, "/sessions")).StatusCode);
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Fact]
    public void ADriverWhoseLendingKeyCannotBeReadDoesNotStart()
    {
        DriverHostResult built = DriverHost.Create([], Lending(Path.Combine(root, "missing.key")));

        Assert.False(built.TryGetHost(out _));
        Assert.Equal(DriverHostRefusal.Configuration, built.Refusal);
        Assert.Contains(built.Problems, problem => problem.StartsWith("cardLending.lend.keyFile:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureNothingForesawOnTheLendingPortOfADriverIsKeptInThatDriversLog()
    {
        var clock = new BreakingClock();
        DriverHostResult built = DriverHost.Create(
            [],
            Lending(KeyFile()),
            services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(new DriverLogBook(TimeProvider.System));
            }
        );
        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));

        using (host)
        {
            await host.StartAsync();

            try
            {
                CardLendingServer server = host.Services.GetRequiredService<CardLendingServer>();
                using HttpClient client = new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 });
                using HttpResponseMessage first = await Challenge(client, server.Bound!);
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);

                clock.Broken = new InvalidOperationException("synthetic: the clock was in a state nothing foresaw");
                using HttpResponseMessage second = await Challenge(client, server.Bound!);
                clock.Broken = null;

                Assert.Equal(HttpStatusCode.InternalServerError, second.StatusCode);
            }
            finally
            {
                clock.Broken = null;
                await host.StopAsync(TimeSpan.FromSeconds(10));
            }

            DriverLogLineDto line = Assert.Single(
                host.Services.GetRequiredService<DriverLogBook>().After(0, DriverLogBook.Capacity),
                kept => kept.Category == typeof(EndpointBoundary).FullName
            );
            Assert.Equal(DriverLogLevel.Error, line.Level);
            Assert.Equal($"POST {LendingProtocol.ChallengePath} failed unexpectedly.", line.Message);
            Assert.Contains("synthetic: the clock was in a state nothing foresaw", line.Exception, StringComparison.Ordinal);
        }
    }

    private static async Task<HttpResponseMessage> Challenge(HttpClient client, IPEndPoint lender)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://{lender}{LendingProtocol.ChallengePath}");
        request.Headers.Host = "lender.example";

        return await client.SendAsync(request);
    }

    private sealed class BreakingClock : TimeProvider
    {
        private Exception? broken;

        public Exception? Broken
        {
            get => Volatile.Read(ref broken);
            set => Volatile.Write(ref broken, value);
        }

        public override DateTimeOffset GetUtcNow() => Broken is { } failure ? throw failure : base.GetUtcNow();
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, IPEndPoint lender, string path)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://{lender}{path}");
        request.Headers.Host = "lender.example";
        request.Headers.ConnectionClose = true;

        return await client.SendAsync(request);
    }
}
