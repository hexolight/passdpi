namespace PassDpi.Core;

/// <summary>
/// Every on-disk location PassDPI uses. These are fixed and never come from
/// user input or the control channel, so the privileged service can only ever touch these folders.
/// </summary>
public static class AppPaths
{
    public const string ServiceName = "PassDPI";
    public const string ServiceDisplayName = "PassDPI";
    public const string ServiceDescription = "Runs the DPI bypass engine with the profile that works on the current network. Controlled by the PassDPI app.";
    public const string PipeName = "PassDPI.Control.v1";

    /// <summary>systemd unit name on Linux.</summary>
    public const string LinuxUnitName = "passdpi.service";

    public static string ServiceExeName => OperatingSystem.IsWindows() ? "PassDpi.Service.exe" : "passdpi-service";
    public static string AppExeName => OperatingSystem.IsWindows() ? "PassDPI.exe" : "passdpi";

    /// <summary>
    /// Binaries, writable only by administrators/root: C:\Program Files\PassDPI on Windows, /opt/passdpi on Linux,
    /// /Library/Application Support/PassDPI on macOS.
    /// </summary>
    public static string InstallDir =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PassDPI")
        : OperatingSystem.IsMacOS() ? MacInstallDir
        : "/opt/passdpi";

    /// <summary>The engine's files (goodbyedpi.exe + WinDivert, nfqws2 + its Lua scripts, or spoofdpi).</summary>
    public static string EngineDir => Path.Combine(InstallDir, "engine");

    public static string ServiceExePath => Path.Combine(InstallDir, ServiceExeName);
    /// <summary>The installed app on Windows and Linux. On macOS the app bundle stays where the user put it.</summary>
    public static string AppExePath => Path.Combine(InstallDir, AppExeName);

    /// <summary>Settings, network memory, logs (protected): C:\ProgramData\PassDPI, /var/lib/passdpi, or Data inside the macOS install folder.</summary>
    public static string DataDir =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PassDPI")
        : OperatingSystem.IsMacOS() ? MacInstallDir + "/Data"
        : "/var/lib/passdpi";

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string NetworksFile => Path.Combine(DataDir, "networks.json");
    public static string SaltFile => Path.Combine(DataDir, "salt.bin");
    public static string LogDir => Path.Combine(DataDir, "logs");

    /// <summary>Per-user UI preferences (language/theme). Not security relevant.</summary>
    public static string UserPrefsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PassDPI");

    public static string StartMenuShortcut => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "PassDPI.lnk")
        : "/usr/share/applications/passdpi.desktop";

    // ------------------------------------------------------------------ Linux only

    /// <summary>Folder of the control socket; created by systemd (RuntimeDirectory), owned by root.</summary>
    public const string LinuxRuntimeDir = "/run/passdpi";
    public const string LinuxSocketPath = LinuxRuntimeDir + "/control.sock";
    public const string LinuxUnitFile = "/etc/systemd/system/" + LinuxUnitName;
    /// <summary>Lets only the installing user start/stop passdpi.service without a password prompt.</summary>
    public const string LinuxPolkitRule = "/etc/polkit-1/rules.d/50-passdpi.rules";
    public const string LinuxIconFile = "/usr/share/icons/hicolor/256x256/apps/passdpi.png";

    // ------------------------------------------------------------------ macOS only

    public const string MacInstallDir = "/Library/Application Support/PassDPI";
    /// <summary>
    /// Folder of the control socket, created by the service. Not /var/run: that folder is group-writable on macOS,
    /// and every folder above the socket must be writable only by root.
    /// </summary>
    public const string MacRuntimeDir = MacInstallDir + "/run";
    public const string MacSocketPath = MacRuntimeDir + "/control.sock";
    public const string MacLaunchdLabel = "com.hexolight.passdpi";
    public const string MacLaunchdPlist = "/Library/LaunchDaemons/" + MacLaunchdLabel + ".plist";

    /// <summary>Folder of the control socket on Linux and macOS.</summary>
    public static string UnixRuntimeDir => OperatingSystem.IsMacOS() ? MacRuntimeDir : LinuxRuntimeDir;
    public static string UnixSocketPath => OperatingSystem.IsMacOS() ? MacSocketPath : LinuxSocketPath;
}
