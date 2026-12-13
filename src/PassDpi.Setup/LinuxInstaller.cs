using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using PassDpi.Core;
using PassDpi.Core.Linux;
using PassDpi.Core.Unix;
using PassDpi.Core.Platform;
using PassDpi.Core.Validation;
using PassDpi.Engine.Zapret;
using PassDpi.Settings;

namespace PassDpi.Setup;

/// <summary>
/// Linux: runs as root (started once by the app through pkexec). Copies the binaries to /opt/passdpi, gets the
/// verified zapret2 files, writes a systemd unit, a polkit rule (the installing user may start/stop the service
/// without a password) and a menu entry, then starts the service.
/// </summary>
[SupportedOSPlatform("linux")]
public static partial class LinuxInstaller
{
    private const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Executable = ReadOnly | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    [GeneratedRegex(@"^[a-z_][a-z0-9_.-]{0,31}\$?$")] private static partial Regex UserNameRx();

    public static async Task InstallAsync(string ownerUid, ILog log, CancellationToken ct)
    {
        if (!Libc.IsRoot) throw new UnauthorizedAccessException("root rights are required.");
        if (!uint.TryParse(ownerUid, NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
            throw new ArgumentException("The owner must be a numeric user id.");
        // Started through pkexec: the user who authorised it must be the one we were told about.
        var pkexecUid = Environment.GetEnvironmentVariable("PKEXEC_UID");
        if (pkexecUid != null && pkexecUid != ownerUid)
            throw new UnauthorizedAccessException("The owner doesn't match the user who started the install.");

        foreach (var tool in new[] { "systemctl", "nft" })
            if (Exec.Find(tool) == null)
                throw new InvalidOperationException(tool == "nft"
                    ? "nftables (the 'nft' command) is not installed. Install the 'nftables' package and try again."
                    : "systemd is required.");
        if (ZapretManifest.CurrentArch == null) throw new PlatformNotSupportedException("zapret2 has no binary for this CPU.");

        var platform = HostPlatform.Current;
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");
        var runningFromInstallDir = Path.GetDirectoryName(Path.GetFullPath(source)) == AppPaths.InstallDir;
        var serviceBytes = runningFromInstallDir ? null : Installer.ReadServiceBinary(Path.GetDirectoryName(source)!)
            ?? throw new FileNotFoundException($"{AppPaths.ServiceExeName} is neither embedded in the app nor next to it.");

        // 1) Stop an existing service so its files can be replaced; keep settings.
        var existed = platform.Service.Exists();
        var wasAuto = existed && platform.Service.IsAutoStart();
        if (existed)
        {
            log.Info("Stopping existing service");
            try { platform.Service.Stop(TimeSpan.FromSeconds(20)); } catch (Exception ex) { log.Warn(ex.Message); }
        }

        // 2) Protected folders: root:root, binaries 0755, data 0700.
        platform.EnsureSecureDirectory(AppPaths.InstallDir, usersCanRead: true);
        platform.EnsureSecureDirectory(AppPaths.EngineDir, usersCanRead: true);
        platform.EnsureSecureDirectory(AppPaths.DataDir, usersCanRead: false);

        // 3) Binaries (read into memory, then write: the bytes we copy are the bytes we read).
        if (!runningFromInstallDir)
        {
            WriteFile(AppPaths.AppExePath, File.ReadAllBytes(source), Executable);
            WriteFile(AppPaths.ServiceExePath, serviceBytes!, Executable);
            log.Info("Copied PassDPI binaries to " + AppPaths.InstallDir);
        }

        // 4) Engine.
        if (!ZapretFiles.Verify(AppPaths.EngineDir, out _))
            await ZapretFiles.InstallFromGitHubAsync(AppPaths.EngineDir, log, ct).ConfigureAwait(false);
        else
            log.Info("Engine already installed and verified.");

        // 5) Settings: record the owner, keep everything else.
        var store = new SettingsStore();
        var settings = store.LoadSettings();
        settings.OwnerSid = ownerUid;
        if (settings.Sites.Count == 0) settings.Sites = SiteValidator.Defaults();
        store.SaveSettings(settings);

        // 6) systemd unit and polkit rule.
        WriteFile(AppPaths.LinuxUnitFile, System.Text.Encoding.UTF8.GetBytes(UnitFile(AppPaths.ServiceExePath)), ReadOnly);
        var user = UserName(uid);
        if (user != null && Directory.Exists(Path.GetDirectoryName(AppPaths.LinuxPolkitRule)))
        {
            WriteFile(AppPaths.LinuxPolkitRule, System.Text.Encoding.UTF8.GetBytes(PolkitRule(user)), ReadOnly);
            log.Info($"Allowed {user} to start and stop the service");
        }
        else log.Warn("No polkit rules folder; starting the service from the app will ask for a password.");
        Systemctl("daemon-reload");
        if (!existed || wasAuto) Systemctl("enable", "--quiet", AppPaths.LinuxUnitName);
        log.Info("Service registered");

        // 7) Menu entry.
        try { WriteMenuEntry(); }
        catch (Exception ex) { log.Warn($"Menu entry: {ex.Message}"); }

        Systemctl("start", AppPaths.LinuxUnitName);
        log.Info("Service started");
    }

    public static void Uninstall(ILog log)
    {
        if (!Libc.IsRoot) throw new UnauthorizedAccessException("root rights are required.");
        var platform = HostPlatform.Current;
        try { if (platform.Service.Exists()) platform.Service.Stop(TimeSpan.FromSeconds(20)); }
        catch (Exception ex) { log.Warn(ex.Message); }

        using (var engine = new ZapretEngine(AppPaths.EngineDir, log))
        {
            engine.KillOrphans(); // only processes started from our own engine folder
            engine.RemoveSystemChanges(log);
        }
        try { platform.Service.Delete(); } catch (Exception ex) { log.Warn(ex.Message); }
        platform.DeleteShortcuts(log);
        Core.Uninstall.DeleteDataDir(log);
        platform.ScheduleInstallDirRemoval(log);
    }

    internal static string UnitFile(string serviceExe) => $"""
        [Unit]
        Description=PassDPI (DPI bypass with zapret2)
        Documentation=https://github.com/hexolight/passdpi
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        ExecStart={serviceExe}
        Restart=on-failure
        RestartSec=3
        RuntimeDirectory=passdpi
        RuntimeDirectoryMode=0755
        UMask=0077
        PrivateTmp=yes
        ProtectHome=yes

        [Install]
        WantedBy=multi-user.target

        """.ReplaceLineEndings("\n");

    /// <summary>Only the named user, only this unit, only start/stop/restart.</summary>
    internal static string PolkitRule(string user)
    {
        if (!UserNameRx().IsMatch(user)) throw new ArgumentException("Unexpected user name.");
        return $$"""
            // PassDPI: lets the user who installed PassDPI start and stop its service without a password.
            polkit.addRule(function(action, subject) {
                if (action.id == "org.freedesktop.systemd1.manage-units" &&
                    action.lookup("unit") == "{{AppPaths.LinuxUnitName}}" &&
                    subject.user == "{{user}}") {
                    var verb = action.lookup("verb");
                    if (verb == "start" || verb == "stop" || verb == "restart") return polkit.Result.YES;
                }
            });

            """.ReplaceLineEndings("\n");
    }

    private static string? UserName(uint uid)
    {
        var r = Exec.TryRun("id", new[] { "-nu", uid.ToString(CultureInfo.InvariantCulture) });
        var name = r is { Ok: true } ? r.Out.Trim() : null;
        return name != null && UserNameRx().IsMatch(name) ? name : null;
    }

    private static void WriteMenuEntry()
    {
        var icon = LargestPng(Installer.ReadResource(Installer.EmbeddedIconResource));
        if (icon != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.LinuxIconFile)!);
            WriteFile(AppPaths.LinuxIconFile, icon, ReadOnly);
        }
        var desktop = $"""
            [Desktop Entry]
            Type=Application
            Name=PassDPI
            Comment=DPI bypass with automatic profile testing
            Exec={AppPaths.AppExePath}
            Icon={(icon != null ? "passdpi" : "network-wired")}
            Terminal=false
            Categories=Network;

            """.ReplaceLineEndings("\n");
        WriteFile(AppPaths.StartMenuShortcut, System.Text.Encoding.UTF8.GetBytes(desktop), ReadOnly);
        Exec.TryRun("update-desktop-database", new[] { "-q", "/usr/share/applications" }, timeoutMs: 10000);
        Exec.TryRun("gtk-update-icon-cache", new[] { "-q", "/usr/share/icons/hicolor" }, timeoutMs: 10000);
    }

    /// <summary>The biggest PNG image inside an .ico file (Vista+ icons store large sizes as PNG).</summary>
    internal static byte[]? LargestPng(byte[]? ico)
    {
        if (ico == null || ico.Length < 6) return null;
        var count = BitConverter.ToUInt16(ico, 4);
        byte[]? best = null;
        var bestSize = 0;
        for (var i = 0; i < count && 6 + 16 * (i + 1) <= ico.Length; i++)
        {
            var e = 6 + 16 * i;
            var size = ico[e] == 0 ? 256 : ico[e];
            var len = BitConverter.ToInt32(ico, e + 8);
            var off = BitConverter.ToInt32(ico, e + 12);
            if (off < 0 || len < 8 || off + len > ico.Length || size <= bestSize) continue;
            if (ico[off] != 0x89 || ico[off + 1] != (byte)'P') continue;
            best = ico[off..(off + len)];
            bestSize = size;
        }
        return best;
    }

    private static void Systemctl(params string[] args)
    {
        var r = Exec.Run("systemctl", args, timeoutMs: 60000);
        if (!r.Ok) throw new InvalidOperationException($"systemctl {string.Join(' ', args)} failed: {r.Err.Trim()}");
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
