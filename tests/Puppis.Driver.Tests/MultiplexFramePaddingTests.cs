using Puppis.Driver.Transport;

namespace Puppis.Driver.Tests;

public sealed class MultiplexFramePaddingTests
{
    private const int Carried = 0x0100;

    private static readonly byte[] CarriedPacket = Packet(Carried);
    private static readonly byte[] NullPacket = Packet(TsPacket.NullPid);

    private static byte[] Packet(int pid) => [0x47, (byte)(pid >> 8), (byte)pid, 0x10];

    private static bool[] AFrame(MultiplexFramePadding padding, Func<int, int> pidAt)
    {
        bool[] padded = new bool[MultiplexFramePadding.PacketsInAFrame];

        for (int place = 0; place < padded.Length; place++)
        {
            padded[place] = padding.IsPadding(pidAt(place) is TsPacket.NullPid ? NullPacket : CarriedPacket);
        }

        return padded;
    }

    [Fact]
    public void ANullPacketInAPlaceThatHasCarriedNothingIsPadding()
    {
        MultiplexFramePadding padding = new();

        bool[] first = AFrame(padding, place => place % 2 is 0 ? Carried : TsPacket.NullPid);
        bool[] second = AFrame(padding, place => place % 2 is 0 ? Carried : TsPacket.NullPid);

        Assert.All(Enumerable.Range(0, first.Length), place => Assert.Equal(place % 2 is 1, first[place]));
        Assert.Equal(first, second);
        Assert.Equal(MultiplexFramePadding.PacketsInAFrame, padding.LeftOut);
    }

    [Fact]
    public void ANullPacketInAPlaceThatHasCarriedSomethingIsKept()
    {
        MultiplexFramePadding padding = new();

        AFrame(padding, place => place % 2 is 0 ? Carried : TsPacket.NullPid);
        bool[] later = AFrame(padding, _ => TsPacket.NullPid);

        Assert.All(Enumerable.Range(0, later.Length), place => Assert.Equal(place % 2 is 1, later[place]));
    }

    [Fact]
    public void ANullPacketThatComesBeforeItsPlaceFirstCarriesSomethingIsLeftOut()
    {
        MultiplexFramePadding padding = new();

        bool[] first = AFrame(padding, _ => TsPacket.NullPid);
        bool[] second = AFrame(padding, _ => Carried);
        bool[] third = AFrame(padding, _ => TsPacket.NullPid);

        Assert.All(first, Assert.True);
        Assert.All(second, Assert.False);
        Assert.All(third, Assert.False);
    }

    [Fact]
    public void APacketThatIsNotNullIsNeverPadding()
    {
        MultiplexFramePadding padding = new();
        Random pids = new(20261211);

        for (int packet = 0; packet < MultiplexFramePadding.PacketsInAFrame * 3; packet++)
        {
            int pid = pids.Next(0, TsPacket.NullPid);

            Assert.False(padding.IsPadding(Packet(pid)));
        }

        Assert.Equal(0, padding.LeftOut);
    }

    [Fact]
    public void APlaceThatHasCarriedNothingForManyFramesIsTakenForPaddingAgain()
    {
        MultiplexFramePadding padding = new();
        AFrame(padding, _ => Carried);

        for (int frame = 0; frame < MultiplexFramePadding.FramesAPlaceStaysKnownToCarry; frame++)
        {
            Assert.DoesNotContain(true, AFrame(padding, _ => TsPacket.NullPid));
        }

        Assert.All(AFrame(padding, _ => TsPacket.NullPid), Assert.True);
    }

    [Fact]
    public void StartingOverForgetsWhichPlacesCarried()
    {
        MultiplexFramePadding padding = new();
        AFrame(padding, _ => Carried);

        padding.StartOver();

        Assert.All(AFrame(padding, _ => TsPacket.NullPid), Assert.True);
    }
}
