namespace Puppis.Driver.Descrambling;

public enum DescramblingFailure
{
    Unspecified = 0,

    CardSilent = 1,

    LenderUnreachable = 2,

    LenderRefused = 3,
}

public sealed class DescramblingException(
    string message,
    DescramblingFailure failure = DescramblingFailure.Unspecified,
    Exception? cause = null
) : IOException(message, cause)
{
    public DescramblingFailure Failure { get; } = failure;
}

public sealed record TunedStream(string DeviceId, string Channel)
{
    public static readonly TunedStream Unnamed = new("a tuner that was given no name", "a channel that was given no name");
}

public sealed record CardAnswer(IDescrambler? Descrambler, DescramblingException? Unanswered = null);

public interface IDescrambler : IDisposable
{
    int EveryProgrammeFrom => 0;

    byte[] Descramble(ReadOnlySpan<byte> stream);

    byte[] WhatItCouldNotRead();

    IDescrambler? Afresh(HeadHold hold) => null;

    IDescrambler? Afresh(HeadHold hold, TunedStream stream) => Afresh(hold);
}

public interface IDescramblerFactory
{
    bool Unscrambles { get; }

    CardIdentity? CardInHand { get; }

    IDescrambler? Open(HeadHold hold);

    CardAnswer Ask(HeadHold hold, TunedStream stream) => new(Open(hold));
}

public sealed class NoDescrambling : IDescramblerFactory
{
    public static readonly NoDescrambling Instance = new();

    private NoDescrambling() { }

    public bool Unscrambles => false;

    public CardIdentity? CardInHand => null;

    public IDescrambler? Open(HeadHold hold) => null;
}
