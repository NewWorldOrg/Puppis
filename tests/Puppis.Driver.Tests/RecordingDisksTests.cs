using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Disks;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class RecordingDisksTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Soon() => new CancellationTokenSource(Patience).Token;

    private static string MarkOn(string disk) => Path.Combine(disk, "carina", ".carina-disk");

    [Fact]
    public void PreparingADiskWritesItsMarkAndAnswersTheNameInIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskPreparation prepared = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.None, prepared.Refusal);
        Assert.StartsWith("alpha-", prepared.Name, StringComparison.Ordinal);
        Assert.Equal(prepared.Name + "\n", File.ReadAllText(MarkOn(disk)));
    }

    [Fact]
    public void PreparingADiskTwiceAnswersTheSameNameAndWritesNothingTheSecondTime()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        string? first = disks.Prepare("alpha").Name;
        DateTime written = File.GetLastWriteTimeUtc(MarkOn(disk));
        string? second = disks.Prepare("alpha").Name;
        string? afterARestart = bench.Disks().Prepare("alpha").Name;

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Equal(first, afterARestart);
        Assert.Equal(written, File.GetLastWriteTimeUtc(MarkOn(disk)));
        Assert.Equal([".carina-disk"], Directory.GetFileSystemEntries(Path.Combine(disk, "carina")).Select(Path.GetFileName));
    }

    [Fact]
    public void PreparingCarriesOnFromAFolderAnEarlierAttemptLeftBehind()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));

        DiskPreparation prepared = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.None, prepared.Refusal);
        Assert.Equal(DiskMark.Named(prepared.Name!), DiskMarker.Read(disk));
    }

    [Fact]
    public void AFolderThatIsNotAMountedDiskIsNotOneToPrepare()
    {
        using var bench = new DiskBench();
        string plain = bench.PlainFolder("alpha");

        DiskPreparation refused = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.UnknownDisk, refused.Refusal);
        Assert.Null(refused.Name);
        Assert.Empty(Directory.GetFileSystemEntries(plain));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../recordings")]
    [InlineData("alpha/carina")]
    public void AFolderNameThatIsNoneOfTheDisksFoundIsUnknown(string folder)
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        Assert.Equal(DiskPreparationRefusal.UnknownDisk, bench.Disks().Prepare(folder).Refusal);
    }

    [Fact]
    public void ADiskThatCannotBeUsedIsNotMarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha", filesystem: "vfat");

        DiskPreparation refused = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.FilesUpTo4GB, refused.Problem);
        Assert.Empty(Directory.GetFileSystemEntries(disk));
    }

    [Fact]
    public void ADiskWhoseFolderAlreadyHoldsOtherFilesIsNotMarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllBytes(Path.Combine(disk, "carina", "somebody-elses"), [0x47]);

        DiskPreparation refused = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.FolderTaken, refused.Problem);
        Assert.False(File.Exists(MarkOn(disk)));
    }

    [Fact]
    public void ADiskTheMarkCannotBeWrittenOnSaysItCouldNotBeWritten()
    {
        using var bench = new DiskBench();
        string notADirectory = Path.Combine(bench.Folder, "alpha");

        File.WriteAllBytes(notADirectory, [0x47]);
        bench.Table.Mount(notADirectory);

        DiskPreparation refused = bench.Disks().Prepare("alpha");

        Assert.Equal(DiskPreparationRefusal.NotWritable, refused.Refusal);
        Assert.Null(refused.Name);
    }

    [Fact]
    public void APreparedDiskIsAPlaceItsNameLeadsTo()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        string name = disks.Prepare("alpha").Name!;

        Assert.True(disks.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(disk, "carina"), directory);
        Assert.True(disks.TryResolve("primary", out string? declared));
        Assert.Equal(bench.Recordings, declared);
    }

    [Theory]
    [InlineData("alpha")]
    [InlineData("")]
    [InlineData(null)]
    public void NeitherTheFolderNameNorNothingLeadsToADisk(string? name)
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();

        disks.Prepare("alpha");

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public void ADriverThatStartsAfterwardsKnowsTheDiskOnceItHasLooked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string name = bench.Disks().Prepare("alpha").Name!;
        RecordingDisks later = bench.Disks();

        Assert.False(later.TryResolve(name, out _));

        later.Look();

        Assert.True(later.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(disk, "carina"), directory);
    }

    [Fact]
    public void TheMarkIsWhatNamesADiskSoItKeepsItsNameUnderAnotherFolder()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();
        string name = disks.Prepare("alpha").Name!;
        string moved = Path.Combine(bench.Folder, "beta");

        bench.Unplug("alpha");
        Directory.Move(disk, moved);
        bench.Table.Mount(moved);
        disks.Look();

        Assert.True(disks.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(moved, "carina"), directory);
    }

    [Fact]
    public void ADiskThatIsNoLongerMountedIsForgottenAtTheNextLook()
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();
        string name = disks.Prepare("alpha").Name!;

        bench.Unplug("alpha");
        disks.Look();

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public void ADiskWhoseMarkHasGoneIsForgottenAtTheNextLook()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();
        string name = disks.Prepare("alpha").Name!;

        File.Delete(MarkOn(disk));
        disks.Look();

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public void TwoDisksCarryingOneNameLeadNowhere()
    {
        using var bench = new DiskBench();
        string first = bench.Disk("alpha");
        string second = bench.Disk("beta");

        DiskMarker.Write(first, "copied-0a1b2c3d");
        DiskMarker.Write(second, "copied-0a1b2c3d");

        RecordingDisks disks = bench.Disks();

        disks.Look();

        Assert.False(disks.TryResolve("copied-0a1b2c3d", out _));
    }

    [Fact]
    public void ADiskCarryingTheNameOfADeclaredRootNeverTakesThatName()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "primary");

        RecordingDisks disks = bench.Disks();

        disks.Look();

        Assert.True(disks.TryResolve("primary", out string? directory));
        Assert.Equal(bench.Recordings, directory);
    }

    [Fact]
    public void AMarkedDiskThatCannotBeUsedLeadsNowhere()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha", filesystem: "vfat");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");

        RecordingDisks disks = bench.Disks();

        disks.Look();

        Assert.False(disks.TryResolve("alpha-0a1b2c3d", out _));
    }

    [Fact]
    public void TheNamesADriverCanBeAskedForAreTheDeclaredOnesAndThenTheMarkedOnes()
    {
        using var bench = new DiskBench();

        bench.Disk("beta");
        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();
        string beta = disks.Prepare("beta").Name!;
        string alpha = disks.Prepare("alpha").Name!;

        Assert.Equal(["primary", alpha, beta], disks.Names);
    }

    [Fact]
    public async Task ARecordingAskedForByTheNameOfAPreparedDiskIsWrittenInItsFolder()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = driver.Service<RecordingDisks>().Prepare("alpha").Name!;

        using HttpResponseMessage started = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("on-a-disk", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.True(File.Exists(Path.Combine(disk, "carina", RecordingFile.Of("kept-1"))));
        Assert.Empty(Directory.GetFileSystemEntries(driver.Configuration.OutputRoots!.Single().Path!));
    }

    [Fact]
    public async Task ADiskWithNoMarkIsNotAPlaceARecordingStarts()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("on-no-disk", DateTimeOffset.UtcNow.AddMinutes(5), "alpha", "kept-1")
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.UnknownOutputRoot,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
        Assert.Empty(Directory.GetFileSystemEntries(disk));
    }

    [Fact]
    public async Task ADiskWhoseMarkWasTakenAwayStopsBeingAPlaceARecordingStarts()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        RecordingDisks disks = driver.Service<RecordingDisks>();
        string name = disks.Prepare("alpha").Name!;

        File.Delete(MarkOn(disk));
        disks.Look();

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("mark-gone", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.False(File.Exists(Path.Combine(disk, "carina", RecordingFile.Of("kept-1"))));
    }

    [Fact]
    public async Task ADriverKnowsTheDisksThatWerePreparedBeforeItStarted()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");

        await using DriverUnderTest driver = await bench.Driver();

        Assert.True(driver.Service<RecordingDisks>().TryResolve("alpha-0a1b2c3d", out string? directory));
        Assert.Equal(Path.Combine(disk, "carina"), directory);
    }

    [Fact]
    public async Task TheLastRecordingOnAPreparedDiskCanBeThrownAwayBecauseTheMarkStaysBehind()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = driver.Service<RecordingDisks>().Prepare("alpha").Name!;
        string held = Path.Combine(disk, "carina", RecordingFile.Of("kept-1"));

        File.WriteAllBytes(held, new byte[188]);

        using HttpResponseMessage erased = await client.DeleteAsync(
            $"{DriverEndpoints.Recording("kept-1")}?{DriverEndpoints.OutputRootQuery}={name}",
            Soon()
        );
        using HttpResponseMessage again = await client.DeleteAsync(
            $"{DriverEndpoints.Recording("kept-1")}?{DriverEndpoints.OutputRootQuery}={name}",
            Soon()
        );

        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.True((await DriverUnderTest.Read(erased, DriverJson.Context.RecordingErasedDto))?.FileRemoved);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.False((await DriverUnderTest.Read(again, DriverJson.Context.RecordingErasedDto))?.FileRemoved);
        Assert.False(File.Exists(held));
        Assert.True(File.Exists(MarkOn(disk)));
    }

    [Fact]
    public async Task AFileNobodyOwnsOnAPreparedDiskIsRemovedByTheNameOfTheDisk()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = driver.Service<RecordingDisks>().Prepare("alpha").Name!;
        var stray = new FileInfo(Path.Combine(disk, "carina", "left-behind.bin"));

        File.WriteAllBytes(stray.FullName, new byte[64]);
        stray.Refresh();

        using HttpResponseMessage erased = await client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = name,
                    Path = "left-behind.bin",
                    SizeBytes = stray.Length,
                    LastWrittenAt = StrayFileStamp.Truncated(stray.LastWriteTimeUtc),
                },
                DriverJson.Context.StrayFileErasureRequest
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.False(File.Exists(stray.FullName));
    }

    [Fact]
    public void AnEraserWhoseDisksHaveLookedAtNothingStillKnowsTheDeclaredRoots()
    {
        using var bench = new DiskBench();

        var eraser = new RecordingEraser(
            new RecordingDisks(bench.Configuration),
            new TunerSessionManager(
                bench.Configuration,
                new ScriptedTunerDeviceFactory(),
                TimeProvider.System,
                NullLogger<TunerSessionManager>.Instance
            ),
            NullLogger<RecordingEraser>.Instance
        );

        Assert.Equal(ErasureRefusal.UnknownOutputRoot, eraser.Erase("kept-1", "alpha").Refusal);
        Assert.Equal(ErasureRefusal.RootOutOfReach, eraser.Erase("kept-1", "primary").Refusal);
    }
}
