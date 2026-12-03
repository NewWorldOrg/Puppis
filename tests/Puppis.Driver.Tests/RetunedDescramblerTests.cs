using System.Text;

using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class RetunedDescramblerTests
{
    private const int PmtPid = 0x0101;

    private const int EcmPid = 0x0901;

    private const int VideoPid = 0x0111;

    private static readonly byte[] FirstEcm = Encoding.ASCII.GetBytes("synthetic ecm one");

    private static TransportStreamDescrambler Open(out FakeCardConnection card)
    {
        FakeSmartCardService service = FakeSmartCardService.WithOneCard(out card);

        return new TransportStreamDescrambler(ConditionalAccessCard.Open(service));
    }

    [Fact]
    public void ADescramblerStartedAfreshKeepsTheCardAndForgetsTheChannelBefore()
    {
        SyntheticScrambledStream before = new SyntheticScrambledStream()
            .Pat((1, PmtPid))
            .Pmt(PmtPid, 1, EcmPid, [(VideoPid, null)])
            .Ecm(EcmPid, FirstEcm)
            .Scrambled(VideoPid, FirstEcm, odd: false, seed: 1);
        SyntheticScrambledStream head = new SyntheticScrambledStream()
            .Pat((1, PmtPid))
            .Scrambled(VideoPid, FirstEcm, odd: false, seed: 2)
            .Pmt(PmtPid, 1, EcmPid, [(VideoPid, null)]);
        TransportStreamDescrambler first = Open(out FakeCardConnection card);
        Assert.Equal(before.Output, first.Descramble(before.Input));

        IDescrambler? afresh = first.Afresh(HeadHold.EveryProgramme);

        Assert.NotNull(afresh);
        Assert.False(card.Disposed);
        Assert.Throws<ObjectDisposedException>(() => first.Descramble([0x47]));
        Assert.Empty(afresh.Descramble(head.Input));

        first.Dispose();
        Assert.False(card.Disposed);
        afresh.Dispose();
        Assert.True(card.Disposed);
    }

    [Fact]
    public void AClosedDescramblerCannotBeStartedAfresh()
    {
        TransportStreamDescrambler closed = Open(out _);
        closed.Dispose();

        Assert.Throws<ObjectDisposedException>(() => closed.Afresh(HeadHold.EveryProgramme));
    }

    [Fact]
    public void ARetunedTunerHandsItsCardTheHoldOfTheNewChannel()
    {
        var renewed = new ScriptedDescrambler(scrambled => [.. scrambled.ToArray().Select(b => (byte)(b + 20))]);
        var first = new RenewableDescrambler(_ => [], renewed);
        using var device = new DescramblingTunerDevice(new ChunkByChunkTunerDevice([[1, 2, 3]]), first);

        device.Retuned(HeadHold.WhatIsHeld);

        Assert.Equal([HeadHold.WhatIsHeld], first.Renewals);
        Assert.Equal([21, 22, 23], device.Read(3, CancellationToken.None));
    }

    [Fact]
    public void ARetunedTunerDropsWhatItStillHadToHandFromTheChannelBefore()
    {
        var renewed = new ScriptedDescrambler(scrambled => scrambled.ToArray());
        var first = new RenewableDescrambler(scrambled => scrambled.ToArray(), renewed) { EveryProgrammeFrom = 1 };
        using var device = new DescramblingTunerDevice(new ChunkByChunkTunerDevice([[1, 2, 3], [7, 8]]), first);
        Assert.Equal([1], device.Read(3, CancellationToken.None));
        Assert.False(device.CarriesEveryProgramme);

        device.Retuned(HeadHold.EveryProgramme);

        Assert.True(device.CarriesEveryProgramme);
        Assert.Equal([7, 8], device.Read(3, CancellationToken.None));
    }

    [Fact]
    public async Task ACardThatCannotStartAfreshIsLetGoAndAskedForAgainAtOnce()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var old = new ScriptedDescrambler(scrambled => scrambled.ToArray());
        var cards = new CardsOnRequest(() => new ScriptedDescrambler(scrambled => scrambled.ToArray()));
        using var device = new DescramblingTunerDevice(new ChunkByChunkTunerDevice([[1], [2]]), old, cards, clock);

        device.Retuned(HeadHold.WhatIsHeld);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;

        Assert.True(old.Disposed);
        Assert.Equal(1, cards.Asked);
    }

    [Fact]
    public void AClosedTunerIsNotRetuned()
    {
        var device = new DescramblingTunerDevice(new ChunkByChunkTunerDevice([]), new ScriptedDescrambler(_ => []));
        device.Dispose();

        Assert.Throws<ObjectDisposedException>(() => device.Retuned(HeadHold.EveryProgramme));
    }

    private sealed class RenewableDescrambler(Unlocking unlock, IDescrambler next) : IDescrambler
    {
        public List<HeadHold> Renewals { get; } = [];

        public int EveryProgrammeFrom { get; init; }

        public byte[] Descramble(ReadOnlySpan<byte> stream) => unlock(stream);

        public byte[] WhatItCouldNotRead() => [];

        public IDescrambler? Afresh(HeadHold hold)
        {
            Renewals.Add(hold);

            return next;
        }

        public void Dispose() { }
    }
}
