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
            [
                "opener.Remove(kept.FullName);",
                "opener.Remove(Path.Combine(held.Path, name));",
                "opener.Remove(Path.Combine(held.Path, Path.GetFileName(temporary)));",
            ],
            source
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("opener.Remove(", StringComparison.Ordinal))
                .ToArray());
        Assert.Contains(
            "var kept = new FileInfo(Path.Combine(keeping.Path, RecordingFile.Of(recordingId)));",
            source,
            StringComparison.Ordinal);
        Assert.Equal(2, source.Split("File.Move(").Length);
        Assert.Contains("File.Move(copy, placed, overwrite: true);", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("FileMode.Create").Length);
        Assert.Contains(
            "new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.None);",
            source,
            StringComparison.Ordinal);
        Assert.Contains("opener.OpenToWrite(temporary)", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("opener.OpenToWrite(").Length);
        Assert.Equal(2, source.Split("Transfer(move,").Length);
        Assert.Contains("byte[] read = Transfer(move, source, copy);", source, StringComparison.Ordinal);
        Assert.Contains(
            "string copy = Path.Combine(placing.Path, Path.GetFileName(temporary));",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "string placed = Path.Combine(placing.Path, Path.GetFileName(target));",
            source,
            StringComparison.Ordinal);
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
            ["File.Move(copy, placed, overwrite: true);"],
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
    public void WhoeverTurnsTheNameOfADiskIntoAFolderHoldsTheFolderWhoseMarkItReadAndChangesWhatIsThereThroughIt()
    {
        string disks = Driver("Disks", "RecordingDisks.cs");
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
        Assert.DoesNotContain("rooms.", Body(disks, "bool TryResolve"), StringComparison.Ordinal);
        Assert.Contains("using HeldRoom? held = HoldTheRoomOf(name, room);", Body(disks, "bool IsStillTheRoomOf"), StringComparison.Ordinal);
        Assert.Contains("return rooms.HoldTheRoomOn(mountPoint);", disks, StringComparison.Ordinal);
        ComesBefore(eraser, "using HeldRoom? kept = disks.HoldTheRoomOf(outputRoot, room);", "File.Delete(");
        Assert.Contains("string recorded = Path.Combine(kept.Path, RecordingFile.Of(recordingId));", eraser, StringComparison.Ordinal);
        Assert.Contains("File.Delete(recorded);", eraser, StringComparison.Ordinal);
        ComesBefore(stray, "using HeldRoom? held = disks.HoldTheRoomOf(request.OutputRoot, room);", "File.Delete(");
        Assert.Contains("string found = Path.Combine(held.Path, Path.GetRelativePath(room, full));", stray, StringComparison.Ordinal);
        Assert.Contains("File.Delete(found);", stray, StringComparison.Ordinal);
        ComesBefore(sessions, "using HeldRoom? held = places.HoldTheRoomOf(outputRoot, directory);", "writerFactory.Open(");
        Assert.Contains("writer = writerFactory.Open(directory, recordingId, held.Through);", sessions, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordingOnADiskThatWasFoundIsOpenedThroughTheHeldFolderAndNeverThroughALinkOrAnythingButAnOrdinaryFile()
    {
        string writer = Driver("Recording", "RecordingWriter.cs");
        string factory = Driver("Recording", "RecordingWriterFactory.cs");

        Assert.Contains("new RecordingWriter(recordingsDirectory, recordingId, through: through);", factory, StringComparison.Ordinal);
        Assert.Contains(
            "using UnixFile.PinnedEntry? pinned = reached is null ? null : UnixFile.Pin(reached);",
            writer,
            StringComparison.Ordinal);
        Assert.Contains("null => Path,", writer, StringComparison.Ordinal);
        Assert.Contains("UnixEntryKind.Missing => reached!,", writer, StringComparison.Ordinal);
        Assert.Contains("UnixEntryKind.RegularFile => pinned.Path,", writer, StringComparison.Ordinal);
        Assert.Contains("_ => throw new IOException(", writer, StringComparison.Ordinal);
        Assert.Contains(
            "Mode = pinned is { Kind: UnixEntryKind.Missing } ? FileMode.CreateNew : FileMode.Append,",
            writer,
            StringComparison.Ordinal);
        Assert.Equal(2, writer.Split("new FileStream(").Length);
        Assert.Equal(3, writer.Split("FileMode.").Length);
    }

    [Fact]
    public void AMoveHoldsTheFolderWhoseMarkItReadBeforeItCreatesPutsInPlaceOrRemovesAnythingAndDoesSoThroughIt()
    {
        string source = Driver("Recording", "RecordingMover.cs");
        string copy = source[source.IndexOf("private void Copy(", StringComparison.Ordinal)..source.IndexOf("private HeldRoom? HeldToPlaceIn(", StringComparison.Ordinal)];
        string holding = source[source.IndexOf("private HeldRoom? HeldToPlaceIn(", StringComparison.Ordinal)..source.IndexOf("private bool Lost(", StringComparison.Ordinal)];
        string[] held = copy.Split("using HeldRoom? placing = HeldToPlaceIn(move, from, to);");
        string[] asked = held[^1].Split("if (Lost(move, from, to))");

        Assert.Equal(2, held.Length);
        Assert.Equal(2, asked.Length);
        Assert.DoesNotContain("Transfer(", held[0], StringComparison.Ordinal);
        Assert.Contains("Transfer(move, source, copy);", asked[0], StringComparison.Ordinal);
        Assert.Contains("ReadBack(move, copy);", asked[0], StringComparison.Ordinal);
        Assert.Contains("if (File.Exists(placed))", asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain("File.Move(", asked[0], StringComparison.Ordinal);
        Assert.Contains("File.Move(copy, placed, overwrite: true);", asked[1], StringComparison.Ordinal);
        Assert.Equal(3, source.Split("Place(move, placing.Path, read);").Length);
        Assert.Equal(2, source.Split("UnixFile.FlushDirectory(").Length);
        Assert.Contains("UnixFile.FlushDirectory(through);", source, StringComparison.Ordinal);
        ComesBefore(holding, "if (Lost(move, from, to))", "disks.HoldTheRoomOf(move.Request.To, to);");
        ComesBefore(
            source,
            "using HeldRoom? keeping = disks.HoldTheRoomOf(from, source);",
            "opener.Remove(kept.FullName);");
        ComesBefore(
            source,
            "Replaced(request.From, request.To, from, to)",
            "RemoveIn(to, request.To, MovingFile.Of(request.RecordingId));");
        ComesBefore(source, "RemoveIn(to, request.To, MovingFile.Of(request.RecordingId));", "SweepIn(to, request.To);");
        ComesBefore(
            source,
            "disks.HoldTheRoomOf(outputRoot, directory) ?? throw new IOException(NoLongerTheDisk(outputRoot));",
            "opener.Remove(Path.Combine(held.Path, name));");
        ComesBefore(
            source,
            "using HeldRoom? held = disks.HoldTheRoomOf(outputRoot, Path.GetDirectoryName(temporary)!);",
            "logger.LogWarning(failure, \"What was copied of a recording being moved could not be removed.\");");
        Assert.Contains("&& IsHeldIn(name, directory, recording)", source, StringComparison.Ordinal);
        Assert.Contains(
            "return held is not null && File.Exists(Path.Combine(held.Path, recording));",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("opener.Remove(leftover", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AMoveReadsOnlyWhatItPinnedAndSawToBeAnOrdinaryFile()
    {
        string source = Driver("Recording", "RecordingMover.cs");
        string reading = source[
            source.IndexOf("public FileStream OpenToRead(string path)", StringComparison.Ordinal)..source.IndexOf(
                "public FileStream OpenToWrite(string path)",
                StringComparison.Ordinal)];

        Assert.Contains("using UnixFile.PinnedEntry pinned = UnixFile.Pin(path);", reading, StringComparison.Ordinal);
        Assert.Contains("UnixEntryKind.RegularFile => new FileStream(", reading, StringComparison.Ordinal);
        Assert.Contains("pinned.Path,", reading, StringComparison.Ordinal);
        Assert.Equal(2, reading.Split("new FileStream(").Length);
        Assert.Equal(3, source.Split("new FileStream(").Length);
    }

    [Fact]
    public void WhatStandsUnderANameIsToldApartBeforeItIsOpenedSoThatOnlyAnOrdinaryFileIsEverOpenedToBeRead()
    {
        string source = Driver("Ipc", "UnixFile.cs");
        int read = source.IndexOf("public UnixReading ReadRegularFile(", StringComparison.Ordinal);
        string reading = source[read..source.IndexOf("public void Dispose()", read, StringComparison.Ordinal)];
        string pinning = source[
            source.IndexOf("public static PinnedEntry Pin(", StringComparison.Ordinal)..source.IndexOf(
                "public sealed class PinnedEntry",
                StringComparison.Ordinal)];
        string reopening = source[
            source.IndexOf("private static byte[] StartOfWhatIsPinned(", StringComparison.Ordinal)..source.IndexOf(
                "private static byte[] StartOf(",
                StringComparison.Ordinal)];

        Assert.Contains("private const int PathOnly = 0x200000;", source, StringComparison.Ordinal);
        Assert.Contains("int pinned = Open(path, PathOnly | CloseOnExec | DoNotFollow(path));", pinning, StringComparison.Ordinal);
        Assert.Equal(2, pinning.Split(" Open(").Length);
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
