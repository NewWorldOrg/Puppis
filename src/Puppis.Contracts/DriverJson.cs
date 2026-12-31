using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Puppis.Contracts;

public static class DriverJson
{
    public static DriverJsonContext Context => DriverJsonContext.Default;

    public static string Serialize<T>(T value, JsonTypeInfo<T>? typeInfo = null) =>
        JsonSerializer.Serialize(value, typeInfo ?? Resolve<T>());

    public static T? Deserialize<T>(string json, JsonTypeInfo<T>? typeInfo = null) =>
        JsonSerializer.Deserialize(json, typeInfo ?? Resolve<T>());

    private static JsonTypeInfo<T> Resolve<T>() =>
        (JsonTypeInfo<T>)Context.GetTypeInfo(typeof(T))!;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never
)]
[JsonSerializable(typeof(DriverHello))]
[JsonSerializable(typeof(StartSessionRequest))]
[JsonSerializable(typeof(TuningRequest))]
[JsonSerializable(typeof(TuneParams))]
[JsonSerializable(typeof(IsdbTParams))]
[JsonSerializable(typeof(IsdbSBsParams))]
[JsonSerializable(typeof(IsdbSCs110Params))]
[JsonSerializable(typeof(SignalQualityDto))]
[JsonSerializable(typeof(LayerBitErrorCounts))]
[JsonSerializable(typeof(SessionSnapshot))]
[JsonSerializable(typeof(SessionCounters))]
[JsonSerializable(typeof(ViewerLossDto))]
[JsonSerializable(typeof(IReadOnlyList<ViewerLossDto>))]
[JsonSerializable(typeof(DropPositionsDto))]
[JsonSerializable(typeof(DropBucketDto))]
[JsonSerializable(typeof(PcrReanchorDto))]
[JsonSerializable(typeof(TunerSnapshot))]
[JsonSerializable(typeof(TunerHealthDto))]
[JsonSerializable(typeof(CurrentSessionDto))]
[JsonSerializable(typeof(TunerConfigEntry))]
[JsonSerializable(typeof(TunerLedgerDto))]
[JsonSerializable(typeof(TunerToggleRequest))]
[JsonSerializable(typeof(TunerLnbPowerRequest))]
[JsonSerializable(typeof(DetectedDeviceDto))]
[JsonSerializable(typeof(TunerHardwareDto))]
[JsonSerializable(typeof(CardReaderDto))]
[JsonSerializable(typeof(DriverRestartDto))]
[JsonSerializable(typeof(ExtendSessionRequest))]
[JsonSerializable(typeof(RecordingProgressDto))]
[JsonSerializable(typeof(RecordingSessionDto))]
[JsonSerializable(typeof(RecordingErasedDto))]
[JsonSerializable(typeof(StrayFileErasureRequest))]
[JsonSerializable(typeof(StrayFileErasedDto))]
[JsonSerializable(typeof(ConditionalAccessCardDto))]
[JsonSerializable(typeof(StorageRootDto))]
[JsonSerializable(typeof(IReadOnlyList<StorageRootDto>))]
[JsonSerializable(typeof(StorageDiskDto))]
[JsonSerializable(typeof(IReadOnlyList<StorageDiskDto>))]
[JsonSerializable(typeof(PrepareDiskRequest))]
[JsonSerializable(typeof(RecordingMoveRequest))]
[JsonSerializable(typeof(RecordingMoveDto))]
[JsonSerializable(typeof(IReadOnlyList<RecordingMoveDto>))]
[JsonSerializable(typeof(IReadOnlyList<RecordingSessionDto>))]
[JsonSerializable(typeof(IReadOnlyList<TunerConfigEntry>))]
[JsonSerializable(typeof(IReadOnlyList<DetectedDeviceDto>))]
[JsonSerializable(typeof(DiagnosticSnapshot))]
[JsonSerializable(typeof(DriverProblem))]
[JsonSerializable(typeof(IReadOnlyList<SessionSnapshot>))]
[JsonSerializable(typeof(IReadOnlyList<TunerSnapshot>))]
[JsonSerializable(typeof(IReadOnlyList<DiagnosticSnapshot>))]
[JsonSerializable(typeof(SessionPurpose))]
[JsonSerializable(typeof(TuneSystem))]
[JsonSerializable(typeof(SignalLock))]
[JsonSerializable(typeof(TunerHealthLevel))]
[JsonSerializable(typeof(DeviceDetection))]
[JsonSerializable(typeof(TunerBus))]
[JsonSerializable(typeof(CardReaderUse))]
[JsonSerializable(typeof(CardState))]
[JsonSerializable(typeof(CardProblem))]
[JsonSerializable(typeof(TunerFaultKind))]
[JsonSerializable(typeof(TunerDegradedKind))]
[JsonSerializable(typeof(TunerKind))]
[JsonSerializable(typeof(TunerState))]
[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(SessionStopReason))]
[JsonSerializable(typeof(DiagnosticReason))]
[JsonSerializable(typeof(DriverLogsDto))]
[JsonSerializable(typeof(DriverLogLineDto))]
[JsonSerializable(typeof(DriverLogLevel))]
public sealed partial class DriverJsonContext : JsonSerializerContext;
