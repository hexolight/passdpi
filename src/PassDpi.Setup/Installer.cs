using PassDpi.Core;

namespace PassDpi.Setup;

public sealed class ListLog : ILog
{
    public readonly List<string> Lines = new();
    public void Write(LogLevel level, string message) => Lines.Add($"{level}: {message}");
}

/// <summary>Install and uninstall, run once with administrator/root rights. Picks the steps for this system.</summary>
public static class Installer
{
    /// <summary>Resource name of the service binary embedded into the app by the publish script.</summary>
    public const string EmbeddedServiceResource = "PassDpi.Service.exe";

    /// <summary>Resource name of the app icon (an .ico whose largest image is a PNG), used for the Linux menu entry.</summary>
    public const string EmbeddedIconResource = "PassDpi.Icon.ico";

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <param name="owner">The user who clicked Install (Windows SID or Unix uid); only they may use the service.</param>
    /// <param name="engineFolder">Windows only: an existing GoodbyeDPI folder.</param>
    public static Task InstallAsync(string owner, string? engineFolder, ILog log, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return WindowsInstaller.InstallAsync(owner, engineFolder, log, ct);
        if (OperatingSystem.IsLinux()) return LinuxInstaller.InstallAsync(owner, log, ct);
        if (OperatingSystem.IsMacOS()) return MacInstaller.InstallAsync(owner, log, ct);
        throw new PlatformNotSupportedException();
    }

    public static void Uninstall(ILog log)
    {
        if (OperatingSystem.IsWindows()) WindowsInstaller.Uninstall(log);
        else if (OperatingSystem.IsLinux()) LinuxInstaller.Uninstall(log);
        else if (OperatingSystem.IsMacOS()) MacInstaller.Uninstall(log);
        else throw new PlatformNotSupportedException();
    }

    /// <summary>
    /// The release ships as one app file with the (trimmed) service embedded in it, so it is extracted from our own
    /// image: the same trust as the running app. Dev builds fall back to a sibling file.
    /// </summary>
    internal static byte[]? ReadServiceBinary(string sourceDir) =>
        ReadResource(EmbeddedServiceResource) ?? ReadIfExists(Path.Combine(sourceDir, AppPaths.ServiceExeName));

    internal static byte[]? ReadResource(string name)
    {
        var asm = System.Reflection.Assembly.GetEntryAssembly();
        using var s = asm?.GetManifestResourceStream(name);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[]? ReadIfExists(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
}
