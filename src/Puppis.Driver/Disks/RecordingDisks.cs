using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Configuration;

namespace Puppis.Driver.Disks;

public enum DiskPreparationRefusal
{
    None = 0,

    UnknownDisk = 1,

    NotUsable = 2,

    NotWritable = 3,
}

public sealed record DiskPreparation(
    DiskPreparationRefusal Refusal,
    string Detail,
    string? Name = null,
    string? Problem = null
);

public sealed class RecordingDisks(
    DriverConfiguration configuration,
    IMountTable? mounts = null,
    ILogger<RecordingDisks>? logger = null
)
{
    private readonly IMountTable table = mounts ?? new ProcMountTable();
    private readonly ILogger log = logger ?? NullLogger<RecordingDisks>.Instance;
    private readonly Lock gate = new();
    private readonly Lock preparing = new();
    private readonly Dictionary<string, string> marked = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (gate)
            {
                return
                [
                    .. Declared(),
                    .. marked
                        .OrderBy(known => known.Key, StringComparer.Ordinal)
                        .Select(known => known.Value)
                        .Where(LeadsToOneDisk),
                ];
            }
        }
    }

    public bool TryResolve(string? name, [NotNullWhen(true)] out string? directory)
    {
        if (configuration.TryResolveOutputRoot(name, out directory))
        {
            return true;
        }

        lock (gate)
        {
            if (string.IsNullOrEmpty(name) || !LeadsToOneDisk(name))
            {
                return false;
            }

            directory = DiskMarker.DirectoryOn(marked.Single(known => IsCalled(known.Value, name)).Key);

            return true;
        }
    }

    public IReadOnlyList<FoundDisk> Found()
    {
        try
        {
            return DiskFinder.Find(table.Read(), configuration.DisksFolder, configuration.OutputRoots);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(
                failure,
                "The table of mounts could not be read, so no disk beside the declared output roots is seen."
            );

            return [];
        }
    }

    public void Look()
    {
        IReadOnlyList<FoundDisk> found = Found();

        Forget(found);

        foreach (FoundDisk disk in found.Where(disk => disk.Problem is null))
        {
            Remember(disk, Marked(disk));
        }
    }

    public DiskPreparation Prepare(string? folder)
    {
        lock (preparing)
        {
            return PrepareAlone(folder);
        }
    }

    private DiskPreparation PrepareAlone(string? folder)
    {
        IReadOnlyList<FoundDisk> found = Found();

        Forget(found);

        if (found.FirstOrDefault(disk => string.Equals(disk.Folder, folder, StringComparison.Ordinal)) is not { } disk)
        {
            return new DiskPreparation(
                DiskPreparationRefusal.UnknownDisk,
                $"No disk is mounted in a folder called '{folder}' directly under the folder this driver looks for disks in."
            );
        }

        if (disk.Problem is not null)
        {
            return Unusable(disk, disk.Problem);
        }

        DiskMark? mark = Marked(disk);

        Remember(disk, mark);

        if (mark is { State: DiskMarking.Named, Name: { } already })
        {
            return new DiskPreparation(DiskPreparationRefusal.None, string.Empty, already);
        }

        if (mark is { State: DiskMarking.Taken })
        {
            return Unusable(disk, DiskProblems.FolderTaken);
        }

        return mark is null ? Unwritten(disk) : Write(disk);
    }

    private DiskPreparation Write(FoundDisk disk)
    {
        string name = NewNameFor(disk.Folder);

        try
        {
            DiskMarker.Write(disk.MountPoint, name);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(failure, "The mark of the disk in folder {Folder} could not be written.", disk.Folder);

            return Unwritten(disk);
        }

        Remember(disk, DiskMark.Named(name));
        log.LogInformation("The disk in folder {Folder} was marked as {Name}.", disk.Folder, name);

        return new DiskPreparation(DiskPreparationRefusal.None, string.Empty, name);
    }

    private static DiskPreparation Unusable(FoundDisk disk, string problem) =>
        new(
            DiskPreparationRefusal.NotUsable,
            $"The disk in folder '{disk.Folder}' cannot be used for recordings: {problem}.",
            Problem: problem
        );

    private static DiskPreparation Unwritten(FoundDisk disk) =>
        new(
            DiskPreparationRefusal.NotWritable,
            $"The mark of the disk in folder '{disk.Folder}' could not be written; the driver log says why."
        );

    private string NewNameFor(string folder)
    {
        while (true)
        {
            string name = DiskMarker.NameFor(folder);

            lock (gate)
            {
                if (!Declared().Contains(name, StringComparer.Ordinal) && !marked.ContainsValue(name))
                {
                    return name;
                }
            }
        }
    }

    private DiskMark? Marked(FoundDisk disk)
    {
        try
        {
            return DiskMarker.Read(disk.MountPoint);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(failure, "The mark of the disk in folder {Folder} could not be read.", disk.Folder);

            return null;
        }
    }

    private void Remember(FoundDisk disk, DiskMark? mark)
    {
        lock (gate)
        {
            if (mark is { State: DiskMarking.Named, Name: { } name })
            {
                marked[disk.MountPoint] = name;
            }
            else if (mark is not null)
            {
                marked.Remove(disk.MountPoint);
            }
        }
    }

    private void Forget(IReadOnlyList<FoundDisk> found)
    {
        lock (gate)
        {
            foreach (string mountPoint in marked.Keys.ToArray())
            {
                if (!found.Any(disk => disk.Problem is null && IsCalled(disk.MountPoint, mountPoint)))
                {
                    marked.Remove(mountPoint);
                }
            }
        }
    }

    private bool LeadsToOneDisk(string name) =>
        !Declared().Contains(name, StringComparer.Ordinal)
        && marked.Values.Count(known => IsCalled(known, name)) is 1;

    private IEnumerable<string> Declared() =>
        (configuration.OutputRoots ?? []).Select(root => root?.Name).OfType<string>();

    private static bool IsCalled(string one, string other) =>
        string.Equals(one, other, StringComparison.Ordinal);
}
