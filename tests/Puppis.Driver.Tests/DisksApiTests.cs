using System.Net;
using System.Net.Http.Json;
using System.Text;

using Puppis.Contracts;
using Puppis.Driver.Disks;

namespace Puppis.Driver.Tests;

public sealed class DisksApiTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Soon() => new CancellationTokenSource(Patience).Token;

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(Patience);

    private static async Task<IReadOnlyList<StorageDiskDto>> Disks(HttpClient client)
    {
        using HttpResponseMessage response = await client.GetAsync(DriverEndpoints.Disks, Soon());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await DriverUnderTest.Read(response, DriverJson.Context.IReadOnlyListStorageDiskDto))!;
    }

    private static Task<HttpResponseMessage> Prepare(HttpClient client, string folder) =>
        client.PostAsync(
            DriverEndpoints.Disks,
            JsonContent.Create(new PrepareDiskRequest { Folder = folder }, DriverJson.Context.PrepareDiskRequest),
            Soon()
        );

    private static async Task<string?> TitleOf(HttpResponseMessage response) =>
        (await DriverUnderTest.Read(response, DriverJson.Context.DriverProblem))?.Title;

    [Fact]
    public async Task EveryDiskThatWasFoundIsListedWithItsRoomWhetherItIsUsedOrNot()
    {
        using var bench = new DiskBench();
        string unused = bench.Disk("beta", filesystem: "xfs");

        bench.Marked("alpha", "alpha-4e5f6a7b");
        bench.PlainFolder("gamma");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        IReadOnlyList<StorageDiskDto> disks = await Disks(client);

        Assert.Equal(["alpha", "beta"], disks.Select(disk => disk.Folder));
        Assert.Equal(["alpha-4e5f6a7b", null], disks.Select(disk => disk.Name));
        Assert.Equal(["ext4", "xfs"], disks.Select(disk => disk.Filesystem));
        Assert.All(disks, disk => Assert.Null(disk.Problem));
        Assert.All(disks, disk => Assert.True(disk.TotalBytes > 0));
        Assert.All(disks, disk => Assert.True(disk.FreeBytes > 0));
        Assert.False(bench.Room.Probed(unused));
        Assert.Empty(Directory.GetFileSystemEntries(unused));
    }

    [Fact]
    public async Task WithNoDiskUnderTheFolderTheListIsEmpty()
    {
        using var bench = new DiskBench();

        bench.PlainFolder("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        Assert.Empty(await Disks(client));
    }

    [Fact]
    public async Task ADiskThatCannotBeUsedSaysWhy()
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        bench.Table.Mount(driver.Configuration.OutputRoots!.Single().Path!, "8:1");
        bench.Disk("fat", filesystem: "vfat");
        bench.Disk("shared", device: "8:1");
        bench.Disk("read-only", options: "ro");
        bench.Room.Answer(bench.Disk("full"), new RoomReading(0, 4096, false));
        bench.Room.Break(bench.Disk("broken"));
        Directory.CreateDirectory(Path.Combine(bench.Disk("taken"), "carina", "somebody-elses"));
        bench.Marked("copy-1", "copied-0a1b2c3d");
        bench.Marked("copy-2", "copied-0a1b2c3d");
        bench.Marked("impostor", "primary");
        bench.Room.Answer(bench.Marked("stuck", "stuck-4e5f6a7b"), new RoomReading(1024, 4096, false));

        IReadOnlyList<StorageDiskDto> disks = await Disks(client);

        Assert.Equal(
            new Dictionary<string, string?>
            {
                ["broken"] = DiskProblems.Unmeasured,
                ["copy-1"] = DiskProblems.NameUsedTwice,
                ["copy-2"] = DiskProblems.NameUsedTwice,
                ["fat"] = DiskProblems.FilesUpTo4GB,
                ["full"] = DiskProblems.NoRoomLeft,
                ["impostor"] = DiskProblems.NameUsedTwice,
                ["read-only"] = DiskProblems.NotWritable,
                ["shared"] = DiskProblems.SharesADisk,
                ["stuck"] = DiskProblems.NotWritable,
                ["taken"] = DiskProblems.FolderTaken,
            },
            disks.ToDictionary(disk => disk.Folder, disk => disk.Problem)
        );
        Assert.Equal("copied-0a1b2c3d", disks.Single(disk => disk.Folder is "copy-1").Name);
        Assert.Equal("stuck-4e5f6a7b", disks.Single(disk => disk.Folder is "stuck").Name);
        Assert.Equal(1024, disks.Single(disk => disk.Folder is "stuck").FreeBytes);
        Assert.Equal(4096, disks.Single(disk => disk.Folder is "full").TotalBytes);
    }

    [Fact]
    public async Task AFullDiskSaysItIsFullBeforeAnyOtherReason()
    {
        using var bench = new DiskBench();

        bench.Room.Answer(bench.Disk("alpha", filesystem: "vfat", options: "ro"), new RoomReading(0, 4096, false));

        StorageDiskDto disk = Assert.Single(await Soon(bench.Disks().DisksAsync()));

        Assert.Equal(DiskProblems.NoRoomLeft, disk.Problem);
    }

    [Fact]
    public async Task ADiskThatHasNotAnsweredInEightSecondsIsListedAsUnmeasuredAndTheOthersAsTheyAre()
    {
        using var bench = new DiskBench();
        string silent = bench.Disk("alpha");

        bench.Marked("beta", "beta-0a1b2c3d");
        bench.Room.Hold(silent);

        RecordingDisks disks = bench.Disks();
        Task<IReadOnlyList<StorageDiskDto>> asked = disks.DisksAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(8));

        IReadOnlyList<StorageDiskDto> listed = await Soon(asked);

        Assert.Equal(["alpha", "beta"], listed.Select(disk => disk.Folder));
        Assert.Equal(DiskProblems.Unmeasured, listed[0].Problem);
        Assert.Equal(0, listed[0].TotalBytes);
        Assert.Null(listed[1].Problem);
        Assert.Equal("beta-0a1b2c3d", listed[1].Name);

        bench.Room.Release(silent);
        await Soon(disks.DisksAsync());
    }

    [Fact]
    public async Task ADiskThatHasAlreadyKeptOneListWaitingEightSecondsDoesNotKeepTheNextOneOrAPreparationWaiting()
    {
        using var bench = new DiskBench();
        string silent = bench.Disk("alpha");

        bench.Room.Hold(silent);

        RecordingDisks disks = bench.Disks();
        Task<IReadOnlyList<StorageDiskDto>> first = disks.DisksAsync();

        bench.LetTheLimitPass(disks, first, TimeSpan.FromSeconds(8));
        await Soon(first);

        DateTimeOffset asked = bench.Clock.GetUtcNow();
        StorageDiskDto listed = Assert.Single(await Soon(disks.DisksAsync()));
        DiskPreparation refused = await Soon(disks.PrepareAsync("alpha"));

        Assert.Equal(asked, bench.Clock.GetUtcNow());
        Assert.Equal(DiskProblems.Unmeasured, listed.Problem);
        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.Unmeasured, refused.Problem);

        bench.Room.Release(silent);
        await Soon(disks.DisksAsync());

        Assert.Empty(Directory.GetFileSystemEntries(silent));
    }

    [Fact]
    public async Task ADiskThatStoppedAnsweringKeepsTheNameThatWasReadFromIt()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await Soon(disks.DisksAsync());
        bench.Room.Hold(Path.GetDirectoryName(room)!);

        Task<IReadOnlyList<StorageDiskDto>> asked = disks.DisksAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(8));

        StorageDiskDto silent = Assert.Single(await Soon(asked));

        Assert.Equal("alpha-4e5f6a7b", silent.Name);
        Assert.Equal(DiskProblems.Unmeasured, silent.Problem);

        bench.Room.Release(Path.GetDirectoryName(room)!);
        await Soon(disks.DisksAsync());
    }

    [Fact]
    public async Task PreparingADiskAnswersItWithItsNewNameAndMakesItAnOutputRoot()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage response = await Prepare(client, "alpha");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        StorageDiskDto? prepared = await DriverUnderTest.Read(response, DriverJson.Context.StorageDiskDto);

        Assert.NotNull(prepared);
        Assert.Equal("alpha", prepared.Folder);
        Assert.Equal("ext4", prepared.Filesystem);
        Assert.StartsWith("alpha-", prepared.Name, StringComparison.Ordinal);
        Assert.Null(prepared.Problem);
        Assert.True(prepared.TotalBytes > 0);
        Assert.Equal(prepared.Name + "\n", File.ReadAllText(Path.Combine(disk, "carina", ".carina-disk")));

        using HttpResponseMessage storage = await client.GetAsync(DriverEndpoints.Storage, Soon());
        IReadOnlyList<StorageRootDto>? roots = await DriverUnderTest.Read(
            storage,
            DriverJson.Context.IReadOnlyListStorageRootDto
        );

        Assert.Equal(["primary", prepared.Name], roots!.Select(root => root.Name));
        Assert.Equal(prepared.Name, Assert.Single(await Disks(client)).Name);
    }

    [Fact]
    public async Task PreparingADiskThatIsAlreadyMarkedAnswersTheSameNameAndWritesNothing()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        DateTime written = File.GetLastWriteTimeUtc(Path.Combine(room, ".carina-disk"));

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage first = await Prepare(client, "alpha");
        using HttpResponseMessage second = await Prepare(client, "alpha");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(
            "alpha-4e5f6a7b",
            (await DriverUnderTest.Read(first, DriverJson.Context.StorageDiskDto))?.Name
        );
        Assert.Equal(
            "alpha-4e5f6a7b",
            (await DriverUnderTest.Read(second, DriverJson.Context.StorageDiskDto))?.Name
        );
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(room, ".carina-disk")));
    }

    [Fact]
    public async Task PreparingOneDiskManyTimesAtOnceGivesItOneName()
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        HttpResponseMessage[] answers = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Prepare(client, "alpha"))
        );
        string?[] names = await Task.WhenAll(
            answers.Select(async answer =>
                (await DriverUnderTest.Read(answer, DriverJson.Context.StorageDiskDto))?.Name
            )
        );

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        Assert.NotNull(names[0]);
        Assert.Single(names.Distinct());

        foreach (HttpResponseMessage answer in answers)
        {
            answer.Dispose();
        }
    }

    [Theory]
    [InlineData("gamma")]
    [InlineData("nowhere")]
    [InlineData("")]
    [InlineData("../recordings")]
    [InlineData("alpha/carina")]
    public async Task AFolderThatIsNotAFoundDiskIsUnknown(string folder)
    {
        using var bench = new DiskBench();

        bench.Disk("alpha");
        bench.PlainFolder("gamma");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await Prepare(client, folder);

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(DiskRefusalTitles.UnknownDisk, await TitleOf(refused));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(bench.Folder, "gamma")));
    }

    [Fact]
    public async Task ADiskWithAProblemIsNotPreparedAndTheAnswerNamesTheProblem()
    {
        using var bench = new DiskBench();
        string fat = bench.Disk("fat", filesystem: "vfat");
        string taken = bench.Disk("taken");

        Directory.CreateDirectory(Path.Combine(taken, "carina", "somebody-elses"));
        bench.Marked("copy-1", "copied-0a1b2c3d");
        bench.Marked("copy-2", "copied-0a1b2c3d");
        bench.Room.Answer(bench.Disk("full"), new RoomReading(0, 4096, false));
        bench.Disk("read-only", options: "ro");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();

        foreach (
            (string folder, string problem) in new[]
            {
                ("fat", DiskProblems.FilesUpTo4GB),
                ("taken", DiskProblems.FolderTaken),
                ("copy-1", DiskProblems.NameUsedTwice),
                ("full", DiskProblems.NoRoomLeft),
                ("read-only", DiskProblems.NotWritable),
            }
        )
        {
            using HttpResponseMessage refused = await Prepare(client, folder);
            DriverProblem? said = await DriverUnderTest.Read(refused, DriverJson.Context.DriverProblem);

            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal(DiskRefusalTitles.DiskNotUsable, said?.Title);
            Assert.Contains(problem, string.Join(" ", said!.Problems), StringComparison.Ordinal);
            Assert.DoesNotContain(bench.Folder, string.Join(" ", said.Problems), StringComparison.Ordinal);
        }

        Assert.Empty(Directory.GetFileSystemEntries(fat));
        Assert.False(File.Exists(Path.Combine(taken, "carina", ".carina-disk")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(bench.Folder, "full")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(bench.Folder, "read-only")));
    }

    [Fact]
    public async Task ADiskTheMarkCouldNotBeWrittenOnIsNotWritable()
    {
        using var bench = new DiskBench();
        string notADirectory = Path.Combine(bench.Folder, "alpha");

        File.WriteAllBytes(notADirectory, [0x47]);
        bench.Table.Mount(notADirectory);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await Prepare(client, "alpha");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(DiskRefusalTitles.DiskNotWritable, await TitleOf(refused));
    }

    [Fact]
    public async Task ADiskWhoseFolderBecameALinkAfterItWasLookedAtIsNotWrittenThrough()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Directory.CreateDirectory(Path.Combine(bench.Root, "elsewhere")).FullName;

        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), elsewhere);
        bench.Room.MissTheMarkOn(disk);

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await Prepare(client, "alpha");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(DiskRefusalTitles.DiskNotWritable, await TitleOf(refused));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task ADiskThatDoesNotAnswerInEightSecondsIsNotPrepared()
    {
        using var bench = new DiskBench();
        string silent = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        bench.Room.Hold(silent);

        Task<DiskPreparation> asked = disks.PrepareAsync("alpha");

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(8));

        DiskPreparation refused = await Soon(asked);

        Assert.Equal(DiskPreparationRefusal.NotUsable, refused.Refusal);
        Assert.Equal(DiskProblems.Unmeasured, refused.Problem);

        bench.Room.Release(silent);
        await Soon(disks.DisksAsync());

        Assert.Empty(Directory.GetFileSystemEntries(silent));
    }

    [Fact]
    public async Task AMarkThatIsNotWrittenInEightSecondsIsAnsweredAsNotWritable()
    {
        using var bench = new DiskBench();
        string slow = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        bench.Room.HoldWriting(slow);

        Task<DiskPreparation> asked = disks.PrepareAsync("alpha");

        Assert.True(
            SpinWait.SpinUntil(() => bench.Room.WritesAskedOn(slow) is 1, Patience),
            "The mark was never written."
        );
        bench.LetItGiveUp(asked, TimeSpan.FromSeconds(8));

        Assert.Equal(DiskPreparationRefusal.NotWritable, (await Soon(asked)).Refusal);

        bench.Room.ReleaseWriting(slow);

        DiskPreparation afterwards = await Soon(disks.PrepareAsync("alpha"));

        Assert.Equal(DiskPreparationRefusal.None, afterwards.Refusal);
        Assert.Equal(afterwards.Disk?.Name + "\n", File.ReadAllText(Path.Combine(slow, "carina", ".carina-disk")));
    }

    [Fact]
    public async Task AskedAgainWhileTheFirstMarkIsStillBeingWrittenTheDiskGetsOneNameAndOneMark()
    {
        using var bench = new DiskBench();
        string slow = bench.Disk("alpha");
        RecordingDisks disks = bench.Disks();

        bench.Room.HoldWriting(slow);

        Task<DiskPreparation> first = disks.PrepareAsync("alpha");

        Assert.True(
            SpinWait.SpinUntil(() => bench.Room.WritesAskedOn(slow) is 1, Patience),
            "The mark was never written."
        );
        bench.LetItGiveUp(first, TimeSpan.FromSeconds(8));

        Assert.Equal(DiskPreparationRefusal.NotWritable, (await Soon(first)).Refusal);

        Task<DiskPreparation> second = disks.PrepareAsync("alpha");

        Assert.True(
            SpinWait.SpinUntil(() => disks.MeasurementsUnderWay is 0, Patience),
            "The disk was never looked at again."
        );
        bench.Clock.AwaitSomethingWaitingOnTheClock(Patience);
        bench.Room.ReleaseWriting(slow);

        DiskPreparation afterwards = await Soon(second);

        Assert.Equal(DiskPreparationRefusal.None, afterwards.Refusal);
        Assert.Equal(1, bench.Room.WritesAskedOn(slow));
        Assert.Equal(afterwards.Disk?.Name + "\n", File.ReadAllText(Path.Combine(slow, "carina", ".carina-disk")));
        Assert.True(disks.TryResolve(afterwards.Disk?.Name, out string? directory));
        Assert.Equal(Path.Combine(slow, "carina"), directory);
        Assert.Equal(afterwards.Disk?.Name, (await Soon(disks.PrepareAsync("alpha"))).Disk?.Name);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"folder\": 7}")]
    public async Task ABodyThatIsNotTheRequestIsMalformed(string body)
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.Disks,
            new StringContent(body, Encoding.UTF8, "application/json"),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("malformedRequest", await TitleOf(refused));
    }

    [Fact]
    public async Task TheMarkOfADiskIsNotAFileNobodyOwnsSoItIsNotRemovedOnRequest()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        var mark = new FileInfo(Path.Combine(room, ".carina-disk"));

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = "alpha-4e5f6a7b",
                    Path = ".carina-disk",
                    SizeBytes = mark.Length,
                    LastWrittenAt = StrayFileStamp.Truncated(mark.LastWriteTimeUtc),
                },
                DriverJson.Context.StrayFileErasureRequest
            ),
            Soon()
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.Rejected, await TitleOf(refused));
        Assert.True(File.Exists(mark.FullName));
        Assert.True(driver.Service<RecordingDisks>().TryResolve("alpha-4e5f6a7b", out _));
    }

    private const string HalfWritten = "..carina-disk.0123456789abcdef0123456789abcdef";

    private static Task<HttpResponseMessage> EraseAsFound(HttpClient client, string outputRoot, string room, string path)
    {
        var found = new FileInfo(Path.Combine(room, path));

        return client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = outputRoot,
                    Path = path,
                    SizeBytes = found.Length,
                    LastWrittenAt = StrayFileStamp.Truncated(found.LastWriteTimeUtc),
                },
                DriverJson.Context.StrayFileErasureRequest
            ),
            Soon()
        );
    }

    [Theory]
    [InlineData("again.bin")]
    [InlineData("below/again.bin")]
    public async Task AnotherNameOfTheVeryFileThatMarksADiskIsNotRemovedEither(string another)
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        Directory.CreateDirectory(Path.Combine(room, "below"));
        File.CreateHardLink(Path.Combine(room, another), Path.Combine(room, ".carina-disk"));

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await EraseAsFound(client, "alpha-4e5f6a7b", room, another);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.Rejected, await TitleOf(refused));
        Assert.True(File.Exists(Path.Combine(room, another)));
        Assert.True(File.Exists(Path.Combine(room, ".carina-disk")));
    }

    [Theory]
    [InlineData(".CARINA-DISK")]
    [InlineData(".Carina-Disk")]
    [InlineData(".carina-disk.")]
    [InlineData(".carina-disk ")]
    [InlineData(".CARINA-DISK. .")]
    public async Task AFileWhoseNameADiskMayReadAsTheNameOfItsMarkIsNotRemoved(string spelling)
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        File.WriteAllText(Path.Combine(room, spelling), "left-here\n");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage refused = await EraseAsFound(client, "alpha-4e5f6a7b", room, spelling);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(SessionRefusalTitles.Rejected, await TitleOf(refused));
        Assert.True(File.Exists(Path.Combine(room, spelling)));
        Assert.True(File.Exists(Path.Combine(room, ".carina-disk")));
    }

    [Theory]
    [InlineData(HalfWritten, HalfWritten)]
    [InlineData("..CARINA-DISK.0123456789ABCDEF0123456789ABCDEF", "..CARINA-DISK.0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("..carina-disk.0123456789abcdef0123456789abcdef. ", "..carina-disk.0123456789abcdef0123456789abcdef. ")]
    [InlineData(HalfWritten, "again.bin")]
    [InlineData(HalfWritten, "below/again.bin")]
    public async Task AMarkLeftHalfWrittenOnADiskThatCarriesItsMarkIsRemovedLikeAnyOther(string leftover, string asked)
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        File.WriteAllText(Path.Combine(room, leftover), "alpha-0a1b2c3d\n");
        Directory.CreateDirectory(Path.Combine(room, "below"));

        if (asked != leftover)
        {
            File.CreateHardLink(Path.Combine(room, asked), Path.Combine(room, leftover));
        }

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage erased = await EraseAsFound(client, "alpha-4e5f6a7b", room, asked);

        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.False(File.Exists(Path.Combine(room, asked)));
        Assert.Equal("alpha-4e5f6a7b\n", File.ReadAllText(Path.Combine(room, ".carina-disk")));
        Assert.True(driver.Service<RecordingDisks>().IsStillTheRoomOf("alpha-4e5f6a7b", room));
    }

    [Theory]
    [InlineData("carina-disk")]
    [InlineData(".carina-disk-notes")]
    [InlineData(".carina-disks")]
    [InlineData("..carina-disk")]
    [InlineData("below/.carina-disk")]
    [InlineData("below/.CARINA-DISK")]
    public async Task AFileThatOnlyLooksLikeTheMarkIsRemovedLikeAnyOther(string path)
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        Directory.CreateDirectory(Path.Combine(room, "below"));
        File.WriteAllText(Path.Combine(room, path), "left-here\n");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage erased = await EraseAsFound(client, "alpha-4e5f6a7b", room, path);

        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.False(File.Exists(Path.Combine(room, path)));
        Assert.True(File.Exists(Path.Combine(room, ".carina-disk")));
    }

    [Fact]
    public async Task AFileOfThatNameInADeclaredRootMarksNothingAndIsRemovedLikeAnyOther()
    {
        using var bench = new DiskBench();

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        var stray = new FileInfo(Path.Combine(driver.Configuration.OutputRoots!.Single().Path!, ".carina-disk"));

        File.WriteAllText(stray.FullName, "left-here\n");
        stray.Refresh();

        using HttpResponseMessage erased = await client.PostAsync(
            DriverEndpoints.StrayFiles,
            JsonContent.Create(
                new StrayFileErasureRequest
                {
                    OutputRoot = "primary",
                    Path = ".carina-disk",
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
}
