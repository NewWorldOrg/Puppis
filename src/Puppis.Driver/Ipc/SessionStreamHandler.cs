using System.Diagnostics;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Ipc;

public static class SessionStreamHandler
{
    public const string ContentType = "video/mp2t";

    public static readonly TimeSpan DefaultConclusionGrace = TimeSpan.FromSeconds(5);

    public static async Task Invoke(
        HttpContext context,
        TunerSessionManager manager,
        TimeSpan? conclusionGrace = null,
        CancellationToken streamsDetaching = default,
        ILogger? logger = null
    )
    {
        if (!SessionId.TryParse(context.Request.RouteValues["id"] as string, out SessionId sessionId))
        {
            await DriverApi.Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badSessionId",
                $"A session id is 1 to {SessionId.MaxLength} characters of A-Z, a-z, 0-9 or '-'."
            );

            return;
        }

        if (!TryReadKind(context, out SubscriberKind kind))
        {
            await DriverApi.Problem(
                context,
                StatusCodes.Status400BadRequest,
                "unknownSubscriber",
                $"'{DriverEndpoints.SubscriberQuery}' is '{DriverEndpoints.ViewerSubscriber}', '{DriverEndpoints.SurveySubscriber}' or '{DriverEndpoints.PiggybackSubscriber}'."
            );

            return;
        }

        if (!manager.TryGet(sessionId, out TunerSession? session))
        {
            await DriverApi.Problem(
                context,
                StatusCodes.Status404NotFound,
                "noSuchSession",
                $"This driver holds no session called '{sessionId}'."
            );

            return;
        }

        if (session.Concluded)
        {
            await DriverApi.Problem(
                context,
                StatusCodes.Status409Conflict,
                "sessionEnded",
                $"The session '{sessionId}' has ended ({SessionStopReasonConverter.WireName(session.StopReason)}); the driver keeps no stream to replay."
            );

            return;
        }

        if (!session.Broadcaster.TrySubscribe(kind, out SessionSubscription? subscription))
        {
            if (session.Broadcaster.IsClosed)
            {
                await DriverApi.Problem(
                    context,
                    StatusCodes.Status409Conflict,
                    "sessionEnded",
                    $"The session '{sessionId}' has ended; the driver keeps no stream to replay."
                );

                return;
            }

            await DriverApi.Problem(
                context,
                StatusCodes.Status429TooManyRequests,
                "tooManySubscribers",
                $"The session '{sessionId}' carries {session.Broadcaster.SubscriberLimit} readers at a time and they are all taken."
            );

            return;
        }

        ReportTheReader(logger, session, kind);

        long attachedAt = Stopwatch.GetTimestamp();

        try
        {
            string why = await PumpAsync(
                context,
                manager,
                session,
                subscription,
                conclusionGrace ?? DefaultConclusionGrace,
                streamsDetaching
            );

            logger?.LogInformation(
                "The {Kind} reader left the stream of session {SessionId} on {DeviceId} after {Seconds:0.0} s, having been sent {BytesSent} bytes: {Why}.",
                SubscriberKinds.NameOf(kind),
                session.SessionId.Value,
                session.DeviceId,
                Stopwatch.GetElapsedTime(attachedAt).TotalSeconds,
                subscription.BytesSent,
                why
            );
        }
        finally
        {
            session.Broadcaster.Unsubscribe(subscription);
        }
    }

    private static void ReportTheReader(ILogger? logger, TunerSession session, SubscriberKind kind) =>
        logger?.LogInformation(
            "A {Kind} reader attached to the stream of session {SessionId} ({Purpose}) on {DeviceId} {Milliseconds:0.0} ms after the session was created; the head of the stream {Head}.",
            SubscriberKinds.NameOf(kind),
            session.SessionId.Value,
            SessionPurposeConverter.WireName(session.Purpose),
            session.DeviceId,
            session.SinceCreated.TotalMilliseconds,
            session.SinceTheHeadWasHandedOn is { } since
                ? $"had been handed on {since.TotalMilliseconds:0.0} ms before"
                : "had not been handed on yet"
        );

    private static async Task<string> PumpAsync(
        HttpContext context,
        TunerSessionManager manager,
        TunerSession session,
        SessionSubscription subscription,
        TimeSpan conclusionGrace,
        CancellationToken streamsDetaching
    )
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = ContentType;

        using CancellationTokenSource leash = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            streamsDetaching
        );

        try
        {
            await context.Response.StartAsync(leash.Token);
            await context.Response.Body.FlushAsync(leash.Token);

            await foreach (byte[] chunk in subscription.Reader.ReadAllAsync(leash.Token))
            {
                await context.Response.Body.WriteAsync(chunk, leash.Token);
                subscription.CountSent(chunk.Length);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return TheReaderWentAway;
        }
        catch (Exception) when (leash.IsCancellationRequested || EndedOnTheSessionsSide(subscription))
        {
            return CutOff(context, WhyItEnded(context, manager, subscription, streamsDetaching));
        }

        if (!await EndedCleanlyAsync(session, subscription, conclusionGrace))
        {
            return CutOff(context, WhyItEnded(context, manager, subscription, streamsDetaching));
        }

        try
        {
            await context.Response.Body.FlushAsync(leash.Token);
        }
        catch (Exception) when (leash.IsCancellationRequested)
        {
            return CutOff(context, WhyItEnded(context, manager, subscription, streamsDetaching));
        }

        return TheSessionEnded(subscription);
    }

    private const string TheReaderWentAway = "the reader closed the connection";

    private static string CutOff(HttpContext context, string why)
    {
        context.Abort();

        return why;
    }

    private static bool EndedOnTheSessionsSide(SessionSubscription subscription) =>
        subscription.Reader.Completion.IsFaulted || subscription.Reader.Completion.IsCanceled;

    private static string TheSessionEnded(SessionSubscription subscription) =>
        $"the session ended ({SessionStopReasonConverter.WireName(subscription.EndedWith)})";

    private static string WhyItEnded(
        HttpContext context,
        TunerSessionManager manager,
        SessionSubscription subscription,
        CancellationToken streamsDetaching
    )
    {
        if (context.RequestAborted.IsCancellationRequested)
        {
            return TheReaderWentAway;
        }

        if (subscription.FellBehind)
        {
            return "the driver disconnected it for not taking the stream fast enough";
        }

        bool stopping = streamsDetaching.IsCancellationRequested || manager.IsDraining;

        if (SaysHowTheSessionEnded(subscription, stopping))
        {
            return TheSessionEnded(subscription);
        }

        if (subscription.IsDisconnected && subscription.EndedWith is SessionStopReason.Unspecified)
        {
            return "delivering the stream to it failed";
        }

        if (stopping)
        {
            return "the driver is shutting down";
        }

        return EndedOnTheSessionsSide(subscription)
            ? TheSessionEnded(subscription)
            : "the stream ended and the driver could not vouch that all of it was sent";
    }

    private static bool SaysHowTheSessionEnded(SessionSubscription subscription, bool stopping) =>
        subscription.EndedWith switch
        {
            SessionStopReason.Unspecified or SessionStopReason.Running => false,
            SessionStopReason.Requested => !stopping,
            _ => true,
        };

    private static async Task<bool> EndedCleanlyAsync(
        TunerSession session,
        SessionSubscription subscription,
        TimeSpan conclusionGrace
    )
    {
        if (subscription.IsTruncated)
        {
            return false;
        }

        try
        {
            await session.Completion.WaitAsync(conclusionGrace);
        }
        catch (TimeoutException)
        {
            return false;
        }

        return session.State is SessionState.Stopped && !subscription.IsTruncated;
    }

    private static bool TryReadKind(HttpContext context, out SubscriberKind kind)
    {
        kind = SubscriberKind.Viewer;

        string asked = context.Request.Query[DriverEndpoints.SubscriberQuery].ToString();

        if (asked.Length is 0 || string.Equals(asked, DriverEndpoints.ViewerSubscriber, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(asked, DriverEndpoints.SurveySubscriber, StringComparison.Ordinal))
        {
            kind = SubscriberKind.Survey;

            return true;
        }

        if (string.Equals(asked, DriverEndpoints.PiggybackSubscriber, StringComparison.Ordinal))
        {
            kind = SubscriberKind.Piggyback;

            return true;
        }

        return false;
    }
}
