using System.Collections.Concurrent;
using System.Security.Cryptography;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Ipc;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Recording;

public static class MovingFile
{
    public const string Prefix = ".carina-moving.";

    public static string Of(string recordingId) => Prefix + RecordingFile.Of(recordingId);

    public static string? RecordingOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return path.StartsWith(Prefix, StringComparison.Ordinal)
            ? StrayFileEraser.RecordingNamedBy(path[Prefix.Length..])
            : null;
    }
}

public sealed record MovePace(int ChunkBytes, long FlushBytes, long BytesPerSecond)
{
    public static readonly MovePace Default = new(
        8 * 1024 * 1024,
        RecordingWriter.FlushInterval,
        64L * 1024 * 1024
    );
}

public interface IMoveFiles
{
    FileStream OpenToRead(string path);

    FileStream OpenToWrite(string path);

    void Remove(string path);

    IEnumerable<string> LeftBehind(string directory);
}

public sealed class MoveFiles : IMoveFiles
{
    public FileStream OpenToRead(string path)
    {
        using UnixFile.PinnedEntry pinned = UnixFile.Pin(path);

        return pinned.Kind switch
        {
            UnixEntryKind.RegularFile => new FileStream(
                pinned.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                1,
                FileOptions.SequentialScan
            ),
            UnixEntryKind.Missing => throw new FileNotFoundException($"There is no file at '{path}' to read.", path),
            _ => throw new IOException($"What stands at '{path}' is not an ordinary file, so it is not opened to be read."),
        };
    }

    public FileStream OpenToWrite(string path) =>
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.None);

    public void Remove(string path) => File.Delete(path);

    public IEnumerable<string> LeftBehind(string directory) =>
        Directory
            .EnumerateFiles(directory, MovingFile.Prefix + "*")
            .Where(path => Path.GetFileName(path).StartsWith(MovingFile.Prefix, StringComparison.Ordinal));
}

public enum MoveRefusal
{
    None = 0,

    Rejected = 1,

    UnknownOutputRoot = 2,

    RootOutOfReach = 3,

    BeingWritten = 4,

    MoveUnderWay = 5,

    DiskIsRecording = 6,

    SourceMissing = 7,

    NoRoomLeft = 8,

    TargetHoldsAnotherFile = 9,

    TargetNotInPlace = 10,

    FileLeftBehind = 11,
}

public sealed record MoveAnswer(MoveRefusal Refusal, string Detail, RecordingMoveDto? Move = null);

public sealed record SourceErasure(MoveRefusal Refusal, string Detail, bool FileRemoved = false);

public sealed record MoveStop(MoveRefusal Refusal, string Detail, IReadOnlyList<RecordingMoveDto> Moves);

public sealed class RecordingMover(
    RecordingDisks disks,
    TunerSessionManager sessions,
    ILogger<RecordingMover> logger,
    TimeProvider? clock = null,
    MovePace? pace = null,
    IDiskRoom? room = null,
    IMoveFiles? files = null
) : IHostedService
{
    public static readonly TimeSpan DiskWait = RecordingDisks.DisksWait;

    private const int NoSpaceLeftOnDevice = 28;
    private const int QuotaExceeded = 122;

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly MovePace step = pace ?? MovePace.Default;
    private readonly IDiskRoom rooms = room ?? new DiskRoom();
    private readonly IMoveFiles opener = files ?? new MoveFiles();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> sweeps = new(StringComparer.Ordinal);

    private Move? latest;
    private Move? arriving;

    public Task Swept => Task.WhenAll(sweeps.Values);

    public IReadOnlyList<RecordingMoveDto> Moves =>
        Volatile.Read(ref latest) is { } move ? [move.Snapshot()] : [];

    public static bool IsOutOfRoom(IOException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return failure.HResult is NoSpaceLeftOnDevice or QuotaExceeded;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.RecordingAsked += StopOn;

        foreach (string name in disks.Names)
        {
            sweeps[name] = Task.Run(() => Sweep(name), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.RecordingAsked -= StopOn;

        if (Volatile.Read(ref latest) is not { IsWorking: true } move)
        {
            return;
        }

        try
        {
            await move.Stop.CancelAsync();
            await move.Work.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The driver stopped before the copy of a recording being moved had let go of its file.");
        }
    }

    public async Task<MoveAnswer> BeginAsync(
        RecordingMoveRequest? request,
        CancellationToken cancellationToken = default
    )
    {
        if (
            request is null
            || !RecordingEraser.NamesARecordingFile(request.RecordingId)
            || string.Equals(request.From, request.To, StringComparison.Ordinal)
        )
        {
            return new MoveAnswer(
                MoveRefusal.Rejected,
                $"A move names a recording by {WireName.Description}, never by a name beginning with '.', and two "
                    + "different output roots, so nothing is moved."
            );
        }

        if (Unknown(request.From, request.To, out string from, out string to) is { } unknown)
        {
            return new MoveAnswer(MoveRefusal.UnknownOutputRoot, unknown);
        }

        if (Silent(request.From, request.To) is { } silent)
        {
            return new MoveAnswer(MoveRefusal.RootOutOfReach, silent);
        }

        var asking = new Asking();
        Task<MoveAnswer> preparing = PreparedAsync(request, from, to, asking);
        bool answered;

        try
        {
            answered = await InTimeAsync(preparing, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            asking.TryLeave();

            throw;
        }

        return answered || !asking.TryLeave() ? await preparing : GivenUp(request, asking);
    }

    public async Task<MoveStop> StopTheCopyAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref latest) is not { IsWorking: true } move)
        {
            return new MoveStop(MoveRefusal.None, string.Empty, Moves);
        }

        await move.Stop.CancelAsync();

        return await InTimeAsync(move.Work, cancellationToken)
            ? new MoveStop(MoveRefusal.None, string.Empty, Moves)
            : new MoveStop(
                MoveRefusal.RootOutOfReach,
                $"The copy of recording '{move.Request.RecordingId}' was told to stop, but the disk it reads or "
                    + $"writes has not answered in {DiskWait.TotalSeconds:0} seconds, so it has not let go yet.",
                Moves
            );
    }

    public SourceErasure EraseSource(string? recordingId, string? from, string? to)
    {
        if (
            !RecordingEraser.NamesARecordingFile(recordingId)
            || string.Equals(from, to, StringComparison.Ordinal)
        )
        {
            return new SourceErasure(
                MoveRefusal.Rejected,
                $"The source of a move is named by a recording id that is {WireName.Description}, never one "
                    + "beginning with '.', and by two different output roots, so nothing is removed."
            );
        }

        if (Unknown(from, to, out string source, out string target) is { } unknown)
        {
            return new SourceErasure(MoveRefusal.UnknownOutputRoot, unknown);
        }

        if (Silent(from, to) is { } silent)
        {
            return new SourceErasure(MoveRefusal.RootOutOfReach, silent);
        }

        using IDisposable? claim = sessions.ClaimForErasure(recordingId!);

        if (claim is null)
        {
            return new SourceErasure(
                MoveRefusal.BeingWritten,
                $"The recording '{recordingId}' is being written, moved or thrown away, so its file stays where it is."
            );
        }

        try
        {
            return EraseClaimed(recordingId!, from!, to!, source, target);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "The file of recording {RecordingId} under output root {Root} could not be removed after its move.",
                recordingId,
                from
            );

            return new SourceErasure(
                MoveRefusal.FileLeftBehind,
                $"The file of recording '{recordingId}' under output root '{from}' could not be removed; the "
                    + "driver log says why."
            );
        }
    }

    private SourceErasure EraseClaimed(string recordingId, string from, string to, string source, string target)
    {
        if (OutOfReach(from, to, source, target) is { } gone)
        {
            return new SourceErasure(MoveRefusal.RootOutOfReach, gone);
        }

        using HeldRoom? keeping = disks.HoldTheRoomOf(from, source);
        using HeldRoom? placing = keeping is null ? null : disks.HoldTheRoomOf(to, target);

        if (keeping is null || placing is null)
        {
            return new SourceErasure(MoveRefusal.RootOutOfReach, NoLongerTheDisk(keeping is null ? from : to));
        }

        var kept = new FileInfo(Path.Combine(keeping.Path, RecordingFile.Of(recordingId)));

        if (!kept.Exists)
        {
            return new SourceErasure(MoveRefusal.None, string.Empty);
        }

        var placed = new FileInfo(Path.Combine(placing.Path, RecordingFile.Of(recordingId)));

        if (UnixFile.WhatStandsAt(placed.FullName) is not UnixEntryKind.RegularFile || placed.Length != kept.Length)
        {
            return new SourceErasure(
                MoveRefusal.TargetNotInPlace,
                $"Output root '{to}' holds no file of recording '{recordingId}' of the size of the one under "
                    + $"'{from}', so the one under '{from}' stays where it is."
            );
        }

        if (UnixFile.IsTheSameEntry(kept.FullName, placed.FullName))
        {
            return new SourceErasure(
                MoveRefusal.Rejected,
                $"What output roots '{from}' and '{to}' hold of recording '{recordingId}' is one file under two "
                    + "names, so removing it under one would remove it under both, and it stays where it is."
            );
        }

        opener.Remove(kept.FullName);
        logger.LogInformation(
            "The file of recording {RecordingId} under output root {From} was removed, now that it is in place under {To}.",
            recordingId,
            from,
            to
        );

        return new SourceErasure(MoveRefusal.None, string.Empty, FileRemoved: true);
    }

    private async Task<bool> InTimeAsync(Task work, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(DiskWait, time);
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(
            limit.Token,
            cancellationToken
        );

        try
        {
            await work.WaitAsync(either.Token);

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return work.IsCompleted;
        }
    }

    private async Task<MoveAnswer> PreparedAsync(RecordingMoveRequest request, string from, string to, Asking asking)
    {
        await Task.WhenAll(SweepOf(request.From), SweepOf(request.To));

        asking.IsBehindAnother = true;
        await gate.WaitAsync();
        asking.IsBehindAnother = false;

        try
        {
            return asking.HasLeft
                ? GivenUp(request, asking)
                : await Task.Run(() => BeginAlone(request, from, to, asking));
        }
        finally
        {
            gate.Release();
        }
    }

    private Task SweepOf(string outputRoot) => sweeps.GetValueOrDefault(outputRoot) ?? Task.CompletedTask;

    private static MoveAnswer GivenUp(RecordingMoveRequest request, Asking asking) =>
        asking.IsBehindAnother
            ? new MoveAnswer(
                MoveRefusal.MoveUnderWay,
                "Another move is being prepared and its disk has not answered yet, and one recording is moved at a time."
            )
            : Refused(
                MoveRefusal.RootOutOfReach,
                request,
                $"one of the two has not answered in {DiskWait.TotalSeconds:0} seconds"
            );

    private string? Silent(string? from, string? to) => SilentOne(from) ?? SilentOne(to);

    private string? SilentOne(string? outputRoot) =>
        disks.MeasurementIsOverdue(outputRoot)
            ? $"Output root '{outputRoot}' has not yet answered how much room it has, so nothing on it is touched "
                + "until it does."
            : null;

    private MoveAnswer BeginAlone(RecordingMoveRequest request, string from, string to, Asking asking)
    {
        Move? before = Volatile.Read(ref latest);

        if (before is { IsWorking: true })
        {
            return before.Asks(request)
                ? new MoveAnswer(MoveRefusal.None, string.Empty, before.Snapshot())
                : new MoveAnswer(
                    MoveRefusal.MoveUnderWay,
                    $"The recording '{before.Request.RecordingId}' is being copied, and one recording is copied at a time."
                );
        }

        string target = Path.Combine(to, RecordingFile.Of(request.RecordingId));

        if (
            before is not null
            && before.Asks(request)
            && before.StillInPlace(Path.Combine(from, RecordingFile.Of(request.RecordingId)), target)
        )
        {
            return new MoveAnswer(MoveRefusal.None, string.Empty, before.Snapshot());
        }

        if (sessions.ClaimForErasure(request.RecordingId) is not { } claim)
        {
            return new MoveAnswer(
                MoveRefusal.BeingWritten,
                $"The recording '{request.RecordingId}' is being written or thrown away, so it is not moved."
            );
        }

        MoveAnswer answer = Refused(MoveRefusal.RootOutOfReach, request, "one of the two could not be read");

        try
        {
            answer = BeginClaimed(request, from, to, target, claim, asking);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "The move of recording {RecordingId} from {From} to {To} could not be prepared.",
                request.RecordingId,
                request.From,
                request.To
            );
        }
        finally
        {
            if (answer.Move is null)
            {
                claim.Dispose();
            }
        }

        return answer;
    }

    private MoveAnswer BeginClaimed(
        RecordingMoveRequest request,
        string from,
        string to,
        string target,
        IDisposable claim,
        Asking asking
    )
    {
        if ((OutOfReach(request.From, request.To, from, to) ?? Replaced(request.From, request.To, from, to)) is { } gone)
        {
            return new MoveAnswer(MoveRefusal.RootOutOfReach, gone);
        }

        if (RecordingOn(request) is { } recording)
        {
            return recording;
        }

        var kept = new FileInfo(Path.Combine(from, RecordingFile.Of(request.RecordingId)));

        if (UnixFile.WhatStandsAt(kept.FullName) is not UnixEntryKind.RegularFile)
        {
            return Refused(MoveRefusal.SourceMissing, request, $"'{request.From}' holds no file of that recording");
        }

        var placed = new FileInfo(target);

        if (
            UnixFile.WhatStandsAt(target) is not (UnixEntryKind.Missing or UnixEntryKind.RegularFile)
            || (placed.Exists && placed.Length != kept.Length)
        )
        {
            return Refused(
                MoveRefusal.TargetHoldsAnotherFile,
                request,
                $"'{request.To}' already holds something else under that name, which is left as it is"
            );
        }

        if (UnixFile.IsTheSameEntry(kept.FullName, target))
        {
            return Refused(
                MoveRefusal.Rejected,
                request,
                "the two hold one and the same file under two names, so there is nowhere to move it to"
            );
        }

        string temporary = Path.Combine(to, MovingFile.Of(request.RecordingId));

        if (!placed.Exists)
        {
            RemoveIn(to, request.To, MovingFile.Of(request.RecordingId));
            SweepIn(to, request.To);

            if (FreeIn(to) < kept.Length)
            {
                return Refused(MoveRefusal.NoRoomLeft, request, $"it does not fit in the room left under '{request.To}'");
            }
        }

        var move = new Move(request, kept.Length, placed.Exists, claim);

        move.Work = placed.Exists
            ? new Task(() => Compare(move, kept.FullName, target, from, to), TaskCreationOptions.LongRunning)
            : new Task(() => Copy(move, kept.FullName, temporary, target, from, to), TaskCreationOptions.LongRunning);
        Volatile.Write(ref arriving, move);

        if (RecordingOn(request) is { } begun)
        {
            Volatile.Write(ref arriving, null);

            return begun;
        }

        if (!asking.TryStart())
        {
            Volatile.Write(ref arriving, null);

            return GivenUp(request, asking);
        }

        var asItBegins = new MoveAnswer(MoveRefusal.None, string.Empty, move.Snapshot());

        Volatile.Write(ref latest, move);
        Volatile.Write(ref arriving, null);
        move.Work.Start();
        logger.LogInformation(
            "Recording {RecordingId} is being moved from output root {From} to {To}.",
            request.RecordingId,
            request.From,
            request.To
        );

        return asItBegins;
    }

    private MoveAnswer? RecordingOn(RecordingMoveRequest request) =>
        sessions.IsRecordingOn(request.From) || sessions.IsRecordingOn(request.To)
            ? Refused(
                MoveRefusal.DiskIsRecording,
                request,
                "a programme is being recorded on one of the two, and a copy beside it could hold its writes up"
            )
            : null;

    private static MoveAnswer Refused(MoveRefusal refusal, RecordingMoveRequest request, string why) =>
        new(
            refusal,
            $"The recording '{request.RecordingId}' is not moved from output root '{request.From}' to "
                + $"'{request.To}': {why}."
        );

    private string? Unknown(string? from, string? to, out string source, out string target)
    {
        source = string.Empty;
        target = string.Empty;

        foreach (string? name in (string?[])[from, to])
        {
            if (!disks.TryResolve(name, out _))
            {
                return $"This driver declares no output root called '{name}'; it declares {string.Join(", ", disks.Names)}.";
            }
        }

        disks.TryResolve(from, out string? resolvedFrom);
        disks.TryResolve(to, out string? resolvedTo);
        source = resolvedFrom ?? string.Empty;
        target = resolvedTo ?? string.Empty;

        return source.Length is 0 || target.Length is 0
            ? $"This driver no longer declares both '{from}' and '{to}'."
            : null;
    }

    private static string? OutOfReach(string from, string to, string source, string target)
    {
        if (!Directory.Exists(source))
        {
            return $"The folder of output root '{from}' is not there, which is what it looks like when its disk has gone.";
        }

        return Directory.Exists(target)
            ? null
            : $"The folder of output root '{to}' is not there, which is what it looks like when its disk has gone.";
    }

    private string? Replaced(string from, string to, string source, string target)
    {
        if (!disks.IsStillTheRoomOf(from, source))
        {
            return NoLongerTheDisk(from);
        }

        return disks.IsStillTheRoomOf(to, target) ? null : NoLongerTheDisk(to);
    }

    private static string NoLongerTheDisk(string outputRoot) =>
        $"The disk behind output root '{outputRoot}' is no longer the one that carried that name, so nothing on it is touched.";

    private void RemoveIn(string directory, string outputRoot, string name)
    {
        using HeldRoom held =
            disks.HoldTheRoomOf(outputRoot, directory) ?? throw new IOException(NoLongerTheDisk(outputRoot));

        opener.Remove(Path.Combine(held.Path, name));
    }

    private long FreeIn(string directory)
    {
        try
        {
            return rooms.Measure(directory, probeWriting: false).FreeBytes;
        }
        catch (Exception failure)
            when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue;
        }
    }

    private void StopOn(string outputRoot)
    {
        foreach (Move? move in (Move?[])[Volatile.Read(ref arriving), Volatile.Read(ref latest)])
        {
            if (move is { IsWorking: true, Stop.IsCancellationRequested: false } && move.Touches(outputRoot))
            {
                logger.LogInformation(
                    "The copy of recording {RecordingId} stops because a recording was asked for on output root {Root}.",
                    move.Request.RecordingId,
                    outputRoot
                );
                move.Stop.Cancel();
            }
        }
    }

    private void Copy(Move move, string source, string temporary, string target, string from, string to)
    {
        try
        {
            using HeldRoom? placing = HeldToPlaceIn(move, from, to);

            if (placing is null)
            {
                return;
            }

            string copy = Path.Combine(placing.Path, Path.GetFileName(temporary));
            string placed = Path.Combine(placing.Path, Path.GetFileName(target));
            byte[] read = Transfer(move, source, copy);

            move.Verify();

            (long length, byte[] written) = ReadBack(move, copy);

            if (length != move.Total || !written.AsSpan().SequenceEqual(read) || new FileInfo(source).Length != length)
            {
                Discard(temporary, move.Request.To);
                move.End(MoveStates.Failed, MoveProblems.Mismatch);

                return;
            }

            if (File.Exists(placed))
            {
                Discard(temporary, move.Request.To);
                move.End(MoveStates.Failed, MoveProblems.TargetHoldsAnotherFile);

                return;
            }

            if (Lost(move, from, to))
            {
                Discard(temporary, move.Request.To);

                return;
            }

            File.Move(copy, placed, overwrite: true);
            Place(move, placing.Path, read);
        }
        catch (OperationCanceledException)
        {
            Discard(temporary, move.Request.To);
            move.End(MoveStates.Stopped);
        }
        catch (Exception failure)
        {
            Discard(temporary, move.Request.To);
            Fail(move, failure, source, from, to);
        }
    }

    private HeldRoom? HeldToPlaceIn(Move move, string from, string to)
    {
        if (Lost(move, from, to))
        {
            return null;
        }

        HeldRoom? placing = disks.HoldTheRoomOf(move.Request.To, to);

        _ = Lost(move, placing is null ? NoLongerTheDisk(move.Request.To) : null);

        return placing;
    }

    private bool Lost(Move move, string from, string to) =>
        Lost(move, Replaced(move.Request.From, move.Request.To, from, to));

    private bool Lost(Move move, string? replaced)
    {
        if (replaced is null)
        {
            return false;
        }

        logger.LogWarning(
            "The move of recording {RecordingId} from {From} to {To} goes no further: {Why}",
            move.Request.RecordingId,
            move.Request.From,
            move.Request.To,
            replaced
        );
        move.End(MoveStates.Failed, SessionRefusalTitles.OutputUnavailable);

        return true;
    }

    private void Compare(Move move, string source, string target, string from, string to)
    {
        try
        {
            (long kept, byte[] read) = ReadBack(move, source);
            (long placed, byte[] written) = ReadBack(move, target);

            if (kept != placed || !written.AsSpan().SequenceEqual(read))
            {
                move.End(MoveStates.Failed, MoveProblems.TargetHoldsAnotherFile);

                return;
            }

            using HeldRoom placing =
                disks.HoldTheRoomOf(move.Request.To, to) ?? throw new IOException(NoLongerTheDisk(move.Request.To));

            Place(move, placing.Path, read);
        }
        catch (OperationCanceledException)
        {
            move.End(MoveStates.Stopped);
        }
        catch (Exception failure)
        {
            Fail(move, failure, source, from, to);
        }
    }

    private byte[] Transfer(Move move, string source, string temporary)
    {
        using FileStream reading = opener.OpenToRead(source);
        using FileStream writing = opener.OpenToWrite(temporary);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = new byte[step.ChunkBytes];
        long unflushed = 0;

        while (true)
        {
            move.Stop.Token.ThrowIfCancellationRequested();

            DateTimeOffset startedAt = time.GetUtcNow();
            int read = reading.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);

            if (read is 0)
            {
                break;
            }

            hash.AppendData(chunk, 0, read);
            writing.Write(chunk.AsSpan(0, read));
            unflushed += read;

            if (unflushed >= step.FlushBytes)
            {
                writing.Flush(flushToDisk: true);
                unflushed = 0;
            }

            move.Copied(read);
            Pace(move, startedAt, read);
        }

        writing.Flush(flushToDisk: true);
        UnixFile.ForgetCached(writing.SafeFileHandle);

        return hash.GetHashAndReset();
    }

    private (long Length, byte[] Hash) ReadBack(Move move, string path)
    {
        using FileStream reading = opener.OpenToRead(path);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = new byte[step.ChunkBytes];
        long length = 0;

        while (true)
        {
            move.Stop.Token.ThrowIfCancellationRequested();

            DateTimeOffset startedAt = time.GetUtcNow();
            int read = reading.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);

            if (read is 0)
            {
                return (length, hash.GetHashAndReset());
            }

            hash.AppendData(chunk, 0, read);
            length += read;
            Pace(move, startedAt, read);
        }
    }

    private void Pace(Move move, DateTimeOffset startedAt, int done)
    {
        TimeSpan took = time.GetUtcNow() - startedAt;
        TimeSpan wait = TimeSpan.FromSeconds((double)done / step.BytesPerSecond)
            - (took > TimeSpan.Zero ? took : TimeSpan.Zero);

        if (wait > TimeSpan.Zero)
        {
            Task.Delay(wait, time, move.Stop.Token).GetAwaiter().GetResult();
        }
    }

    private void Place(Move move, string through, byte[] hash)
    {
        UnixFile.FlushDirectory(through);
        move.End(MoveStates.Placed, sha256: Convert.ToHexStringLower(hash));
        logger.LogInformation(
            "Recording {RecordingId} is in place under output root {To}; the file under {From} is untouched.",
            move.Request.RecordingId,
            move.Request.To,
            move.Request.From
        );
    }

    private void Fail(Move move, Exception failure, string source, string from, string to)
    {
        logger.LogWarning(
            failure,
            "The move of recording {RecordingId} from {From} to {To} failed.",
            move.Request.RecordingId,
            move.Request.From,
            move.Request.To
        );
        move.End(MoveStates.Failed, WhyItFailed(move, failure, source, from, to));
    }

    private string WhyItFailed(Move move, Exception failure, string source, string from, string to)
    {
        if (failure is IOException full && IsOutOfRoom(full))
        {
            return MoveProblems.NoRoomLeft;
        }

        return File.Exists(source)
            && Directory.Exists(to)
            && Replaced(move.Request.From, move.Request.To, from, to) is null
            ? MoveProblems.CopyFailed
            : SessionRefusalTitles.OutputUnavailable;
    }

    private void Discard(string temporary, string outputRoot)
    {
        using HeldRoom? held = disks.HoldTheRoomOf(outputRoot, Path.GetDirectoryName(temporary)!);

        if (held is null)
        {
            logger.LogWarning(
                "The disk behind output root {Root} is no longer the one that carried that name, so what a move left on it stays where it is.",
                outputRoot
            );

            return;
        }

        try
        {
            opener.Remove(Path.Combine(held.Path, Path.GetFileName(temporary)));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(failure, "What was copied of a recording being moved could not be removed.");
        }
    }

    private void Sweep(string outputRoot)
    {
        if (disks.TryResolve(outputRoot, out string? directory))
        {
            SweepIn(directory, outputRoot);
        }
    }

    private void SweepIn(string directory, string outputRoot)
    {
        try
        {
            foreach (string leftover in opener.LeftBehind(directory))
            {
                DiscardUnlessItIsAllThereIs(leftover, outputRoot);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                failure,
                "Output root {Root} could not be looked through for what an unfinished move left behind.",
                outputRoot
            );
        }
    }

    private void DiscardUnlessItIsAllThereIs(string leftover, string outputRoot)
    {
        string recording = Path.GetFileName(leftover)[MovingFile.Prefix.Length..];

        if (IsHeldSomewhere(recording))
        {
            Discard(leftover, outputRoot);

            return;
        }

        logger.LogWarning(
            "An unfinished move left a copy of {Recording} under output root {Root}, and no output root holds "
                + "that recording under its own name, so the copy may be all there is of it and stays where it is.",
            recording,
            outputRoot
        );
    }

    private bool IsHeldSomewhere(string recording) =>
        disks.Names.Any(name =>
            !disks.MeasurementIsOverdue(name)
            && disks.TryResolve(name, out string? directory)
            && File.Exists(Path.Combine(directory, recording))
            && IsHeldIn(name, directory, recording)
        );

    private bool IsHeldIn(string name, string directory, string recording)
    {
        using HeldRoom? held = disks.HoldTheRoomOf(name, directory);

        return held is not null && File.Exists(Path.Combine(held.Path, recording));
    }

    private sealed class Asking
    {
        private const int Waiting = 0;
        private const int Gone = 1;
        private const int Started = 2;

        private int state;
        private int behind;

        public bool IsBehindAnother
        {
            get => Volatile.Read(ref behind) is 1;
            set => Volatile.Write(ref behind, value ? 1 : 0);
        }

        public bool HasLeft => Volatile.Read(ref state) is Gone;

        public bool TryLeave() => Interlocked.CompareExchange(ref state, Gone, Waiting) is Waiting;

        public bool TryStart() => Interlocked.CompareExchange(ref state, Started, Waiting) is Waiting;
    }

    private sealed class Move(RecordingMoveRequest request, long total, bool inPlace, IDisposable claim)
    {
        private readonly Lock gate = new();

        private long copied = inPlace ? total : 0;
        private string state = inPlace ? MoveStates.Verifying : MoveStates.Copying;
        private string? sha256;
        private string? problem;

        public RecordingMoveRequest Request => request;

        public long Total => total;

        public CancellationTokenSource Stop { get; } = new();

        public Task Work { get; set; } = Task.CompletedTask;

        public bool IsWorking
        {
            get
            {
                lock (gate)
                {
                    return state is MoveStates.Copying or MoveStates.Verifying;
                }
            }
        }

        public bool Asks(RecordingMoveRequest other) =>
            string.Equals(request.RecordingId, other.RecordingId, StringComparison.Ordinal)
            && string.Equals(request.From, other.From, StringComparison.Ordinal)
            && string.Equals(request.To, other.To, StringComparison.Ordinal);

        public bool Touches(string outputRoot) =>
            string.Equals(request.From, outputRoot, StringComparison.Ordinal)
            || string.Equals(request.To, outputRoot, StringComparison.Ordinal);

        public bool StillInPlace(string source, string target)
        {
            lock (gate)
            {
                if (state is not MoveStates.Placed)
                {
                    return false;
                }
            }

            var kept = new FileInfo(source);
            var placed = new FileInfo(target);

            return kept.Exists && placed.Exists && kept.Length == total && placed.Length == total;
        }

        public void Copied(int more)
        {
            lock (gate)
            {
                copied += more;
            }
        }

        public void Verify()
        {
            lock (gate)
            {
                state = MoveStates.Verifying;
            }
        }

        public void End(string final, string? why = null, string? sha256 = null)
        {
            claim.Dispose();

            lock (gate)
            {
                state = final;
                problem = why;
                this.sha256 = sha256;
            }
        }

        public RecordingMoveDto Snapshot()
        {
            lock (gate)
            {
                return new RecordingMoveDto
                {
                    RecordingId = request.RecordingId,
                    From = request.From,
                    To = request.To,
                    BytesCopied = copied,
                    BytesTotal = total,
                    State = state,
                    Sha256 = sha256,
                    Problem = problem,
                };
            }
        }
    }
}
