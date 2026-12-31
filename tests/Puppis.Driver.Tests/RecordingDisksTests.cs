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
    public async Task PreparingADiskWritesItsMarkAndAnswersTheNameInIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskPreparation prepared = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.None, prepared.Refusal);
        Assert.StartsWith("alpha-", prepared.Name, StringComparison.Ordinal);
        Assert.Equal(prepared.Name + "\n", File.ReadAllText(MarkOn(disk)));
    }

    [Fact]
    public async Task PreparingADiskTwiceAnswersTheSameNameAndWritesNothingTheSecondTime()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        string? first = (await disks.PrepareAsync("alpha")).Name;
        DateTime written = File.GetLastWriteTimeUtc(MarkOn(disk));
        string? second = (await disks.PrepareAsync("alpha")).Name;
        string? afterARestart = (await bench.Disks().PrepareAsync("alpha")).Name;

        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Equal(first, afterARestart);
        Assert.Equal(written, File.GetLastWriteTimeUtc(MarkOn(disk)));
        Assert.Equal([".carina-disk"], Directory.GetFileSystemEntries(Path.Combine(disk, "carina")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ADiskWhoseMarkCouldNotBeSeenForAMomentKeepsTheNameItHas()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");
        bench.Room.MissTheMarkOn(disk);

        RecordingDisks disks = bench.Disks();
        DiskPreparation unseen = await disks.PrepareAsync("alpha");

        bench.Room.SeeTheMarkOn(disk);

        DiskPreparation seen = await disks.PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.NotWritable, unseen.Refusal);
        Assert.Equal("alpha-0a1b2c3d\n", File.ReadAllText(MarkOn(disk)));
        Assert.Equal(DiskPreparationRefusal.None, seen.Refusal);
        Assert.Equal("alpha-0a1b2c3d", seen.Name);
        Assert.Equal([".carina-disk"], Directory.GetFileSystemEntries(Path.Combine(disk, "carina")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task PreparingCarriesOnFromAFolderAnEarlierAttemptLeftBehind()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));

        DiskPreparation prepared = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.None, prepared.Refusal);
        Assert.Equal(DiskMark.Named(prepared.Name!), DiskMarker.Read(disk));
    }

    [Fact]
    public async Task AFolderThatIsNotAMountedDiskIsNotOneToPrepare()
    {
        using var bench = new DiskBench();
        string plain = bench.PlainFolder("alpha");

        DiskPreparation refused = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.UnknownDisk, refused.Refusal);
        Assert.Null(refused.Name);
        Assert.Empty(Directory.GetFileSystemEntries(plain));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../recordings")]
    [InlineData("alpha/carina")]
    public async Task AFolderNameThatIsNoneOfTheDisksFoundIsUnknown(string folder)
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        Assert.Equal(DiskPreparationRefusal.UnknownDisk, (await bench.Disks().PrepareAsync(folder)).Refusal);
    }

    [Fact]
    public async Task ADiskThatCannotBeUsedIsNotMarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha", filesystem: "vfat");

        DiskPreparation refused = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.FilesUpTo4GB, refused.Problem);
        Assert.Empty(Directory.GetFileSystemEntries(disk));
    }

    [Fact]
    public async Task ADiskWhoseFolderAlreadyHoldsOtherFilesIsNotMarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllBytes(Path.Combine(disk, "carina", "somebody-elses"), [0x47]);

        DiskPreparation refused = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.FolderTaken, refused.Problem);
        Assert.False(File.Exists(MarkOn(disk)));
    }

    [Fact]
    public async Task ADiskWhoseFolderIsALinkOutOfItHasItsFolderTakenAndItsNameLeadsNowhere()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Directory.CreateDirectory(Path.Combine(bench.Root, "elsewhere")).FullName;

        File.WriteAllText(Path.Combine(elsewhere, ".carina-disk"), "alpha-0a1b2c3d\n");
        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), elsewhere);

        RecordingDisks disks = bench.Disks();
        StorageDiskDto seen = Assert.Single(await disks.DisksAsync());
        DiskPreparation refused = await disks.PrepareAsync("alpha");

        Assert.Equal(DiskProblems.FolderTaken, seen.Problem);
        Assert.Null(seen.Name);
        Assert.False(disks.TryResolve("alpha-0a1b2c3d", out _));
        Assert.Equal(["primary"], disks.Names);
        Assert.False(bench.Room.Probed(Path.Combine(disk, "carina")));
        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.FolderTaken, refused.Problem);
        Assert.Equal([".carina-disk"], Directory.GetFileSystemEntries(elsewhere).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ADiskTheMarkCannotBeWrittenOnSaysItCouldNotBeWritten()
    {
        using var bench = new DiskBench();
        string notADirectory = Path.Combine(bench.Folder, "alpha");

        File.WriteAllBytes(notADirectory, [0x47]);
        bench.Table.Mount(notADirectory);

        DiskPreparation refused = await bench.Disks().PrepareAsync("alpha");

        Assert.Equal(DiskPreparationRefusal.NotWritable, refused.Refusal);
        Assert.Null(refused.Name);
    }

    [Fact]
    public async Task ADiskThatWasTakenOutWhileItWasLookedAtIsNotMarkedOnWhatItsFolderIsLeftOn()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        bench.Room.Hold(disk);

        Task<DiskPreparation> asked = disks.PrepareAsync("alpha");

        Assert.True(
            SpinWait.SpinUntil(() => bench.Room.AskedAbout(disk) > 0, Patience),
            "The disk was never looked at."
        );
        bench.Unplug("alpha");
        bench.Room.Release(disk);

        DiskPreparation refused = await asked.WaitAsync(Patience);

        Assert.Equal(DiskPreparationRefusal.NotWritable, refused.Refusal);
        Assert.Null(refused.Name);
        Assert.Empty(Directory.GetFileSystemEntries(disk));
        Assert.Equal(["primary"], disks.Names);
    }

    [Fact]
    public async Task APreparedDiskIsAPlaceItsNameLeadsTo()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        string name = (await disks.PrepareAsync("alpha")).Name!;

        Assert.True(disks.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(disk, "carina"), directory);
        Assert.True(disks.TryResolve("primary", out string? declared));
        Assert.Equal(bench.Recordings, declared);
    }

    [Theory]
    [InlineData("alpha")]
    [InlineData("")]
    [InlineData(null)]
    public async Task NeitherTheFolderNameNorNothingLeadsToADisk(string? name)
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();

        await disks.PrepareAsync("alpha");

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public async Task ADriverThatStartsAfterwardsKnowsTheDiskOnceItHasLooked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string name = (await bench.Disks().PrepareAsync("alpha")).Name!;
        RecordingDisks later = bench.Disks();

        Assert.False(later.TryResolve(name, out _));

        await later.LookAsync();

        Assert.True(later.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(disk, "carina"), directory);
    }

    [Fact]
    public async Task TheMarkIsWhatNamesADiskSoItKeepsItsNameUnderAnotherFolder()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();
        string name = (await disks.PrepareAsync("alpha")).Name!;
        string moved = Path.Combine(bench.Folder, "beta");

        bench.Unplug("alpha");
        Directory.Move(disk, moved);
        bench.Table.Mount(moved);
        await disks.LookAsync();

        Assert.True(disks.TryResolve(name, out string? directory));
        Assert.Equal(Path.Combine(moved, "carina"), directory);
    }

    [Fact]
    public async Task ADiskThatIsNoLongerMountedIsForgottenAtTheNextLook()
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();
        string name = (await disks.PrepareAsync("alpha")).Name!;

        bench.Unplug("alpha");
        await disks.LookAsync();

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public async Task ADiskWhoseMarkHasGoneIsForgottenAtTheNextLook()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();
        string name = (await disks.PrepareAsync("alpha")).Name!;

        File.Delete(MarkOn(disk));
        await disks.LookAsync();

        Assert.False(disks.TryResolve(name, out _));
    }

    [Fact]
    public async Task TwoDisksCarryingOneNameLeadNowhere()
    {
        using var bench = new DiskBench();
        string first = bench.Disk("alpha");
        string second = bench.Disk("beta");

        DiskMarker.Write(first, "copied-0a1b2c3d");
        DiskMarker.Write(second, "copied-0a1b2c3d");

        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        Assert.False(disks.TryResolve("copied-0a1b2c3d", out _));
    }

    [Fact]
    public async Task ADiskCarryingTheNameOfADeclaredRootNeverTakesThatName()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "primary");

        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        Assert.True(disks.TryResolve("primary", out string? directory));
        Assert.Equal(bench.Recordings, directory);
    }

    [Fact]
    public async Task AMarkedDiskThatCannotBeUsedLeadsNowhere()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha", filesystem: "vfat");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");

        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        Assert.False(disks.TryResolve("alpha-0a1b2c3d", out _));
    }

    [Fact]
    public async Task TheNamesADriverCanBeAskedForAreTheDeclaredOnesAndThenTheMarkedOnes()
    {
        using var bench = new DiskBench();

        bench.Disk("beta");
        bench.Disk("alpha");

        RecordingDisks disks = bench.Disks();
        string beta = (await disks.PrepareAsync("beta")).Name!;
        string alpha = (await disks.PrepareAsync("alpha")).Name!;

        Assert.Equal(["primary", alpha, beta], disks.Names);
    }

    [Fact]
    public async Task ARecordingAskedForByTheNameOfAPreparedDiskIsWrittenInItsFolder()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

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

        using HttpResponseMessage ended = await client.DeleteAsync(
            $"{DriverEndpoints.Sessions}/on-a-disk?reason=test",
            Soon()
        );

        Assert.True(ended.IsSuccessStatusCode);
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
        string name = (await disks.PrepareAsync("alpha")).Name!;

        File.Delete(MarkOn(disk));
        await disks.LookAsync();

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
    public async Task TheFolderOfAPreparedDiskIsStillTheRoomOfItsNameWhileItsMarkCarriesThatName()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        Assert.True(disks.IsStillTheRoomOf("alpha-0a1b2c3d", room));
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task AfterTheDiskWasChangedItsFolderIsNoLongerTheRoomOfTheNameThoughTheNameStillLeadsThere(
        DiskChange change
    )
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();
        bench.ChangeTheDiskIn("alpha", change);

        int asked = bench.Room.AskedAbout(Path.GetDirectoryName(room)!);

        Assert.True(disks.TryResolve("alpha-0a1b2c3d", out string? resolved));
        Assert.Equal(room, resolved);
        Assert.Equal(asked, bench.Room.AskedAbout(Path.GetDirectoryName(room)!));
        Assert.False(disks.IsStillTheRoomOf("alpha-0a1b2c3d", room));
        Assert.Equal(asked + 1, bench.Room.AskedAbout(Path.GetDirectoryName(room)!));
    }

    [Fact]
    public async Task ADiskWhoseMarkCannotBeReadAgainIsNotTheRoomOfItsName()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();
        bench.Room.FailToReadTheMarkOn(Path.GetDirectoryName(room)!);

        Assert.False(disks.IsStillTheRoomOf("alpha-0a1b2c3d", room));
    }

    [Fact]
    public async Task OnlyTheFolderTheNameLeadsToIsItsRoom()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        string other = bench.Marked("beta", "beta-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        Assert.False(disks.IsStillTheRoomOf("alpha-0a1b2c3d", other));
        Assert.False(disks.IsStillTheRoomOf("alpha-0a1b2c3d", Path.GetDirectoryName(room)!));
        Assert.False(disks.IsStillTheRoomOf("gamma-0a1b2c3d", room));
        Assert.False(disks.IsStillTheRoomOf(null, room));
        Assert.False(disks.IsStillTheRoomOf("alpha", room));
    }

    [Fact]
    public async Task ADeclaredRootIsItsRoomWithoutAnyDiskBeingAsked()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        int asked = bench.Room.AskedAbout(Path.GetDirectoryName(room)!);

        Assert.True(disks.IsStillTheRoomOf("primary", bench.Recordings));
        Assert.True(new RecordingDisks(bench.Configuration).IsStillTheRoomOf("primary", bench.Recordings));
        Assert.Equal(asked, bench.Room.AskedAbout(Path.GetDirectoryName(room)!));
        Assert.Equal(0, bench.Room.AskedAbout(bench.Recordings));
    }

    [Fact]
    public async Task TheRoomOfADeclaredRootIsHeldAsItsOwnPathWithoutAnyDiskBeingAsked()
    {
        using var bench = new DiskBench();
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        using HeldRoom? held = disks.HoldTheRoomOf("primary", bench.Recordings);

        Assert.NotNull(held);
        Assert.Equal(bench.Recordings, held.Path);
        Assert.Null(held.Through);
        Assert.Equal(0, bench.Room.AskedAbout(bench.Recordings));
    }

    [Fact]
    public async Task TheHeldRoomOfADiskStillReachesItsOwnFolderAfterAnotherWasPutInItsPlace()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync();

        using HeldRoom? held = disks.HoldTheRoomOf("alpha-0a1b2c3d", room);

        bench.ChangeTheDiskIn("alpha", DiskChange.ALinkToAFolderWithTheSameMark);

        Assert.NotNull(held);
        Assert.Equal(held.Path, held.Through);
        Assert.NotEqual(room, held.Path);

        File.WriteAllBytes(Path.Combine(held.Path, "written.bin"), [1]);

        Assert.True(File.Exists(Path.Combine(bench.Root, "was-alpha", "written.bin")));
        Assert.False(File.Exists(Path.Combine(room, "written.bin")));
        Assert.Null(disks.HoldTheRoomOf("alpha-0a1b2c3d", room));
        Assert.Null(disks.HoldTheRoomOf("gamma-0a1b2c3d", room));
        Assert.Null(disks.HoldTheRoomOf("alpha-0a1b2c3d", Path.GetDirectoryName(room)!));
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task ARecordingIsNotStartedOnADiskThatWasChangedSinceTheDriverLastLookedAtIt(DiskChange change)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        RecordingDisks disks = driver.Service<RecordingDisks>();
        string name = (await disks.PrepareAsync("alpha")).Name!;

        bench.ChangeTheDiskIn("alpha", change);

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("on-another-disk", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );

        Assert.True(disks.TryResolve(name, out string? room));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.OutputUnavailable,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
        Assert.DoesNotContain(
            Directory.EnumerateFiles(bench.Root, "*", SearchOption.AllDirectories),
            file => Path.GetFileName(file) == RecordingFile.Of("kept-1")
        );
        Assert.False(File.Exists(Path.Combine(room, RecordingFile.Of("kept-1"))));

        TunerSessionManager sessions = driver.Service<TunerSessionManager>();

        Assert.Empty(sessions.Sessions);
        Assert.False(sessions.IsRecordingOn(name));

        using IDisposable? free = sessions.ClaimForErasure("kept-1");

        Assert.NotNull(free);
    }

    private static async Task NothingWasStarted(DriverUnderTest driver, HttpResponseMessage refused, string name)
    {
        TunerSessionManager sessions = driver.Service<TunerSessionManager>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.OutputUnavailable,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
        Assert.Empty(sessions.Sessions);
        Assert.False(sessions.IsRecordingOn(name));

        using IDisposable? free = sessions.ClaimForErasure("kept-1");

        Assert.NotNull(free);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordingIsNotStartedThroughALinkLeftUnderItsNameOnAPreparedDisk(bool toSomething)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string outside = Path.Combine(bench.Root, "outside.bin");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

        if (toSomething)
        {
            File.WriteAllBytes(outside, [9, 9, 9]);
        }

        File.CreateSymbolicLink(Path.Combine(disk, "carina", RecordingFile.Of("kept-1")), outside);

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("through-a-link", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );

        await NothingWasStarted(driver, refused, name);
        Assert.Equal(toSomething, File.Exists(outside));
        Assert.Equal(toSomething ? [9, 9, 9] : [], toSomething ? File.ReadAllBytes(outside) : []);
    }

    [Fact]
    public async Task ARecordingIsNotStartedOnAPipeLeftUnderItsNameOnAPreparedDiskAndNothingWaitsToWriteToIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
        string pipe = Path.Combine(disk, "carina", RecordingFile.Of("kept-1"));

        OddEntries.Pipe(pipe);

        using HttpResponseMessage refused = await OddEntries.WithoutWaitingToWriteTo(
            pipe,
            client.PostAsync(
                DriverEndpoints.Sessions,
                DriverUnderTest.Body(
                    DriverUnderTest.Recording("on-a-pipe", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
                ),
                CancellationToken.None
            )
        );

        await NothingWasStarted(driver, refused, name);
    }

    [Fact]
    public async Task ARecordingIsNotStartedWhereAFolderStandsUnderItsNameOnAPreparedDisk()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

        Directory.CreateDirectory(Path.Combine(disk, "carina", RecordingFile.Of("kept-1")));

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("on-a-folder", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );

        await NothingWasStarted(driver, refused, name);
    }

    [Fact]
    public async Task ARecordingCarriesOnInTheFileItAlreadyHasOnAPreparedDisk()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
        string recorded = Path.Combine(disk, "carina", RecordingFile.Of("kept-1"));

        File.WriteAllBytes(recorded, [1, 2, 3]);

        using HttpResponseMessage started = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("carried-on", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );
        using HttpResponseMessage ended = await client.DeleteAsync(
            $"{DriverEndpoints.Sessions}/carried-on?reason=test",
            Soon()
        );

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.True(ended.IsSuccessStatusCode);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(recorded)[..3]);
    }

    [Fact]
    public async Task ARecordingIsRemovedFromTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

        File.WriteAllBytes(Path.Combine(disk, "carina", RecordingFile.Of("kept-1")), new byte[188]);

        (string own, string other) = bench.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("alpha");

        File.WriteAllBytes(Path.Combine(other, RecordingFile.Of("kept-1")), new byte[188]);

        using HttpResponseMessage erased = await client.DeleteAsync(
            $"{DriverEndpoints.Recording("kept-1")}?{DriverEndpoints.OutputRootQuery}={name}",
            Soon()
        );

        Assert.True(erased.IsSuccessStatusCode);
        Assert.True(File.Exists(Path.Combine(other, RecordingFile.Of("kept-1"))));
        Assert.False(File.Exists(Path.Combine(own, RecordingFile.Of("kept-1"))));
    }

    [Fact]
    public async Task AFileNobodyOwnsIsRemovedFromTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
        var found = new FileInfo(Path.Combine(disk, "carina", "left.bin"));

        File.WriteAllBytes(found.FullName, new byte[5]);
        found.Refresh();

        (string own, string other) = bench.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("alpha");

        File.WriteAllBytes(Path.Combine(other, "left.bin"), new byte[5]);
        File.SetLastWriteTimeUtc(Path.Combine(other, "left.bin"), found.LastWriteTimeUtc);

        using HttpResponseMessage erased = await client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = name,
                    Path = "left.bin",
                    SizeBytes = found.Length,
                    LastWrittenAt = StrayFileStamp.Truncated(found.LastWriteTimeUtc),
                },
                DriverJson.Context.StrayFileErasureRequest
            ),
            Soon()
        );

        Assert.True(erased.IsSuccessStatusCode);
        Assert.True(File.Exists(Path.Combine(other, "left.bin")));
        Assert.False(File.Exists(Path.Combine(own, "left.bin")));
    }

    [Fact]
    public async Task ARecordingIsWrittenInTheFolderWhoseMarkWasReadEvenWhenAnotherStandsInItsPlaceAMomentLater()
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

        (string own, string other) = bench.PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark("alpha");

        using HttpResponseMessage started = await client.PostAsync(
            DriverEndpoints.Sessions,
            DriverUnderTest.Body(
                DriverUnderTest.Recording("in-its-own", DateTimeOffset.UtcNow.AddMinutes(5), name, "kept-1")
            ),
            Soon()
        );
        using HttpResponseMessage ended = await client.DeleteAsync(
            $"{DriverEndpoints.Sessions}/in-its-own?reason=test",
            Soon()
        );

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.True(ended.IsSuccessStatusCode);
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.True(File.Exists(Path.Combine(own, RecordingFile.Of("kept-1"))));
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
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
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
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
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

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task ARecordingIsNotThrownAwayFromADiskThatWasChangedSinceTheDriverLastLookedAtIt(DiskChange change)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
        string held = Path.Combine(disk, "carina", RecordingFile.Of("kept-1"));

        bench.ChangeTheDiskIn("alpha", change);
        File.WriteAllBytes(held, new byte[188]);

        using HttpResponseMessage refused = await client.DeleteAsync(
            $"{DriverEndpoints.Recording("kept-1")}?{DriverEndpoints.OutputRootQuery}={name}",
            Soon()
        );

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.OutputUnavailable,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
        Assert.True(File.Exists(held));
    }

    [Theory]
    [InlineData(DiskChange.AnotherName)]
    [InlineData(DiskChange.NoMark)]
    [InlineData(DiskChange.ALinkToAFolderWithTheSameMark)]
    public async Task AFileNobodyOwnsIsNotRemovedFromADiskThatWasChangedSinceTheDriverLastLookedAtIt(DiskChange change)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;
        var stray = new FileInfo(Path.Combine(disk, "carina", "left-behind.bin"));

        bench.ChangeTheDiskIn("alpha", change);
        File.WriteAllBytes(stray.FullName, new byte[64]);
        stray.Refresh();

        using HttpResponseMessage refused = await client.PostAsync(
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

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.OutputUnavailable,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
        Assert.True(File.Exists(stray.FullName));
    }

    [Fact]
    public async Task AFileNobodyOwnsOnADiskWhoseFolderHasGoneIsOutOfReachAndNotTakenForTheMark()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        string name = (await driver.Service<RecordingDisks>().PrepareAsync("alpha")).Name!;

        Directory.Delete(Path.Combine(disk, "carina"), recursive: true);

        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = name,
                    Path = "left-behind.bin",
                    SizeBytes = 64,
                    LastWrittenAt = StrayFileStamp.Truncated(bench.Clock.GetUtcNow().UtcDateTime),
                },
                DriverJson.Context.StrayFileErasureRequest
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(
            SessionRefusalTitles.OutputUnavailable,
            (await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem))?.Title
        );
    }

    [Theory]
    [InlineData("..carina-disk.0123456789abcdef0123456789abcdef")]
    [InlineData("..CARINA-DISK.0123456789ABCDEF0123456789ABCDEF. ")]
    [InlineData("again.bin")]
    public async Task WhileADiskCarriesNoMarkAMarkHalfWrittenOnItIsTakenForItsMarkUnderAnyOfItsNames(string asked)
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        string halfWritten = Path.Combine(room, "..carina-disk.0123456789abcdef0123456789abcdef");
        RecordingDisks disks = bench.Disks();

        await disks.LookAsync().WaitAsync(Patience);
        File.WriteAllText(halfWritten, "alpha-4e5f6a7b\n");

        if (!File.Exists(Path.Combine(room, asked)))
        {
            File.CreateHardLink(Path.Combine(room, asked), halfWritten);
        }

        bool withTheMark = disks.HoldsTheMark("alpha-4e5f6a7b", asked);

        File.Delete(MarkOn(Path.GetDirectoryName(room)!));

        Assert.False(withTheMark);
        Assert.True(disks.HoldsTheMark("alpha-4e5f6a7b", asked));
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
