using Microsoft.Extensions.Logging;

using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class DescramblingTunerDeviceLogTests
{
    private const string Tuner = "adapter0.frontend0";

    private readonly CapturingLogger<DescramblingTunerDevice> log = new();

    [Fact]
    public void ACardThatStopsAnsweringLeavesAnErrorNamingTheTunerItWasReadFor()
    {
        var gone = new DescramblingException("the card went away");
        var source = new ChunkByChunkTunerDevice([[1], [2]]);
        var card = new ScriptedDescrambler(_ => throw gone);

        using var device = new DescramblingTunerDevice(source, card, logger: log, deviceId: Tuner);

        Assert.Equal([1], device.Read(1, CancellationToken.None));

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.StartsWith("The card stopped answering while {DeviceId} was read,", line.Template, StringComparison.Ordinal);
        Assert.Equal(Tuner, line.Values["DeviceId"]);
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

        using var device = new DescramblingTunerDevice(source, dying, cards, clock, log, deviceId: Tuner);

        device.Read(1, CancellationToken.None);
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;
        device.Read(1, CancellationToken.None);

        CapturedLine back = Assert.Single(log.Saying("A card answered the reader again"));
        Assert.Equal(LogLevel.Information, back.Level);
        Assert.Equal(Tuner, back.Values["DeviceId"]);
        Assert.Null(back.Exception);
    }

    [Fact]
    public void ATunerReadWithoutANameStillSaysSoRatherThanLeavingAHole()
    {
        var source = new ChunkByChunkTunerDevice([[1]]);
        var card = new ScriptedDescrambler(_ => throw new DescramblingException("the card went away"));

        using var device = new DescramblingTunerDevice(source, card, logger: log);

        device.Read(1, CancellationToken.None);

        Assert.Equal("a tuner that was given no name", Assert.Single(log.Entries).Values["DeviceId"]);
    }
}
