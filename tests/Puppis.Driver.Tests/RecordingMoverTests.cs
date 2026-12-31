using System.Security.Cryptography;

using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class RecordingMoverTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static void Eventually(Func<bool> holds, string what) =>
        Assert.True(SpinWait.SpinUntil(holds, Patience), what);

    private static string Moving(string room, string recordingId) =>
        Path.Combine(room, ".carina-moving." + recordingId + ".ts");

    private static string Kept(string room, string recordingId) =>
        Path.Combine(room, RecordingFile.Of(recordingId));

    [Fact]
    public void TheCopyGoesEightMebibytesAtATimeIsFlushedAsOftenAsARecordingAndIsHeldToSixtyFourMebibytesASecond()
    {
        Assert.Equal(8 * 1024 * 1024, MovePace.Default.ChunkBytes);
        Assert.Equal(RecordingWriter.FlushInterval, MovePace.Default.FlushBytes);
        Assert.Equal(64L * 1024 * 1024, MovePace.Default.BytesPerSecond);
        Assert.Equal(".carina-moving.", MovingFile.Prefix);
        Assert.Equal(".carina-moving.k-1.ts", MovingFile.Of("k-1"));
    }

    [Fact]
    public async Task ARecordingIsCopiedCheckedAndPutInPlaceUnderItsOwnName()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        MoveAnswer started = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.None, started.Refusal);
        Assert.Equal(MoveStates.Copying, started.Move?.State);
        Assert.Equal(20, started.Move?.BytesTotal);
        Assert.Equal("k-1", started.Move?.RecordingId);
        Assert.Equal("primary", started.Move?.From);
        Assert.Equal(MoveBench.Shelf, started.Move?.To);
        Assert.Null(started.Move?.Sha256);

        RecordingMoveDto placed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Placed, placed.State);
        Assert.Null(placed.Problem);
        Assert.Equal(20, placed.BytesCopied);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(written)), placed.Sha256);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
    }

    [Fact]
    public async Task WhileItIsCopiedTheRecordingGoesByAnotherNameThatIsNotARecordings()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.AwaitHeld();

        Assert.True(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.False(RecordingEraser.NamesARecordingFile(".carina-moving.k-1"));
        Assert.Null(StrayFileEraser.RecordingNamedBy(".carina-moving.k-1.ts"));
    }

    private static FileErasure EraseAsFound(MoveBench bench, string outputRoot, string room, string path)
    {
        var found = new FileInfo(Path.Combine(room, path));
        var eraser = new StrayFileEraser(bench.Places, bench.Sessions, NullLogger<StrayFileEraser>.Instance);

        return eraser.Erase(
            new StrayFileErasureRequest
            {
                OutputRoot = outputRoot,
                Path = path,
                SizeBytes = found.Length,
                LastWrittenAt = StrayFileStamp.Truncated(found.LastWriteTimeUtc),
            }
        );
    }

    [Fact]
    public async Task WhatIsBeingCopiedOfARecordingIsNotRemovedAsAFileNobodyOwns()
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);
        byte[] written = bench.Holding("k-1");

        files.HoldWriting();
        await bench.Begin("k-1");
        Eventually(() => files.WritesHeld > 0, "The copy never came to its first write.");

        FileErasure refused = EraseAsFound(bench, MoveBench.Shelf, bench.To, ".carina-moving.k-1.ts");
        bool stayed = File.Exists(Moving(bench.To, "k-1"));

        files.ReleaseWriting();

        RecordingMoveDto ended = bench.RunToTheEnd();

        Assert.Equal(ErasureRefusal.BeingWritten, refused.Refusal);
        Assert.False(refused.FileRemoved);
        Assert.True(stayed);
        Assert.Equal(MoveStates.Placed, ended.State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task WhatAMoveThatIsOverLeftBehindIsRemovedAsAFileNobodyOwns()
    {
        await using MoveBench bench = await MoveBench.Start();

        File.WriteAllBytes(Moving(bench.To, "k-9"), [1, 2, 3]);

        FileErasure erased = EraseAsFound(bench, MoveBench.Shelf, bench.To, ".carina-moving.k-9.ts");

        Assert.Equal(ErasureRefusal.None, erased.Refusal);
        Assert.True(erased.FileRemoved);
        Assert.False(File.Exists(Moving(bench.To, "k-9")));
    }

    [Theory]
    [InlineData(".carina-moving.k-1.ts", "k-1")]
    [InlineData("k-1.ts", null)]
    [InlineData(".carina-moving.k-1", null)]
    [InlineData(".carina-moving..k-1.ts", null)]
    [InlineData(".carina-moving.ts", null)]
    [InlineData("below/.carina-moving.k-1.ts", null)]
    [InlineData(".carina-moving.below/k-1.ts", null)]
    public void OnlyWhatACopyIsWrittenToNamesTheRecordingBeingMoved(string path, string? recordingId)
    {
        Assert.Equal(recordingId, MovingFile.RecordingOf(path));
    }

    [Fact]
    public async Task TheCopyAdvancesNoFasterThanItsPaceAllows()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");

        foreach (int copied in (int[])[4, 8, 12])
        {
            Eventually(() => bench.Now.BytesCopied == copied, $"The copy never reached {copied} bytes.");
            bench.AwaitHeld();

            Assert.Equal(copied, bench.Now.BytesCopied);
            Assert.Equal(MoveStates.Copying, bench.Now.State);

            bench.Clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task TheCopyIsFlushedToDiskEveryFewChunksAndOnceMoreAtTheEnd()
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);

        bench.Holding("k-1", bytes: 20);
        await bench.Begin("k-1");

        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal(3, files.FlushedToDisk);
    }

    [Fact]
    public async Task TheSameRequestAgainIsAnsweredWithHowFarTheCopyHasComeAndStartsNothing()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.AwaitHeld();
        bench.Clock.Advance(TimeSpan.FromSeconds(1));
        Eventually(() => bench.Now.BytesCopied is 8, "The copy never went on.");
        bench.AwaitHeld();

        MoveAnswer again = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.None, again.Refusal);
        Assert.Equal(MoveStates.Copying, again.Move?.State);
        Assert.Equal(8, again.Move?.BytesCopied);
        Assert.Equal(8, new FileInfo(Moving(bench.To, "k-1")).Length);
    }

    [Fact]
    public async Task OnlyOneRecordingIsCopiedAtATime()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Holding("k-2");
        await bench.Begin("k-1");

        MoveAnswer second = await bench.Begin("k-2");
        MoveAnswer elsewhere = await bench.Begin("k-1", to: MoveBench.Spare);

        Assert.Equal(MoveRefusal.MoveUnderWay, second.Refusal);
        Assert.Equal(MoveRefusal.MoveUnderWay, elsewhere.Refusal);
        Assert.Equal("k-1", bench.Now.RecordingId);
        Assert.False(File.Exists(Moving(bench.To, "k-2")));
        Assert.False(File.Exists(Moving(bench.Third, "k-1")));
    }

    [Fact]
    public async Task WhileARecordingIsCopiedNothingElseMayWriteItOrThrowItAway()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");

        Assert.Null(bench.Sessions.ClaimForErasure("k-1"));

        SessionStart reopened = await bench.Sessions
            .BeginAsync(DriverUnderTest.Recording("again", bench.Clock.GetUtcNow().AddHours(1), MoveBench.Spare, "k-1"))
            .WaitAsync(Patience);

        Assert.Equal(SessionRefusal.RecordingAlreadyExists, reopened.Refusal);
        Assert.Equal(MoveRefusal.BeingWritten, bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf).Refusal);

        bench.RunToTheEnd();

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task StoppingACopyRemovesWhatWasCopiedAndLeavesTheRecordingWhereItWas()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");
        bench.AwaitHeld();

        MoveStop asked = await bench.Mover.StopTheCopyAsync().WaitAsync(Patience);
        IReadOnlyList<RecordingMoveDto> stopped = asked.Moves;

        Assert.Equal(MoveRefusal.None, asked.Refusal);
        Assert.Equal(MoveStates.Stopped, Assert.Single(stopped).State);
        Assert.Null(stopped[0].Problem);
        Assert.Equal(MoveStates.Stopped, bench.Now.State);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task ACopyStoppedWhileItIsBeingCheckedIsRemovedTheSameWay()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.RunUntil(move => move.State is MoveStates.Verifying);
        bench.AwaitHeld();

        IReadOnlyList<RecordingMoveDto> stopped = (await bench.Mover.StopTheCopyAsync().WaitAsync(Patience)).Moves;

        Assert.Equal(MoveStates.Stopped, Assert.Single(stopped).State);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task StoppingAfterTheRecordingIsInPlaceRemovesNothingAndSaysItIsInPlace()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");
        bench.RunToTheEnd();

        MoveStop asked = await bench.Mover.StopTheCopyAsync().WaitAsync(Patience);
        IReadOnlyList<RecordingMoveDto> stopped = asked.Moves;

        Assert.Equal(MoveRefusal.None, asked.Refusal);
        Assert.Equal(MoveStates.Placed, Assert.Single(stopped).State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task WithNothingEverMovedThereIsNothingToListOrToStop()
    {
        await using MoveBench bench = await MoveBench.Start();

        Assert.Empty(bench.Mover.Moves);
        Assert.Empty((await bench.Mover.StopTheCopyAsync().WaitAsync(Patience)).Moves);
    }

    [Fact]
    public async Task TheLastMoveStaysListedUntilTheNextOneStarts()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Holding("k-2");
        await bench.Begin("k-1");
        bench.RunToTheEnd();

        Assert.Equal("k-1", bench.Now.RecordingId);

        await bench.Begin("k-2");

        Assert.Equal("k-2", bench.Now.RecordingId);
        Assert.Equal(MoveStates.Copying, bench.Now.State);
    }

    [Fact]
    public async Task AskedAgainAfterItWasStoppedTheCopyStartsFromTheBeginning()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");
        bench.RunUntil(move => move.BytesCopied >= 8);
        await bench.Mover.StopTheCopyAsync().WaitAsync(Patience);

        MoveAnswer again = await bench.Begin("k-1");

        Assert.Equal(MoveStates.Copying, again.Move?.State);
        Assert.Equal(0, again.Move?.BytesCopied);
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task WhatAnEarlierCopyLeftBehindIsThrownAwayAndNotCarriedOnFrom()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        File.WriteAllBytes(Moving(bench.To, "k-1"), MoveBench.Bytes(20, seed: 99));

        await bench.Begin("k-1");
        bench.AwaitHeld();

        Assert.Equal(4, new FileInfo(Moving(bench.To, "k-1")).Length);
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task ARecordingAlreadyInPlaceWithTheSameContentIsCheckedAndNotCopiedAgain()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        bench.Holding("k-1", under: bench.To);

        MoveAnswer started = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.None, started.Refusal);
        Assert.Equal(MoveStates.Verifying, started.Move?.State);

        RecordingMoveDto placed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Placed, placed.State);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(written)), placed.Sha256);
        Assert.Equal(20, placed.BytesCopied);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
    }

    [Fact]
    public async Task AFileOfTheSameSizeButOtherContentInThePlaceIsLeftAloneAndTheMoveFails()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");
        byte[] other = MoveBench.Bytes(20, seed: 99);

        File.WriteAllBytes(Kept(bench.To, "k-1"), other);
        await bench.Begin("k-1");

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(MoveProblems.TargetHoldsAnotherFile, failed.Problem);
        Assert.Null(failed.Sha256);
        Assert.Equal(other, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task AFileOfAnotherSizeInThePlaceIsRefusedAtOnceAndNothingIsTouched()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        File.WriteAllBytes(Kept(bench.To, "k-1"), MoveBench.Bytes(19));

        MoveAnswer refused = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.TargetHoldsAnotherFile, refused.Refusal);
        Assert.Null(refused.Move);
        Assert.Empty(bench.Mover.Moves);
        Assert.Equal(19, new FileInfo(Kept(bench.To, "k-1")).Length);

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task ALinkWhereTheRecordingShouldBeIsNotCopied()
    {
        await using MoveBench bench = await MoveBench.Start();
        string outside = Path.Combine(bench.Disks.Root, "outside.bin");

        File.WriteAllBytes(outside, MoveBench.Bytes(20));
        File.CreateSymbolicLink(Kept(bench.From, "k-1"), outside);

        MoveAnswer refused = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.SourceMissing, refused.Refusal);
        Assert.Empty(Directory.GetFiles(bench.To, "*.ts"));
        Assert.Empty(bench.Mover.Moves);
    }

    [Fact]
    public async Task ALinkWhereTheRecordingWouldGoIsNotTakenForTheRecording()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");
        string outside = Path.Combine(bench.Disks.Root, "outside.bin");

        File.WriteAllBytes(outside, written);
        File.CreateSymbolicLink(Kept(bench.To, "k-1"), outside);

        MoveAnswer refused = await bench.Begin("k-1");
        SourceErasure kept = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.TargetHoldsAnotherFile, refused.Refusal);
        Assert.Equal(MoveRefusal.TargetNotInPlace, kept.Refusal);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
        Assert.NotNull(new FileInfo(Kept(bench.To, "k-1")).LinkTarget);
    }

    [Fact]
    public async Task APipeWhereTheRecordingShouldBeIsNotOpenedToBeCopied()
    {
        await using MoveBench bench = await MoveBench.Start();
        string pipe = Kept(bench.From, "k-1");

        OddEntries.Pipe(pipe);

        MoveAnswer refused = await bench.Begin("k-1");
        bool begun = bench.Mover.Moves.Count > 0;

        if (begun)
        {
            OddEntries.LetGoOfAReader(pipe);
        }

        Assert.Equal(MoveRefusal.SourceMissing, refused.Refusal);
        Assert.False(begun);
        Assert.Empty(Directory.GetFiles(bench.To, "*.ts"));
    }

    [Fact]
    public async Task APipeWhereTheRecordingWouldGoIsNotOpenedToBeComparedWithAnEmptyRecording()
    {
        await using MoveBench bench = await MoveBench.Start();
        string pipe = Kept(bench.To, "k-1");

        bench.Holding("k-1", bytes: 0);
        OddEntries.Pipe(pipe);

        MoveAnswer refused = await bench.Begin("k-1");
        SourceErasure kept = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);
        bool begun = bench.Mover.Moves.Count > 0;

        if (begun)
        {
            OddEntries.LetGoOfAReader(pipe);
        }

        Assert.Equal(MoveRefusal.TargetHoldsAnotherFile, refused.Refusal);
        Assert.False(begun);
        Assert.Equal(MoveRefusal.TargetNotInPlace, kept.Refusal);
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task AFolderWhereTheRecordingShouldBeIsNotARecordingToMove()
    {
        await using MoveBench bench = await MoveBench.Start();

        Directory.CreateDirectory(Kept(bench.From, "k-1"));

        MoveAnswer refused = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.SourceMissing, refused.Refusal);
        Assert.Empty(bench.Mover.Moves);
    }

    [Fact]
    public async Task ACopyIsWrittenAndPutInPlaceInTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        (string own, string other) = bench.Disks.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("shelf");

        File.WriteAllBytes(Moving(other, "k-1"), [1]);

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1")).Refusal);

        RecordingMoveDto ended = bench.RunToTheEnd();

        Assert.Equal([Moving(other, "k-1")], Directory.GetFileSystemEntries(other));
        Assert.Equal([1], File.ReadAllBytes(Moving(other, "k-1")));
        Assert.Equal(MoveStates.Placed, ended.State);
        Assert.Equal(written, File.ReadAllBytes(Kept(own, "k-1")));
        Assert.False(File.Exists(Moving(own, "k-1")));
    }

    [Fact]
    public async Task TheSourceOfAMoveIsRemovedFromTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1", under: bench.To);
        bench.Holding("k-1");

        (string own, string other) = bench.Disks.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("shelf");

        bench.Holding("k-1", under: other);

        SourceErasure erased = bench.Mover.EraseSource("k-1", MoveBench.Shelf, "primary");

        Assert.Equal(MoveRefusal.None, erased.Refusal);
        Assert.True(erased.FileRemoved);
        Assert.True(File.Exists(Kept(other, "k-1")));
        Assert.False(File.Exists(Kept(own, "k-1")));
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task WhatAMoveLeftBehindIsRemovedFromTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        (string Own, string Other) folders = (string.Empty, string.Empty);

        await using MoveBench bench = await MoveBench.Start(
            onceTheDisksWereLookedAt: looked =>
            {
                looked.Holding("k-1");
                File.WriteAllBytes(Moving(looked.To, "k-1"), [1, 2]);
                folders = looked.Disks.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("shelf");
                File.WriteAllBytes(Moving(folders.Other, "k-1"), [9]);
            }
        );

        Assert.Equal([9], File.ReadAllBytes(Moving(folders.Other, "k-1")));
        Assert.False(File.Exists(Moving(folders.Own, "k-1")));
    }

    [Fact]
    public async Task WhatIsOpenedToBeCopiedIsNeverAPipeNorWhatALinkPointsAt()
    {
        await using MoveBench bench = await MoveBench.Start();
        string pipe = Kept(bench.From, "k-pipe");
        string link = Kept(bench.From, "k-link");
        string real = Kept(bench.From, "k-real");
        var files = new MoveFiles();

        OddEntries.Pipe(pipe);
        File.WriteAllBytes(real, [1, 2, 3]);
        File.CreateSymbolicLink(link, real);

        Exception? onAPipe = await OddEntries.WithoutWaitingOn(pipe, () => Record.Exception(() => files.OpenToRead(pipe)));

        Assert.IsType<IOException>(onAPipe);
        Assert.IsType<IOException>(Record.Exception(() => files.OpenToRead(link)));
        Assert.Throws<FileNotFoundException>(() => files.OpenToRead(Kept(bench.From, "k-none")));

        using FileStream opened = files.OpenToRead(real);

        Assert.Equal(3, opened.Length);
    }

    [Fact]
    public async Task TheCopyOfAMoveIsNeverWrittenThroughWhatAlreadyStandsUnderItsName()
    {
        await using MoveBench bench = await MoveBench.Start();
        string outside = Path.Combine(bench.Disks.Root, "outside.bin");
        string link = Moving(bench.To, "k-1");
        string already = Moving(bench.To, "k-2");
        var files = new MoveFiles();

        File.WriteAllBytes(outside, [9, 9, 9]);
        File.WriteAllBytes(already, [8, 8]);
        File.CreateSymbolicLink(link, outside);

        Assert.IsType<IOException>(Record.Exception(() => files.OpenToWrite(link)));
        Assert.IsType<IOException>(Record.Exception(() => files.OpenToWrite(already)));
        Assert.Equal([9, 9, 9], File.ReadAllBytes(outside));
        Assert.Equal([8, 8], File.ReadAllBytes(already));
    }

    [Fact]
    public async Task ALinkLeftUnderTheNameOfTheCopyIsRemovedAndWhatItPointsAtIsNotWrittenOver()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");
        string outside = Path.Combine(bench.Disks.Root, "outside.bin");

        File.WriteAllBytes(outside, [9, 9, 9]);
        File.CreateSymbolicLink(Moving(bench.To, "k-1"), outside);

        await bench.Begin("k-1");

        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal([9, 9, 9], File.ReadAllBytes(outside));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Null(new FileInfo(Kept(bench.To, "k-1")).LinkTarget);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoOutputRootsThatReachOneFolderHaveNothingToMoveBetweenThem(bool throughALink)
    {
        await using MoveBench bench = await MoveBench.Start(
            arrange: disks => disks.AnotherNameForTheRecordings("alias", throughALink)
        );
        byte[] written = bench.Holding("k-1");

        MoveAnswer refused = await bench.Begin("k-1", to: "alias");

        Assert.Equal(MoveRefusal.Rejected, refused.Refusal);
        Assert.Null(refused.Move);
        Assert.Empty(bench.Mover.Moves);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOneFileOfARecordingIsNotRemovedAsTheSourceOfAMoveBetweenTwoNamesOfOneFolder(
        bool throughALink
    )
    {
        await using MoveBench bench = await MoveBench.Start(
            arrange: disks => disks.AnotherNameForTheRecordings("alias", throughALink)
        );
        byte[] written = bench.Holding("k-1");

        SourceErasure refused = bench.Mover.EraseSource("k-1", "primary", "alias");

        Assert.Equal(MoveRefusal.Rejected, refused.Refusal);
        Assert.False(refused.FileRemoved);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task ARecordingLinkedUnderBothOutputRootsKeepsBothOfItsNames()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        File.CreateHardLink(Kept(bench.To, "k-1"), Kept(bench.From, "k-1"));

        MoveAnswer refused = await bench.Begin("k-1");
        SourceErasure kept = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.Rejected, refused.Refusal);
        Assert.Equal(MoveRefusal.Rejected, kept.Refusal);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task ARecordingWithNoFileWhereItIsSaidToBeIsMissing()
    {
        await using MoveBench bench = await MoveBench.Start();

        Assert.Equal(MoveRefusal.SourceMissing, (await bench.Begin("k-1")).Refusal);
    }

    [Theory]
    [InlineData("k-1", "nowhere", MoveBench.Shelf, MoveRefusal.UnknownOutputRoot)]
    [InlineData("k-1", "primary", "nowhere", MoveRefusal.UnknownOutputRoot)]
    [InlineData("k-1", "primary", "shelf", MoveRefusal.UnknownOutputRoot)]
    [InlineData("k-1", "primary", "primary", MoveRefusal.Rejected)]
    [InlineData("", "primary", MoveBench.Shelf, MoveRefusal.Rejected)]
    [InlineData("../k-1", "primary", MoveBench.Shelf, MoveRefusal.Rejected)]
    [InlineData(".carina-moving.k-1", "primary", MoveBench.Shelf, MoveRefusal.Rejected)]
    public async Task ARequestThatNamesNoRecordingOrNoPlaceIsRefused(
        string recordingId,
        string from,
        string to,
        MoveRefusal refusal
    )
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");

        MoveAnswer refused = await bench.Begin(recordingId, from, to);

        Assert.Equal(refusal, refused.Refusal);
        Assert.NotEmpty(refused.Detail);
        Assert.Empty(bench.Mover.Moves);
    }

    [Fact]
    public async Task ARequestWithNothingInItIsRefused()
    {
        await using MoveBench bench = await MoveBench.Start();

        Assert.Equal(MoveRefusal.Rejected, (await bench.Mover.BeginAsync(null).WaitAsync(Patience)).Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlaceWhoseFolderHasGoneIsOutOfReach(bool theSource)
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1", under: bench.Third);
        Directory.Delete(theSource ? bench.Third : bench.To, recursive: true);

        MoveAnswer refused = await bench.Begin("k-1", from: MoveBench.Spare, to: MoveBench.Shelf);

        Assert.Equal(MoveRefusal.RootOutOfReach, refused.Refusal);
    }

    [Fact]
    public async Task ARecordingThatIsBeingWrittenOrThrownAwayIsNotMoved()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");

        using (bench.Sessions.ClaimForErasure("k-1"))
        {
            Assert.Equal(MoveRefusal.BeingWritten, (await bench.Begin("k-1")).Refusal);
        }

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1")).Refusal);
    }

    [Theory]
    [InlineData("primary")]
    [InlineData(MoveBench.Shelf)]
    public async Task NothingIsCopiedFromOrToADiskAProgrammeIsBeingRecordedOn(string recordingOn)
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");

        TunerSession recording = await bench.Recording("on-air", recordingOn, "other-1");

        MoveAnswer refused = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.DiskIsRecording, refused.Refusal);
        Assert.Empty(bench.Mover.Moves);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));

        MoveBench.End(recording);

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1")).Refusal);
    }

    [Fact]
    public async Task ARecordingOnAThirdDiskHoldsUpNoCopy()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");

        TunerSession recording = await bench.Recording("on-air", MoveBench.Spare, "other-1");

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1")).Refusal);
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);

        MoveBench.End(recording);
    }

    [Theory]
    [InlineData("primary")]
    [InlineData(MoveBench.Shelf)]
    public async Task ACopyStopsByItselfWhenARecordingIsAskedForOnOneOfItsTwoDisks(string recordingOn)
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");
        bench.AwaitHeld();

        TunerSession recording = await bench.Recording("on-air", recordingOn, "other-1");

        Eventually(() => bench.Now.State is MoveStates.Stopped, "The copy went on beside the recording.");
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        MoveBench.End(recording);
    }

    [Fact]
    public async Task ACopyGoesOnWhenARecordingIsAskedForOnAThirdDisk()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.AwaitHeld();

        TunerSession recording = await bench.Recording("on-air", MoveBench.Spare, "other-1");

        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);

        MoveBench.End(recording);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NothingIsMovedFromOrToAPlaceThatIsOverdueWithItsRoomAndThePlaceIsNotAsked(bool theSource)
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");
        string silent = theSource ? bench.From : bench.To;

        bench.Disks.Room.Hold(silent);

        Task<IReadOnlyList<StorageRootDto>> measuring = bench.Places.StorageAsync();

        bench.Disks.LetTheLimitPass(bench.Places, measuring, RecordingDisks.StorageWait);
        await measuring.WaitAsync(Patience);

        MoveAnswer refused = await bench.Begin("k-1");
        SourceErasure kept = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        bench.Disks.Room.Release(silent);

        Assert.Equal(MoveRefusal.RootOutOfReach, refused.Refusal);
        Assert.Equal(MoveRefusal.RootOutOfReach, kept.Refusal);
        Assert.Empty(bench.Mover.Moves);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task AMoveWhoseDiskDoesNotAnswerIsGivenUpAfterEightSecondsAndStartsNothingWhenTheDiskComesBack()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Holding("k-2");
        bench.Disks.Room.Hold(bench.To);

        MoveAnswer silent = await bench.GivenUpOn(bench.Mover.BeginAsync(MoveBench.Asking("k-1")));
        MoveAnswer behind = await bench.GivenUpOn(
            bench.Mover.BeginAsync(MoveBench.Asking("k-2", to: MoveBench.Spare))
        );

        bench.Disks.Room.Release(bench.To);

        MoveAnswer afterwards = await bench.Begin("k-2", to: MoveBench.Spare);

        Assert.Equal(MoveRefusal.RootOutOfReach, silent.Refusal);
        Assert.Equal(MoveRefusal.MoveUnderWay, behind.Refusal);
        Assert.Equal(MoveRefusal.None, afterwards.Refusal);
        Assert.Equal("k-2", bench.Now.RecordingId);
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.False(File.Exists(Moving(bench.To, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task APlaceThatDoesNotAnswerWhenTheDriverStartsHoldsUpNoMoveBetweenTheOthers()
    {
        var files = new WatchedMoveFiles();

        files.HoldLookingThrough(Path.DirectorySeparatorChar + "spare" + Path.DirectorySeparatorChar);

        await using MoveBench bench = await MoveBench.Start(files: files, untilEveryPlaceIsSwept: false);
        byte[] written = bench.Holding("k-1");

        bench.Holding("k-2");

        MoveAnswer started = await bench.Begin("k-1");
        RecordingMoveDto placed = bench.RunToTheEnd();
        MoveAnswer silent = await bench.GivenUpOn(
            bench.Mover.BeginAsync(MoveBench.Asking("k-2", to: MoveBench.Spare))
        );

        files.ReleaseLookingThrough();
        await bench.Mover.Swept.WaitAsync(Patience);

        Assert.Equal(MoveRefusal.None, started.Refusal);
        Assert.Equal(MoveStates.Placed, placed.State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Equal(MoveRefusal.RootOutOfReach, silent.Refusal);
        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-2", to: MoveBench.Spare)).Refusal);
    }

    [Fact]
    public async Task ACopyThatDoesNotLetGoOfItsDiskInEightSecondsIsAnsweredAsOutOfReachAndStopsOnceTheDiskAnswers()
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);

        bench.Holding("k-1");
        files.HoldWriting();
        await bench.Begin("k-1");
        Eventually(() => files.WritesHeld > 0, "The copy never wrote.");

        Task<MoveStop> stopping = bench.Mover.StopTheCopyAsync();

        bench.Clock.AwaitSomethingWaitingOnTheClock(Patience);
        bench.Clock.Advance(RecordingMover.DiskWait - TimeSpan.FromMilliseconds(1));

        Assert.False(stopping.IsCompleted, "The answer came before the eight seconds a disk is waited for.");

        bench.Clock.Advance(TimeSpan.FromMilliseconds(1));

        MoveStop silent = await stopping.WaitAsync(Patience);

        files.ReleaseWriting();

        MoveStop stopped = await bench.Mover.StopTheCopyAsync().WaitAsync(Patience);

        Assert.Equal(MoveRefusal.RootOutOfReach, silent.Refusal);
        Assert.Equal(MoveStates.Copying, Assert.Single(silent.Moves).State);
        Assert.Equal(MoveRefusal.None, stopped.Refusal);
        Assert.Equal(MoveStates.Stopped, Assert.Single(stopped.Moves).State);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
    }

    [Fact]
    public async Task ARecordingThatWouldNotFitIsNotStarted()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Disks.Room.Answer(bench.To, new RoomReading(19, 4096, false));

        MoveAnswer refused = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.NoRoomLeft, refused.Refusal);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));

        bench.Disks.Room.Answer(bench.To, new RoomReading(20, 4096, false));

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1")).Refusal);
    }

    [Fact]
    public async Task ADiskThatRunsOutOfRoomDuringTheCopyFailsTheMoveForThatReason()
    {
        using FileStream full = new("/dev/full", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
        IOException outOfRoom = Assert.Throws<IOException>(() => full.Write([1]));
        var files = new WatchedMoveFiles { FailsOnWriting = outOfRoom };

        await using MoveBench bench = await MoveBench.Start(files: files);
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(MoveProblems.NoRoomLeft, failed.Problem);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Theory]
    [InlineData(28)]
    [InlineData(122)]
    public async Task ADiskThatRefusesAWriteForWantOfRoomOrOfQuotaFailsTheMoveAsOutOfRoom(int error)
    {
        var files = new WatchedMoveFiles { FailsOnWriting = new IOException("No room is left for this write.", error) };

        await using MoveBench bench = await MoveBench.Start(files: files);

        bench.Holding("k-1");
        await bench.Begin("k-1");

        Assert.Equal(MoveProblems.NoRoomLeft, bench.RunToTheEnd().Problem);
        Assert.True(RecordingMover.IsOutOfRoom(new IOException("No room is left for this write.", error)));
        Assert.False(RecordingMover.IsOutOfRoom(new IOException("Input/output error", 5)));
    }

    [Fact]
    public async Task ACopyThatFailsWhileBothPlacesAreStillThereFailsForAReasonOfItsOwnAndNotAsADiskThatHasGone()
    {
        var files = new WatchedMoveFiles { FailsOnWriting = new IOException("Input/output error") };

        await using MoveBench bench = await MoveBench.Start(files: files);
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(MoveProblems.CopyFailed, failed.Problem);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACopyThatFailsBecauseOneOfItsTwoPlacesHasGoneFailsTheMoveAsOutOfReach(bool theSource)
    {
        var files = new WatchedMoveFiles { FailsOnWriting = new IOException("Input/output error") };

        await using MoveBench bench = await MoveBench.Start(files: files);

        bench.Holding("k-1");
        files.JustBeforeWritingFails = theSource
            ? () => File.Delete(Kept(bench.From, "k-1"))
            : () => Directory.Delete(bench.To, recursive: true);

        await bench.Begin("k-1");

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, failed.Problem);

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task ACopyThatDoesNotReadBackAsItWasWrittenIsThrownAway()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        await bench.Begin("k-1");
        bench.RunUntil(move => move.State is MoveStates.Verifying);
        bench.AwaitHeld();

        using (FileStream spoiling = new(Moving(bench.To, "k-1"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            spoiling.Seek(-1, SeekOrigin.End);
            spoiling.WriteByte((byte)(written[^1] ^ 0xFF));
        }

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(MoveProblems.Mismatch, failed.Problem);
        Assert.Null(failed.Sha256);
        Assert.False(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task AskedAgainForARecordingAlreadyPutInPlaceTheAnswerIsTheSameAndNothingIsRead()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");

        RecordingMoveDto placed = bench.RunToTheEnd();
        MoveAnswer again = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.None, again.Refusal);
        Assert.Equal(placed, again.Move);
    }

    [Fact]
    public async Task WhatACopyLeftBehindBeforeTheDriverStartedIsRemovedFromEveryPlaceWhenItStarts()
    {
        using var disks = new DiskBench();
        string shelf = disks.Marked("shelf", MoveBench.Shelf);
        string unmarked = disks.Disk("unused");

        File.WriteAllBytes(Kept(shelf, "k-1"), [1, 2]);
        File.WriteAllBytes(Moving(disks.Recordings, "k-1"), [1]);
        File.WriteAllBytes(Kept(disks.Recordings, "k-2"), [1, 2]);
        File.WriteAllBytes(Moving(shelf, "k-2"), [1]);
        File.WriteAllBytes(Kept(shelf, "k-3"), [1]);
        File.WriteAllBytes(Moving(unmarked, "k-4"), [1]);

        await using (DriverUnderTest driver = await disks.Driver())
        {
            await driver.Service<RecordingMover>().Swept.WaitAsync(Patience);
        }

        Assert.False(File.Exists(Moving(disks.Recordings, "k-1")));
        Assert.False(File.Exists(Moving(shelf, "k-2")));
        Assert.True(File.Exists(Kept(shelf, "k-1")));
        Assert.True(File.Exists(Kept(disks.Recordings, "k-2")));
        Assert.True(File.Exists(Kept(shelf, "k-3")));
        Assert.True(File.Exists(Path.Combine(shelf, ".carina-disk")));
        Assert.True(File.Exists(Moving(unmarked, "k-4")));
    }

    [Fact]
    public async Task WhatACopyLeftBehindIsKeptWhenNoPlaceHoldsThatRecordingUnderItsOwnName()
    {
        using var disks = new DiskBench();
        string shelf = disks.Marked("shelf", MoveBench.Shelf);

        File.WriteAllBytes(Moving(shelf, "k-1"), [1, 2, 3]);
        File.WriteAllBytes(Moving(disks.Recordings, "k-2"), [4, 5]);
        File.WriteAllBytes(Kept(disks.Recordings, "k-3"), [6]);

        await using (DriverUnderTest driver = await disks.Driver())
        {
            await driver.Service<RecordingMover>().Swept.WaitAsync(Patience);
        }

        Assert.Equal([1, 2, 3], File.ReadAllBytes(Moving(shelf, "k-1")));
        Assert.Equal([4, 5], File.ReadAllBytes(Moving(disks.Recordings, "k-2")));
    }

    [Fact]
    public async Task WhatACopyOfAnotherRecordingLeftBehindIsRemovedBeforeTheNextCopyToThatDisk()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        bench.Holding("k-7");
        File.WriteAllBytes(Moving(bench.To, "k-7"), MoveBench.Bytes(12));
        File.WriteAllBytes(Moving(bench.To, "k-8"), MoveBench.Bytes(12));
        File.WriteAllBytes(Moving(bench.From, "k-7"), MoveBench.Bytes(12));

        await bench.Begin("k-1");

        Assert.False(File.Exists(Moving(bench.To, "k-7")));
        Assert.True(File.Exists(Moving(bench.To, "k-8")));
        Assert.True(File.Exists(Moving(bench.From, "k-7")));
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.True(File.Exists(Moving(bench.To, "k-8")));
    }

    [Fact]
    public async Task AFileWhoseNameStopsWhereTheNameOfACopyGoesOnIsNoLeftoverAndHoldsUpNoMove()
    {
        await using MoveBench bench = await MoveBench.Start(
            arrange: disks => File.WriteAllBytes(Path.Combine(disks.Recordings, ".carina-moving"), [1]),
            onceTheDisksWereLookedAt: looked => File.WriteAllBytes(Path.Combine(looked.To, ".carina-moving"), [2])
        );
        byte[] written = bench.Holding("k-1");

        MoveAnswer begun = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.None, begun.Refusal);
        Assert.Equal(MoveStates.Placed, bench.RunToTheEnd().State);
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(bench.From, ".carina-moving")));
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(bench.To, ".carina-moving")));
    }

    [Fact]
    public async Task WhenTheDriverStopsACopyUnderWayIsStoppedAndRemoved()
    {
        MoveBench bench = await MoveBench.Start();

        try
        {
            bench.Holding("k-1");
            await bench.Begin("k-1");
            bench.AwaitHeld();

            await bench.Mover.StopAsync(CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(MoveStates.Stopped, bench.Now.State);
            Assert.False(File.Exists(Moving(bench.To, "k-1")));
        }
        finally
        {
            await bench.DisposeAsync();
        }
    }

    [Fact]
    public async Task TheSourceIsRemovedOnceTheSameSizedFileIsInPlace()
    {
        await using MoveBench bench = await MoveBench.Start();
        byte[] written = bench.Holding("k-1");

        bench.Holding("k-1", under: bench.To);

        SourceErasure erased = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.None, erased.Refusal);
        Assert.True(erased.FileRemoved);
        Assert.False(File.Exists(Kept(bench.From, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.To, "k-1")));
    }

    [Fact]
    public async Task ASourceThatIsAlreadyGoneIsAnsweredAsNotRemovedEvenWhenItsPlaceIsNowEmpty()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1", under: bench.To);

        Assert.Empty(Directory.GetFileSystemEntries(bench.From));

        SourceErasure erased = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.None, erased.Refusal);
        Assert.False(erased.FileRemoved);
    }

    [Fact]
    public async Task TheLastRecordingOfADeclaredRootCanBeMovedAwayAndItsSourceRemoved()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.RunToTheEnd();

        Assert.True(bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf).FileRemoved);
        Assert.Empty(Directory.GetFileSystemEntries(bench.From));
        Assert.False(bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf).FileRemoved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(19)]
    [InlineData(21)]
    public async Task TheSourceStaysWhenTheFileInPlaceIsMissingOrOfAnotherSize(int? inPlace)
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");

        if (inPlace is { } bytes)
        {
            bench.Holding("k-1", bytes, under: bench.To);
        }

        SourceErasure refused = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.TargetNotInPlace, refused.Refusal);
        Assert.False(refused.FileRemoved);
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSourceStaysWhileEitherPlaceIsOutOfReach(bool theSource)
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1", under: bench.Third);
        bench.Holding("k-1", under: bench.To);
        Directory.Move(theSource ? bench.Third : bench.To, Path.Combine(bench.Disks.Root, "unplugged"));

        SourceErasure refused = bench.Mover.EraseSource("k-1", MoveBench.Spare, MoveBench.Shelf);

        Assert.Equal(MoveRefusal.RootOutOfReach, refused.Refusal);
        Assert.False(refused.FileRemoved);
    }

    [Theory]
    [InlineData("k-1", "nowhere", MoveBench.Shelf, MoveRefusal.UnknownOutputRoot)]
    [InlineData("k-1", "primary", "nowhere", MoveRefusal.UnknownOutputRoot)]
    [InlineData("k-1", "primary", "primary", MoveRefusal.Rejected)]
    [InlineData("../k-1", "primary", MoveBench.Shelf, MoveRefusal.Rejected)]
    [InlineData(null, "primary", MoveBench.Shelf, MoveRefusal.Rejected)]
    [InlineData("k-1", null, MoveBench.Shelf, MoveRefusal.UnknownOutputRoot)]
    public async Task ASourceThatNamesNoRecordingOrNoPlaceIsNotRemoved(
        string? recordingId,
        string? from,
        string? to,
        MoveRefusal refusal
    )
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Holding("k-1", under: bench.To);

        Assert.Equal(refusal, bench.Mover.EraseSource(recordingId, from, to).Refusal);
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task ASourceThatWillNotComeOffTheDiskIsReportedAndLeftWhereItIs()
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);

        bench.Holding("k-1");
        bench.Holding("k-1", under: bench.To);
        files.FailsOnRemoving = new IOException("Device or resource busy");

        SourceErasure refused = bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf);

        Assert.Equal(MoveRefusal.FileLeftBehind, refused.Refusal);
        Assert.False(refused.FileRemoved);
        Assert.DoesNotContain(bench.From, refused.Detail, StringComparison.Ordinal);
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task AskedAgainAfterTheSourceChangedTheRecordingIsNotSaidToBeInPlace()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        await bench.Begin("k-1");
        bench.RunToTheEnd();
        bench.Holding("k-1", bytes: 24);

        MoveAnswer again = await bench.Begin("k-1");

        Assert.Equal(MoveRefusal.TargetHoldsAnotherFile, again.Refusal);
        Assert.Equal(20, new FileInfo(Kept(bench.To, "k-1")).Length);
    }

    private static string[] Named(MoveBench bench, string name) =>
    [
        .. Directory
            .EnumerateFiles(bench.Disks.Root, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) == name)
            .Order(StringComparer.Ordinal),
    ];

    [Theory]
    [InlineData(true, DiskChange.AnotherName)]
    [InlineData(true, DiskChange.NoMark)]
    [InlineData(true, DiskChange.ALinkToAFolderWithTheSameMark)]
    [InlineData(false, DiskChange.AnotherName)]
    [InlineData(false, DiskChange.NoMark)]
    [InlineData(false, DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task NothingIsMovedFromOrToADiskThatWasChangedSinceTheDriverLastLookedAtIt(
        bool theSource,
        DiskChange change
    )
    {
        await using MoveBench bench = await MoveBench.Start();
        string from = theSource ? MoveBench.Shelf : MoveBench.Spare;
        string to = theSource ? MoveBench.Spare : MoveBench.Shelf;
        string source = theSource ? bench.To : bench.Third;
        string target = theSource ? bench.Third : bench.To;

        bench.Holding("k-1", under: source);
        File.WriteAllBytes(Moving(target, "k-1"), [1]);
        bench.Disks.ChangeTheDiskIn("shelf", change);

        string[] kept = Named(bench, "k-1.ts");
        string[] leftBehind = Named(bench, ".carina-moving.k-1.ts");

        MoveAnswer refused = await bench.Begin("k-1", from, to);

        Assert.Equal(MoveRefusal.RootOutOfReach, refused.Refusal);
        Assert.Null(refused.Move);
        Assert.Empty(bench.Mover.Moves);
        Assert.Equal(kept, Named(bench, "k-1.ts"));
        Assert.Equal(leftBehind, Named(bench, ".carina-moving.k-1.ts"));
        Assert.Single(kept);
        Assert.Single(leftBehind);

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Fact]
    public async Task ACopyIsNotLeftBehindWhenTheDiskItWasReadFromIsFoundChangedOnceItWasReadBack()
    {
        MoveBench? going = null;
        var files = new ChangingBeforeTheReadBack(() => going!.Disks.ChangeTheDiskIn("spare", DiskChange.AnotherName));

        await using MoveBench bench = await MoveBench.Start(files: files);

        going = bench;

        byte[] written = bench.Holding("k-1", under: bench.Third);

        Assert.Equal(MoveRefusal.None, (await bench.Begin("k-1", MoveBench.Spare, MoveBench.Shelf)).Refusal);

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, failed.Problem);
        Assert.Empty(Directory.GetFiles(bench.To, ".carina-moving.*"));
        Assert.False(File.Exists(Kept(bench.To, "k-1")));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.Third, "k-1")));
    }

    private sealed class ChangingBeforeTheReadBack(Action change) : IMoveFiles
    {
        private readonly MoveFiles files = new();

        private int changed;

        public FileStream OpenToRead(string path)
        {
            bool readsTheCopyBack = Path.GetFileName(path).StartsWith(MovingFile.Prefix, StringComparison.Ordinal);

            if (readsTheCopyBack && Interlocked.Exchange(ref changed, 1) is 0)
            {
                change();
            }

            return files.OpenToRead(path);
        }

        public FileStream OpenToWrite(string path) => files.OpenToWrite(path);

        public void Remove(string path) => files.Remove(path);

        public IEnumerable<string> LeftBehind(string directory) => files.LeftBehind(directory);
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task ACopyDoesNotBeginOnADiskThatWasChangedJustBeforeItsFirstByte(DiskChange change)
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);
        byte[] written = bench.Holding("k-1");

        files.HoldLookingThrough("shelf");

        Task<MoveAnswer> asked = bench.Mover.BeginAsync(MoveBench.Asking("k-1"));

        Eventually(() => files.LooksHeld > 0, "The move never came to look through the disk it copies to.");
        bench.Disks.ChangeTheDiskIn("shelf", change);
        files.ReleaseLookingThrough();

        Assert.Equal(MoveRefusal.None, (await asked.WaitAsync(Patience)).Refusal);

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, failed.Problem);
        Assert.Equal(0, failed.BytesCopied);
        Assert.Empty(Named(bench, ".carina-moving.k-1.ts"));
        Assert.Equal([Kept(bench.From, "k-1")], Named(bench, "k-1.ts"));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task ACopyIsNeitherPutInPlaceNorRemovedOnADiskThatWasChangedWhileItWasWritten(DiskChange change)
    {
        var files = new WatchedMoveFiles();

        await using MoveBench bench = await MoveBench.Start(files: files);
        byte[] written = bench.Holding("k-1");

        files.HoldWriting();
        await bench.Begin("k-1");
        Eventually(() => files.WritesHeld > 0, "The copy never came to its first write.");
        bench.Disks.ChangeTheDiskIn("shelf", change);
        files.ReleaseWriting();

        RecordingMoveDto failed = bench.RunToTheEnd();

        Assert.Equal(MoveStates.Failed, failed.State);
        Assert.Equal(SessionRefusalTitles.OutputUnavailable, failed.Problem);
        Assert.Null(failed.Sha256);
        Assert.Equal([Kept(bench.From, "k-1")], Named(bench, "k-1.ts"));
        Assert.Single(Named(bench, ".carina-moving.k-1.ts"));
        Assert.Equal(written, File.ReadAllBytes(Kept(bench.From, "k-1")));

        using IDisposable? free = bench.Sessions.ClaimForErasure("k-1");

        Assert.NotNull(free);
    }

    [Theory]
    [InlineData(true, DiskChange.AnotherName)]
    [InlineData(true, DiskChange.NoMark)]
    [InlineData(true, DiskChange.ALinkToAFolderWithTheSameMark)]
    [InlineData(false, DiskChange.AnotherName)]
    [InlineData(false, DiskChange.NoMark)]
    [InlineData(false, DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task TheSourceStaysWhenEitherDiskWasChangedSinceTheDriverLastLookedAtIt(
        bool theSource,
        DiskChange change
    )
    {
        await using MoveBench bench = await MoveBench.Start();
        string from = theSource ? MoveBench.Shelf : MoveBench.Spare;
        string to = theSource ? MoveBench.Spare : MoveBench.Shelf;

        bench.Holding("k-1", under: bench.To);
        bench.Holding("k-1", under: bench.Third);
        bench.Disks.ChangeTheDiskIn("shelf", change);

        string[] kept = Named(bench, "k-1.ts");

        SourceErasure refused = bench.Mover.EraseSource("k-1", from, to);

        Assert.Equal(MoveRefusal.RootOutOfReach, refused.Refusal);
        Assert.False(refused.FileRemoved);
        Assert.Equal(2, kept.Length);
        Assert.Equal(kept, Named(bench, "k-1.ts"));
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task WhatACopyLeftBehindStaysOnADiskThatWasChangedBeforeItWasLookedThrough(DiskChange change)
    {
        await using MoveBench bench = await MoveBench.Start(
            onceTheDisksWereLookedAt: looked =>
            {
                looked.Holding("k-1");
                looked.Disks.ChangeTheDiskIn("shelf", change);
                File.WriteAllBytes(Moving(looked.To, "k-1"), [1]);
                File.WriteAllBytes(Moving(looked.Third, "k-1"), [1]);
            }
        );

        Assert.True(File.Exists(Moving(bench.To, "k-1")));
        Assert.False(File.Exists(Moving(bench.Third, "k-1")));
        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }

    [Fact]
    public async Task ARecordingThatOnlyAChangedDiskHoldsDoesNotCountAsHeldWhenALeftoverIsThrownAway()
    {
        await using MoveBench bench = await MoveBench.Start(
            onceTheDisksWereLookedAt: looked =>
            {
                looked.Holding("k-1", under: looked.To);
                File.WriteAllBytes(Moving(looked.Third, "k-1"), [1, 2]);
                looked.Disks.ChangeTheDiskIn("shelf", DiskChange.AnotherName);
            }
        );

        Assert.Equal([1, 2], File.ReadAllBytes(Moving(bench.Third, "k-1")));
    }

    [Fact]
    public async Task TheSourceOfARecordingSomethingElseHoldsIsNotRemoved()
    {
        await using MoveBench bench = await MoveBench.Start();

        bench.Holding("k-1");
        bench.Holding("k-1", under: bench.To);

        using (bench.Sessions.ClaimForErasure("k-1"))
        {
            Assert.Equal(MoveRefusal.BeingWritten, bench.Mover.EraseSource("k-1", "primary", MoveBench.Shelf).Refusal);
        }

        Assert.True(File.Exists(Kept(bench.From, "k-1")));
    }
}
