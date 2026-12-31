using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Disks;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class RecordingDisksStorageTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static async Task<T> Soon<T>(Task<T> task) => await task.WaitAsync(Patience);

    private static void Eventually(Func<bool> holds, string what) =>
        Assert.True(SpinWait.SpinUntil(holds, Patience), what);

    [Fact]
    public async Task TheDeclaredRootsComeFirstAndThenTheMarkedDisksEachWithItsFolder()
    {
        using var bench = new DiskBench();

        bench.Marked("beta", "beta-0a1b2c3d");
        bench.Marked("alpha", "alpha-4e5f6a7b");

        IReadOnlyList<StorageRootDto> roots = await Soon(bench.Disks().StorageAsync());

        Assert.Equal(["primary", "alpha-4e5f6a7b", "beta-0a1b2c3d"], roots.Select(root => root.Name));
        Assert.Equal([null, "alpha", "beta"], roots.Select(root => root.Folder));
        Assert.All(roots, root => Assert.True(root.TotalBytes > 0));
        Assert.All(roots, root => Assert.True(root.Writable));
    }

    [Fact]
    public async Task ADiskNobodyHasMarkedIsNotAnOutputRootAndNothingIsWrittenOnIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        IReadOnlyList<StorageRootDto> roots = await Soon(bench.Disks().StorageAsync());

        Assert.Equal(["primary"], roots.Select(root => root.Name));
        Assert.False(bench.Room.Probed(disk));
        Assert.Empty(Directory.GetFileSystemEntries(disk));
    }

    [Fact]
    public async Task EveryDiskThatIsListedIsTriedForWritingInItsOwnFolderAndNothingStaysBehind()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        string leftover = Path.Combine(room, ".carina-write-probe.fromadriverthatdied");

        File.WriteAllBytes(leftover, [0]);

        await Soon(bench.Disks().StorageAsync());

        Assert.True(bench.Room.Probed(room));
        Assert.True(bench.Room.Probed(bench.Recordings));
        Assert.Equal([".carina-disk"], Directory.GetFileSystemEntries(room).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ADiskThatHasNotAnsweredInThreeSecondsIsListedWithNoRoomUnderTheNameReadBefore()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await Soon(disks.StorageAsync());
        bench.Room.Hold(Path.GetDirectoryName(room)!);

        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));

        IReadOnlyList<StorageRootDto> roots = await Soon(asked);
        StorageRootDto silent = roots.Single(root => root.Folder is "alpha");

        Assert.Equal(["primary", "alpha-4e5f6a7b"], roots.Select(root => root.Name));
        Assert.Equal(0, silent.TotalBytes);
        Assert.Equal(0, silent.FreeBytes);
        Assert.False(silent.Writable);
        Assert.True(roots[0].TotalBytes > 0);

        bench.Room.Release(Path.GetDirectoryName(room)!);
        await Soon(disks.StorageAsync());
    }

    [Fact]
    public async Task ADiskThatHasNeverAnsweredHasNoNameToBeListedUnder()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        bench.Room.Hold(Path.GetDirectoryName(room)!);

        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));

        Assert.Equal(["primary"], (await Soon(asked)).Select(root => root.Name));

        bench.Room.Release(Path.GetDirectoryName(room)!);
        await Soon(disks.StorageAsync());
    }

    [Fact]
    public async Task ADeclaredRootThatHasNotAnsweredInThreeSecondsIsListedWithNoRoom()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "alpha-4e5f6a7b");
        bench.Room.Hold(bench.Recordings);

        RecordingDisks disks = bench.Disks();
        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));

        IReadOnlyList<StorageRootDto> roots = await Soon(asked);

        Assert.Equal(["primary", "alpha-4e5f6a7b"], roots.Select(root => root.Name));
        Assert.Equal(0, roots[0].TotalBytes);
        Assert.False(roots[0].Writable);
        Assert.True(roots[1].TotalBytes > 0);
        Assert.True(roots[1].Writable);

        bench.Room.Release(bench.Recordings);
        await Soon(disks.StorageAsync());
    }

    [Fact]
    public async Task TheDisksAreMeasuredAtTheSameTimeSoOneThatHangsHoldsUpNoOther()
    {
        using var bench = new DiskBench();
        string alpha = bench.Marked("alpha", "alpha-4e5f6a7b");
        string beta = bench.Marked("beta", "beta-0a1b2c3d");

        bench.Room.Hold(bench.Recordings);
        bench.Room.Hold(alpha);

        Task<IReadOnlyList<StorageRootDto>> asked = bench.Disks().StorageAsync();

        Eventually(() => bench.Room.AskedAbout(beta) is 1, "The second disk waited for the first.");
        Eventually(() => bench.Room.AskedAbout(alpha) is 1, "The first disk waited for the declared root.");
        Assert.False(asked.IsCompleted);

        bench.Room.Release(bench.Recordings);
        bench.Room.Release(alpha);

        Assert.Equal(3, (await Soon(asked)).Count);
    }

    [Fact]
    public async Task ADiskAlreadyOverdueWithItsRoomIsNotWaitedForAgainByTheNextOneWhoAsks()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await Soon(disks.StorageAsync());
        bench.Room.Hold(room);

        Task<IReadOnlyList<StorageRootDto>> first = disks.StorageAsync();

        bench.LetTheLimitPass(disks, first, TimeSpan.FromSeconds(3));
        await Soon(first);

        DateTimeOffset asked = bench.Clock.GetUtcNow();
        IReadOnlyList<StorageRootDto> second = await Soon(disks.StorageAsync());

        Assert.Equal(asked, bench.Clock.GetUtcNow());
        Assert.Equal(0, second.Single(root => root.Folder is "alpha").TotalBytes);
        Assert.True(second.Single(root => root.Name is "primary").TotalBytes > 0);
        Assert.True(disks.MeasurementIsOverdue("alpha-4e5f6a7b"));

        bench.Room.Release(room);
        Eventually(() => !disks.MeasurementIsOverdue("alpha-4e5f6a7b"), "The measurement never ended.");
    }

    [Fact]
    public async Task ADiskStillBeingMeasuredIsNotMeasuredAgainUntilThatEnds()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await Soon(disks.StorageAsync());
        bench.Room.Hold(room);

        Task<IReadOnlyList<StorageRootDto>> first = disks.StorageAsync();

        bench.LetTheLimitPass(disks, first, TimeSpan.FromSeconds(3));
        await Soon(first);

        IReadOnlyList<StorageRootDto> second = await Soon(disks.StorageAsync());

        Assert.Equal(0, second.Single(root => root.Folder is "alpha").TotalBytes);
        Assert.Equal(2, bench.Room.AskedAbout(room));
        Assert.Equal(3, bench.Room.AskedAbout(bench.Recordings));

        bench.Room.Release(room);
        Eventually(() => !disks.MeasurementIsOverdue("alpha-4e5f6a7b"), "The measurement never ended.");

        Assert.True((await Soon(disks.StorageAsync())).Single(root => root.Folder is "alpha").TotalBytes > 0);
        Assert.Equal(3, bench.Room.AskedAbout(room));
    }

    [Fact]
    public async Task ADiskWhoseMeasuringFailsIsListedWithNoRoom()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        bench.Room.Break(room);

        StorageRootDto failed = (await Soon(bench.Disks().StorageAsync())).Single(root => root.Folder is "alpha");

        Assert.Equal("alpha-4e5f6a7b", failed.Name);
        Assert.Equal(0, failed.TotalBytes);
        Assert.Equal(0, failed.FreeBytes);
        Assert.False(failed.Writable);
    }

    [Fact]
    public async Task ADiskThatIsFullIsStillListedSoWhatIsOnItCanBeReached()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");

        bench.Room.Answer(room, new RoomReading(0, 4096, false));

        StorageRootDto full = (await Soon(bench.Disks().StorageAsync())).Single(root => root.Folder is "alpha");

        Assert.Equal(0, full.FreeBytes);
        Assert.Equal(4096, full.TotalBytes);
    }

    [Fact]
    public async Task TwoDisksCarryingOneNameAreBothLeftOut()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "copied-0a1b2c3d");
        bench.Marked("beta", "copied-0a1b2c3d");
        bench.Marked("gamma", "gamma-4e5f6a7b");

        IReadOnlyList<StorageRootDto> roots = await Soon(bench.Disks().StorageAsync());

        Assert.Equal(["primary", "gamma-4e5f6a7b"], roots.Select(root => root.Name));
    }

    [Fact]
    public async Task ADiskCarryingTheNameOfADeclaredRootIsLeftOut()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "primary");

        IReadOnlyList<StorageRootDto> roots = await Soon(bench.Disks().StorageAsync());

        Assert.Null(Assert.Single(roots).Folder);
    }

    [Fact]
    public async Task AMarkedDiskThatCannotBeUsedIsLeftOutAndNotTriedForWriting()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b", filesystem: "vfat");

        IReadOnlyList<StorageRootDto> roots = await Soon(bench.Disks().StorageAsync());

        Assert.Equal(["primary"], roots.Select(root => root.Name));
        Assert.False(bench.Room.Probed(room));
    }

    [Fact]
    public async Task ADiskThatWasUnpluggedIsGoneFromTheNextAnswerAndItsNameLeadsNowhere()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "alpha-4e5f6a7b");

        RecordingDisks disks = bench.Disks();

        Assert.Equal(2, (await Soon(disks.StorageAsync())).Count);
        Assert.True(disks.TryResolve("alpha-4e5f6a7b", out _));

        bench.Unplug("alpha");

        Assert.Equal(["primary"], (await Soon(disks.StorageAsync())).Select(root => root.Name));
        Assert.False(disks.TryResolve("alpha-4e5f6a7b", out _));
    }

    [Fact]
    public async Task AskingForTheRoomIsEnoughToLearnTheNamesOfTheDisks()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        Assert.False(disks.TryResolve("alpha-4e5f6a7b", out _));

        await Soon(disks.StorageAsync());

        Assert.True(disks.TryResolve("alpha-4e5f6a7b", out string? directory));
        Assert.Equal(room, directory);
    }

    [Fact]
    public async Task AMeasurementIsOverdueOnlyOnceItHasRunForTheThreeSecondsAnAnswerWaits()
    {
        using var bench = new DiskBench();
        string room = bench.Marked("alpha", "alpha-4e5f6a7b");
        RecordingDisks disks = bench.Disks();

        await Soon(disks.StorageAsync());

        Assert.False(disks.MeasurementIsOverdue("alpha-4e5f6a7b"));

        bench.Room.Hold(room);

        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        Eventually(() => bench.Room.AskedAbout(room) is 2, "The disk was never measured again.");
        Assert.False(disks.MeasurementIsOverdue("alpha-4e5f6a7b"));

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));
        await Soon(asked);

        Assert.True(disks.MeasurementIsOverdue("alpha-4e5f6a7b"));
        Assert.False(disks.MeasurementIsOverdue("primary"));
        Assert.False(disks.MeasurementIsOverdue("nobody"));
        Assert.False(disks.MeasurementIsOverdue(null));

        bench.Room.Release(room);

        Eventually(() => !disks.MeasurementIsOverdue("alpha-4e5f6a7b"), "The measurement never ended.");
    }

    [Fact]
    public async Task LookingAtTheDisksStopsWaitingAtThreeSecondsSoOneThatHangsDoesNotHoldUpTheStart()
    {
        using var bench = new DiskBench();
        string silent = bench.Marked("alpha", "alpha-4e5f6a7b");
        string answering = bench.Marked("beta", "beta-0a1b2c3d");
        RecordingDisks disks = bench.Disks();

        bench.Room.Hold(Path.GetDirectoryName(silent)!);

        Task looking = disks.LookAsync();

        bench.LetTheLimitPass(disks, looking, TimeSpan.FromSeconds(3));
        await looking.WaitAsync(Patience);

        Assert.True(disks.TryResolve("beta-0a1b2c3d", out string? directory));
        Assert.Equal(answering, directory);
        Assert.False(disks.TryResolve("alpha-4e5f6a7b", out _));

        bench.Room.Release(Path.GetDirectoryName(silent)!);
        await Soon(disks.StorageAsync());

        Assert.True(disks.TryResolve("alpha-4e5f6a7b", out _));
    }

    [Fact]
    public async Task TheAnswerOverTheSocketCarriesTheFolderOfEachDiskAndNoneForADeclaredRoot()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "alpha-4e5f6a7b");
        bench.Disk("beta");

        await using DriverUnderTest driver = await bench.Driver();
        using HttpClient client = driver.Client();
        using HttpResponseMessage response = await client.GetAsync(
            DriverEndpoints.Storage,
            new CancellationTokenSource(Patience).Token
        );

        IReadOnlyList<StorageRootDto>? roots = await DriverUnderTest.Read(
            response,
            DriverJson.Context.IReadOnlyListStorageRootDto
        );

        Assert.NotNull(roots);
        Assert.Equal(["primary", "alpha-4e5f6a7b"], roots.Select(root => root.Name));
        Assert.Equal([null, "alpha"], roots.Select(root => root.Folder));
        Assert.All(roots, root => Assert.True(root.Writable));
    }

    [Fact]
    public async Task ATableOfMountsThatCannotBeReadOnceDoesNotMakeTheDisksForgotten()
    {
        using var bench = new DiskBench();

        bench.Marked("alpha", "alpha-4e5f6a7b");

        var table = new SometimesUnreadable(bench.Table);
        var disks = new RecordingDisks(bench.Configuration, table, room: bench.Room, clock: bench.Clock);

        await Soon(disks.StorageAsync());
        table.Unreadable = true;
        await Soon(disks.StorageAsync());
        await Soon(disks.DisksAsync());
        await disks.LookAsync().WaitAsync(Patience);

        Assert.True(disks.TryResolve("alpha-4e5f6a7b", out _));
        Assert.Contains("alpha-4e5f6a7b", disks.Names);

        table.Unreadable = false;

        Assert.Contains(await Soon(disks.StorageAsync()), root => root.Folder is "alpha");
    }

    [Fact]
    public async Task ARecordingStartsOnADeclaredRootWhoseMeasurementHasNotFinished()
    {
        using var bench = new DiskBench();
        RecordingDisks disks = bench.Disks();
        var manager = new TunerSessionManager(
            bench.Configuration,
            new CountingTunerDeviceFactory(),
            bench.Clock,
            NullLogger<TunerSessionManager>.Instance,
            disks: disks
        );

        await Soon(disks.StorageAsync());
        bench.Room.Hold(bench.Recordings);

        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));
        await Soon(asked);

        Assert.True(disks.MeasurementIsOverdue("primary"));

        SessionStart started = await Soon(
            manager.BeginAsync(DriverUnderTest.Recording("slow-root", bench.Clock.GetUtcNow().AddMinutes(5), "primary", "kept-1"))
        );

        Assert.True(started.TryGetSession(out TunerSession? session));
        Assert.True(File.Exists(Path.Combine(bench.Recordings, RecordingFile.Of("kept-1"))));
        session.Stop();
        session.WaitForEnd(Patience);

        bench.Room.Release(bench.Recordings);
        Eventually(() => !disks.MeasurementIsOverdue("primary"), "The measurement never ended.");
    }

    [Fact]
    public async Task ARecordingIsRefusedAtOnceOnADiskWhoseMeasurementHasNotFinished()
    {
        using var bench = new DiskBench();
        string held = bench.Marked("alpha", "alpha-4e5f6a7b");
        string name = "alpha-4e5f6a7b";
        string other = "primary";
        RecordingDisks disks = bench.Disks();
        var factory = new CountingTunerDeviceFactory();
        var manager = new TunerSessionManager(
            bench.Configuration,
            factory,
            bench.Clock,
            NullLogger<TunerSessionManager>.Instance,
            disks: disks
        );

        await Soon(disks.StorageAsync());
        bench.Room.Hold(held);

        Task<IReadOnlyList<StorageRootDto>> asked = disks.StorageAsync();

        bench.LetTheLimitPass(disks, asked, TimeSpan.FromSeconds(3));
        await Soon(asked);

        SessionStart refused = await Soon(
            manager.BeginAsync(DriverUnderTest.Recording("held-back", bench.Clock.GetUtcNow().AddMinutes(5), name, "kept-1"))
        );

        Assert.Equal(SessionRefusal.OutputUnavailable, refused.Refusal);
        Assert.Contains(name, refused.Detail, StringComparison.Ordinal);
        Assert.Equal(0, factory.Created);
        Assert.False(File.Exists(Path.Combine(held, RecordingFile.Of("kept-1"))));

        SessionStart elsewhere = await Soon(
            manager.BeginAsync(DriverUnderTest.Recording("elsewhere", bench.Clock.GetUtcNow().AddMinutes(5), other, "kept-2"))
        );

        Assert.True(elsewhere.TryGetSession(out TunerSession? going));
        going.Stop();
        going.WaitForEnd(Patience);

        bench.Room.Release(held);
        Eventually(() => !disks.MeasurementIsOverdue(name), "The measurement never ended.");

        SessionStart started = await Soon(
            manager.BeginAsync(DriverUnderTest.Recording("held-back", bench.Clock.GetUtcNow().AddMinutes(5), name, "kept-1"))
        );

        Assert.True(started.TryGetSession(out TunerSession? session));
        Assert.True(File.Exists(Path.Combine(held, RecordingFile.Of("kept-1"))));
        session.Stop();
        session.WaitForEnd(Patience);
    }

    private sealed class SometimesUnreadable(IMountTable table) : IMountTable
    {
        public bool Unreadable { get; set; }

        public string Read() =>
            Unreadable ? throw new IOException("The table of mounts is not read just now.") : table.Read();
    }

    private sealed class CountingTunerDeviceFactory : ITunerDeviceFactory
    {
        private int created;

        public int Created => Volatile.Read(ref created);

        public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold)
        {
            Interlocked.Increment(ref created);

            return new ScriptedTunerDevice();
        }
    }
}
