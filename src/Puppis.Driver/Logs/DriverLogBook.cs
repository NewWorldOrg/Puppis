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
    private readonly HeldBoot current;
    private readonly List<HeldBoot> previous = [];
    private readonly bool keeping;

    private long last;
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
        current = new HeldBoot(bootId, null);

        if (keeping)
        {
            OpenFiles(Path.Combine(stateDirectory!, FolderName));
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
                Forget(current, after);
                Settle();
            }

            return current.After(after, limit);
        }
    }

    public IReadOnlyList<DriverLogLineDto> OfBoot(string bootId, long after, int limit)
    {
        if (bootId == BootId)
        {
            return After(after, limit);
        }

        lock (gate)
        {
            if (previous.Find(boot => boot.BootId == bootId) is not { } earlier)
            {
                return [];
            }

            Forget(earlier, after);
            Settle();

            return earlier.After(after, limit);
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
                Settle();
            }

            disposed = true;
            current.File?.Dispose();
            current.File = null;

            foreach (HeldBoot boot in previous)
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
            IReadOnlyList<(DriverLogFile File, IReadOnlyList<DriverLogLineDto> Lines)> left =
                DriverLogFile.LeftBehind(folder, BootId);

            foreach ((DriverLogFile file, IReadOnlyList<DriverLogLineDto> lines) in left
                .OrderBy(found => found.Lines.Count is 0 ? DateTimeOffset.MaxValue : found.Lines[0].At)
                .ThenBy(found => found.File.BootId, StringComparer.Ordinal))
            {
                Take(new HeldBoot(file.BootId, file), lines);
            }

            current.File = DriverLogFile.StartAppending(folder, BootId);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            LetGoOfFiles(failure, folder);

            return;
        }

        lock (gate)
        {
            Settle();
        }
    }

    private void Take(HeldBoot boot, IReadOnlyList<DriverLogLineDto> lines)
    {
        if (lines.Count is 0)
        {
            boot.File?.Remove();

            return;
        }

        boot.Lines.AddRange(lines);
        previous.Add(boot);

        while (Held > Capacity)
        {
            GiveWay();
        }
    }

    private int Held => current.Lines.Count + previous.Sum(boot => boot.Lines.Count);

    private void Add(DriverLogLevel level, string category, string message, string? failure, DateTimeOffset at)
    {
        if (keeping)
        {
            while (Held >= Capacity)
            {
                GiveWay();
            }
        }
        else if (current.Lines.Count >= Capacity)
        {
            current.Lines.RemoveAt(0);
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

        current.Lines.Add(line);
        Append(line);
        RewriteWhatGaveWay(force: false);
    }

    private void GiveWay()
    {
        HeldBoot oldest = previous.FirstOrDefault() ?? current;

        oldest.Lines.RemoveAt(0);
        oldest.NoLongerHeld++;
        givenWay++;

        if (oldest != current && oldest.Lines.Count is 0)
        {
            End(oldest);
        }
    }

    private void Forget(HeldBoot boot, long after)
    {
        int read = boot.Lines.FindIndex(line => line.Seq > after);
        int count = read < 0 ? boot.Lines.Count : read;

        if (count is 0)
        {
            if (boot != current && boot.Lines.Count is 0)
            {
                End(boot);
            }

            return;
        }

        boot.Lines.RemoveRange(0, count);
        boot.NoLongerHeld += count;

        if (boot != current && boot.Lines.Count is 0)
        {
            End(boot);
        }
    }

    private void End(HeldBoot boot)
    {
        previous.Remove(boot);
        boot.NoLongerHeld = 0;

        if (boot.File is null)
        {
            return;
        }

        try
        {
            boot.File.Remove();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            LetGoOfFiles(failure, null);
        }

        boot.File = null;
    }

    private void Settle()
    {
        if (givenWay > 0 && !disposed)
        {
            long counted = givenWay;

            if (Held >= Capacity)
            {
                GiveWay();
                counted = givenWay;
            }

            givenWay = 0;
            Add(
                DriverLogLevel.Warning,
                OwnCategory,
                $"{counted} lines of the driver's log were dropped because nobody had read them while {Capacity} lines were waiting to be read.",
                null,
                clock.GetUtcNow()
            );
        }

        RewriteWhatGaveWay(force: true);
    }

    private void RewriteWhatGaveWay(bool force)
    {
        if (!keeping)
        {
            return;
        }

        foreach (HeldBoot boot in previous)
        {
            if (!Rewrite(boot, force))
            {
                return;
            }
        }

        Rewrite(current, force);
    }

    private bool Rewrite(HeldBoot boot, bool force)
    {
        if (boot.File is null || boot.NoLongerHeld is 0 || (!force && boot.NoLongerHeld < RewriteAfterDropping))
        {
            return true;
        }

        try
        {
            boot.File.Rewrite(boot.Lines);
            boot.NoLongerHeld = 0;

            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            LetGoOfFiles(failure, null);

            return false;
        }
    }

    private void Append(DriverLogLineDto line)
    {
        if (current.File is null || disposed)
        {
            return;
        }

        try
        {
            current.File.Append(line);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            LetGoOfFiles(failure, null);
        }
    }

    private void LetGoOfFiles(Exception failure, string? folder)
    {
        current.File?.Dispose();
        current.File = null;

        foreach (HeldBoot boot in previous)
        {
            boot.File?.Dispose();
            boot.File = null;
        }

        lock (gate)
        {
            Add(
                DriverLogLevel.Warning,
                OwnCategory,
                $"The driver's log lines cannot be kept in {folder ?? "the state folder"}, so the lines nobody has read yet are held in memory and lost if the driver stops: {failure.Message}",
                null,
                clock.GetUtcNow()
            );
        }
    }

    private static DriverLogLevel LevelOf(LogLevel level) =>
        level switch
        {
            LogLevel.Information => DriverLogLevel.Information,
            LogLevel.Warning => DriverLogLevel.Warning,
            LogLevel.Error => DriverLogLevel.Error,
            LogLevel.Critical => DriverLogLevel.Critical,
            _ => DriverLogLevel.Unspecified,
        };

    private sealed class HeldBoot(string bootId, DriverLogFile? file)
    {
        public string BootId { get; } = bootId;

        public List<DriverLogLineDto> Lines { get; } = [];

        public DriverLogFile? File = file;

        public int NoLongerHeld;

        public IReadOnlyList<DriverLogLineDto> After(long after, int limit) =>
            [.. Lines.Where(line => line.Seq > after).Take(limit)];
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
