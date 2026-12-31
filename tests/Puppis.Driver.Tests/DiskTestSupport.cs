using System.Collections.Concurrent;
using System.Globalization;

using Microsoft.Extensions.DependencyInjection;

using Puppis.Driver.Configuration;
using Puppis.Driver.Disks;

namespace Puppis.Driver.Tests;

public static class OddEntries
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static void Pipe(string path)
    {
        using var making = System.Diagnostics.Process.Start("mkfifo", [path]);

        Assert.NotNull(making);
        making.WaitForExit();

        if (making.ExitCode is not 0 || !File.Exists(path))
        {
            throw new InvalidOperationException(
                $"This test needs a named pipe at '{path}' to prove that looking at it does not wait for a writer, and mkfifo did not make one."
            );
        }
    }

    public static async Task<T> WithoutWaitingOn<T>(string pipe, Func<T> looking)
    {
        Task<T> looked = Task.Run(looking);

        try
        {
            return await looked.WaitAsync(Patience);
        }
        finally
        {
            LetGoOf(looked, pipe);
        }
    }

    public static async Task<T> WithoutWaitingToWriteTo<T>(string pipe, Task<T> asked)
    {
        try
        {
            return await asked.WaitAsync(Patience);
        }
        finally
        {
            LetGoOfAWriter(asked, pipe);
        }
    }

    public static void LetGoOfAReader(string pipe)
    {
        using FileStream writer = new(pipe, FileMode.Open, FileAccess.Write);
    }

    private static void LetGoOf(Task stuck, string pipe)
    {
        if (!stuck.IsCompleted)
        {
            LetGoOfAReader(pipe);
        }
    }

    private static void LetGoOfAWriter(Task stuck, string pipe)
    {
        if (!stuck.IsCompleted)
        {
            using FileStream reader = new(pipe, FileMode.Open, FileAccess.Read);
        }
    }
}

public sealed class ScriptedMountTable : IMountTable
{
    private readonly Lock gate = new();
    private readonly List<string> lines = ["20 1 0:40 / / rw - overlay overlay rw"];

    private int next = 30;
    private int reads;

    public int Reads => Volatile.Read(ref reads);

    public string Read()
    {
        Interlocked.Increment(ref reads);

        lock (gate)
        {
            return string.Join('\n', lines) + "\n";
        }
    }

    public void Mount(string mountPoint, string? device = null, string filesystem = "ext4", string options = "rw")
    {
        lock (gate)
        {
            int id = next++;
            string numbered = device ?? string.Create(CultureInfo.InvariantCulture, $"8:{id}");

            lines.Add($"{id} 20 {numbered} / {Escaped(mountPoint)} {options} shared:{id} - {filesystem} /dev/source rw");
        }
    }

    public void Unmount(string mountPoint)
    {
        lock (gate)
        {
            lines.RemoveAll(line => line.Contains($" {Escaped(mountPoint)} ", StringComparison.Ordinal));
        }
    }

    private static string Escaped(string path) =>
        path.Replace(@"\", @"\134", StringComparison.Ordinal).Replace(" ", @"\040", StringComparison.Ordinal);
}

public sealed class ScriptedDiskRoom : IDiskRoom
{
    private readonly DiskRoom real = new();
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> held = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RoomReading> answers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> broken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> asked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> probed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> unseen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> unreadable = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Action Before, Action After)> around = new(StringComparer.Ordinal);
    private readonly Lock reading = new();

    public int AskedAbout(string path) => asked.GetValueOrDefault(path);

    public bool Probed(string path) => probed.GetValueOrDefault(path);

    public void Hold(string path) => held[path] = new ManualResetEventSlim(false);

    public void Release(string path)
    {
        if (held.TryRemove(path, out ManualResetEventSlim? gate))
        {
            gate.Set();
        }
    }

    public void Answer(string path, RoomReading reading) => answers[path] = reading;

    public void Break(string path) => broken[path] = true;

    public void MissTheMarkOn(string mountPoint) => unseen[mountPoint] = true;

    public void FailToReadTheMarkOn(string mountPoint) => unreadable[mountPoint] = true;

    public void SeeTheMarkOn(string mountPoint) => unseen.TryRemove(mountPoint, out _);

    public void AroundEveryReadOfTheMarkOn(string mountPoint, Action before, Action after) =>
        around[mountPoint] = (before, after);

    public DiskMark Mark(string mountPoint)
    {
        using HeldRoom held = HoldTheRoomOn(mountPoint);

        return held.Mark;
    }

    public HeldRoom HoldTheRoomOn(string mountPoint)
    {
        Reach(mountPoint);

        if (unreadable.ContainsKey(mountPoint))
        {
            throw new IOException("The mark of the disk under test cannot be read.");
        }

        if (unseen.ContainsKey(mountPoint))
        {
            return new HeldRoom(DiskMark.None);
        }

        if (!around.TryGetValue(mountPoint, out (Action Before, Action After) swap))
        {
            return real.HoldTheRoomOn(mountPoint);
        }

        lock (reading)
        {
            swap.Before();

            try
            {
                return real.HoldTheRoomOn(mountPoint);
            }
            finally
            {
                swap.After();
            }
        }
    }

    public RoomReading Measure(string directory, bool probeWriting)
    {
        Reach(directory);

        if (probeWriting)
        {
            probed[directory] = true;
        }

        if (broken.ContainsKey(directory))
        {
            throw new IOException("The disk under test does not answer.");
        }

        return answers.TryGetValue(directory, out RoomReading scripted)
            ? scripted
            : real.Measure(directory, probeWriting);
    }

    public void HoldWriting(string mountPoint) => Hold(WritingOn(mountPoint));

    public void ReleaseWriting(string mountPoint) => Release(WritingOn(mountPoint));

    public int WritesAskedOn(string mountPoint) => AskedAbout(WritingOn(mountPoint));

    public void WriteMark(string mountPoint, string name)
    {
        Reach(WritingOn(mountPoint));
        real.WriteMark(mountPoint, name);
    }

    private static string WritingOn(string mountPoint) => "writing the mark on " + mountPoint;

    private void Reach(string path)
    {
        asked.AddOrUpdate(path, 1, (_, before) => before + 1);

        if (held.TryGetValue(path, out ManualResetEventSlim? gate))
        {
            gate.Wait();
        }
    }
}

public enum DiskChange
{
    AnotherName,

    NoMark,

    ALinkToAFolderWithTheSameMark,
}

public sealed class DiskBench : IDisposable
{
    public DiskBench()
    {
        Root = DriverUnderTest.NewRoot();
        Folder = Directory.CreateDirectory(Path.Combine(Root, "disks")).FullName;
        Recordings = Directory.CreateDirectory(Path.Combine(Root, "recordings")).FullName;
    }

    public string Root { get; }

    public string Folder { get; }

    public string Recordings { get; }

    public ScriptedMountTable Table { get; } = new();

    public ScriptedDiskRoom Room { get; } = new();

    public SteppedTimeProvider Clock { get; } = new(new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero));

    public List<OutputRootSettings> MoreRoots { get; } = [];

    public DriverConfiguration Configuration =>
        new(
            Path.Combine(Root, "driver.sock"),
            [new OutputRootSettings("primary", Recordings), .. MoreRoots],
            6,
            new TunerSettings(TunerBackend.Fake),
            [new DeviceSettings("fake-terrestrial", DeviceKind.Terrestrial)],
            DisksFolder: Folder
        );

    public string Disk(string folder, string? device = null, string filesystem = "ext4", string options = "rw")
    {
        string mountPoint = Directory.CreateDirectory(Path.Combine(Folder, folder)).FullName;

        Table.Mount(mountPoint, device, filesystem, options);

        return mountPoint;
    }

    public void LetItGiveUp(Task waiting, TimeSpan limit) =>
        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    Clock.Advance(limit);

                    return waiting.IsCompleted;
                },
                TimeSpan.FromSeconds(20)
            ),
            "Nothing gave up however far the clock was moved."
        );

    public void AnotherNameForTheRecordings(string name, bool throughALink)
    {
        string path = throughALink
            ? Directory.CreateSymbolicLink(Path.Combine(Root, name), Recordings).FullName
            : Recordings;

        MoreRoots.Add(new OutputRootSettings(name, path));
    }

    public string PlainFolder(string folder) => Directory.CreateDirectory(Path.Combine(Folder, folder)).FullName;

    public void Unplug(string folder) => Table.Unmount(Path.Combine(Folder, folder));

    public RecordingDisks Disks() => new(Configuration, Table, room: Room, clock: Clock);

    public string Marked(string folder, string name, string? device = null, string filesystem = "ext4")
    {
        string mountPoint = Disk(folder, device, filesystem);

        DiskMarker.Write(mountPoint, name);

        return Path.Combine(mountPoint, DiskMarker.FolderName);
    }

    public void ChangeTheDiskIn(string folder, DiskChange change)
    {
        string room = Path.Combine(Folder, folder, DiskMarker.FolderName);
        string mark = Path.Combine(room, DiskMarker.FileName);

        if (change is DiskChange.ALinkToAFolderWithTheSameMark)
        {
            string elsewhere = Directory.CreateDirectory(Path.Combine(Root, "behind-" + folder)).FullName;

            File.Copy(mark, Path.Combine(elsewhere, DiskMarker.FileName));
            Directory.Move(room, Path.Combine(Root, "was-" + folder));
            Directory.CreateSymbolicLink(room, elsewhere);

            return;
        }

        File.Delete(mark);

        if (change is DiskChange.AnotherName)
        {
            File.WriteAllText(mark, "another-9f8e7d6c\n");
        }
    }

    public (string Own, string Other) PutAnotherFolderInPlaceOfTheOneOnTheDiskAfterEveryReadOfItsMark(string folder)
    {
        string mountPoint = Path.Combine(Folder, folder);
        string room = Path.Combine(mountPoint, DiskMarker.FolderName);
        string own = Path.Combine(Root, "own-" + folder);
        string other = Directory.CreateDirectory(Path.Combine(Root, "other-" + folder)).FullName;

        Room.AroundEveryReadOfTheMarkOn(
            mountPoint,
            before: () =>
            {
                if (Directory.Exists(own))
                {
                    File.Delete(room);
                    Directory.Move(own, room);
                }
            },
            after: () =>
            {
                Directory.Move(room, own);
                Directory.CreateSymbolicLink(room, other);
            }
        );

        return (own, other);
    }

    public void LetTheLimitPass(RecordingDisks disks, Task waiting, TimeSpan limit, int stillMeasuring = 1)
    {
        Assert.True(
            SpinWait.SpinUntil(() => disks.MeasurementsUnderWay == stillMeasuring, TimeSpan.FromSeconds(20)),
            "The measurements that were to finish never did."
        );
        Clock.AwaitSomethingWaitingOnTheClock(TimeSpan.FromSeconds(20));
        Clock.Advance(limit - TimeSpan.FromMilliseconds(1));

        Assert.False(waiting.IsCompleted, "The answer came before the limit it was to wait for.");

        Clock.Advance(TimeSpan.FromMilliseconds(1));
    }

    public Task<DriverUnderTest> Driver(Action<IServiceCollection>? more = null) =>
        DriverUnderTest.Start(
            reshape: given => given with
            {
                DisksFolder = Folder,
                OutputRoots = [new OutputRootSettings("primary", Recordings), .. MoreRoots],
            },
            reshapeServices: services =>
            {
                services.AddSingleton<IMountTable>(Table);
                services.AddSingleton<IDiskRoom>(Room);
                more?.Invoke(services);
            }
        );

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
