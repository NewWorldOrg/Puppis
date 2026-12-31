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
}
