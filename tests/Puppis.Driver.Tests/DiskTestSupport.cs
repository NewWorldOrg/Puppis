using System.Globalization;

using Microsoft.Extensions.DependencyInjection;

using Puppis.Driver.Configuration;
using Puppis.Driver.Disks;

namespace Puppis.Driver.Tests;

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

    public DriverConfiguration Configuration =>
        new(
            Path.Combine(Root, "driver.sock"),
            [new OutputRootSettings("primary", Recordings)],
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

    public string PlainFolder(string folder) => Directory.CreateDirectory(Path.Combine(Folder, folder)).FullName;

    public void Unplug(string folder) => Table.Unmount(Path.Combine(Folder, folder));

    public RecordingDisks Disks() => new(Configuration, Table);

    public Task<DriverUnderTest> Driver() =>
        DriverUnderTest.Start(
            reshape: given => given with { DisksFolder = Folder },
            reshapeServices: services => services.AddSingleton<IMountTable>(Table)
        );

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
