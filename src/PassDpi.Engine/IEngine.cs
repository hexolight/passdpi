using PassDpi.Core;

namespace PassDpi.Engine;

/// <summary>
/// The profiles one engine offers: base modes plus optional add-ons (DNS redirection, QUIC block), and the rules
/// for the user's own arguments. The automatic test only talks to this, never to a specific engine.
/// </summary>
public interface IProfileCatalog
{
    /// <summary>Profiles shown in the UI, lightest first.</summary>
    IReadOnlyList<EngineProfile> BuiltIn { get; }

    /// <summary>Base modes the automatic test tries, lightest first.</summary>
    IReadOnlyList<string> TestOrder { get; }

    /// <summary>Base mode tried with DNS redirection when the DNS check can't decide and nothing better is known.</summary>
    string FallbackBaseId { get; }

    /// <summary>A base mode with the given add-ons.</summary>
    EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false);

    /// <summary>The same profile plus the QUIC block (custom profiles are returned unchanged).</summary>
    EngineProfile WithQuicBlock(EngineProfile profile);

    /// <summary>A built-in profile by id, or "custom" built from <paramref name="customArgs"/>; null if unknown or invalid.</summary>
    EngineProfile? Find(string? id, string? customArgs);

    /// <summary>The user's own arguments, checked against the engine's documented flags; null with a reason if refused.</summary>
    IReadOnlyList<string>? ValidateCustomArgs(string? input, out string? error);
}

/// <summary>
/// One DPI bypass engine (GoodbyeDPI on Windows; others later): its files, its profiles and the one running
/// process. Implementations must never accept paths or command lines from outside.
/// </summary>
public interface IEngine : IDisposable
{
    string Name { get; }
    string Version { get; }
    IProfileCatalog Profiles { get; }

    /// <summary>Raised when the engine exits without being asked to (exit code).</summary>
    event Action<int>? Crashed;

    EngineProfile? Current { get; }
    bool IsRunning { get; }

    /// <summary>
    /// Null for engines that change packets for every program (GoodbyeDPI, zapret2). Engines that are a local proxy
    /// (SpoofDPI) return its address: only traffic sent through it is changed, so the tests must use it too.
    /// </summary>
    Uri? Proxy => null;

    /// <summary>True when the engine's pinned files are present and unchanged.</summary>
    bool VerifyInstalled(out string? problem);

    /// <summary>Starts the profile and waits until it works. False if it didn't start.</summary>
    Task<bool> StartAsync(EngineProfile profile, CancellationToken ct);
    void Stop();

    /// <summary>Stops leftover processes of this engine from an earlier run (for example after a crash).</summary>
    void KillOrphans();

    /// <summary>Copies of the same engine not started by PassDPI; they would distort every test.</summary>
    List<string> FindForeignEngines();

    /// <summary>Undoes what the engine changed in the system outside its folder (drivers, firewall rules, proxy settings).</summary>
    void RemoveSystemChanges(ILog log);
}
