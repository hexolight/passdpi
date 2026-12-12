using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PassDpi.Core.Platform;

namespace PassDpi.Core.Native;

/// <summary>Windows: Service Control Manager, NTFS ACLs, dnsapi, iphlpapi/wlanapi and the Start menu.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsHostPlatform : IHostPlatform
{
    public IServiceControl Service { get; } = new WindowsServiceControl(AppPaths.ServiceName);

    public void EnsureSecureDirectory(string path, bool usersCanRead) => SecureDirectory.Ensure(path, usersCanRead);

    public bool IsDirectoryProtected(string path) => SecureDirectory.IsProtected(path);

    // ------------------------------------------------------------------ DNS

    [LibraryImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCacheNative();

    public void FlushDnsCache()
    {
        try { DnsFlushResolverCacheNative(); } catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ network

    public NetworkSnapshot? GetPrimaryNetwork()
    {
        var (nic, gateway) = FindPrimary();
        if (nic == null || gateway == null) return null;
        var wireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
        var ssid = wireless ? Wlan.TryGetSsid(nic.Id) : null;
        // Kind and Gateway are hashed into the network identity: keep their text exactly as before.
        return new NetworkSnapshot(nic.NetworkInterfaceType.ToString(), ssid, gateway.ToString(), GetGatewayMac(gateway), nic.Name, wireless);
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetBestInterface(uint destAddr, out uint index);

    /// <summary>
    /// The interface Windows would route Internet traffic through (local routing-table lookup,
    /// no packets are sent), plus its IPv4 default gateway.
    /// </summary>
    private static (NetworkInterface?, IPAddress?) FindPrimary()
    {
        // 1.1.1.1 in network byte order, only used as a routing-table key.
        var haveBest = GetBestInterface(0x01010101, out var bestIndex) == 0;

        NetworkInterface? fallback = null; IPAddress? fallbackGw = null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = nic.GetIPProperties();
            var gw = props.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            if (gw == null) continue;
            int idx;
            try { idx = props.GetIPv4Properties()?.Index ?? -1; } catch { idx = -1; }
            if (haveBest && idx == (int)bestIndex) return (nic, gw);
            fallback ??= nic; fallbackGw ??= gw;
        }
        return (fallback, fallbackGw);
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(uint destIp, uint srcIp, [Out] byte[] mac, ref int len);

    private static string GetGatewayMac(IPAddress gw)
    {
        try
        {
#pragma warning disable CS0618 // Address is fine for IPv4
            var ip = (uint)gw.Address;
#pragma warning restore CS0618
            var mac = new byte[6]; var len = mac.Length;
            return SendARP(ip, 0, mac, ref len) == 0 ? Convert.ToHexString(mac, 0, len) : "";
        }
        catch { return ""; }
    }

    /// <summary>Minimal Native Wifi (wlanapi) wrapper to read the connected SSID.</summary>
    private static unsafe partial class Wlan
    {
        [LibraryImport("wlanapi.dll")] private static partial int WlanOpenHandle(uint ver, nint res, out uint neg, out nint h);
        [LibraryImport("wlanapi.dll")] private static partial int WlanCloseHandle(nint h, nint res);
        [LibraryImport("wlanapi.dll")] private static partial void WlanFreeMemory(nint p);
        [LibraryImport("wlanapi.dll")] private static partial int WlanQueryInterface(nint h, Guid* iface, int opcode, nint res, out uint size, out nint data, nint type);

        // WLAN_CONNECTION_ATTRIBUTES: isState(4) + wlanConnectionMode(4) + strProfileName(256 wchar = 512)
        // then WLAN_ASSOCIATION_ATTRIBUTES starts with DOT11_SSID { ULONG uSSIDLength; UCHAR ucSSID[32]; }
        private const int SsidOffset = 4 + 4 + 512;

        public static string? TryGetSsid(string interfaceId)
        {
            if (!Guid.TryParse(interfaceId, out var guid)) return null;
            nint h = 0;
            try
            {
                if (WlanOpenHandle(2, 0, out _, out h) != 0) return null;
                if (WlanQueryInterface(h, &guid, 7 /*wlan_intf_opcode_current_connection*/, 0, out var size, out var data, 0) != 0)
                    return null;
                try
                {
                    if (size < SsidOffset + 36) return null;
                    var len = Marshal.ReadInt32(data, SsidOffset);
                    if (len is <= 0 or > 32) return null;
                    var bytes = new byte[len];
                    Marshal.Copy(data + SsidOffset + 4, bytes, 0, len);
                    return Encoding.UTF8.GetString(bytes);
                }
                finally { WlanFreeMemory(data); }
            }
            catch { return null; }
            finally { if (h != 0) WlanCloseHandle(h, 0); }
        }
    }

    // ------------------------------------------------------------------ uninstall

    public void DeleteShortcuts(ILog log)
    {
        try { if (File.Exists(AppPaths.StartMenuShortcut)) File.Delete(AppPaths.StartMenuShortcut); }
        catch (Exception ex) { log.Warn($"Shortcut: {ex.Message}"); }
    }

    /// <summary>
    /// The install folder holds the running exe(s), so it is removed by a detached cmd.exe
    /// after we exit. The path is a compile-time constant location, never user input.
    /// </summary>
    public void ScheduleInstallDirRemoval(ILog log)
    {
        var dir = Path.GetFullPath(AppPaths.InstallDir);
        // Safety net: only ever delete "<Program Files>\PassDPI".
        if (!dir.EndsWith(@"\PassDPI", StringComparison.OrdinalIgnoreCase) ||
            !dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase))
        {
            log.Error($"Refusing to delete unexpected path {dir}");
            return;
        }
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var script = $"for /l %i in (1,1,15) do (rmdir /s /q \"{dir}\" 2>nul & if not exist \"{dir}\" exit /b 0 & \"{ping}\" -n 2 127.0.0.1 >nul)";
        // cmd.exe does not follow the MSVCRT quoting rules ArgumentList produces, so build the raw
        // command line: /c "<script>" — cmd strips exactly the first and last quote.
        var psi = new ProcessStartInfo(cmd, "/d /c \"" + script + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        Process.Start(psi)?.Dispose();
        log.Info("Scheduled removal of the install folder.");
    }
}

/// <summary>PassDPI's service through the Service Control Manager.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsServiceControl : IServiceControl
{
    private readonly string _name;

    public WindowsServiceControl(string name) => _name = name;

    public bool Exists() => ServiceControl.Exists(_name);
    public uint State() => ServiceControl.GetState(_name);
    public uint ProcessId() => ServiceControl.GetProcessId(_name);
    public bool IsAutoStart() => ServiceControl.IsAutoStart(_name);
    public void SetAutoStart(bool auto) => ServiceControl.SetAutoStart(_name, auto);
    public void Start() => ServiceControl.Start(_name);
    public void Stop(TimeSpan wait) => ServiceControl.Stop(_name, wait);
    public void Delete() => ServiceControl.Delete(_name);
}
