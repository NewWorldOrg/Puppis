namespace Puppis.Contracts.Tests;

public sealed class RecordingMovesTests
{
    [Fact]
    public void MovingARecordingIsAskedForAtAPathOfItsOwn()
    {
        Assert.Equal("/moves", DriverEndpoints.Moves);
        Assert.Contains(DriverEndpoints.Moves, DriverEndpoints.All);
    }

    [Fact]
    public void TheSourceOfAMoveIsRemovedAtAPathThatNamesTheRecordingAndBothPlaces()
    {
        Assert.Equal(
            "/moves/k-90210/source?from=primary&to=shelf-0a1b2c3d",
            DriverEndpoints.MoveSource("k-90210", "primary", "shelf-0a1b2c3d")
        );
        Assert.Equal("source", DriverEndpoints.MoveSourceSegment);
        Assert.Equal("from", DriverEndpoints.FromQuery);
        Assert.Equal("to", DriverEndpoints.ToQuery);
    }

    [Theory]
    [InlineData("", "primary", "shelf")]
    [InlineData("../secrets", "primary", "shelf")]
    [InlineData("k-1", "", "shelf")]
    [InlineData("k-1", "primary", "down/away")]
    [InlineData("k-1", "a&b", "shelf")]
    public void ANameOutsideTheShapeHasNoPath(string recordingId, string from, string to)
    {
        Assert.Throws<ArgumentException>(() => DriverEndpoints.MoveSource(recordingId, from, to));
    }

    [Fact]
    public void HowFarAMoveHasComeIsSpelledThisWay()
    {
        Assert.Equal("copying", MoveStates.Copying);
        Assert.Equal("verifying", MoveStates.Verifying);
        Assert.Equal("placed", MoveStates.Placed);
        Assert.Equal("stopped", MoveStates.Stopped);
        Assert.Equal("failed", MoveStates.Failed);
        Assert.Equal(5, MoveStates.All.Count);
    }

    [Fact]
    public void WhyAMoveDidNotGoAheadIsSpelledThisWay()
    {
        Assert.Equal("moveUnderWay", MoveProblems.MoveUnderWay);
        Assert.Equal("diskIsRecording", MoveProblems.DiskIsRecording);
        Assert.Equal("sourceMissing", MoveProblems.SourceMissing);
        Assert.Equal("noRoomLeft", MoveProblems.NoRoomLeft);
        Assert.Equal("targetHoldsAnotherFile", MoveProblems.TargetHoldsAnotherFile);
        Assert.Equal("targetNotInPlace", MoveProblems.TargetNotInPlace);
        Assert.Equal("mismatch", MoveProblems.Mismatch);
        Assert.Equal("copyFailed", MoveProblems.CopyFailed);
        Assert.Equal(DiskProblems.NoRoomLeft, MoveProblems.NoRoomLeft);
    }

    [Fact]
    public void AMoveIsAskedForByTheRecordingAndTheTwoPlacesAndNothingElse()
    {
        string written = DriverJson.Serialize(
            new RecordingMoveRequest { RecordingId = "k-1", From = "primary", To = "shelf-0a1b2c3d" }
        );

        Assert.Equal("""{"recordingId":"k-1","from":"primary","to":"shelf-0a1b2c3d"}""", written);

        RecordingMoveRequest? read = DriverJson.Deserialize<RecordingMoveRequest>(written);

        Assert.Equal("k-1", read?.RecordingId);
        Assert.Equal("primary", read?.From);
        Assert.Equal("shelf-0a1b2c3d", read?.To);
    }

    [Fact]
    public void AMoveIsDescribedByExactlyTheseFields()
    {
        string written = DriverJson.Serialize(
            new RecordingMoveDto
            {
                RecordingId = "k-1",
                From = "primary",
                To = "shelf-0a1b2c3d",
                BytesCopied = 1,
                BytesTotal = 2,
                State = MoveStates.Failed,
                Sha256 = null,
                Problem = MoveProblems.Mismatch,
            }
        );

        Assert.Equal(
            """{"recordingId":"k-1","from":"primary","to":"shelf-0a1b2c3d","bytesCopied":1,"bytesTotal":2,"state":"failed","sha256":null,"problem":"mismatch"}""",
            written
        );

        RecordingMoveDto? read = DriverJson.Deserialize<RecordingMoveDto>(written);

        Assert.Equal("k-1", read?.RecordingId);
        Assert.Equal(1, read?.BytesCopied);
        Assert.Equal(2, read?.BytesTotal);
        Assert.Equal(MoveStates.Failed, read?.State);
        Assert.Equal(MoveProblems.Mismatch, read?.Problem);
    }

    [Fact]
    public void AListOfMovesIsReadBack()
    {
        IReadOnlyList<RecordingMoveDto>? read = DriverJson.Deserialize(
            DriverJson.Serialize<IReadOnlyList<RecordingMoveDto>>(
                [new RecordingMoveDto { RecordingId = "k-1", State = MoveStates.Placed, Sha256 = new string('a', 64) }]
            ),
            DriverJson.Context.IReadOnlyListRecordingMoveDto
        );

        Assert.Equal(new string('a', 64), Assert.Single(read!).Sha256);
    }
}
