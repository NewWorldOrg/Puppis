namespace Puppis.Driver;

public sealed class DriverStopRequest
{
    public const string RestartOverTheApi = "a restart over the API";

    private string? askedBy;

    public bool WasAsked => AskedBy is not null;

    public string? AskedBy => Volatile.Read(ref askedBy);

    public void Record(string by) => Interlocked.CompareExchange(ref askedBy, by, null);
}
