using Puppis.Driver.Ipc;

namespace Puppis.Driver.Disks;

public sealed class HeldRoom : IDisposable
{
    private readonly UnixFile.HeldFolder? folder;
    private readonly string? declared;

    public HeldRoom(DiskMark mark, UnixFile.HeldFolder? folder = null)
    {
        Mark = mark;
        this.folder = folder;
    }

    private HeldRoom(string declared)
    {
        Mark = DiskMark.None;
        this.declared = declared;
    }

    public DiskMark Mark { get; }

    public string? Through => declared is null ? Path : null;

    public string Path =>
        declared
        ?? folder?.Path
        ?? throw new InvalidOperationException("No folder of a disk is held, so nothing is reached through it.");

    public static HeldRoom Declared(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return new HeldRoom(path);
    }

    public void Dispose() => folder?.Dispose();
}
