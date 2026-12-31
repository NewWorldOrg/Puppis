namespace Puppis.Contracts;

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
