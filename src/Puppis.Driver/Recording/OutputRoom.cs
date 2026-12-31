using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Ipc;

namespace Puppis.Driver.Recording;

public static class OutputRoom
{
    public static FileErasure? Replaced(RecordingDisks disks, string room, string outputRoot)
    {
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentException.ThrowIfNullOrWhiteSpace(room);

        return disks.IsStillTheRoomOf(outputRoot, room)
            ? null
            : FileErasure.Refused(
                ErasureRefusal.RootOutOfReach,
                $"The disk behind output root '{outputRoot}' is no longer the one that carried that name, so "
                    + "nothing on it is removed."
            );
    }

    public static void RefuseWhatIsNoFile(RecordingDisks disks, string room, string outputRoot, string recordingId)
    {
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentException.ThrowIfNullOrWhiteSpace(room);

        string recorded = Path.Combine(room, RecordingFile.Of(recordingId));

        if (
            disks.IsOnAFoundDisk(outputRoot)
            && UnixFile.WhatStandsAt(recorded) is not (UnixEntryKind.Missing or UnixEntryKind.RegularFile)
        )
        {
            throw new IOException(
                $"What stands under the name of the recording '{recordingId}' on the disk behind the output root "
                    + $"'{outputRoot}' is not an ordinary file, so nothing is written through it."
            );
        }
    }

    public static FileErasure? Missing(string room, string outputRoot, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            using IEnumerator<string> walking = Directory
                .EnumerateFiles(room, "*", SearchOption.AllDirectories)
                .GetEnumerator();

            if (!walking.MoveNext())
            {
                return FileErasure.Refused(
                    ErasureRefusal.RootOutOfReach,
                    $"Output root '{outputRoot}' holds no file at all, which is what it looks like when its "
                        + "mount has gone, so nothing under it is removed."
                );
            }

            return null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "Output root {Root} could not be read, so nothing under it is removed.",
                outputRoot
            );

            return FileErasure.Refused(
                ErasureRefusal.RootOutOfReach,
                $"Output root '{outputRoot}' could not be read, so a file reported missing under it says "
                    + "nothing about whether it was ever there, and nothing under it is removed."
            );
        }
    }
}
