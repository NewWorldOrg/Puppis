namespace Puppis.Driver.Recording;

public interface IRecordingWriterFactory
{
    IRecordingWriter Open(string recordingsDirectory, string recordingId);

    IRecordingWriter Open(string recordingsDirectory, string recordingId, string? through) =>
        Open(recordingsDirectory, recordingId);
}

public sealed class RecordingWriterFactory : IRecordingWriterFactory
{
    public IRecordingWriter Open(string recordingsDirectory, string recordingId) =>
        new RecordingWriter(recordingsDirectory, recordingId);

    public IRecordingWriter Open(string recordingsDirectory, string recordingId, string? through) =>
        new RecordingWriter(recordingsDirectory, recordingId, through: through);
}
