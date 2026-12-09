using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;

namespace Puppis.Driver.Logs;

public sealed class DriverLogBook : IDisposable
{
    public const int Capacity = 5000;

    public const string FolderName = "logs";

    public const int RewriteAfterDropping = 500;

    private static readonly string OwnCategory = typeof(DriverLogBook).FullName!;

    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly DriverLogLineDto[] window = new DriverLogLineDto[Capacity];
    private readonly List<EarlierBoot> previous = [];
    private readonly bool keeping;

    private DriverLogFile? file;
    private long last;
    private long kept;
    private long served;
    private int stale;
    private long givenWay;
    private bool disposed;

    public DriverLogBook(TimeProvider clock)
        : this(clock, Guid.NewGuid().ToString("N"), null)
    {
    }

    public DriverLogBook(TimeProvider clock, string bootId, string? stateDirectory)
    {
        this.clock = clock;
        BootId = bootId;
        keeping = stateDirectory is { Length: > 0 };

        if (keeping)
        {
            lock (gate)
            {
                OpenFiles(Path.Combine(stateDirectory!, FolderName));
            }
        }
    }

    public string BootId { get; }

    public IReadOnlyList<string> PreviousBoots
    {
        get
        {
            lock (gate)
            {
                return [.. previous.Select(boot => boot.BootId)];
            }
        }
    }

    public static bool Keeps(LogLevel level) => level is >= LogLevel.Information and < LogLevel.None;

    public void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (!Keeps(level))
        {
            return;
        }

        DateTimeOffset at = clock.GetUtcNow();
        string? failure = exception?.ToString();

        lock (gate)
        {
            Add(LevelOf(level), category, message, failure, at);
        }
    }

    public IReadOnlyList<DriverLogLineDto> After(long after, int limit)
    {
        lock (gate)
        {
            if (keeping)
            {
                Settle(rewriteEverything: false);
            }

            return Serve(after, limit);
        }
    }

    public IReadOnlyList<DriverLogLineDto> OfBoot(string bootId, long after, int limit)
    {
        lock (gate)
        {
            if (bootId == BootId)
            {
                if (keeping)
                {
                    Acknowledge(after);
                    Settle(rewriteEverything: true);
                }

                return Serve(Math.Max(after, kept), limit);
            }

            if (previous.Find(boot => boot.BootId == bootId) is not { } earlier)
            {
                return [];
            }

            Acknowledge(earlier, after);
            Settle(rewriteEverything: true);

            return earlier.Serve(after, limit);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (keeping)
            {
                Settle(rewriteEverything: true);
            }

            disposed = true;
            file?.Dispose();
            file = null;

            foreach (EarlierBoot boot in previous)
            {
                boot.File?.Dispose();
                boot.File = null;
            }
        }
    }

    private void OpenFiles(string folder)
    {
        try
        {
            file = DriverLogFile.StartAppending(folder, BootId);
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            LetGoOfFiles(failure, folder, deleteThem: false);

            return;
        }

        DeleteStaged(folder);
        TakeLeftBehind(folder);
        Settle(rewriteEverything: true);
    }

    private void DeleteStaged(string folder)
    {
        IReadOnlyList<string> staged;

        try
        {
            staged = DriverLogFile.StagedIn(folder);
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            Warn($"The driver could not look for half-written log files in {folder}, so they are left as they are: {failure.Message}");

            return;
        }

        foreach (string each in staged)
        {
            try
            {
                DriverLogFile.DeleteStaged(each);
            }
            catch (Exception failure) when (IsFileFailure(failure))
            {
                Warn($"The half-written log file {each} could not be deleted, so it is left as it is: {failure.Message}");
            }
        }
    }

    private void TakeLeftBehind(string folder)
    {
        IReadOnlyList<DriverLogFile> left;

        try
        {
            left = DriverLogFile.LeftBehind(folder, BootId);
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            Warn($"The driver could not look for the log lines earlier starts left in {folder}, so none are handed over: {failure.Message}");

            return;
        }

        List<EarlierBoot> found = [];

        foreach (DriverLogFile each in left)
        {
            if (Opened(each) is { } boot)
            {
                found.Add(boot);
            }
        }

        foreach (EarlierBoot boot in found
            .OrderBy(boot => boot.Lines.Peek().At)
            .ThenBy(boot => boot.BootId, StringComparer.Ordinal))
        {
            previous.Add(boot);

            while (Held > Capacity)
            {
                GiveWay();
            }
        }
    }

    private EarlierBoot? Opened(DriverLogFile left)
    {
        try
        {
            IReadOnlyList<DriverLogLineDto> lines = left.ReadLines();

            if (lines.Count > 0)
            {
                return new EarlierBoot(left.BootId, left, lines);
            }

            left.Remove();
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            Warn($"The log lines the start {left.BootId} left could not be read or removed, so they are not handed over: {failure.Message}");
        }

        return null;
    }

    private long Held => last - kept + previous.Sum(boot => boot.Lines.Count);

    private void Add(DriverLogLevel level, string category, string message, string? failure, DateTimeOffset at)
    {
        if (keeping)
        {
            while (Held >= Capacity)
            {
                GiveWay();
            }
        }

        last++;
        DriverLogLineDto line = new()
        {
            Seq = last,
            At = at,
            Level = level,
            Category = category,
            Message = message,
            Exception = failure,
        };

        window[Slot(last)] = line;

        if (!keeping)
        {
            return;
        }

        Append(line);
        RewriteWhatIsStale(rewriteEverything: false);
    }

    private IReadOnlyList<DriverLogLineDto> Serve(long after, int limit)
    {
        IReadOnlyList<DriverLogLineDto> lines = Window(after, limit);

        if (lines is [.., DriverLogLineDto newest])
        {
            served = Math.Max(served, newest.Seq);
        }

        return lines;
    }

    private List<DriverLogLineDto> Window(long after, int limit)
    {
        long oldest = Math.Max(1, last - Capacity + 1);
        long first = Math.Max(after + 1, oldest);
        long count = Math.Min(Math.Max(0, last - first + 1), limit);
        List<DriverLogLineDto> lines = new((int)count);

        for (long seq = first; seq < first + count; seq++)
        {
            lines.Add(window[Slot(seq)]);
        }

        return lines;
    }

    private void GiveWay()
    {
        if (previous.FirstOrDefault() is { } oldest)
        {
            DriverLogLineDto line = oldest.Lines.Dequeue();
            oldest.Stale++;

            if (line.Seq > oldest.Served)
            {
                givenWay++;
            }

            if (oldest.Lines.Count is 0)
            {
                End(oldest);
            }

            return;
        }

        kept++;
        stale++;

        if (kept > served)
        {
            givenWay++;
        }
    }

    private void Acknowledge(long after)
    {
        long upTo = Math.Min(after, last);

        if (upTo <= kept)
        {
            return;
        }

        stale += (int)(upTo - kept);
        kept = upTo;
    }

    private void Acknowledge(EarlierBoot boot, long after)
    {
        while (boot.Lines.TryPeek(out DriverLogLineDto? line) && line.Seq <= after)
        {
            boot.Lines.Dequeue();
            boot.Stale++;
        }

        if (boot.Lines.Count is 0)
        {
            End(boot);
        }
    }

    private void End(EarlierBoot boot)
    {
        previous.Remove(boot);
        boot.Stale = 0;

        if (boot.File is not { } ended)
        {
            return;
        }

        boot.File = null;

        try
        {
            ended.Remove();
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            LetGoOfFiles(failure, null, deleteThem: true);
        }
    }

    private void Settle(bool rewriteEverything)
    {
        if (givenWay > 0 && !disposed)
        {
            if (Held >= Capacity)
            {
                GiveWay();
            }

            long counted = givenWay;

            givenWay = 0;
            Add(
                DriverLogLevel.Warning,
                OwnCategory,
                $"{counted} lines of the driver's log were dropped because nobody had read them while {Capacity} lines were waiting to be read.",
                null,
                clock.GetUtcNow()
            );
        }

        RewriteWhatIsStale(rewriteEverything);
    }

    private void RewriteWhatIsStale(bool rewriteEverything)
    {
        foreach (EarlierBoot boot in previous)
        {
            if (boot.File is null || !NeedsRewriting(boot.Stale, rewriteEverything))
            {
                continue;
            }

            if (!Rewrite(boot.File, [.. boot.Lines]))
            {
                return;
            }

            boot.Stale = 0;
        }

        if (file is null || !NeedsRewriting(stale, rewriteEverything))
        {
            return;
        }

        if (Rewrite(file, Window(kept, Capacity)))
        {
            stale = 0;
        }
    }

    private static bool NeedsRewriting(int count, bool rewriteEverything) =>
        count > 0 && (rewriteEverything || count >= RewriteAfterDropping);

    private bool Rewrite(DriverLogFile rewritten, IReadOnlyList<DriverLogLineDto> lines)
    {
        try
        {
            rewritten.Rewrite(lines);

            return true;
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            LetGoOfFiles(failure, null, deleteThem: true);

            return false;
        }
    }

    private void Append(DriverLogLineDto line)
    {
        if (file is null || disposed)
        {
            return;
        }

        try
        {
            file.Append(line);
        }
        catch (Exception failure) when (IsFileFailure(failure) || failure is ObjectDisposedException)
        {
            LetGoOfFiles(failure, null, deleteThem: true);
        }
    }

    private void LetGoOfFiles(Exception failure, string? folder, bool deleteThem)
    {
        List<DriverLogFile> letGo = [.. previous.Select(boot => boot.File).OfType<DriverLogFile>()];

        if (file is not null)
        {
            letGo.Add(file);
        }

        file = null;

        foreach (EarlierBoot boot in previous)
        {
            boot.File = null;
        }

        foreach (DriverLogFile each in letGo)
        {
            LetGo(each, deleteThem);
        }

        Warn(
            $"The driver's log lines cannot be kept in {folder ?? "the state folder"}, so the lines nobody has read yet are held in memory and lost if the driver stops: {failure.Message}"
        );
    }

    private static void LetGo(DriverLogFile each, bool deleteIt)
    {
        try
        {
            if (deleteIt)
            {
                each.Remove();
            }
            else
            {
                each.Dispose();
            }
        }
        catch (Exception failure) when (IsFileFailure(failure))
        {
            each.Dispose();
        }
    }

    private void Warn(string message) =>
        Add(DriverLogLevel.Warning, OwnCategory, message, null, clock.GetUtcNow());

    private static bool IsFileFailure(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private static int Slot(long seq) => (int)((seq - 1) % Capacity);

    private static DriverLogLevel LevelOf(LogLevel level) =>
        level switch
        {
            LogLevel.Information => DriverLogLevel.Information,
            LogLevel.Warning => DriverLogLevel.Warning,
            LogLevel.Error => DriverLogLevel.Error,
            LogLevel.Critical => DriverLogLevel.Critical,
            _ => DriverLogLevel.Unspecified,
        };

    private sealed class EarlierBoot(string bootId, DriverLogFile file, IReadOnlyList<DriverLogLineDto> lines)
    {
        public string BootId { get; } = bootId;

        public Queue<DriverLogLineDto> Lines { get; } = new(lines);

        public DriverLogFile? File = file;

        public int Stale;

        public long Served;

        public IReadOnlyList<DriverLogLineDto> Serve(long after, int limit)
        {
            List<DriverLogLineDto> handed = [.. Lines.Where(line => line.Seq > after).Take(limit)];

            if (handed.Count > 0)
            {
                Served = Math.Max(Served, handed[^1].Seq);
            }

            return handed;
        }
    }
}

public sealed class DriverLogBookProvider(DriverLogBook book) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Writer(book, categoryName);

    public void Dispose()
    {
    }

    private sealed class Writer(DriverLogBook book, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => DriverLogBook.Keeps(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            book.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}

public static class DriverLogging
{
    public static readonly IReadOnlyList<string> WarningsOnly =
    [
        "Microsoft.AspNetCore.Hosting.Diagnostics",
        "Microsoft.AspNetCore.Routing",
    ];

    public const string FrameworkCategories = "Microsoft";

    public static void Apply(ILoggingBuilder logging)
    {
        foreach (string category in WarningsOnly)
        {
            logging.AddFilter(category, LogLevel.Warning);
        }

        logging.Services.AddSingleton<ILoggerProvider>(provider =>
            new DriverLogBookProvider(provider.GetRequiredService<DriverLogBook>())
        );
    }

    public static void ApplyToAServerOfItsOwn(ILoggingBuilder logging, DriverLogBook? book)
    {
        logging.AddFilter(FrameworkCategories, LogLevel.Warning);

        if (book is not null)
        {
            logging.AddProvider(new DriverLogBookProvider(book));
        }
    }
}
