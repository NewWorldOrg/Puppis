using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Recording;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long ticks = start.UtcTicks;
    private int waiting;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

    public int Waiting => Volatile.Read(ref waiting);

    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var counted = new CountedTimer(this);

        counted.Wraps(base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        counted.Change(dueTime, period);

        return counted;
    }

    private sealed class CountedTimer(ManualTimeProvider clock) : ITimer
    {
        private readonly Lock gate = new();

        private ITimer? inner;
        private bool armed;

        public void Wraps(ITimer timer) => inner = timer;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                Arm(dueTime != Timeout.InfiniteTimeSpan);

                return inner!.Change(dueTime, period);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                Arm(false);
                inner!.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();

            return ValueTask.CompletedTask;
        }

        private void Arm(bool now)
        {
            if (armed == now)
            {
                return;
            }

            armed = now;
            Interlocked.Add(ref clock.waiting, now ? 1 : -1);
        }
    }
}

public sealed class ScriptedTunerDevice(
    int failAfterReads = int.MaxValue,
    int emptyAfterReads = int.MaxValue
) : ITunerDevice
{
    private readonly FakeTunerDevice inner = new(55, 50001);
    private long reads;

    public long Reads => Interlocked.Read(ref reads);

    public long Overflows { get; set; }

    public bool Disposed { get; private set; }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        long taken = Interlocked.Increment(ref reads);

        if (taken > failAfterReads)
        {
            throw new IOException("the device stopped answering");
        }

        if (taken > emptyAfterReads)
        {
            return [];
        }

        return inner.Read(count, cancellationToken);
    }

    public void Dispose() => Disposed = true;
}

public sealed class PacedTunerDevice : ITunerDevice
{
    private static readonly TimeSpan Deadlock = TimeSpan.FromSeconds(30);

    private readonly FakeTunerDevice inner = new(55, 50001);
    private readonly SemaphoreSlim allowed = new(0);
    private readonly SemaphoreSlim parked = new(0);

    private long reads;
    private int seen;

    public long Reads => Interlocked.Read(ref reads);

    public long Overflows { get; set; }

    public ScriptedQualitySource? Signal { get; init; }

    public ISignalQualitySource? Quality => Signal;

    public bool Disposed { get; private set; }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        parked.Release();
        allowed.Wait(cancellationToken);
        Interlocked.Increment(ref reads);

        return inner.Read(count, cancellationToken);
    }

    public void Allow(int chunks) => allowed.Release(chunks);

    public void AwaitParkedBefore(int read)
    {
        while (seen < read)
        {
            Assert.True(
                parked.Wait(Deadlock),
                $"The session never settled before read {seen + 1}; it is stuck on a subscriber."
            );

            seen++;
        }
    }

    public void Dispose() => Disposed = true;
}

public sealed class HeldOpenTunerDevice : ITunerDevice
{
    private readonly FakeTunerDevice inner = new(55, 50001);
    private readonly ManualResetEventSlim gate = new(false);

    public ManualResetEventSlim Reading { get; } = new(false);

    public long Overflows => 0;

    public bool Disposed { get; private set; }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        Reading.Set();
        gate.Wait(CancellationToken.None);
        cancellationToken.ThrowIfCancellationRequested();

        return inner.Read(count, cancellationToken);
    }

    public void LetGo() => gate.Set();

    public void Dispose() => Disposed = true;
}

public sealed class OneTunerDeviceFactory(ITunerDevice device) : ITunerDeviceFactory
{
    private long created;

    public long Created => Interlocked.Read(ref created);

    public ITunerDevice Create(DeviceSettings settings, TuningRequest tuning, TuneParams? tune, HeadHold hold)
    {
        Interlocked.Increment(ref created);

        return device;
    }
}

public sealed class StubbornTunerDevice(TimeSpan readTakes) : ITunerDevice
{
    private readonly FakeTunerDevice inner = new(55, 50001);

    public ManualResetEventSlim Reading { get; } = new();

    public long Overflows => 0;

    public bool Disposed { get; private set; }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        Reading.Set();
        Thread.Sleep(readTakes);

        return inner.Read(count, cancellationToken);
    }

    public void Dispose() => Disposed = true;
}

public sealed class ScriptedTunerDeviceFactory(int failAfterReads = int.MaxValue)
    : ITunerDeviceFactory
{
    public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
        new ScriptedTunerDevice(failAfterReads);
}

public sealed class StubbornTunerDeviceFactory(TimeSpan readTakes) : ITunerDeviceFactory
{
    public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
        new StubbornTunerDevice(readTakes);
}

public sealed class HeldOpenForOneDeviceFactory(string heldDeviceId) : ITunerDeviceFactory
{
    public HeldOpenTunerDevice Held { get; } = new();

    public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
        device.Id == heldDeviceId ? Held : new ScriptedTunerDevice();
}

public sealed class SelectiveTunerDeviceFactory(string failingDeviceId, int failAfterReads = 1)
    : ITunerDeviceFactory
{
    public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
        device.Id == failingDeviceId
            ? new ScriptedTunerDevice(failAfterReads)
            : new ScriptedTunerDevice();
}

public sealed class FailingChannelDeviceFactory(int[] deadChannels) : ITunerDeviceFactory
{
    public ITunerDevice Create(DeviceSettings device, TuningRequest tuning, TuneParams? tune, HeadHold hold) =>
        deadChannels.Contains(tuning.PhysicalChannel)
            ? throw DvbFailure.NoLock("the frontend did not lock within 5 seconds.")
            : new ScriptedTunerDevice();
}

public sealed class CountingRecordingWriter : IRecordingWriter
{
    private long bytesWritten;

    public CountingRecordingWriter(string path, bool failOnClose = false)
    {
        Path = path;
        FailOnClose = failOnClose;
    }

    public string Path { get; }

    public bool FailOnClose { get; }

    public bool Disposed { get; private set; }

    public long BytesWritten => Interlocked.Read(ref bytesWritten);

    public void Write(ReadOnlySpan<byte> bytes) => Interlocked.Add(ref bytesWritten, bytes.Length);

    public void Dispose()
    {
        Disposed = true;

        if (FailOnClose)
        {
            throw new IOException("the recording could not be closed");
        }
    }
}

public sealed class CountingRecordingWriterFactory : IRecordingWriterFactory
{
    private long opened;

    public long Opened => Interlocked.Read(ref opened);

    public CountingRecordingWriter? Last { get; private set; }

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        Interlocked.Increment(ref opened);

        Last = new CountingRecordingWriter(
            System.IO.Path.Combine(recordingsDirectory, $"{recordingId}.ts")
        );

        return Last;
    }
}

public sealed class StallingRecordingWriterFactory : IRecordingWriterFactory
{
    private readonly SemaphoreSlim opening = new(0);
    private readonly SemaphoreSlim released = new(0);

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        opening.Release();
        released.Wait();

        return new CountingRecordingWriter(
            System.IO.Path.Combine(recordingsDirectory, $"{recordingId}.ts")
        );
    }

    public void AwaitOpening(TimeSpan within) =>
        Assert.True(
            opening.Wait(within),
            "The driver never reached the point of opening a recording file."
        );

    public void LetGo() => released.Release();
}

public sealed class BrittleRecordingWriter(string path, long failAfterBytes = 0)
    : IRecordingWriter
{
    private long bytesWritten;

    public string Path { get; } = path;

    public bool Disposed { get; private set; }

    public long BytesWritten => Interlocked.Read(ref bytesWritten);

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (BytesWritten + bytes.Length > failAfterBytes)
        {
            throw new IOException("No space left on device");
        }

        Interlocked.Add(ref bytesWritten, bytes.Length);
    }

    public void Dispose() => Disposed = true;
}

public sealed class BrittleRecordingWriterFactory(long failAfterBytes = 0)
    : IRecordingWriterFactory
{
    private long opened;

    public long Opened => Interlocked.Read(ref opened);

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        Interlocked.Increment(ref opened);

        return new BrittleRecordingWriter(
            System.IO.Path.Combine(recordingsDirectory, $"{recordingId}.ts"),
            failAfterBytes
        );
    }
}

public sealed class StallingRecordingWriter(string path, long stallAfterBytes)
    : IRecordingWriter
{
    private readonly SemaphoreSlim released = new(0);
    private readonly SemaphoreSlim stalled = new(0);

    private long bytesWritten;
    private int held;

    public string Path { get; } = path;

    public bool Disposed { get; private set; }

    public long BytesWritten => Interlocked.Read(ref bytesWritten);

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (BytesWritten >= stallAfterBytes && Interlocked.Exchange(ref held, 1) is 0)
        {
            stalled.Release();
            released.Wait();
        }

        Interlocked.Add(ref bytesWritten, bytes.Length);
    }

    public void AwaitStall(TimeSpan within) =>
        Assert.True(stalled.Wait(within), "The writer was never asked to take a chunk it could not take.");

    public void LetGo() => released.Release();

    public void Dispose()
    {
        Disposed = true;
        released.Release();
    }
}

public sealed class OneRecordingWriterFactory(IRecordingWriter writer) : IRecordingWriterFactory
{
    public IRecordingWriter Open(string recordingsDirectory, string recordingId) => writer;
}

public sealed record CapturedLine(
    LogLevel Level,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?> Values
)
{
    public const string TemplateKey = "{OriginalFormat}";

    public string Template => Values.TryGetValue(TemplateKey, out object? template) ? template as string ?? string.Empty : string.Empty;
}

public sealed class CapturingLogger<T> : ILogger<T>
{
    private TaskCompletionSource written = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly ConcurrentQueue<CapturedLine> entries = new();

    public IReadOnlyCollection<string> Lines => [.. entries.Select(entry => $"{entry.Level} {entry.Message}")];

    public IReadOnlyList<CapturedLine> Entries => [.. entries];

    public IReadOnlyList<CapturedLine> Saying(string partOfTheTemplate) =>
        [.. entries.Where(entry => entry.Template.Contains(partOfTheTemplate, StringComparison.Ordinal))];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        entries.Enqueue(new CapturedLine(logLevel, formatter(state, exception), exception, ValuesOf(state)));
        Interlocked.Exchange(ref written, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    public Task NextLine => Volatile.Read(ref written).Task;

    private static Dictionary<string, object?> ValuesOf<TState>(TState state) =>
        state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
}

public sealed class RefusingToWrite<T>(string partOfTheMessage) : ILogger<T>
{
    private readonly ConcurrentQueue<CapturedLine> entries = new();

    public InvalidOperationException Thrown { get; } = new("the log could not be written");

    public IReadOnlyList<CapturedLine> Entries => [.. entries];

    public IReadOnlyList<CapturedLine> Saying(string partOfTheTemplate) =>
        [.. entries.Where(entry => entry.Template.Contains(partOfTheTemplate, StringComparison.Ordinal))];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        string message = formatter(state, exception);

        if (message.Contains(partOfTheMessage, StringComparison.Ordinal))
        {
            throw Thrown;
        }

        entries.Enqueue(new CapturedLine(logLevel, message, exception, ValuesOf(state)));
    }

    private static Dictionary<string, object?> ValuesOf<TState>(TState state) =>
        state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
}

public sealed class SteppedTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<SteppedTimer> waiting = [];

    private long ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

    public int Waiting
    {
        get
        {
            lock (gate)
            {
                return waiting.Count;
            }
        }
    }

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref ticks, by.Ticks);

        SteppedTimer[] due;

        lock (gate)
        {
            due = [.. waiting];
        }

        foreach (SteppedTimer timer in due)
        {
            timer.FireIfDue(GetUtcNow());
        }
    }

    public void AwaitSomethingWaitingOnTheClock(TimeSpan within)
    {
        DateTime deadline = DateTime.UtcNow + within;

        while (Waiting is 0)
        {
            Assert.True(
                DateTime.UtcNow < deadline,
                "Nothing ever asked this clock to wake it, so advancing it would prove nothing."
            );

            Thread.Sleep(1);
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        var timer = new SteppedTimer(this, callback, state);

        timer.Change(dueTime, period);

        return timer;
    }

    internal void Keep(SteppedTimer timer)
    {
        lock (gate)
        {
            if (!waiting.Contains(timer))
            {
                waiting.Add(timer);
            }
        }
    }

    internal void Forget(SteppedTimer timer)
    {
        lock (gate)
        {
            waiting.Remove(timer);
        }
    }
}

public sealed class SteppedTimer(
    SteppedTimeProvider clock,
    TimerCallback callback,
    object? state
) : ITimer
{
    private readonly Lock gate = new();

    private DateTimeOffset? dueAt;
    private TimeSpan period = Timeout.InfiniteTimeSpan;

    public bool Change(TimeSpan dueTime, TimeSpan every)
    {
        lock (gate)
        {
            period = every;
            dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
        }

        if (dueAt is null)
        {
            clock.Forget(this);

            return true;
        }

        clock.Keep(this);
        FireIfDue(clock.GetUtcNow());

        return true;
    }

    public void Dispose()
    {
        lock (gate)
        {
            dueAt = null;
        }

        clock.Forget(this);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();

        return ValueTask.CompletedTask;
    }

    internal void FireIfDue(DateTimeOffset now)
    {
        lock (gate)
        {
            if (dueAt is not { } at || now < at)
            {
                return;
            }

            dueAt = period == Timeout.InfiniteTimeSpan ? null : now + period;
        }

        if (dueAt is null)
        {
            clock.Forget(this);
        }

        callback(state);
    }
}

public sealed class RationedRecordingWriter(IRecordingWriter inner, long room) : IRecordingWriter
{
    public string Path => inner.Path;

    public long BytesWritten => inner.BytesWritten;

    public void Write(ReadOnlySpan<byte> bytes)
    {
        long left = room - inner.BytesWritten;

        if (left >= bytes.Length)
        {
            inner.Write(bytes);

            return;
        }

        if (left > 0)
        {
            inner.Write(bytes[..(int)left]);
        }

        throw new IOException("No space left on device");
    }

    public void Dispose() => inner.Dispose();
}

public sealed class RationedRecordingWriterFactory(long room) : IRecordingWriterFactory
{
    private long opened;

    public long Opened => Interlocked.Read(ref opened);

    public IRecordingWriter Open(string recordingsDirectory, string recordingId)
    {
        Interlocked.Increment(ref opened);

        return new RationedRecordingWriter(
            new RecordingWriter(recordingsDirectory, recordingId),
            room
        );
    }
}
