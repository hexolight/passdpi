using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using PassDpi.Core;

namespace PassDpi.Engine.Spoof;

/// <summary>
/// Gets the pinned SpoofDPI binary into the protected engine folder and verifies it. As for the other engines,
/// every file is read into memory, hashed, and the very same bytes are written out.
/// </summary>
public static class SpoofFiles
{
    private const long MaxFile = 64 * 1024 * 1024;
    private const long MaxArchive = 64 * 1024 * 1024;

    /// <summary>True when the pinned binary exists in <paramref name="dir"/> with the right hash.</summary>
    public static bool Verify(string dir, out string? problem)
    {
        problem = null;
        var arch = SpoofManifest.CurrentArch;
        if (arch == null) { problem = "unsupported CPU architecture"; return false; }
        var path = Path.Combine(dir, SpoofManifest.ExeName);
        if (!File.Exists(path)) { problem = $"missing {SpoofManifest.ExeName}"; return false; }
        byte[] data;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > MaxFile) { problem = "spoofdpi too large"; return false; }
            data = new byte[fs.Length];
            fs.ReadExactly(data);
        }
        catch (IOException ex) { problem = $"{SpoofManifest.ExeName}: {ex.Message}"; return false; }
        if (!string.Equals(EngineFiles.Hash(data), SpoofManifest.For(arch).ExeSha256, StringComparison.OrdinalIgnoreCase))
        { problem = $"hash mismatch: {SpoofManifest.ExeName}"; return false; }
        return true;
    }

    /// <summary>Downloads this machine's pinned release archive from GitHub and installs the binary.</summary>
    [SupportedOSPlatform("macos")]
    public static async Task InstallFromGitHubAsync(string engineDir, ILog log, CancellationToken ct)
    {
        var arch = SpoofManifest.CurrentArch ?? throw new PlatformNotSupportedException("SpoofDPI has no binary for this CPU.");
        log.Info($"Downloading SpoofDPI {SpoofManifest.Version} from the official GitHub release");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PassDPI");
        var archive = await http.GetByteArrayAsync(SpoofManifest.For(arch).Url, ct).ConfigureAwait(false);
        Install(archive, arch, engineDir, log);
    }

    [SupportedOSPlatform("macos")]
    internal static void Install(byte[] archive, string arch, string engineDir, ILog log)
    {
        var (exe, license) = Extract(archive, arch);
        log.Info("Release archive SHA-256 verified");

        Directory.CreateDirectory(engineDir);
        const UnixFileMode Read = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode Exec = Read | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        WriteFile(Path.Combine(engineDir, SpoofManifest.ExeName), exe, Exec);
        if (license != null)
        {
            var dir = Path.Combine(engineDir, "licenses");
            Directory.CreateDirectory(dir);
            WriteFile(Path.Combine(dir, "LICENSE-spoofdpi.txt"), license, Read);
        }

        if (!Verify(engineDir, out var problem))
            throw new InvalidDataException($"Engine files failed verification after install: {problem}");
        log.Info($"SpoofDPI {SpoofManifest.Version} ({arch}) installed and verified");
    }

    /// <summary>Checks the archive hash, then returns the binary (checked too) and the licence text.</summary>
    internal static (byte[] Exe, byte[]? License) Extract(byte[] archive, string arch)
    {
        if (archive.LongLength > MaxArchive) throw new InvalidDataException("Release archive is too large.");
        var pinned = SpoofManifest.For(arch);
        var actual = EngineFiles.Hash(archive);
        if (!string.Equals(actual, pinned.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Release archive SHA-256 mismatch (got {actual}).");

        byte[]? exe = null, license = null;
        using var gz = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } e)
        {
            if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || e.DataStream == null) continue;
            var name = e.Name.StartsWith("./", StringComparison.Ordinal) ? e.Name[2..] : e.Name;
            if (name != SpoofManifest.ExeName && name != SpoofManifest.LicenseEntry) continue;
            if (e.Length > MaxFile) throw new InvalidDataException($"{e.Name} is too large.");
            var data = new byte[e.Length];
            e.DataStream.ReadExactly(data);
            if (name == SpoofManifest.LicenseEntry) { license = data; continue; } // text only, never run
            if (!string.Equals(EngineFiles.Hash(data), pinned.ExeSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch for {e.Name}.");
            exe = data;
        }
        return (exe ?? throw new InvalidDataException("Release archive has no spoofdpi binary."), license);
    }

    [SupportedOSPlatform("macos")]
    private static void WriteFile(string path, byte[] bytes, UnixFileMode mode)
    {
        var tmp = path + ".new";
        File.Delete(tmp);
        using (var fs = new FileStream(tmp, new FileStreamOptions
               { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode }))
            fs.Write(bytes);
        File.SetUnixFileMode(tmp, mode);
        File.Move(tmp, path, overwrite: true); // a running spoofdpi keeps its old file; the next start uses the new one
    }
}
