namespace Puppis.Contracts.Tests;

public sealed class RecordingDisksTests
{
    [Fact]
    public void WhatKeepsADiskFromBeingUsedIsSpelledThisWay()
    {
        Assert.Equal("noRoomLeft", DiskProblems.NoRoomLeft);
        Assert.Equal("notWritable", DiskProblems.NotWritable);
        Assert.Equal("unmeasured", DiskProblems.Unmeasured);
        Assert.Equal("sharesADisk", DiskProblems.SharesADisk);
        Assert.Equal("insideAnotherPlace", DiskProblems.InsideAnotherPlace);
        Assert.Equal("nameUsedTwice", DiskProblems.NameUsedTwice);
        Assert.Equal("folderTaken", DiskProblems.FolderTaken);
        Assert.Equal("filesUpTo4GB", DiskProblems.FilesUpTo4GB);
    }

    [Fact]
    public void EveryProblemOfADiskIsListedOnce()
    {
        Assert.Equal(8, DiskProblems.All.Count);
        Assert.Equal(DiskProblems.All.Count, DiskProblems.All.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AnOutputRootOnAFoundDiskCarriesTheFolderItIsMountedIn()
    {
        string written = DriverJson.Serialize(
            new StorageRootDto { Name = "shelf-0a1b2c3d", FreeBytes = 1, TotalBytes = 2, Writable = true, Folder = "shelf" }
        );

        Assert.Equal(
            """{"name":"shelf-0a1b2c3d","freeBytes":1,"totalBytes":2,"writable":true,"folder":"shelf"}""",
            written
        );
        Assert.Equal("shelf", DriverJson.Deserialize<StorageRootDto>(written)?.Folder);
    }

    [Fact]
    public void AnOutputRootFromADriverThatKnowsNoDisksHasNoFolder()
    {
        StorageRootDto? older = DriverJson.Deserialize<StorageRootDto>(
            """{"name":"primary","freeBytes":1,"totalBytes":2,"writable":true}"""
        );

        Assert.NotNull(older);
        Assert.Null(older.Folder);
        Assert.Null(new StorageRootDto { Name = "primary" }.Folder);
    }
}
