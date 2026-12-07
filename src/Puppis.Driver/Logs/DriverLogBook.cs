using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;

namespace Puppis.Driver.Logs;

public sealed class DriverLogBook(TimeProvider clock)
{
    public const int Capacity = 5000;

    private readonly Lock gate = new();
    private readonly DriverLogLineDto[] held = new DriverLogLineDto[Capacity];

    private long last;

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
            last++;
            held[Slot(last)] = new DriverLogLineDto
            {
                Seq = last,
                At = at,
                Level = LevelOf(level),
                Category = category,
                Message = message,
                Exception = failure,
            };
        }
    }

    public IReadOnlyList<DriverLogLineDto> After(long after, int limit)
    {
        lock (gate)
        {
            long oldest = Math.Max(1, last - Capacity + 1);
            long first = Math.Max(after + 1, oldest);
            long count = Math.Min(Math.Max(0, last - first + 1), limit);
            List<DriverLogLineDto> lines = new((int)count);

            for (long seq = first; seq < first + count; seq++)
            {
                lines.Add(held[Slot(seq)]);
            }

            return lines;
        }
    }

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
