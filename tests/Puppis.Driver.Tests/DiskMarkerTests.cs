using System.Net.Sockets;
using System.Text.RegularExpressions;

using Puppis.Contracts;
using Puppis.Driver.Disks;

namespace Puppis.Driver.Tests;

public sealed partial class DiskMarkerTests
{
    [Theory]
    [InlineData("alpha", "alpha")]
    [InlineData("my disk 1", "mydisk1")]
    [InlineData("Shelf_2-b", "Shelf_2-b")]
    [InlineData("録画用 A", "A")]
    [InlineData("a.b..c", "abc")]
    public void ANameKeepsTheLettersDigitsHyphensAndUnderscoresOfTheFolder(string folder, string kept)
    {
        string name = DiskMarker.NameFor(folder);

        Assert.StartsWith(kept + "-", name, StringComparison.Ordinal);
        Assert.Matches(Tail(), name[kept.Length..]);
        Assert.True(WireName.IsUsable(name), name);
    }

    [Theory]
    [InlineData("録画用")]
    [InlineData("   ")]
    [InlineData("...")]
    public void AFolderThatLeavesNothingToKeepIsCalledADisk(string folder)
    {
        Assert.Matches(new Regex("^disk-[0-9a-f]{8}$"), DiskMarker.NameFor(folder));
    }

    [Fact]
    public void ALongFolderNameIsCutAtFortyCharactersSoTheNameStaysOneTheContractAllows()
    {
        string name = DiskMarker.NameFor(new string('a', 120));

        Assert.Equal(DiskMarker.KeptCharacters + 1 + DiskMarker.RandomCharacters, name.Length);
        Assert.True(WireName.IsUsable(name), name);
    }

    [Fact]
    public void TwoNamesForOneFolderDiffer()
    {
        Assert.NotEqual(DiskMarker.NameFor("alpha"), DiskMarker.NameFor("alpha"));
    }

    [Fact]
    public void ADiskNobodyHasPreparedCarriesNoMark()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Assert.Equal(DiskMark.None, DiskMarker.Read(disk));
        Assert.Empty(Directory.GetFileSystemEntries(disk));
    }

    [Fact]
    public void AMarkIsNeverWrittenOverOneThatIsAlreadyThere()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");

        Assert.ThrowsAny<IOException>(() => DiskMarker.Write(disk, "alpha-4e5f6a7b"));

        Assert.Equal(DiskMark.Named("alpha-0a1b2c3d"), DiskMarker.Read(disk));
        Assert.Equal(
            [".carina-disk"],
            Directory.GetFileSystemEntries(Path.Combine(disk, "carina")).Select(Path.GetFileName)
        );
    }

    [Fact]
    public void WritingTheMarkMakesTheFolderAndTheOneLineFileInIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        DiskMarker.Write(disk, "alpha-0a1b2c3d");

        Assert.Equal(["carina"], Directory.GetFileSystemEntries(disk).Select(Path.GetFileName));
        Assert.Equal(
            [".carina-disk"],
            Directory.GetFileSystemEntries(Path.Combine(disk, "carina")).Select(Path.GetFileName)
        );
        Assert.Equal("alpha-0a1b2c3d\n", File.ReadAllText(Path.Combine(disk, "carina", ".carina-disk")));
        Assert.Equal(DiskMark.Named("alpha-0a1b2c3d"), DiskMarker.Read(disk));
        Assert.Equal(Path.Combine(disk, "carina"), DiskMarker.DirectoryOn(disk));
    }

    [Fact]
    public void AFolderLeftEmptyByAWriteThatNeverFinishedIsStillUnmarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));

        Assert.Equal(DiskMark.None, DiskMarker.Read(disk));
    }

    [Fact]
    public void AHalfWrittenMarkBesideNothingElseIsStillUnmarked()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllText(Path.Combine(disk, "carina", "..carina-disk.0123456789abcdef0123456789abcdef"), "alp");

        Assert.Equal(DiskMark.None, DiskMarker.Read(disk));
    }

    [Theory]
    [InlineData("a-recording.ts")]
    [InlineData("notes")]
    public void AFolderThatAlreadyHoldsSomethingElseIsTaken(string other)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllBytes(Path.Combine(disk, "carina", other), [0x47]);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AFileWhereTheFolderWouldGoIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        File.WriteAllBytes(Path.Combine(disk, "carina"), [0x47]);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("two words\n")]
    [InlineData("../elsewhere\n")]
    [InlineData(".hidden\n")]
    [InlineData("first\nsecond\n")]
    public void AMarkThatDoesNotCarryOneUsableNameIsTakenRatherThanReplaced(string written)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllText(Path.Combine(disk, "carina", ".carina-disk"), written);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AMarkFarLongerThanANameIsTakenWithoutBeingReadWhole()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllText(Path.Combine(disk, "carina", ".carina-disk"), new string('a', 4096));

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AMarkWrittenWithoutTheLineEndIsReadAllTheSame()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(Path.Combine(disk, "carina"));
        File.WriteAllText(Path.Combine(disk, "carina", ".carina-disk"), "alpha-0a1b2c3d");

        Assert.Equal(DiskMark.Named("alpha-0a1b2c3d"), DiskMarker.Read(disk));
    }

    private static string MarkIn(string disk) =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(disk, "carina")).FullName, ".carina-disk");

    [Fact]
    public void AMarkThatIsALinkToAFileCarryingANameIsTakenAndTheLinkIsNotFollowed()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Path.Combine(bench.Root, "elsewhere");

        File.WriteAllText(elsewhere, "alpha-0a1b2c3d\n");
        File.CreateSymbolicLink(MarkIn(disk), elsewhere);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AMarkThatIsALinkToNothingIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        File.CreateSymbolicLink(MarkIn(disk), Path.Combine(bench.Root, "nothing-here"));

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public async Task AMarkThatIsAPipeIsTakenWithoutWaitingForAnybodyToWriteToIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string mark = MarkIn(disk);

        OddEntries.Pipe(mark);

        Assert.Equal(DiskMark.Taken, await OddEntries.WithoutWaitingOn(mark, () => DiskMarker.Read(disk)));
    }

    [Fact]
    public void AMarkThatIsASocketIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        socket.Bind(new UnixDomainSocketEndPoint(MarkIn(disk)));

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AFolderWhereTheMarkWouldBeIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateDirectory(MarkIn(disk));

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    [InlineData(128, false)]
    [InlineData(129, false)]
    public void AMarkIsANameOnlyUpToTheLengthANameMayHave(int characters, bool named)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        File.WriteAllText(MarkIn(disk), new string('a', characters) + "\n");

        Assert.Equal(named ? DiskMark.Named(new string('a', characters)) : DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AFolderThatIsALinkOutOfTheDiskIsTakenEvenWhenAMarkLiesBehindIt()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Directory.CreateDirectory(Path.Combine(bench.Root, "elsewhere")).FullName;

        File.WriteAllText(Path.Combine(elsewhere, ".carina-disk"), "alpha-0a1b2c3d\n");
        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), elsewhere);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Fact]
    public void AFolderThatIsALinkToAnEmptyFolderIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Directory.CreateDirectory(Path.Combine(bench.Root, "elsewhere")).FullName;

        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), elsewhere);

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public void AFolderThatIsALinkToNothingIsTaken()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), Path.Combine(bench.Root, "nothing-here"));

        Assert.Equal(DiskMark.Taken, DiskMarker.Read(disk));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMarkIsNotWrittenThroughAFolderThatIsALink(bool toSomething)
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");
        string elsewhere = Path.Combine(bench.Root, "elsewhere");
        string below = Directory.CreateDirectory(Path.Combine(bench.Root, "below")).FullName;

        Directory.CreateSymbolicLink(Path.Combine(disk, "carina"), toSomething ? below : elsewhere);

        Assert.ThrowsAny<IOException>(() => DiskMarker.Write(disk, "alpha-0a1b2c3d"));

        Assert.Empty(Directory.GetFileSystemEntries(below));
        Assert.False(Path.Exists(elsewhere));
        Assert.Equal(["carina"], Directory.GetFileSystemEntries(disk).Select(Path.GetFileName));
    }

    [Fact]
    public void TheMarkIsNotWrittenWhereAFileStandsInPlaceOfTheFolder()
    {
        using var bench = new DiskBench();
        string disk = bench.Disk("alpha");

        File.WriteAllBytes(Path.Combine(disk, "carina"), [0x47]);

        Assert.ThrowsAny<IOException>(() => DiskMarker.Write(disk, "alpha-0a1b2c3d"));

        Assert.Equal([0x47], File.ReadAllBytes(Path.Combine(disk, "carina")));
    }

    [GeneratedRegex("^-[0-9a-f]{8}$")]
    private static partial Regex Tail();
}
