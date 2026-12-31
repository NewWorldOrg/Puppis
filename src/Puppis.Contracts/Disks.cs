namespace Puppis.Contracts;

public sealed record StorageDiskDto
{
    public string Folder { get; init; } = string.Empty;

    public string? Filesystem { get; init; }

    public long FreeBytes { get; init; }

    public long TotalBytes { get; init; }

    public string? Name { get; init; }

    public string? Problem { get; init; }
}

public sealed record PrepareDiskRequest
{
    public string Folder { get; init; } = string.Empty;
}

public static class DiskRefusalTitles
{
    public const string UnknownDisk = "unknownDisk";

    public const string DiskNotUsable = "diskNotUsable";

    public const string DiskNotWritable = "diskNotWritable";
}

public static class DiskProblems
{
    public const string NoRoomLeft = "noRoomLeft";

    public const string NotWritable = "notWritable";

    public const string Unmeasured = "unmeasured";

    public const string SharesADisk = "sharesADisk";

    public const string InsideAnotherPlace = "insideAnotherPlace";

    public const string NameUsedTwice = "nameUsedTwice";

    public const string FolderTaken = "folderTaken";

    public const string FilesUpTo4GB = "filesUpTo4GB";

    public static readonly IReadOnlyList<string> All =
    [
        NoRoomLeft,
        NotWritable,
        Unmeasured,
        SharesADisk,
        InsideAnotherPlace,
        NameUsedTwice,
        FolderTaken,
        FilesUpTo4GB,
    ];
}
