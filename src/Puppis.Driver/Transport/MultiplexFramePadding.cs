namespace Puppis.Driver.Transport;

public sealed class MultiplexFramePadding
{
    public const int PacketsInAFrame = 4608;

    public const int FramesAPlaceStaysKnownToCarry = 1024;

    private readonly long[] lastCarriedIn = new long[PacketsInAFrame];
    private int place;
    private long frame = 1;
    private long leftOut;

    public long LeftOut => Interlocked.Read(ref leftOut);

    public bool IsPadding(ReadOnlySpan<byte> packet)
    {
        int at = place;
        long during = frame;
        place++;

        if (place is PacketsInAFrame)
        {
            place = 0;
            frame++;
        }

        if (TsPacket.PidOf(packet) is not TsPacket.NullPid)
        {
            lastCarriedIn[at] = during;

            return false;
        }

        if (lastCarriedIn[at] > 0 && during - lastCarriedIn[at] <= FramesAPlaceStaysKnownToCarry)
        {
            return false;
        }

        Interlocked.Increment(ref leftOut);

        return true;
    }

    public void StartOver()
    {
        Array.Clear(lastCarriedIn);
        place = 0;
        frame = 1;
    }
}
