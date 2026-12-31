using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class MovesApiTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly MovePace HeldUntilStopped = new(4, 8, 1);

    private static CancellationToken Soon() => new CancellationTokenSource(Patience).Token;

    private static string Kept(string room, string recordingId) =>
        Path.Combine(room, RecordingFile.Of(recordingId));

    private static string Moving(string room, string recordingId) =>
        Path.Combine(room, ".carina-moving." + recordingId + ".ts");

    private static byte[] Holding(string room, string recordingId, int bytes = 4000)
    {
        byte[] written = MoveBench.Bytes(bytes);

        File.WriteAllBytes(Kept(room, recordingId), written);

        return written;
    }

    private static Task<HttpResponseMessage> Move(
        HttpClient client,
        string recordingId,
        string from = "primary",
        string to = MoveBench.Shelf
    ) =>
        client.PostAsync(
            DriverEndpoints.Moves,
            JsonContent.Create(MoveBench.Asking(recordingId, from, to), DriverJson.Context.RecordingMoveRequest),
            Soon()
        );

    private static async Task<IReadOnlyList<RecordingMoveDto>> Moves(HttpClient client)
    {
        using HttpResponseMessage response = await client.GetAsync(DriverEndpoints.Moves, Soon());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await DriverUnderTest.Read(response, DriverJson.Context.IReadOnlyListRecordingMoveDto))!;
    }

    private static async Task<RecordingMoveDto> Finished(HttpClient client)
    {
        RecordingMoveDto? last = null;

        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    last = Moves(client).GetAwaiter().GetResult().SingleOrDefault();

                    return last?.State is not (null or MoveStates.Copying or MoveStates.Verifying);
                },
                Patience
            ),
            $"The move never ended; it stands at {last}."
        );

        return await Task.FromResult(last!);
    }

    private static async Task<string?> TitleOf(HttpResponseMessage response) =>
        (await DriverUnderTest.Read(response, DriverJson.Context.DriverProblem))?.Title;

    private static Task<HttpResponseMessage> EraseSource(
        HttpClient client,
        string recordingId,
        string from = "primary",
        string to = MoveBench.Shelf
    ) => client.DeleteAsync(DriverEndpoints.MoveSource(recordingId, from, to), Soon());

    private static async Task End(HttpClient client, string sessionId)
    {
        using HttpResponseMessage ended = await client.DeleteAsync(
            $"{DriverEndpoints.Sessions}/{sessionId}?reason=test",
            Soon()
        );

        Assert.True(ended.IsSuccessStatusCode, $"The session did not end: {ended.StatusCode}.");
    }

    [Fact]
    public async Task TheDriverSaysItFindsDisksAndMovesRecordings()
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        using HttpResponseMessage response = await client.GetAsync(DriverEndpoints.Health, Soon());

        DriverHello? hello = await DriverUnderTest.Read(response, DriverJson.Context.DriverHello);

        Assert.Contains(DriverCapabilities.RecordingDisks, hello!.Capabilities);
    }

    [Fact]
    public async Task BeforeAnythingIsMovedTheListIsEmpty()
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Assert.Empty(await Moves(client));
    }

    [Fact]
    public async Task ARecordingIsMovedInTheBackgroundAndItsSourceIsRemovedOnlyWhenAskedFor()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        byte[] written = Holding(bench.Recordings, "k-1");

        using HttpResponseMessage accepted = await Move(client, "k-1");

        RecordingMoveDto? started = await DriverUnderTest.Read(accepted, DriverJson.Context.RecordingMoveDto);

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("k-1", started?.RecordingId);
        Assert.Equal("primary", started?.From);
        Assert.Equal(MoveBench.Shelf, started?.To);
        Assert.Equal(4000, started?.BytesTotal);

        RecordingMoveDto placed = await Finished(client);

        Assert.Equal(MoveStates.Placed, placed.State);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(written)), placed.Sha256);
        Assert.Equal(4000, placed.BytesCopied);
        Assert.Null(placed.Problem);
        Assert.Equal(written, File.ReadAllBytes(Kept(shelf, "k-1")));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));

        using HttpResponseMessage again = await Move(client, "k-1");

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(placed, await DriverUnderTest.Read(again, DriverJson.Context.RecordingMoveDto));

        using HttpResponseMessage erased = await EraseSource(client, "k-1");

        RecordingErasedDto? removed = await DriverUnderTest.Read(erased, DriverJson.Context.RecordingErasedDto);

        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.Equal("k-1", removed?.RecordingId);
        Assert.True(removed?.FileRemoved);
        Assert.False(File.Exists(Kept(bench.Recordings, "k-1")));
        Assert.Empty(Directory.GetFileSystemEntries(bench.Recordings));

        using HttpResponseMessage onceMore = await EraseSource(client, "k-1");

        Assert.Equal(HttpStatusCode.OK, onceMore.StatusCode);
        Assert.False((await DriverUnderTest.Read(onceMore, DriverJson.Context.RecordingErasedDto))?.FileRemoved);
        Assert.Equal(written, File.ReadAllBytes(Kept(shelf, "k-1")));
    }

    [Fact]
    public async Task WhileOneRecordingIsCopiedTheSameRequestIsAnsweredAndAnyOtherIsRefused()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver(services => services.AddSingleton(HeldUntilStopped));
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Holding(bench.Recordings, "k-2");

        using HttpResponseMessage accepted = await Move(client, "k-1");
        using HttpResponseMessage same = await Move(client, "k-1");
        using HttpResponseMessage other = await Move(client, "k-2");
        using HttpResponseMessage thrownAway = await client.DeleteAsync(
            $"{DriverEndpoints.Recording("k-1")}?{DriverEndpoints.OutputRootQuery}=primary",
            Soon()
        );

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, same.StatusCode);
        Assert.Equal(
            MoveStates.Copying,
            (await DriverUnderTest.Read(same, DriverJson.Context.RecordingMoveDto))?.State
        );
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Equal(MoveProblems.MoveUnderWay, await TitleOf(other));
        Assert.Equal(HttpStatusCode.Conflict, thrownAway.StatusCode);
        Assert.Equal(SessionRefusalTitles.RecordingInProgress, await TitleOf(thrownAway));
        Assert.Equal(MoveStates.Copying, Assert.Single(await Moves(client)).State);

        using HttpResponseMessage stopped = await client.DeleteAsync(DriverEndpoints.Moves, Soon());

        IReadOnlyList<RecordingMoveDto>? after = await DriverUnderTest.Read(
            stopped,
            DriverJson.Context.IReadOnlyListRecordingMoveDto
        );

        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Equal(MoveStates.Stopped, Assert.Single(after!).State);
        Assert.False(File.Exists(Moving(shelf, "k-1")));
        Assert.False(File.Exists(Kept(shelf, "k-1")));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
    }

    [Fact]
    public async Task StoppingACopyThatDoesNotLetGoOfItsDiskInEightSecondsIsAnsweredAsOutOfReach()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);
        var files = new WatchedMoveFiles();

        await using DriverUnderTest driver = await bench.Driver(services =>
            services.AddSingleton(provider => new RecordingMover(
                provider.GetRequiredService<RecordingDisks>(),
                provider.GetRequiredService<TunerSessionManager>(),
                provider.GetRequiredService<ILogger<RecordingMover>>(),
                bench.Clock,
                MoveBench.Tiny,
                provider.GetRequiredService<IDiskRoom>(),
                files
            ))
        );
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        files.HoldWriting();
        (await Move(client, "k-1")).Dispose();
        Assert.True(SpinWait.SpinUntil(() => files.WritesHeld > 0, Patience), "The copy never wrote.");

        Task<HttpResponseMessage> stopping = client.DeleteAsync(DriverEndpoints.Moves, Soon());

        bench.Clock.AwaitSomethingWaitingOnTheClock(Patience);
        bench.Clock.Advance(RecordingMover.DiskWait);

        using HttpResponseMessage silent = await stopping;

        files.ReleaseWriting();

        using HttpResponseMessage stopped = await client.DeleteAsync(DriverEndpoints.Moves, Soon());

        IReadOnlyList<RecordingMoveDto>? after = await DriverUnderTest.Read(
            stopped,
            DriverJson.Context.IReadOnlyListRecordingMoveDto
        );

        Assert.Equal(HttpStatusCode.ServiceUnavailable, silent.StatusCode);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, await TitleOf(silent));
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Equal(MoveStates.Stopped, Assert.Single(after!).State);
        Assert.False(File.Exists(Moving(shelf, "k-1")));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
    }

    [Fact]
    public async Task StoppingWithNothingBeingCopiedAnswersTheSameListAsAsking()
    {
        using var bench = new DiskBench();

        bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        using HttpResponseMessage nothing = await client.DeleteAsync(DriverEndpoints.Moves, Soon());

        Assert.Equal(HttpStatusCode.OK, nothing.StatusCode);
        Assert.Empty((await DriverUnderTest.Read(nothing, DriverJson.Context.IReadOnlyListRecordingMoveDto))!);

        Holding(bench.Recordings, "k-1");
        (await Move(client, "k-1")).Dispose();

        RecordingMoveDto placed = await Finished(client);

        using HttpResponseMessage stopped = await client.DeleteAsync(DriverEndpoints.Moves, Soon());

        Assert.Equal(
            placed,
            Assert.Single((await DriverUnderTest.Read(stopped, DriverJson.Context.IReadOnlyListRecordingMoveDto))!)
        );
    }

    [Fact]
    public async Task ACopyStopsWhenARecordingIsStartedOnTheDiskItReadsFrom()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver(services => services.AddSingleton(HeldUntilStopped));
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        (await Move(client, "k-1")).Dispose();

        using HttpResponseMessage recording = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(DriverUnderTest.Recording("on-air", DateTimeOffset.UtcNow.AddHours(1))),
            Soon()
        );

        Assert.Equal(HttpStatusCode.Created, recording.StatusCode);
        Assert.Equal(MoveStates.Stopped, (await Finished(client)).State);
        Assert.False(File.Exists(Moving(shelf, "k-1")));

        using HttpResponseMessage refused = await Move(client, "k-1");

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(MoveProblems.DiskIsRecording, await TitleOf(refused));

        await End(client, "on-air");
    }

    [Fact]
    public async Task ARecordingThatIsBeingWrittenIsNotMoved()
    {
        using var bench = new DiskBench();

        bench.Marked("shelf", MoveBench.Shelf);
        bench.Marked("spare", MoveBench.Spare);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");

        using HttpResponseMessage recording = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("on-air", DateTimeOffset.UtcNow.AddHours(1), MoveBench.Spare, "k-1")
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.Created, recording.StatusCode);

        using HttpResponseMessage refused = await Move(client, "k-1");
        using HttpResponseMessage kept = await EraseSource(client, "k-1");

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.RecordingInProgress, await TitleOf(refused));
        Assert.Equal(HttpStatusCode.Conflict, kept.StatusCode);
        Assert.Equal(SessionRefusalTitles.RecordingInProgress, await TitleOf(kept));

        await End(client, "on-air");
    }

    [Theory]
    [InlineData("k-1", "nowhere", MoveBench.Shelf, HttpStatusCode.BadRequest, "unknownOutputRoot")]
    [InlineData("k-1", "primary", "nowhere", HttpStatusCode.BadRequest, "unknownOutputRoot")]
    [InlineData("k-1", "primary", "primary", HttpStatusCode.BadRequest, "rejected")]
    [InlineData(".k-1", "primary", MoveBench.Shelf, HttpStatusCode.BadRequest, "rejected")]
    [InlineData("absent-1", "primary", MoveBench.Shelf, HttpStatusCode.NotFound, "sourceMissing")]
    [InlineData("other-size-1", "primary", MoveBench.Shelf, HttpStatusCode.Conflict, "targetHoldsAnotherFile")]
    public async Task AMoveThatCannotStartSaysWhy(
        string recordingId,
        string from,
        string to,
        HttpStatusCode status,
        string title
    )
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Holding(bench.Recordings, "other-size-1");
        Holding(shelf, "other-size-1", bytes: 3999);

        using HttpResponseMessage refused = await Move(client, recordingId, from, to);

        DriverProblem? problem = await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem);

        Assert.Equal(status, refused.StatusCode);
        Assert.Equal(title, problem?.Title);
        Assert.DoesNotContain(bench.Root, string.Join(" ", problem!.Problems), StringComparison.Ordinal);
        Assert.Empty(await Moves(client));
    }

    [Fact]
    public async Task AMoveThatWouldNotFitIsRefused()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        bench.Room.Answer(shelf, new RoomReading(3999, 8000, true));

        using HttpResponseMessage refused = await Move(client, "k-1");

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(MoveProblems.NoRoomLeft, await TitleOf(refused));
    }

    [Fact]
    public async Task AMoveToADiskThatHasGoneIsOutOfReach()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Directory.Delete(shelf, recursive: true);

        using HttpResponseMessage refused = await Move(client, "k-1");
        using HttpResponseMessage kept = await EraseSource(client, "k-1");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, await TitleOf(refused));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, kept.StatusCode);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, await TitleOf(kept));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("\"k-1\"")]
    public async Task ABodyThatIsNotAMoveIsRefused(string body)
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Moves,
            new StringContent(body, Encoding.UTF8, "application/json"),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("malformedRequest", await TitleOf(refused));
    }

    [Fact]
    public async Task ABodyOfNullIsRefusedAsNoMoveAtAll()
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Moves,
            new StringContent("null", Encoding.UTF8, "application/json"),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.Rejected, await TitleOf(refused));
    }

    [Fact]
    public async Task TheSourceStaysWhenTheRecordingIsNotInPlace()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Holding(bench.Recordings, "k-2");
        Holding(shelf, "k-2", bytes: 3999);

        using HttpResponseMessage missing = await EraseSource(client, "k-1");
        using HttpResponseMessage otherSize = await EraseSource(client, "k-2");

        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal(MoveProblems.TargetNotInPlace, await TitleOf(missing));
        Assert.Equal(HttpStatusCode.Conflict, otherSize.StatusCode);
        Assert.Equal(MoveProblems.TargetNotInPlace, await TitleOf(otherSize));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-2")));
    }

    [Theory]
    [InlineData("/moves/k-1/source?from=nowhere&to=shelf-0a1b2c3d", HttpStatusCode.BadRequest, "unknownOutputRoot")]
    [InlineData("/moves/k-1/source?from=primary&to=nowhere", HttpStatusCode.BadRequest, "unknownOutputRoot")]
    [InlineData("/moves/k-1/source?from=primary", HttpStatusCode.BadRequest, "unknownOutputRoot")]
    [InlineData("/moves/k-1/source", HttpStatusCode.BadRequest, "rejected")]
    [InlineData("/moves/k-1/source?from=primary&to=primary", HttpStatusCode.BadRequest, "rejected")]
    [InlineData("/moves/.carina-disk/source?from=primary&to=shelf-0a1b2c3d", HttpStatusCode.BadRequest, "rejected")]
    public async Task ASourceThatIsNotNamedInFullIsNotRemoved(string path, HttpStatusCode status, string title)
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Holding(shelf, "k-1");

        using HttpResponseMessage refused = await client.DeleteAsync(path, Soon());

        Assert.Equal(status, refused.StatusCode);
        Assert.Equal(title, await TitleOf(refused));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
    }

    [Fact]
    public async Task ASourceThatWillNotComeOffTheDiskIsReportedAsLeftBehind()
    {
        using var bench = new DiskBench();
        string shelf = bench.Marked("shelf", MoveBench.Shelf);
        var files = new WatchedMoveFiles();

        await using DriverUnderTest driver = await bench.Driver(services => services.AddSingleton<IMoveFiles>(files));
        using HttpClient client = driver.Client();

        Holding(bench.Recordings, "k-1");
        Holding(shelf, "k-1");
        files.FailsOnRemoving = new IOException("Device or resource busy");

        using HttpResponseMessage refused = await EraseSource(client, "k-1");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.FileLeftBehind, await TitleOf(refused));
        Assert.True(File.Exists(Kept(bench.Recordings, "k-1")));
    }
}
