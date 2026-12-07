using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Puppis.Driver.Ipc;

public static class EndpointBoundary
{
    public const string Title = "unexpectedFailure";

    public static void Guard(IApplicationBuilder app)
    {
        ILogger logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EndpointBoundary));

        app.Use((context, next) => InvokeAsync(context, next, logger));
    }

    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, ILogger logger)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is not BadHttpRequestException)
        {
            logger.LogError(
                error,
                "{Method} {Path} failed unexpectedly.",
                context.Request.Method,
                context.Request.Path.Value
            );

            await AnswerAsync(context);
        }
    }

    private static Task AnswerAsync(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();

            return Task.CompletedTask;
        }

        context.Response.Clear();

        return DriverApi.Problem(
            context,
            StatusCodes.Status500InternalServerError,
            Title,
            $"The driver failed while answering {context.Request.Method} {context.Request.Path.Value}; its log says why."
        );
    }
}
