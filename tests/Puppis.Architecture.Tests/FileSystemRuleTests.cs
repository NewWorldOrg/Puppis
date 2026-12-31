namespace Puppis.Architecture.Tests;

public sealed class FileSystemRuleTests
{
    private static readonly string[] Inventory =
    [
        "/Puppis.Driver/CardLending/BorrowedCard.cs .CopyTo(",
        "/Puppis.Driver/CardLending/CardLender.cs .CopyTo(",
        "/Puppis.Driver/CardLending/LendingProtocol.cs .Decrypt(",
        "/Puppis.Driver/CardLending/LendingProtocol.cs .Encrypt(",
        "/Puppis.Driver/Configuration/AtomicFile.cs File.Delete",
        "/Puppis.Driver/Configuration/AtomicFile.cs File.Move",
        "/Puppis.Driver/Configuration/AtomicFile.cs FileMode.",
        "/Puppis.Driver/Configuration/AtomicFile.cs newFileStream",
        "/Puppis.Driver/Configuration/DriverConfigurationReader.cs File.Create",
        "/Puppis.Driver/Configuration/DriverConfigurationReader.cs File.Delete",
        "/Puppis.Driver/Descrambling/CardReaders.cs .Replace(",
        "/Puppis.Driver/Descrambling/PcscLibrary.cs NativeLibrary",
        "/Puppis.Driver/Descrambling/SectionCollector.cs .CopyTo(",
        "/Puppis.Driver/Descrambling/TransportStreamDescrambler.cs .CopyTo(",
        "/Puppis.Driver/Disks/DiskMarker.cs Directory.CreateDirectory",
        "/Puppis.Driver/Ipc/DriverSocket.cs File.Delete",
        "/Puppis.Driver/Ipc/DriverSocket.cs File.SetUnixFileMode",
        "/Puppis.Driver/Ipc/StorageViews.cs File.Delete",
        "/Puppis.Driver/Ipc/StorageViews.cs FileMode.",
        "/Puppis.Driver/Ipc/UnixFile.cs LibraryImport",
        "/Puppis.Driver/Logs/DriverLogFile.cs Directory.CreateDirectory",
        "/Puppis.Driver/Logs/DriverLogFile.cs File.Delete",
        "/Puppis.Driver/Logs/DriverLogFile.cs File.Move",
        "/Puppis.Driver/Logs/DriverLogFile.cs FileMode.",
        "/Puppis.Driver/Logs/DriverLogFile.cs newFileStream",
        "/Puppis.Driver/Reception/ReceptionStore.cs .Replace(",
        "/Puppis.Driver/Recording/RecordingEraser.cs File.Delete",
        "/Puppis.Driver/Recording/RecordingMover.cs File.Delete",
        "/Puppis.Driver/Recording/RecordingMover.cs File.Move",
        "/Puppis.Driver/Recording/RecordingMover.cs FileMode.",
        "/Puppis.Driver/Recording/RecordingMover.cs newFileStream",
        "/Puppis.Driver/Recording/RecordingWriter.cs .Replace(",
        "/Puppis.Driver/Recording/RecordingWriter.cs FileMode.",
        "/Puppis.Driver/Recording/RecordingWriter.cs newFileStream",
        "/Puppis.Driver/Recording/StrayFileEraser.cs File.Delete",
        "/Puppis.Driver/Tuning/Dvb/DvbSystemCalls.cs LibraryImport",
        "/Puppis.Driver/Tuning/Dvb/DvbTunerDetector.cs .Replace(",
        "/Puppis.Driver/Tuning/TunerLedgerStore.cs .Replace(",
        "/Puppis.Driver/Tuning/Usb/Bridge/CaptureUnpacker.cs .CopyTo(",
        "/Puppis.Driver/Tuning/Usb/CechZd1/CechZd1TunerDevice.cs .CopyTo(",
        "/Puppis.Driver/Tuning/Usb/LinuxUsbBulkReader.cs .CopyTo(",
        "/Puppis.Driver/Tuning/Usb/LinuxUsbConnection.cs LibraryImport",
        "/Puppis.Driver/Tuning/Usb/LinuxUsbHost.cs LibraryImport",
    ];

    [Fact]
    public void EveryWayThisRepositoryCouldChangeWhatIsOnDiskIsWrittenDownHere()
    {
        Assert.Equal(Inventory, FileSystemRules.WhatCouldChangeWhatIsOnDisk(RepositoryLayout.SourceDirectory));
    }

    [Fact]
    public void TheContractChangesNothingOnDisk()
    {
        Assert.DoesNotContain(Inventory, entry => entry.StartsWith("/Puppis.Contracts/", StringComparison.Ordinal));
    }

    [Fact]
    public void TheOnlyFilesOpenedForWritingAreTheRecordingTheCopyOfOneBeingMovedTheLedgerBesideTheConfigurationAndTheLinesNobodyHasRead()
    {
        Assert.Equal(
            [
                "/Puppis.Driver/Configuration/AtomicFile.cs newFileStream",
                "/Puppis.Driver/Logs/DriverLogFile.cs newFileStream",
                "/Puppis.Driver/Recording/RecordingMover.cs newFileStream",
                "/Puppis.Driver/Recording/RecordingWriter.cs newFileStream",
            ],
            Inventory.Where(entry => entry.EndsWith("newFileStream", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public void TheOnlyFilesRemovedUnderAnOutputRootAreARecordingOfItsOwnAFileNobodyOwnsAndTheTwoEndsOfAMove()
    {
        Assert.Equal(
            [
                "/Puppis.Driver/Recording/RecordingEraser.cs File.Delete",
                "/Puppis.Driver/Recording/RecordingMover.cs File.Delete",
                "/Puppis.Driver/Recording/StrayFileEraser.cs File.Delete",
            ],
            Inventory
                .Where(entry => entry.StartsWith("/Puppis.Driver/Recording/", StringComparison.Ordinal))
                .Where(entry => entry.EndsWith("File.Delete", StringComparison.Ordinal))
                .ToArray());
    }

    [Fact]
    public void TheDriverReachesNativeCodeForTheCardReaderTheTunerTheUsbHostTheSocketFileAndTheCopyOfAMovedRecordingOnly()
    {
        Assert.Equal(
            [
                "/Puppis.Driver/Descrambling/PcscLibrary.cs NativeLibrary",
                "/Puppis.Driver/Ipc/UnixFile.cs LibraryImport",
                "/Puppis.Driver/Tuning/Dvb/DvbSystemCalls.cs LibraryImport",
                "/Puppis.Driver/Tuning/Usb/LinuxUsbConnection.cs LibraryImport",
                "/Puppis.Driver/Tuning/Usb/LinuxUsbHost.cs LibraryImport",
            ],
            Inventory
                .Where(entry => entry.EndsWith("LibraryImport", StringComparison.Ordinal)
                    || entry.EndsWith("NativeLibrary", StringComparison.Ordinal)
                    || entry.EndsWith("DllImport", StringComparison.Ordinal))
                .ToArray());
    }

    [Fact]
    public void TheOnlyThingPutOnADiskThatWasFoundIsTheFolderAndTheMarkInIt()
    {
        string source = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Disks",
            "DiskMarker.cs"));

        Assert.Equal(
            ["/Puppis.Driver/Disks/DiskMarker.cs Directory.CreateDirectory"],
            Inventory.Where(entry => entry.StartsWith("/Puppis.Driver/Disks/", StringComparison.Ordinal)).ToArray());
        Assert.Contains("Directory.CreateDirectory(directory);", source, StringComparison.Ordinal);
        Assert.Contains("AtomicFile.CreateNew(Path.Combine(folder.Path, FileName), name + \"\\n\");", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("AtomicFile.").Length);
    }

    [Fact]
    public void TheMarkOfADiskIsPutThereWithoutReplacingOneAndBothFoldersAboveItAreFlushedAfterwards()
    {
        string marker = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Disks",
            "DiskMarker.cs"));
        string atomic = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Configuration",
            "AtomicFile.cs"));
        string[] written = marker
            .Split('\n')
            .Select(line => line.Trim())
            .SkipWhile(line => !line.StartsWith("AtomicFile.CreateNew(", StringComparison.Ordinal))
            .Skip(1)
            .TakeWhile(line => line is not "}")
            .ToArray();

        Assert.Equal(["UnixFile.FlushDirectory(folder.Path);", "UnixFile.FlushDirectory(mountPoint);"], written);
        Assert.Contains("File.Move(staged, Path.GetFullPath(path));", Body(atomic, "CreateNew"), StringComparison.Ordinal);
        Assert.DoesNotContain("overwrite", Body(atomic, "CreateNew"), StringComparison.Ordinal);
    }

    private static string Body(string source, string method)
    {
        int from = source.IndexOf($"public static void {method}(", StringComparison.Ordinal);
        int to = source.IndexOf("\n    }\n", from, StringComparison.Ordinal);

        return source[from..to];
    }

    [Fact]
    public void AMoveWritesOnlyItsCopyUnderAnotherNameAndRemovesOnlyThatCopyOrTheSourceItWasAskedToRemove()
    {
        string source = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Recording",
            "RecordingMover.cs"));

        Assert.Equal(
            ["File.Delete", "File.Move", "FileMode.", "newFileStream"],
            FileSystemRules.WhatCouldChangeWhatIsOnDiskIn(source));
        Assert.Equal(2, source.Split("File.Delete(").Length);
        Assert.Contains("public void Remove(string path) => File.Delete(path);", source, StringComparison.Ordinal);
        Assert.Equal(
            ["opener.Remove(kept.FullName);", "opener.Remove(temporary);", "opener.Remove(temporary);"],
            source
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("opener.Remove(", StringComparison.Ordinal))
                .ToArray());
        Assert.Equal(2, source.Split("File.Move(").Length);
        Assert.Contains("File.Move(temporary, target, overwrite: true);", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("FileMode.Create").Length);
        Assert.Contains("opener.OpenToWrite(temporary)", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("opener.OpenToWrite(").Length);
        Assert.Contains("Path.Combine(to, MovingFile.Of(request.RecordingId))", source, StringComparison.Ordinal);
        Assert.Contains("Directory.EnumerateFiles(directory, MovingFile.Prefix + \"*\")", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordingIsPutInPlaceByTheMoveThatOnlyRenamesAndNeverFallsBackToACopy()
    {
        string source = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Recording",
            "RecordingMover.cs"));

        Assert.Equal(
            ["File.Move(temporary, target, overwrite: true);"],
            source
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("File.Move(", StringComparison.Ordinal))
                .ToArray());
    }

    [Fact]
    public void TheDriverStartsNoProgramme()
    {
        Assert.DoesNotContain(Inventory, entry => entry.Contains("Process", StringComparison.Ordinal));
    }

    [Fact]
    public void TheReplaceInTheRecordingWriterRewordsAFailureAndMovesNoFile()
    {
        string source = File.ReadAllText(Path.Combine(
            RepositoryLayout.SourceDirectory,
            "Puppis.Driver",
            "Recording",
            "RecordingWriter.cs"));

        Assert.Equal(
            [".Replace(", "FileMode.", "newFileStream"],
            FileSystemRules.WhatCouldChangeWhatIsOnDiskIn(source));
        Assert.Contains("error.Message.Replace(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Replace(", source, StringComparison.Ordinal);
    }
}
