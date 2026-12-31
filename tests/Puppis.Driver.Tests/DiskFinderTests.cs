using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Disks;

namespace Puppis.Driver.Tests;

public sealed class DiskFinderTests
{
    private const string Folder = "/srv/disks";

    private static readonly OutputRootSettings[] Primary = [new("primary", "/srv/recordings")];

    private static readonly string[] Machine =
    [
        Mount(20, 1, "0:40", "/", "/", "overlay"),
        Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
        Mount(22, 20, "8:1", "/data/disks", Folder),
    ];

    private static string Mount(
        int id,
        int parent,
        string device,
        string root,
        string mountPoint,
        string filesystem = "ext4",
        string options = "rw,relatime",
        string optional = "master:1"
    ) =>
        $"{id} {parent} {device} {root} {mountPoint} {options} {optional} - {filesystem} /dev/source rw";

    private static string Table(params string[] lines) => string.Join('\n', [.. Machine, .. lines]) + "\n";

    private static IReadOnlyList<FoundDisk> Found(string table, string? folder = Folder) =>
        DiskFinder.Find(table, folder, Primary);

    [Fact]
    public void AMountDirectlyUnderTheFolderOnADeviceOfItsOwnIsADisk()
    {
        FoundDisk disk = Assert.Single(Found(Table(Mount(30, 22, "8:17", "/", "/srv/disks/alpha"))));

        Assert.Equal("alpha", disk.Folder);
        Assert.Equal("/srv/disks/alpha", disk.MountPoint);
        Assert.Equal("ext4", disk.Filesystem);
        Assert.False(disk.ReadOnly);
        Assert.Null(disk.Problem);
    }

    [Fact]
    public void EveryDiskUnderTheFolderIsFoundInTheOrderOfItsName()
    {
        IReadOnlyList<FoundDisk> disks = Found(
            Table(
                Mount(31, 22, "8:33", "/", "/srv/disks/beta"),
                Mount(30, 22, "8:17", "/", "/srv/disks/alpha")
            )
        );

        Assert.Equal(["alpha", "beta"], disks.Select(disk => disk.Folder));
    }

    [Fact]
    public void AFolderNothingIsMountedOnIsNotADisk()
    {
        Assert.Empty(Found(Table()));
    }

    [Fact]
    public void AMountDeeperThanTheFolderOrBesideItIsNotADisk()
    {
        Assert.Empty(
            Found(
                Table(
                    Mount(30, 22, "8:17", "/", "/srv/disks/alpha/inner"),
                    Mount(31, 20, "8:33", "/", "/srv/disks-old/beta"),
                    Mount(32, 20, "8:49", "/", "/srv/other")
                )
            )
        );
    }

    [Fact]
    public void AMountOnTheDeviceTheFolderItselfIsOnIsNotADisk()
    {
        Assert.Empty(Found(Table(Mount(30, 22, "8:1", "/data/elsewhere", "/srv/disks/alpha"))));
    }

    [Fact]
    public void AnAutomountPointWithNothingMountedOnItIsNotADisk()
    {
        Assert.Empty(Found(Table(Mount(30, 22, "0:55", "/", "/srv/disks/alpha", "autofs"))));
    }

    [Fact]
    public void AnAutomountPointIsADiskOnceSomethingIsMountedOnIt()
    {
        FoundDisk disk = Assert.Single(
            Found(
                Table(
                    Mount(30, 22, "0:55", "/", "/srv/disks/alpha", "autofs"),
                    Mount(31, 30, "8:17", "/", "/srv/disks/alpha")
                )
            )
        );

        Assert.Equal("ext4", disk.Filesystem);
    }

    [Theory]
    [InlineData(@"/srv/disks/my\040disk", "my disk")]
    [InlineData(@"/srv/disks/tab\011bed", "tab\tbed")]
    [InlineData(@"/srv/disks/back\134slash", @"back\slash")]
    [InlineData("/srv/disks/録画用", "録画用")]
    public void AFolderNameIsReadAsItIsOnDiskAndNotAsTheTableEscapesIt(string written, string folder)
    {
        FoundDisk disk = Assert.Single(Found(Table(Mount(30, 22, "8:17", "/", written))));

        Assert.Equal(folder, disk.Folder);
        Assert.Equal(Folder + "/" + folder, disk.MountPoint);
    }

    [Fact]
    public void OfTwoMountsOnOneFolderTheLaterIsTheOneThatIsSeen()
    {
        FoundDisk disk = Assert.Single(
            Found(
                Table(
                    Mount(30, 22, "8:17", "/", "/srv/disks/alpha"),
                    Mount(31, 30, "8:33", "/", "/srv/disks/alpha", "xfs")
                )
            )
        );

        Assert.Equal("xfs", disk.Filesystem);
    }

    [Fact]
    public void AMountLaidOverTheFolderOnItsOwnDeviceLeavesNoDisk()
    {
        Assert.Empty(
            Found(
                Table(
                    Mount(30, 22, "8:17", "/", "/srv/disks/alpha"),
                    Mount(31, 30, "8:1", "/data/elsewhere", "/srv/disks/alpha")
                )
            )
        );
    }

    [Fact]
    public void AMountLaidOverTheFolderHidesTheDisksThatWereUnderIt()
    {
        Assert.Empty(
            Found(
                Table(
                    Mount(30, 22, "8:17", "/", "/srv/disks/alpha"),
                    Mount(31, 20, "0:60", "/", Folder, "tmpfs")
                )
            )
        );
    }

    [Fact]
    public void AMountListedAfterWhatIsMountedOnItHidesNothing()
    {
        string table = string.Join(
            '\n',
            Mount(30, 22, "8:17", "/", "/srv/disks/alpha"),
            Mount(22, 20, "8:1", "/data/disks", Folder),
            Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
            Mount(20, 1, "0:40", "/", "/", "overlay")
        );

        Assert.Equal("alpha", Assert.Single(Found(table)).Folder);
    }

    [Fact]
    public void ADiskOnTheDeviceOfADeclaredRootSharesADisk()
    {
        FoundDisk disk = Assert.Single(
            DiskFinder.Find(
                Table(
                    Mount(29, 20, "8:17", "/keep", "/srv/archive"),
                    Mount(30, 22, "8:17", "/", "/srv/disks/alpha")
                ),
                Folder,
                [.. Primary, new OutputRootSettings("archive", "/srv/archive")]
            )
        );

        Assert.Equal(DiskProblems.SharesADisk, disk.Problem);
    }

    [Fact]
    public void ADiskThatWasThereBeforeTheStartIsSeenToLieInsideADeclaredRoot()
    {
        string table = string.Join(
            '\n',
            Mount(20, 1, "0:40", "/", "/", "overlay"),
            Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
            Mount(23, 21, "8:17", "/", "/srv/recordings/disks/alpha"),
            Mount(22, 20, "8:1", "/data/recordings/disks", Folder),
            Mount(30, 22, "8:17", "/", "/srv/disks/alpha")
        );

        FoundDisk disk = Assert.Single(Found(table));

        Assert.Equal("alpha", disk.Folder);
        Assert.Equal(DiskProblems.InsideAnotherPlace, disk.Problem);
    }

    [Fact]
    public void ADiskMountedAfterTheStartIsSeenToLieInsideADeclaredRootToo()
    {
        string table = string.Join(
            '\n',
            Mount(20, 1, "0:40", "/", "/", "overlay"),
            Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
            Mount(22, 20, "8:1", "/data/recordings/disks", Folder),
            Mount(30, 22, "8:17", "/", "/srv/disks/alpha")
        );

        Assert.Equal(DiskProblems.InsideAnotherPlace, Assert.Single(Found(table)).Problem);
    }

    [Fact]
    public void AFolderBesideADeclaredRootOnTheSameDeviceIsNotInsideIt()
    {
        string table = string.Join(
            '\n',
            Mount(20, 1, "0:40", "/", "/", "overlay"),
            Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
            Mount(22, 20, "8:1", "/data/recordings-disks", Folder),
            Mount(30, 22, "8:17", "/", "/srv/disks/alpha")
        );

        Assert.Null(Assert.Single(Found(table)).Problem);
    }

    [Fact]
    public void ADiskUnderAFolderThatIsItselfUnderADeclaredRootLiesInsideIt()
    {
        string table = string.Join(
            '\n',
            Mount(20, 1, "0:40", "/", "/", "overlay"),
            Mount(21, 20, "8:1", "/data/recordings", "/srv/recordings"),
            Mount(30, 21, "8:17", "/", "/srv/recordings/disks/alpha")
        );

        Assert.Equal(
            DiskProblems.InsideAnotherPlace,
            Assert.Single(Found(table, "/srv/recordings/disks")).Problem
        );
    }

    [Theory]
    [InlineData("vfat")]
    [InlineData("msdos")]
    public void ADiskWhoseFilesStopAtFourGigabytesSaysSo(string filesystem)
    {
        FoundDisk disk = Assert.Single(
            Found(Table(Mount(30, 22, "8:17", "/", "/srv/disks/alpha", filesystem)))
        );

        Assert.Equal(filesystem, disk.Filesystem);
        Assert.Equal(DiskProblems.FilesUpTo4GB, disk.Problem);
    }

    [Theory]
    [InlineData("ro,relatime", "rw", true)]
    [InlineData("rw,relatime", "ro,errors=remount-ro", true)]
    [InlineData("rw,relatime", "rw", false)]
    [InlineData("rw,errors=remount-ro", "rw,errors=remount-ro", false)]
    public void ADiskMountedReadOnlyIsSeenToBe(string options, string superOptions, bool readOnly)
    {
        string line = $"30 22 8:17 / /srv/disks/alpha {options} shared:4 - ext4 /dev/source {superOptions}";

        Assert.Equal(readOnly, Assert.Single(Found(Table(line))).ReadOnly);
    }

    [Theory]
    [InlineData("")]
    [InlineData("shared:4")]
    [InlineData("shared:4 master:1 propagate_from:2")]
    public void ALineIsReadWhateverOptionalFieldsItCarries(string optional)
    {
        string line = $"30 22 8:17 / /srv/disks/alpha rw {optional} - ext4 /dev/source rw".Replace(
            "  ",
            " ",
            StringComparison.Ordinal
        );

        Assert.Equal("alpha", Assert.Single(Found(Table(line))).Folder);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a mount table at all")]
    [InlineData("30 22 8:17 / /srv/disks/alpha rw")]
    [InlineData("30 22 8:17 / /srv/disks/alpha rw shared:4 -")]
    [InlineData("thirty 22 8:17 / /srv/disks/alpha rw shared:4 - ext4 /dev/source rw")]
    [InlineData("30 22 8:17 / srv/disks/alpha rw shared:4 - ext4 /dev/source rw")]
    public void ALineThatIsNotOneOfTheTablesIsPassedOver(string line)
    {
        Assert.Empty(Found(Table(line)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/srv/nowhere")]
    public void WithNoFolderOrOneNothingIsMountedUnderThereAreNoDisks(string? folder)
    {
        Assert.Empty(Found(Table(Mount(30, 22, "8:17", "/", "/srv/disks/alpha")), folder));
    }

    [Fact]
    public void AFolderWrittenWithATrailingSlashFindsTheSameDisks()
    {
        Assert.Equal(
            "alpha",
            Assert.Single(Found(Table(Mount(30, 22, "8:17", "/", "/srv/disks/alpha")), Folder + "/")).Folder
        );
    }
}
