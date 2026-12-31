using Puppis.Contracts;
using Puppis.Driver.Configuration;

namespace Puppis.Driver.Disks;

public sealed record FoundDisk(
    string Folder,
    string MountPoint,
    string Filesystem,
    bool ReadOnly,
    string? Problem
);

public static class DiskFinder
{
    public const string AutomountFilesystem = "autofs";

    private static readonly string[] FilesystemsWhoseFilesStopAtFourGigabytes = ["vfat", "msdos"];

    public static IReadOnlyList<FoundDisk> Find(
        string? mountTable,
        string? disksFolder,
        IReadOnlyList<OutputRootSettings>? declared
    )
    {
        if (string.IsNullOrEmpty(disksFolder) || !disksFolder.StartsWith('/'))
        {
            return [];
        }

        string folder = MountTable.Normalized(disksFolder);
        IReadOnlyList<MountEntry> mounts = MountTable.Parse(mountTable);

        if (MountTable.Holding(mounts, folder) is not { } parent)
        {
            return [];
        }

        string[] roots =
        [
            .. (declared ?? [])
                .Select(root => root?.Path)
                .OfType<string>()
                .Where(path => path.StartsWith('/'))
                .Select(MountTable.Normalized),
        ];
        bool inside = roots.Any(root => LiesInside(mounts, folder, root));
        string[] taken = [.. roots.Select(root => MountTable.Holding(mounts, root)?.Device).OfType<string>()];

        return
        [
            .. mounts
                .Where(mount => IsADiskUnder(folder, parent, mount))
                .Select(mount => new FoundDisk(
                    mount.MountPoint[(mount.MountPoint.LastIndexOf('/') + 1)..],
                    mount.MountPoint,
                    mount.Filesystem,
                    mount.ReadOnly,
                    Problem(mount, taken, inside)
                ))
                .OrderBy(disk => disk.Folder, StringComparer.Ordinal),
        ];
    }

    private static bool IsADiskUnder(string folder, MountEntry parent, MountEntry mount)
    {
        int slash = mount.MountPoint.LastIndexOf('/');

        return slash > 0
            && string.Equals(mount.MountPoint[..slash], folder, StringComparison.Ordinal)
            && !string.Equals(mount.Filesystem, AutomountFilesystem, StringComparison.Ordinal)
            && !string.Equals(mount.Device, parent.Device, StringComparison.Ordinal);
    }

    private static string? Problem(MountEntry mount, string[] taken, bool inside)
    {
        if (taken.Contains(mount.Device, StringComparer.Ordinal))
        {
            return DiskProblems.SharesADisk;
        }

        if (inside)
        {
            return DiskProblems.InsideAnotherPlace;
        }

        return FilesystemsWhoseFilesStopAtFourGigabytes.Contains(mount.Filesystem, StringComparer.Ordinal)
            ? DiskProblems.FilesUpTo4GB
            : null;
    }

    private static bool LiesInside(IReadOnlyList<MountEntry> mounts, string folder, string root)
    {
        if (MountTable.Covers(root, folder))
        {
            return true;
        }

        return Place(mounts, folder) is { } inner
            && Place(mounts, root) is { } outer
            && string.Equals(inner.Device, outer.Device, StringComparison.Ordinal)
            && MountTable.Covers(outer.Path, inner.Path);
    }

    private static (string Device, string Path)? Place(IReadOnlyList<MountEntry> mounts, string path)
    {
        if (MountTable.Holding(mounts, path) is not { } holder)
        {
            return null;
        }

        string below = path[holder.MountPoint.TrimEnd('/').Length..];

        return (holder.Device, MountTable.Normalized(holder.Root.TrimEnd('/') + below));
    }
}
