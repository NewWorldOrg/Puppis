using System.Globalization;

namespace Puppis.Contracts;

public static class DriverEndpoints
{
    public const string Health = "/health";

    public const string Tuners = "/tuners";

    public const string Sessions = "/sessions";

    public const string Diagnostics = "/diagnostics";

    public const string Events = "/events";

    public const string DevicesDetected = "/devices/detected";

    public const string TunerLedger = "/tuners/ledger";

    public const string LnbPower = "lnb-power";

    public const string LedgerRevisionHeader = "If-Match";

    public const string Restart = "/restart";

    public const string Storage = "/storage";

    public const string Disks = "/disks";

    public const string Moves = "/moves";

    public const string MoveSourceSegment = "source";

    public const string FromQuery = "from";

    public const string ToQuery = "to";

    public const string Recordings = "/recordings";

    public const string StrayFiles = "/stray-files";

    public const string ConditionalAccessCard = "/conditional-access-card";

    public const string CardReader = "/card-reader";

    public const string Logs = "/logs";

    public const string AfterQuery = "after";

    public const string LimitQuery = "limit";

    public const string BootQuery = "boot";

    public const string SubscriberQuery = "as";

    public const string OutputRootQuery = "root";

    public const string ViewerSubscriber = "viewer";

    public const string SurveySubscriber = "survey";

    public const string PiggybackSubscriber = "piggyback";

    public static string Session(SessionId sessionId) =>
        $"{Sessions}/{Segment(sessionId)}";

    public static string SessionStream(SessionId sessionId) =>
        $"{Sessions}/{Segment(sessionId)}/stream";

    public static string Tuner(string deviceId) =>
        WireName.IsUsable(deviceId)
            ? $"{Tuners}/{deviceId}"
            : throw new ArgumentException(
                $"A device id is {WireName.Description}; there is no path for '{deviceId}'.",
                nameof(deviceId)
            );

    public static string Recording(string recordingId) =>
        WireName.IsUsable(recordingId)
            ? $"{Recordings}/{recordingId}"
            : throw new ArgumentException(
                $"A recording id is {WireName.Description}; there is no path for '{recordingId}'.",
                nameof(recordingId)
            );

    public static string MoveSource(string recordingId, string from, string to)
    {
        foreach (string name in (string[])[recordingId, from, to])
        {
            if (!WireName.IsUsable(name))
            {
                throw new ArgumentException(
                    $"A recording id and the name of an output root are each {WireName.Description}; there is no path for '{name}'."
                );
            }
        }

        return $"{Moves}/{recordingId}/{MoveSourceSegment}?{FromQuery}={from}&{ToQuery}={to}";
    }

    public static string LogsAfter(long after, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Logs}?{AfterQuery}={after}&{LimitQuery}={limit}"
        );
    }

    public static string LogsOfBoot(string bootId, long after, int limit)
    {
        if (!WireName.IsUsable(bootId))
        {
            throw new ArgumentException(
                $"A start of the driver is named by {WireName.Description}; there is no path for '{bootId}'.",
                nameof(bootId)
            );
        }

        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Logs}?{BootQuery}={bootId}&{AfterQuery}={after}&{LimitQuery}={limit}"
        );
    }

    private static string Segment(SessionId sessionId) =>
        sessionId.Value
        ?? throw new ArgumentException(
            "The session id is unset; there is no path for it.",
            nameof(sessionId)
        );

    public static readonly IReadOnlyList<string> All =
    [
        Health,
        Tuners,
        Sessions,
        Diagnostics,
        Events,
        DevicesDetected,
        TunerLedger,
        Restart,
        Storage,
        Recordings,
        StrayFiles,
        ConditionalAccessCard,
        CardReader,
        Logs,
        Disks,
        Moves,
    ];
}
