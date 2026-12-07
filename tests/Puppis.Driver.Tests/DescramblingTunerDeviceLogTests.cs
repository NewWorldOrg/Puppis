using Microsoft.Extensions.Logging;

using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class DescramblingTunerDeviceLogTests
{
    private const string Tuner = "adapter0.frontend0";

    private const string Channel = "Terrestrial channel 13";

    private readonly CapturingLogger<DescramblingTunerDevice> log = new();

    [Fact]
    public void ACardThatStopsAnsweringLeavesAnErrorNamingTheTunerItWasReadFor()
    {
        var gone = new DescramblingException("the card went away");
        var source = new ChunkByChunkTunerDevice([[1], [2]]);
        var card = new ScriptedDescrambler(_ => throw gone);

        using var device = new DescramblingTunerDevice(source, card, logger: log, deviceId: Tuner, channel: Channel);

        Assert.Equal([1], device.Read(1, CancellationToken.None));

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.StartsWith("The card stopped answering while {DeviceId} was read on {Channel},", line.Template, StringComparison.Ordinal);
        Assert.Equal(Tuner, line.Values["DeviceId"]);
        Assert.Equal(Channel, line.Values["Channel"]);
        Assert.Same(gone, line.Exception);

        Assert.Equal([2], device.Read(1, CancellationToken.None));

        Assert.Single(log.Entries);
    }

    [Fact]
    public async Task ACardThatAnswersAgainLeavesALineNamingTheSameTuner()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        var dying = new ScriptedDescrambler(_ => throw new DescramblingException("the card went away"));
        var cards = new CardsOnRequest(() => new ScriptedDescrambler(scrambled => [.. scrambled.ToArray()]));

        using var device = new DescramblingTunerDevice(source, dying, cards, clock, log, deviceId: Tuner, channel: Channel);

        device.Read(1, CancellationToken.None);
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;
        device.Read(1, CancellationToken.None);

        CapturedLine back = Assert.Single(log.Saying("A card answered the reader again"));
        Assert.Equal(LogLevel.Information, back.Level);
        Assert.Equal(Tuner, back.Values["DeviceId"]);
        Assert.Equal(Channel, back.Values["Channel"]);
        Assert.Null(back.Exception);
    }

    [Fact]
    public async Task ACardThatStaysSilentIsWrittenOnceWithItsReasonAndAgainOnlyWhenTheReasonChanges()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3], [4], [5], [6], [7], [8]]);
        var noReader = new DescramblingException("no reader is plugged in");
        var unreachable = new DescramblingException("the lender could not be reached", DescramblingFailure.LenderUnreachable);
        var cards = new CardsGivingReasons(noReader, noReader, unreachable, null);

        using var device = new DescramblingTunerDevice(source, null, cards, clock, log, deviceId: Tuner, channel: Channel);

        await ReadAndWaitForTheAsking(device, clock);

        CapturedLine first = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, first.Level);
        Assert.StartsWith("The card was asked for again while {DeviceId} was read on {Channel} and did not answer,", first.Template, StringComparison.Ordinal);
        Assert.Same(noReader, first.Exception);
        Assert.Equal(Tuner, first.Values["DeviceId"]);
        Assert.Equal(Channel, first.Values["Channel"]);
        Assert.Equal(DescramblingTunerDevice.BetweenAsksForTheCard.TotalSeconds, first.Values["Seconds"]);

        await ReadAndWaitForTheAsking(device, clock);

        Assert.Equal([LogLevel.Warning, LogLevel.Debug], log.Entries.Select(entry => entry.Level));
        Assert.Null(log.Entries[1].Exception);

        await ReadAndWaitForTheAsking(device, clock);

        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Warning], log.Entries.Select(entry => entry.Level));
        Assert.Same(unreachable, log.Entries[2].Exception);

        await ReadAndWaitForTheAsking(device, clock);
        device.Read(1, CancellationToken.None);

        CapturedLine back = Assert.Single(log.Saying("A card answered the reader again"));
        Assert.Equal(LogLevel.Information, back.Level);
        Assert.Equal(2, log.Entries.Count(entry => entry.Level is LogLevel.Warning));
        Assert.Single(log.Entries, entry => entry.Level is LogLevel.Debug);
        Assert.Equal(
            [new TunedStream(Tuner, Channel)],
            cards.AskedFor.Distinct()
        );
    }

    [Fact]
    public async Task ATunerOpenedWithoutACardDoesNotWriteAgainTheReasonItWasOpenedWith()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2]]);
        var cards = new CardsGivingReasons(new DescramblingException("no reader is plugged in"));

        using var device = new DescramblingTunerDevice(
            source,
            null,
            cards,
            clock,
            log,
            deviceId: Tuner,
            channel: Channel,
            unanswered: new DescramblingException("no reader is plugged in")
        );

        await ReadAndWaitForTheAsking(device, clock);

        Assert.Equal(LogLevel.Debug, Assert.Single(log.Entries).Level);
    }

    [Fact]
    public async Task AskingThatFailsInAWayNothingForesawIsWrittenOnceWithTheExceptionAndTheTunerIsStillRead()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        var broken = new InvalidOperationException("the reader's library is in a state nothing foresaw");
        var cards = new CardsOnRequest(() => throw broken);

        using var device = new DescramblingTunerDevice(source, null, cards, clock, log, deviceId: Tuner, channel: Channel);

        await ReadAndWaitForTheAsking(device, clock);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.StartsWith("Asking for the card for {DeviceId} on {Channel} failed in a way nothing foresaw;", line.Template, StringComparison.Ordinal);
        Assert.Same(broken, line.Exception);
        Assert.Equal(Tuner, line.Values["DeviceId"]);
        Assert.Equal(Channel, line.Values["Channel"]);

        await ReadAndWaitForTheAsking(device, clock);

        Assert.Equal([LogLevel.Warning, LogLevel.Debug], log.Entries.Select(entry => entry.Level));
        Assert.Equal([3], device.Read(1, CancellationToken.None));
    }

    [Fact]
    public async Task ATunerTunedToAnotherChannelWhileOpenNamesThatChannelFromThenOn()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2]]);
        var cards = new CardsGivingReasons(new DescramblingException("no reader is plugged in"));

        using var device = new DescramblingTunerDevice(source, null, cards, clock, log, deviceId: Tuner, channel: Channel);

        device.Retuned(HeadHold.WhatIsHeld, "Terrestrial channel 21");
        await ReadAndWaitForTheAsking(device, clock);

        Assert.Equal("Terrestrial channel 21", Assert.Single(log.Entries).Values["Channel"]);
        Assert.Equal(new TunedStream(Tuner, "Terrestrial channel 21"), Assert.Single(cards.AskedFor));
    }

    private static async Task ReadAndWaitForTheAsking(DescramblingTunerDevice device, ManualTimeProvider clock)
    {
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;
    }

    private sealed class CardsGivingReasons(params DescramblingException?[] reasons) : IDescramblerFactory
    {
        private readonly Queue<DescramblingException?> left = new(reasons);

        public List<TunedStream> AskedFor { get; } = [];

        public bool Unscrambles => true;

        public CardIdentity? CardInHand => null;

        public IDescrambler? Open(HeadHold hold) => Ask(hold, TunedStream.Unnamed).Descrambler;

        public CardAnswer Ask(HeadHold hold, TunedStream stream)
        {
            AskedFor.Add(stream);

            return left.Dequeue() is { } reason
                ? new CardAnswer(null, reason)
                : new CardAnswer(new ScriptedDescrambler(scrambled => [.. scrambled.ToArray()]));
        }
    }

    [Fact]
    public void ATunerReadWithoutANameStillSaysSoRatherThanLeavingAHole()
    {
        var source = new ChunkByChunkTunerDevice([[1]]);
        var card = new ScriptedDescrambler(_ => throw new DescramblingException("the card went away"));

        using var device = new DescramblingTunerDevice(source, card, logger: log);

        device.Read(1, CancellationToken.None);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal("a tuner that was given no name", line.Values["DeviceId"]);
        Assert.Equal("a channel that was given no name", line.Values["Channel"]);
    }
}
