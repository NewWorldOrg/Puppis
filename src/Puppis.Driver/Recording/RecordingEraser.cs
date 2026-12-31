using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Recording;

public enum ErasureRefusal
{
    None = 0,

    NotARecording = 1,

    UnknownOutputRoot = 2,

    BeingWritten = 3,

    RootOutOfReach = 4,

    FileLeftBehind = 5,

    NotUnderTheRoot = 6,

    FileChanged = 7,

    MarksTheDisk = 8,
}

public sealed record FileErasure
{
    private FileErasure(ErasureRefusal refusal, string detail, bool fileRemoved)
    {
        Refusal = refusal;
        Detail = detail;
        FileRemoved = fileRemoved;
    }

    public ErasureRefusal Refusal { get; }

    public string Detail { get; }

    public bool FileRemoved { get; }

    public static FileErasure Erased(bool fileRemoved) =>
        new(ErasureRefusal.None, string.Empty, fileRemoved);

    public static FileErasure Refused(ErasureRefusal refusal, string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);

        if (refusal is ErasureRefusal.None || !Enum.IsDefined(refusal))
        {
            throw new ArgumentOutOfRangeException(
                nameof(refusal),
                refusal,
                "A refusal names the one reason it refused."
            );
        }

        return new FileErasure(refusal, detail, fileRemoved: false);
    }
}

public sealed class RecordingEraser(
    RecordingDisks disks,
    TunerSessionManager sessions,
    ILogger<RecordingEraser> logger
)
{
    public static bool NamesARecordingFile(string? recordingId) =>
        WireName.IsUsable(recordingId) && !recordingId!.StartsWith('.');

    public static bool LiesDirectlyUnder(string room, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string held = Path.TrimEndingDirectorySeparator(Path.GetFullPath(room));
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        return string.Equals(Path.GetDirectoryName(full), held, StringComparison.Ordinal);
    }

    public FileErasure Erase(string? recordingId, string? outputRoot)
    {
        if (!NamesARecordingFile(recordingId))
        {
            return FileErasure.Refused(
                ErasureRefusal.NotARecording,
                $"A recording is named by {WireName.Description}, and never by a name beginning with '.', "
                    + "so this driver holds no file of that name to remove."
            );
        }

        if (!disks.TryResolve(outputRoot, out string? room))
        {
            string declared = string.Join(", ", disks.Names);

            return FileErasure.Refused(
                ErasureRefusal.UnknownOutputRoot,
                $"This driver declares no output root called '{outputRoot}'; it declares {declared}."
            );
        }

        using IDisposable? held = sessions.ClaimForErasure(recordingId!);

        if (held is null)
        {
            return FileErasure.Refused(
                ErasureRefusal.BeingWritten,
                $"The recording '{recordingId}' is being written, so its file stays where it is until "
                    + "the session writing it has ended."
            );
        }

        if (OutputRoom.Missing(room, outputRoot!, logger) is { } gone)
        {
            return gone;
        }

        using HeldRoom? kept = disks.HoldTheRoomOf(outputRoot, room);

        if (kept is null)
        {
            return OutputRoom.Replaced(outputRoot!);
        }

        string recorded = Path.Combine(kept.Path, RecordingFile.Of(recordingId));

        if (!LiesDirectlyUnder(kept.Path, recorded))
        {
            return FileErasure.Refused(
                ErasureRefusal.NotARecording,
                $"The file recording '{recordingId}' is named by does not sit directly in the output root "
                    + $"'{outputRoot}', so nothing is removed."
            );
        }

        bool wasThere = File.Exists(recorded);

        try
        {
            File.Delete(recorded);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "The file of recording {RecordingId} under output root {Root} could not be removed.",
                recordingId,
                outputRoot
            );

            return FileErasure.Refused(
                ErasureRefusal.FileLeftBehind,
                $"The file of recording '{recordingId}' under output root '{outputRoot}' could not be "
                    + "removed; the driver log says why."
            );
        }

        logger.LogInformation(
            "The file of recording {RecordingId} under output root {Root} was removed on request; it {WasThere}.",
            recordingId,
            outputRoot,
            wasThere ? "was there" : "was already gone"
        );

        return FileErasure.Erased(wasThere);
    }
}
