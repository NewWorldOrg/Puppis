using System.Net.Sockets;

using Puppis.Driver.Ipc;

namespace Puppis.Driver.Tests;

public sealed class UnixFileTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("carina-unixfile-").FullName;
    private readonly List<Socket> left = [];

    public void Dispose()
    {
        foreach (Socket socket in left)
        {
            socket.Dispose();
        }

        Directory.Delete(root, recursive: true);
    }

    private string At(string name) => Path.Combine(root, name);

    private Socket LeaveBoundSocket(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        left.Add(socket);

        return socket;
    }

    [Fact]
    public void APathWithNothingOnItIsMissing()
    {
        Assert.Equal(UnixPathKind.Missing, UnixFile.Inspect(At("absent")).Kind);
    }

    [Fact]
    public void APathBelowAFileIsMissing()
    {
        string file = At("file");
        File.WriteAllText(file, "x");

        Assert.Equal(UnixPathKind.Missing, UnixFile.Inspect(Path.Combine(file, "below")).Kind);
    }

    [Fact]
    public void AnOrdinaryFileIsNotASocket()
    {
        string file = At("ordinary");
        File.WriteAllText(file, "x");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        UnixEntry entry = UnixFile.Inspect(file);

        Assert.Equal(UnixPathKind.Other, entry.Kind);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, entry.Permissions);
        Assert.Equal(UnixFile.CurrentUserId(), entry.UserId);
    }

    [Fact]
    public void ABoundSocketIsASocket()
    {
        string path = At("bound.sock");
        LeaveBoundSocket(path).Listen(1);

        Assert.Equal(UnixPathKind.Socket, UnixFile.Inspect(path).Kind);
    }

    [Fact]
    public void ASocketNobodyListensOnIsStillASocket()
    {
        string path = At("stale.sock");
        LeaveBoundSocket(path);

        Assert.Equal(UnixPathKind.Socket, UnixFile.Inspect(path).Kind);
    }

    [Fact]
    public void ADirectoryIsNotASocket()
    {
        string path = At("directory");
        Directory.CreateDirectory(path);

        Assert.NotEqual(UnixPathKind.Socket, UnixFile.Inspect(path).Kind);
    }

    [Fact]
    public void TheModeAndTheOwnerAreReadTogether()
    {
        string file = At("owned");
        File.WriteAllText(file, "x");
        File.SetUnixFileMode(
            file,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
        );

        UnixEntry entry = UnixFile.Inspect(file);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            entry.Permissions
        );
        Assert.Equal(UnixFile.CurrentGroupId(), entry.GroupId);
    }

    [Fact]
    public void AFileIsGivenToAGroupThisProcessBelongsTo()
    {
        string file = At("given");
        File.WriteAllText(file, "x");

        Assert.True(UnixFile.TryGiveToGroup(file, UnixFile.CurrentGroupId(), out string? problem));
        Assert.Empty(problem);
        Assert.Equal(UnixFile.CurrentGroupId(), UnixFile.Inspect(file).GroupId);
    }

    [Fact]
    public void GivingAwayAFileThatIsNotThereSaysWhy()
    {
        Assert.False(UnixFile.TryGiveToGroup(At("absent"), UnixFile.CurrentGroupId(), out string? problem));
        Assert.NotEmpty(problem);
    }

    [Fact]
    public void AFolderAndALinkToItAreOneEntry()
    {
        string folder = Directory.CreateDirectory(At("folder")).FullName;
        string link = Directory.CreateSymbolicLink(At("link"), folder).FullName;

        Assert.True(UnixFile.IsTheSameEntry(folder, link));
        Assert.True(UnixFile.IsTheSameEntry(folder, folder + "/"));
        Assert.True(UnixFile.IsTheSameEntry(folder, Path.Combine(folder, "..", "folder")));
    }

    [Fact]
    public void AFileReachedThroughTwoNamesOfItsFolderIsOneEntry()
    {
        string folder = Directory.CreateDirectory(At("folder")).FullName;
        string link = Directory.CreateSymbolicLink(At("link"), folder).FullName;

        File.WriteAllText(Path.Combine(folder, "file"), "x");

        Assert.True(UnixFile.IsTheSameEntry(Path.Combine(folder, "file"), Path.Combine(link, "file")));
    }

    [Fact]
    public void TwoFoldersAndTwoFilesWithTheSameContentAreNotOneEntry()
    {
        string one = Directory.CreateDirectory(At("one")).FullName;
        string other = Directory.CreateDirectory(At("other")).FullName;

        File.WriteAllText(Path.Combine(one, "file"), "x");
        File.WriteAllText(Path.Combine(other, "file"), "x");

        Assert.False(UnixFile.IsTheSameEntry(one, other));
        Assert.False(UnixFile.IsTheSameEntry(Path.Combine(one, "file"), Path.Combine(other, "file")));
    }

    [Fact]
    public void APathWithNothingOnItIsTheSameEntryAsNothingElse()
    {
        string folder = Directory.CreateDirectory(At("folder")).FullName;

        Assert.False(UnixFile.IsTheSameEntry(folder, At("absent")));
        Assert.False(UnixFile.IsTheSameEntry(At("absent"), At("gone")));
    }

    private UnixFile.HeldFolder Held(string name = "folder") => UnixFile.HoldOwnFolder(root, name);

    private string In(string name, string folder = "folder") =>
        Path.Combine(Directory.CreateDirectory(At(folder)).FullName, name);

    [Fact]
    public void AFolderOfAFolderIsHeldAndReachedThroughWhatHoldsIt()
    {
        File.WriteAllBytes(In("file"), [1, 2, 3]);

        using UnixFile.HeldFolder held = Held();

        Assert.Equal(UnixEntryKind.Directory, held.Kind);
        Assert.Equal(["file"], Directory.GetFileSystemEntries(held.Path).Select(Path.GetFileName));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(held.Path, "file")));
    }

    [Fact]
    public void AFolderThatIsNotThereOrWhoseHolderIsNotAFolderIsMissing()
    {
        File.WriteAllText(At("file"), "x");

        using UnixFile.HeldFolder absent = Held("absent");
        using UnixFile.HeldFolder belowNothing = UnixFile.HoldOwnFolder(At("absent"), "folder");
        using UnixFile.HeldFolder belowAFile = UnixFile.HoldOwnFolder(At("file"), "folder");

        Assert.Equal(UnixEntryKind.Missing, absent.Kind);
        Assert.Equal(UnixEntryKind.Missing, belowNothing.Kind);
        Assert.Equal(UnixEntryKind.Missing, belowAFile.Kind);
        Assert.Throws<InvalidOperationException>(() => absent.Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkWhereTheFolderWouldBeIsNotHeld(bool toAFolder)
    {
        Directory.CreateDirectory(At("elsewhere"));
        Directory.CreateSymbolicLink(At("folder"), toAFolder ? At("elsewhere") : At("absent"));

        using UnixFile.HeldFolder held = Held();

        Assert.Equal(UnixEntryKind.Other, held.Kind);
    }

    [Fact]
    public async Task AFileOrAPipeWhereTheFolderWouldBeIsNotHeldAndThePipeIsNotWaitedOn()
    {
        File.WriteAllText(At("file"), "x");
        OddEntries.Pipe(At("pipe"));

        using UnixFile.HeldFolder file = Held("file");
        using UnixFile.HeldFolder pipe = await OddEntries.WithoutWaitingOn(At("pipe"), () => Held("pipe"));

        Assert.Equal(UnixEntryKind.Other, file.Kind);
        Assert.Equal(UnixEntryKind.Other, pipe.Kind);
    }

    [Fact]
    public void AFolderOnAnotherDeviceThanWhatHoldsItIsNotHeld()
    {
        using UnixFile.HeldFolder held = UnixFile.HoldOwnFolder("/", "proc");

        Assert.True(Directory.Exists("/proc/self"), "This test needs /proc, which every Linux machine mounts as a filesystem of its own.");
        Assert.Equal(UnixEntryKind.Other, held.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("folder/below")]
    [InlineData("/folder")]
    public void AFolderIsAskedForByItsNameAndNeverByAPath(string name)
    {
        Directory.CreateDirectory(Path.Combine(At("folder"), "below"));

        Assert.ThrowsAny<ArgumentException>(() => Held(name));

        using UnixFile.HeldFolder held = Held();

        Assert.ThrowsAny<ArgumentException>(() => held.ReadRegularFile(name, 8));
    }

    [Fact]
    public void AHeldFolderStaysTheSameFolderWhenALinkTakesItsName()
    {
        File.WriteAllBytes(In("file"), [1, 2, 3]);
        File.WriteAllBytes(In("file", "elsewhere"), [9]);

        using UnixFile.HeldFolder held = Held();

        Directory.Move(At("folder"), At("moved"));
        Directory.CreateSymbolicLink(At("folder"), At("elsewhere"));

        Assert.Equal([1, 2, 3], held.ReadRegularFile("file", 8).Bytes);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(held.Path, "file")));
    }

    [Fact]
    public void AHeldFolderIsLetGoOnceAndReachesNothingAfterwards()
    {
        Directory.CreateDirectory(At("folder"));

        UnixFile.HeldFolder held = Held();

        held.Dispose();
        held.Dispose();

        Assert.Throws<InvalidOperationException>(() => held.Path);
        Assert.Throws<InvalidOperationException>(() => held.ReadRegularFile("file", 8));
    }

    [Fact]
    public void AnOrdinaryFileIsReadFromItsStart()
    {
        File.WriteAllBytes(In("file"), [1, 2, 3]);

        using UnixFile.HeldFolder held = Held();
        UnixReading read = held.ReadRegularFile("file", 8);

        Assert.Equal(UnixEntryKind.RegularFile, read.Kind);
        Assert.Equal([1, 2, 3], read.Bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void NoMoreIsReadOfAFileThanWasAskedFor(int atMost)
    {
        File.WriteAllBytes(In("file"), [1, 2, 3, 4, 5, 6, 7, 8]);

        using UnixFile.HeldFolder held = Held();
        UnixReading read = held.ReadRegularFile("file", atMost);

        Assert.Equal(UnixEntryKind.RegularFile, read.Kind);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }[..atMost], read.Bytes);
    }

    [Fact]
    public void AnEmptyFileIsReadAsNothing()
    {
        File.WriteAllBytes(In("file"), []);

        using UnixFile.HeldFolder held = Held();

        Assert.Equal(UnixEntryKind.RegularFile, held.ReadRegularFile("file", 8).Kind);
        Assert.Empty(held.ReadRegularFile("file", 8).Bytes);
    }

    [Fact]
    public void AFileThatIsNotThereIsMissingWhenItIsRead()
    {
        Directory.CreateDirectory(At("folder"));

        using UnixFile.HeldFolder held = Held();

        Assert.Equal(UnixEntryKind.Missing, held.ReadRegularFile("absent", 8).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkIsNotFollowedToWhatItWouldRead(bool toSomething)
    {
        File.WriteAllBytes(In("file"), [1, 2, 3]);
        File.CreateSymbolicLink(In("link"), toSomething ? In("file") : In("absent"));

        using UnixFile.HeldFolder held = Held();
        UnixReading read = held.ReadRegularFile("link", 8);

        Assert.Equal(UnixEntryKind.Other, read.Kind);
        Assert.Empty(read.Bytes);
    }

    [Fact]
    public async Task APipeIsNotWaitedOnAndNothingIsReadFromIt()
    {
        OddEntries.Pipe(In("pipe"));

        using UnixFile.HeldFolder held = Held();
        UnixReading read = await OddEntries.WithoutWaitingOn(In("pipe"), () => held.ReadRegularFile("pipe", 8));

        Assert.Equal(UnixEntryKind.Other, read.Kind);
        Assert.Empty(read.Bytes);
    }

    [Fact]
    public void ASocketAndAFolderAreNotReadEither()
    {
        LeaveBoundSocket(In("bound.sock"));
        Directory.CreateDirectory(In("below"));

        using UnixFile.HeldFolder held = Held();

        Assert.Equal(UnixEntryKind.Other, held.ReadRegularFile("bound.sock", 8).Kind);
        Assert.Equal(UnixEntryKind.Directory, held.ReadRegularFile("below", 8).Kind);
    }

    [Fact]
    public void WhatWasPinnedIsStillReachedAfterItsNameWasGivenToSomethingElse()
    {
        File.WriteAllBytes(In("file"), [1, 2, 3]);
        File.WriteAllBytes(In("another"), [7]);

        using UnixFile.PinnedEntry pinned = UnixFile.Pin(In("file"));

        File.Move(In("another"), In("file"), overwrite: true);

        Assert.Equal(UnixEntryKind.RegularFile, pinned.Kind);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(pinned.Path));
        Assert.Equal([7], File.ReadAllBytes(In("file")));
    }

    [Fact]
    public void NothingIsReachedThroughWhatWasNotThereToBePinnedNorThroughWhatWasLetGo()
    {
        File.WriteAllBytes(In("file"), [1]);

        using UnixFile.PinnedEntry absent = UnixFile.Pin(In("absent"));
        UnixFile.PinnedEntry letGo = UnixFile.Pin(In("file"));

        letGo.Dispose();
        letGo.Dispose();

        Assert.Equal(UnixEntryKind.Missing, absent.Kind);
        Assert.Throws<InvalidOperationException>(() => absent.Path);
        Assert.Throws<InvalidOperationException>(() => letGo.Path);
    }

    [Fact]
    public async Task WhatStandsAtAPathIsToldWithoutFollowingALinkOrWaitingOnAPipe()
    {
        Directory.CreateDirectory(At("folder"));
        File.WriteAllBytes(In("file"), [1, 2, 3]);
        File.CreateSymbolicLink(In("to-a-file"), In("file"));
        File.CreateSymbolicLink(In("to-nothing"), In("absent"));
        LeaveBoundSocket(In("bound.sock"));
        OddEntries.Pipe(In("pipe"));

        Assert.Equal(UnixEntryKind.RegularFile, UnixFile.WhatStandsAt(In("file")));
        Assert.Equal(UnixEntryKind.Directory, UnixFile.WhatStandsAt(At("folder")));
        Assert.Equal(UnixEntryKind.Missing, UnixFile.WhatStandsAt(In("absent")));
        Assert.Equal(UnixEntryKind.Other, UnixFile.WhatStandsAt(In("to-a-file")));
        Assert.Equal(UnixEntryKind.Other, UnixFile.WhatStandsAt(In("to-nothing")));
        Assert.Equal(UnixEntryKind.Other, UnixFile.WhatStandsAt(In("bound.sock")));
        Assert.Equal(UnixEntryKind.Other, UnixFile.WhatStandsAt(Path.Combine(In("file"), "below")));
        Assert.Equal(
            UnixEntryKind.Other,
            await OddEntries.WithoutWaitingOn(In("pipe"), () => UnixFile.WhatStandsAt(In("pipe")))
        );
    }

    [Fact]
    public void AFolderIsFlushedToDisk()
    {
        File.WriteAllText(At("file"), "x");

        Assert.Equal(0, UnixFile.SyncDirectory(root));
    }

    [Fact]
    public void FlushingAFolderThatIsNotThereAnswersWithTheErrorNumber()
    {
        Assert.Equal(2, UnixFile.SyncDirectory(At("absent")));
    }

    [Fact]
    public void AFolderThatIsThereIsFlushedWithoutComplaint()
    {
        File.WriteAllText(At("file"), "x");

        UnixFile.FlushDirectory(root);
    }

    [Fact]
    public void AFolderThatCannotBeFlushedBecauseItIsNotThereIsAFailure()
    {
        Assert.ThrowsAny<IOException>(() => UnixFile.FlushDirectory(At("absent")));
    }

    [Fact]
    public void WhatWasWrittenToAFileIsLetGoFromTheCache()
    {
        using FileStream written = new(At("file"), FileMode.Create, FileAccess.Write);

        written.Write([1, 2, 3]);
        written.Flush(flushToDisk: true);

        Assert.True(UnixFile.ForgetCached(written.SafeFileHandle));
        Assert.Equal(3, new FileInfo(At("file")).Length);
    }

    [Fact]
    public void PermissionsAreSpelledInOctal()
    {
        Assert.Equal(
            "0660",
            UnixFile.Octal(
                UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupWrite
            )
        );
    }
}
