using Puppis.Contracts;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class StreamHealthTests
{
    [Fact]
    public void AStreamOfSoundPacketsIsNotPoor()
    {
        var counted = new SessionCounters(Packets: 10_000, TransportErrors: 3, DiscardedBytes: 188);

        Assert.False(StreamHealth.IsPoor(10_003L * 188, counted));
    }

    [Fact]
    public void AStreamWithMorePacketsMarkedAsTransportErrorsThanSoundOnesIsPoor()
    {
        var counted = new SessionCounters(Packets: 1_000, TransportErrors: 1_001);

        Assert.True(StreamHealth.IsPoor(2_001L * 188, counted));
    }

    [Fact]
    public void AStreamWithAsManyTransportErrorsAsSoundPacketsIsNotYetPoor()
    {
        var counted = new SessionCounters(Packets: 1_000, TransportErrors: 1_000);

        Assert.False(StreamHealth.IsPoor(2_000L * 188, counted));
    }

    [Fact]
    public void AStreamOfTransportErrorsAloneIsPoor()
    {
        var counted = new SessionCounters(TransportErrors: 5);

        Assert.True(StreamHealth.IsPoor(5L * 188, counted));
    }

    [Fact]
    public void AStreamWhoseBytesWereMostlyNotPacketsIsPoor()
    {
        var counted = new SessionCounters(Packets: 100, DiscardedBytes: 100L * 188 + 1);

        Assert.True(StreamHealth.IsPoor(200L * 188 + 1, counted));
    }

    [Fact]
    public void AStreamWhoseBytesWereHalfPacketsIsNotYetPoor()
    {
        var counted = new SessionCounters(Packets: 100, DiscardedBytes: 100L * 188);

        Assert.False(StreamHealth.IsPoor(200L * 188, counted));
    }

    [Fact]
    public void ASessionThatReadNothingIsNotPoor()
    {
        Assert.False(StreamHealth.IsPoor(0, SessionCounters.Nothing));
    }
}
