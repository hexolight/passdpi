namespace PassDpi.Engine;

/// <summary>
/// What a profile does to traffic, from the GoodbyeDPI 0.2.3rc3 README and goodbyedpi.c. Every mode diverts
/// outbound port 80/443 packets with the ACK flag to user space (including the empty ACKs sent while
/// downloading); these traits are what comes on top of that.
/// </summary>
[Flags]
public enum ProfileTraits
{
    None = 0,
    /// <summary>No --max-payload: every uploaded data packet is processed too, not just small ones and handshakes.</summary>
    AllUploadData = 1,
    /// <summary>Splits the ClientHello by shrinking the TCP window; the README says --native-frag avoids this slowdown.</summary>
    WindowShrink = 2,
    /// <summary>Sends decoy packets ("Fake Request Mode"), which can break some sites.</summary>
    FakePackets = 4,
    /// <summary>Also processes and rewrites DNS packets.</summary>
    DnsRedirect = 8,
    /// <summary>Drops QUIC/HTTP3 for every site.</summary>
    BlocksQuic = 16,
}

public enum DnsMode { None, Cloudflare, Yandex }

/// <param name="Dns">Which resolver DNS queries are redirected to. GoodbyeDPI does it itself (its flags are in
/// <paramref name="Args"/>); on Linux the engine adds a firewall rule for it.</param>
public sealed record EngineProfile(string Id, string Name, IReadOnlyList<string> Args, ProfileTraits Traits = ProfileTraits.None,
    DnsMode Dns = DnsMode.None)
{
    public string ArgsText => string.Join(' ', Args);

    /// <summary>The mode without DNS/QUIC add-ons, e.g. "m5" for "m5-cfdns-q".</summary>
    public string BaseId => Id.Split('-')[0];
}

/// <summary>
/// Built-in profiles: a base mode plus optional add-ons (DNS redirection, QUIC block). Only flags documented in
/// the official README are used (https://github.com/ValdikSS/GoodbyeDPI#how-to-use). Yandex DNS on port 1253
/// comes from the bundled "2_any_country_dnsredir.cmd".
/// </summary>
public static class ProfileCatalog
{
    public const string CustomId = "custom";

    private sealed record Mode(string Id, string Label, string[] Args, ProfileTraits Traits);

    private const ProfileTraits Legacy = ProfileTraits.AllUploadData;

    // Lightest first = test order. Based on what the flags do and on measurements with tools/PassDpi.Bench:
    // no mode clearly changed the latency of normal sites, except window shrinking (-1..-3), which added
    // about 25-55 ms to each TLS handshake. Fake packets didn't add latency, but only -5 left every normal
    // site working; -7/-8/-9 made some handshakes fail.
    private static readonly Mode[] Modes =
    {
        new("l1", "Light (native-frag)", new[] { "-f", "2", "-e", "2", "--native-frag", "--max-payload" }, ProfileTraits.None),
        new("l2", "Light (reverse-frag)", new[] { "-f", "2", "-e", "2", "--reverse-frag", "--max-payload" }, ProfileTraits.None),
        new("m4", "Legacy -4 (no fragmentation)", new[] { "-4" }, Legacy),
        new("m5", "Modern -5 (auto-ttl)", new[] { "-5" }, ProfileTraits.FakePackets),
        new("m6", "Modern -6 (wrong-seq)", new[] { "-6" }, ProfileTraits.FakePackets),
        new("m7", "Modern -7 (wrong-chksum)", new[] { "-7" }, ProfileTraits.FakePackets),
        new("m8", "Modern -8 (seq+chksum)", new[] { "-8" }, ProfileTraits.FakePackets),
        new("m3", "Legacy -3", new[] { "-3" }, Legacy | ProfileTraits.WindowShrink),
        new("m2", "Legacy -2", new[] { "-2" }, Legacy | ProfileTraits.WindowShrink),
        new("m1", "Legacy -1 (most compatible)", new[] { "-1" }, Legacy | ProfileTraits.WindowShrink),
        // -9 is exactly -8 plus -q, so the test never tries it on its own: it picks -8 and adds the QUIC block if needed.
        new("m9", "Modern -9 (-8 + QUIC block)", new[] { "-9" }, ProfileTraits.FakePackets | ProfileTraits.BlocksQuic),
    };

    private static readonly Dictionary<DnsMode, (string Suffix, string Label, string[] Args)> Dns = new()
    {
        [DnsMode.None] = ("", "", Array.Empty<string>()),
        [DnsMode.Cloudflare] = ("-cfdns", " + Cloudflare DNS",
            new[] { "--dns-addr", "1.1.1.1", "--dns-port", "53", "--dnsv6-addr", "2606:4700:4700::1111", "--dnsv6-port", "53" }),
        // The non-standard port survives port-53 hijacking, but added ~90 ms to every lookup when measured.
        [DnsMode.Yandex] = ("-ydns", " + Yandex DNS :1253",
            new[] { "--dns-addr", "77.88.8.8", "--dns-port", "1253", "--dnsv6-addr", "2a02:6b8::feed:0ff", "--dnsv6-port", "1253" }),
    };

    private static readonly Dictionary<string, EngineProfile> All = BuildAll();

    /// <summary>Base modes the automatic test tries, lightest first.</summary>
    public static readonly IReadOnlyList<string> TestOrder = Modes.Where(m => m.Id != "m9").Select(m => m.Id).ToList();

    /// <summary>Profiles shown in the UI (QUIC-block add-ons are only chosen by the test), lightest first.</summary>
    public static readonly IReadOnlyList<EngineProfile> BuiltIn =
        Modes.SelectMany(m => Enum.GetValues<DnsMode>().Select(d => All[m.Id + Dns[d].Suffix])).ToList();

    /// <summary>A base mode with the given add-ons.</summary>
    public static EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false)
    {
        if (blockQuic && baseId == "m8") (baseId, blockQuic) = ("m9", false); // the README's own name for it
        if (baseId == "m9") blockQuic = false;                                // already included
        return All[baseId + Dns[dns].Suffix + (blockQuic ? "-q" : "")];
    }

    /// <summary>The same profile plus the QUIC block. Custom profiles are left exactly as the user wrote them.</summary>
    public static EngineProfile WithQuicBlock(EngineProfile p)
    {
        if (p.Id == CustomId || p.Traits.HasFlag(ProfileTraits.BlocksQuic)) return p;
        var dns = p.Id.Contains("-cfdns", StringComparison.Ordinal) ? DnsMode.Cloudflare
            : p.Id.Contains("-ydns", StringComparison.Ordinal) ? DnsMode.Yandex : DnsMode.None;
        return Get(p.BaseId, dns, blockQuic: true);
    }

    private static Dictionary<string, EngineProfile> BuildAll()
    {
        var all = new Dictionary<string, EngineProfile>(StringComparer.Ordinal);
        foreach (var m in Modes)
            foreach (var (mode, dns) in Dns)
                foreach (var quic in new[] { false, true })
                {
                    if (quic && (m.Id == "m8" || m.Id == "m9")) continue; // -8 + -q is -9; -9 already has it
                    var traits = m.Traits
                        | (mode != DnsMode.None ? ProfileTraits.DnsRedirect : 0) | (quic ? ProfileTraits.BlocksQuic : 0);
                    var args = m.Args.Concat(dns.Args).Concat(quic ? new[] { "-q" } : Array.Empty<string>()).ToList();
                    var id = m.Id + dns.Suffix + (quic ? "-q" : "");
                    all[id] = new EngineProfile(id, m.Label + dns.Label + (quic ? " + QUIC block" : ""), args, traits, mode);
                }
        return all;
    }

    public static EngineProfile? Find(string? id, string? customArgs)
    {
        if (id == null) return null;
        if (id == CustomId)
        {
            if (customArgs == null) return null;
            var parsed = ArgumentWhitelist.Validate(customArgs, out _);
            return parsed == null ? null : new EngineProfile(CustomId, "Custom", parsed);
        }
        return All.GetValueOrDefault(id);
    }
}

/// <summary><see cref="ProfileCatalog"/> (GoodbyeDPI's profiles) through the engine-neutral interface.</summary>
public sealed class GoodbyeDpiCatalog : IProfileCatalog
{
    public static readonly GoodbyeDpiCatalog Instance = new();

    private GoodbyeDpiCatalog() { }

    public IReadOnlyList<EngineProfile> BuiltIn => ProfileCatalog.BuiltIn;
    public IReadOnlyList<string> TestOrder => ProfileCatalog.TestOrder;
    public string FallbackBaseId => "m5"; // the only mode that opened blocked sites without breaking others when measured
    public EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false) => ProfileCatalog.Get(baseId, dns, blockQuic);
    public EngineProfile WithQuicBlock(EngineProfile profile) => ProfileCatalog.WithQuicBlock(profile);
    public EngineProfile? Find(string? id, string? customArgs) => ProfileCatalog.Find(id, customArgs);
    public IReadOnlyList<string>? ValidateCustomArgs(string? input, out string? error) => ArgumentWhitelist.Validate(input, out error);
}
