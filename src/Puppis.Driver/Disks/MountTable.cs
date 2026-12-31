using System.Globalization;
using System.Text;

namespace Puppis.Driver.Disks;

public sealed record MountEntry(
    int Id,
    int ParentId,
    string MountPoint,
    string Device,
    string Root,
    string Filesystem,
    bool ReadOnly
);

public interface IMountTable
{
    string Read();
}

public sealed class ProcMountTable : IMountTable
{
    public const string Path = "/proc/self/mountinfo";

    public string Read() => File.ReadAllText(Path);
}

public static class MountTable
{
    private const string Separator = "-";

    private const int FieldsBeforeTheOptionalOnes = 6;

    private const int FieldsAfterTheSeparator = 3;

    public static IReadOnlyList<MountEntry> Parse(string? text)
    {
        var seen = new List<MountEntry>();
        var parents = new Dictionary<int, int>();

        foreach (string line in (text ?? string.Empty).Split('\n'))
        {
            if (Entry(line.TrimEnd('\r')) is { } entry)
            {
                seen.Add(entry);
                parents[entry.Id] = entry.ParentId;
            }
        }

        return [.. seen.Where((entry, at) => !seen.Skip(at + 1).Any(later => Hides(later, entry, parents)))];
    }

    private static bool Hides(MountEntry later, MountEntry earlier, Dictionary<int, int> parents) =>
        Covers(later.MountPoint, earlier.MountPoint) && !IsMountedOn(earlier, later, parents);

    private static bool IsMountedOn(MountEntry mount, MountEntry below, Dictionary<int, int> parents)
    {
        int current = mount.ParentId;

        for (int steps = 0; steps <= parents.Count; steps++)
        {
            if (current == below.Id)
            {
                return true;
            }

            if (!parents.TryGetValue(current, out current))
            {
                return false;
            }
        }

        return false;
    }

    public static MountEntry? Holding(IReadOnlyList<MountEntry> mounts, string path)
    {
        ArgumentNullException.ThrowIfNull(mounts);

        MountEntry? holder = null;

        foreach (MountEntry mount in mounts)
        {
            if (Covers(mount.MountPoint, path) && mount.MountPoint.Length >= (holder?.MountPoint.Length ?? 0))
            {
                holder = mount;
            }
        }

        return holder;
    }

    public static bool Covers(string above, string path) =>
        string.Equals(above, path, StringComparison.Ordinal)
        || above is "/"
        || path.StartsWith(above + "/", StringComparison.Ordinal);

    public static string Normalized(string path)
    {
        string trimmed = path.TrimEnd('/');

        return trimmed.Length is 0 ? "/" : trimmed;
    }

    private static MountEntry? Entry(string line)
    {
        string[] fields = line.Split(' ');
        int separator = Array.IndexOf(fields, Separator, Math.Min(FieldsBeforeTheOptionalOnes, fields.Length));

        if (separator < 0 || fields.Length < separator + 1 + FieldsAfterTheSeparator)
        {
            return null;
        }

        string mountPoint = Unescaped(fields[4]);

        if (
            !mountPoint.StartsWith('/')
            || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parentId)
        )
        {
            return null;
        }

        return new MountEntry(
            id,
            parentId,
            Normalized(mountPoint),
            fields[2],
            Normalized(Unescaped(fields[3])),
            fields[separator + 1],
            IsReadOnly(fields[5]) || IsReadOnly(fields[separator + 3])
        );
    }

    private static bool IsReadOnly(string options) =>
        options.Split(',').Contains("ro", StringComparer.Ordinal);

    private static string Unescaped(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        byte[] written = Encoding.UTF8.GetBytes(field);
        var read = new List<byte>(written.Length);

        for (int at = 0; at < written.Length; at++)
        {
            if (written[at] is (byte)'\\' && OctalAt(written, at + 1) is { } escaped)
            {
                read.Add(escaped);
                at += 3;

                continue;
            }

            read.Add(written[at]);
        }

        return Encoding.UTF8.GetString([.. read]);
    }

    private static byte? OctalAt(byte[] written, int at)
    {
        if (at + 3 > written.Length)
        {
            return null;
        }

        int value = 0;

        for (int digit = at; digit < at + 3; digit++)
        {
            if (written[digit] is < (byte)'0' or > (byte)'7')
            {
                return null;
            }

            value = (value * 8) + (written[digit] - '0');
        }

        return value <= byte.MaxValue ? (byte)value : null;
    }
}
