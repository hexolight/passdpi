using System.Runtime.InteropServices;

namespace PassDpi.Engine.Spoof;

/// <summary>
/// The one SpoofDPI build PassDPI accepts on macOS. The archive hashes are the ones GitHub publishes for the release
/// assets; the binary hashes come from the SBOM files the same release publishes next to each archive. Bumping the
/// engine version is a deliberate code change.
/// </summary>
public static class SpoofManifest
{
    public const string Version = "1.8.1";

    public const string ExeName = "spoofdpi";
    public const string LicenseEntry = "LICENSE";

    private static readonly Dictionary<string, (string Asset, string ArchiveSha, string ExeSha)> Arch = new()
    {
        ["arm64"] = ("spoofdpi_1.8.1_darwin_arm64.tar.gz",
            "3AEE46A8E23AB298CE4F5D47D7332BFB320F5B830C5E7E7874F29D28CE46F22D",
            "5C0DB840812828E1521CCCA7229E9B7DC49D032A914BEA36B16E04D5852A2A21"),
        ["x64"] = ("spoofdpi_1.8.1_darwin_x86_64.tar.gz",
            "92CD5EC40DCB1D279C359A0410AB2CA493404C3E8C0ADD0991804DB4DB000257",
            "474C0ABA5A8F035C25269342F9E1D1DFDDFE60D4303A320E89AA332272ECD126"),
    };

    /// <summary>"x64"/"arm64" for this machine, or null if SpoofDPI has no binary PassDPI pins for it.</summary>
    public static string? CurrentArch => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        _ => null,
    };

    public static (string Url, string ArchiveSha256, string ExeSha256) For(string arch)
    {
        if (!Arch.TryGetValue(arch, out var a)) throw new PlatformNotSupportedException($"SpoofDPI has no pinned binary for {arch}.");
        return ($"https://github.com/xvzc/SpoofDPI/releases/download/v{Version}/{a.Asset}", a.ArchiveSha, a.ExeSha);
    }
}
