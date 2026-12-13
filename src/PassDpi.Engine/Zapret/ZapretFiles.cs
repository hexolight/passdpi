using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using PassDpi.Core;

namespace PassDpi.Engine.Zapret;

/// <summary>
/// Gets the pinned zapret2 files into the protected engine folder and verifies them. As on Windows, every file is
/// read into memory, hashed, and the very same bytes are written out.
/// </summary>
public static class ZapretFiles
{
    private const long MaxFile = 8 * 1024 * 1024;
    private const long MaxArchive = 64 * 1024 * 1024;

    /// <summary>True when every pinned file exists in <paramref name="dir"/> with the right hash.</summary>
    public static bool Verify(string dir, out string? problem)
    {
        problem = null;
        var arch = ZapretManifest.CurrentArch;
        if (arch == null) { problem = "unsupported CPU architecture"; return false; }
        foreach (var (name, (_, sha)) in ZapretManifest.FilesFor(arch))
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) { problem = $"missing {name}"; return false; }
            byte[] data;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length > MaxFile) { problem = $"{name} too large"; return false; }
                data = new byte[fs.Length];
                fs.ReadExactly(data);
            }
            catch (IOException ex) { problem = $"{name}: {ex.Message}"; return false; }
            if (!string.Equals(EngineFiles.Hash(data), sha, StringComparison.OrdinalIgnoreCase))
            { problem = $"hash mismatch: {name}"; return false; }
        }
        return true;
    }

    /// <summary>Downloads the pinned release archive from GitHub and installs this machine's files.</summary>
    [SupportedOSPlatform("linux")]
    public static async Task InstallFromGitHubAsync(string engineDir, ILog log, CancellationToken ct)
    {
        log.Info($"Downloading zapret2 {ZapretManifest.Version} from the official GitHub release");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PassDPI");
        var archive = await http.GetByteArrayAsync(ZapretManifest.ArchiveUrl, ct).ConfigureAwait(false);
        Install(archive, engineDir, log);
    }

    [SupportedOSPlatform("linux")]
    internal static void Install(byte[] archive, string engineDir, ILog log)
    {
        var arch = ZapretManifest.CurrentArch ?? throw new PlatformNotSupportedException("zapret2 has no binary for this CPU.");
        var (files, license) = Extract(archive, arch);
        log.Info("Release archive SHA-256 verified");

        Directory.CreateDirectory(engineDir);
        const UnixFileMode Read = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode Exec = Read | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        foreach (var (name, bytes) in files)
            WriteFile(Path.Combine(engineDir, name), bytes, name == ZapretManifest.ExeName ? Exec : Read);
        if (license != null)
        {
            var dir = Path.Combine(engineDir, "licenses");
            Directory.CreateDirectory(dir);
            WriteFile(Path.Combine(dir, "LICENSE-zapret2.txt"), license, Read);
        }

        if (!Verify(engineDir, out var problem))
            throw new InvalidDataException($"Engine files failed verification after install: {problem}");
        log.Info($"zapret2 {ZapretManifest.Version} ({arch}) installed and verified");
    }

    /// <summary>Checks the archive hash, then returns the pinned files (each checked too) and the licence.</summary>
    internal static (Dictionary<string, byte[]> Files, byte[]? License) Extract(byte[] archive, string arch)
    {
        if (archive.LongLength > MaxArchive) throw new InvalidDataException("Release archive is too large.");
        var actual = EngineFiles.Hash(archive);
        if (!string.Equals(actual, ZapretManifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Release archive SHA-256 mismatch (got {actual}).");

        var wanted = ZapretManifest.FilesFor(arch);
        var byEntry = wanted.ToDictionary(kv => kv.Value.Entry, kv => kv.Key, StringComparer.Ordinal);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[]? license = null;

        using var gz = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } e)
        {
            if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || e.DataStream == null) continue;
            var isLicense = e.Name == ZapretManifest.LicenseEntry;
            if (!byEntry.TryGetValue(e.Name, out var name) && !isLicense) continue;
            if (e.Length > MaxFile) throw new InvalidDataException($"{e.Name} is too large.");
            var data = new byte[e.Length];
            e.DataStream.ReadExactly(data);
            if (isLicense)
            {
                if (string.Equals(EngineFiles.Hash(data), ZapretManifest.LicenseSha256, StringComparison.OrdinalIgnoreCase)) license = data;
                continue;
            }
            if (!string.Equals(EngineFiles.Hash(data), wanted[name!].Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch for {e.Name}.");
            files[name!] = data;
        }
        var missing = wanted.Keys.Except(files.Keys).ToList();
        if (missing.Count > 0) throw new InvalidDataException("Release archive is missing " + string.Join(", ", missing));
        return (files, license);
    }

    [SupportedOSPlatform("linux")]
    private static void WriteFile(string path, byte[] bytes, UnixFileMode mode)
    {
        var tmp = path + ".new";
        File.Delete(tmp);
        using (var fs = new FileStream(tmp, new FileStreamOptions
               { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode }))
            fs.Write(bytes);
        File.SetUnixFileMode(tmp, mode);
        File.Move(tmp, path, overwrite: true); // a running nfqws2 keeps its old inode; the next start uses the new file
    }
}
