using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class DriverLogKeepingTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly string state = Directory.CreateTempSubdirectory("puppis-logs-").FullName;

    private readonly ManualTimeProvider clock = new(Start);

    private readonly List<IDisposable> opened = [];

    public void Dispose()
    {
        foreach (IDisposable each in opened)
        {
            each.Dispose();
        }

        Directory.Delete(state, recursive: true);
    }

    private string LogFolder => Path.Combine(state, DriverLogBook.FolderName);

    private (DriverLogBook Book, ILogger Logger) Open(string bootId, string? directory = null)
    {
        DriverLogBook book = new(clock, bootId, directory ?? state);
        ILoggerFactory loggers = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(new DriverLogBookProvider(book));
        });

        opened.Add(loggers);
        opened.Add(book);

        return (book, loggers.CreateLogger("Puppis.Driver.Example"));
    }

    private static void WriteLines(ILogger logger, int count, string prefix = "line")
    {
        for (int line = 1; line <= count; line++)
        {
            logger.LogInformation("{Prefix} {Line}", prefix, line);
        }
    }

    private static IReadOnlyList<DriverLogLineDto> LinesInFile(string path)
    {
        using FileStream reading = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(reading);
        List<DriverLogLineDto> lines = [];

        while (reader.ReadLine() is { } text)
        {
            lines.Add(DriverJson.Deserialize(text, DriverJson.Context.DriverLogLineDto)!);
        }

        return lines;
    }

    private static IReadOnlyList<DriverLogLineDto> OwnWarnings(IEnumerable<DriverLogLineDto> lines) =>
        [.. lines.Where(line => line.Category == typeof(DriverLogBook).FullName)];

    [Fact]
    public void EachLineIsInTheFileOfThisStartAsSoonAsItIsWritten()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");

        logger.LogWarning("The example tuner {Device} did not lock.", "fake-terrestrial");

        DriverLogLineDto line = Assert.Single(LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")));

        Assert.Equal("boot-a", book.BootId);
        Assert.Equal(1, line.Seq);
        Assert.Equal(Start, line.At);
        Assert.Equal(DriverLogLevel.Warning, line.Level);
        Assert.Equal("Puppis.Driver.Example", line.Category);
        Assert.Equal("The example tuner fake-terrestrial did not lock.", line.Message);
    }

    [Fact]
    public void ALineWithAnExceptionStaysOneLineOfTheFile()
    {
        (_, ILogger logger) = Open("boot-a");
        InvalidOperationException failure;

        try
        {
            throw new InvalidOperationException("The example failed.");
        }
        catch (InvalidOperationException caught)
        {
            failure = caught;
        }

        logger.LogError(failure, "The example could not go on.\nIt stopped.");

        DriverLogLineDto line = Assert.Single(LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")));

        Assert.Equal("The example could not go on.\nIt stopped.", line.Message);
        Assert.Equal(failure.ToString(), line.Exception);
    }

    [Fact]
    public void AskingThisStartByNameAfterALineTakesItAndTheLinesBeforeItAsSavedAndRemovesThem()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");

        WriteLines(logger, 5);

        Assert.Equal([4L, 5L], book.OfBoot("boot-a", 3, 10).Select(line => line.Seq));
        Assert.Equal([4L, 5L], LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Select(line => line.Seq));
        Assert.Equal([4L, 5L], book.OfBoot("boot-a", 0, 10).Select(line => line.Seq));

        logger.LogInformation("line 6");

        Assert.Empty(book.OfBoot("boot-a", 6, 10));
        Assert.Empty(LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")));

        logger.LogInformation("line 7");

        Assert.Equal([7L], LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Select(line => line.Seq));
        Assert.Equal([7L], book.OfBoot("boot-a", 6, 10).Select(line => line.Seq));
    }

    [Fact]
    public void AskingAfterALineWithoutNamingTheStartRemovesNothing()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");

        WriteLines(logger, 5);

        Assert.Equal([4L, 5L], book.After(3, 10).Select(line => line.Seq));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Select(line => line.Seq));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], book.After(0, 10).Select(line => line.Seq));
    }

    [Fact]
    public void ANamedReadLeavesTheLastFiveThousandLinesToAReadThatNamesNoStart()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");

        WriteLines(logger, 150);
        book.OfBoot("boot-a", 100, 10);

        Assert.Equal(Enumerable.Range(1, 150).Select(seq => (long)seq), book.After(0, 1000).Select(line => line.Seq));
        Assert.Equal(Enumerable.Range(101, 50).Select(seq => (long)seq), LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Select(line => line.Seq));
    }

    [Fact]
    public void AReaderThatNamesNoStartAndKeepsUpIsNotToldThatLinesWereDropped()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");
        long seen = 0;
        List<DriverLogLineDto> warnings = [];

        for (int batch = 0; batch < 70; batch++)
        {
            WriteLines(logger, 100);

            IReadOnlyList<DriverLogLineDto> read = book.After(seen, DriverLogBook.Capacity);
            warnings.AddRange(OwnWarnings(read));
            seen = read[^1].Seq;
        }

        Assert.Equal(7000, seen);
        Assert.Empty(warnings);
        Assert.InRange(
            LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Count,
            1,
            DriverLogBook.Capacity + DriverLogBook.RewriteAfterDropping
        );
    }

    [Fact]
    public void LinesAnEarlierStartHandedOutBeforeTheyGaveWayAreNotCountedAsDropped()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3000, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        second.OfBoot("boot-a", 0, 100);
        WriteLines(after, 2010, "after");

        Assert.Empty(OwnWarnings(second.After(0, DriverLogBook.Capacity)));
    }

    [Fact]
    public void WhenAFileCannotBeRewrittenTheFilesAreDeletedAndTheLinesStayInMemory()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        WriteLines(after, 5, "after");
        Directory.CreateDirectory(Path.Combine(LogFolder, "boot-b.jsonl.staged"));

        IReadOnlyList<DriverLogLineDto> read = second.OfBoot("boot-b", 2, 10);

        Assert.False(File.Exists(Path.Combine(LogFolder, "boot-a.jsonl")));
        Assert.False(File.Exists(Path.Combine(LogFolder, "boot-b.jsonl")));
        Assert.Equal([3L, 4L, 5L], read.Where(line => line.Category == "Puppis.Driver.Example").Select(line => line.Seq));
        Assert.Single(OwnWarnings(second.After(0, 10)));
        Assert.Equal(["before 1", "before 2", "before 3"], second.OfBoot("boot-a", 0, 10).Select(line => line.Message));
    }

    [Fact]
    public void AFileLeftBehindThatCannotBeReadIsSkippedWithOneWarningAndTheRestAreKept()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3, "before");
        first.Dispose();
        LeaveAFileBehind("boot-locked", 2, Start.AddHours(1));
        File.SetUnixFileMode(Path.Combine(LogFolder, "boot-locked.jsonl"), UnixFileMode.None);

        (DriverLogBook second, ILogger after) = Open("boot-b");
        after.LogInformation("after");

        Assert.Equal(["boot-a"], second.PreviousBoots);
        DriverLogLineDto warning = Assert.Single(OwnWarnings(second.After(0, 10)));
        Assert.Contains("boot-locked", warning.Message, StringComparison.Ordinal);
        Assert.Contains(LinesInFile(Path.Combine(LogFolder, "boot-b.jsonl")), line => line.Message == "after");

        File.SetUnixFileMode(Path.Combine(LogFolder, "boot-locked.jsonl"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void TheLinesAnEarlierStartLeftAreReadByItsName()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        after.LogInformation("after");

        Assert.Equal(["boot-a"], second.PreviousBoots);
        Assert.Equal(["before 1", "before 2", "before 3"], second.OfBoot("boot-a", 0, 10).Select(line => line.Message));
        Assert.Equal([1L, 2L, 3L], second.OfBoot("boot-a", 0, 10).Select(line => line.Seq));
        Assert.Equal(["after"], second.After(0, 10).Select(line => line.Message));
    }

    [Fact]
    public void AskingAnEarlierStartAfterALineRemovesThatLineAndTheOnesBeforeIt()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 4);
        first.Dispose();

        (DriverLogBook second, _) = Open("boot-b");

        Assert.Equal([3L, 4L], second.OfBoot("boot-a", 2, 10).Select(line => line.Seq));
        Assert.Equal([3L, 4L], LinesInFile(Path.Combine(LogFolder, "boot-a.jsonl")).Select(line => line.Seq));
        Assert.Equal(["boot-a"], second.PreviousBoots);
    }

    [Fact]
    public void AskingAnEarlierStartAfterItsLastLineDeletesItsFileAndAnswersNothing()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 4);
        first.Dispose();

        (DriverLogBook second, _) = Open("boot-b");

        Assert.Empty(second.OfBoot("boot-a", 4, 10));
        Assert.Empty(second.PreviousBoots);
        Assert.False(File.Exists(Path.Combine(LogFolder, "boot-a.jsonl")));
        Assert.Empty(second.OfBoot("boot-a", 0, 10));
    }

    [Fact]
    public void AStartNobodyKnowsAnswersNothing()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");
        logger.LogInformation("line");

        Assert.Empty(book.OfBoot("boot-unknown", 0, 10));
        Assert.Empty(book.OfBoot("../boot-a", 0, 10));
    }

    [Fact]
    public void AskingThisStartByItsNameAnswersWhatAskingWithoutANameAnswers()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");
        WriteLines(logger, 3);

        Assert.Equal(book.After(2, 10), book.OfBoot("boot-a", 2, 10));
        Assert.Equal([3L], book.OfBoot("boot-a", 0, 10).Select(line => line.Seq));
    }

    [Fact]
    public void EarlierStartsAreListedOldestFirst()
    {
        (DriverLogBook first, ILogger one) = Open("boot-z");
        one.LogInformation("first start");
        first.Dispose();

        clock.Advance(TimeSpan.FromMinutes(5));
        (DriverLogBook second, ILogger two) = Open("boot-m");
        two.LogInformation("second start");
        second.Dispose();

        clock.Advance(TimeSpan.FromMinutes(5));
        (DriverLogBook third, ILogger three) = Open("boot-a");
        three.LogInformation("third start");
        third.Dispose();

        clock.Advance(TimeSpan.FromMinutes(5));
        (DriverLogBook now, _) = Open("boot-q");

        Assert.Equal(["boot-z", "boot-m", "boot-a"], now.PreviousBoots);
    }

    [Fact]
    public void AnEarlierStartWhoseLinesWereAllReadIsNotListed()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 2);
        first.OfBoot("boot-a", 2, 10);
        first.Dispose();

        (DriverLogBook second, _) = Open("boot-b");

        Assert.Empty(second.PreviousBoots);
        Assert.False(File.Exists(Path.Combine(LogFolder, "boot-a.jsonl")));
    }

    [Fact]
    public void ALineCutShortWhenTheDriverFellIsLeftOutAndTheRestIsRead()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 2);
        first.Dispose();
        File.AppendAllText(Path.Combine(LogFolder, "boot-a.jsonl"), "{\"seq\":3,\"at\":\"2026-12-09T12:0");

        (DriverLogBook second, _) = Open("boot-b");

        Assert.Equal([1L, 2L], second.OfBoot("boot-a", 0, 10).Select(line => line.Seq));
    }

    [Fact]
    public void TheLinesHeldAcrossEveryStartAreFiveThousandAtMostAndTheOldestStartGivesWayFirst()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3000, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        WriteLines(after, 2010, "after");

        IReadOnlyList<DriverLogLineDto> earlier = second.OfBoot("boot-a", 0, DriverLogBook.Capacity);
        IReadOnlyList<DriverLogLineDto> now = second.After(0, DriverLogBook.Capacity);

        Assert.Equal(DriverLogBook.Capacity, earlier.Count + now.Count);
        Assert.Equal(12, earlier[0].Seq);
        Assert.Equal(3000, earlier[^1].Seq);
        Assert.Equal(
            Enumerable.Range(1, 2010).Select(seq => (long)seq),
            now.Where(line => line.Category == "Puppis.Driver.Example").Select(line => line.Seq)
        );
        Assert.Contains("11 lines", Assert.Single(OwnWarnings(now)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OneWarningOfThisStartCountsTheLinesThatGaveWay()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3000, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        WriteLines(after, 2010, "after");

        IReadOnlyList<DriverLogLineDto> now = second.OfBoot("boot-b", 5, DriverLogBook.Capacity);
        DriverLogLineDto warning = Assert.Single(OwnWarnings(now));

        Assert.Equal(DriverLogLevel.Warning, warning.Level);
        Assert.Equal(2011, warning.Seq);
        Assert.Contains("10 lines", warning.Message, StringComparison.Ordinal);
        Assert.Empty(OwnWarnings(second.OfBoot("boot-a", 0, DriverLogBook.Capacity)));
        Assert.Single(OwnWarnings(second.After(5, DriverLogBook.Capacity)));
    }

    [Fact]
    public void WhenOnlyThisStartIsHeldItsOwnOldestLinesGiveWay()
    {
        (DriverLogBook book, ILogger logger) = Open("boot-a");

        WriteLines(logger, DriverLogBook.Capacity + 7);

        IReadOnlyList<DriverLogLineDto> held = book.After(0, DriverLogBook.Capacity);

        Assert.True(held.Count <= DriverLogBook.Capacity);
        Assert.Equal(DriverLogBook.Capacity + 7, held.Where(line => line.Category == "Puppis.Driver.Example").Last().Seq);
        DriverLogLineDto warning = Assert.Single(OwnWarnings(held));
        Assert.Contains($"{7 + 1} lines", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFilesHoldNoMoreThanWhatIsHeldOnceTheLinesAreAskedFor()
    {
        (DriverLogBook first, ILogger before) = Open("boot-a");
        WriteLines(before, 3000, "before");
        first.Dispose();

        (DriverLogBook second, ILogger after) = Open("boot-b");
        WriteLines(after, 2010, "after");
        second.OfBoot("boot-b", 0, 1);

        int inFiles = Directory
            .EnumerateFiles(LogFolder)
            .Sum(path => LinesInFile(path).Count);

        Assert.True(inFiles <= DriverLogBook.Capacity, $"{inFiles} lines are in the files.");
    }

    [Fact]
    public void LinesBeyondTheLimitThatADriverThatFellLeftBehindAreCountedByTheNextStart()
    {
        LeaveAFileBehind("boot-a", 3000, Start);
        LeaveAFileBehind("boot-b", 2500, Start.AddHours(1));

        (DriverLogBook book, _) = Open("boot-c");

        IReadOnlyList<DriverLogLineDto> earlier = [.. book.PreviousBoots.SelectMany(boot => book.OfBoot(boot, 0, DriverLogBook.Capacity))];
        IReadOnlyList<DriverLogLineDto> now = book.After(0, DriverLogBook.Capacity);

        Assert.Equal(["boot-a", "boot-b"], book.PreviousBoots);
        Assert.Equal(DriverLogBook.Capacity, earlier.Count + now.Count);
        Assert.Equal(502, earlier[0].Seq);
        DriverLogLineDto warning = Assert.Single(OwnWarnings(now));
        Assert.Contains("501 lines", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LinesThatGaveWayBeforeACleanStopAreNotCountedAgainByTheNextStart()
    {
        (DriverLogBook first, ILogger one) = Open("boot-a");
        WriteLines(one, 3000, "one");
        first.Dispose();

        (DriverLogBook second, ILogger two) = Open("boot-b");
        WriteLines(two, 2500, "two");
        second.Dispose();

        Assert.Single(OwnWarnings(LinesInFile(Path.Combine(LogFolder, "boot-b.jsonl"))));

        (DriverLogBook third, _) = Open("boot-c");

        Assert.Empty(OwnWarnings(third.After(0, DriverLogBook.Capacity)));
    }

    private void LeaveAFileBehind(string bootId, int count, DateTimeOffset from)
    {
        Directory.CreateDirectory(LogFolder);
        File.WriteAllLines(
            Path.Combine(LogFolder, $"{bootId}.jsonl"),
            Enumerable.Range(1, count).Select(seq => DriverJson.Serialize(
                new DriverLogLineDto
                {
                    Seq = seq,
                    At = from.AddSeconds(seq),
                    Level = DriverLogLevel.Information,
                    Category = "Puppis.Driver.Example",
                    Message = $"line {seq}",
                },
                DriverJson.Context.DriverLogLineDto
            ))
        );
    }

    [Fact]
    public void WithoutAStateFolderNoFileIsWrittenAndNothingIsRemovedWhenRead()
    {
        DriverLogBook book = new(clock, "boot-a", null);
        opened.Add(book);
        ILoggerFactory loggers = LoggerFactory.Create(logging => logging.AddProvider(new DriverLogBookProvider(book)));
        opened.Add(loggers);

        WriteLines(loggers.CreateLogger("Puppis.Driver.Example"), 3);

        Assert.Equal([3L], book.After(2, 10).Select(line => line.Seq));
        Assert.Equal([1L, 2L, 3L], book.After(0, 10).Select(line => line.Seq));
        Assert.Empty(book.PreviousBoots);
        Assert.False(Directory.Exists(LogFolder));
    }

    [Fact]
    public void AStateFolderThatCannotBeWrittenKeepsTheLinesInMemoryAndSaysSoOnce()
    {
        string notAFolder = Path.Combine(state, "not-a-folder");
        File.WriteAllText(notAFolder, "a file where the folder should be");

        (DriverLogBook book, ILogger logger) = Open("boot-a", notAFolder);
        WriteLines(logger, 3);

        IReadOnlyList<DriverLogLineDto> held = book.After(0, 10);

        DriverLogLineDto warning = Assert.Single(OwnWarnings(held));
        Assert.Equal(DriverLogLevel.Warning, warning.Level);
        Assert.Equal(["line 1", "line 2", "line 3"], held.Where(line => line.Category == "Puppis.Driver.Example").Select(line => line.Message));
        Assert.Empty(book.PreviousBoots);
    }
}
