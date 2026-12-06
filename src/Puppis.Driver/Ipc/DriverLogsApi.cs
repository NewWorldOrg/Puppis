using System.Globalization;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

using Puppis.Contracts;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Ipc;

public static class DriverLogsApi
{
    public const int DefaultLimit = 500;

    public const int MostLines = DriverLogBook.Capacity;

    public static Task ShowAsync(HttpContext context, DriverLogBook book, DriverHello hello)
    {
        if (!TryCount(context.Request.Query, DriverEndpoints.AfterQuery, 0, out long after))
        {
            return DriverApi.Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badAfter",
                $"{DriverEndpoints.AfterQuery} is the number of the last line already read, 0 or more."
            );
        }

        if (!TryCount(context.Request.Query, DriverEndpoints.LimitQuery, DefaultLimit, out long limit) || limit < 1)
        {
            return DriverApi.Problem(
                context,
                StatusCodes.Status400BadRequest,
                "badLimit",
                $"{DriverEndpoints.LimitQuery} is how many lines to send, 1 or more; above {MostLines} it is taken as {MostLines}."
            );
        }

        return DriverApi.Write(
            context,
            StatusCodes.Status200OK,
            new DriverLogsDto
            {
                BootId = hello.InstanceId ?? string.Empty,
                Lines = book.After(after, (int)Math.Min(limit, MostLines)),
            },
            DriverJson.Context.DriverLogsDto
        );
    }

    private static bool TryCount(IQueryCollection query, string name, long absent, out long count)
    {
        if (!query.TryGetValue(name, out StringValues values))
        {
            count = absent;

            return true;
        }

        return long.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }
}
