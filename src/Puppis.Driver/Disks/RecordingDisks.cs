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
    StorageDiskDto? Disk = null,
    string? Problem = null
)
{
    public string? Name => Disk?.Name;
}

public sealed class RecordingDisks(
    DriverConfiguration configuration,
    IMountTable? mounts = null,
    ILogger<RecordingDisks>? logger = null,
    IDiskRoom? room = null,
    TimeProvider? clock = null
)
{
    public static readonly TimeSpan StorageWait = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan DisksWait = TimeSpan.FromSeconds(8);

    private const string DeclaredKeyPrefix = "=";

    private readonly IMountTable table = mounts ?? new ProcMountTable();
    private readonly IDiskRoom rooms = room ?? new DiskRoom();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ILogger log = logger ?? NullLogger<RecordingDisks>.Instance;
    private readonly Lock gate = new();
    private readonly SemaphoreSlim preparing = new(1, 1);
    private readonly Dictionary<string, string> marked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> marking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Running> running = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (gate)
            {
                return
                [
                    .. DeclaredNames(),
                    .. marked
                        .OrderBy(known => known.Key, StringComparer.Ordinal)
                        .Select(known => known.Value)
                        .Where(LeadsToOneDisk),
                ];
            }
        }
    }

    public int MeasurementsUnderWay
    {
        get
        {
            lock (gate)
            {
                return running.Values.Count(survey => !survey.Work.IsCompleted);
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
            if (MountPointOf(name) is not { } mountPoint)
            {
                return false;
            }

            directory = DiskMarker.DirectoryOn(mountPoint);

            return true;
        }
    }

    public bool IsStillTheRoomOf(string? name, string room)
    {
        using HeldRoom? held = HoldTheRoomOf(name, room);

        return held is not null;
    }

    public HeldRoom? HoldTheRoomOf(string? name, string room)
    {
        if (configuration.TryResolveOutputRoot(name, out _))
        {
            return HeldRoom.Declared(room);
        }

        string? mountPoint;

        lock (gate)
        {
            mountPoint = MountPointOf(name);
        }

        if (mountPoint is null || !IsCalled(DiskMarker.DirectoryOn(mountPoint), room))
        {
            return null;
        }

        HeldRoom? held = HeldNowOn(mountPoint, name);

        if (held is { Mark: { State: DiskMarking.Named, Name: { } carried } } && IsCalled(carried, name))
        {
            return held;
        }

        held?.Dispose();

        return null;
    }

    public bool MeasurementIsOverdue(string? name)
    {
        lock (gate)
        {
            string? key = configuration.TryResolveOutputRoot(name, out _)
                ? DeclaredKeyPrefix + name
                : MountPointOf(name);

            return key is not null
                && running.TryGetValue(key, out Running? survey)
                && !survey.Work.IsCompleted
                && time.GetUtcNow() - survey.StartedAt >= StorageWait;
        }
    }

    public async Task LookAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FoundDisk> found = FoundForgettingTheRest();

        await SettledAsync([.. found.Select(Surveyed)], StorageWait, cancellationToken);
    }

    public async Task<IReadOnlyList<StorageRootDto>> StorageAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FoundDisk> found = FoundForgettingTheRest();

        (OutputRootSettings Root, Running Survey)[] declared =
        [
            .. DeclaredRoots().Select(root => (root, Surveyed(root))),
        ];
        (FoundDisk Disk, Running Survey)[] disks =
        [
            .. found.Where(disk => disk.Problem is null).Select(disk => (disk, Surveyed(disk))),
        ];

        await SettledAsync(
            [.. declared.Select(asked => asked.Survey), .. disks.Select(asked => asked.Survey)],
            StorageWait,
            cancellationToken
        );

        lock (gate)
        {
            return
            [
                .. declared.Select(asked => Listed(asked.Root.Name!, null, asked.Survey)),
                .. disks
                    .Where(asked => NameOn(asked.Disk) is not null)
                    .Select(asked => Listed(NameOn(asked.Disk)!, asked.Disk.Folder, asked.Survey)),
            ];
        }
    }

    public async Task<IReadOnlyList<StorageDiskDto>> DisksAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FoundDisk> found = FoundForgettingTheRest();

        (FoundDisk Disk, Running Survey)[] asked = [.. found.Select(disk => (disk, Surveyed(disk)))];

        await SettledAsync([.. asked.Select(one => one.Survey)], DisksWait, cancellationToken);

        lock (gate)
        {
            return [.. asked.Select(one => Described(one.Disk, one.Survey))];
        }
    }

    public async Task<DiskPreparation> PrepareAsync(string? folder, CancellationToken cancellationToken = default)
    {
        await preparing.WaitAsync(cancellationToken);

        try
        {
            return await PrepareAloneAsync(folder, cancellationToken);
        }
        finally
        {
            preparing.Release();
        }
    }

    public bool HoldsTheMark(string? name, string? path, string? through = null)
    {
        if (path is null || configuration.TryResolveOutputRoot(name, out _) || !TryResolve(name, out string? room))
        {
            return false;
        }

        try
        {
            return DiskMarker.IsAMarkIn(through ?? room, path);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(
                failure,
                "Whether a file on the disk named {Name} is the mark of that disk could not be told, so it is taken to be.",
                name
            );

            return true;
        }
    }

    public IReadOnlyList<FoundDisk> Found() => Seen() ?? [];

    private IReadOnlyList<FoundDisk> FoundForgettingTheRest()
    {
        if (Seen() is not { } found)
        {
            return [];
        }

        Forget(found);

        return found;
    }

    private IReadOnlyList<FoundDisk>? Seen()
    {
        try
        {
            return DiskFinder.Find(table.Read(), configuration.DisksFolder, configuration.OutputRoots);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(
                failure,
                "The table of mounts could not be read, so no disk beside the declared output roots is seen this time and what is remembered of the others is kept."
            );

            return null;
        }
    }

    private async Task<DiskPreparation> PrepareAloneAsync(string? folder, CancellationToken cancellationToken)
    {
        IReadOnlyList<FoundDisk> found = FoundForgettingTheRest();

        if (found.FirstOrDefault(disk => IsCalled(disk.Folder, folder)) is not { } disk)
        {
            return new DiskPreparation(
                DiskPreparationRefusal.UnknownDisk,
                $"No disk is mounted in a folder called '{folder}' directly under the folder this driver looks for disks in."
            );
        }

        Running survey = Surveyed(disk);

        await SettledAsync([survey], DisksWait, cancellationToken);

        StorageDiskDto seen;

        lock (gate)
        {
            seen = Described(disk, survey);
        }

        if (seen.Name is not null && seen.Problem is null or DiskProblems.NoRoomLeft or DiskProblems.NotWritable)
        {
            return new DiskPreparation(DiskPreparationRefusal.None, string.Empty, seen);
        }

        return seen.Problem is null
            ? await WriteAsync(disk, seen, cancellationToken)
            : Unusable(disk, seen.Problem);
    }

    private async Task<DiskPreparation> WriteAsync(
        FoundDisk disk,
        StorageDiskDto seen,
        CancellationToken cancellationToken
    )
    {
        string fresh = NewNameFor(disk.Folder);
        Task<string?> writing;

        lock (gate)
        {
            Task before = marking.GetValueOrDefault(disk.MountPoint) ?? Task.CompletedTask;

            writing = before.ContinueWith(
                _ => Written(disk, fresh),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default
            );
            marking[disk.MountPoint] = writing;
        }

        try
        {
            await writing.WaitAsync(DisksWait, time, cancellationToken);
        }
        catch (TimeoutException)
        {
            return Unwritten(disk);
        }

        if (await writing is not { } name)
        {
            return Unwritten(disk);
        }

        return new DiskPreparation(DiskPreparationRefusal.None, string.Empty, seen with { Name = name });
    }

    private string? Written(FoundDisk disk, string fresh)
    {
        try
        {
            DiskMark before = rooms.Mark(disk.MountPoint);

            if (before.State is DiskMarking.Taken)
            {
                return null;
            }

            if (before is { State: DiskMarking.Named, Name: { } already })
            {
                Remember(disk, before);

                return already;
            }

            if (!Found().Contains(disk))
            {
                log.LogWarning(
                    "The disk in folder {Folder} is no longer mounted as it was when it was looked at, so no mark is written where it was.",
                    disk.Folder
                );

                return null;
            }

            rooms.WriteMark(disk.MountPoint, fresh);
            Remember(disk, DiskMark.Named(fresh));
            log.LogInformation("The disk in folder {Folder} was marked as {Name}.", disk.Folder, fresh);

            return fresh;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(failure, "The mark of the disk in folder {Folder} could not be written.", disk.Folder);

            return null;
        }
    }

    private StorageDiskDto Described(FoundDisk disk, Running running)
    {
        Survey? survey = running.Work.IsCompletedSuccessfully ? running.Work.Result : null;
        string? name = survey?.Mark is { } read ? read.Name : marked.GetValueOrDefault(disk.MountPoint);

        return new StorageDiskDto
        {
            Folder = disk.Folder,
            Filesystem = disk.Filesystem,
            FreeBytes = survey?.Room?.FreeBytes ?? 0,
            TotalBytes = survey?.Room?.TotalBytes ?? 0,
            Name = name,
            Problem = ProblemOf(disk, survey, name),
        };
    }

    private string? ProblemOf(FoundDisk disk, Survey? survey, string? name)
    {
        if (survey?.Room is { FreeBytes: 0 })
        {
            return DiskProblems.NoRoomLeft;
        }

        if (disk.Problem is not null)
        {
            return disk.Problem;
        }

        if (survey?.Room is not { } measured || survey.Mark is not { } mark)
        {
            return DiskProblems.Unmeasured;
        }

        if (name is not null && !LeadsToOneDisk(name))
        {
            return DiskProblems.NameUsedTwice;
        }

        if (mark.State is DiskMarking.Taken)
        {
            return DiskProblems.FolderTaken;
        }

        return disk.ReadOnly || (mark.State is DiskMarking.Named && !measured.Writable)
            ? DiskProblems.NotWritable
            : null;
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
                if (!DeclaredNames().Contains(name, StringComparer.Ordinal) && !marked.ContainsValue(name))
                {
                    return name;
                }
            }
        }
    }

    private async Task SettledAsync(Running[] surveys, TimeSpan limit, CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        Task[] stillInTime = [.. surveys.Where(survey => now - survey.StartedAt < limit).Select(survey => survey.Work)];

        try
        {
            await Task.WhenAll(stillInTime).WaitAsync(limit, time, cancellationToken);
        }
        catch (TimeoutException)
        {
        }
    }

    private Running Surveyed(OutputRootSettings root) =>
        Surveyed(DeclaredKeyPrefix + root.Name, () => new Survey(null, Measured(root.Path!, probeWriting: true)));

    private Running Surveyed(FoundDisk disk) => Surveyed(disk.MountPoint, () => Looked(disk));

    private Running Surveyed(string key, Func<Survey> work)
    {
        lock (gate)
        {
            if (running.TryGetValue(key, out Running? underWay) && !underWay.Work.IsCompleted)
            {
                return underWay;
            }

            var started = new Running(Task.Run(work), time.GetUtcNow());

            running[key] = started;

            return started;
        }
    }

    private Survey Looked(FoundDisk disk)
    {
        DiskMark? mark = MarkOn(disk);

        if (disk.Problem is not null)
        {
            return new Survey(mark, Measured(disk.MountPoint, probeWriting: false));
        }

        Remember(disk, mark);

        return mark is { State: DiskMarking.Named }
            ? new Survey(mark, Measured(DiskMarker.DirectoryOn(disk.MountPoint), probeWriting: true))
            : new Survey(mark, Measured(disk.MountPoint, probeWriting: false));
    }

    private DiskMark? MarkOn(FoundDisk disk)
    {
        try
        {
            return rooms.Mark(disk.MountPoint);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(failure, "The mark of the disk in folder {Folder} could not be read.", disk.Folder);

            return null;
        }
    }

    private HeldRoom? HeldNowOn(string mountPoint, string? name)
    {
        try
        {
            return rooms.HoldTheRoomOn(mountPoint);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(
                failure,
                "The mark of the disk that carried the name {Name} could not be read again, so nothing on it is touched.",
                name
            );

            return null;
        }
    }

    private RoomReading? Measured(string directory, bool probeWriting)
    {
        try
        {
            return rooms.Measure(directory, probeWriting);
        }
        catch (Exception failure)
            when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static StorageRootDto Listed(string name, string? folder, Running survey) =>
        survey.Work.IsCompletedSuccessfully && survey.Work.Result.Room is { } measured
            ? new StorageRootDto
            {
                Name = name,
                FreeBytes = measured.FreeBytes,
                TotalBytes = measured.TotalBytes,
                Writable = measured.Writable,
                Folder = folder,
            }
            : new StorageRootDto { Name = name, Folder = folder };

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

            foreach ((string mountPoint, Task writing) in marking.ToArray())
            {
                if (writing.IsCompleted && !found.Any(disk => IsCalled(disk.MountPoint, mountPoint)))
                {
                    marking.Remove(mountPoint);
                }
            }
        }
    }

    private string? NameOn(FoundDisk disk) =>
        marked.TryGetValue(disk.MountPoint, out string? name) && LeadsToOneDisk(name) ? name : null;

    private string? MountPointOf(string? name) =>
        !string.IsNullOrEmpty(name) && LeadsToOneDisk(name)
            ? marked.Single(known => IsCalled(known.Value, name)).Key
            : null;

    private bool LeadsToOneDisk(string name) =>
        !DeclaredNames().Contains(name, StringComparer.Ordinal)
        && marked.Values.Count(known => IsCalled(known, name)) is 1;

    private IEnumerable<OutputRootSettings> DeclaredRoots() =>
        (configuration.OutputRoots ?? []).Where(root => root?.Name is not null && root.Path is not null);

    private IEnumerable<string> DeclaredNames() =>
        (configuration.OutputRoots ?? []).Select(root => root?.Name).OfType<string>();

    private static bool IsCalled(string one, string? other) =>
        string.Equals(one, other, StringComparison.Ordinal);

    private sealed record Survey(DiskMark? Mark, RoomReading? Room);

    private sealed record Running(Task<Survey> Work, DateTimeOffset StartedAt);
}
