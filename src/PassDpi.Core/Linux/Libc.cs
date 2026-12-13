using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PassDpi.Core.Linux;

/// <summary>The few libc calls .NET has no API for. Every struct used here has the same layout on x64 and arm64.</summary>
[SupportedOSPlatform("linux")]
public static partial class Libc
{
    [LibraryImport("libc", EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "getuid")]
    public static partial uint GetUserId();

    [LibraryImport("libc", EntryPoint = "chown", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int ChownNative(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int StatxNative(int dirfd, string path, int flags, uint mask, byte* buffer);

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxMode = 0x2, StatxUid = 0x8, StatxGid = 0x10;

    public static bool IsRoot => GetEffectiveUserId() == 0;

    public static void Chown(string path, uint uid, uint gid)
    {
        if (ChownNative(path, uid, gid) != 0)
            throw new IOException($"chown {path} failed (errno {Marshal.GetLastPInvokeError()})");
    }

    /// <summary>Owner, group and mode of a path without following a final symlink; null if it doesn't exist.</summary>
    public static unsafe (uint Uid, uint Gid, uint Mode)? Stat(string path)
    {
        // struct statx is 256 bytes with a fixed layout: stx_uid at 20, stx_gid at 24, stx_mode (u16) at 28.
        var buf = stackalloc byte[256];
        if (StatxNative(AtFdCwd, path, AtSymlinkNoFollow, StatxMode | StatxUid | StatxGid, buf) != 0) return null;
        return (*(uint*)(buf + 20), *(uint*)(buf + 24), *(ushort*)(buf + 28));
    }

    /// <summary>
    /// Credentials of the process at the other end of a connected Unix socket (SO_PEERCRED: pid, uid, gid).
    /// </summary>
    public static (int Pid, uint Uid, uint Gid) PeerCredentials(System.Net.Sockets.Socket socket)
    {
        Span<byte> cred = stackalloc byte[12];
        var n = socket.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred);
        if (n < 12) throw new IOException("SO_PEERCRED returned too little data.");
        return (BitConverter.ToInt32(cred[..4]), BitConverter.ToUInt32(cred[4..8]), BitConverter.ToUInt32(cred[8..12]));
    }
}
