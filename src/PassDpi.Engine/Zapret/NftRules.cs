using System.Globalization;
using System.Text;

namespace PassDpi.Engine.Zapret;

/// <summary>
/// The nftables table PassDPI adds while the engine runs. Everything lives in its own table ("inet passdpi"), so
/// other programs' rules are never touched and stopping removes it all at once. Based on the zapret2 manual's
/// POSTNAT example: only the first packets of each HTTP/HTTPS connection go to nfqws2, and packets nfqws2 sends
/// itself carry <see cref="FwMark"/> so they are not queued again.
/// </summary>
public static class NftRules
{
    public const string Family = "inet";
    public const string Table = "passdpi";
    public const int QueueNum = 200;
    public const uint FwMark = 0x40000000;
    private const int MaxPackets = 12;

    /// <summary>Resolver the DNS add-on redirects to (same servers and port as the GoodbyeDPI profiles).</summary>
    public static (string V4, string V6, int Port)? DnsTarget(DnsMode dns) => dns switch
    {
        DnsMode.Cloudflare => ("1.1.1.1", "2606:4700:4700::1111", 53),
        DnsMode.Yandex => ("77.88.8.8", "2a02:6b8::feed:0ff", 1253),
        _ => null,
    };

    /// <summary>The whole table as an "nft -f" script (deletes an old copy first, so applying it is idempotent).</summary>
    public static string Build(EngineProfile profile)
    {
        var mark = "0x" + FwMark.ToString("x8", CultureInfo.InvariantCulture);
        var queue = $"queue num {QueueNum} bypass";
        var udp = profile.Args.Any(a => a.StartsWith("--filter-udp", StringComparison.Ordinal));
        var sb = new StringBuilder();
        sb.Append($"table {Family} {Table}\ndelete table {Family} {Table}\n");
        sb.Append($"table {Family} {Table} {{\n");

        sb.Append("  chain post {\n    type filter hook postrouting priority 101; policy accept;\n");
        sb.Append("    oifname \"lo\" return\n");
        sb.Append($"    meta mark & {mark} != 0 return\n");
        sb.Append($"    tcp dport {{ 80, 443 }} ct original packets 1-{MaxPackets} {queue}\n");
        sb.Append($"    tcp dport {{ 80, 443 }} tcp flags & (fin | rst) != 0 {queue}\n");
        if (udp) sb.Append($"    udp dport 443 ct original packets 1-{MaxPackets} {queue}\n");
        sb.Append("  }\n");

        sb.Append("  chain pre {\n    type filter hook prerouting priority filter; policy accept;\n");
        sb.Append("    iifname \"lo\" return\n");
        sb.Append($"    tcp sport {{ 80, 443 }} ct reply packets 1-{MaxPackets} {queue}\n");
        sb.Append($"    tcp sport {{ 80, 443 }} tcp flags & (fin | rst) != 0 {queue}\n");
        if (udp) sb.Append($"    udp sport 443 ct reply packets 1-{MaxPackets} {queue}\n");
        sb.Append("  }\n");

        // nfqws2's own packets must skip conntrack, or NAT may drop the deliberately odd ones.
        sb.Append("  chain predefrag {\n    type filter hook output priority -401; policy accept;\n");
        sb.Append($"    meta mark & {mark} != 0 notrack\n  }}\n");

        if (profile.Traits.HasFlag(ProfileTraits.BlocksQuic))
        {
            // Rejecting (not dropping) lets browsers fall back to TCP right away.
            sb.Append("  chain quic {\n    type filter hook output priority filter; policy accept;\n");
            sb.Append("    udp dport 443 reject\n  }\n");
        }

        if (DnsTarget(profile.Dns) is { } d)
        {
            // Queries that leave this machine for port 53 go to the chosen resolver instead. The local stub
            // (systemd-resolved on 127.0.0.53) is left alone; its upstream queries are what get redirected.
            sb.Append("  chain dns {\n    type nat hook output priority -100; policy accept;\n");
            sb.Append($"    ip daddr != 127.0.0.0/8 meta l4proto {{ tcp, udp }} th dport 53 dnat ip to {d.V4}:{d.Port}\n");
            sb.Append($"    ip6 daddr != ::1 meta l4proto {{ tcp, udp }} th dport 53 dnat ip6 to [{d.V6}]:{d.Port}\n");
            sb.Append("  }\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Script that removes the table, whether or not it exists.</summary>
    public static string Delete => $"table {Family} {Table}\ndelete table {Family} {Table}\n";
}
