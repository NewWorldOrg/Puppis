using System.Text.Json;

namespace Puppis.Contracts.Tests;

public sealed class WireStabilityTests
{
    private static readonly DateTimeOffset Moment =
        new(2026, 8, 8, 21, 4, 0, TimeSpan.FromHours(9));

    private static readonly string[] HelloFields =
    [
        "protocolVersion",
        "instanceId",
        "capabilities",
        "draining",
    ];

    private static readonly string[] TuningRequestFields =
    [
        "kind",
        "physicalChannel",
        "serviceId",
    ];

    private static readonly string[] StartSessionRequestFields =
    [
        "sessionId",
        "purpose",
        "tuning",
        "deviceId",
        "outputRoot",
        "endsAt",
    ];

    private static readonly string[] SessionSnapshotFields =
    [
        "sessionId",
        "purpose",
        "state",
        "startedAt",
        "endsAt",
        "deviceId",
        "stopReason",
        "concluded",
        "instanceId",
        "outputRoot",
        "bytesRecorded",
        "faultCount",
        "droppedChunks",
        "viewerLosses",
        "firstFault",
        "failureCause",
        "counters",
    ];

    private static readonly string[] SessionCountersFields =
    [
        "packets",
        "drops",
        "duplicates",
        "discontinuities",
        "transportErrors",
        "scrambledPackets",
        "provisionalPackets",
        "discardedBytes",
        "resyncs",
    ];

    private static readonly string[] TunerSnapshotFields =
    [
        "kind",
        "state",
        "sessionId",
        "detail",
        "deviceId",
    ];

    private static readonly string[] DiagnosticSnapshotFields =
    [
        "reason",
        "occurredAt",
        "deviceId",
        "sessionId",
        "detail",
    ];

    private static readonly string[] RecordingSessionFields =
    [
        "sessionId",
        "recordingId",
        "outputRoot",
        "startedAt",
        "endsAt",
        "bytesWritten",
        "ccDropped",
        "ccTotal",
        "ccMeasured",
        "scrambledPackets",
        "scrambleMeasured",
        "eovfCount",
    ];

    private static readonly string[] RecordingProgressFields =
    [
        "sessionId",
        "recordingId",
        "observedAt",
        "bytesWritten",
        "endsAt",
        "counters",
    ];

    private static readonly string[] StorageRootFields =
    [
        "name",
        "freeBytes",
        "totalBytes",
        "writable",
        "folder",
    ];

    private static readonly string[] EndpointsTheFrontendReaches =
    [
        "/health",
        "/tuners",
        "/sessions",
        "/diagnostics",
        "/events",
    ];

    [Fact]
    public void TheHelloKeepsItsFieldsAndTakesTheNewOnesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(new DriverHello(1, "b7f2c9", ["recording"])));

        Assert.Equal(HelloFields, fields.Take(HelloFields.Length));
        Assert.Equal(["version", "startedAt", "name"], fields.Skip(HelloFields.Length));
    }

    [Fact]
    public void AHelloFromADriverThatGivesNoVersionStillReads()
    {
        DriverHello? hello = DriverJson.Deserialize(
            """{"protocolVersion":1,"instanceId":"b7f2c9","capabilities":["recording"],"draining":false}""",
            DriverJson.Context.DriverHello
        );

        Assert.NotNull(hello);
        Assert.Null(hello.Version);
        Assert.Null(hello.StartedAt);
        Assert.Null(hello.Name);
    }

    [Fact]
    public void ATuningRequestKeepsExactlyTheFieldsItHad()
    {
        Assert.Equal(
            TuningRequestFields,
            FieldsOf(DriverJson.Serialize(new TuningRequest(TunerKind.Terrestrial, 55, 50001)))
        );
    }

    [Fact]
    public void ASessionRequestKeepsItsFieldsAndTakesTheNewOnesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(LegacyRequest));

        Assert.Equal(StartSessionRequestFields, fields.Take(StartSessionRequestFields.Length));
        Assert.Equal(["tune", "recordingId", "replacesSessionId"], fields.Skip(StartSessionRequestFields.Length));
    }

    [Fact]
    public void ASessionSnapshotKeepsItsFieldsAndTakesTheNewOneAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(LiveSession));

        Assert.Equal(SessionSnapshotFields, fields.Take(SessionSnapshotFields.Length));
        Assert.Equal(
            ["recordingId", "failureTitle", "appendedAfter", "firstWrittenAt"],
            fields.Skip(SessionSnapshotFields.Length));
    }

    [Fact]
    public void TheCountersKeepTheirFieldsAndTakeTheNewOnesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(SessionCounters.Nothing));

        Assert.Equal(SessionCountersFields, fields.Take(SessionCountersFields.Length));
        Assert.Equal(
            ["deviceOverflows", "lockLosses", "ccMeasured", "scrambleMeasured", "positions"],
            fields.Skip(SessionCountersFields.Length)
        );
    }

    [Fact]
    public void CountersFromADriverThatCountedNeitherOfTheNewOnesStillRead()
    {
        SessionCounters? counters = DriverJson.Deserialize(
            """{"packets":1000,"drops":7,"discardedBytes":188,"resyncs":2}""",
            DriverJson.Context.SessionCounters
        );

        Assert.NotNull(counters);
        Assert.Equal(1000, counters.Packets);
        Assert.Equal(0, counters.DeviceOverflows);
        Assert.Equal(0, counters.LockLosses);
    }

    [Fact]
    public void ATunerKeepsItsFieldsAndTakesTheNewSubtreesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(
            DriverJson.Serialize(new TunerSnapshot("adapter0", TunerKind.Terrestrial, TunerState.Idle))
        );

        Assert.Equal(TunerSnapshotFields, fields.Take(TunerSnapshotFields.Length));
        Assert.Equal(
            ["health", "signalQuality", "currentSession", "toggled", "machine", "hardware"],
            fields.Skip(TunerSnapshotFields.Length)
        );
    }

    [Fact]
    public void ADiagnosticKeepsExactlyTheFieldsItHad()
    {
        Assert.Equal(
            DiagnosticSnapshotFields,
            FieldsOf(
                DriverJson.Serialize(new DiagnosticSnapshot(DiagnosticReason.DiskSpaceLow, Moment))
            )
        );
    }

    [Fact]
    public void TheSubtreesATunerGainedAreExplicitNullsUntilADriverFillsThem()
    {
        string json = DriverJson.Serialize(
            new TunerSnapshot("adapter0", TunerKind.Terrestrial, TunerState.Idle)
        );

        Assert.Contains("\"health\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"signalQuality\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"currentSession\":null", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TheValuesOfASessionRequestAreUntouchedByTheNewField()
    {
        Assert.Equal(
            """{"sessionId":"rec-1","purpose":"recording","tuning":{"kind":"terrestrial","physicalChannel":55,"serviceId":50001},"deviceId":"adapter0","outputRoot":"primary","endsAt":"2026-08-08T21:04:00+09:00","tune":null,"recordingId":"k-90210","replacesSessionId":null}""",
            DriverJson.Serialize(LegacyRequest)
        );
    }

    [Fact]
    public void ARequestWrittenBeforeAnyOfThisStillValidatesTheSameWay()
    {
        StartSessionRequest? request = DriverJson.Deserialize(
            """{"sessionId":"rec-1","purpose":"recording","tuning":{"kind":"terrestrial","physicalChannel":55},"outputRoot":"primary","endsAt":"2026-08-08T22:04:00+09:00","recordingId":"k-90210"}""",
            DriverJson.Context.StartSessionRequest
        );

        Assert.NotNull(request);
        Assert.Null(request.Tune);
        Assert.Empty(request.Validate(Moment));
    }

    [Fact]
    public void ARequestWrittenBeforeAnyOfThisIsRefusedForTheSameReasons()
    {
        StartSessionRequest? request = DriverJson.Deserialize(
            """{"sessionId":"rec-1","purpose":"recording","tuning":{"kind":"terrestrial","physicalChannel":900},"recordingId":"k-90210"}""",
            DriverJson.Context.StartSessionRequest
        );

        Assert.NotNull(request);
        Assert.Equal(
            [
                "outputRoot: a recording names one of the output roots this driver declares.",
                "tuning.physicalChannel: expected 1 to 255, got 900.",
                "endsAt: a recording session has to carry its own end time.",
            ],
            request.Validate(Moment)
        );
    }

    [Fact]
    public void ARecordingViewKeepsItsFieldsAndTakesTheNewOneAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(new RecordingSessionDto()));

        Assert.Equal(RecordingSessionFields, fields.Take(RecordingSessionFields.Length));
        Assert.Equal(["positions"], fields.Skip(RecordingSessionFields.Length));
    }

    [Fact]
    public void WhereTheLossesWereKeepsExactlyTheFieldsItHad()
    {
        Assert.Equal(
            ["anchorPcr", "buckets", "reanchors"],
            FieldsOf(DriverJson.Serialize(new DropPositionsDto(900, [], [])))
        );
        Assert.Equal(
            ["second", "continuity", "scrambled"],
            FieldsOf(DriverJson.Serialize(new DropBucketDto(4, 7, 0)))
        );
        Assert.Equal(
            ["second", "before", "after"],
            FieldsOf(DriverJson.Serialize(new PcrReanchorDto(8, 123, 456)))
        );
    }

    [Fact]
    public void APositionThatNamesNoSecondsAtAllReadsAsNoneRatherThanAsNothing()
    {
        SessionCounters? counters = DriverJson.Deserialize(
            """{"packets":1000,"drops":7,"ccMeasured":true,"positions":{"anchorPcr":900}}""",
            DriverJson.Context.SessionCounters
        );

        Assert.NotNull(counters);
        Assert.NotNull(counters.Positions);
        Assert.Equal(900, counters.Positions.AnchorPcr);
        Assert.Empty(counters.Positions.Buckets);
        Assert.Empty(counters.Positions.Reanchors);
    }

    [Fact]
    public void APositionWhoseListsAreSpeltNullReadsAsNoneRatherThanAsNothing()
    {
        SessionCounters? counters = DriverJson.Deserialize(
            """{"ccMeasured":true,"positions":{"anchorPcr":900,"buckets":null,"reanchors":null}}""",
            DriverJson.Context.SessionCounters
        );

        Assert.NotNull(counters);
        Assert.NotNull(counters.Positions);
        Assert.Empty(counters.Positions.Buckets);
        Assert.Empty(counters.Positions.Reanchors);
    }

    [Fact]
    public void PositionsFromADriverThatLeftThemOutStillRead()
    {
        SessionCounters? counters = DriverJson.Deserialize(
            """{"packets":1000,"drops":7,"ccMeasured":true}""",
            DriverJson.Context.SessionCounters
        );

        Assert.NotNull(counters);
        Assert.True(counters.CcMeasured);
        Assert.Null(counters.Positions);
    }

    [Fact]
    public void AProgressNoteKeepsExactlyTheFieldsItHad()
    {
        Assert.Equal(
            RecordingProgressFields,
            FieldsOf(DriverJson.Serialize(new RecordingProgressDto()))
        );
    }

    [Fact]
    public void AnOutputRootKeepsExactlyTheFieldsItHad()
    {
        Assert.Equal(
            StorageRootFields,
            FieldsOf(DriverJson.Serialize(new StorageRootDto()))
        );
    }

    [Fact]
    public void AnExtensionCarriesNothingButTheTimeItMovesTo()
    {
        Assert.Equal(
            ["endsAt"],
            FieldsOf(DriverJson.Serialize(new ExtendSessionRequest { EndsAt = Moment }))
        );
    }

    [Fact]
    public void ARecordingRequestThatNamesNoRecordingIsRefused()
    {
        StartSessionRequest? request = DriverJson.Deserialize(
            """{"sessionId":"rec-1","purpose":"recording","tuning":{"kind":"terrestrial","physicalChannel":55},"outputRoot":"primary","endsAt":"2026-08-08T22:04:00+09:00"}""",
            DriverJson.Context.StartSessionRequest
        );

        Assert.NotNull(request);
        Assert.Equal(
            [
                "recordingId: a recording names the recording its file belongs to, so that the file can be found again without deriving a name from programme text.",
            ],
            request.Validate(Moment)
        );
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("k 90210")]
    [InlineData("sub/dir")]
    [InlineData("")]
    public void ARecordingIdOutsideTheShapeNeverReachesTheFileSystem(string recordingId)
    {
        StartSessionRequest request = LegacyRequest with { RecordingId = recordingId };

        Assert.Contains(
            request.Validate(Moment),
            problem => problem.StartsWith("recordingId:", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void ASessionThatWritesNoFileCarriesNoRecordingId()
    {
        StartSessionRequest request = new()
        {
            SessionId = SessionId.Parse("live-1"),
            Purpose = SessionPurpose.Live,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 55, 50001),
            RecordingId = "k-90210",
        };

        Assert.Contains(
            request.Validate(Moment),
            problem => problem.StartsWith("recordingId:", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void TheNamesTheFrontendAlreadyAsksForStillAnswer()
    {
        Assert.Equal(EndpointsTheFrontendReaches, DriverEndpoints.All.Take(5));
    }

    [Theory]
    [InlineData(SessionPurpose.Unspecified, 0)]
    [InlineData(SessionPurpose.Recording, 1)]
    [InlineData(SessionPurpose.Live, 2)]
    [InlineData(SessionPurpose.Survey, 3)]
    [InlineData(SessionPurpose.Scan, 4)]
    public void TheAgreedPurposesKeepTheirPlace(SessionPurpose purpose, int value)
    {
        Assert.Equal(value, (int)purpose);
    }

    [Fact]
    public void TheProjectionIntoTheOlderFieldIsWireSurfaceBecauseEachProcessCompilesItsOwnCopy()
    {
        Assert.Equal(
            new TuningRequest(TunerKind.Terrestrial, 55),
            TuneParams.Terrestrial(55).ToLegacyRequest()
        );
        Assert.Equal(
            new TuningRequest(TunerKind.Unspecified, 15),
            TuneParams.Bs(15, 50001).ToLegacyRequest()
        );
        Assert.Equal(
            new TuningRequest(TunerKind.Unspecified, 24),
            TuneParams.Cs110(24).ToLegacyRequest()
        );
    }

    [Fact]
    public void TheTypedTuneKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            ["system", "isdbT", "isdbSBs", "isdbSCs110"],
            FieldsOf(DriverJson.Serialize(TuneParams.Terrestrial(55)))
        );
        Assert.Equal(
            ["physicalChannel"],
            FieldsOf(DriverJson.Serialize(new IsdbTParams(55)))
        );
        Assert.Equal(
            ["bsChannel", "tsid"],
            FieldsOf(DriverJson.Serialize(new IsdbSBsParams(15, 50001)))
        );
        Assert.Equal(
            ["csChannel"],
            FieldsOf(DriverJson.Serialize(new IsdbSCs110Params(24)))
        );
    }

    [Fact]
    public void AQualityReadingKeepsItsFieldsAndTakesTheNewOnesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(SignalQualityDto.NotLocked(Moment)));

        Assert.Equal(
            ["lock", "cnrMilliDecibels", "postViterbiBitErrors", "measuredAt"],
            fields.Take(4)
        );
        Assert.Equal(
            ["lockReadAt", "notImplementedMetrics", "metricsOnAnotherScale"],
            fields.Skip(4));
        Assert.Equal(
            ["layer", "errorBits", "totalBits"],
            FieldsOf(DriverJson.Serialize(new LayerBitErrorCounts(0, 12, 1_000_000)))
        );
    }

    [Fact]
    public void ATunerHealthKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            [
                "level",
                "disablePending",
                "lnbPowered",
                "detail",
                "changedAt",
                "faultTitle",
                "faultKind",
                "faultDeclaredKind",
                "faultReceivableKinds",
                "degradedKind",
            ],
            FieldsOf(DriverJson.Serialize(new TunerHealthDto()))
        );
    }

    [Fact]
    public void ACurrentSessionKeepsItsFieldsAndTakesTheNewOnesAtTheEnd()
    {
        IReadOnlyList<string> fields = FieldsOf(DriverJson.Serialize(new CurrentSessionDto()));

        Assert.Equal(["sessionId", "purpose", "startedAt", "tune"], fields.Take(4));
        Assert.Equal(["endsAt"], fields.Skip(4));
    }

    [Fact]
    public void ALedgerEntryKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            ["deviceId", "disabled", "lnbPower", "kind"],
            FieldsOf(DriverJson.Serialize(new TunerConfigEntry { DeviceId = "adapter0" }))
        );
    }

    [Fact]
    public void ADetectedDeviceKeepsTheFieldsItWasGivenAndTakesTheNewOnesAtTheEnd()
    {
        Assert.Equal(
            ["deviceId", "detection", "kinds", "detail", "machine", "hardware"],
            FieldsOf(DriverJson.Serialize(new DetectedDeviceDto { DeviceId = "adapter0" }))
        );
    }

    [Theory]
    [InlineData(TunerState.Idle, 1)]
    [InlineData(TunerState.Busy, 2)]
    [InlineData(TunerState.Disabled, 3)]
    [InlineData(TunerState.Faulted, 4)]
    public void TheAgreedTunerStatesKeepTheirPlace(TunerState state, int value)
    {
        Assert.Equal(value, (int)state);
    }

    [Fact]
    public void TheStateATunerGainedTookTheNextNumberRatherThanOneOfTheAgreedOnes()
    {
        Assert.Equal(5, (int)TunerState.Draining);
    }

    [Fact]
    public void ALedgerAnswerKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            ["tuners", "loadedHash", "savedHash"],
            FieldsOf(DriverJson.Serialize(new TunerLedgerDto()))
        );
    }

    [Fact]
    public void AToggleKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            ["disabled"],
            FieldsOf(DriverJson.Serialize(new TunerToggleRequest { Disabled = true }))
        );
    }

    [Fact]
    public void TheLedgerPathsTakeTheirPlaceAfterTheOnesThatWereAlreadyAnswered()
    {
        Assert.Equal(
            ["/devices/detected", "/tuners/ledger"],
            DriverEndpoints.All.Skip(EndpointsTheFrontendReaches.Length).Take(2)
        );
    }

    [Fact]
    public void AskingTheDriverToRestartTakesItsPlaceAfterEverythingThatCameBefore()
    {
        Assert.Equal("/restart", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 2]);
    }

    [Fact]
    public void AskingWhatRoomIsLeftTakesItsPlaceAfterEverythingThatCameBefore()
    {
        Assert.Equal("/storage", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 3]);
    }

    [Fact]
    public void AskingForARecordingToGoTakesItsPlaceAfterEverythingThatCameBefore()
    {
        Assert.Equal("/recordings", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 4]);
    }

    [Fact]
    public void AskingForAFileNobodyOwnsToGoTakesItsPlaceAfterEverythingThatCameBefore()
    {
        Assert.Equal("/stray-files", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 5]);
    }

    [Fact]
    public void AskingWhichCardAnsweredTakesItsPlaceAfterEverythingThatCameBefore()
    {
        Assert.Equal("/conditional-access-card", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 6]);
    }

    [Fact]
    public void AskingAfterTheReaderTakesItsPlaceAfterAskingWhichCardAnswered()
    {
        Assert.Equal("/card-reader", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 7]);
    }

    [Fact]
    public void AskingForTheDriversLinesTakesItsPlaceAfterAskingAfterTheReader()
    {
        Assert.Equal("/logs", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 8]);
    }

    [Fact]
    public void AskingAboutTheDisksTakesItsPlaceAfterAskingForTheDriversLines()
    {
        Assert.Equal("/disks", DriverEndpoints.All[EndpointsTheFrontendReaches.Length + 9]);
    }

    [Fact]
    public void AskingForARecordingToMoveTakesItsPlaceAfterAskingAboutTheDisks()
    {
        Assert.Equal("/moves", DriverEndpoints.All[^1]);
        Assert.Equal(EndpointsTheFrontendReaches.Length + 11, DriverEndpoints.All.Count);
    }

    [Fact]
    public void TheCardCarriesItsCaSystemAndItsCardIdAndWritesNeitherOutAsText()
    {
        ConditionalAccessCardDto card = new() { CaSystemId = 5, CardId = "0A0B0C0D0E0F" };

        Assert.Equal(["caSystemId", "cardId"], FieldsOf(DriverJson.Serialize(card)));
        Assert.Equal("a card of CA system 0x0005", card.ToString());
    }

    [Fact]
    public void AskingForAFileNobodyOwnsToGoCarriesExactlyWhatTheCheckKept()
    {
        Assert.Equal(
            ["outputRoot", "path", "sizeBytes", "lastWrittenAt"],
            FieldsOf(DriverJson.Serialize(new StrayFileErasureRequest()))
        );
        Assert.Equal(
            ["outputRoot", "path", "fileRemoved"],
            FieldsOf(DriverJson.Serialize(new StrayFileErasedDto()))
        );
    }

    [Fact]
    public void AnErasureKeepsExactlyTheFieldsItWasGiven()
    {
        Assert.Equal(
            ["recordingId", "fileRemoved"],
            FieldsOf(DriverJson.Serialize(new RecordingErasedDto()))
        );
    }

    private static StartSessionRequest LegacyRequest =>
        new()
        {
            SessionId = SessionId.Parse("rec-1"),
            Purpose = SessionPurpose.Recording,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 55, 50001),
            DeviceId = "adapter0",
            OutputRoot = "primary",
            EndsAt = Moment,
            RecordingId = "k-90210",
        };

    private static SessionSnapshot LiveSession =>
        new(SessionId.Parse("s-1"), SessionPurpose.Live, "adapter1", SessionState.Active, Moment);

    private static IReadOnlyList<string> FieldsOf(string json)
    {
        using var document = JsonDocument.Parse(json);

        return [.. document.RootElement.EnumerateObject().Select(property => property.Name)];
    }
}
