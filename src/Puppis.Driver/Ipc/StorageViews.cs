using Puppis.Driver.Disks;

namespace Puppis.Driver.Ipc;

public static class StorageViews
{
    public const string WriteProbePrefix = ".carina-write-probe.";

    public static RoomReading Measure(string path, bool probeWriting)
    {
        var room = new DriveInfo(path);

        return new RoomReading(room.AvailableFreeSpace, room.TotalSize, probeWriting && CanWrite(path));
    }

    private static void SweepLeftoverProbes(string path)
    {
        foreach (string leftover in Directory.EnumerateFiles(path, WriteProbePrefix + "*"))
        {
            try
            {
                File.Delete(leftover);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool CanWrite(string path)
    {
        try
        {
            SweepLeftoverProbes(path);

            using FileStream probe = new(
                Path.Combine(path, WriteProbePrefix + Guid.NewGuid().ToString("N")),
                new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.DeleteOnClose,
                    BufferSize = 0,
                }
            );

            probe.WriteByte(0);

            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
