using System.Net;
using System.Net.Sockets;
using System.Text;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.CardLending;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class CardLendingServerLogTests
{
    private const string Host = "lender.example";

    private static readonly TimeSpan Ample = TimeSpan.FromSeconds(60);

    private static readonly LendingKey Key = LendingKey.FromText("a household key long enough to be a key 0123");

    private readonly ManualTimeProvider clock = new(new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero));

    private readonly DriverLogBook book = new(TimeProvider.System);

    private CardLendingServer Server(Func<IConditionalAccess> openCard, ILogger? logger = null) =>
        new(
            new LendingPlan(
                new IPEndPoint(IPAddress.Loopback, 0),
                [Host],
                HopLimit: 2,
                RoundTrip: CardLendingLimits.DefaultRoundTrip,
                Leases: 2,
                Key
            ),
            openCard,
            clock,
            logger,
            book
        );

    private IReadOnlyList<DriverLogLineDto> Kept => book.After(0, DriverLogBook.Capacity);

    [Fact]
    public async Task AFailureNothingForesawOnTheLendingPortIsWrittenOnceWithItsExceptionAndAnsweredWithAnEmpty500()
    {
        var broken = new InvalidOperationException("the reader's library is in a state nothing foresaw");
        using CardLendingServer server = Server(() => throw broken);
        await server.StartAsync(CancellationToken.None);

        try
        {
            using HttpClient client = new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 }) { Timeout = Ample };
            BorrowerHandshake handshake = BorrowerHandshake.Begin(Key, Host, await Body(client, server, LendingProtocol.ChallengePath, []));

            for (int probe = 1; probe < LendingProtocol.RoundTripProbes; probe++)
            {
                handshake.Heard(await Body(client, server, LendingProtocol.ChallengePath, handshake.Answer()));
            }

            using HttpResponseMessage leased = await Post(client, server, LendingProtocol.LeasePath, handshake.Request);

            Assert.Equal(HttpStatusCode.InternalServerError, leased.StatusCode);
            Assert.Empty(await leased.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }

        DriverLogLineDto line = Assert.Single(Kept, kept => kept.Level is DriverLogLevel.Error);
        Assert.Equal(typeof(EndpointBoundary).FullName, line.Category);
        Assert.Equal($"POST {LendingProtocol.LeasePath} failed unexpectedly.", line.Message);
        Assert.Contains(typeof(InvalidOperationException).FullName!, line.Exception, StringComparison.Ordinal);
        Assert.Contains(broken.Message, line.Exception, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALendingPortThatWorksKeepsNoLineOfTheFrameworkBelowAWarning()
    {
        using CardLendingServer server = Server(new CardsOnHand().Open);
        await server.StartAsync(CancellationToken.None);

        try
        {
            using HttpClient client = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Ample };
            using HttpResponseMessage answered = await Post(client, server, LendingProtocol.ChallengePath, []);

            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }

        Assert.DoesNotContain(
            Kept,
            kept => kept.Category.StartsWith("Microsoft", StringComparison.Ordinal) && kept.Level is DriverLogLevel.Information
        );
    }

    [Fact]
    public async Task ASweepThatFailsIsWrittenWithItsExceptionAndTheNextSweepStillRuns()
    {
        var refusing = new RefusingToWrite<CardLendingServer>("had not borrowed within");
        using CardLendingServer server = Server(new CardsOnHand().Open, refusing);
        await server.StartAsync(CancellationToken.None);

        try
        {
            using TcpClient first = new(new IPEndPoint(IPAddress.Loopback, 0));
            await first.ConnectAsync(server.Bound!);
            await AskForAChallenge(first.GetStream());
            clock.Advance(CardLendingServer.UnborrowedLife + TimeSpan.FromMilliseconds(1));

            Assert.True(await Eventually(() => refusing.Saying("Closing the connections to the lending port that had not borrowed failed").Count >= 1));

            using TcpClient second = new(new IPEndPoint(IPAddress.Loopback, 0));
            await second.ConnectAsync(server.Bound!);
            await AskForAChallenge(second.GetStream());
            clock.Advance(CardLendingServer.UnborrowedLife + TimeSpan.FromMilliseconds(1));

            Assert.True(await Eventually(() => refusing.Saying("Closing the connections to the lending port that had not borrowed failed").Count >= 2));
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }

        CapturedLine failed = refusing.Saying("Closing the connections to the lending port that had not borrowed failed")[0];
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.Same(refusing.Thrown, failed.Exception);
        Assert.Equal(CardLendingServer.BetweenSweeps.TotalMilliseconds, failed.Values["Milliseconds"]);
    }

    private static async Task<byte[]> Body(HttpClient client, CardLendingServer server, string path, byte[] body)
    {
        using HttpResponseMessage response = await Post(client, server, path, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, CardLendingServer server, string path, byte[] body)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://{server.Bound}{path}") { Content = new ByteArrayContent(body) };
        request.Headers.Host = Host;

        return await client.SendAsync(request);
    }

    private static async Task AskForAChallenge(NetworkStream stream)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST {LendingProtocol.ChallengePath} HTTP/1.1\r\nHost: {Host}\r\nContent-Length: 0\r\n\r\n"));
        using CancellationTokenSource patience = new(Ample);
        Assert.True(await stream.ReadAsync(new byte[4096], patience.Token) > 0);
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        using CancellationTokenSource patience = new(Ample);

        while (!condition())
        {
            if (patience.IsCancellationRequested)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        }

        return true;
    }
}
