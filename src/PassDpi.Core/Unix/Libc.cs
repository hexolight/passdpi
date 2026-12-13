using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PassDpi.Core.Unix;

/// <summary>
/// The few libc calls .NET has no API for, on Linux and macOS. Every struct read here has a fixed layout on x64 and
/// arm64; where Linux and macOS differ, each has its own code path.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public static partial class Libc
{
    [LibraryImport("libc", EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "getuid")]
    public static partial uint GetUserId();

    [LibraryImport("libc", EntryPoint = "chown", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int ChownNative(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillNative(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int StatxNative(int dirfd, string path, int flags, uint mask, byte* buffer);

    // macOS: plain "lstat" is the 64-bit-inode version on arm64; on x64 that version is exported as "lstat$INODE64".
    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int LstatArm64(string path, byte* buffer);

    [LibraryImport("libc", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int LstatX64(string path, byte* buffer);

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxMode = 0x2, StatxUid = 0x8, StatxGid = 0x10;

    public const int SigTerm = 15;

    public static bool IsRoot => GetEffectiveUserId() == 0;

    public static void Chown(string path, uint uid, uint gid)
    {
        if (ChownNative(path, uid, gid) != 0)
            throw new IOException($"chown {path} failed (errno {Marshal.GetLastPInvokeError()})");
    }

    /// <summary>Sends a signal; false if the process doesn't exist (any more).</summary>
    public static bool Signal(int pid, int signal) => pid > 0 && KillNative(pid, signal) == 0;

    /// <summary>Owner, group and mode of a path without following a final symlink; null if it doesn't exist.</summary>
    public static unsafe (uint Uid, uint Gid, uint Mode)? Stat(string path)
    {
        var buf = stackalloc byte[256];
        if (OperatingSystem.IsMacOS())
        {
            // struct stat (64-bit inodes): st_dev i32 @0, st_mode u16 @4, st_nlink u16 @6, st_ino u64 @8,
            // st_uid u32 @16, st_gid u32 @20. 144 bytes in total.
            var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? LstatArm64(path, buf) : LstatX64(path, buf);
            if (rc != 0) return null;
            return (*(uint*)(buf + 16), *(uint*)(buf + 20), *(ushort*)(buf + 4));
        }
        // struct statx is 256 bytes with a fixed layout: stx_uid at 20, stx_gid at 24, stx_mode (u16) at 28.
        if (StatxNative(AtFdCwd, path, AtSymlinkNoFollow, StatxMode | StatxUid | StatxGid, buf) != 0) return null;
        return (*(uint*)(buf + 20), *(uint*)(buf + 24), *(ushort*)(buf + 28));
    }

    /// <summary>Process id and user id of the process at the other end of a connected Unix socket.</summary>
    public static (int Pid, uint Uid) PeerCredentials(System.Net.Sockets.Socket socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            // SOL_LOCAL (0): LOCAL_PEERCRED (1) gives struct xucred { u_int cr_version; uid_t cr_uid; ... },
            // LOCAL_PEERPID (2) the pid.
            Span<byte> cred = stackalloc byte[76];
            var n = socket.GetRawSocketOption(0, 1, cred);
            if (n < 8 || BitConverter.ToUInt32(cred[..4]) != 0) throw new IOException("LOCAL_PEERCRED returned unexpected data.");
            Span<byte> pid = stackalloc byte[4];
            if (socket.GetRawSocketOption(0, 2, pid) < 4) throw new IOException("LOCAL_PEERPID returned too little data.");
            return (BitConverter.ToInt32(pid), BitConverter.ToUInt32(cred[4..8]));
        }
        // Linux: SOL_SOCKET (1), SO_PEERCRED (17): struct ucred { pid_t pid; uid_t uid; gid_t gid; }.
        Span<byte> ucred = stackalloc byte[12];
        var len = socket.GetRawSocketOption(1, 17, ucred);
        if (len < 12) throw new IOException("SO_PEERCRED returned too little data.");
        return (BitConverter.ToInt32(ucred[..4]), BitConverter.ToUInt32(ucred[4..8]));
    }
}

/// <summary>Root-only folders, the same rules on Linux and macOS.</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public static class UnixSecurity
{
    /// <summary>root-owned, 0755 for binaries (users may read and run) or 0700 for data (no access).</summary>
    public static void EnsureSecureDirectory(string path, bool usersCanRead)
    {
        if (!Libc.IsRoot) throw new UnauthorizedAccessException("root is required.");
        var st = Libc.Stat(path);
        if (st != null && (st.Value.Mode & 0xF000) != 0x4000) // not a directory (a symlink or file planted there)
            throw new IOException($"{path} exists and is not a directory.");
        Directory.CreateDirectory(path);
        Libc.Chown(path, 0, 0);
        File.SetUnixFileMode(path, usersCanRead
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
              UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The folder and every folder above it are owned by root and not writable by group or others.</summary>
    public static bool IsRootOnlyWritable(string path)
    {
        var dir = Path.GetFullPath(path);
        while (true)
        {
            var st = Libc.Stat(dir);
            if (st == null) return false;
            var (uid, _, mode) = st.Value;
            if (uid != 0) return false;
            // A sticky world-writable parent (like /tmp) is still unsafe for us: refuse it too.
            if ((mode & 0x12) != 0) return false; // S_IWGRP | S_IWOTH
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir) return true;
            dir = parent;
        }
    }
}
