using System.Text.RegularExpressions;

namespace PassDpi.Engine.Zapret;

/// <summary>
/// zapret2 (nfqws2) profiles. Each mode is one strategy for HTTP (port 80) and one for TLS (port 443), built only
/// from functions in zapret-antidpi.lua and options in the zapret2 manual. DNS redirection and the QUIC block are
/// firewall rules the engine adds (zapret2 has no DNS redirection of its own); see <see cref="NftRules"/>.
/// </summary>
public sealed class ZapretCatalog : IProfileCatalog
{
    private sealed record Mode(string Id, string Label, string[] Http, string[] Tls, ProfileTraits Traits);

    private const string HttpFake = "fake:blob=fake_default_http";
    private const string TlsFake = "fake:blob=fake_default_tls";
    private const string HttpSplit = "multisplit:pos=method+2";
    private const string TlsSplit = "multisplit:pos=1,midsld";
    private const string TlsDisorder = "multidisorder:pos=1,midsld";
    private const string AutoTtl = ":ip_autottl=-1,3-20:ip6_autottl=-1,3-20";
    private const string BadSeq = ":tcp_seq=-10000:tcp_ack=-66000:tcp_ts_up";

    // Lightest first = test order. Splitting alone sends no extra packets; the fake modes send a decoy
    // ClientHello that the server must ignore (bad MD5 option, wrong sequence numbers, or a TTL too low to arrive).
    private static readonly Mode[] Modes =
    {
        new("z1", "Split", new[] { HttpSplit }, new[] { TlsSplit }, ProfileTraits.None),
        new("z2", "Disorder", new[] { "multidisorder:pos=method+2" }, new[] { TlsDisorder }, ProfileTraits.None),
        new("z3", "Fake (md5sig) + split", new[] { HttpFake + ":tcp_md5", HttpSplit }, new[] { TlsFake + ":tcp_md5", TlsSplit }, ProfileTraits.FakePackets),
        // zapret2's own default strategy (config.default).
        new("z4", "Fake (md5sig) + disorder", new[] { HttpFake + ":tcp_md5", HttpSplit },
            new[] { TlsFake + ":tcp_md5:tcp_seq=-10000", TlsDisorder }, ProfileTraits.FakePackets),
        new("z5", "Fake (bad seq) + disorder", new[] { HttpFake + BadSeq, HttpSplit }, new[] { TlsFake + BadSeq, TlsDisorder }, ProfileTraits.FakePackets),
        new("z6", "Fake (low TTL) + split", new[] { HttpFake + AutoTtl, HttpSplit }, new[] { TlsFake + AutoTtl, TlsSplit }, ProfileTraits.FakePackets),
    };

    private static readonly Dictionary<DnsMode, (string Suffix, string Label)> Dns = new()
    {
        [DnsMode.None] = ("", ""),
        [DnsMode.Cloudflare] = ("-cfdns", " + Cloudflare DNS"),
        [DnsMode.Yandex] = ("-ydns", " + Yandex DNS :1253"),
    };

    // Declared after Modes and Dns: static fields initialise in order.
    public static readonly ZapretCatalog Instance = new();

    private readonly Dictionary<string, EngineProfile> _all = new(StringComparer.Ordinal);

    private ZapretCatalog()
    {
        foreach (var m in Modes)
            foreach (var (dns, (suffix, label)) in Dns)
                foreach (var quic in new[] { false, true })
                {
                    var id = m.Id + suffix + (quic ? "-q" : "");
                    var traits = m.Traits | (dns != DnsMode.None ? ProfileTraits.DnsRedirect : 0) | (quic ? ProfileTraits.BlocksQuic : 0);
                    _all[id] = new EngineProfile(id, m.Label + label + (quic ? " + QUIC block" : ""), Strategy(m), traits, dns);
                }
        BuiltIn = Modes.SelectMany(m => Dns.Values.Select(d => _all[m.Id + d.Suffix])).ToList();
        TestOrder = Modes.Select(m => m.Id).ToList();
    }

    private static List<string> Strategy(Mode m)
    {
        var args = new List<string> { "--filter-tcp=80", "--filter-l7=http", "--payload=http_req" };
        args.AddRange(m.Http.Select(d => "--lua-desync=" + d));
        args.AddRange(new[] { "--new", "--filter-tcp=443", "--filter-l7=tls", "--payload=tls_client_hello" });
        args.AddRange(m.Tls.Select(d => "--lua-desync=" + d));
        return args;
    }

    public IReadOnlyList<EngineProfile> BuiltIn { get; }
    public IReadOnlyList<string> TestOrder { get; }
    public string FallbackBaseId => "z4";

    public EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false) => _all[baseId + Dns[dns].Suffix + (blockQuic ? "-q" : "")];

    public EngineProfile WithQuicBlock(EngineProfile p)
    {
        if (p.Traits.HasFlag(ProfileTraits.BlocksQuic)) return p;
        if (p.Id == ProfileCatalog.CustomId) return p with { Traits = p.Traits | ProfileTraits.BlocksQuic };
        return Get(p.BaseId, p.Dns, blockQuic: true);
    }

    public EngineProfile? Find(string? id, string? customArgs)
    {
        if (id == null) return null;
        if (id != ProfileCatalog.CustomId) return _all.GetValueOrDefault(id);
        var parsed = ValidateCustomArgs(customArgs, out _);
        return parsed == null ? null : new EngineProfile(ProfileCatalog.CustomId, "Custom", parsed);
    }

    public IReadOnlyList<string>? ValidateCustomArgs(string? input, out string? error) => ZapretArgumentWhitelist.Validate(input, out error);
}

/// <summary>
/// The user's own nfqws2 arguments: only profile filters and desync calls, never anything that reads a file, runs
/// Lua code or changes how nfqws2 itself runs (--lua-init, --blob=@file, --debug=@file, --user, --qnum, @config...).
/// </summary>
public static partial class ZapretArgumentWhitelist
{
    public const int MaxLength = 2000;
    public const int MaxArgs = 64;

    /// <summary>Option → value rule. Null: takes no value; "?": optional value.</summary>
    private static readonly Dictionary<string, Func<string?, bool>> Options = new(StringComparer.Ordinal)
    {
        ["--new"] = v => v == null || NameRx().IsMatch(v),
        ["--name"] = v => v != null && NameRx().IsMatch(v),
        ["--filter-l3"] = v => v is "ipv4" or "ipv6",
        ["--filter-tcp"] = v => v != null && PortsRx().IsMatch(v),
        ["--filter-udp"] = v => v != null && PortsRx().IsMatch(v),
        ["--filter-l7"] = v => v != null && ListRx().IsMatch(v),
        ["--payload"] = v => v != null && PayloadRx().IsMatch(v),
        ["--out-range"] = v => v != null && RangeRx().IsMatch(v),
        ["--in-range"] = v => v != null && RangeRx().IsMatch(v),
        ["--hostlist-domains"] = v => v != null && DomainsRx().IsMatch(v),
        ["--hostlist-exclude-domains"] = v => v != null && DomainsRx().IsMatch(v),
        ["--ipset-ip"] = v => v != null && IpsRx().IsMatch(v),
        ["--ipset-exclude-ip"] = v => v != null && IpsRx().IsMatch(v),
        ["--lua-desync"] = IsDesync,
    };

    /// <summary>Attack functions from zapret-antidpi.lua (plus "pass"). Not luaexec: that runs arbitrary Lua.</summary>
    private static readonly HashSet<string> Functions = new(StringComparer.Ordinal)
    {
        "pass", "drop", "send", "pktmod", "http_domcase", "http_hostcase", "http_methodeol", "http_unixeol",
        "synack_split", "synack", "wsize", "wssize", "tls_client_hello_clone", "syndata", "rst", "fake",
        "multisplit", "multidisorder", "multidisorder_legacy", "hostfakesplit", "fakedsplit", "fakeddisorder",
        "tcpseg", "oob", "udplen", "dht_dn",
    };

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,32}$")] private static partial Regex NameRx();
    [GeneratedRegex(@"^(\*|~?\d{1,5}(-\d{1,5})?(,~?\d{1,5}(-\d{1,5})?)*)$")] private static partial Regex PortsRx();
    [GeneratedRegex(@"^[a-z0-9_]{1,24}(,[a-z0-9_]{1,24}){0,15}$")] private static partial Regex ListRx();
    [GeneratedRegex(@"^~?[a-z0-9_]{1,24}(,[a-z0-9_]{1,24}){0,15}$")] private static partial Regex PayloadRx();
    // <mode>[<int>][(-|<)<mode>[<int>]], start optional: "a", "x", "n2-d10", "-s34228".
    [GeneratedRegex(@"^([a-z]\d{0,10}([-<][a-z]\d{0,10})?|[-<][a-z]\d{0,10})$")] private static partial Regex RangeRx();
    [GeneratedRegex(@"^[A-Za-z0-9.-]{1,253}(,[A-Za-z0-9.-]{1,253}){0,63}$")] private static partial Regex DomainsRx();
    [GeneratedRegex(@"^[0-9A-Fa-f.:/]{2,43}(,[0-9A-Fa-f.:/]{2,43}){0,63}$")] private static partial Regex IpsRx();
    // One "key=value" desync argument: no '@' (file), no quotes, no spaces.
    [GeneratedRegex(@"^[a-z0-9_]{1,24}(=[A-Za-z0-9_.,+\-~#<>/]{0,256})?$")] private static partial Regex DesyncArgRx();

    private static bool IsDesync(string? v)
    {
        if (string.IsNullOrEmpty(v)) return false;
        var parts = v.Split(':');
        if (!Functions.Contains(parts[0])) return false;
        foreach (var p in parts.Skip(1))
        {
            if (!DesyncArgRx().IsMatch(p)) return false;
            // "fool" names a Lua function to call: only the built-in fooling is allowed.
            if (p.StartsWith("fool=", StringComparison.Ordinal) || p == "fool") return false;
        }
        return true;
    }

    public static IReadOnlyList<string>? Validate(string? input, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(input)) { error = "empty"; return null; }
        if (input.Length > MaxLength) { error = "too long"; return null; }
        var tokens = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > MaxArgs) { error = "too many arguments"; return null; }
        var hasDesync = false;
        foreach (var t in tokens)
        {
            var eq = t.IndexOf('=');
            var name = eq < 0 ? t : t[..eq];
            var value = eq < 0 ? null : t[(eq + 1)..];
            if (!Options.TryGetValue(name, out var ok)) { error = $"not allowed: {name}"; return null; }
            if (!ok(value)) { error = $"invalid value for {name}"; return null; }
            hasDesync |= name == "--lua-desync";
        }
        if (!hasDesync) { error = "no --lua-desync"; return null; }
        return tokens;
    }
}
