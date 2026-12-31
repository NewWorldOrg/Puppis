using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Contracts;
using Puppis.Driver.Disks;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class WatchedMoveFiles : IMoveFiles
{
    private readonly ManualResetEventSlim writing = new(true);
    private readonly ManualResetEventSlim looking = new(true);

    private string? silent;
    private int flushedToDisk;
    private int writesHeld;
    private int looksHeld;

    public Exception? FailsOnWriting { get; set; }

    public Exception? FailsOnRemoving { get; set; }

    public Action? JustBeforeWritingFails { get; set; }

    public int FlushedToDisk => Volatile.Read(ref flushedToDisk);

    public int WritesHeld => Volatile.Read(ref writesHeld);

    public int LooksHeld => Volatile.Read(ref looksHeld);

    public void HoldWriting() => writing.Reset();

    public void ReleaseWriting() => writing.Set();

    public void HoldLookingThrough(string folder)
    {
        silent = folder;
        looking.Reset();
    }

    public void ReleaseLookingThrough() => looking.Set();

    public IEnumerable<string> LeftBehind(string directory)
    {
        if (silent is { } folder && directory.Contains(folder, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref looksHeld);
            looking.Wait();
        }

        return new MoveFiles().LeftBehind(directory);
    }

    public FileStream OpenToRead(string path) => new MoveFiles().OpenToRead(path);

    public FileStream OpenToWrite(string path) => new Watched(this, path);

    public void Remove(string path)
    {
        if (FailsOnRemoving is { } failure)
        {
            throw failure;
        }

        File.Delete(path);
    }

    private sealed class Watched(WatchedMoveFiles owner, string path)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.None)
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Fail();
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Fail();
            base.Write(buffer, offset, count);
        }

        private void Fail()
        {
            if (!owner.writing.IsSet)
            {
                Interlocked.Increment(ref owner.writesHeld);
                owner.writing.Wait();
            }

            if (owner.FailsOnWriting is { } failure)
            {
                owner.JustBeforeWritingFails?.Invoke();

                throw failure;
            }
        }

        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                Interlocked.Increment(ref owner.flushedToDisk);
            }

            base.Flush(flushToDisk);
        }
    }
}

public sealed class MoveBench : IAsyncDisposable
{
    public const string Shelf = "shelf-0a1b2c3d";

    public const string Spare = "spare-4e5f6a7b";

    public static readonly MovePace Tiny = new(4, 8, 4);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private MoveBench(MovePace pace, IMoveFiles? files, Action<DiskBench>? arrange)
    {
        arrange?.Invoke(Disks);
        To = Disks.Marked("shelf", Shelf);
        Third = Disks.Marked("spare", Spare);
        Places = Disks.Disks();
        Sessions = new TunerSessionManager(
            Disks.Configuration,
            new ScriptedTunerDeviceFactory(),
            Disks.Clock,
            NullLogger<TunerSessionManager>.Instance,
            disks: Places
        );
        Mover = new RecordingMover(
            Places,
            Sessions,
            NullLogger<RecordingMover>.Instance,
            Disks.Clock,
            pace,
            Disks.Room,
            files
        );
    }

    public DiskBench Disks { get; } = new();

    public RecordingDisks Places { get; }

    public TunerSessionManager Sessions { get; }

    public RecordingMover Mover { get; }

    public string From => Disks.Recordings;

    public string To { get; }

    public string Third { get; }

    public SteppedTimeProvider Clock => Disks.Clock;

    public static async Task<MoveBench> Start(
        MovePace? pace = null,
        IMoveFiles? files = null,
        Action<DiskBench>? arrange = null,
        bool untilEveryPlaceIsSwept = true,
        Action<MoveBench>? onceTheDisksWereLookedAt = null
    )
    {
        var bench = new MoveBench(pace ?? Tiny, files, arrange);

        await bench.Places.LookAsync().WaitAsync(Patience);
        onceTheDisksWereLookedAt?.Invoke(bench);
        await bench.Mover.StartAsync(CancellationToken.None).WaitAsync(Patience);

        if (untilEveryPlaceIsSwept)
        {
            await bench.Mover.Swept.WaitAsync(Patience);
        }

        return bench;
    }

    public async Task<MoveAnswer> GivenUpOn(Task<MoveAnswer> asked)
    {
        Clock.AwaitSomethingWaitingOnTheClock(Patience);
        Clock.Advance(RecordingMover.DiskWait - TimeSpan.FromMilliseconds(1));

        Assert.False(asked.IsCompleted, "The answer came before the eight seconds a disk is waited for.");

        Clock.Advance(TimeSpan.FromMilliseconds(1));

        return await asked.WaitAsync(Patience);
    }

    public static byte[] Bytes(int count, int seed = 7) =>
        [.. Enumerable.Range(0, count).Select(at => (byte)((at * 31) + seed))];

    public byte[] Holding(string recordingId, int bytes = 20, string? under = null)
    {
        byte[] written = Bytes(bytes);

        File.WriteAllBytes(Path.Combine(under ?? From, RecordingFile.Of(recordingId)), written);

        return written;
    }

    public static RecordingMoveRequest Asking(string recordingId, string from = "primary", string to = Shelf) =>
        new() { RecordingId = recordingId, From = from, To = to };

    public async Task<MoveAnswer> Begin(string recordingId, string from = "primary", string to = Shelf) =>
        await Mover.BeginAsync(Asking(recordingId, from, to)).WaitAsync(Patience);

    public RecordingMoveDto Now => Assert.Single(Mover.Moves);

    public void AwaitHeld() => Clock.AwaitSomethingWaitingOnTheClock(Patience);

    public RecordingMoveDto RunUntil(Func<RecordingMoveDto, bool> reached)
    {
        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    if (reached(Now))
                    {
                        return true;
                    }

                    Clock.Advance(TimeSpan.FromSeconds(1));

                    return false;
                },
                Patience
            ),
            $"The move never got there; it stands at {Now}."
        );

        return Now;
    }

    public RecordingMoveDto RunToTheEnd() =>
        RunUntil(move => move.State is not (MoveStates.Copying or MoveStates.Verifying));

    public async Task<TunerSession> Recording(string sessionId, string outputRoot, string recordingId)
    {
        SessionStart start = await Sessions
            .BeginAsync(DriverUnderTest.Recording(sessionId, Clock.GetUtcNow().AddHours(1), outputRoot, recordingId))
            .WaitAsync(Patience);

        Assert.True(start.TryGetSession(out TunerSession? session), start.Detail);

        return session;
    }

    public static void End(TunerSession session)
    {
        session.Stop();
        session.WaitForEnd(Patience);
    }

    public async ValueTask DisposeAsync()
    {
        await Mover.StopAsync(CancellationToken.None).WaitAsync(Patience);
        Disks.Dispose();
    }
}
