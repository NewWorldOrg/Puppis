using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class DriverLogBookTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 8, 12, 0, 0, TimeSpan.Zero);

    private static (DriverLogBook Book, ILoggerFactory Loggers, ManualTimeProvider Clock) Open()
    {
        ManualTimeProvider clock = new(Start);
        DriverLogBook book = new(clock);
        ILoggerFactory loggers = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(new DriverLogBookProvider(book));
        });

        return (book, loggers, clock);
    }

    [Fact]
    public void TheBookHoldsTheMostRecentFiveThousandLines()
    {
        Assert.Equal(5000, DriverLogBook.Capacity);
    }

    [Fact]
    public void LinesAreNumberedFromOneInTheOrderTheyWereWritten()
    {
        (DriverLogBook book, ILoggerFactory loggers, ManualTimeProvider clock) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        logger.LogInformation("first");
        clock.Advance(TimeSpan.FromSeconds(3));
        logger.LogWarning("second");

        IReadOnlyList<DriverLogLineDto> lines = book.After(0, 10);

        Assert.Equal([1L, 2L], lines.Select(line => line.Seq));
        Assert.Equal(["first", "second"], lines.Select(line => line.Message));
        Assert.Equal([Start, Start.AddSeconds(3)], lines.Select(line => line.At));
    }

    [Fact]
    public void ALineCarriesTheLoggersNameItsLevelAndTheMessageWithItsValuesFilledIn()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();

        loggers
            .CreateLogger("Puppis.Driver.Example")
            .LogWarning("The tuner {Device} did not lock on channel {Channel}.", "fake-terrestrial", 27);

        DriverLogLineDto line = Assert.Single(book.After(0, 10));

        Assert.Equal("Puppis.Driver.Example", line.Category);
        Assert.Equal(DriverLogLevel.Warning, line.Level);
        Assert.Equal("The tuner fake-terrestrial did not lock on channel 27.", line.Message);
        Assert.Null(line.Exception);
    }

    [Theory]
    [InlineData(LogLevel.Information, DriverLogLevel.Information)]
    [InlineData(LogLevel.Warning, DriverLogLevel.Warning)]
    [InlineData(LogLevel.Error, DriverLogLevel.Error)]
    [InlineData(LogLevel.Critical, DriverLogLevel.Critical)]
    public void EachLevelFromInformationUpIsKeptAsItself(LogLevel level, DriverLogLevel kept)
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();

        loggers.CreateLogger("Puppis.Driver.Example").Log(level, "a line");

        Assert.Equal(kept, Assert.Single(book.After(0, 10)).Level);
    }

    [Fact]
    public void LinesBelowInformationAreNotKeptAndTakeNoNumber()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        logger.LogTrace("trace");
        logger.LogDebug("debug");
        logger.LogInformation("information");

        DriverLogLineDto line = Assert.Single(book.After(0, 10));

        Assert.Equal(1, line.Seq);
        Assert.Equal("information", line.Message);
    }

    [Fact]
    public void AnExceptionIsKeptInFull()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        InvalidOperationException failure;

        try
        {
            throw new InvalidOperationException("The example failed.", new TimeoutException("The example waited too long."));
        }
        catch (InvalidOperationException caught)
        {
            failure = caught;
        }

        loggers.CreateLogger("Puppis.Driver.Example").LogError(failure, "The example could not go on.");

        DriverLogLineDto line = Assert.Single(book.After(0, 10));

        Assert.Equal("The example could not go on.", line.Message);
        Assert.Equal(failure.ToString(), line.Exception);
        Assert.Contains("The example waited too long.", line.Exception, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOldestLinesMakeRoomForNewOnes()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        for (int line = 1; line <= DriverLogBook.Capacity + 2; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        IReadOnlyList<DriverLogLineDto> held = book.After(0, DriverLogBook.Capacity + 10);

        Assert.Equal(DriverLogBook.Capacity, held.Count);
        Assert.Equal(3, held[0].Seq);
        Assert.Equal("line 3", held[0].Message);
        Assert.Equal(DriverLogBook.Capacity + 2, held[^1].Seq);
    }

    [Fact]
    public void AskingAfterALineAnswersWithTheLinesThatFollowItOldestFirstUpToTheLimit()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        for (int line = 1; line <= 10; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        Assert.Equal([5L, 6L, 7L], book.After(4, 3).Select(line => line.Seq));
        Assert.Equal([9L, 10L], book.After(8, 3).Select(line => line.Seq));
        Assert.Empty(book.After(10, 3));
        Assert.Empty(book.After(99, 3));
    }

    [Fact]
    public void AskingAfterALineThatHasAlreadyGoneStartsAtTheOldestLineHeld()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        for (int line = 1; line <= DriverLogBook.Capacity + 50; line++)
        {
            logger.LogInformation("line {Line}", line);
        }

        Assert.Equal([51L, 52L], book.After(10, 2).Select(line => line.Seq));
    }

    [Fact]
    public async Task LinesWrittenFromManyThreadsAtOnceEachGetANumberOfTheirOwn()
    {
        (DriverLogBook book, ILoggerFactory loggers, _) = Open();
        ILogger logger = loggers.CreateLogger("Puppis.Driver.Example");

        await Task.WhenAll(
            Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
            {
                for (int line = 0; line < 200; line++)
                {
                    logger.LogInformation("writer {Writer} line {Line}", writer, line);
                }
            }))
        );

        IReadOnlyList<DriverLogLineDto> held = book.After(0, DriverLogBook.Capacity);

        Assert.Equal(Enumerable.Range(1, 1600).Select(seq => (long)seq), held.Select(line => line.Seq));
        Assert.Equal(1600, held.Select(line => line.Message).Distinct().Count());
    }
}
