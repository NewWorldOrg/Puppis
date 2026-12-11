using Puppis.Contracts;

namespace Puppis.Driver.Sessions;

public static class StreamHealth
{
    public static bool IsPoor(long bytes, SessionCounters counted) =>
        counted.TransportErrors > counted.Packets || counted.DiscardedBytes * 2 > bytes;
}
