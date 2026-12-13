using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using PassDpi.Core.Platform;
using PassDpi.Core.Unix;

namespace PassDpi.Core.Mac;

/// <summary>macOS: launchd, Unix permissions, mDNSResponder, route/arp and no menu entry (the app bundle is the entry).</summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacHostPlatform : IHostPlatform
{
    public IServiceControl Service { get; } = new LaunchdServiceControl();

    // ------------------------------------------------------------------ folders

    /// <summary>root:wheel, 0755 for binaries (users may read and run) or 0700 for data (no access).</summary>
    public void EnsureSecureDirectory(string path, bool usersCanRead) => UnixSecurity.EnsureSecureDirectory(path, usersCanRead);

    public bool IsDirectoryProtected(string path) => UnixSecurity.IsRootOnlyWritable(path);

    // ------------------------------------------------------------------ DNS

    public void FlushDnsCache()
    {
        Exec.TryRun("dscacheutil", new[] { "-flushcache" }, timeoutMs: 3000);
        Exec.TryRun("killall", new[] { "-HUP", "mDNSResponder" }, timeoutMs: 3000);
    }

    // ------------------------------------------------------------------ network

    public NetworkSnapshot? GetPrimaryNetwork()
    {
        var route = Exec.TryRun("route", new[] { "-n", "get", "default" }, timeoutMs: 3000);
        if (route is not { Ok: true } || ParseDefaultRoute(route.Out) is not { } r) return null;
        var (iface, gateway) = r;
        var wireless = IsWifi(iface);
        var ssid = wireless ? TryGetSsid(iface) : null;
        // The same Kind names as on Windows and Linux, so the network hash means the same thing everywhere.
        return new NetworkSnapshot(wireless ? "Wireless80211" : "Ethernet", ssid, gateway, GatewayMac(gateway), iface, wireless);
    }

    /// <summary>"gateway: 192.168.1.1" and "interface: en0" from <c>route -n get default</c>.</summary>
    internal static (string Iface, string Gateway)? ParseDefaultRoute(string output)
    {
        string? gw = null, iface = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("gateway:", StringComparison.Ordinal)) gw = line[8..].Trim();
            else if (line.StartsWith("interface:", StringComparison.Ordinal)) iface = line[10..].Trim();
        }
        if (gw == null || iface == null || !System.Net.IPAddress.TryParse(gw, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !IfaceRx().IsMatch(iface)) return null;
        return (iface, gw);
    }

    /// <summary>The gateway's MAC from the ARP cache (<c>arp -n</c> only reads the cache), as 12 hex digits.</summary>
    private static string GatewayMac(string gateway)
    {
        var r = Exec.TryRun("arp", new[] { "-n", gateway }, timeoutMs: 3000);
        return r is { Ok: true } ? ParseArpMac(r.Out) : "";
    }

    /// <summary>"? (192.168.1.1) at a4:2b:b0:1:2:3 on en0 ifscope [ethernet]": macOS drops leading zeros.</summary>
    internal static string ParseArpMac(string output)
    {
        var m = ArpRx().Match(output);
        if (!m.Success) return "";
        var parts = m.Groups[1].Value.Split(':');
        return string.Concat(parts.Select(p => p.PadLeft(2, '0'))).ToUpperInvariant();
    }

    private static bool IsWifi(string iface)
    {
        var r = Exec.TryRun("networksetup", new[] { "-listallhardwareports" }, timeoutMs: 5000);
        return r is { Ok: true } && WifiDevices(r.Out).Contains(iface);
    }

    /// <summary>Devices whose hardware port is Wi-Fi, from <c>networksetup -listallhardwareports</c>.</summary>
    internal static HashSet<string> WifiDevices(string output)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        string? port = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Hardware Port:", StringComparison.Ordinal)) port = line[14..].Trim();
            else if (line.StartsWith("Device:", StringComparison.Ordinal) && port is "Wi-Fi" or "AirPort")
                set.Add(line[7..].Trim());
        }
        return set;
    }

    /// <summary>Recent macOS versions hide the SSID ("&lt;redacted&gt;") from programs without location access: then null.</summary>
    private static string? TryGetSsid(string iface)
    {
        var r = Exec.TryRun("ipconfig", new[] { "getsummary", iface }, timeoutMs: 3000);
        if (r is not { Ok: true }) return null;
        return ParseSsid(r.Out);
    }

    internal static string? ParseSsid(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("SSID :", StringComparison.Ordinal)) continue;
            var ssid = line[6..].Trim();
            return ssid.Length == 0 || ssid == "<redacted>" ? null : ssid;
        }
        return null;
    }

    [GeneratedRegex(@"^[a-z]{1,10}[0-9]{0,4}$")] private static partial Regex IfaceRx();
    [GeneratedRegex(@"\sat\s([0-9a-fA-F]{1,2}(?::[0-9a-fA-F]{1,2}){5})\s")] private static partial Regex ArpRx();

    // ------------------------------------------------------------------ uninstall

    /// <summary>macOS has no menu entry to remove: the app is the bundle the user put in Applications.</summary>
    public void DeleteShortcuts(ILog log) { }

    /// <summary>
    /// Running programs can be deleted, so the folder goes right away. Then the launchd job is unloaded; when the
    /// service itself is uninstalling, that ends this process, so it comes last.
    /// </summary>
    public void ScheduleInstallDirRemoval(ILog log)
    {
        var dir = Path.GetFullPath(AppPaths.InstallDir);
        if (dir != AppPaths.MacInstallDir) { log.Error($"Refusing to delete unexpected path {dir}"); return; }
        Uninstall.TryDeleteDir(dir, log);
        Exec.TryRun("launchctl", new[] { "bootout", LaunchdServiceControl.Target }, timeoutMs: 10000);
    }
}

/// <summary>PassDPI's service as a launchd daemon in /Library/LaunchDaemons.</summary>
[SupportedOSPlatform("macos")]
public sealed partial class LaunchdServiceControl : IServiceControl
{
    public const string Target = "system/" + AppPaths.MacLaunchdLabel;

    /// <summary>Starting a loaded-but-idle daemon needs root: the app asks for the administrator password.</summary>
    internal const string StartScript =
        "/bin/launchctl bootstrap system '" + AppPaths.MacLaunchdPlist + "' 2>/dev/null; /bin/launchctl kickstart " + Target;

    public bool Exists() => File.Exists(AppPaths.MacLaunchdPlist);

    private static string? Print()
    {
        var r = Exec.TryRun("launchctl", new[] { "print", Target }, timeoutMs: 5000);
        return r is { Ok: true } ? r.Out : null;
    }

    public uint State()
    {
        if (!Exists()) return 0;
        var info = Print();
        if (info == null) return 1; // not loaded
        return ParseState(info);
    }

    /// <summary>The job's own "state = ..." line (the first one; nested blocks are indented further).</summary>
    internal static uint ParseState(string info)
    {
        var m = StateRx().Match(info);
        return !m.Success ? 1u : m.Groups[1].Value switch
        {
            "running" => 4,
            "spawn scheduled" or "spawning" => 2,
            "exiting" => 3,
            _ => 1,
        };
    }

    public uint ProcessId() => Print() is { } info ? ParsePid(info) : 0;

    internal static uint ParsePid(string info)
    {
        var m = PidRx().Match(info);
        return m.Success && uint.TryParse(m.Groups[1].Value, out var pid) ? pid : 0;
    }

    public bool IsAutoStart()
    {
        try { return Exists() && RunAtLoadRx().IsMatch(File.ReadAllText(AppPaths.MacLaunchdPlist)); }
        catch (IOException) { return false; }
    }

    /// <summary>Takes effect at the next boot (launchd reads RunAtLoad when it loads the job).</summary>
    public void SetAutoStart(bool auto)
    {
        if (!Exists()) throw new InvalidOperationException("The service is not installed.");
        WritePlist(Plist(AppPaths.ServiceExePath, auto));
    }

    public void Start()
    {
        if (Libc.IsRoot)
        {
            Exec.TryRun("launchctl", new[] { "bootstrap", "system", AppPaths.MacLaunchdPlist }, timeoutMs: 15000);
            var r = Exec.Run("launchctl", new[] { "kickstart", Target }, timeoutMs: 15000);
            if (!r.Ok) throw new InvalidOperationException($"launchctl kickstart failed: {r.Err.Trim()}");
            return;
        }
        var code = AppleScript.RunAsAdministrator(new[] { "/bin/sh", "-c", StartScript }, out var error);
        if (code == AppleScript.Cancelled) throw new OperationCanceledException("Permission was not given.");
        if (code != 0) throw new InvalidOperationException(error ?? $"exit code {code}");
    }

    /// <summary>Unloads the job, which stops the service (SIGTERM, then SIGKILL after ExitTimeOut).</summary>
    public void Stop(TimeSpan wait) =>
        Exec.TryRun("launchctl", new[] { "bootout", Target }, timeoutMs: (int)wait.TotalMilliseconds + 5000);

    /// <summary>Removes the plist. A running service keeps running until it exits or is unloaded.</summary>
    public void Delete()
    {
        if (File.Exists(AppPaths.MacLaunchdPlist)) File.Delete(AppPaths.MacLaunchdPlist);
    }

    /// <summary>
    /// The launchd job. KeepAlive restarts the service only after a crash (a signal), so a clean exit, e.g. after an
    /// uninstall, isn't undone; SuccessfulExit would imply RunAtLoad and break "start at boot: off".
    /// </summary>
    public static string Plist(string serviceExe, bool runAtLoad) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key>
            <string>{AppPaths.MacLaunchdLabel}</string>
            <key>ProgramArguments</key>
            <array>
                <string>{System.Security.SecurityElement.Escape(serviceExe)}</string>
            </array>
            <key>RunAtLoad</key>
            <{(runAtLoad ? "true" : "false")}/>
            <key>KeepAlive</key>
            <dict>
                <key>Crashed</key>
                <true/>
            </dict>
            <key>ThrottleInterval</key>
            <integer>3</integer>
            <key>ExitTimeOut</key>
            <integer>20</integer>
            <key>Umask</key>
            <integer>63</integer>
            <key>WorkingDirectory</key>
            <string>/</string>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    /// <summary>root:wheel 0644, written next to the target and renamed over it.</summary>
    public static void WritePlist(string content)
    {
        var path = AppPaths.MacLaunchdPlist;
        var tmp = path + ".new";
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.Delete(tmp);
        using (var fs = new FileStream(tmp, new FileStreamOptions
               { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode }))
            fs.Write(System.Text.Encoding.UTF8.GetBytes(content));
        Libc.Chown(tmp, 0, 0);
        File.SetUnixFileMode(tmp, mode);
        File.Move(tmp, path, overwrite: true);
    }

    [GeneratedRegex(@"^\tstate = ([a-z ]+)$", RegexOptions.Multiline)] private static partial Regex StateRx();
    [GeneratedRegex(@"^\tpid = (\d+)$", RegexOptions.Multiline)] private static partial Regex PidRx();
    [GeneratedRegex(@"<key>RunAtLoad</key>\s*<true/>")] private static partial Regex RunAtLoadRx();
}

/// <summary>
/// Runs a command as root after macOS's own administrator password dialog (osascript "do shell script ... with
/// administrator privileges"). Every argument is quoted by AppleScript's "quoted form of", so nothing in them is
/// parsed by the shell.
/// </summary>
[SupportedOSPlatform("macos")]
public static class AppleScript
{
    /// <summary>The user dismissed the password dialog (AppleScript error -128).</summary>
    public const int Cancelled = -1223;

    internal static readonly string[] Script =
    {
        "on run argv",
        // HOME of root: a single-file .NET app extracts native libraries under $HOME/.net, and a process running
        // as root must not load them from a folder the user can write to.
        "set cmd to \"/usr/bin/env HOME=/var/root DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/root/.net\"",
        "repeat with a in argv",
        "set cmd to cmd & \" \" & quoted form of (a as text)",
        "end repeat",
        "do shell script cmd with prompt \"PassDPI needs administrator rights to install, start or remove its service.\" with administrator privileges",
        "end run",
    };

    /// <summary>Exit code of the command, or <see cref="Cancelled"/>. <paramref name="error"/>: what it reported.</summary>
    public static int RunAsAdministrator(IReadOnlyList<string> argv, out string? error)
    {
        var args = new List<string>();
        foreach (var line in Script) { args.Add("-e"); args.Add(line); }
        // The first argument is a path, never an option, so osascript passes everything after it to "run".
        if (argv.Count == 0 || !argv[0].StartsWith('/')) throw new ArgumentException("The command must be an absolute path.");
        args.AddRange(argv);
        var r = Exec.Run("osascript", args, timeoutMs: 15 * 60 * 1000);
        error = null;
        if (r.Ok) return 0;
        var text = r.Err.Trim();
        if (text.Contains("(-128)", StringComparison.Ordinal)) return Cancelled;
        error = text.Length > 0 ? text : null;
        // "execution error: ... (N)": N is the command's exit code.
        var m = Regex.Match(text, @"\((\d+)\)\s*$");
        return m.Success && int.TryParse(m.Groups[1].Value, out var code) && code != 0 ? code : r.Code;
    }
}
