using System.Text;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Ipc;

namespace Puppis.Driver.Disks;

public enum DiskMarking
{
    None = 0,

    Named = 1,

    Taken = 2,
}

public readonly record struct DiskMark(DiskMarking State, string? Name)
{
    public static readonly DiskMark None = new(DiskMarking.None, null);

    public static readonly DiskMark Taken = new(DiskMarking.Taken, null);

    public static DiskMark Named(string name) => new(DiskMarking.Named, name);
}

public static class DiskMarker
{
    public const string FolderName = "carina";

    public const string FileName = ".carina-disk";

    public const string HalfWrittenPrefix = "." + FileName + ".";

    public const string NameWithNothingKept = "disk";

    public const int KeptCharacters = 40;

    public const int RandomCharacters = 8;

    private const int LongestMark = 2 * 64;

    public static string DirectoryOn(string mountPoint) => Path.Combine(mountPoint, FolderName);

    public static string NameFor(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);

        char[] kept =
        [
            .. folder.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(KeptCharacters),
        ];
        string stem = kept.Length is 0 ? NameWithNothingKept : new string(kept);

        return $"{stem}-{Guid.NewGuid().ToString("N")[..RandomCharacters]}";
    }

    public static bool IsANameOfTheMark(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return path.TrimEnd('.', ' ').Equals(FileName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsANameOfAHalfWrittenMark(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return path.TrimEnd('.', ' ').StartsWith(HalfWrittenPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAMarkIn(string room, string path)
    {
        string asked = Path.Combine(room, path);
        string mark = Path.Combine(room, FileName);

        if (IsANameOfTheMark(path) || UnixFile.IsTheSameEntry(asked, mark))
        {
            return true;
        }

        return !File.Exists(mark) && (IsANameOfAHalfWrittenMark(path) || IsAHalfWrittenMarkIn(room, asked));
    }

    private static bool IsAHalfWrittenMarkIn(string room, string asked) =>
        Directory
            .EnumerateFiles(room)
            .Where(entry => Path.GetFileName(entry).StartsWith(HalfWrittenPrefix, StringComparison.Ordinal))
            .Any(halfWritten => UnixFile.IsTheSameEntry(asked, halfWritten));

    public static DiskMark Read(string mountPoint)
    {
        using HeldRoom held = Hold(mountPoint);

        return held.Mark;
    }

    public static HeldRoom Hold(string mountPoint)
    {
        UnixFile.HeldFolder folder = UnixFile.HoldOwnFolder(mountPoint, FolderName);

        try
        {
            return new HeldRoom(MarkIn(folder), folder);
        }
        catch
        {
            folder.Dispose();

            throw;
        }
    }

    private static DiskMark MarkIn(UnixFile.HeldFolder folder)
    {
        if (folder.Kind is not UnixEntryKind.Directory)
        {
            return folder.Kind is UnixEntryKind.Missing ? DiskMark.None : DiskMark.Taken;
        }

        UnixReading mark = folder.ReadRegularFile(FileName, LongestMark + 1);

        if (mark.Kind is not UnixEntryKind.Missing)
        {
            return NameIn(mark) is { } name ? DiskMark.Named(name) : DiskMark.Taken;
        }

        return Directory
            .EnumerateFileSystemEntries(folder.Path)
            .All(entry => Path.GetFileName(entry).StartsWith(HalfWrittenPrefix, StringComparison.Ordinal))
            ? DiskMark.None
            : DiskMark.Taken;
    }

    public static void Write(string mountPoint, string name)
    {
        string directory = DirectoryOn(mountPoint);

        Directory.CreateDirectory(directory);

        using UnixFile.HeldFolder folder = UnixFile.HoldOwnFolder(mountPoint, FolderName);

        if (folder.Kind is not UnixEntryKind.Directory)
        {
            throw new IOException(
                $"What stands at '{directory}' is not a folder of the disk mounted on '{mountPoint}' itself, so no mark is written through it."
            );
        }

        AtomicFile.CreateNew(Path.Combine(folder.Path, FileName), name + "\n");
        UnixFile.FlushDirectory(folder.Path);
        UnixFile.FlushDirectory(mountPoint);
    }

    private static string? NameIn(UnixReading mark)
    {
        if (mark.Kind is not UnixEntryKind.RegularFile || mark.Bytes.Length > LongestMark)
        {
            return null;
        }

        string written = Encoding.ASCII.GetString(mark.Bytes);
        string name = written.EndsWith('\n') ? written[..^1] : written;

        return WireName.IsUsable(name) && !name.StartsWith('.') ? name : null;
    }
}
