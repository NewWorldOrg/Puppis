namespace Puppis.Contracts.Tests;

public sealed class RecordingDisksTests
{
    [Fact]
    public void OneCapabilityStandsForTheDisksAndTheMoves()
    {
        Assert.Equal("recordingDisks", DriverCapabilities.RecordingDisks);
    }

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

    [Fact]
    public void TheDisksAreAskedAboutAtAPathOfTheirOwn()
    {
        Assert.Equal("/disks", DriverEndpoints.Disks);
        Assert.Contains(DriverEndpoints.Disks, DriverEndpoints.All);
    }

    [Fact]
    public void WhyADiskWasNotPreparedIsSpelledThisWay()
    {
        Assert.Equal("unknownDisk", DiskRefusalTitles.UnknownDisk);
        Assert.Equal("diskNotUsable", DiskRefusalTitles.DiskNotUsable);
        Assert.Equal("diskNotWritable", DiskRefusalTitles.DiskNotWritable);
    }

    [Fact]
    public void ADiskIsDescribedByExactlyTheseFields()
    {
        string written = DriverJson.Serialize(
            new StorageDiskDto
            {
                Folder = "shelf",
                Filesystem = "ext4",
                FreeBytes = 1,
                TotalBytes = 2,
                Name = "shelf-0a1b2c3d",
                Problem = DiskProblems.NotWritable,
            }
        );

        Assert.Equal(
            """{"folder":"shelf","filesystem":"ext4","freeBytes":1,"totalBytes":2,"name":"shelf-0a1b2c3d","problem":"notWritable"}""",
            written
        );

        StorageDiskDto? read = DriverJson.Deserialize<StorageDiskDto>(written);

        Assert.Equal("shelf", read?.Folder);
        Assert.Equal("ext4", read?.Filesystem);
        Assert.Equal(1, read?.FreeBytes);
        Assert.Equal(2, read?.TotalBytes);
        Assert.Equal("shelf-0a1b2c3d", read?.Name);
        Assert.Equal(DiskProblems.NotWritable, read?.Problem);
    }

    [Fact]
    public void ADiskNobodyUsesYetHasNoNameAndAHealthyOneNoProblem()
    {
        StorageDiskDto? read = DriverJson.Deserialize<StorageDiskDto>("""{"folder":"shelf"}""");

        Assert.NotNull(read);
        Assert.Null(read.Name);
        Assert.Null(read.Problem);
        Assert.Null(read.Filesystem);
    }

    [Fact]
    public void AListOfDisksIsReadBack()
    {
        IReadOnlyList<StorageDiskDto>? read = DriverJson.Deserialize(
            DriverJson.Serialize<IReadOnlyList<StorageDiskDto>>([new StorageDiskDto { Folder = "shelf" }]),
            DriverJson.Context.IReadOnlyListStorageDiskDto
        );

        Assert.Equal("shelf", Assert.Single(read!).Folder);
    }

    [Fact]
    public void ADiskIsPreparedByTheNameOfItsFolderAndNothingElse()
    {
        string written = DriverJson.Serialize(new PrepareDiskRequest { Folder = "shelf" });

        Assert.Equal("""{"folder":"shelf"}""", written);
        Assert.Equal("shelf", DriverJson.Deserialize<PrepareDiskRequest>(written)?.Folder);
    }
}
