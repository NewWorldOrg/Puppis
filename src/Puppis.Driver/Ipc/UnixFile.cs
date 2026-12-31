using System.Globalization;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Puppis.Driver.Ipc;

public enum UnixPathKind
{
    Missing,

    Socket,

    Other,

    Unreadable,
}

public readonly record struct UnixEntry(
    UnixPathKind Kind,
    UnixFileMode Permissions,
    uint UserId,
    uint GroupId
)
{
    public static readonly UnixEntry Missing = new(UnixPathKind.Missing, default, 0, 0);

    public static readonly UnixEntry Unreadable = new(UnixPathKind.Unreadable, default, 0, 0);
}

public enum UnixEntryKind
{
    Missing,

    Directory,

    RegularFile,

    Other,
}

public readonly record struct UnixReading(UnixEntryKind Kind, byte[] Bytes)
{
    public static UnixReading Of(UnixEntryKind kind) => new(kind, []);
}

public static partial class UnixFile
{
    private const int StatBufferSize = 256;

    private const uint FileTypeMask = 0xF000;
    private const uint SocketFileType = 0xC000;
    private const uint DirectoryFileType = 0x4000;
    private const uint RegularFileType = 0x8000;
    private const uint PermissionMask = 0x0FFF;

    private const int DeviceAt = 0;
    private const int InodeAt = 8;

    private const uint LeaveTheOwnerAlone = uint.MaxValue;

    private const int NoSuchEntry = 2;
    private const int Interrupted = 4;
    private const int NoSuchDeviceOrAddress = 6;
    private const int NotADirectory = 20;
    private const int TooManyLinks = 40;

    private const int ReadOnly = 0;
    private const int NoControllingTerminal = 0x100;
    private const int NonBlocking = 0x800;
    private const int CloseOnExec = 0x80000;
    private const int PathOnly = 0x200000;
    private const int FolderOnlyOnX64 = 0x10000;
    private const int FolderOnlyOnArm64 = 0x4000;
    private const int DoNotFollowOnX64 = 0x20000;
    private const int DoNotFollowOnArm64 = 0x8000;
    private const int AdviseNotNeeded = 4;

    private static readonly int[] FoldersAreNotSyncedHere = [22, 38, 95];

    public static uint CurrentUserId() => GetUserId();

    public static uint CurrentGroupId() => GetGroupId();

    public static UnixEntry Inspect(string path)
    {
        byte[] buffer = new byte[StatBufferSize];

        if (Stat(path, buffer) is not 0)
        {
            return Marshal.GetLastPInvokeError() is NoSuchEntry or NotADirectory
                ? UnixEntry.Missing
                : UnixEntry.Unreadable;
        }

        if (!TryFieldOffsets(out int modeAt, out int userAt, out int groupAt))
        {
            return UnixEntry.Unreadable;
        }

        uint mode = BitConverter.ToUInt32(buffer, modeAt);
        var permissions = (UnixFileMode)(mode & PermissionMask);

        if (!ReadsBackTheSamePermissions(path, permissions))
        {
            return UnixEntry.Unreadable;
        }

        return new UnixEntry(
            (mode & FileTypeMask) == SocketFileType ? UnixPathKind.Socket : UnixPathKind.Other,
            permissions,
            BitConverter.ToUInt32(buffer, userAt),
            BitConverter.ToUInt32(buffer, groupAt)
        );
    }

    public static bool TryGiveToGroup(string path, uint groupId, out string problem)
    {
        problem = string.Empty;

        if (Chown(path, LeaveTheOwnerAlone, groupId) is 0)
        {
            return true;
        }

        problem = Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError());

        return false;
    }

    public static bool IsTheSameEntry(string one, string other)
    {
        if (Identity(one) is not { } first || Identity(other) is not { } second)
        {
            return false;
        }

        return first == second;
    }

    public static UnixEntryKind WhatStandsAt(string path)
    {
        using PinnedEntry pinned = Pin(path);

        return pinned.Kind;
    }

    public static PinnedEntry Pin(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        int pinned = Open(path, PathOnly | CloseOnExec | DoNotFollow(path));

        if (pinned < 0)
        {
            return new PinnedEntry(WhatStandsThere(path, Marshal.GetLastPInvokeError(), UnixEntryKind.Other), -1, path);
        }

        try
        {
            return new PinnedEntry(KindBehind(pinned, path), pinned, path);
        }
        catch
        {
            _ = Close(pinned);

            throw;
        }
    }

    public sealed class PinnedEntry : IDisposable
    {
        private readonly string at;

        private int descriptor;

        internal PinnedEntry(UnixEntryKind kind, int descriptor, string at)
        {
            Kind = kind;
            this.descriptor = descriptor;
            this.at = at;
        }

        public UnixEntryKind Kind { get; }

        public string Path =>
            Volatile.Read(ref descriptor) is >= 0 and int pinned
                ? Through(pinned)
                : throw new InvalidOperationException($"Nothing is pinned at '{at}', so nothing is reached through it.");

        public void Dispose()
        {
            int pinned = Interlocked.Exchange(ref descriptor, -1);

            if (pinned >= 0)
            {
                _ = Close(pinned);
            }
        }
    }

    public static HeldFolder HoldOwnFolder(string holder, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(holder);
        RefuseAPath(name);

        int above = Open(holder, AFolderItself(holder));

        if (above < 0)
        {
            return HeldFolder.NotHeld(
                WhatStandsThere(holder, Marshal.GetLastPInvokeError(), UnixEntryKind.Missing),
                Path.Combine(holder, name)
            );
        }

        try
        {
            return HeldBelow(above, name, Path.Combine(holder, name));
        }
        finally
        {
            _ = Close(above);
        }
    }

    public sealed class HeldFolder : IDisposable
    {
        private readonly string at;

        private int descriptor;

        internal HeldFolder(UnixEntryKind kind, int descriptor, string at)
        {
            Kind = kind;
            this.descriptor = descriptor;
            this.at = at;
        }

        public UnixEntryKind Kind { get; }

        public string Path => Through(Held());

        internal static HeldFolder NotHeld(UnixEntryKind kind, string at) => new(kind, -1, at);

        public UnixReading ReadRegularFile(string name, int atMost)
        {
            RefuseAPath(name);
            ArgumentOutOfRangeException.ThrowIfNegative(atMost);

            string path = System.IO.Path.Combine(at, name);
            int pinned = OpenIn(Held(), name, PathOnly | CloseOnExec | DoNotFollow(path));

            if (pinned < 0)
            {
                return UnixReading.Of(WhatStandsThere(path, Marshal.GetLastPInvokeError(), UnixEntryKind.Other));
            }

            try
            {
                UnixEntryKind kind = KindBehind(pinned, path);

                return kind is UnixEntryKind.RegularFile
                    ? new UnixReading(kind, StartOfWhatIsPinned(pinned, atMost, path))
                    : UnixReading.Of(kind);
            }
            finally
            {
                _ = Close(pinned);
            }
        }

        public void Dispose()
        {
            int held = Interlocked.Exchange(ref descriptor, -1);

            if (held >= 0)
            {
                _ = Close(held);
            }
        }

        private int Held()
        {
            int held = Volatile.Read(ref descriptor);

            return held >= 0
                ? held
                : throw new InvalidOperationException($"'{at}' is not held as a folder, so nothing is reached through it.");
        }
    }

    public static bool ForgetCached(SafeFileHandle file) => Advise(file, 0, 0, AdviseNotNeeded) is 0;

    public static int SyncDirectory(string path)
    {
        int descriptor = Open(path, ReadOnly | CloseOnExec);

        if (descriptor < 0)
        {
            return Marshal.GetLastPInvokeError();
        }

        try
        {
            return Sync(descriptor) is 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    public static void FlushDirectory(string path)
    {
        if (SyncDirectory(path) is { } error and not 0 && !FoldersAreNotSyncedHere.Contains(error))
        {
            throw new IOException($"The folder '{path}' could not be flushed to disk (error {error}).");
        }
    }

    public static string Octal(UnixFileMode permissions) =>
        Convert.ToString((int)permissions, 8).PadLeft(4, '0');

    private static HeldFolder HeldBelow(int above, string name, string path)
    {
        int below = OpenIn(above, name, AFolderItself(path));

        if (below < 0)
        {
            return HeldFolder.NotHeld(WhatStandsThere(path, Marshal.GetLastPInvokeError(), UnixEntryKind.Other), path);
        }

        var held = new HeldFolder(UnixEntryKind.Directory, below, path);

        try
        {
            if (DeviceBehind(above, path) == DeviceBehind(below, path))
            {
                return held;
            }
        }
        catch
        {
            held.Dispose();

            throw;
        }

        held.Dispose();

        return HeldFolder.NotHeld(UnixEntryKind.Other, path);
    }

    private static void RefuseAPath(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        if (name.Contains('/', StringComparison.Ordinal) || name is "." or "..")
        {
            throw new ArgumentException($"'{name}' is a path, and an entry of a held folder is asked for by its name alone.", nameof(name));
        }
    }

    private static int AFolderItself(string path) =>
        RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => ReadOnly | CloseOnExec | FolderOnlyOnX64 | DoNotFollow(path),
            Architecture.Arm64 => ReadOnly | CloseOnExec | FolderOnlyOnArm64 | DoNotFollow(path),
            _ => throw NotOnThisArchitecture(path),
        };

    private static int DoNotFollow(string path) =>
        RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => DoNotFollowOnX64,
            Architecture.Arm64 => DoNotFollowOnArm64,
            _ => throw NotOnThisArchitecture(path),
        };

    private static IOException NotOnThisArchitecture(string path) =>
        new($"'{path}' is not opened on this architecture, where a link in its place could not be refused.");

    private static UnixEntryKind WhatStandsThere(string path, int error, UnixEntryKind whenItIsNotWhatWasAskedFor) =>
        error switch
        {
            NoSuchEntry => UnixEntryKind.Missing,
            NotADirectory or TooManyLinks or NoSuchDeviceOrAddress => whenItIsNotWhatWasAskedFor,
            _ => throw new IOException($"'{path}' could not be opened (error {error})."),
        };

    private static UnixEntryKind KindBehind(int descriptor, string path) =>
        KindOf(BitConverter.ToUInt32(StatBehind(descriptor, path, out int modeAt), modeAt));

    private static ulong DeviceBehind(int descriptor, string path) =>
        BitConverter.ToUInt64(StatBehind(descriptor, path, out _), DeviceAt);

    private static byte[] StatBehind(int descriptor, string path, out int modeAt)
    {
        byte[] buffer = new byte[StatBufferSize];

        if (!TryFieldOffsets(out modeAt, out _, out _) || StatOfOpen(descriptor, buffer) is not 0)
        {
            throw new IOException($"'{path}' was opened, but what it is could not be read.");
        }

        return buffer;
    }

    private static UnixEntryKind KindOf(uint mode) =>
        (mode & FileTypeMask) switch
        {
            DirectoryFileType => UnixEntryKind.Directory,
            RegularFileType => UnixEntryKind.RegularFile,
            _ => UnixEntryKind.Other,
        };

    private static string Through(int descriptor) =>
        string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{descriptor}");

    private static byte[] StartOfWhatIsPinned(int pinned, int atMost, string path)
    {
        int opened = Open(Through(pinned), ReadOnly | NonBlocking | NoControllingTerminal | CloseOnExec);

        if (opened < 0)
        {
            throw new IOException($"'{path}' could not be opened (error {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            return StartOf(opened, atMost, path);
        }
        finally
        {
            _ = Close(opened);
        }
    }

    private static byte[] StartOf(int descriptor, int atMost, string path)
    {
        byte[] buffer = new byte[atMost];
        int filled = 0;

        while (filled < atMost)
        {
            nint read = Read(descriptor, ref buffer[filled], atMost - filled);

            if (read is 0)
            {
                break;
            }

            filled += read > 0 ? (int)read : Unread(path, Marshal.GetLastPInvokeError());
        }

        return buffer[..filled];
    }

    private static int Unread(string path, int error) =>
        error is Interrupted ? 0 : throw new IOException($"'{path}' could not be read (error {error}).");

    private static (ulong Device, ulong Inode)? Identity(string path)
    {
        byte[] buffer = new byte[StatBufferSize];

        return TryFieldOffsets(out _, out _, out _) && Stat(path, buffer) is 0
            ? (BitConverter.ToUInt64(buffer, DeviceAt), BitConverter.ToUInt64(buffer, InodeAt))
            : null;
    }

    private static bool ReadsBackTheSamePermissions(string path, UnixFileMode permissions)
    {
        try
        {
            return File.GetUnixFileMode(path) == permissions;
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryFieldOffsets(out int modeAt, out int userAt, out int groupAt)
    {
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64:
                (modeAt, userAt, groupAt) = (24, 28, 32);

                return true;

            case Architecture.Arm64:
                (modeAt, userAt, groupAt) = (16, 24, 28);

                return true;

            default:
                (modeAt, userAt, groupAt) = (0, 0, 0);

                return false;
        }
    }

    [LibraryImport(
        "libc",
        EntryPoint = "stat",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    private static partial int Stat(string path, byte[] buffer);

    [LibraryImport(
        "libc",
        EntryPoint = "chown",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    private static partial int Chown(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUserId();

    [LibraryImport("libc", EntryPoint = "getgid")]
    private static partial uint GetGroupId();

    [LibraryImport("libc", EntryPoint = "posix_fadvise")]
    private static partial int Advise(SafeFileHandle file, long offset, long length, int advice);

    [LibraryImport(
        "libc",
        EntryPoint = "open",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    private static partial int Open(string path, int flags);

    [LibraryImport(
        "libc",
        EntryPoint = "openat",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    private static partial int OpenIn(int folder, string name, int flags);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int StatOfOpen(int descriptor, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(int descriptor, ref byte buffer, nint count);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Sync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}
