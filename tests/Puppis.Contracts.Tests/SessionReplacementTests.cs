namespace Puppis.Contracts.Tests;

public sealed class SessionReplacementTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 8, 21, 4, 0, TimeSpan.FromHours(9));

    private static StartSessionRequest Live(string sessionId = "live-2", string? replaces = "live-1") =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Live,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 27, 1024),
            ReplacesSessionId = replaces is null ? null : SessionId.Parse(replaces),
        };

    private static IEnumerable<string> ProblemsWithTheReplacement(StartSessionRequest request) =>
        request.Validate(Now).Where(problem => problem.StartsWith("replacesSessionId:", StringComparison.Ordinal));

    [Fact]
    public void TheCapabilityIsSpelledThisWay()
    {
        Assert.Equal("sessionReplacement", DriverCapabilities.SessionReplacement);
    }

    [Fact]
    public void ALiveRequestNamesTheSessionItReplacesOnTheWire()
    {
        string json = DriverJson.Serialize(Live());

        Assert.EndsWith(""","recordingId":null,"replacesSessionId":"live-1"}""", json, StringComparison.Ordinal);

        StartSessionRequest? read = DriverJson.Deserialize(json, DriverJson.Context.StartSessionRequest);

        Assert.NotNull(read);
        Assert.Equal(SessionId.Parse("live-1"), read.ReplacesSessionId);
        Assert.Empty(read.Validate(Now));
    }

    [Fact]
    public void ARequestThatReplacesNothingCarriesNoReplacedSession()
    {
        StartSessionRequest? read = DriverJson.Deserialize(
            """{"sessionId":"live-2","purpose":"live","tuning":{"kind":"terrestrial","physicalChannel":27,"serviceId":1024}}""",
            DriverJson.Context.StartSessionRequest
        );

        Assert.NotNull(read);
        Assert.Null(read.ReplacesSessionId);
        Assert.Empty(read.Validate(Now));
    }

    [Fact]
    public void ASessionCannotReplaceItself()
    {
        Assert.Equal(
            ["replacesSessionId: a session cannot replace itself."],
            ProblemsWithTheReplacement(Live(replaces: "live-2"))
        );
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("live 1")]
    [InlineData("")]
    public void AReplacedSessionWithoutAUsableIdentifierIsReported(string replaces)
    {
        StartSessionRequest? read = DriverJson.Deserialize(
            $$"""{"sessionId":"live-2","purpose":"live","tuning":{"kind":"terrestrial","physicalChannel":27,"serviceId":1024},"replacesSessionId":"{{replaces}}"}""",
            DriverJson.Context.StartSessionRequest
        );

        Assert.NotNull(read);
        Assert.Equal(
            [$"replacesSessionId: expected 1 to {SessionId.MaxLength} characters of A-Z, a-z, 0-9 or '-'."],
            ProblemsWithTheReplacement(read)
        );
    }

    [Theory]
    [InlineData(SessionPurpose.Recording)]
    [InlineData(SessionPurpose.Scan)]
    [InlineData(SessionPurpose.Survey)]
    public void OnlyALiveSessionReplacesAnother(SessionPurpose purpose)
    {
        StartSessionRequest request = Live() with { Purpose = purpose };

        Assert.Equal(
            ["replacesSessionId: only a live session replaces another."],
            ProblemsWithTheReplacement(request)
        );
    }
}
