using System.Globalization;
using System.Runtime.Versioning;
using PassDpi.Core;
using PassDpi.Core.Mac;
using PassDpi.Core.Platform;
using PassDpi.Core.Unix;
using PassDpi.Core.Validation;
using PassDpi.Engine.Spoof;
using PassDpi.Settings;

namespace PassDpi.Setup;

/// <summary>
/// macOS: runs as root (started once by the app through the administrator password dialog). Puts the service binary
/// in /Library/Application Support/PassDPI, gets the verified SpoofDPI binary, writes a launchd daemon and starts
/// it. The app itself stays where the user put it (normally /Applications).
/// </summary>
[SupportedOSPlatform("macos")]
public static class MacInstaller
{
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public static async Task InstallAsync(string ownerUid, ILog log, CancellationToken ct)
    {
        if (!Libc.IsRoot) throw new UnauthorizedAccessException("root rights are required.");
        if (!uint.TryParse(ownerUid, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid == 0)
            throw new ArgumentException("The owner must be the numeric user id of a normal user.");
        if (Exec.TryRun("id", new[] { "-nu", ownerUid }) is not { Ok: true })
            throw new ArgumentException("The owner is not a user on this Mac.");
        if (SpoofManifest.CurrentArch == null) throw new PlatformNotSupportedException("SpoofDPI has no binary for this CPU.");

        var platform = HostPlatform.Current;
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");
        var serviceBytes = Installer.ReadServiceBinary(Path.GetDirectoryName(source)!)
            ?? throw new FileNotFoundException($"{AppPaths.ServiceExeName} is neither embedded in the app nor next to it.");

        // 1) Stop an existing service so its files can be replaced; keep settings.
        var existed = platform.Service.Exists();
        var wasAuto = existed && platform.Service.IsAutoStart();
        if (existed)
        {
            log.Info("Stopping existing service");
            platform.Service.Stop(TimeSpan.FromSeconds(20));
        }
        // A spoofdpi left over from a crash would still hold the port and the proxy setting.
        using (var engine = new SpoofDpiEngine(AppPaths.EngineDir, log)) engine.KillOrphans();

        // 2) Protected folders: root:wheel, binaries 0755, data 0700.
        platform.EnsureSecureDirectory(AppPaths.InstallDir, usersCanRead: true);
        platform.EnsureSecureDirectory(AppPaths.EngineDir, usersCanRead: true);
        platform.EnsureSecureDirectory(AppPaths.DataDir, usersCanRead: false);

        // 3) Service binary (read into memory, then write: the bytes we copy are the bytes we read).
        WriteFile(AppPaths.ServiceExePath, serviceBytes, Executable);
        log.Info("Copied the PassDPI service to " + AppPaths.InstallDir);

        // 4) Engine.
        if (!SpoofFiles.Verify(AppPaths.EngineDir, out _))
            await SpoofFiles.InstallFromGitHubAsync(AppPaths.EngineDir, log, ct).ConfigureAwait(false);
        else
            log.Info("Engine already installed and verified.");

        // 5) Settings: record the owner, keep everything else.
        var store = new SettingsStore();
        var settings = store.LoadSettings();
        settings.OwnerSid = ownerUid;
        if (settings.Sites.Count == 0) settings.Sites = SiteValidator.Defaults();
        store.SaveSettings(settings);

        // 6) launchd daemon: starts at boot on a fresh install, or if it did before.
        LaunchdServiceControl.WritePlist(LaunchdServiceControl.Plist(AppPaths.ServiceExePath, runAtLoad: !existed || wasAuto));
        log.Info("Service registered");

        platform.Service.Start();
        log.Info("Service started");
    }

    public static void Uninstall(ILog log)
    {
        if (!Libc.IsRoot) throw new UnauthorizedAccessException("root rights are required.");
        var platform = HostPlatform.Current;
        try { if (platform.Service.Exists()) platform.Service.Stop(TimeSpan.FromSeconds(20)); }
        catch (Exception ex) { log.Warn(ex.Message); }

        using (var engine = new SpoofDpiEngine(AppPaths.EngineDir, log))
        {
            engine.KillOrphans(); // only processes started from our own engine folder
            engine.RemoveSystemChanges(log);
        }
        try { platform.Service.Delete(); } catch (Exception ex) { log.Warn(ex.Message); }
        platform.DeleteShortcuts(log);
        Core.Uninstall.DeleteDataDir(log);
        platform.ScheduleInstallDirRemoval(log);
    }

    /// <summary>Written next to the target first, then renamed over it, owned by root with an explicit mode.</summary>
    private static void WriteFile(string path, byte[] bytes, UnixFileMode mode)
    {
        var tmp = path + ".new";
        File.Delete(tmp);
        using (var fs = new FileStream(tmp, new FileStreamOptions
               { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode }))
            fs.Write(bytes);
        Libc.Chown(tmp, 0, 0);
        File.SetUnixFileMode(tmp, mode);
        File.Move(tmp, path, overwrite: true);
    }
}
