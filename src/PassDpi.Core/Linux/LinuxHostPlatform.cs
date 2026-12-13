using System.Globalization;
using System.Runtime.Versioning;
using PassDpi.Core.Platform;

namespace PassDpi.Core.Linux;

/// <summary>Linux: systemd, Unix permissions, systemd-resolved, /proc and a .desktop menu entry.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxHostPlatform : IHostPlatform
{
    public IServiceControl Service { get; } = new SystemdServiceControl(AppPaths.LinuxUnitName);

    // ------------------------------------------------------------------ folders

    /// <summary>root:root, 0755 for binaries (users may read and run) or 0700 for data (no access).</summary>
    public void EnsureSecureDirectory(string path, bool usersCanRead)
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
    public bool IsDirectoryProtected(string path) => IsRootOnlyWritable(path);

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

    // ------------------------------------------------------------------ DNS

    /// <summary>systemd-resolved keeps a cache; other setups (plain /etc/resolv.conf) usually don't cache.</summary>
    public void FlushDnsCache()
    {
        Exec.TryRun("resolvectl", new[] { "flush-caches" }, timeoutMs: 3000);
    }

    // ------------------------------------------------------------------ network

    public NetworkSnapshot? GetPrimaryNetwork()
    {
        var route = DefaultRoute();
        if (route == null) return null;
        var (iface, gateway) = route.Value;
        var wireless = Directory.Exists($"/sys/class/net/{iface}/wireless") || Directory.Exists($"/sys/class/net/{iface}/phy80211");
        var ssid = wireless ? TryGetSsid(iface) : null;
        // The same Kind names as on Windows, so the network hash means the same thing everywhere.
        return new NetworkSnapshot(wireless ? "Wireless80211" : "Ethernet", ssid, gateway, GatewayMac(gateway, iface), iface, wireless);
    }

    /// <summary>The IPv4 default route with the lowest metric, from /proc/net/route.</summary>
    internal static (string Iface, string Gateway)? DefaultRoute(string routeFile = "/proc/net/route")
    {
        try { return ParseDefaultRoute(File.ReadAllLines(routeFile)); }
        catch (IOException) { return null; }
    }

    internal static (string Iface, string Gateway)? ParseDefaultRoute(IEnumerable<string> lines)
    {
        (string, string)? best = null;
        var bestMetric = int.MaxValue;
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (f.Length < 7 || f[1] != "00000000") continue;
            if (!uint.TryParse(f[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags) || (flags & 0x3) != 0x3) continue; // UP | GATEWAY
            if (!uint.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var gw) || gw == 0) continue;
            if (!int.TryParse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var metric)) metric = 0;
            if (metric >= bestMetric) continue;
            bestMetric = metric;
            // The kernel prints the address in host byte order (little-endian on every platform we support).
            best = (f[0], $"{gw & 0xFF}.{(gw >> 8) & 0xFF}.{(gw >> 16) & 0xFF}.{gw >> 24}");
        }
        return best;
    }

    /// <summary>The gateway's MAC from the kernel's ARP table (no packets are sent).</summary>
    private static string GatewayMac(string gateway, string iface)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/net/arp").Skip(1))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length >= 6 && f[0] == gateway && f[5] == iface && f[3] != "00:00:00:00:00:00")
                    return f[3].Replace(":", "").ToUpperInvariant();
            }
        }
        catch (IOException) { }
        return "";
    }

    private static string? TryGetSsid(string iface)
    {
        // "iw dev wlan0 link" works without root; NetworkManager's nmcli is the fallback.
        var iw = Exec.TryRun("iw", new[] { "dev", iface, "link" }, timeoutMs: 3000);
        if (iw is { Ok: true })
            foreach (var line in iw.Out.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("SSID:", StringComparison.Ordinal)) return t[5..].Trim();
            }
        var nm = Exec.TryRun("nmcli", new[] { "-t", "-f", "ACTIVE,SSID", "dev", "wifi" }, timeoutMs: 3000);
        if (nm is { Ok: true })
            foreach (var line in nm.Out.Split('\n'))
                if (line.StartsWith("yes:", StringComparison.Ordinal)) return line[4..].Replace("\\:", ":");
        return null;
    }

    // ------------------------------------------------------------------ uninstall

    public void DeleteShortcuts(ILog log)
    {
        foreach (var f in new[] { AppPaths.StartMenuShortcut, AppPaths.LinuxIconFile })
        {
            try { if (File.Exists(f)) File.Delete(f); }
            catch (Exception ex) { log.Warn($"Menu entry: {ex.Message}"); }
        }
        Exec.TryRun("update-desktop-database", new[] { "-q", "/usr/share/applications" }, timeoutMs: 10000);
    }

    /// <summary>On Linux running programs can be deleted, so the folder goes right away.</summary>
    public void ScheduleInstallDirRemoval(ILog log)
    {
        var dir = Path.GetFullPath(AppPaths.InstallDir);
        if (dir != "/opt/passdpi") { log.Error($"Refusing to delete unexpected path {dir}"); return; }
        Uninstall.TryDeleteDir(dir, log);
    }
}

/// <summary>PassDPI's service through systemctl.</summary>
[SupportedOSPlatform("linux")]
public sealed class SystemdServiceControl : IServiceControl
{
    private readonly string _unit;

    public SystemdServiceControl(string unit) => _unit = unit;

    private Dictionary<string, string> Show()
    {
        var r = Exec.TryRun("systemctl", new[] { "show", _unit, "--no-pager", "-p", "LoadState", "-p", "ActiveState", "-p", "MainPID", "-p", "UnitFileState" }, timeoutMs: 5000);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r is not { Ok: true }) return map;
        foreach (var line in r.Out.Split('\n'))
        {
            var i = line.IndexOf('=');
            if (i > 0) map[line[..i]] = line[(i + 1)..].Trim();
        }
        return map;
    }

    public bool Exists() => Show().GetValueOrDefault("LoadState") == "loaded";

    public uint State()
    {
        var s = Show();
        if (s.GetValueOrDefault("LoadState") != "loaded") return 0;
        return s.GetValueOrDefault("ActiveState") switch
        {
            "active" or "reloading" => 4,
            "activating" => 2,
            "deactivating" => 3,
            _ => 1,
        };
    }

    public uint ProcessId() => uint.TryParse(Show().GetValueOrDefault("MainPID"), out var pid) ? pid : 0;

    public bool IsAutoStart() => Show().GetValueOrDefault("UnitFileState") == "enabled";

    public void SetAutoStart(bool auto) => Check(Exec.Run("systemctl", new[] { auto ? "enable" : "disable", "--quiet", _unit }));

    /// <summary>Works for the installing user too: the polkit rule written by the installer allows exactly this.</summary>
    public void Start() => Check(Exec.Run("systemctl", new[] { "start", "--no-block", "--no-ask-password", _unit }));

    public void Stop(TimeSpan wait) =>
        Check(Exec.Run("systemctl", new[] { "stop", "--no-ask-password", _unit }, timeoutMs: (int)wait.TotalMilliseconds + 5000));

    /// <summary>Removes the unit and the polkit rule. A running service keeps running until it exits by itself.</summary>
    public void Delete()
    {
        Exec.TryRun("systemctl", new[] { "disable", "--quiet", _unit });
        foreach (var f in new[] { AppPaths.LinuxUnitFile, AppPaths.LinuxPolkitRule })
            if (File.Exists(f)) File.Delete(f);
        Exec.TryRun("systemctl", new[] { "daemon-reload" });
    }

    private static void Check(Exec.Result r)
    {
        if (!r.Ok) throw new InvalidOperationException($"systemctl failed: {r.Err.Trim()}");
    }
}
