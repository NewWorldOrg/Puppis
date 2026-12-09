using System.Text;
using System.Text.Json;

using Puppis.Contracts;

namespace Puppis.Driver.Logs;

public sealed class DriverLogFile : IDisposable
{
    public const string Extension = ".jsonl";

    private const string StagedExtension = ".staged";

    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private readonly string path;

    private FileStream? appending;

    private DriverLogFile(string path, string bootId)
    {
        this.path = path;
        BootId = bootId;
    }

    public string BootId { get; }

    public static string PathOf(string folder, string bootId) => Path.Combine(folder, bootId + Extension);

    public static DriverLogFile StartAppending(string folder, string bootId)
    {
        Directory.CreateDirectory(folder);

        DriverLogFile file = new(PathOf(folder, bootId), bootId);

        file.Reopen();

        return file;
    }

    public static IReadOnlyList<(DriverLogFile File, IReadOnlyList<DriverLogLineDto> Lines)> LeftBehind(
        string folder,
        string currentBootId
    )
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        foreach (string staged in Directory.EnumerateFiles(folder, "*" + StagedExtension))
        {
            File.Delete(staged);
        }

        List<(DriverLogFile File, IReadOnlyList<DriverLogLineDto> Lines)> found = [];

        foreach (string each in Directory.EnumerateFiles(folder, "*" + Extension))
        {
            string bootId = Path.GetFileNameWithoutExtension(each);

            if (bootId == currentBootId || !WireName.IsUsable(bootId))
            {
                continue;
            }

            found.Add((new DriverLogFile(each, bootId), Read(each)));
        }

        return found;
    }

    public void Append(DriverLogLineDto line)
    {
        FileStream stream = appending ?? throw new ObjectDisposedException(path);

        stream.Write(Encoded(line));
        stream.Write(NewLine);
        stream.Flush(flushToDisk: false);
    }

    public void Rewrite(IReadOnlyList<DriverLogLineDto> lines)
    {
        bool wasAppending = appending is not null;
        string staged = path + StagedExtension;

        using (FileStream stream = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            foreach (DriverLogLineDto line in lines)
            {
                stream.Write(Encoded(line));
                stream.Write(NewLine);
            }
        }

        appending?.Dispose();
        appending = null;
        File.Move(staged, path, overwrite: true);

        if (wasAppending)
        {
            Reopen();
        }
    }

    public void Remove()
    {
        appending?.Dispose();
        appending = null;
        File.Delete(path);
    }

    public void Dispose()
    {
        appending?.Dispose();
        appending = null;
    }

    private void Reopen()
    {
        FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);

        appending = stream;
    }

    private static byte[] Encoded(DriverLogLineDto line) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(line, DriverJson.Context.DriverLogLineDto));

    private static List<DriverLogLineDto> Read(string from)
    {
        List<DriverLogLineDto> lines = [];

        foreach (string text in File.ReadLines(from))
        {
            if (Parsed(text) is { } line)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static DriverLogLineDto? Parsed(string text)
    {
        try
        {
            return JsonSerializer.Deserialize(text, DriverJson.Context.DriverLogLineDto);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
