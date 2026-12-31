namespace Puppis.Contracts;

public sealed record RecordingMoveRequest
{
    public string RecordingId { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public string To { get; init; } = string.Empty;
}

public sealed record RecordingMoveDto
{
    public string RecordingId { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public string To { get; init; } = string.Empty;

    public long BytesCopied { get; init; }

    public long BytesTotal { get; init; }

    public string State { get; init; } = string.Empty;

    public string? Sha256 { get; init; }

    public string? Problem { get; init; }
}

public static class MoveStates
{
    public const string Copying = "copying";

    public const string Verifying = "verifying";

    public const string Placed = "placed";

    public const string Stopped = "stopped";

    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Copying, Verifying, Placed, Stopped, Failed];
}

public static class MoveProblems
{
    public const string MoveUnderWay = "moveUnderWay";

    public const string DiskIsRecording = "diskIsRecording";

    public const string SourceMissing = "sourceMissing";

    public const string NoRoomLeft = DiskProblems.NoRoomLeft;

    public const string TargetHoldsAnotherFile = "targetHoldsAnotherFile";

    public const string TargetNotInPlace = "targetNotInPlace";

    public const string Mismatch = "mismatch";

    public const string CopyFailed = "copyFailed";
}
