using System.Buffers.Binary;

using Microsoft.Extensions.Logging;

namespace Puppis.Driver.Descrambling;

public sealed class EcmAnswer(ushort returnCode, ScrambleKeys? keys)
{
    public const int KeyMaterialLength = Multi2.SystemKeyLength + ScrambleKeys.InitialValueLength + ScrambleKeys.PairLength;

    private readonly byte[] keyMaterial = [];

    public ushort ReturnCode { get; } = returnCode;

    public ScrambleKeys? Keys { get; } = keys;

    public bool Granted => Keys is not null;

    public ReadOnlyMemory<byte> KeyMaterial => keyMaterial;

    public static EcmAnswer Granting(ushort returnCode, ReadOnlySpan<byte> material)
    {
        if (material.Length is not KeyMaterialLength)
        {
            throw new ArgumentException(
                $"Key material is {KeyMaterialLength} bytes, not {material.Length}.",
                nameof(material)
            );
        }

        ReadOnlySpan<byte> systemKey = material[..Multi2.SystemKeyLength];
        ReadOnlySpan<byte> initialValue = material.Slice(Multi2.SystemKeyLength, ScrambleKeys.InitialValueLength);
        ReadOnlySpan<byte> pair = material[(Multi2.SystemKeyLength + ScrambleKeys.InitialValueLength)..];

        return new EcmAnswer(returnCode, ScrambleKeys.Of(systemKey, initialValue, pair), material.ToArray());
    }

    private EcmAnswer(ushort returnCode, ScrambleKeys keys, byte[] keyMaterial)
        : this(returnCode, keys) => this.keyMaterial = keyMaterial;
}

public sealed class CardIdentity
{
    public const int CardIdLength = 6;

    public CardIdentity(int caSystemId, ReadOnlySpan<byte> cardId)
    {
        if (cardId.Length is not CardIdLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cardId),
                $"A card ID is {CardIdLength} bytes, not {cardId.Length}."
            );
        }

        CaSystemId = caSystemId;
        CardId = Convert.ToHexString(cardId);
    }

    public int CaSystemId { get; }

    public string CardId { get; }

    public override string ToString() => $"a card of CA system 0x{CaSystemId:X4}";
}

public sealed class ConditionalAccessCard : IConditionalAccess
{
    public const int LongestEcmBody = 255;

    public const ushort InitialSettingAnswered = 0x2100;

    private const byte CommandClass = 0x90;

    private const byte InitialSettingInstruction = 0x30;

    private const byte EcmInstruction = 0x34;

    private const ushort StatusCompleted = 0x9000;

    private const int StatusLength = 2;

    private const int ReturnCodeOffset = 4;

    private const int CaSystemOffset = 6;

    private const int CardIdOffset = 8;

    private const int SystemKeyOffset = 16;

    private const int InitialValueOffset = 48;

    private const int InitialSettingLength = 56;

    private const int KeyPairOffset = 6;

    private const int EcmAnswerLength = KeyPairOffset + ScrambleKeys.PairLength;

    private static readonly ushort[] GrantingCodes = [0x0200, 0x0400, 0x0800];

    private readonly ISmartCardService service;

    private readonly ISmartCardConnection connection;

    private readonly Lock gate = new();

    private readonly Action<CardIdentity>? settled;

    private readonly ILogger? logger;

    private byte[] systemKey = [];

    private byte[] initialValue = [];

    private bool disposed;

    private ConditionalAccessCard(
        ISmartCardService service,
        ISmartCardConnection connection,
        string reader,
        Action<CardIdentity>? settled,
        ILogger? logger
    )
    {
        this.service = service;
        this.connection = connection;
        this.settled = settled;
        this.logger = logger;
        Reader = reader;
    }

    public string Reader { get; }

    public int CaSystemId => Identity?.CaSystemId ?? 0;

    public CardIdentity? Identity { get; private set; }

    public static ReadOnlySpan<byte> InitialSettingCommand =>
        [CommandClass, InitialSettingInstruction, 0x00, 0x00, 0x00];

    public static ConditionalAccessCard Open(
        ISmartCardService service,
        Action<CardIdentity>? settled = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(service);

        try
        {
            return Connect(service, settled, logger);
        }
        catch
        {
            service.Dispose();

            throw;
        }
    }

    private static ConditionalAccessCard Connect(ISmartCardService service, Action<CardIdentity>? settled, ILogger? logger)
    {
        IReadOnlyList<string> readers = Ask(service.Readers, "listing the readers");
        if (readers.Count is 0)
        {
            throw new DescramblingException("No smart-card reader is attached, so there is no card to ask.");
        }

        List<string> refusals = [];
        bool silent = false;
        foreach (string reader in readers)
        {
            ConditionalAccessCard? card = TryReader(service, reader, refusals, settled, logger, ref silent);
            if (card is not null)
            {
                return card;
            }
        }

        throw new DescramblingException(
            $"None of the {readers.Count} reader(s) held a card that answered the initial setting: {string.Join("; ", refusals)}.",
            silent ? DescramblingFailure.CardSilent : DescramblingFailure.Unspecified
        );
    }

    private static ConditionalAccessCard? TryReader(
        ISmartCardService service,
        string reader,
        List<string> refusals,
        Action<CardIdentity>? settled,
        ILogger? logger,
        ref bool silent
    )
    {
        ISmartCardConnection connection;

        try
        {
            connection = service.Connect(reader);
        }
        catch (SmartCardException refused)
        {
            refusals.Add(SmartCardCodes.Describe(refused.Code));

            return null;
        }

        ConditionalAccessCard card = new(service, connection, reader, settled, logger);

        try
        {
            card.Settle();

            return card;
        }
        catch (DescramblingException refused)
        {
            connection.Dispose();
            refusals.Add(refused.Message);
            silent = true;

            return null;
        }
    }

    public EcmAnswer Answer(ReadOnlySpan<byte> ecmBody)
    {
        if (ecmBody.Length is 0 or > LongestEcmBody)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ecmBody),
                $"An ECM body handed to the card is 1 to {LongestEcmBody} bytes, not {ecmBody.Length}."
            );
        }

        byte[] command = [CommandClass, EcmInstruction, 0x00, 0x00, (byte)ecmBody.Length, .. ecmBody, 0x00];

        SmartCardException? reset = null;

        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                return AnswerIn(TransmitOnce(command, "an ECM", out reset));
            }
        }
        finally
        {
            SayItAnsweredAfterAReset(reset, "an ECM");
        }
    }

    private EcmAnswer AnswerIn(byte[] answer)
    {
        ReadOnlySpan<byte> payload = Payload(answer, ReturnCodeOffset + 2, "an ECM");
        ushort returnCode = BinaryPrimitives.ReadUInt16BigEndian(payload[ReturnCodeOffset..]);

        if (!GrantingCodes.Contains(returnCode))
        {
            return new EcmAnswer(returnCode, null);
        }

        payload = Payload(answer, EcmAnswerLength, "an ECM that unlocked its keys");

        return EcmAnswer.Granting(
            returnCode,
            [.. systemKey, .. initialValue, .. payload.Slice(KeyPairOffset, ScrambleKeys.PairLength)]
        );
    }

    private void SayItAnsweredAfterAReset(SmartCardException? reset, string what)
    {
        if (reset is null)
        {
            return;
        }

        logger?.LogWarning(
            reset,
            "The card in the reader {Reader} was reset while it was asked for {What}; it was reconnected and set up afresh, and it answered.",
            CardReaderNames.Shown(Reader),
            what
        );
    }

    private void Settle()
    {
        byte[] answer = Transmit(InitialSettingCommand, "the initial setting");
        ReadOnlySpan<byte> payload = Payload(answer, InitialSettingLength, "the initial setting");

        ushort returnCode = BinaryPrimitives.ReadUInt16BigEndian(payload[ReturnCodeOffset..]);
        if (returnCode is not InitialSettingAnswered)
        {
            throw new DescramblingException(
                $"The card answered the initial setting with return code 0x{returnCode:X4} rather than 0x{InitialSettingAnswered:X4}."
            );
        }

        CardIdentity identity = new(
            BinaryPrimitives.ReadUInt16BigEndian(payload[CaSystemOffset..]),
            payload.Slice(CardIdOffset, CardIdentity.CardIdLength)
        );
        systemKey = payload.Slice(SystemKeyOffset, Multi2.SystemKeyLength).ToArray();
        initialValue = payload.Slice(InitialValueOffset, ScrambleKeys.InitialValueLength).ToArray();
        Identity = identity;
        settled?.Invoke(identity);
    }

    private byte[] TransmitOnce(byte[] command, string what, out SmartCardException? answeredAfter)
    {
        answeredAfter = null;

        try
        {
            return connection.Transmit(command);
        }
        catch (SmartCardException reset) when (reset.CardWasReset)
        {
            Ask(connection.Reconnect, "reconnecting after the card was reset");
            Settle();
            byte[] answered = Transmit(command, what);
            answeredAfter = reset;

            return answered;
        }
        catch (SmartCardException failed)
        {
            throw Stopped(failed, what);
        }
    }

    private byte[] Transmit(ReadOnlySpan<byte> command, string what)
    {
        try
        {
            return connection.Transmit(command);
        }
        catch (SmartCardException failed)
        {
            throw Stopped(failed, what);
        }
    }

    private static ReadOnlySpan<byte> Payload(byte[] answer, int least, string what)
    {
        if (answer.Length < least + StatusLength)
        {
            throw new DescramblingException(
                $"The card's answer to {what} was {answer.Length} bytes, shorter than the {least + StatusLength} it must be."
            );
        }

        ushort status = BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(answer.Length - StatusLength));
        if (status is not StatusCompleted)
        {
            throw new DescramblingException(
                $"The card ended its answer to {what} with status 0x{status:X4} rather than 0x{StatusCompleted:X4}."
            );
        }

        return answer.AsSpan(0, answer.Length - StatusLength);
    }

    private static T Ask<T>(Func<T> ask, string what)
    {
        try
        {
            return ask();
        }
        catch (SmartCardException failed)
        {
            throw Stopped(failed, what);
        }
    }

    private static void Ask(Action ask, string what)
    {
        try
        {
            ask();
        }
        catch (SmartCardException failed)
        {
            throw Stopped(failed, what);
        }
    }

    private static DescramblingException Stopped(SmartCardException failed, string what) =>
        new($"The card could not be reached for {what}: {SmartCardCodes.Describe(failed.Code)}.", cause: failed);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        try
        {
            connection.Dispose();
        }
        finally
        {
            service.Dispose();
        }
    }
}
