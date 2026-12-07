using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Logging;

using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Logs;

namespace Puppis.Driver.CardLending;

public sealed record CardLendingLimits(int Leases, TimeSpan RoundTrip)
{
    public static readonly TimeSpan DefaultRoundTrip = TimeSpan.FromMilliseconds(
        CardLendingSettings.DefaultRoundTripMilliseconds
    );
}

public sealed record LendingReply(int Status, byte[] Body)
{
    public const int Ok = 200;

    public const int Malformed = 400;

    public const int Forbidden = 403;

    public const int NoLease = 409;

    public const int Busy = 429;

    public const int NoCard = 503;

    internal static LendingReply Refused(int status, string reason) => new(status, Encoding.ASCII.GetBytes(reason));
}

public sealed class CardLender : IDisposable
{
    public const int MostEcmsPerSecond = 32;

    public static readonly TimeSpan ChallengeLife = TimeSpan.FromSeconds(10);

    private const int MostNonces = 2 * LendingProtocol.RoundTripProbes;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly LendingKey key;

    private readonly Func<IConditionalAccess> openCard;

    private readonly CardLendingLimits limits;

    private readonly TimeProvider time;

    private readonly ILogger? logger;

    private readonly Lock gate = new();

    private readonly Dictionary<string, IssuedChallenge> challenges = [];

    private readonly Dictionary<string, Loan> leases = [];

    private int opening;

    private bool disposed;

    private bool turningAway;

    public const int RefusedAddressesRemembered = 32;

    public static readonly TimeSpan RefusalForgottenAfter = TimeSpan.FromHours(1);

    private readonly LastingFailures refusals;

    private string? cardSilence;

    private int turnedAwayForTheCard;

    public CardLender(
        LendingKey key,
        Func<IConditionalAccess> openCard,
        CardLendingLimits limits,
        TimeProvider time,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(openCard);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(time);

        this.key = key;
        this.openCard = openCard;
        this.limits = limits;
        this.time = time;
        this.logger = logger;
        refusals = new LastingFailures(RefusedAddressesRemembered, RefusalForgottenAfter, time);
    }

    public int LeasesOut
    {
        get
        {
            lock (gate)
            {
                return leases.Count;
            }
        }
    }

    public byte[] Challenge(string connection)
    {
        byte[] nonce = LendingProtocol.Nonce();

        lock (gate)
        {
            challenges[connection] = IssuedChallenge.First(nonce, time.GetUtcNow());
        }

        return nonce;
    }

    public byte[] Challenge(string connection, string host, ReadOnlySpan<byte> answer) =>
        Challenge(connection, host, answer, out _);

    public byte[] Challenge(string connection, string host, ReadOnlySpan<byte> answer, out bool keyed)
    {
        byte[] nonce = LendingProtocol.Nonce();
        DateTimeOffset now = time.GetUtcNow();

        lock (gate)
        {
            challenges.TryGetValue(connection, out IssuedChallenge? previous);
            keyed = previous is not null && IsKeyedAnswer(previous, host, answer, now);
            challenges[connection] = keyed
                ? previous!.Then(nonce, now, answer[..LendingProtocol.NonceLength].ToArray())
                : IssuedChallenge.First(nonce, now);
        }

        return nonce;
    }

    private bool IsKeyedAnswer(IssuedChallenge previous, string host, ReadOnlySpan<byte> answer, DateTimeOffset now)
    {
        if (
            answer.Length is not LendingProtocol.AnswerLength
            || now - previous.At > ChallengeLife
            || previous.Nonces.Length >= MostNonces
        )
        {
            return false;
        }

        ReadOnlySpan<byte> borrowerNonce = answer[..LendingProtocol.NonceLength];
        if (previous.BorrowerNonce is byte[] named && !borrowerNonce.SequenceEqual(named))
        {
            return false;
        }

        byte[] expected = key.Derive(
            LendingProtocol.RoundTripPurpose(previous.Nonces.Length),
            host,
            previous.Transcript,
            borrowerNonce
        );

        return CryptographicOperations.FixedTimeEquals(expected, answer[LendingProtocol.NonceLength..]);
    }

    public LendingReply Lease(string connection, string host, ReadOnlySpan<byte> request, string? peer = null)
    {
        if (request.Length is not LendingProtocol.LeaseRequestLength)
        {
            return LendingReply.Refused(LendingReply.Malformed, "malformed");
        }

        IssuedChallenge? issued;

        lock (gate)
        {
            challenges.Remove(connection, out issued);
        }

        TimeSpan took = issued is null ? TimeSpan.MaxValue : time.GetUtcNow() - issued.At;
        if (issued is null || took > ChallengeLife)
        {
            return LendingReply.Refused(LendingReply.Forbidden, "challenge");
        }

        ReadOnlySpan<byte> borrowerNonce = request[..LendingProtocol.NonceLength];
        byte[] transcript = issued.Transcript;
        byte[] expected = key.Derive(LendingProtocol.BorrowerPurpose, host, transcript, borrowerNonce);
        bool sameBorrower = issued.BorrowerNonce is not byte[] named || borrowerNonce.SequenceEqual(named);
        if (!sameBorrower || !CryptographicOperations.FixedTimeEquals(expected, request[LendingProtocol.NonceLength..]))
        {
            SayTheKeyWasNotProved(peer);

            return LendingReply.Refused(LendingReply.Forbidden, "proof");
        }

        TimeSpan[] samples = [.. issued.Samples, took];
        if (samples.Length < LendingProtocol.RoundTripProbes)
        {
            SayTooFewRoundTrips(peer, samples.Length);

            return LendingReply.Refused(LendingReply.Forbidden, "probes");
        }

        TimeSpan quickest = samples.Min();
        if (quickest > limits.RoundTrip)
        {
            SayTheRoundTripIsTooLong(peer, quickest, samples.Length);

            return LendingReply.Refused(LendingReply.Forbidden, "round-trip");
        }

        logger?.LogDebug(
            "A borrower at {Peer} took {Quickest:F2} ms at the quickest of its round trips and {Slowest:F2} ms at the slowest.",
            peer,
            quickest.TotalMilliseconds,
            samples.Max().TotalMilliseconds
        );

        return Lend(connection, host, transcript, borrowerNonce, peer);
    }

    private bool IsTurnedAwayAgain(string? peer, string reason)
    {
        if (refusals.IsNew(peer ?? string.Empty, reason))
        {
            return false;
        }

        logger?.LogDebug("A borrower at {Peer} was turned away again for the reason already written.", peer);

        return true;
    }

    private void SayTheKeyWasNotProved(string? peer)
    {
        if (IsTurnedAwayAgain(peer, "proof"))
        {
            return;
        }

        logger?.LogWarning(
            "A borrower at {Peer} could not prove it holds the card-lending key, so the card was not lent; this is not written again for that address until the reason changes or the card is lent to it.",
            peer
        );
    }

    private void SayTooFewRoundTrips(string? peer, int probes)
    {
        if (IsTurnedAwayAgain(peer, "probes"))
        {
            return;
        }

        logger?.LogWarning(
            "A borrower at {Peer} asked for the card after {Probes} round trips rather than {Asked}, so the card was not lent; this is not written again for that address until the reason changes or the card is lent to it.",
            peer,
            probes,
            LendingProtocol.RoundTripProbes
        );
    }

    private void SayTheRoundTripIsTooLong(string? peer, TimeSpan quickest, int probes)
    {
        if (IsTurnedAwayAgain(peer, "round-trip"))
        {
            return;
        }

        logger?.LogWarning(
            "A borrower at {Peer} took {Quickest:F1} ms at the quickest of {Probes} round trips, longer than the {Most:F0} ms a household round trip is allowed, so the card was not lent; this is not written again for that address until the reason changes or the card is lent to it.",
            peer,
            quickest.TotalMilliseconds,
            probes,
            limits.RoundTrip.TotalMilliseconds
        );
    }

    private LendingReply Lend(
        string connection,
        string host,
        byte[] lenderNonce,
        ReadOnlySpan<byte> borrowerNonce,
        string? peer
    )
    {
        bool stopping;
        bool full;
        bool firstTurnedAway;

        lock (gate)
        {
            if (leases.Remove(connection, out Loan? previous))
            {
                previous.Card.Dispose();
                turningAway = false;
            }

            stopping = disposed;
            full = leases.Count + opening >= limits.Leases;
            firstTurnedAway = !stopping && full && !turningAway;
            turningAway |= firstTurnedAway;

            if (!stopping && !full)
            {
                opening++;
            }
        }

        if (stopping || full)
        {
            SayEveryLeaseIsOut(peer, firstTurnedAway, stopping);

            return LendingReply.Refused(LendingReply.Busy, "busy");
        }

        IConditionalAccess? opened = null;

        try
        {
            opened = openCard();
        }
        catch (DescramblingException error)
        {
            SayTheCardCouldNotBeLent(peer, error);

            return LendingReply.Refused(LendingReply.NoCard, "card");
        }
        finally
        {
            if (opened is null)
            {
                lock (gate)
                {
                    opening--;
                    turningAway = false;
                }
            }
        }

        IConditionalAccess card = opened;

        LendingSession session = LendingSession.ForLender(key, host, lenderNonce, borrowerNonce, card.CaSystemId);
        Loan lease = new(card, session, peer, time.GetUtcNow());
        bool kept;

        int turnedAway;

        lock (gate)
        {
            opening--;
            kept = !disposed;
            if (kept)
            {
                leases[connection] = lease;
            }
            else
            {
                turningAway = false;
            }

            turnedAway = turnedAwayForTheCard;
            turnedAwayForTheCard = 0;
            cardSilence = null;
        }

        if (!kept)
        {
            card.Dispose();

            return LendingReply.Refused(LendingReply.NoCard, "stopping");
        }

        if (turnedAway > 0)
        {
            logger?.LogInformation(
                "The card answered again and is lent from here on, after {TurnedAway} requests for it were turned away.",
                turnedAway
            );
        }

        if (refusals.Passed(peer ?? string.Empty))
        {
            logger?.LogInformation("The borrower at {Peer} that had been turned away was lent the card.", peer);
        }

        logger?.LogInformation("The card was lent to a borrower at {Peer}.", peer);

        byte[] reply = new byte[LendingProtocol.LeaseReplyLength];
        BinaryPrimitives.WriteUInt16BigEndian(reply, (ushort)card.CaSystemId);
        key.Derive(LendingProtocol.LenderPurpose, host, lenderNonce, borrowerNonce).CopyTo(reply, sizeof(ushort));

        return new LendingReply(LendingReply.Ok, reply);
    }

    private void SayEveryLeaseIsOut(string? peer, bool first, bool stopping)
    {
        if (stopping)
        {
            return;
        }

        if (!first)
        {
            logger?.LogDebug("A borrower at {Peer} was turned away again while every lease is out.", peer);

            return;
        }

        logger?.LogWarning(
            "A borrower at {Peer} was turned away because all {Leases} leases are out; borrowers turned away after it are not written until a lease has been given back.",
            peer,
            limits.Leases
        );
    }

    private void SayTheCardCouldNotBeLent(string? peer, DescramblingException error)
    {
        string reason = $"{error.Failure}: {error.Message}";
        bool said;

        lock (gate)
        {
            said = string.Equals(cardSilence, reason, StringComparison.Ordinal);
            cardSilence = reason;
            turnedAwayForTheCard++;
        }

        if (said)
        {
            logger?.LogDebug("The card could not be lent to {Peer}, for the reason already written.", peer);

            return;
        }

        logger?.LogWarning(
            error,
            "The card could not be lent to {Peer}; borrowers turned away for the same reason are not written until the reason changes or the card is lent again.",
            peer
        );
    }

    public LendingReply Answer(string connection, ReadOnlySpan<byte> ecmBody)
    {
        Loan? lease;

        lock (gate)
        {
            leases.TryGetValue(connection, out lease);
        }

        if (lease is null)
        {
            return LendingReply.Refused(LendingReply.NoLease, "lease");
        }

        if (ecmBody.Length is 0 or > ConditionalAccessCard.LongestEcmBody)
        {
            return LendingReply.Refused(LendingReply.Malformed, "malformed");
        }

        if (!lease.Admit(time.GetUtcNow(), out bool firstRefusal))
        {
            SayTheBorrowerAsksTooOften(lease, firstRefusal);

            return LendingReply.Refused(LendingReply.Busy, "rate");
        }

        EcmAnswer answer;

        try
        {
            answer = lease.Card.Answer(ecmBody);
        }
        catch (DescramblingException error)
        {
            End(connection, lease);
            logger?.LogWarning(
                error,
                "The card stopped answering while lent to {Peer}, so the lease ended.",
                lease.Peer
            );

            return LendingReply.Refused(LendingReply.NoCard, "card");
        }

        lease.Count(answer.Granted);

        return new LendingReply(LendingReply.Ok, lease.Session.Seal(answer));
    }

    private void SayTheBorrowerAsksTooOften(Loan lease, bool first)
    {
        if (!first)
        {
            return;
        }

        logger?.LogWarning(
            "The borrower at {Peer} asked for more than {Most} ECMs in a second, so the ones over that are refused; this is written once for the lease.",
            lease.Peer,
            MostEcmsPerSecond
        );
    }

    public void Release(string connection)
    {
        Loan? lease;

        lock (gate)
        {
            challenges.Remove(connection);
            leases.TryGetValue(connection, out lease);
        }

        if (lease is not null)
        {
            End(connection, lease);
        }
    }

    private void End(string connection, Loan lease)
    {
        lock (gate)
        {
            if (!leases.TryGetValue(connection, out Loan? held) || !ReferenceEquals(held, lease))
            {
                return;
            }

            leases.Remove(connection);
            turningAway = false;
        }

        lease.Card.Dispose();
        logger?.LogInformation(
            "The card was given back by the borrower at {Peer} after {Seconds:F0} s: {Granted} ECMs unlocked, {Refused} refused.",
            lease.Peer,
            (time.GetUtcNow() - lease.Since).TotalSeconds,
            lease.Granted,
            lease.Refused
        );
    }

    public void Dispose()
    {
        List<Loan> held;

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            held = [.. leases.Values];
            leases.Clear();
            challenges.Clear();
        }

        foreach (Loan lease in held)
        {
            lease.Card.Dispose();
        }
    }

    private sealed record IssuedChallenge(byte[][] Nonces, DateTimeOffset At, byte[]? BorrowerNonce, TimeSpan[] Samples)
    {
        public byte[] Transcript => [.. Nonces.SelectMany(nonce => nonce)];

        public static IssuedChallenge First(byte[] nonce, DateTimeOffset at) => new([nonce], at, null, []);

        public IssuedChallenge Then(byte[] nonce, DateTimeOffset at, byte[] borrowerNonce) =>
            new([.. Nonces, nonce], at, borrowerNonce, [.. Samples, at - At]);
    }

    private sealed class Loan(IConditionalAccess card, LendingSession session, string? peer, DateTimeOffset since)
    {
        private readonly Lock gate = new();

        private DateTimeOffset windowStart = since;

        private int inWindow;

        private int granted;

        private int refused;

        private bool refusedForAskingTooOften;

        public IConditionalAccess Card { get; } = card;

        public LendingSession Session { get; } = session;

        public string? Peer { get; } = peer;

        public DateTimeOffset Since { get; } = since;

        public int Granted => Volatile.Read(ref granted);

        public int Refused => Volatile.Read(ref refused);

        public bool Admit(DateTimeOffset now, out bool firstRefusal)
        {
            lock (gate)
            {
                firstRefusal = false;

                if (now - windowStart >= Second)
                {
                    windowStart = now;
                    inWindow = 0;
                }

                if (inWindow >= MostEcmsPerSecond)
                {
                    firstRefusal = !refusedForAskingTooOften;
                    refusedForAskingTooOften = true;

                    return false;
                }

                inWindow++;

                return true;
            }
        }

        public void Count(bool wasGranted)
        {
            if (wasGranted)
            {
                Interlocked.Increment(ref granted);
            }
            else
            {
                Interlocked.Increment(ref refused);
            }
        }
    }
}
