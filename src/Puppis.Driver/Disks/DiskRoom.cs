using Puppis.Driver.Ipc;

namespace Puppis.Driver.Disks;

public readonly record struct RoomReading(long FreeBytes, long TotalBytes, bool Writable);

public interface IDiskRoom
{
    DiskMark Mark(string mountPoint);

    HeldRoom HoldTheRoomOn(string mountPoint);

    RoomReading Measure(string directory, bool probeWriting);

    void WriteMark(string mountPoint, string name);
}

public sealed class DiskRoom : IDiskRoom
{
    public DiskMark Mark(string mountPoint) => DiskMarker.Read(mountPoint);

    public HeldRoom HoldTheRoomOn(string mountPoint) => DiskMarker.Hold(mountPoint);

    public RoomReading Measure(string directory, bool probeWriting) =>
        StorageViews.Measure(directory, probeWriting);

    public void WriteMark(string mountPoint, string name) => DiskMarker.Write(mountPoint, name);
}
