using System.Threading.Channels;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using Puppis.Driver.Events;

namespace Puppis.Driver.Ipc;

public static class DriverEventStream
{
    public const string ContentType = "text/event-stream";

    public static readonly TimeSpan WritePatience = TimeSpan.FromSeconds(5);

    public static async Task Invoke(
        HttpContext context,
        DriverEventHub hub,
        TimeSpan? writePatience = null,
        ILogger? logger = null
    )
    {
        if (!hub.TryListen(out DriverEventListener? listener))
        {
            if (hub.IsClosed)
            {
                await DriverApi.Problem(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "draining",
                    "The driver is shutting down and sends no further events."
                );

                return;
            }

            await DriverApi.Problem(
                context,
                StatusCodes.Status429TooManyRequests,
                "tooManyListeners",
                $"This driver carries {hub.ListenerLimit} event listeners at a time and they are all taken."
            );

            return;
        }

        using (listener)
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = ContentType;
            context.Response.Headers.CacheControl = "no-cache";

            TimeSpan patience = writePatience ?? WritePatience;

            try
            {
                await context.Response.StartAsync(context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);

                await RelayAsync(context, listener, patience, logger);
            }
            catch (Exception error)
                when (error is OperationCanceledException or ChannelClosedException or IOException)
            { }
        }
    }

    private static async Task RelayAsync(HttpContext context, DriverEventListener listener, TimeSpan patience, ILogger? logger)
    {
        while (true)
        {
            IReadOnlyList<string> names = await listener.TakeAsync(context.RequestAborted);

            using CancellationTokenSource leash = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted
            );
            leash.CancelAfter(patience);

            try
            {
                await SendAsync(context, names, leash.Token);
            }
            catch (OperationCanceledException) when (leash.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
            {
                logger?.LogWarning(
                    "An event listener did not take events within {Patience} and was disconnected.",
                    patience
                );

                return;
            }
        }
    }

    private static async Task SendAsync(HttpContext context, IReadOnlyList<string> names, CancellationToken leash)
    {
        foreach (string name in names)
        {
            await context.Response.WriteAsync($"event: {name}\ndata: {name}\n\n", leash);
        }

        await context.Response.Body.FlushAsync(leash);
    }
}
