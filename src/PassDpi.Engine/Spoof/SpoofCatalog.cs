using System.Globalization;
using System.Text.RegularExpressions;

namespace PassDpi.Engine.Spoof;

/// <summary>
/// SpoofDPI profiles. Each mode changes how the TLS ClientHello leaves the computer, built only from options in the
/// SpoofDPI 1.8 user guide ([desync.tls] and [desync.fake-ttl]). DNS add-ons pick the resolver SpoofDPI itself uses
/// for the sites it proxies. There is no QUIC block: programs that use the proxy never send QUIC through it.
/// </summary>
public sealed class SpoofCatalog : IProfileCatalog
{
    private sealed record Mode(string Id, string Label, string[] Args, ProfileTraits Traits);

    // Fakes that reach the server must be harmless: a sequence number far behind the real data makes the server
    // drop them (the guide's suggestion), while their low TTL lets them expire before they get there.
    // Every option is written as "--name=value": a separate "-10000" could be read as an option.
    private static readonly string[] SafeFakes = { "--desync-tls-fake-preflight=2", "--desync-tls-fake-seq-offset=-10000" };

    // Lightest first = test order. Splitting alone sends no extra packets; "disorder" only varies the TTL of the
    // pieces; the fake modes send decoy ClientHellos that expire on the way.
    private static readonly Mode[] Modes =
    {
        new("s1", "Split at SNI", new[] { "--desync-tls-split-mode=sni" }, ProfileTraits.None),
        new("s2", "Split into chunks", new[] { "--desync-tls-split-mode=chunk" }, ProfileTraits.None),
        new("s3", "Chunks + disorder", new[] { "--desync-tls-split-mode=chunk", "--desync-tls-disorder" }, ProfileTraits.None),
        new("s4", "Fake + split at SNI", new[] { "--desync-tls-split-mode=sni" }.Concat(SafeFakes).ToArray(), ProfileTraits.FakePackets),
        new("s5", "Fake + chunks + disorder",
            new[] { "--desync-tls-split-mode=chunk", "--desync-tls-disorder" }.Concat(SafeFakes).ToArray(), ProfileTraits.FakePackets),
        new("s6", "Fake copies of small chunks",
            new[] { "--desync-tls-split-mode=chunk:10", "--desync-tls-fake-stutter=1" }, ProfileTraits.FakePackets),
    };

    private static readonly Dictionary<DnsMode, (string Suffix, string Label, string[] Args)> Dns = new()
    {
        // SpoofDPI's own default is plain DNS to 8.8.8.8; "system" keeps the computer's resolver, like the other engines.
        [DnsMode.None] = ("", "", new[] { "--dns-mode=system" }),
        [DnsMode.Cloudflare] = ("-cfdns", " + Cloudflare DNS (DoH)", new[] { "--dns-mode=https", "--dns-https-url=https://1.1.1.1/dns-query" }),
        [DnsMode.Yandex] = ("-ydns", " + Yandex DNS :1253", new[] { "--dns-mode=udp", "--dns-addr=77.88.8.8:1253" }),
    };

    // Declared after Modes and Dns: static fields initialise in order.
    public static readonly SpoofCatalog Instance = new();

    private readonly Dictionary<string, EngineProfile> _all = new(StringComparer.Ordinal);

    private SpoofCatalog()
    {
        foreach (var m in Modes)
            foreach (var (dns, (suffix, label, args)) in Dns)
            {
                var id = m.Id + suffix;
                var traits = m.Traits | (dns != DnsMode.None ? ProfileTraits.DnsRedirect : 0);
                _all[id] = new EngineProfile(id, m.Label + label, m.Args.Concat(args).ToList(), traits, dns);
            }
        BuiltIn = Modes.SelectMany(m => Dns.Values.Select(d => _all[m.Id + d.Suffix])).ToList();
        TestOrder = Modes.Select(m => m.Id).ToList();
    }

    public IReadOnlyList<EngineProfile> BuiltIn { get; }
    public IReadOnlyList<string> TestOrder { get; }
    public string FallbackBaseId => "s3";

    /// <summary>The QUIC block doesn't exist here (see the class summary), so <paramref name="blockQuic"/> is ignored.</summary>
    public EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false) => _all[baseId + Dns[dns].Suffix];

    public EngineProfile WithQuicBlock(EngineProfile p) => p;

    public EngineProfile? Find(string? id, string? customArgs)
    {
        if (id == null) return null;
        if (id != ProfileCatalog.CustomId) return _all.GetValueOrDefault(id);
        var parsed = ValidateCustomArgs(customArgs, out _);
        return parsed == null ? null : new EngineProfile(ProfileCatalog.CustomId, "Custom", parsed);
    }

    public IReadOnlyList<string>? ValidateCustomArgs(string? input, out string? error) => SpoofArgumentWhitelist.Validate(input, out error);
}

/// <summary>
/// The user's own SpoofDPI options: only how packets are changed and which DNS is used. Nothing that changes where
/// SpoofDPI listens, what it configures on the system, or which file it reads (--listen-addr, --app-mode,
/// --auto-configure-network, --config, --clean, --log-level...).
/// </summary>
public static partial class SpoofArgumentWhitelist
{
    public const int MaxLength = 1000;
    public const int MaxArgs = 40;

    private sealed record Rule(bool IsSwitch, Func<string?, bool> Ok);

    private static Rule Int(long min, long max) => new(false, v =>
        long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max);

    /// <summary>On/off options: "--x" alone, or "--x=true" / "--x=false".</summary>
    private static readonly Rule Switch = new(true, v => v is null or "true" or "false");

    private static readonly Dictionary<string, Rule> Options = new(StringComparer.Ordinal)
    {
        ["--desync-tls-split-mode"] = new(false, IsSplitMode),
        ["--desync-tls-disorder"] = Switch,
        ["--desync-tls-fake-preflight"] = Int(0, 255),
        ["--desync-tls-fake-stutter"] = Int(0, 255),
        ["--desync-tls-fake-seq-offset"] = Int(-4294967295, 4294967295),
        ["--desync-tls-fake-ack-offset"] = Int(-4294967295, 4294967295),
        ["--desync-tls-fake-bad-md5sig"] = Switch,
        ["--desync-fake-ttl-default"] = Int(1, 255),
        ["--desync-fake-ttl-offset"] = Int(-128, 127),
        ["--desync-fake-ttl-min"] = Int(1, 255),
        ["--desync-fake-ttl-max"] = Int(1, 255),
        ["--desync-safe-sni"] = new(false, v => v != null && HostRx().IsMatch(v)),
        ["--dns-mode"] = new(false, v => v is "udp" or "https" or "system"),
        ["--dns-addr"] = new(false, v => v != null && DnsAddrRx().IsMatch(v)),
        ["--dns-https-url"] = new(false, v => v != null && DohRx().IsMatch(v)),
        ["--dns-timeout"] = Int(1, 65535),
        ["--tcp-timeout"] = Int(1, 3600000),
        ["--ipv6"] = new(true, v => v is "true" or "false"),
    };

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9]([A-Za-z0-9-]{0,62}))*$")] private static partial Regex HostRx();
    [GeneratedRegex(@"^(\d{1,3}(\.\d{1,3}){3}|\[[0-9A-Fa-f:]{2,39}\]):\d{1,5}$")] private static partial Regex DnsAddrRx();
    [GeneratedRegex(@"^https://[A-Za-z0-9.\-\[\]:]{1,253}(/[A-Za-z0-9._~\-/]{0,200})?$")] private static partial Regex DohRx();

    private static bool IsSplitMode(string? v)
    {
        if (v is "sni" or "random" or "first-byte" or "none" or "chunk") return true;
        return v != null && v.StartsWith("chunk:", StringComparison.Ordinal) &&
               int.TryParse(v.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 255;
    }

    /// <summary>The arguments as "--flag=value" items, ready for ArgumentList; null with a reason if refused.</summary>
    public static IReadOnlyList<string>? Validate(string? input, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(input)) { error = "empty"; return null; }
        if (input.Length > MaxLength) { error = "too long"; return null; }
        var tokens = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > MaxArgs) { error = "too many arguments"; return null; }

        var result = new List<string>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            var eq = t.IndexOf('=');
            var name = eq < 0 ? t : t[..eq];
            string? value = eq < 0 ? null : t[(eq + 1)..];
            if (!Options.TryGetValue(name, out var rule)) { error = $"not allowed: {name}"; return null; }
            if (!rule.IsSwitch && value == null)
            {
                if (i + 1 >= tokens.Length) { error = $"missing value for {name}"; return null; }
                value = tokens[++i];
            }
            if (!rule.Ok(value)) { error = $"invalid value for {name}"; return null; }
            // Always one "--name=value" item: a separate "-3" could be read as an option, and "--x false" as
            // "--x" plus a stray word.
            result.Add(value == null ? name : $"{name}={value}");
        }
        return result;
    }
}
