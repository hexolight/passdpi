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
    /// Binaries, writable only by administrators/root: C:\Program Files\PassDPI on Windows, /opt/passdpi on Linux.
    /// </summary>
    public static string InstallDir => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PassDPI")
        : "/opt/passdpi";

    /// <summary>The engine's files (goodbyedpi.exe + WinDivert, or nfqws2 + its Lua scripts).</summary>
    public static string EngineDir => Path.Combine(InstallDir, "engine");

    public static string ServiceExePath => Path.Combine(InstallDir, ServiceExeName);
    public static string AppExePath => Path.Combine(InstallDir, AppExeName);

    /// <summary>Settings, network memory, logs (protected): C:\ProgramData\PassDPI or /var/lib/passdpi.</summary>
    public static string DataDir => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PassDPI")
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
}
