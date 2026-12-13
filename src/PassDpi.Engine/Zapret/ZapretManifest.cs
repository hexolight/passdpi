using System.Runtime.InteropServices;

namespace PassDpi.Engine.Zapret;

/// <summary>
/// The one zapret2 build PassDPI accepts on Linux. The archive hash is the one GitHub publishes for the release
/// asset; the file hashes were computed from that archive and are pinned here. Bumping the engine version is a
/// deliberate code change.
/// </summary>
public static class ZapretManifest
{
    public const string Version = "1.0.8";

    public const string ArchiveUrl = "https://github.com/bol-van/zapret2/releases/download/v1.0.8/zapret2-v1.0.8.tar.gz";
    public const string ArchiveSha256 = "FBD2C39941EEA436DCE5DF4AB51FD19163F31D6B6B49131195400CC552FE77FF";
    public const string ArchiveRoot = "zapret2-v1.0.8/";

    public const string ExeName = "nfqws2";
    public const string LibLua = "zapret-lib.lua";
    public const string AntiDpiLua = "zapret-antidpi.lua";

    public const string LicenseEntry = ArchiveRoot + "docs/LICENSE.txt";
    public const string LicenseSha256 = "D089978DD77D53CB6AA5DFF51CFDBFF617E52DD44AF1AC44A6DF02C6644F17D5";

    private static readonly Dictionary<string, (string Folder, string NfqwsSha)> Arch = new()
    {
        ["x64"] = ("linux-x86_64", "64E15C01F1C0D29F4F42F3A069DFF635D08D53DDE59CF64AAF551672E2749E32"),
        ["arm64"] = ("linux-arm64", "46D2DC2DDB20D103A3675727531068E7C98F637AE69ADD5FF4D9B0DF04915FEA"),
    };

    /// <summary>"x64"/"arm64" for this machine, or null if zapret2 has no binary PassDPI pins for it.</summary>
    public static string? CurrentArch => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        _ => null,
    };

    /// <summary>Engine-folder file name → (entry in the archive, SHA-256), for one CPU architecture.</summary>
    public static IReadOnlyDictionary<string, (string Entry, string Sha256)> FilesFor(string arch)
    {
        if (!Arch.TryGetValue(arch, out var a)) throw new PlatformNotSupportedException($"zapret2 has no pinned binary for {arch}.");
        return new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            [ExeName] = (ArchiveRoot + $"binaries/{a.Folder}/nfqws2", a.NfqwsSha),
            [LibLua] = (ArchiveRoot + "lua/zapret-lib.lua", "79046853613128D8FCBA19921A90EC91187F877EAD6B893B155C1D7F7804E74E"),
            [AntiDpiLua] = (ArchiveRoot + "lua/zapret-antidpi.lua", "FF6165A12D37915A98CAEF6462FE5BDD0138E567E447D1F65E33B5BB4E398424"),
        };
    }
}
