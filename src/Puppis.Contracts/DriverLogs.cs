using System.Text.Json.Serialization;

namespace Puppis.Contracts;

[JsonConverter(typeof(DriverLogLevelConverter))]
public enum DriverLogLevel
{
    Unspecified = 0,

    Information = 1,

    Warning = 2,

    Error = 3,

    Critical = 4,
}

public sealed record DriverLogLineDto
{
    public long Seq { get; init; }

    public DateTimeOffset At { get; init; }

    public DriverLogLevel Level { get; init; }

    public string Category { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string? Exception { get; init; }
}

public sealed record DriverLogsDto
{
    private readonly IReadOnlyList<DriverLogLineDto> lines = [];

    private readonly IReadOnlyList<string> previousBoots = [];

    public string BootId { get; init; } = string.Empty;

    public IReadOnlyList<DriverLogLineDto> Lines
    {
        get => lines;
        init => lines = value ?? [];
    }

    public IReadOnlyList<string> PreviousBoots
    {
        get => previousBoots;
        init => previousBoots = value ?? [];
    }
}
