using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed partial class CardOpeningLogTests
{
    private const FrontendStatus Locked =
        FrontendStatus.Signal
        | FrontendStatus.Carrier
        | FrontendStatus.Viterbi
        | FrontendStatus.Sync
        | FrontendStatus.Lock;

    private static readonly DeviceSettings Tuner = new("tuner-a", DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0");

    private static (ITunerDevice Device, CapturingLogger<TunerDeviceFactory> Log) Open(IDescramblerFactory cards, TimeProvider? clock = null)
    {
        var log = new CapturingLogger<TunerDeviceFactory>();

        return (Open(cards, log, new ScriptedDvbSystemCalls(), clock), log);
    }

    private static ITunerDevice Open(IDescramblerFactory cards, ILogger log, ScriptedDvbSystemCalls calls, TimeProvider? clock = null)
    {
        calls.ReportStatus(Locked);
        TunerDeviceFactory factory = TunerDeviceFactory.Using(
            new DriverConfiguration(null, null, 0, new TunerSettings(TunerBackend.Dvb), null),
            clock ?? new ManualTimeProvider(DateTimeOffset.UnixEpoch),
            calls,
            cards,
            log
        );

        return factory.Create(Tuner, new TuningRequest(TunerKind.Terrestrial, 27), null, HeadHold.WhatIsHeld, SessionPurpose.Live);
    }

    private static string CardLine(CapturingLogger<TunerDeviceFactory> log) =>
        Assert.Single(log.Lines, line => line.Contains(": asking for the card ended ", StringComparison.Ordinal));

    [Fact]
    public void ACardThatAnsweredBeforeTheTunerWasOpenIsSaidToHaveComeBeforeItAndByHowMuch()
    {
        var clock = new ClockTheCardReadsLater(tunerOpenAfter: 370, cardAnsweredAfter: 45.5);

        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(new Cards(answers: true, clock), clock);

        using (device)
        {
            Assert.Equal(
                "Information devices['tuner-a']: asking for the card ended 45.5 ms after the opening began, 324.5 ms before the tuner was open, and a card answered.",
                CardLine(log)
            );
        }
    }

    [Fact]
    public void ACardThatAnsweredAfterTheTunerWasOpenIsSaidToHaveComeAfterItAndByHowMuch()
    {
        var clock = new ClockTheCardReadsLater(tunerOpenAfter: 370, cardAnsweredAfter: 1526);

        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(new Cards(answers: true, clock), clock);

        using (device)
        {
            Assert.Equal(
                "Information devices['tuner-a']: asking for the card ended 1526.0 ms after the opening began, 1156.0 ms after the tuner was open, and a card answered.",
                CardLine(log)
            );
        }
    }

    [Fact]
    public void AnOpeningNoCardAnsweredSaysSoAndKeepsTheLineItAlwaysWrote()
    {
        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(new Cards(answers: false));

        using (device)
        {
            Assert.Matches(
                @"^Information devices\['tuner-a'\]: asking for the card ended \d+\.\d ms after the opening began, \d+\.\d ms (before|after) the tuner was open, and no card answered\.$",
                CardLine(log)
            );
            Assert.Single(log.Lines, line => InHand().IsMatch(line));
        }
    }

    [Fact]
    public void AnOpeningNoCardAnsweredLeavesOneWarningThatCarriesTheReasonTheTunerAndTheChannel()
    {
        var reason = new DescramblingException("no reader is plugged in");

        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(new CardsThatSayWhy(reason));

        using (device)
        {
            CapturedLine warning = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);

            Assert.StartsWith(
                "devices['{DeviceId}'] on {Channel}: No card answered the reader as this tuner opened,",
                warning.Template,
                StringComparison.Ordinal
            );
            Assert.Same(reason, warning.Exception);
            Assert.Equal("tuner-a", warning.Values["DeviceId"]);
            Assert.Equal("physical channel 27", warning.Values["Channel"]);
        }
    }

    [Fact]
    public void AnOpeningACardAnsweredLeavesNoWarningAndNamesTheTunerAndTheChannelOnTheLineThatTimesIt()
    {
        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(new Cards(answers: true));

        using (device)
        {
            CapturedLine inHand = Assert.Single(log.Saying("The tuner was open after"));

            Assert.Equal(LogLevel.Information, inHand.Level);
            Assert.Equal("tuner-a", inHand.Values["DeviceId"]);
            Assert.Equal("physical channel 27", inHand.Values["Channel"]);
            Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        }
    }

    [Fact]
    public void TheCardIsAskedForByTheTunerAndTheChannelThatIsBeingOpened()
    {
        var cards = new CardsThatSayWhy(new DescramblingException("no reader is plugged in"));

        (ITunerDevice device, _) = Open(cards);

        using (device)
        {
            Assert.Equal(new TunedStream("tuner-a", "physical channel 27"), Assert.Single(cards.AskedFor));
        }
    }

    [Theory]
    [InlineData("The tuner was open after")]
    [InlineData("asking for the card ended")]
    [InlineData("No card answered the reader as this tuner opened")]
    public void AnOpeningWhoseLineCannotBeWrittenClosesTheTunerItHadOpened(string line)
    {
        var calls = new ScriptedDvbSystemCalls();
        var refusing = new RefusingToWrite<TunerDeviceFactory>(line);

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(
            () => Open(new CardsThatSayWhy(new DescramblingException("no reader is plugged in")), refusing, calls)
        );

        Assert.Same(refusing.Thrown, thrown);
        Assert.NotEmpty(calls.Opened);
        Assert.Equal(calls.Opened.Count, calls.Closed.Count);
    }

    [Fact]
    public void ADriverThatUnscramblesNothingWritesNoLineAboutACard()
    {
        (ITunerDevice device, CapturingLogger<TunerDeviceFactory> log) = Open(NoDescrambling.Instance);

        using (device)
        {
            Assert.DoesNotContain(log.Lines, line => line.Contains("the card", StringComparison.Ordinal));
        }
    }

    [GeneratedRegex(@"^Information devices\['tuner-a'\] on physical channel 27: The tuner was open after \d+\.\d{3} s and the card was in hand after \d+\.\d{3} s\.$")]
    private static partial Regex InHand();

    private sealed class Cards(bool answers, ClockTheCardReadsLater? clock = null) : IDescramblerFactory
    {
        public bool Unscrambles => true;

        public CardIdentity? CardInHand => null;

        public IDescrambler? Open(HeadHold hold)
        {
            clock?.TheCardAnsweredOnThisThread();

            return answers ? new ScriptedDescrambler(stream => stream.ToArray()) : null;
        }
    }

    private sealed class CardsThatSayWhy(DescramblingException reason) : IDescramblerFactory
    {
        public List<TunedStream> AskedFor { get; } = [];

        public bool Unscrambles => true;

        public CardIdentity? CardInHand => null;

        public IDescrambler? Open(HeadHold hold) => null;

        public CardAnswer Ask(HeadHold hold, TunedStream stream)
        {
            AskedFor.Add(stream);

            return new CardAnswer(null, reason);
        }
    }

    private sealed class ClockTheCardReadsLater(double tunerOpenAfter, double cardAnsweredAfter) : TimeProvider
    {
        private readonly ThreadLocal<bool> theCardJustAnswered = new();
        private int reads;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public void TheCardAnsweredOnThisThread() => theCardJustAnswered.Value = true;

        public override long GetTimestamp()
        {
            if (theCardJustAnswered.Value)
            {
                theCardJustAnswered.Value = false;

                return TimeSpan.FromMilliseconds(cardAnsweredAfter).Ticks;
            }

            return Interlocked.Increment(ref reads) is 1 ? 0 : TimeSpan.FromMilliseconds(tunerOpenAfter).Ticks;
        }
    }
}
