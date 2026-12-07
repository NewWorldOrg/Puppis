using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Ipc;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class DescramblingTests
{
    [Fact]
    public void WhatTheCardUnlockedIsWhatTheSessionReads()
    {
        var source = new ChunkByChunkTunerDevice([[1, 2, 3]]);
        var card = new ScriptedDescrambler(scrambled => [.. scrambled.ToArray().Select(b => (byte)(b + 10))]);

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal([11, 12, 13], device.Read(3, CancellationToken.None));
    }

    [Fact]
    public void TheTunerIsReadAgainWhileTheDescramblerIsStillHoldingEverythingItWasGiven()
    {
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        var card = new ScriptedDescrambler(scrambled =>
            scrambled.Length > 0 && scrambled[0] is 3 ? [30] : []);

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal([30], device.Read(1, CancellationToken.None));
        Assert.Equal(3, source.Reads);
    }

    [Fact]
    public void AnEmptyReadIsHandedOnSoTheSessionStillCallsItTheEndOfTheStream()
    {
        var source = new ChunkByChunkTunerDevice([[]]);
        var card = new ScriptedDescrambler(_ => [1]);

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Empty(device.Read(1, CancellationToken.None));
    }

    [Fact]
    public void ClosingTheSessionLetsGoOfBothTheCardAndTheTuner()
    {
        var source = new ChunkByChunkTunerDevice([]);
        var card = new ScriptedDescrambler(_ => []);

        new DescramblingTunerDevice(source, card).Dispose();

        Assert.True(source.Disposed);
        Assert.True(card.Disposed);
    }

    [Fact]
    public void TheTunersOwnReadingsAreStillTheOnesReported()
    {
        var source = new ChunkByChunkTunerDevice([]) { Overflows = 42 };
        var card = new ScriptedDescrambler(_ => []);

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal(42, device.Overflows);
    }

    [Fact]
    public void ACardThatDiesPartWayThroughLeavesTheRecordingRunningOnScrambledBytes()
    {
        int reads = 0;
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        var card = new ScriptedDescrambler(scrambled =>
            ++reads is 1
                ? [.. scrambled.ToArray()]
                : throw new DescramblingException("the card went away"));

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal([1], device.Read(1, CancellationToken.None));
        Assert.Equal([2], device.Read(1, CancellationToken.None));
        Assert.Equal([3], device.Read(1, CancellationToken.None));
        Assert.True(card.Disposed);
    }

    [Fact]
    public void WhatTheCardHadTakenButNeverReadIsHandedOnRatherThanDroppedWithIt()
    {
        var source = new ChunkByChunkTunerDevice([[3]]);
        var card = new ScriptedDescrambler(
            _ => throw new DescramblingException("the card went away"))
        {
            Unread = [1, 2],
        };

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal([1, 2, 3], device.Read(1, CancellationToken.None));
    }

    [Fact]
    public void ACardThatCannotEvenSayWhatItHeldStillLetsTheStreamThrough()
    {
        var source = new ChunkByChunkTunerDevice([[3]]);
        var card = new ThrowingDescrambler();

        using var device = new DescramblingTunerDevice(source, card);

        Assert.Equal([3], device.Read(1, CancellationToken.None));
    }

    [Fact]
    public void ADriverWithNoCardOffersNothingAndHandsOutNothing()
    {
        Assert.False(NoDescrambling.Instance.Unscrambles);
        Assert.Null(NoDescrambling.Instance.Open(HeadHold.EveryProgramme));
    }

    [Fact]
    public async Task ACardThatAnswersAgainUnscramblesTheRestOfTheStreamWithNothingRestarted()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        var dying = new ScriptedDescrambler(
            _ => throw new DescramblingException("the card went away"));
        var cards = new CardsOnRequest(() =>
            new ScriptedDescrambler(scrambled =>
                [.. scrambled.ToArray().Select(b => (byte)(b + 10))]));

        using var device = new DescramblingTunerDevice(source, dying, cards, clock);

        Assert.Equal([1], device.Read(1, CancellationToken.None));

        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);

        Assert.Equal([2], device.Read(1, CancellationToken.None));
        await device.AskedForTheCard;
        Assert.Equal([13], device.Read(1, CancellationToken.None));
        Assert.True(dying.Disposed);
    }

    [Fact]
    public async Task ATunerOpenedWhileTheCardIsAwayIsReadAsItComesAndTakesTheCardWhenItAnswers()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        bool answering = false;
        var cards = new CardsOnRequest(() =>
            answering
                ? new ScriptedDescrambler(scrambled =>
                    [.. scrambled.ToArray().Select(b => (byte)(b + 10))])
                : null);

        using var device = new DescramblingTunerDevice(source, descrambler: null, cards, clock);

        Assert.Equal([1], device.Read(1, CancellationToken.None));

        answering = true;
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);

        Assert.Equal([2], device.Read(1, CancellationToken.None));
        await device.AskedForTheCard;
        Assert.Equal([13], device.Read(1, CancellationToken.None));
    }

    [Fact]
    public async Task ACardAskedForAgainIsAskedToHoldTheHeadAsTheTunerWasOpenedTo()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1]]);
        var cards = new CardsOnRequest(() => null);

        using var device = new DescramblingTunerDevice(
            source,
            descrambler: null,
            cards,
            clock,
            hold: HeadHold.WhatIsHeld);

        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;

        Assert.Equal([HeadHold.WhatIsHeld], cards.Holds);
    }

    [Fact]
    public async Task TheCardIsNotAskedForOnEveryPacketWhileItIsAway()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3], [4]]);
        var cards = new CardsOnRequest(() => null);

        using var device = new DescramblingTunerDevice(source, descrambler: null, cards, clock);

        device.Read(1, CancellationToken.None);
        device.Read(1, CancellationToken.None);
        device.Read(1, CancellationToken.None);

        Assert.Equal(0, cards.Asked);

        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        await device.AskedForTheCard;

        Assert.Equal(1, cards.Asked);
    }

    [Fact]
    public async Task AReadDoesNotWaitWhileTheCardIsBeingAskedFor()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1], [2], [3]]);
        using ManualResetEventSlim answer = new();
        var cards = new CardsOnRequest(() =>
        {
            answer.Wait(TimeSpan.FromSeconds(30));

            return new ScriptedDescrambler(scrambled => [.. scrambled.ToArray().Select(b => (byte)(b + 10))]);
        });
        using var device = new DescramblingTunerDevice(source, descrambler: null, cards, clock);
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);

        Task<byte[]> first = Task.Run(() => device.Read(1, CancellationToken.None));
        Task<byte[]> second = first.ContinueWith(_ => device.Read(1, CancellationToken.None), TaskScheduler.Default);

        byte[] secondRead = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([1], await first);
        Assert.Equal([2], secondRead);

        answer.Set();
        await device.AskedForTheCard;
        Assert.Equal([13], device.Read(1, CancellationToken.None));
    }

    [Fact]
    public async Task ClosingTheTunerDoesNotWaitForTheCardBeingAskedForAndLetsGoOfItWhenItAnswers()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new ChunkByChunkTunerDevice([[1]]);
        using ManualResetEventSlim answer = new();
        ScriptedDescrambler late = new(scrambled => scrambled.ToArray());
        var cards = new CardsOnRequest(() =>
        {
            answer.Wait(TimeSpan.FromSeconds(30));

            return late;
        });
        var device = new DescramblingTunerDevice(source, descrambler: null, cards, clock);
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        device.Read(1, CancellationToken.None);
        Task asked = device.AskedForTheCard;

        await Task.Run(device.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(source.Disposed);

        answer.Set();
        await asked;
        SpinWait.SpinUntil(() => late.Disposed, TimeSpan.FromSeconds(10));
        Assert.True(late.Disposed);
    }

    [Fact]
    public void ATunerIsOnlyReadThroughACardWhenThereIsOneOrSomewhereToAskForOne()
    {
        var source = new ChunkByChunkTunerDevice([]);

        Assert.Throws<ArgumentException>(() =>
            new DescramblingTunerDevice(source, descrambler: null));
    }

    [Fact]
    public void ADriverThatCannotUnscrambleDoesNotSayItCan()
    {
        Assert.DoesNotContain(
            DriverCapabilities.Descrambling,
            DriverGreeting.Unscrambling(descrambling: false));

        Assert.DoesNotContain(
            DriverCapabilities.Descrambling,
            DriverGreeting.ForThisProcess(descrambling: false).Capabilities);
    }

    [Fact]
    public void ADriverThatCanUnscrambleSaysSoInItsGreeting()
    {
        Assert.Contains(
            DriverCapabilities.Descrambling,
            DriverGreeting.Unscrambling(descrambling: true));

        Assert.Contains(
            DriverCapabilities.Descrambling,
            DriverGreeting.ForThisProcess(descrambling: true).Capabilities);
    }

    [Fact]
    public void SayingTheDriverUnscramblesAddsThatAndNothingElse()
    {
        Assert.Equal(
            [.. DriverGreeting.Unscrambling(descrambling: false), DriverCapabilities.Descrambling],
            DriverGreeting.Unscrambling(descrambling: true));
    }

    [Fact]
    public void ASyntheticTunerIsNeverUnscrambledHoweverManyCardsTheMachineHas()
    {
        Assert.Same(
            NoDescrambling.Instance,
            Descramblers.For(Backed(TunerBackend.Fake), loan: null, logger: null));
    }

    [Fact]
    public void ADriverThatWasGivenNoTunerBackendAsksNoCardForAnything()
    {
        Assert.Same(
            NoDescrambling.Instance,
            Descramblers.For(Backed(TunerBackend.Unspecified), loan: null, logger: null));
    }

    private static DriverConfiguration Backed(TunerBackend backend) =>
        new(null, null, 0, new TunerSettings(backend), null);
}

public sealed class EndOfTheScriptException() : IOException("The script ran out of chunks.");

public sealed class ChunkByChunkTunerDevice(IReadOnlyList<byte[]> chunks) : ITunerDevice
{
    private int next;

    public long Overflows { get; set; }

    public int Reads => next;

    public bool Disposed { get; private set; }

    public byte[] Read(int count, CancellationToken cancellationToken) =>
        next < chunks.Count ? chunks[next++] : throw new EndOfTheScriptException();

    public void Dispose() => Disposed = true;
}

public delegate byte[] Unlocking(ReadOnlySpan<byte> stream);

public sealed class ThrowingDescrambler : IDescrambler
{
    public byte[] Descramble(ReadOnlySpan<byte> stream) =>
        throw new DescramblingException("the card went away");

    public byte[] WhatItCouldNotRead() =>
        throw new DescramblingException("and cannot say what it had taken");

    public void Dispose() { }
}

public sealed class CardsOnRequest(Func<IDescrambler?> answer) : IDescramblerFactory
{
    public List<HeadHold> Holds { get; } = [];

    public int Asked => Holds.Count;

    public bool Unscrambles => true;

    public CardIdentity? CardInHand => null;

    public IDescrambler? Open(HeadHold hold)
    {
        Holds.Add(hold);

        return answer();
    }
}

public sealed class ScriptedDescrambler(Unlocking unlock) : IDescrambler
{
    public byte[] Unread { get; set; } = [];

    public bool Disposed { get; private set; }

    public byte[] Descramble(ReadOnlySpan<byte> stream) => unlock(stream);

    public byte[] WhatItCouldNotRead() => Unread;

    public void Dispose() => Disposed = true;
}

public sealed class DescramblingWiringTests
{
    private const FrontendStatus Locked =
        FrontendStatus.Signal
        | FrontendStatus.Carrier
        | FrontendStatus.Viterbi
        | FrontendStatus.Sync
        | FrontendStatus.Lock;

    [Fact]
    public void ARealTunerIsHandedToTheCardBeforeAnythingElseSeesItsBytes()
    {
        ITunerDevice opened = Open(new OneDescramblerFactory());

        Assert.IsType<DescramblingTunerDevice>(opened);

        opened.Dispose();
    }

    [Fact]
    public void ARealTunerOnAMachineWithNoCardIsReadExactlyAsItWasBefore()
    {
        ITunerDevice opened = Open(NoDescrambling.Instance);

        Assert.IsNotType<DescramblingTunerDevice>(opened);

        opened.Dispose();
    }

    [Fact]
    public void ATunerOpenedWhileNoCardAnswersIsStillTheOneThatWillAskAgain()
    {
        ITunerDevice opened = Open(new OneDescramblerFactory { Answers = false });

        Assert.IsType<DescramblingTunerDevice>(opened);

        opened.Dispose();
    }

    [Fact]
    public void TheCardIsAskedToHoldTheHeadAsTheTunerIsOpenedTo()
    {
        var descramblers = new OneDescramblerFactory();

        using ITunerDevice opened = Open(descramblers, HeadHold.WhatIsHeld);

        Assert.Equal([HeadHold.WhatIsHeld], descramblers.Holds);
    }

    [Fact]
    public async Task ATunerOpenedWhileNoCardAnswersAsksAgainWithTheSameHold()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var calls = new ScriptedDvbSystemCalls(clock);
        var descramblers = new OneDescramblerFactory { Answers = false };

        using ITunerDevice opened = Open(descramblers, HeadHold.WhatIsHeld, calls, clock);
        calls.Deliver([0x47]);
        clock.Advance(DescramblingTunerDevice.BetweenAsksForTheCard);
        opened.Read(188, CancellationToken.None);
        await ((DescramblingTunerDevice)opened).AskedForTheCard;

        Assert.Equal([HeadHold.WhatIsHeld, HeadHold.WhatIsHeld], descramblers.Holds);
    }

    [Fact]
    public void TheCardIsAskedForWhileTheFrontendIsStillLocking()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var calls = new ScriptedDvbSystemCalls(clock);
        using var asked = new ManualResetEventSlim();
        var descramblers = new CardsOnRequest(() =>
        {
            asked.Set();

            return new ScriptedDescrambler(_ => [1]);
        });
        bool askedWhileLocking = false;
        calls.ReportStatusesInTurn(FrontendStatus.Signal);
        calls.Resting = () => askedWhileLocking |= asked.Wait(TimeSpan.FromSeconds(10));

        using ITunerDevice opened = Open(descramblers, HeadHold.WhatIsHeld, calls, clock);

        Assert.True(askedWhileLocking);
        Assert.IsType<DescramblingTunerDevice>(opened);
    }

    [Fact]
    public void ACardAskedForATunerThatWouldNotLockIsLetGoOf()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var calls = new ScriptedDvbSystemCalls(clock);
        var descrambler = new ScriptedDescrambler(_ => [1]);
        var descramblers = new CardsOnRequest(() => descrambler);

        Assert.Throws<DvbDeviceException>(() => Open(descramblers, HeadHold.WhatIsHeld, calls, clock, FrontendStatus.Signal));

        Assert.True(SpinWait.SpinUntil(() => descrambler.Disposed, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ATunerWhoseCardCouldNotBeAskedForIsClosedAgain()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var calls = new ScriptedDvbSystemCalls(clock);
        var descramblers = new CardsOnRequest(() => throw new InvalidOperationException("the reader went away"));

        Assert.Throws<InvalidOperationException>(() => Open(descramblers, HeadHold.WhatIsHeld, calls, clock));

        Assert.NotEmpty(calls.Opened);
        Assert.Equal(calls.Opened.Select(node => node.Descriptor).Order(), calls.Closed.Order());
    }

    [Fact]
    public void ALiveTunerIsFilteringBeforeItIsTunedAndARecordingOnlyOnceItHasLocked()
    {
        var liveClock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var live = new ScriptedDvbSystemCalls(liveClock);
        var recordingClock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var recording = new ScriptedDvbSystemCalls(recordingClock);

        using (Open(new OneDescramblerFactory(), HeadHold.WhatIsHeld, live, liveClock))
        using (Open(new OneDescramblerFactory(), HeadHold.EveryProgramme, recording, recordingClock))
        {
            Assert.True(live.Made.IndexOf("filter") < live.Made.IndexOf("tune"));
            Assert.True(recording.Made.IndexOf("tune") < recording.Made.IndexOf("filter"));
        }
    }

    private static ITunerDevice Open(
        IDescramblerFactory descramblers,
        HeadHold? hold = null,
        ScriptedDvbSystemCalls? calls = null,
        ManualTimeProvider? clock = null,
        FrontendStatus standing = Locked)
    {
        ManualTimeProvider time = clock ?? new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        ScriptedDvbSystemCalls system = calls ?? new ScriptedDvbSystemCalls(time);
        system.ReportStatus(standing);

        TunerDeviceFactory factory = TunerDeviceFactory.Using(
            new DriverConfiguration(null, null, 0, new TunerSettings(TunerBackend.Dvb), null),
            time,
            system,
            descramblers);

        return factory.Create(
            new DeviceSettings("pt3-0", DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0"),
            new TuningRequest(TunerKind.Terrestrial, 27),
            tune: null,
            hold ?? HeadHold.EveryProgramme);
    }

    private sealed class OneDescramblerFactory : IDescramblerFactory
    {
        public bool Answers { get; set; } = true;

        public List<HeadHold> Holds { get; } = [];

        public bool Unscrambles => true;

        public CardIdentity? CardInHand => null;

        public IDescrambler? Open(HeadHold hold)
        {
            Holds.Add(hold);

            return Answers ? new ScriptedDescrambler(_ => [1]) : null;
        }
    }
}

public sealed class DescramblersTests
{
    [Fact]
    public void NoCardIsInHandUntilOneHasAnswered()
    {
        FakeSmartCardService service = FakeSmartCardService.WithOneCard(out FakeCardConnection _);

        Descramblers descramblers = Descramblers.Over(() => service, logger: null);

        Assert.Null(descramblers.CardInHand);
    }

    [Fact]
    public void TheCardThatAnsweredAsATunerOpenedIsTheOneInHand()
    {
        FakeSmartCardService service = FakeSmartCardService.WithOneCard(out FakeCardConnection _);
        Descramblers descramblers = Descramblers.Over(() => service, logger: null);

        using IDescrambler? descrambler = descramblers.Open(HeadHold.EveryProgramme);

        Assert.NotNull(descrambler);
        Assert.Equal(SyntheticCardKeys.CaSystemId, descramblers.CardInHand!.CaSystemId);
        Assert.Equal("0A0B0C0D0E0F", descramblers.CardInHand.CardId);
    }

    [Fact]
    public void TheCardLastHeardOfStaysInHandWhenTheReaderLaterHasNone()
    {
        FakeSmartCardService answering = FakeSmartCardService.WithOneCard(out FakeCardConnection _);
        FakeSmartCardService empty = new();
        Queue<FakeSmartCardService> services = new([answering, empty]);
        Descramblers descramblers = Descramblers.Over(services.Dequeue, logger: null);

        using IDescrambler? first = descramblers.Open(HeadHold.EveryProgramme);
        using IDescrambler? second = descramblers.Open(HeadHold.EveryProgramme);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Equal("0A0B0C0D0E0F", descramblers.CardInHand!.CardId);
    }

    [Fact]
    public void ACardOpenedForALiveViewerHandsOnTheHeadOnceThatViewersProgrammeCanBeRead()
    {
        FakeSmartCardService service = FakeSmartCardService.WithOneCard(out FakeCardConnection _);
        Descramblers descramblers = Descramblers.Over(() => service, logger: null);
        SyntheticScrambledStream head = new SyntheticScrambledStream()
            .Pat((1, 0x0101), (2, 0x0102))
            .Pmt(0x0101, 1, 0x0901, [(0x0111, null)])
            .Ecm(0x0901, [0x01, 0x02, 0x03])
            .Scrambled(0x0111, [0x01, 0x02, 0x03], odd: true, seed: 1);

        using IDescrambler? descrambler = descramblers.Open(HeadHold.WhatIsHeld);

        Assert.Equal(head.Output, descrambler!.Descramble(head.Input));
    }

    [Fact]
    public void ADriverThatAsksNoCardHasNoneInHand()
    {
        Assert.Null(NoDescrambling.Instance.CardInHand);
    }

    [Fact]
    public void ACardThatDoesNotAnswerIsHandedBackAsTheReasonToTheTunerThatAskedAndNoLineIsWrittenHere()
    {
        var log = new CapturingLogger<Descramblers>();
        Descramblers descramblers = Descramblers.Over(() => new FakeSmartCardService(), log);

        CardAnswer answer = descramblers.Ask(HeadHold.EveryProgramme, new TunedStream("tuner-a", "physical channel 27"));

        Assert.Null(answer.Descrambler);
        Assert.NotNull(answer.Unanswered);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void AReaderServiceThatRefusesIsTheReasonAndCarriesWhatItRefusedWith()
    {
        var refused = new SmartCardException("The smart-card service is not running.", SmartCardCodes.NoService);
        Descramblers descramblers = Descramblers.Over(() => throw refused, logger: null);

        CardAnswer answer = descramblers.Ask(HeadHold.EveryProgramme, TunedStream.Unnamed);

        Assert.Null(answer.Descrambler);
        Assert.Same(refused, answer.Unanswered!.InnerException);
    }

    [Fact]
    public void ADriverWhoseCardDoesNotAnswerAsItStartsLeavesOneWarningThatCarriesTheReason()
    {
        var log = new CapturingLogger<Descramblers>();

        Descramblers descramblers = Descramblers.Probe(() => new FakeSmartCardService(), log);

        CapturedLine warning = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal(
            "No card answered the reader when this driver started, so it asks again as each tuner opens and while one is being read.",
            warning.Template
        );
        Assert.IsType<DescramblingException>(warning.Exception);
        Assert.True(descramblers.Unscrambles);
    }

    [Fact]
    public void ADriverWhoseCardAnswersAsItStartsSaysSoWithoutSayingWhichCard()
    {
        var log = new CapturingLogger<Descramblers>();
        FakeSmartCardService service = FakeSmartCardService.WithOneCard(out FakeCardConnection _);

        Descramblers.Probe(() => service, log);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Null(line.Exception);
        Assert.DoesNotContain(Convert.ToHexString(SyntheticCardKeys.CardId), line.Message, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class DescramblingOnThisMachineTests
{
    [Fact]
    public void TheCardIsAskedForOnlyWhatItTakesToKnowThatItIsThere()
    {
        IDescramblerFactory descramblers = Descramblers.Probe(logger: null);

        using IDescrambler? descrambler = descramblers.Open(HeadHold.EveryProgramme);

        if (descrambler is null)
        {
            Assert.Null(NoDescrambling.Instance.Open(HeadHold.EveryProgramme));

            return;
        }

        Assert.True(descramblers.Unscrambles);
        Assert.Empty(descrambler.Descramble([]));
    }
}
