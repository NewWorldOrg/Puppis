using System.Diagnostics;

using Microsoft.Extensions.Logging;

using Puppis.Driver.Descrambling;

namespace Puppis.Driver.Tuning;

public sealed class DescramblingTunerDevice : ITunerDevice
{
    public static readonly TimeSpan BetweenAsksForTheCard = TimeSpan.FromSeconds(5);

    private readonly ITunerDevice source;

    private readonly IDescramblerFactory? cards;

    private readonly TimeProvider time;

    private readonly ILogger? logger;

    private readonly string deviceId;

    private volatile string channel;

    private string? silence;

    private HeadHold hold;

    private readonly Lock gate = new();

    private IDescrambler? descrambler;

    private DateTimeOffset asksAgainAt;

    private Task<IDescrambler?>? asking;

    private long opened = Stopwatch.GetTimestamp();

    private int scrambledReads;

    private bool firstReadableReported;

    private bool closed;

    private byte[] stillToHand = [];

    public DescramblingTunerDevice(
        ITunerDevice source,
        IDescrambler? descrambler,
        IDescramblerFactory? cards = null,
        TimeProvider? time = null,
        ILogger? logger = null,
        HeadHold? hold = null,
        string? deviceId = null,
        string? channel = null,
        Exception? unanswered = null
    )
    {
        ArgumentNullException.ThrowIfNull(source);

        if (descrambler is null && cards is null)
        {
            throw new ArgumentException(
                "A tuner is only read through a card when there is one to hand or somewhere to ask for one.",
                nameof(cards)
            );
        }

        this.source = source;
        this.descrambler = descrambler;
        this.cards = cards;
        this.time = time ?? TimeProvider.System;
        this.logger = logger;
        this.deviceId = deviceId ?? TunedStream.Unnamed.DeviceId;
        this.channel = channel ?? TunedStream.Unnamed.Channel;
        silence = unanswered is null ? null : ReasonOf(unanswered);
        this.hold = hold ?? HeadHold.EveryProgramme;
        asksAgainAt = this.time.GetUtcNow() + BetweenAsksForTheCard;
    }

    public ITunerDevice Source => source;

    public long Overflows => source.Overflows;

    public ISignalQualitySource? Quality => source.Quality;

    public bool CarriesEveryProgramme { get; private set; } = true;

    public Task AskedForTheCard
    {
        get
        {
            lock (gate)
            {
                return asking ?? Task.CompletedTask;
            }
        }
    }

    public byte[] Read(int count, CancellationToken cancellationToken)
    {
        if (stillToHand.Length > 0)
        {
            byte[] rest = stillToHand;
            stillToHand = [];
            CarriesEveryProgramme = true;

            return rest;
        }

        CarriesEveryProgramme = true;

        while (true)
        {
            byte[] asRead = source.Read(count, cancellationToken);
            if (asRead.Length is 0)
            {
                return asRead;
            }

            IDescrambler? card = TheCard();
            if (card is null)
            {
                return asRead;
            }

            byte[] readable;

            try
            {
                readable = card.Descramble(asRead);
            }
            catch (DescramblingException stopped)
            {
                return CarryOnWithoutTheCard(card, stopped, asRead);
            }

            if (readable.Length > 0)
            {
                ReportFirstReadable(readable.Length);

                return SplitAtEveryProgramme(readable, card.EveryProgrammeFrom);
            }

            scrambledReads++;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private byte[] SplitAtEveryProgramme(byte[] readable, int from)
    {
        if (from <= 0)
        {
            return readable;
        }

        CarriesEveryProgramme = false;

        if (from < readable.Length)
        {
            stillToHand = readable[from..];

            return readable[..from];
        }

        return readable;
    }

    private IDescrambler? TheCard()
    {
        lock (gate)
        {
            if (descrambler is not null || closed || cards is null)
            {
                return descrambler;
            }

            if (asking is not null)
            {
                if (!asking.IsCompleted)
                {
                    return null;
                }

                IDescrambler? answered = asking.Result;
                asking = null;

                if (answered is not null)
                {
                    descrambler = answered;
                    Volatile.Write(ref silence, null);
                    logger?.LogInformation(
                        "A card answered the reader again while {DeviceId} was read on {Channel}, so what this tuner carries is unscrambled from here on.",
                        deviceId,
                        channel
                    );

                    return answered;
                }
            }

            DateTimeOffset now = time.GetUtcNow();
            if (now < asksAgainAt)
            {
                return null;
            }

            asksAgainAt = now + BetweenAsksForTheCard;
            asking = Task.Run(Ask);

            return null;
        }
    }

    private void ReportFirstReadable(int bytes)
    {
        if (firstReadableReported)
        {
            return;
        }

        firstReadableReported = true;
        logger?.LogInformation(
            "devices['{DeviceId}'] on {Channel}: The first readable bytes, {Bytes} of them, came {Seconds:0.000} s after the card was in hand, after {Reads} reads that gave nothing readable.",
            deviceId,
            channel,
            bytes,
            Stopwatch.GetElapsedTime(opened).TotalSeconds,
            scrambledReads
        );
    }

    private IDescrambler? Ask()
    {
        try
        {
            CardAnswer answer = cards!.Ask(hold.FromTheMiddle(), new TunedStream(deviceId, channel));

            if (answer.Descrambler is null && answer.Unanswered is { } unanswered)
            {
                SayTheCardIsStillSilent(unanswered);
            }

            return answer.Descrambler;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SayAskingFailed(error);

            return null;
        }
    }

    private static string ReasonOf(Exception why) => $"{why.GetType().FullName}: {why.Message}";

    private bool IsTheReasonAlreadySaid(Exception why)
    {
        string reason = ReasonOf(why);

        return string.Equals(Interlocked.Exchange(ref silence, reason), reason, StringComparison.Ordinal);
    }

    private void SayTheCardIsStillSilent(DescramblingException unanswered)
    {
        if (IsTheReasonAlreadySaid(unanswered))
        {
            logger?.LogDebug(
                "The card was asked for again while {DeviceId} was read on {Channel} and did not answer, for the reason already written.",
                deviceId,
                channel
            );

            return;
        }

        logger?.LogWarning(
            unanswered,
            "The card was asked for again while {DeviceId} was read on {Channel} and did not answer, for a reason not written before; what this tuner carries stays scrambled, and the card is asked for every {Seconds:0} s without another line until the reason changes or a card answers.",
            deviceId,
            channel,
            BetweenAsksForTheCard.TotalSeconds
        );
    }

    private void SayAskingFailed(Exception error)
    {
        if (IsTheReasonAlreadySaid(error))
        {
            logger?.LogDebug(
                "Asking for the card for {DeviceId} on {Channel} failed again in the way already written.",
                deviceId,
                channel
            );

            return;
        }

        logger?.LogWarning(
            error,
            "Asking for the card for {DeviceId} on {Channel} failed in a way nothing foresaw; it is asked for again every {Seconds:0} s without another line until the failure changes or a card answers.",
            deviceId,
            channel,
            BetweenAsksForTheCard.TotalSeconds
        );
    }

    private byte[] CarryOnWithoutTheCard(
        IDescrambler card,
        DescramblingException stopped,
        byte[] asRead
    )
    {
        byte[] swallowed;

        try
        {
            swallowed = card.WhatItCouldNotRead();
        }
        catch (DescramblingException)
        {
            swallowed = [];
        }

        LetGoOf(card);
        Volatile.Write(ref silence, ReasonOf(stopped));

        logger?.LogError(
            stopped,
            "The card stopped answering while {DeviceId} was read on {Channel}, so this tuner is read as it comes until a card answers again and what it carries stays scrambled until then; the scrambled-packet count says how much.",
            deviceId,
            channel
        );

        return swallowed.Length is 0 ? asRead : [.. swallowed, .. asRead];
    }

    private void LetGoOf(IDescrambler card)
    {
        lock (gate)
        {
            if (!ReferenceEquals(descrambler, card))
            {
                return;
            }

            descrambler = null;
            asksAgainAt = time.GetUtcNow() + BetweenAsksForTheCard;
        }

        card.Dispose();
    }

    public void Retuned(HeadHold next) => Retuned(next, channel);

    public void Retuned(HeadHold next, string nextChannel)
    {
        IDescrambler? spent = null;
        Task<IDescrambler?>? unanswered;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);

            if (descrambler is { } card)
            {
                IDescrambler? afresh = card.Afresh(next, new TunedStream(deviceId, nextChannel));
                spent = afresh is null ? card : null;
                descrambler = afresh;
            }

            unanswered = asking;
            asking = null;
            hold = next;
            channel = nextChannel;
            asksAgainAt = time.GetUtcNow();
            stillToHand = [];
            CarriesEveryProgramme = true;
            firstReadableReported = false;
            scrambledReads = 0;
            opened = Stopwatch.GetTimestamp();
        }

        LetGoOnceAnswered(unanswered);
        spent?.Dispose();
    }

    private static void LetGoOnceAnswered(Task<IDescrambler?>? unanswered) =>
        unanswered?.ContinueWith(
            static answered => answered.Result?.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    public void Dispose()
    {
        IDescrambler? card;
        Task<IDescrambler?>? unanswered;

        lock (gate)
        {
            closed = true;
            card = descrambler;
            descrambler = null;
            unanswered = asking;
            asking = null;
        }

        LetGoOnceAnswered(unanswered);

        try
        {
            card?.Dispose();
        }
        finally
        {
            source.Dispose();
        }
    }
}
