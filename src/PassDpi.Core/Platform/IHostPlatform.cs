using PassDpi.Core.Native;

namespace PassDpi.Core.Platform;

/// <summary>The network Windows/Linux/macOS would route Internet traffic through right now.</summary>
/// <param name="Kind">Interface type as text (on Windows the <c>NetworkInterfaceType</c> name). Part of the network hash.</param>
/// <param name="Gateway">Default IPv4 gateway as text. Part of the network hash.</param>
/// <param name="GatewayMac">Gateway MAC as hex, or empty if it couldn't be read.</param>
public sealed record NetworkSnapshot(string Kind, string? Ssid, string Gateway, string GatewayMac, string InterfaceName, bool IsWireless);

/// <summary>PassDPI's own background service, as the operating system's service manager sees it.</summary>
public interface IServiceControl
{
    bool Exists();
    /// <summary>1 = stopped, 2 = starting, 3 = stopping, 4 = running; 0 = not installed.</summary>
    uint State();
    /// <summary>Process id of the running service, or 0.</summary>
    uint ProcessId();
    bool IsAutoStart();
    void SetAutoStart(bool auto);
    void Start();
    void Stop(TimeSpan wait);
    void Delete();
}

/// <summary>Everything the service and the UI need from the operating system, apart from the engine itself.</summary>
public interface IHostPlatform
{
    IServiceControl Service { get; }

    /// <summary>Creates or fixes a folder so that only administrators/root can write to it.</summary>
    /// <param name="usersCanRead">Binaries: users may read and run them. Data: no access for users at all.</param>
    void EnsureSecureDirectory(string path, bool usersCanRead);
    /// <summary>True when no ordinary user can write to the folder.</summary>
    bool IsDirectoryProtected(string path);

    /// <summary>Clears the system DNS cache, so a profile's DNS redirection is actually exercised. Best effort.</summary>
    void FlushDnsCache();

    NetworkSnapshot? GetPrimaryNetwork();

    /// <summary>Removes menu entries / shortcuts created by the installer.</summary>
    void DeleteShortcuts(ILog log);
    /// <summary>Removes the install folder after this process has exited (it may contain the running binaries).</summary>
    void ScheduleInstallDirRemoval(ILog log);
}

/// <summary>The platform for this process. Picked by operating system; tests may replace it.</summary>
public static class HostPlatform
{
    private static IHostPlatform? _current;

    public static IHostPlatform Current
    {
        get => _current ??= Create();
        set => _current = value;
    }

    private static IHostPlatform Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsHostPlatform();
        if (OperatingSystem.IsLinux()) return new Linux.LinuxHostPlatform();
        if (OperatingSystem.IsMacOS()) return new Mac.MacHostPlatform();
        throw new PlatformNotSupportedException("PassDPI doesn't support this operating system yet.");
    }
}
