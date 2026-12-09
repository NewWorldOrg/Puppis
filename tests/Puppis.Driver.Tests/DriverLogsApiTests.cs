using System.Collections.Concurrent;
using System.Net;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class DriverLogsApiTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Soon() => new CancellationTokenSource(Patience).Token;

    private static async Task<DriverLogsDto> LogsOf(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path, Soon());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        DriverLogsDto? logs = await DriverUnderTest.Read(response, DriverJson.Context.DriverLogsDto);

        Assert.NotNull(logs);

        return logs;
    }

    private static ILogger Example(DriverUnderTest driver) =>
        driver.Service<ILoggerFactory>().CreateLogger("Puppis.Driver.Example");

    [Fact]
    public void TheDriverSaysItHandsOutItsLines()
    {
        Assert.Contains(DriverCapabilities.Logs, DriverGreeting.Capabilities);
    }

    [Fact]
    public async Task TheAnswerNamesThisStartOfTheDriverAsTheGreetingDoes()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();

        using HttpResponseMessage greeted = await client.GetAsync(DriverEndpoints.Health, Soon());
        DriverHello? hello = await DriverUnderTest.Read(greeted, DriverJson.Context.DriverHello);

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);

        Assert.False(string.IsNullOrEmpty(logs.BootId));
        Assert.Equal(hello!.InstanceId, logs.BootId);
    }

    [Fact]
    public async Task ALineTheDriverWroteIsHandedOutWithItsNumberTimeLevelNameAndMessage()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();

        DateTimeOffset before = DateTimeOffset.UtcNow;
        Example(driver).LogWarning("The example tuner {Device} did not lock.", "fake-terrestrial");

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);
        DriverLogLineDto line = Assert.Single(logs.Lines, candidate => candidate.Category == "Puppis.Driver.Example");

        Assert.Equal(DriverLogLevel.Warning, line.Level);
        Assert.Equal("The example tuner fake-terrestrial did not lock.", line.Message);
        Assert.Null(line.Exception);
        Assert.True(line.Seq >= 1);
        Assert.InRange(line.At, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(Enumerable.Range(1, logs.Lines.Count).Select(seq => (long)seq), logs.Lines.Select(held => held.Seq));
    }

    [Fact]
    public async Task AskingAfterALineAnswersWithTheLinesThatFollowItUpToTheLimit()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        ILogger logger = Example(driver);

        logger.LogInformation("marker");
        long marker = (await LogsOf(client, DriverEndpoints.Logs)).Lines.Single(line => line.Message == "marker").Seq;

        for (int line = 1; line <= 5; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.LogsAfter(marker, 3));

        Assert.Equal([marker + 1, marker + 2, marker + 3], logs.Lines.Select(line => line.Seq));
        Assert.Equal(["line 1", "line 2", "line 3"], logs.Lines.Select(line => line.Message));
    }

    [Fact]
    public async Task WithoutALimitTheDriverSendsFiveHundredLines()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        ILogger logger = Example(driver);

        for (int line = 1; line <= 600; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);

        Assert.Equal(500, DriverLogsApi.DefaultLimit);
        Assert.Equal(DriverLogsApi.DefaultLimit, logs.Lines.Count);
        Assert.Equal(1, logs.Lines[0].Seq);
    }

    [Fact]
    public async Task ALimitAboveWhatTheBookHoldsIsHeldToTheBook()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();
        ILogger logger = Example(driver);

        for (int line = 1; line <= DriverLogBook.Capacity + 100; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        DriverLogsDto logs = await LogsOf(client, $"{DriverEndpoints.Logs}?limit=99999999999");

        Assert.Equal(DriverLogBook.Capacity, DriverLogsApi.MostLines);
        Assert.Equal(DriverLogsApi.MostLines, logs.Lines.Count);
        Assert.Equal($"line {DriverLogBook.Capacity + 100}", logs.Lines[^1].Message);
    }

    [Theory]
    [InlineData("after=-1", "badAfter")]
    [InlineData("after=one", "badAfter")]
    [InlineData("after=", "badAfter")]
    [InlineData("after=1&after=2", "badAfter")]
    [InlineData("limit=0", "badLimit")]
    [InlineData("limit=-3", "badLimit")]
    [InlineData("limit=many", "badLimit")]
    [InlineData("limit=1.5", "badLimit")]
    public async Task AnAfterOrALimitThatIsNotACountIsRefused(string query, string title)
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();

        using HttpResponseMessage response = await client.GetAsync($"{DriverEndpoints.Logs}?{query}", Soon());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        DriverProblem? problem = await DriverUnderTest.Read(response, DriverJson.Context.DriverProblem);

        Assert.NotNull(problem);
        Assert.Equal(title, problem.Title);
    }

    [Fact]
    public async Task ADriverStartedAgainNamesANewStartAndNumbersItsLinesFromOne()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();

        DriverLogsDto first;
        using (HttpClient client = driver.Client())
        {
            Example(driver).LogInformation("before the restart");
            first = await LogsOf(client, DriverEndpoints.Logs);
        }

        await driver.RestartOnTheSameLedger();

        Example(driver).LogInformation("after the restart");

        using HttpClient again = driver.Client();
        DriverLogsDto second = await LogsOf(again, DriverEndpoints.Logs);

        Assert.NotEqual(first.BootId, second.BootId);
        Assert.Equal(1, second.Lines[0].Seq);
        Assert.DoesNotContain(second.Lines, line => line.Message == "before the restart");
    }

    [Fact]
    public void TheDriverSaysItHandsOutTheLinesOfEarlierStarts()
    {
        Assert.Contains(DriverCapabilities.PreviousBootLogs, DriverGreeting.Capabilities);
    }

    [Fact]
    public async Task ADriverWithoutAStateFolderNamesNoEarlierStart()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();

        Example(driver).LogInformation("before the restart");
        await driver.RestartOnTheSameLedger();

        using HttpClient client = driver.Client();
        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);

        Assert.Empty(logs.PreviousBoots);
    }

    [Fact]
    public async Task TheLinesWrittenUntilTheDriverStoppedAreReadFromTheNextStart()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);

        string firstBoot;
        using (HttpClient client = driver.Client())
        {
            firstBoot = (await LogsOf(client, DriverEndpoints.Logs)).BootId;
        }

        Example(driver).LogInformation("before the stop");

        await driver.RestartOnTheSameLedger();

        using HttpClient again = driver.Client();
        DriverLogsDto now = await LogsOf(again, DriverEndpoints.Logs);

        Assert.NotEqual(firstBoot, now.BootId);
        Assert.Equal([firstBoot], now.PreviousBoots);

        DriverLogsDto earlier = await LogsOf(again, DriverEndpoints.LogsOfBoot(firstBoot, 0, DriverLogsApi.MostLines));
        IReadOnlyList<string> messages = [.. earlier.Lines.Select(line => line.Message)];

        Assert.Equal(firstBoot, earlier.BootId);
        Assert.Contains("before the stop", messages);
        Assert.Contains(messages, message => message.StartsWith("The driver is stopping because", StringComparison.Ordinal));
        Assert.Equal("The driver has stopped.", messages[^1]);
        Assert.Equal(Enumerable.Range(1, earlier.Lines.Count).Select(seq => (long)seq), earlier.Lines.Select(line => line.Seq));
    }

    [Fact]
    public async Task AnAfterFromTheEarlierStartAskedWithoutNamingAStartLeavesTheNewStartsLines()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);
        ILogger logger = Example(driver);

        for (int line = 1; line <= 40; line++)
        {
            logger.LogInformation("before the restart {Line}", line);
        }

        long readBefore;
        using (HttpClient client = driver.Client())
        {
            readBefore = (await LogsOf(client, DriverEndpoints.LogsAfter(0, DriverLogsApi.MostLines))).Lines[^1].Seq;
        }

        await driver.RestartOnTheSameLedger();

        Example(driver).LogInformation("after the restart");

        using HttpClient again = driver.Client();
        DriverLogsDto asked = await LogsOf(again, DriverEndpoints.LogsAfter(readBefore, DriverLogsApi.DefaultLimit));
        DriverLogsDto fromTheStart = await LogsOf(again, DriverEndpoints.LogsAfter(0, DriverLogsApi.MostLines));

        Assert.True(readBefore > 1);
        Assert.Equal(1, fromTheStart.Lines[0].Seq);
        Assert.Contains(fromTheStart.Lines, line => line.Message == "after the restart");
        Assert.Equal(
            fromTheStart.Lines.Select(line => line.Seq),
            LinesInTheFileOf(driver, asked.BootId).Select(line => line.Seq)
        );
    }

    private static IReadOnlyList<DriverLogLineDto> LinesInTheFileOf(DriverUnderTest driver, string bootId)
    {
        using FileStream reading = new(
            Path.Combine(driver.StateDirectory!, DriverLogBook.FolderName, $"{bootId}.jsonl"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete
        );
        using StreamReader reader = new(reading);
        List<DriverLogLineDto> lines = [];

        while (reader.ReadLine() is { } text)
        {
            lines.Add(DriverJson.Deserialize(text, DriverJson.Context.DriverLogLineDto)!);
        }

        return lines;
    }

    [Fact]
    public async Task AskingAnEarlierStartAfterItsLastLineEndsItAndItIsNoLongerNamed()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);

        string firstBoot;
        using (HttpClient client = driver.Client())
        {
            firstBoot = (await LogsOf(client, DriverEndpoints.Logs)).BootId;
        }

        await driver.RestartOnTheSameLedger();

        using HttpClient again = driver.Client();
        long last = (await LogsOf(again, DriverEndpoints.LogsOfBoot(firstBoot, 0, DriverLogsApi.MostLines))).Lines[^1].Seq;

        DriverLogsDto ended = await LogsOf(again, DriverEndpoints.LogsOfBoot(firstBoot, last, DriverLogsApi.DefaultLimit));

        Assert.Empty(ended.Lines);
        Assert.Empty(ended.PreviousBoots);
        Assert.Empty((await LogsOf(again, DriverEndpoints.Logs)).PreviousBoots);
        Assert.False(File.Exists(Path.Combine(driver.StateDirectory!, DriverLogBook.FolderName, $"{firstBoot}.jsonl")));
    }

    [Fact]
    public async Task AStartNobodyKnowsAnswersNoLines()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);
        using HttpClient client = driver.Client();

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.LogsOfBoot("boot-nobody-knows", 0, 10));

        Assert.Equal("boot-nobody-knows", logs.BootId);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task AskingThisStartByItsNameAnswersAsAskingWithoutAName()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);
        using HttpClient client = driver.Client();
        ILogger logger = Example(driver);

        logger.LogInformation("marker");
        DriverLogsDto plain = await LogsOf(client, DriverEndpoints.Logs);
        long marker = plain.Lines.Single(line => line.Message == "marker").Seq;
        logger.LogInformation("after the marker");

        DriverLogsDto named = await LogsOf(client, DriverEndpoints.LogsOfBoot(plain.BootId, marker, 10));

        Assert.Equal(plain.BootId, named.BootId);
        Assert.Equal("after the marker", Assert.Single(named.Lines, line => line.Category == "Puppis.Driver.Example").Message);
    }

    [Fact]
    public async Task AStartNamedTwiceIsRefused()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start(keepsState: true);
        using HttpClient client = driver.Client();

        using HttpResponseMessage response = await client.GetAsync($"{DriverEndpoints.Logs}?boot=a&boot=b", Soon());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("badBoot", (await DriverUnderTest.Read(response, DriverJson.Context.DriverProblem))!.Title);
    }

    [Fact]
    public async Task RequestsTheDriverAnswersLeaveNoLineBehind()
    {
        await using DriverUnderTest driver = await DriverUnderTest.Start();
        using HttpClient client = driver.Client();

        for (int request = 0; request < 3; request++)
        {
            using HttpResponseMessage response = await client.GetAsync(DriverEndpoints.Health, Soon());
        }

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);

        Assert.DoesNotContain(logs.Lines, line => DriverLogging.WarningsOnly.Any(quiet => line.Category.StartsWith(quiet, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics")]
    [InlineData("Microsoft.AspNetCore.Routing.EndpointMiddleware")]
    [InlineData("Microsoft.AspNetCore.Routing.Matching.DfaMatcher")]
    public async Task TheRequestCategoriesSpeakOnlyFromWarningUpEverywhereTheDriverWrites(string category)
    {
        RecordingLoggerProvider elsewhere = new();
        await using DriverUnderTest driver = await DriverUnderTest.Start(
            reshapeServices: services => services.AddSingleton<ILoggerProvider>(elsewhere)
        );
        using HttpClient client = driver.Client();
        ILogger logger = driver.Service<ILoggerFactory>().CreateLogger(category);

        logger.LogInformation("quiet {Category}", category);
        logger.LogWarning("heard {Category}", category);

        DriverLogsDto logs = await LogsOf(client, DriverEndpoints.Logs);

        Assert.Equal(
            [$"heard {category}"],
            logs.Lines.Where(line => line.Category == category).Select(line => line.Message)
        );
        Assert.Equal([$"heard {category}"], elsewhere.MessagesOf(category));
    }

    [Fact]
    public void TheCategoriesKeptToWarningsAreTheRequestOnes()
    {
        Assert.Equal(
            ["Microsoft.AspNetCore.Hosting.Diagnostics", "Microsoft.AspNetCore.Routing"],
            DriverLogging.WarningsOnly
        );
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, string Message)> written = new();

        public IReadOnlyList<string> MessagesOf(string category) =>
            [.. written.Where(line => line.Category == category).Select(line => line.Message)];

        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, written);

        public void Dispose()
        {
        }

        private sealed class Recorder(string category, ConcurrentQueue<(string Category, string Message)> written) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => written.Enqueue((category, formatter(state, exception)));
        }
    }
}
