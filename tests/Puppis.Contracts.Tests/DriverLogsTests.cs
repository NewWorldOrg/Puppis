namespace Puppis.Contracts.Tests;

public sealed class DriverLogsTests
{
    private static readonly DateTimeOffset Moment = new(2026, 8, 8, 12, 4, 31, 402, TimeSpan.Zero);

    [Fact]
    public void TheEndpointTheQueryAndTheCapabilityAreSpelledThisWay()
    {
        Assert.Equal("/logs", DriverEndpoints.Logs);
        Assert.Contains(DriverEndpoints.Logs, DriverEndpoints.All);
        Assert.Equal("after", DriverEndpoints.AfterQuery);
        Assert.Equal("limit", DriverEndpoints.LimitQuery);
        Assert.Equal("logs", DriverCapabilities.Logs);
        Assert.Equal("boot", DriverEndpoints.BootQuery);
        Assert.Equal("previousBootLogs", DriverCapabilities.PreviousBootLogs);
    }

    [Fact]
    public void AskingForTheLinesOfAnEarlierStartNamesTheStartTheLineAndHowManyToSend()
    {
        Assert.Equal("/logs?boot=4f2a9c&after=1041&limit=500", DriverEndpoints.LogsOfBoot("4f2a9c", 1041, 500));
        Assert.Equal("/logs?boot=4f2a9c&after=0&limit=1", DriverEndpoints.LogsOfBoot("4f2a9c", 0, 1));
    }

    [Theory]
    [InlineData("", 0, 500)]
    [InlineData("../driver", 0, 500)]
    [InlineData("4f2a9c", -1, 500)]
    [InlineData("4f2a9c", 0, 0)]
    public void AnUnusableStartALineBeforeTheFirstOrNoLinesAtAllHasNoPath(string bootId, long after, int limit)
    {
        Assert.ThrowsAny<ArgumentException>(() => DriverEndpoints.LogsOfBoot(bootId, after, limit));
    }

    [Fact]
    public void AskingForTheLinesAfterOneNamesTheLineAndHowManyToSend()
    {
        Assert.Equal("/logs?after=1041&limit=500", DriverEndpoints.LogsAfter(1041, 500));
        Assert.Equal("/logs?after=0&limit=1", DriverEndpoints.LogsAfter(0, 1));
    }

    [Theory]
    [InlineData(-1, 500)]
    [InlineData(0, 0)]
    [InlineData(0, -5)]
    public void ALineBeforeTheFirstOrNoLinesAtAllHasNoPath(long after, int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DriverEndpoints.LogsAfter(after, limit));
    }

    [Theory]
    [InlineData(DriverLogLevel.Unspecified, "unspecified")]
    [InlineData(DriverLogLevel.Information, "information")]
    [InlineData(DriverLogLevel.Warning, "warning")]
    [InlineData(DriverLogLevel.Error, "error")]
    [InlineData(DriverLogLevel.Critical, "critical")]
    public void TheLevelIsSpelledThisWay(DriverLogLevel value, string wire)
    {
        Assert.Equal($"\"{wire}\"", DriverJson.Serialize(value, DriverJson.Context.DriverLogLevel));
        Assert.Equal(value, DriverJson.Deserialize($"\"{wire}\"", DriverJson.Context.DriverLogLevel));
    }

    [Fact]
    public void EveryLevelHasASpellingOfItsOwn()
    {
        Assert.Equal(
            Enum.GetValues<DriverLogLevel>().Length,
            Enum.GetValues<DriverLogLevel>().Select(value => DriverJson.Serialize(value, DriverJson.Context.DriverLogLevel)).Distinct().Count()
        );
    }

    [Fact]
    public void TheAnswerKeepsExactlyTheseFields()
    {
        DriverLogsDto logs = new()
        {
            BootId = "4f2a9c",
            PreviousBoots = ["1a7e30", "2b8f41"],
            Lines =
            [
                new DriverLogLineDto
                {
                    Seq = 1042,
                    At = Moment,
                    Level = DriverLogLevel.Warning,
                    Category = "Puppis.Driver.Example",
                    Message = "The example tuner did not lock.",
                },
            ],
        };

        Assert.Equal(
            """{"bootId":"4f2a9c","lines":[{"seq":1042,"at":"2026-08-08T12:04:31.402+00:00","level":"warning","category":"Puppis.Driver.Example","message":"The example tuner did not lock.","exception":null}],"previousBoots":["1a7e30","2b8f41"]}""",
            DriverJson.Serialize(logs)
        );
    }

    [Fact]
    public void AnAnswerReadsBackAsItWasWritten()
    {
        DriverLogsDto logs = new()
        {
            BootId = "4f2a9c",
            PreviousBoots = ["1a7e30"],
            Lines =
            [
                new DriverLogLineDto
                {
                    Seq = 7,
                    At = Moment,
                    Level = DriverLogLevel.Error,
                    Category = "Puppis.Driver.Example",
                    Message = "The example failed.",
                    Exception = "System.InvalidOperationException: The example failed.",
                },
            ],
        };

        DriverLogsDto? read = DriverJson.Deserialize(DriverJson.Serialize(logs), DriverJson.Context.DriverLogsDto);

        Assert.NotNull(read);
        Assert.Equal("4f2a9c", read.BootId);
        Assert.Equal(["1a7e30"], read.PreviousBoots);
        Assert.Equal(logs.Lines, read.Lines);
    }

    [Fact]
    public void AnAnswerWithValuesThisBuildDoesNotKnowStillReads()
    {
        DriverLogsDto? read = DriverJson.Deserialize(
            """{"bootId":"4f2a9c","lines":[{"seq":3,"at":"2026-08-08T12:04:31.402Z","level":"Trace","category":"c","message":"m","exception":null,"scope":"s"}],"more":true}""",
            DriverJson.Context.DriverLogsDto
        );

        Assert.NotNull(read);
        DriverLogLineDto line = Assert.Single(read.Lines);
        Assert.Equal(3, line.Seq);
        Assert.Equal(DriverLogLevel.Unspecified, line.Level);
    }

    [Fact]
    public void AnAnswerWithoutLinesReadsAsNoLines()
    {
        DriverLogsDto? read = DriverJson.Deserialize(
            """{"bootId":"4f2a9c","lines":null}""",
            DriverJson.Context.DriverLogsDto
        );

        Assert.NotNull(read);
        Assert.Empty(read.Lines);
    }

    [Fact]
    public void AnAnswerFromADriverThatKeepsNoEarlierStartsReadsAsNoEarlierStarts()
    {
        DriverLogsDto? read = DriverJson.Deserialize(
            """{"bootId":"4f2a9c","lines":[]}""",
            DriverJson.Context.DriverLogsDto
        );

        Assert.NotNull(read);
        Assert.Empty(read.PreviousBoots);
        Assert.Empty(new DriverLogsDto { PreviousBoots = null! }.PreviousBoots);
    }
}
