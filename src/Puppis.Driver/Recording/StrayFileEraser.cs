using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Recording;

public sealed class StrayFileEraser(
    RecordingDisks disks,
    TunerSessionManager sessions,
    ILogger<StrayFileEraser> logger
)
{
    public static string? PlaceUnder(string room, string? path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);

        if (
            string.IsNullOrEmpty(path)
            || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains('\0', StringComparison.Ordinal)
            || Path.IsPathRooted(path)
            || path.Split('/').Any(segment => segment is "" or "." or "..")
        )
        {
            return null;
        }

        string held = Path.TrimEndingDirectorySeparator(Path.GetFullPath(room));
        string full = Path.GetFullPath(Path.Combine(held, path));

        return full.StartsWith(held + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : null;
    }

    public static string? RecordingNamedBy(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (
            path.Contains('/', StringComparison.Ordinal)
            || !path.EndsWith(RecordingFile.Extension, StringComparison.Ordinal)
        )
        {
            return null;
        }

        string stem = path[..^RecordingFile.Extension.Length];

        return RecordingEraser.NamesARecordingFile(stem) ? stem : null;
    }

    public FileErasure Erase(StrayFileErasureRequest? request)
    {
        if (request is null)
        {
            return FileErasure.Refused(
                ErasureRefusal.NotUnderTheRoot,
                "The request names no file, so nothing is removed."
            );
        }

        if (!disks.TryResolve(request.OutputRoot, out string? room))
        {
            string declared = string.Join(", ", disks.Names);

            return FileErasure.Refused(
                ErasureRefusal.UnknownOutputRoot,
                $"This driver declares no output root called '{request.OutputRoot}'; it declares {declared}."
            );
        }

        if (PlaceUnder(room, request.Path) is not { } full || ThroughALink(room, full))
        {
            return FileErasure.Refused(
                ErasureRefusal.NotUnderTheRoot,
                $"'{request.Path}' does not name a file inside output root '{request.OutputRoot}' reached "
                    + "without following a link, so nothing is removed."
            );
        }

        string? recordingId = RecordingNamedBy(request.Path) ?? MovingFile.RecordingOf(request.Path);
        using IDisposable? claim = recordingId is null
            ? null
            : sessions.ClaimForErasure(recordingId);

        if (recordingId is not null && claim is null)
        {
            return FileErasure.Refused(
                ErasureRefusal.BeingWritten,
                $"'{request.Path}' is a file of recording '{recordingId}', which is being written or moved, so "
                    + "it stays where it is."
            );
        }

        if (OutputRoom.Missing(room, request.OutputRoot, logger) is { } gone)
        {
            return gone;
        }

        using HeldRoom? held = disks.HoldTheRoomOf(request.OutputRoot, room);

        if (held is null)
        {
            return OutputRoom.Replaced(request.OutputRoot);
        }

        string found = Path.Combine(held.Path, Path.GetRelativePath(room, full));

        if (disks.HoldsTheMark(request.OutputRoot, request.Path, held.Through))
        {
            return FileErasure.Refused(
                ErasureRefusal.MarksTheDisk,
                $"'{request.Path}' is what names the disk behind output root '{request.OutputRoot}'; without it "
                    + "the recordings on that disk could no longer be found, so it stays where it is."
            );
        }

        if (Changed(new FileInfo(found), request) is { } changed)
        {
            return FileErasure.Refused(ErasureRefusal.FileChanged, changed);
        }

        try
        {
            File.Delete(found);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "{Path} under output root {Root} could not be removed.",
                request.Path,
                request.OutputRoot
            );

            return FileErasure.Refused(
                ErasureRefusal.FileLeftBehind,
                $"'{request.Path}' under output root '{request.OutputRoot}' could not be removed; the driver "
                    + "log says why."
            );
        }

        logger.LogInformation(
            "{Path} under output root {Root}, which no recording owns, was removed on request.",
            request.Path,
            request.OutputRoot
        );

        return FileErasure.Erased(true);
    }

    private static string? Changed(FileInfo file, StrayFileErasureRequest request)
    {
        if (!file.Exists)
        {
            return $"'{request.Path}' is no longer there, so there is nothing of it to remove.";
        }

        if (file.Length != request.SizeBytes)
        {
            return $"'{request.Path}' holds {file.Length} bytes where {request.SizeBytes} were asked about, "
                + "so it is not the file that was found and it is left where it is.";
        }

        return StrayFileStamp.Truncated(file.LastWriteTimeUtc) == request.LastWrittenAt.UtcDateTime
            ? null
            : $"'{request.Path}' was written to after it was found, so it is not the file that was found "
                + "and it is left where it is.";
    }

    private static bool ThroughALink(string room, string full)
    {
        string held = Path.TrimEndingDirectorySeparator(Path.GetFullPath(room));
        string? current = full;

        try
        {
            while (current is not null && !string.Equals(current, held, StringComparison.Ordinal))
            {
                if (Path.Exists(current) && new FileInfo(current).LinkTarget is not null)
                {
                    return true;
                }

                current = Path.GetDirectoryName(current);
            }

            return current is null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
