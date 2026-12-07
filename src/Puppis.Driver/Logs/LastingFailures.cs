namespace Puppis.Driver.Logs;

public sealed class LastingFailures
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, string> lasting = new(StringComparer.Ordinal);

    public static string ReasonOf(Exception failed) => $"{failed.GetType().FullName}: {failed.Message}";

    public bool IsNew(string about, Exception failed) => IsNew(about, ReasonOf(failed));

    public bool IsNew(string about, string reason)
    {
        lock (gate)
        {
            bool same = lasting.TryGetValue(about, out string? before) && string.Equals(before, reason, StringComparison.Ordinal);
            lasting[about] = reason;

            return !same;
        }
    }

    public bool Passed(string about)
    {
        lock (gate)
        {
            return lasting.Remove(about);
        }
    }
}
