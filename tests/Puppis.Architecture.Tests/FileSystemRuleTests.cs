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
    public void TheOnlyFilesOpenedForWritingAreTheRecordingTheCopyOfOneBeingMovedTheLedgerBesideTheConfigurationTheLinesNobodyHasReadAndTheProbeOfAnOutputRoot()
    {
        Assert.Equal(
            [
                "/Puppis.Driver/Configuration/AtomicFile.cs FileMode.",
                "/Puppis.Driver/Configuration/AtomicFile.cs newFileStream",
                "/Puppis.Driver/Ipc/StorageViews.cs FileMode.",
                "/Puppis.Driver/Logs/DriverLogFile.cs FileMode.",
                "/Puppis.Driver/Logs/DriverLogFile.cs newFileStream",
                "/Puppis.Driver/Recording/RecordingMover.cs FileMode.",
                "/Puppis.Driver/Recording/RecordingMover.cs newFileStream",
                "/Puppis.Driver/Recording/RecordingWriter.cs FileMode.",
                "/Puppis.Driver/Recording/RecordingWriter.cs newFileStream",
            ],
            Inventory
                .Where(entry => entry.EndsWith("newFileStream", StringComparison.Ordinal)
                    || entry.EndsWith("FileMode.", StringComparison.Ordinal))
                .ToArray());
    }

    [Fact]
    public void TheOnlyFilesRemovedUnderAnOutputRootAreARecordingOfItsOwnAFileNobodyOwnsTheTwoEndsOfAMoveAndAProbeLeftBehind()
    {
        string[] removesOutsideEveryOutputRoot =
        [
            "/Puppis.Driver/Configuration/AtomicFile.cs File.Delete",
            "/Puppis.Driver/Configuration/DriverConfigurationReader.cs File.Delete",
            "/Puppis.Driver/Ipc/DriverSocket.cs File.Delete",
            "/Puppis.Driver/Logs/DriverLogFile.cs File.Delete",
        ];

        Assert.Equal(
            [
                "/Puppis.Driver/Ipc/StorageViews.cs File.Delete",
                "/Puppis.Driver/Recording/RecordingEraser.cs File.Delete",
                "/Puppis.Driver/Recording/RecordingMover.cs File.Delete",
                "/Puppis.Driver/Recording/StrayFileEraser.cs File.Delete",
            ],
            Inventory
                .Where(entry => entry.EndsWith("File.Delete", StringComparison.Ordinal))
                .Except(removesOutsideEveryOutputRoot, StringComparer.Ordinal)
                .ToArray());
        Assert.Subset(Inventory.ToHashSet(StringComparer.Ordinal), removesOutsideEveryOutputRoot.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public void TheProbeOfAnOutputRootWritesOneFileUnderANameOfItsOwnAndRemovesNothingUnderAnyOtherName()
    {
        string source = Driver("Ipc", "StorageViews.cs");

        Assert.Equal(["File.Delete", "FileMode."], FileSystemRules.WhatCouldChangeWhatIsOnDiskIn(source));
        Assert.Contains("public const string WriteProbePrefix = \".carina-write-probe.\";", source, StringComparison.Ordinal);
        Assert.Contains("Path.Combine(path, WriteProbePrefix + Guid.NewGuid().ToString(\"N\")),", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("FileMode.").Length);
        Assert.Contains("Mode = FileMode.CreateNew,", source, StringComparison.Ordinal);
        Assert.Contains("Options = FileOptions.DeleteOnClose,", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("File.Delete(").Length);
        Assert.Contains("File.Delete(leftover);", source, StringComparison.Ordinal);
        Assert.Contains(
            "foreach (string leftover in Directory.EnumerateFiles(path, WriteProbePrefix + \"*\"))",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheDriverReachesNativeCodeForTheCardReaderTheTunerTheUsbHostTheSocketFileTheCopyOfAMovedRecordingAndTheMarkOfADiskOnly()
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

        if (from < 0)
        {
            from = source.IndexOf($"public {method}(", StringComparison.Ordinal);
        }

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
        Assert.Contains(".EnumerateFiles(directory, MovingFile.Prefix + \"*\")", source, StringComparison.Ordinal);
        Assert.Contains(
            ".Where(path => Path.GetFileName(path).StartsWith(MovingFile.Prefix, StringComparison.Ordinal));",
            source,
            StringComparison.Ordinal);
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

    private static string Driver(params string[] path) =>
        File.ReadAllText(Path.Combine([RepositoryLayout.SourceDirectory, "Puppis.Driver", .. path]));

    private static void ComesBefore(string source, string first, string then)
    {
        int asked = source.IndexOf(first, StringComparison.Ordinal);
        int touched = source.IndexOf(then, StringComparison.Ordinal);

        Assert.True(asked >= 0, $"'{first}' is not there.");
        Assert.True(touched > asked, $"'{then}' does not come after '{first}'.");
        Assert.Equal(touched, source.LastIndexOf(then, StringComparison.Ordinal));
    }

    [Fact]
    public void WhoeverTurnsTheNameOfADiskIntoAFolderAsksAgainWhetherItIsStillThatDiskBeforeItChangesAnythingThere()
    {
        string eraser = Driver("Recording", "RecordingEraser.cs");
        string stray = Driver("Recording", "StrayFileEraser.cs");
        string sessions = Driver("Sessions", "TunerSessionManager.cs");

        Assert.Equal(
            [
                "/Puppis.Driver/Disks/RecordingDisks.cs",
                "/Puppis.Driver/Recording/RecordingEraser.cs",
                "/Puppis.Driver/Recording/RecordingMover.cs",
                "/Puppis.Driver/Recording/StrayFileEraser.cs",
                "/Puppis.Driver/Sessions/TunerSessionManager.cs",
            ],
            FileSystemRules.FilesThatSay(RepositoryLayout.SourceDirectory, "TryResolve("));
        Assert.DoesNotContain("rooms.", Body(Driver("Disks", "RecordingDisks.cs"), "bool TryResolve"), StringComparison.Ordinal);
        ComesBefore(eraser, "OutputRoom.Replaced(disks, room, outputRoot!)", "File.Delete(");
        ComesBefore(stray, "OutputRoom.Replaced(disks, room, request.OutputRoot)", "File.Delete(");
        ComesBefore(sessions, "if (!places.IsStillTheRoomOf(outputRoot, directory))", "writerFactory.Open(");
        Assert.Contains(
            "return disks.IsStillTheRoomOf(outputRoot, room)",
            Driver("Recording", "OutputRoom.cs"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void AMoveAsksWhetherBothDisksAreStillTheOnesBeforeItCreatesPutsInPlaceOrRemovesAnything()
    {
        string source = Driver("Recording", "RecordingMover.cs");
        string copy = source[source.IndexOf("private void Copy(", StringComparison.Ordinal)..source.IndexOf("private bool Lost(", StringComparison.Ordinal)];
        string[] asked = copy.Split("if (Lost(move, from, to))");

        Assert.Equal(3, asked.Length);
        Assert.DoesNotContain("Transfer(", asked[0], StringComparison.Ordinal);
        Assert.Contains("Transfer(move, source, temporary);", asked[1], StringComparison.Ordinal);
        Assert.DoesNotContain("File.Move(", asked[1], StringComparison.Ordinal);
        Assert.Contains("File.Move(temporary, target, overwrite: true);", asked[2], StringComparison.Ordinal);
        ComesBefore(source, "Replaced(from, to, source, target)", "opener.Remove(kept.FullName);");
        ComesBefore(source, "Replaced(request.From, request.To, from, to)", "SweepIn(to, request.To);");
        ComesBefore(
            source,
            "if (!disks.IsStillTheRoomOf(outputRoot, Path.GetDirectoryName(temporary)!))",
            "logger.LogWarning(failure, \"What was copied of a recording being moved could not be removed.\");");
        Assert.Contains("&& disks.IsStillTheRoomOf(name, directory)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("opener.Remove(leftover", source, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatStandsUnderANameIsToldApartBeforeItIsOpenedSoThatOnlyAnOrdinaryFileIsEverOpenedToBeRead()
    {
        string source = Driver("Ipc", "UnixFile.cs");
        string reading = source[
            source.IndexOf("public UnixReading ReadRegularFile(", StringComparison.Ordinal)..source.IndexOf(
                "public void Dispose()",
                StringComparison.Ordinal)];
        string reopening = source[
            source.IndexOf("private static byte[] StartOfWhatIsPinned(", StringComparison.Ordinal)..source.IndexOf(
                "private static byte[] StartOf(",
                StringComparison.Ordinal)];

        Assert.Contains("private const int PathOnly = 0x200000;", source, StringComparison.Ordinal);
        Assert.Equal(2, reading.Split("OpenIn(").Length);
        Assert.Contains("OpenIn(Held(), name, PathOnly | CloseOnExec | DoNotFollow(path))", reading, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadOnly", reading, StringComparison.Ordinal);
        Assert.DoesNotContain(" Open(", reading, StringComparison.Ordinal);
        ComesBefore(reading, "kind is UnixEntryKind.RegularFile", "StartOfWhatIsPinned(pinned, atMost, path)");
        Assert.Equal(2, source.Split("StartOfWhatIsPinned(pinned,").Length);
        Assert.Contains(
            "Open(Through(pinned), ReadOnly | NonBlocking | NoControllingTerminal | CloseOnExec)",
            reopening,
            StringComparison.Ordinal);
        Assert.Contains(
            "private static string Through(int descriptor) =>\n        string.Create(CultureInfo.InvariantCulture, $\"/proc/self/fd/{descriptor}\");",
            source,
            StringComparison.Ordinal);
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
