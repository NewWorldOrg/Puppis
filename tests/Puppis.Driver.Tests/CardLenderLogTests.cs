using System.Text;

using Microsoft.Extensions.Logging;

using Puppis.Driver.CardLending;
using Puppis.Driver.Descrambling;

namespace Puppis.Driver.Tests;

public sealed class CardLenderLogTests
{
    private const string Host = "lender.example";

    private const string Peer = "192.0.2.10";

    private const string KeyText = "a household key long enough to be a key 0123";

    private static readonly LendingKey Key = LendingKey.FromText(KeyText);

    private static readonly LendingKey AnotherKey = LendingKey.FromText("another household key that is not the same one");

    private static readonly byte[] Ecm = Encoding.ASCII.GetBytes("synthetic ecm for lending");

    private readonly ManualTimeProvider time = new(new DateTimeOffset(2026, 10, 30, 21, 0, 0, TimeSpan.Zero));

    private readonly CardsOnHand cards = new();

    private readonly CapturingLogger<CardLender> log = new();

    private CardLender Lender(Func<IConditionalAccess>? openCard = null, int leases = 2) =>
        new(Key, openCard ?? cards.Open, new CardLendingLimits(leases, CardLendingLimits.DefaultRoundTrip), time, log);

    private static LendingReply Asked(CardLender lender, string connection, string peer = Peer) =>
        lender.Lease(connection, Host, CardLenderTests.Probed(lender, connection).Request, peer);

    private IReadOnlyList<CapturedLine> Written => [.. log.Entries.Where(entry => entry.Level >= LogLevel.Information)];

    private IReadOnlyList<CapturedLine> AboutLending =>
        [.. log.Entries.Where(entry => !entry.Template.Contains("at the quickest of its round trips", StringComparison.Ordinal))];

    [Fact]
    public void ACardThatCannotBeOpenedIsWrittenOnceWithItsExceptionAndAgainOnlyWhenTheReasonChanges()
    {
        var noReader = new DescramblingException("No smart-card reader is attached.");
        var silent = new DescramblingException("The card did not answer.", DescramblingFailure.CardSilent);
        DescramblingException reason = noReader;
        using CardLender lender = Lender(() => throw reason);

        Assert.Equal(LendingReply.NoCard, Asked(lender, "connection-1").Status);

        CapturedLine first = Assert.Single(AboutLending);
        Assert.Equal(LogLevel.Warning, first.Level);
        Assert.StartsWith("The card could not be lent to {Peer};", first.Template, StringComparison.Ordinal);
        Assert.Same(noReader, first.Exception);
        Assert.Equal(Peer, first.Values["Peer"]);

        Assert.Equal(LendingReply.NoCard, Asked(lender, "connection-2").Status);
        Assert.Equal(LendingReply.NoCard, Asked(lender, "connection-3").Status);

        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], AboutLending.Select(entry => entry.Level));
        Assert.All(AboutLending.Skip(1), entry => Assert.Null(entry.Exception));

        reason = silent;
        Assert.Equal(LendingReply.NoCard, Asked(lender, "connection-4").Status);

        CapturedLine changed = AboutLending[^1];
        Assert.Equal(LogLevel.Warning, changed.Level);
        Assert.Same(silent, changed.Exception);
    }

    [Fact]
    public void ACardThatAnswersAgainIsWrittenWithHowManyRequestsWereTurnedAway()
    {
        bool broken = true;
        using CardLender lender = Lender(() => broken ? throw new DescramblingException("No smart-card reader is attached.") : cards.Open());
        Asked(lender, "connection-1");
        Asked(lender, "connection-2");
        Asked(lender, "connection-3");
        broken = false;

        Assert.Equal(LendingReply.Ok, Asked(lender, "connection-4").Status);

        CapturedLine back = Assert.Single(log.Saying("The card answered again and is lent from here on"));
        Assert.Equal(LogLevel.Information, back.Level);
        Assert.Equal(3, back.Values["TurnedAway"]);
        Assert.Null(back.Exception);

        Assert.Equal(LendingReply.Ok, Asked(lender, "connection-5").Status);

        Assert.Single(log.Saying("The card answered again and is lent from here on"));
    }

    [Fact]
    public void ACardLentFromTheStartIsNotSaidToHaveAnsweredAgain()
    {
        using CardLender lender = Lender();

        Assert.Equal(LendingReply.Ok, Asked(lender, "connection-1").Status);

        CapturedLine lent = Assert.Single(Written);
        Assert.Equal("The card was lent to a borrower at {Peer}.", lent.Template);
        Assert.Equal(Peer, lent.Values["Peer"]);
    }

    [Fact]
    public void BorrowersTurnedAwayBecauseEveryLeaseIsOutAreWrittenOnceUntilALeaseIsGivenBack()
    {
        using CardLender lender = Lender(leases: 1);
        Asked(lender, "connection-1");

        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-2", "192.0.2.20").Status);
        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-3", "192.0.2.30").Status);

        CapturedLine full = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.StartsWith("A borrower at {Peer} was turned away because all {Leases} leases are out;", full.Template, StringComparison.Ordinal);
        Assert.Equal("192.0.2.20", full.Values["Peer"]);
        Assert.Equal(1, full.Values["Leases"]);
        Assert.Null(full.Exception);
        Assert.Equal("192.0.2.30", Assert.Single(log.Entries, entry => entry.Level is LogLevel.Debug && entry.Template.Contains("turned away again", StringComparison.Ordinal)).Values["Peer"]);

        lender.Release("connection-1");
        Asked(lender, "connection-1");

        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-4", "192.0.2.40").Status);

        Assert.Equal(
            ["192.0.2.20", "192.0.2.40"],
            log.Entries.Where(entry => entry.Level is LogLevel.Warning).Select(entry => entry.Values["Peer"])
        );
    }

    [Fact]
    public void ALeaseSlotFreedByAnOpeningThatFailedLetsTheNextFullHouseBeWritten()
    {
        CardLender? lending = null;
        bool failing = true;
        using CardLender lender = Lender(
            () =>
            {
                if (!failing)
                {
                    return cards.Open();
                }

                Assert.Equal(LendingReply.Busy, Asked(lending!, "connection-2", "192.0.2.20").Status);

                throw new DescramblingException("No smart-card reader is attached.");
            },
            leases: 1
        );
        lending = lender;

        Assert.Equal(LendingReply.NoCard, Asked(lender, "connection-1").Status);
        failing = false;
        Assert.Equal(LendingReply.Ok, Asked(lender, "connection-1").Status);
        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-3", "192.0.2.30").Status);

        Assert.Equal(
            ["192.0.2.20", "192.0.2.30"],
            log.Saying("was turned away because all {Leases} leases are out").Select(entry => entry.Values["Peer"])
        );
        Assert.All(log.Saying("was turned away because all {Leases} leases are out"), entry => Assert.Equal(LogLevel.Warning, entry.Level));
    }

    [Fact]
    public void ALeaseSlotFreedByABorrowerBorrowingAgainLetsTheNextFullHouseBeWritten()
    {
        using CardLender lender = Lender(leases: 1);
        Asked(lender, "connection-1");
        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-2", "192.0.2.20").Status);

        Assert.Equal(LendingReply.Ok, Asked(lender, "connection-1").Status);
        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-3", "192.0.2.30").Status);

        Assert.Equal(
            ["192.0.2.20", "192.0.2.30"],
            log.Saying("was turned away because all {Leases} leases are out").Select(entry => entry.Values["Peer"])
        );
    }

    [Fact]
    public void ABorrowerThatCannotProveItHoldsTheKeyIsWrittenOnceForItsAddressAndOnceMoreWhenItIsLentTheCard()
    {
        using CardLender lender = Lender();

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            string connection = $"wrong-{attempt}";
            BorrowerHandshake handshake = CardLenderTests.Probed(lender, connection, AnotherKey);

            Assert.Equal(LendingReply.Forbidden, lender.Lease(connection, Host, handshake.Request, Peer).Status);
        }

        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], AboutLending.Select(entry => entry.Level));
        Assert.StartsWith("A borrower at {Peer} could not prove it holds the card-lending key,", AboutLending[0].Template, StringComparison.Ordinal);
        Assert.All(AboutLending, entry => Assert.Equal(Peer, entry.Values["Peer"]));

        BorrowerHandshake elsewhere = CardLenderTests.Probed(lender, "wrong-4", AnotherKey);
        Assert.Equal(LendingReply.Forbidden, lender.Lease("wrong-4", Host, elsewhere.Request, "192.0.2.20").Status);

        Assert.Equal(LogLevel.Warning, AboutLending[^1].Level);
        Assert.Equal("192.0.2.20", AboutLending[^1].Values["Peer"]);

        Assert.Equal(LendingReply.Ok, Asked(lender, "right-1").Status);
        Assert.Equal(LendingReply.Ok, Asked(lender, "right-2").Status);

        CapturedLine again = Assert.Single(log.Saying("that had been turned away"));
        Assert.Equal(LogLevel.Information, again.Level);
        Assert.Equal("The borrower at {Peer} that had been turned away was lent the card.", again.Template);
        Assert.Equal(Peer, again.Values["Peer"]);

        BorrowerHandshake afterwards = CardLenderTests.Probed(lender, "wrong-5", AnotherKey);
        Assert.Equal(LendingReply.Forbidden, lender.Lease("wrong-5", Host, afterwards.Request, Peer).Status);

        Assert.Equal(3, log.Saying("could not prove it holds the card-lending key").Count(entry => entry.Level is LogLevel.Warning));
    }

    [Fact]
    public void RefusalsFromMoreAddressesThanAreRememberedDropTheAddressHeardFromLongestAgo()
    {
        using CardLender lender = Lender();
        int addresses = CardLender.RefusedAddressesRemembered + 1;

        for (int address = 0; address < addresses; address++)
        {
            Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, $"flood-{address}", $"198.51.100.{address}").Status);
        }

        Assert.Equal(addresses, AboutLending.Count(entry => entry.Level is LogLevel.Warning));
        Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, "flood-last-again", $"198.51.100.{addresses - 1}").Status);
        Assert.Equal(LogLevel.Debug, AboutLending[^1].Level);
        Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, "flood-first-again", "198.51.100.0").Status);
        Assert.Equal(LogLevel.Warning, AboutLending[^1].Level);
        Assert.Equal("198.51.100.0", AboutLending[^1].Values["Peer"]);
    }

    [Fact]
    public void ARefusedAddressNotHeardFromForTheWindowIsForgottenAndWrittenAgainWhenItComesBack()
    {
        using CardLender lender = Lender();
        Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, "wrong-1", Peer).Status);
        time.Advance(CardLender.RefusalForgottenAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, "wrong-2", Peer).Status);
        Assert.Equal(LogLevel.Debug, AboutLending[^1].Level);

        time.Advance(CardLender.RefusalForgottenAfter);
        Assert.Equal(LendingReply.Forbidden, RefusedForItsKey(lender, "wrong-3", Peer).Status);

        Assert.Equal(LogLevel.Warning, AboutLending[^1].Level);
        Assert.Equal(2, log.Saying("could not prove it holds the card-lending key").Count(entry => entry.Level is LogLevel.Warning));
    }

    private static LendingReply RefusedForItsKey(CardLender lender, string connection, string peer) =>
        lender.Lease(connection, Host, CardLenderTests.Probed(lender, connection, AnotherKey).Request, peer);

    [Fact]
    public void ABorrowerOnALinkTooSlowIsWrittenOnceForItsAddressAndAgainWhenTheReasonChanges()
    {
        using CardLender lender = new(Key, cards.Open, new CardLendingLimits(2, TimeSpan.FromMilliseconds(15)), time, log);

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            string connection = $"slow-{attempt}";
            BorrowerHandshake handshake = CardLenderTests.Probed(lender, connection, clock: time, milliseconds: [16, 17, 16]);

            Assert.Equal(LendingReply.Forbidden, lender.Lease(connection, Host, handshake.Request, Peer).Status);
        }

        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], log.Entries.Select(entry => entry.Level));
        Assert.Contains("longer than the {Most:F0} ms a household round trip is allowed", log.Entries[0].Template, StringComparison.Ordinal);
        Assert.Equal("A borrower at {Peer} was turned away again for the reason already written.", log.Entries[1].Template);

        BorrowerHandshake early = BorrowerHandshake.Begin(Key, Host, lender.Challenge("early-1"));
        Assert.Equal(LendingReply.Forbidden, lender.Lease("early-1", Host, early.Request, Peer).Status);

        Assert.Equal(LogLevel.Warning, log.Entries[^1].Level);
        Assert.Contains("round trips rather than {Asked}", log.Entries[^1].Template, StringComparison.Ordinal);
    }

    [Fact]
    public void ALenderThatHasBeenStoppedDoesNotWriteThatEveryLeaseIsOut()
    {
        CardLender lender = Lender(leases: 1);
        lender.Dispose();

        Assert.Equal(LendingReply.Busy, Asked(lender, "connection-1").Status);

        Assert.Empty(Written);
    }

    [Fact]
    public void ABorrowerAskingForMoreEcmsThanACardShouldBeAskedIsWrittenOnceForItsLease()
    {
        using CardLender lender = Lender();
        Asked(lender, "connection-1");

        for (int asked = 0; asked < CardLender.MostEcmsPerSecond; asked++)
        {
            Assert.Equal(LendingReply.Ok, lender.Answer("connection-1", Ecm).Status);
        }

        Assert.Equal(LendingReply.Busy, lender.Answer("connection-1", Ecm).Status);
        Assert.Equal(LendingReply.Busy, lender.Answer("connection-1", Ecm).Status);
        time.Advance(TimeSpan.FromSeconds(1));

        for (int asked = 0; asked <= CardLender.MostEcmsPerSecond; asked++)
        {
            lender.Answer("connection-1", Ecm);
        }

        CapturedLine often = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.StartsWith("The borrower at {Peer} asked for more than {Most} ECMs in a second,", often.Template, StringComparison.Ordinal);
        Assert.Equal(Peer, often.Values["Peer"]);
        Assert.Equal(CardLender.MostEcmsPerSecond, often.Values["Most"]);
        Assert.Null(often.Exception);
    }

    [Fact]
    public void ACardThatStopsAnsweringWhileLentLeavesAWarningThatCarriesItsException()
    {
        FakeSmartCardService failing = FakeSmartCardService.WithOneCard(out FakeCardConnection card);
        using CardLender lender = Lender(() => ConditionalAccessCard.Open(failing));
        Asked(lender, "connection-1");
        card.Failures.Enqueue(SmartCardCodes.NoService);

        Assert.Equal(LendingReply.NoCard, lender.Answer("connection-1", Ecm).Status);

        CapturedLine stopped = Assert.Single(log.Entries, entry => entry.Level is LogLevel.Warning);
        Assert.Equal("The card stopped answering while lent to {Peer}, so the lease ended.", stopped.Template);
        Assert.IsType<DescramblingException>(stopped.Exception);
        Assert.Equal(Peer, stopped.Values["Peer"]);
        Assert.Equal(0, lender.LeasesOut);
    }

    [Fact]
    public void ALeaseEndedBecauseTheCardStoppedAnsweringIsEndedEvenWhenTheWarningCannotBeWritten()
    {
        var refusing = new RefusingToWrite<CardLender>("stopped answering while lent");
        FakeSmartCardService failing = FakeSmartCardService.WithOneCard(out FakeCardConnection card);
        using CardLender lender = new(
            Key,
            () => ConditionalAccessCard.Open(failing),
            new CardLendingLimits(2, CardLendingLimits.DefaultRoundTrip),
            time,
            refusing
        );
        Asked(lender, "connection-1");
        card.Failures.Enqueue(SmartCardCodes.NoService);

        Assert.Same(refusing.Thrown, Assert.Throws<InvalidOperationException>(() => lender.Answer("connection-1", Ecm)));

        Assert.Equal(0, lender.LeasesOut);
        Assert.True(card.Disposed);
    }

    [Fact]
    public void NoLineOfTheLenderCarriesTheKeyAnEcmOrWhatTheCardAnswered()
    {
        bool broken = true;
        using CardLender lender = Lender(() => broken ? throw new DescramblingException("No smart-card reader is attached.") : cards.Open(), leases: 1);
        Asked(lender, "connection-1");
        broken = false;
        Asked(lender, "connection-1");
        Asked(lender, "connection-2");

        for (int asked = 0; asked <= CardLender.MostEcmsPerSecond; asked++)
        {
            lender.Answer("connection-1", Ecm);
        }

        lender.Release("connection-1");

        string written = string.Join('\n', log.Entries.Select(entry => $"{entry.Message}\n{entry.Exception}"));
        string[] secrets =
        [
            KeyText,
            Convert.ToHexString(Encoding.UTF8.GetBytes(KeyText)),
            Convert.ToHexString(Ecm),
            Encoding.ASCII.GetString(Ecm),
            Convert.ToHexString(SyntheticCardKeys.PairFor(Ecm)),
            Convert.ToHexString(SyntheticCardKeys.SystemKey),
            Convert.ToHexString(SyntheticCardKeys.InitialValue),
            Convert.ToHexString(SyntheticCardKeys.CardId),
        ];

        Assert.True(log.Entries.Count >= 5);
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, written, StringComparison.OrdinalIgnoreCase));
    }
}
