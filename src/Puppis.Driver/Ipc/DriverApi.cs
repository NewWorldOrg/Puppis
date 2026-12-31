using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.CardLending;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Diagnostics;
using Puppis.Driver.Disks;
using Puppis.Driver.Events;
using Puppis.Driver.Logs;
using Puppis.Driver.Reception;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Ipc;

public static class DriverApi
{
    public static void Map(WebApplication app)
    {
        DriverConfiguration configuration = app.Services.GetRequiredService<DriverConfiguration>();
        TunerSessionManager manager = app.Services.GetRequiredService<TunerSessionManager>();
        DriverHello hello = app.Services.GetRequiredService<DriverHello>();
        IDescramblerFactory cards = app.Services.GetRequiredService<IDescramblerFactory>();
        DriverEventHub hub = app.Services.GetRequiredService<DriverEventHub>();
        DiagnosticsStore diagnosticsStore = app.Services.GetRequiredService<DiagnosticsStore>();
        ITunerDetector detector = app.Services.GetRequiredService<ITunerDetector>();
        TunerHardwareBook hardware = app.Services.GetRequiredService<TunerHardwareBook>();

        RequestDelegate health = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                hello with
                {
                    Draining = manager.IsDraining,
                    Capabilities = DriverGreeting.Unscrambling(cards.Unscrambles),
                },
                DriverJson.Context.DriverHello
            );

        RequestDelegate tuners = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                SessionViews.Tuners(configuration, manager, hardware),
                DriverJson.Context.IReadOnlyListTunerSnapshot
            );

        RequestDelegate detected = context =>
        {
            IReadOnlyList<TunerDetection> found = detector.Detect();
            hardware.Remember(found);

            return Write(
                context,
                StatusCodes.Status200OK,
                DeviceViews.Detected(found, hardware),
                DriverJson.Context.IReadOnlyListDetectedDeviceDto
            );
        };

        TunerLedgerStore ledger = app.Services.GetRequiredService<TunerLedgerStore>();

        RequestDelegate showLedger = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                ledger.View(),
                DriverJson.Context.TunerLedgerDto
            );

        RequestDelegate saveLedger = context => SaveLedgerAsync(context, ledger, detector);

        RequestDelegate toggleTuner = context =>
            ToggleTunerAsync(context, configuration, manager, hardware);

        RequestDelegate switchLnbPower = context => SwitchLnbPowerAsync(context, ledger);

        RequestDelegate sessions = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                SessionViews.All(manager, hello),
                DriverJson.Context.IReadOnlyListSessionSnapshot
            );

        RequestDelegate session = context => ShowSessionAsync(context, manager, hello);

        RequestDelegate startSession = context => StartSessionAsync(context, manager, hello);

        RequestDelegate stopSession = context => StopSessionAsync(context, manager, hub, hello);

        RequestDelegate extendSession = context => ExtendSessionAsync(context, manager, hello);

        DriverLifecycle lifecycle = app.Services.GetRequiredService<DriverLifecycle>();

        ILogger streams = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SessionStreamHandler));

        RequestDelegate stream = context =>
            SessionStreamHandler.Invoke(
                context,
                manager,
                streamsDetaching: lifecycle.StreamsDetaching,
                logger: streams
            );

        IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        TimeProvider clock = app.Services.GetRequiredService<TimeProvider>();
        DriverStopRequest stopRequest = app.Services.GetRequiredService<DriverStopRequest>();

        ILogger restarts = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DriverApi));

        RequestDelegate restart = context =>
            RestartAsync(context, manager, hello, lifetime, clock, stopRequest, restarts);

        RecordingEraser recordingEraser = app.Services.GetRequiredService<RecordingEraser>();

        RequestDelegate eraseRecording = context => EraseRecordingAsync(context, recordingEraser);

        StrayFileEraser strayFileEraser = app.Services.GetRequiredService<StrayFileEraser>();

        RequestDelegate eraseStrayFile = context => EraseStrayFileAsync(context, strayFileEraser);

        ILogger eventListeners = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DriverEventStream));

        RequestDelegate events = context => DriverEventStream.Invoke(context, hub, logger: eventListeners);

        RecordingDisks disks = app.Services.GetRequiredService<RecordingDisks>();

        RequestDelegate storage = async context =>
            await Write(
                context,
                StatusCodes.Status200OK,
                await disks.StorageAsync(context.RequestAborted),
                DriverJson.Context.IReadOnlyListStorageRootDto
            );

        RequestDelegate listDisks = async context =>
            await Write(
                context,
                StatusCodes.Status200OK,
                await disks.DisksAsync(context.RequestAborted),
                DriverJson.Context.IReadOnlyListStorageDiskDto
            );

        RequestDelegate prepareDisk = context => PrepareDiskAsync(context, disks);

        RecordingMover mover = app.Services.GetRequiredService<RecordingMover>();

        RequestDelegate listMoves = context =>
            Write(context, StatusCodes.Status200OK, mover.Moves, DriverJson.Context.IReadOnlyListRecordingMoveDto);

        RequestDelegate stopMove = context => StopMoveAsync(context, mover);

        RequestDelegate beginMove = context => BeginMoveAsync(context, mover);

        RequestDelegate eraseMoveSource = context => EraseMoveSourceAsync(context, mover);

        RequestDelegate card = context => ShowCardAsync(context, cards);

        CardLender? lender = app.Services.GetService<CardLendingServer>()?.Lender;

        RequestDelegate cardReader = context =>
        {
            context.Response.Headers.CacheControl = "no-store";

            return Write(
                context,
                StatusCodes.Status200OK,
                CardReaders.Inspect(cards, configuration, lender, clock),
                DriverJson.Context.CardReaderDto
            );
        };

        RequestDelegate diagnostics = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                diagnosticsStore.Snapshot(),
                DriverJson.Context.IReadOnlyListDiagnosticSnapshot
            );

        ReceptionBook receptionBook = app.Services.GetRequiredService<ReceptionBook>();

        RequestDelegate reception = context =>
            Write(
                context,
                StatusCodes.Status200OK,
                ReceptionViews.Of(configuration, receptionBook),
                ReceptionJsonContext.Default.ReceptionView
            );

        DriverLogBook book = app.Services.GetRequiredService<DriverLogBook>();

        RequestDelegate logs = context => DriverLogsApi.ShowAsync(context, book);

        app.MapGet(DriverEndpoints.Health, health);
        app.MapGet(ReceptionViews.Path, reception);
        app.MapGet(DriverEndpoints.Diagnostics, diagnostics);
        app.MapGet(DriverEndpoints.Tuners, tuners);
        app.MapPut(DriverEndpoints.Tuners, saveLedger);
        app.MapGet(DriverEndpoints.TunerLedger, showLedger);
        app.MapPatch($"{DriverEndpoints.Tuners}/{{id}}", toggleTuner);
        app.MapPut($"{DriverEndpoints.Tuners}/{{id}}/{DriverEndpoints.LnbPower}", switchLnbPower);
        app.MapGet(DriverEndpoints.DevicesDetected, detected);
        app.MapGet(DriverEndpoints.Sessions, sessions);
        app.MapPost(DriverEndpoints.Sessions, startSession);
        app.MapGet($"{DriverEndpoints.Sessions}/{{id}}", session);
        app.MapPatch($"{DriverEndpoints.Sessions}/{{id}}", extendSession);
        app.MapDelete($"{DriverEndpoints.Sessions}/{{id}}", stopSession);
        app.MapGet($"{DriverEndpoints.Sessions}/{{id}}/stream", stream);
        app.MapGet(DriverEndpoints.Storage, storage);
        app.MapGet(DriverEndpoints.Disks, listDisks);
        app.MapPost(DriverEndpoints.Disks, prepareDisk);
        app.MapGet(DriverEndpoints.Moves, listMoves);
        app.MapPost(DriverEndpoints.Moves, beginMove);
        app.MapDelete(DriverEndpoints.Moves, stopMove);
        app.MapDelete(
            $"{DriverEndpoints.Moves}/{{recordingId}}/{DriverEndpoints.MoveSourceSegment}",
            eraseMoveSource
        );
        app.MapGet(DriverEndpoints.Events, events);
        app.MapDelete($"{DriverEndpoints.Recordings}/{{id}}", eraseRecording);
        app.MapPost(DriverEndpoints.StrayFiles, eraseStrayFile);
        app.MapPost(DriverEndpoints.Restart, restart);
        app.MapGet(DriverEndpoints.ConditionalAccessCard, card);
        app.MapGet(DriverEndpoints.CardReader, cardReader);
        app.MapGet(DriverEndpoints.Logs, logs);
    }

    public const string NoCardTitle = "No card has answered";

    private static Task ShowCardAsync(HttpContext context, IDescramblerFactory cards)
    {
        if (cards.CardInHand is not { } identity)
        {
            return Problem(
                context,
                StatusCodes.Status404NotFound,
                NoCardTitle,
                cards.Unscrambles
                    ? "No card has answered this driver's reader since it started."
                    : "This driver does not ask a card for anything."
            );
        }

        context.Response.Headers.CacheControl = "no-store";

        return Write(
            context,
            StatusCodes.Status200OK,
            new ConditionalAccessCardDto { CaSystemId = identity.CaSystemId, CardId = identity.CardId },
            DriverJson.Context.ConditionalAccessCardDto
        );
    }

    internal static Task Write<T>(
        HttpContext context,
        int status,
        T value,
        JsonTypeInfo<T> typeInfo
    )
    {
        context.Response.StatusCode = status;

        return context.Response.WriteAsJsonAsync(
            value,
            typeInfo,
            contentType: null,
            cancellationToken: context.RequestAborted
        );
    }

    internal static Task Problem(HttpContext context, int status, string title, string detail) =>
        Write(
            context,
            status,
            new DriverProblem(title, [detail]),
            DriverJson.Context.DriverProblem
        );

    private static async Task StartSessionAsync(
        HttpContext context,
        TunerSessionManager manager,
        DriverHello hello
    )
    {
        StartSessionRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.StartSessionRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        if (request is null)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                "The body was empty; a session carries its own parameters."
            );

            return;
        }

        SessionStart start;

        try
        {
            start = await manager.BeginAsync(request, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        if (!start.TryGetSession(out TunerSession? session))
        {
            (int status, string? title) = Outcome(start.Refusal);

            await Problem(context, status, title, start.Detail);

            return;
        }

        context.Response.Headers.Location = DriverEndpoints.Session(session.SessionId);

        await Write(
            context,
            StatusCodes.Status201Created,
            SessionViews.Of(session, hello),
            DriverJson.Context.SessionSnapshot
        );
    }

    private static async Task SaveLedgerAsync(
        HttpContext context,
        TunerLedgerStore ledger,
        ITunerDetector detector
    )
    {
        IReadOnlyList<TunerConfigEntry>? requested;

        try
        {
            requested = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.IReadOnlyListTunerConfigEntry,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        if (requested is null)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                "The body was empty; a ledger names every tuner it wants kept."
            );

            return;
        }

        string? expectedSavedHash = context.Request.Headers[DriverEndpoints.LedgerRevisionHeader].ToString() is { Length: > 0 } read
            ? read
            : null;

        LedgerRevision revision = ledger.Save(requested, detector.Detect(), expectedSavedHash);

        if (revision.Refusal is not LedgerRefusal.None)
        {
            (int status, string? title) = Outcome(revision.Refusal);

            await Problem(context, status, title, revision.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            ledger.View(),
            DriverJson.Context.TunerLedgerDto
        );
    }

    private static async Task SwitchLnbPowerAsync(HttpContext context, TunerLedgerStore ledger)
    {
        string deviceId = context.Request.RouteValues["id"] as string ?? string.Empty;

        if (new TunerConfigEntry { DeviceId = deviceId }.Validate() is { Count: > 0 } malformed)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badDeviceId",
                string.Join(" ", malformed)
            );

            return;
        }

        TunerLnbPowerRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.TunerLnbPowerRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        IReadOnlyList<string> problems = request?.Validate() ?? ["lnbPower: the body was empty."];

        if (problems.Count > 0)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "rejected",
                string.Join(" ", problems)
            );

            return;
        }

        LedgerRevision revision = ledger.SwitchLnbPower(deviceId, request!.LnbPower!.Value);

        if (revision.Refusal is not LedgerRefusal.None)
        {
            (int status, string? title) = Outcome(revision.Refusal);

            await Problem(context, status, title, revision.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            ledger.View(),
            DriverJson.Context.TunerLedgerDto
        );
    }

    private static async Task ToggleTunerAsync(
        HttpContext context,
        DriverConfiguration configuration,
        TunerSessionManager manager,
        TunerHardwareBook hardware
    )
    {
        string deviceId = context.Request.RouteValues["id"] as string ?? string.Empty;

        if (new TunerConfigEntry { DeviceId = deviceId }.Validate() is { Count: > 0 } malformed)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badDeviceId",
                string.Join(" ", malformed)
            );

            return;
        }

        TunerToggleRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.TunerToggleRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        IReadOnlyList<string> problems = request?.Validate() ?? ["disabled: the body was empty."];

        if (problems.Count > 0)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "rejected",
                string.Join(" ", problems)
            );

            return;
        }

        if (!manager.Turn(deviceId, request!.Disabled!.Value))
        {
            await NoSuchTuner(context, deviceId);

            return;
        }

        IReadOnlyList<TunerSnapshot> tuners = SessionViews.Tuners(configuration, manager, hardware);

        await Write(
            context,
            StatusCodes.Status200OK,
            tuners.First(tuner => string.Equals(tuner.DeviceId, deviceId, StringComparison.Ordinal)),
            DriverJson.Context.TunerSnapshot
        );
    }

    private static async Task RestartAsync(
        HttpContext context,
        TunerSessionManager manager,
        DriverHello hello,
        IHostApplicationLifetime lifetime,
        TimeProvider clock,
        DriverStopRequest stopRequest,
        ILogger logger
    )
    {
        if (!manager.TryEnterDrainingUnlessRecording(out IReadOnlyList<TunerSession>? recordings))
        {
            await Problem(
                context,
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.RecordingInProgress,
                Holding(recordings)
            );

            return;
        }

        try
        {
            await Write(
                context,
                StatusCodes.Status202Accepted,
                new DriverRestartDto
                {
                    InstanceId = hello.InstanceId,
                    AcceptedAt = clock.GetUtcNow(),
                    BudgetSeconds = (int)manager.HardStopBudget.TotalSeconds,
                },
                DriverJson.Context.DriverRestartDto
            );
        }
        finally
        {
            StopForTheRestart(lifetime, stopRequest, logger);
        }
    }

    private static void StopForTheRestart(
        IHostApplicationLifetime lifetime,
        DriverStopRequest stopRequest,
        ILogger logger
    )
    {
        try
        {
            logger.LogInformation("A restart was asked for over the API; the driver stops now.");
        }
        finally
        {
            stopRequest.Record(DriverStopRequest.RestartOverTheApi);
            lifetime.StopApplication();
        }
    }

    private static string Holding(IReadOnlyList<TunerSession> recordings)
    {
        string names = string.Join(", ", recordings.Select(session => session.SessionId.Value));
        DateTimeOffset last = recordings.Max(session => session.EndsAt);

        return $"{recordings.Count} recording(s) are running ({names}); the driver is not restarted until the last one ends at {last:O}.";
    }

    private static Task NoSuchTuner(HttpContext context, string deviceId) =>
        Problem(
            context,
            StatusCodes.Status404NotFound,
            "noSuchTuner",
            $"This driver holds no tuner called '{deviceId}'."
        );

    private static async Task ShowSessionAsync(
        HttpContext context,
        TunerSessionManager manager,
        DriverHello hello
    )
    {
        if (!SessionId.TryParse(context.Request.RouteValues["id"] as string, out SessionId sessionId))
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badSessionId",
                $"A session id is 1 to {SessionId.MaxLength} characters of A-Z, a-z, 0-9 or '-'."
            );

            return;
        }

        if (!manager.TryGet(sessionId, out TunerSession? session))
        {
            await Problem(
                context,
                StatusCodes.Status404NotFound,
                "noSuchSession",
                $"This driver holds no session called '{sessionId}'."
            );

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            SessionViews.Of(session, hello),
            DriverJson.Context.SessionSnapshot
        );
    }

    private static async Task ExtendSessionAsync(
        HttpContext context,
        TunerSessionManager manager,
        DriverHello hello
    )
    {
        if (!SessionId.TryParse(context.Request.RouteValues["id"] as string, out SessionId sessionId))
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badSessionId",
                $"A session id is 1 to {SessionId.MaxLength} characters of A-Z, a-z, 0-9 or '-'."
            );

            return;
        }

        ExtendSessionRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.ExtendSessionRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        if (request is null)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                "The body was empty; an extension names the time the session now runs to."
            );

            return;
        }

        SessionExtension extension = manager.Extend(sessionId, request);

        if (!extension.TryGetSession(out TunerSession? session))
        {
            (int status, string title) = Outcome(extension.Outcome);

            await Problem(context, status, title, extension.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            SessionViews.Of(session, hello),
            DriverJson.Context.SessionSnapshot
        );
    }

    private static (int Status, string Title) Outcome(SessionExtendOutcome outcome) =>
        outcome switch
        {
            SessionExtendOutcome.NoSuchSession => (
                StatusCodes.Status404NotFound,
                "noSuchSession"
            ),
            SessionExtendOutcome.AlreadyEnded => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.SessionEnded
            ),
            SessionExtendOutcome.NotARecording => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.NotARecording
            ),
            _ => (StatusCodes.Status400BadRequest, SessionRefusalTitles.NotAnExtension),
        };

    private static async Task StopSessionAsync(
        HttpContext context,
        TunerSessionManager manager,
        DriverEventHub hub,
        DriverHello hello
    )
    {
        if (!SessionId.TryParse(context.Request.RouteValues["id"] as string, out SessionId sessionId))
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badSessionId",
                $"A session id is 1 to {SessionId.MaxLength} characters of A-Z, a-z, 0-9 or '-'."
            );

            return;
        }

        if (string.IsNullOrWhiteSpace(context.Request.Query["reason"]))
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "reasonRequired",
                "Say why this session is being stopped: DELETE /sessions/{id}?reason=..."
            );

            return;
        }

        SessionStopOutcome outcome = await manager.StopAsync(sessionId, context.Request.Query["reason"].ToString(), context.RequestAborted);

        if (outcome is not SessionStopOutcome.NoSuchSession)
        {
            hub.Signal(DriverEvents.SessionStopRequested);
        }

        if (outcome is SessionStopOutcome.NoSuchSession)
        {
            await Problem(
                context,
                StatusCodes.Status404NotFound,
                "noSuchSession",
                $"This driver holds no session called '{sessionId}'."
            );

            return;
        }

        int status = outcome is SessionStopOutcome.Stopping
            ? StatusCodes.Status202Accepted
            : StatusCodes.Status200OK;

        if (!manager.TryGet(sessionId, out TunerSession? session))
        {
            context.Response.StatusCode = status;

            return;
        }

        await Write(
            context,
            status,
            SessionViews.Of(session, hello),
            DriverJson.Context.SessionSnapshot
        );
    }

    private static async Task EraseRecordingAsync(HttpContext context, RecordingEraser eraser)
    {
        string recordingId = context.Request.RouteValues["id"] as string ?? string.Empty;
        string outputRoot = context.Request.Query[DriverEndpoints.OutputRootQuery].ToString();

        FileErasure erasure = eraser.Erase(recordingId, outputRoot);

        if (erasure.Refusal is not ErasureRefusal.None)
        {
            (int status, string title) = Outcome(erasure.Refusal);

            await Problem(context, status, title, erasure.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            new RecordingErasedDto
            {
                RecordingId = recordingId,
                FileRemoved = erasure.FileRemoved,
            },
            DriverJson.Context.RecordingErasedDto
        );
    }

    private static async Task PrepareDiskAsync(HttpContext context, RecordingDisks disks)
    {
        PrepareDiskRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.PrepareDiskRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        DiskPreparation prepared = await disks.PrepareAsync(request?.Folder, context.RequestAborted);

        if (prepared.Disk is { } disk && prepared.Refusal is DiskPreparationRefusal.None)
        {
            await Write(context, StatusCodes.Status200OK, disk, DriverJson.Context.StorageDiskDto);

            return;
        }

        (int status, string title) = prepared.Refusal switch
        {
            DiskPreparationRefusal.UnknownDisk => (StatusCodes.Status404NotFound, DiskRefusalTitles.UnknownDisk),
            DiskPreparationRefusal.NotUsable => (StatusCodes.Status409Conflict, DiskRefusalTitles.DiskNotUsable),
            _ => (StatusCodes.Status503ServiceUnavailable, DiskRefusalTitles.DiskNotWritable),
        };

        await Problem(context, status, title, prepared.Detail);
    }

    private static async Task BeginMoveAsync(HttpContext context, RecordingMover mover)
    {
        RecordingMoveRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.RecordingMoveRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        MoveAnswer answer = await mover.BeginAsync(request, context.RequestAborted);

        if (answer.Move is { } move && answer.Refusal is MoveRefusal.None)
        {
            await Write(context, StatusCodes.Status202Accepted, move, DriverJson.Context.RecordingMoveDto);

            return;
        }

        (int status, string title) = Outcome(answer.Refusal);

        await Problem(context, status, title, answer.Detail);
    }

    private static async Task StopMoveAsync(HttpContext context, RecordingMover mover)
    {
        MoveStop stop = await mover.StopTheCopyAsync(context.RequestAborted);

        if (stop.Refusal is not MoveRefusal.None)
        {
            (int status, string title) = Outcome(stop.Refusal);

            await Problem(context, status, title, stop.Detail);

            return;
        }

        await Write(context, StatusCodes.Status200OK, stop.Moves, DriverJson.Context.IReadOnlyListRecordingMoveDto);
    }

    private static async Task EraseMoveSourceAsync(HttpContext context, RecordingMover mover)
    {
        string recordingId = context.Request.RouteValues["recordingId"] as string ?? string.Empty;
        string? from = context.Request.Query[DriverEndpoints.FromQuery];
        string? to = context.Request.Query[DriverEndpoints.ToQuery];

        SourceErasure erasure = mover.EraseSource(recordingId, from, to);

        if (erasure.Refusal is not MoveRefusal.None)
        {
            (int status, string title) = Outcome(erasure.Refusal);

            await Problem(context, status, title, erasure.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            new RecordingErasedDto
            {
                RecordingId = recordingId,
                FileRemoved = erasure.FileRemoved,
            },
            DriverJson.Context.RecordingErasedDto
        );
    }

    private static (int Status, string Title) Outcome(MoveRefusal refusal) =>
        refusal switch
        {
            MoveRefusal.UnknownOutputRoot => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.UnknownOutputRoot
            ),
            MoveRefusal.RootOutOfReach => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.OutputUnavailable
            ),
            MoveRefusal.BeingWritten => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.RecordingInProgress
            ),
            MoveRefusal.FileLeftBehind => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.FileLeftBehind
            ),
            MoveRefusal.MoveUnderWay => (StatusCodes.Status409Conflict, MoveProblems.MoveUnderWay),
            MoveRefusal.DiskIsRecording => (StatusCodes.Status409Conflict, MoveProblems.DiskIsRecording),
            MoveRefusal.SourceMissing => (StatusCodes.Status404NotFound, MoveProblems.SourceMissing),
            MoveRefusal.NoRoomLeft => (StatusCodes.Status409Conflict, MoveProblems.NoRoomLeft),
            MoveRefusal.TargetHoldsAnotherFile => (
                StatusCodes.Status409Conflict,
                MoveProblems.TargetHoldsAnotherFile
            ),
            MoveRefusal.TargetNotInPlace => (StatusCodes.Status409Conflict, MoveProblems.TargetNotInPlace),
            _ => (StatusCodes.Status400BadRequest, SessionRefusalTitles.Rejected),
        };

    private static async Task EraseStrayFileAsync(HttpContext context, StrayFileEraser eraser)
    {
        StrayFileErasureRequest? request;

        try
        {
            request = await context.Request.ReadFromJsonAsync(
                DriverJson.Context.StrayFileErasureRequest,
                context.RequestAborted
            );
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await Problem(
                context,
                StatusCodes.Status400BadRequest,
                "malformedRequest",
                $"The body is not the JSON this driver reads: {error.Message}"
            );

            return;
        }

        FileErasure erasure = eraser.Erase(request);

        if (erasure.Refusal is not ErasureRefusal.None)
        {
            (int status, string title) = Outcome(erasure.Refusal);

            await Problem(context, status, title, erasure.Detail);

            return;
        }

        await Write(
            context,
            StatusCodes.Status200OK,
            new StrayFileErasedDto
            {
                OutputRoot = request!.OutputRoot,
                Path = request.Path,
                FileRemoved = erasure.FileRemoved,
            },
            DriverJson.Context.StrayFileErasedDto
        );
    }

    private static (int Status, string Title) Outcome(ErasureRefusal refusal) =>
        refusal switch
        {
            ErasureRefusal.NotUnderTheRoot => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.Rejected
            ),
            ErasureRefusal.FileChanged => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.StrayFileChanged
            ),
            ErasureRefusal.NotARecording => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.Rejected
            ),
            ErasureRefusal.MarksTheDisk => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.Rejected
            ),
            ErasureRefusal.UnknownOutputRoot => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.UnknownOutputRoot
            ),
            ErasureRefusal.BeingWritten => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.RecordingInProgress
            ),
            ErasureRefusal.RootOutOfReach => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.OutputUnavailable
            ),
            ErasureRefusal.FileLeftBehind => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.FileLeftBehind
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(refusal),
                refusal,
                "An erasure that refused names which refusal it was."
            ),
        };

    private static (int Status, string Title) Outcome(LedgerRefusal refusal) =>
        refusal switch
        {
            LedgerRefusal.Empty => (StatusCodes.Status400BadRequest, "emptyLedger"),
            LedgerRefusal.Malformed => (StatusCodes.Status400BadRequest, "rejected"),
            LedgerRefusal.UnknownDevice => (
                StatusCodes.Status400BadRequest,
                "unknownDevice"
            ),
            LedgerRefusal.UndeterminedKind => (
                StatusCodes.Status409Conflict,
                "undeterminedKind"
            ),
            LedgerRefusal.Stale => (StatusCodes.Status409Conflict, "ledgerChanged"),
            LedgerRefusal.NotInLedger => (StatusCodes.Status404NotFound, "noSuchTuner"),
            _ => (StatusCodes.Status503ServiceUnavailable, "ledgerUnwritable"),
        };

    private static (int Status, string Title) Outcome(SessionRefusal refusal) =>
        refusal switch
        {
            SessionRefusal.Rejected => (StatusCodes.Status400BadRequest, SessionRefusalTitles.Rejected),
            SessionRefusal.UnknownDevice => (StatusCodes.Status400BadRequest, SessionRefusalTitles.UnknownDevice),
            SessionRefusal.WrongDeviceKind => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.WrongDeviceKind
            ),
            SessionRefusal.NoDeviceOfThatKind => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.NoDeviceOfThatKind
            ),
            SessionRefusal.UnknownOutputRoot => (
                StatusCodes.Status400BadRequest,
                SessionRefusalTitles.UnknownOutputRoot
            ),
            SessionRefusal.DuplicateSession => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.DuplicateSession
            ),
            SessionRefusal.DisabledDevice => (StatusCodes.Status409Conflict, SessionRefusalTitles.DisabledDevice),
            SessionRefusal.FaultedDevice => (StatusCodes.Status409Conflict, SessionRefusalTitles.FaultedDevice),
            SessionRefusal.DeviceBusy => (StatusCodes.Status409Conflict, SessionRefusalTitles.DeviceBusy),
            SessionRefusal.NoDeviceFree => (StatusCodes.Status409Conflict, SessionRefusalTitles.NoDeviceFree),
            SessionRefusal.RecordingAlreadyExists => (
                StatusCodes.Status409Conflict,
                SessionRefusalTitles.RecordingAlreadyExists
            ),
            SessionRefusal.CapabilityMissing => (
                StatusCodes.Status501NotImplemented,
                SessionRefusalTitles.CapabilityMissing
            ),
            SessionRefusal.Draining => (StatusCodes.Status503ServiceUnavailable, SessionRefusalTitles.Draining),
            SessionRefusal.OutputUnavailable => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.OutputUnavailable
            ),
            SessionRefusal.DeviceUnavailable => (
                StatusCodes.Status503ServiceUnavailable,
                SessionRefusalTitles.DeviceUnavailable
            ),
            SessionRefusal.NoLock => (StatusCodes.Status409Conflict, SessionRefusalTitles.NoLock),
            SessionRefusal.NoData => (StatusCodes.Status409Conflict, SessionRefusalTitles.NoData),
            _ => (StatusCodes.Status503ServiceUnavailable, SessionRefusalTitles.Refused),
        };
}
