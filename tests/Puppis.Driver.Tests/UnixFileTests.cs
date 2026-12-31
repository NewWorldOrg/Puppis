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

    [Fact]
    public void AnOrdinaryFileIsReadFromItsStart()
    {
        File.WriteAllBytes(At("file"), [1, 2, 3]);

        UnixReading read = UnixFile.ReadRegularFile(At("file"), 8);

        Assert.Equal(UnixEntryKind.RegularFile, read.Kind);
        Assert.Equal([1, 2, 3], read.Bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void NoMoreIsReadOfAFileThanWasAskedFor(int atMost)
    {
        File.WriteAllBytes(At("file"), [1, 2, 3, 4, 5, 6, 7, 8]);

        UnixReading read = UnixFile.ReadRegularFile(At("file"), atMost);

        Assert.Equal(UnixEntryKind.RegularFile, read.Kind);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }[..atMost], read.Bytes);
    }

    [Fact]
    public void AnEmptyFileIsReadAsNothing()
    {
        File.WriteAllBytes(At("file"), []);

        Assert.Equal(UnixEntryKind.RegularFile, UnixFile.ReadRegularFile(At("file"), 8).Kind);
        Assert.Empty(UnixFile.ReadRegularFile(At("file"), 8).Bytes);
    }

    [Fact]
    public void AFileThatIsNotThereIsMissingWhenItIsRead()
    {
        File.WriteAllText(At("file"), "x");

        Assert.Equal(UnixEntryKind.Missing, UnixFile.ReadRegularFile(At("absent"), 8).Kind);
        Assert.Equal(UnixEntryKind.Missing, UnixFile.ReadRegularFile(Path.Combine(At("file"), "below"), 8).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkIsNotFollowedToWhatItWouldRead(bool toSomething)
    {
        File.WriteAllBytes(At("file"), [1, 2, 3]);
        File.CreateSymbolicLink(At("link"), toSomething ? At("file") : At("absent"));

        UnixReading read = UnixFile.ReadRegularFile(At("link"), 8);

        Assert.Equal(UnixEntryKind.Other, read.Kind);
        Assert.Empty(read.Bytes);
    }

    [Fact]
    public async Task APipeIsNotWaitedOnAndNothingIsReadFromIt()
    {
        OddEntries.Pipe(At("pipe"));

        UnixReading read = await OddEntries.WithoutWaitingOn(At("pipe"), () => UnixFile.ReadRegularFile(At("pipe"), 8));

        Assert.Equal(UnixEntryKind.Other, read.Kind);
        Assert.Empty(read.Bytes);
    }

    [Fact]
    public void ASocketAndAFolderAreNotReadEither()
    {
        LeaveBoundSocket(At("bound.sock"));
        Directory.CreateDirectory(At("folder"));

        Assert.Equal(UnixEntryKind.Other, UnixFile.ReadRegularFile(At("bound.sock"), 8).Kind);
        Assert.Equal(UnixEntryKind.Directory, UnixFile.ReadRegularFile(At("folder"), 8).Kind);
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
