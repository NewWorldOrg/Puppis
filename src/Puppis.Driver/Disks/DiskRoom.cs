using Puppis.Driver.Ipc;

namespace Puppis.Driver.Disks;

public readonly record struct RoomReading(long FreeBytes, long TotalBytes, bool Writable);

public interface IDiskRoom
{
    DiskMark Mark(string mountPoint);

    RoomReading Measure(string directory, bool probeWriting);
}

public sealed class DiskRoom : IDiskRoom
{
    public DiskMark Mark(string mountPoint) => DiskMarker.Read(mountPoint);

    public RoomReading Measure(string directory, bool probeWriting) =>
        StorageViews.Measure(directory, probeWriting);
}
