using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PassDpi.Probe;

public enum DnsVerdict
{
    /// <summary>The normal answers agree with the trusted ones: DNS redirection isn't needed.</summary>
    Clean,
    /// <summary>Clear signs of forged answers.</summary>
    Poisoned,
    /// <summary>Can't tell (trusted DNS unreachable, or only CDN-style differences).</summary>
    Unknown,
}

/// <param name="CloudflareOk">Plain DNS to 1.1.1.1:53 gives clean answers, so redirecting there would help.</param>
public sealed record DnsReport(DnsVerdict Verdict, bool CloudflareOk, string Detail);

/// <summary>
/// Detects DNS poisoning by comparing the normal (Windows) answers for the test sites with DNS-over-HTTPS
/// answers, which the ISP can't forge. Asks only for the configured test sites.
/// </summary>
public static class DnsCheck
{
    private static readonly string[] Doh = { "https://1.1.1.1/dns-query", "https://8.8.8.8/resolve" };
    private static readonly IPAddress Cloudflare = IPAddress.Parse("1.1.1.1");

    public static async Task<DnsReport> RunAsync(HttpClient http, IReadOnlyList<string> hosts, TimeSpan timeout, CancellationToken ct)
    {
        var results = await Task.WhenAll(hosts.Distinct().Select(async h =>
        {
            var sys = Limit(c => SystemAsync(h, c), timeout, ct);
            var trusted = Limit(c => TrustedAsync(http, h, c), timeout, ct);
            var cf = Limit(c => UdpAsync(h, Cloudflare, c), timeout, ct);
            return (Host: h, Sys: await sys.ConfigureAwait(false), Trusted: await trusted.ConfigureAwait(false), Cf: await cf.ConfigureAwait(false));
        })).ConfigureAwait(false);

        var normal = Classify(results.Select(r => (r.Host, r.Sys, r.Trusted)).ToList());
        var viaCf = Classify(results.Select(r => (r.Host, r.Cf, r.Trusted)).ToList());
        var detail = string.Join(", ", results.Select(r => $"{r.Host}: normal={Show(r.Sys)} trusted={Show(r.Trusted)}"));
        return new DnsReport(normal, viaCf == DnsVerdict.Clean, detail);
    }

    /// <summary>
    /// <paramref name="answers"/>: per host, the answers to judge and the trusted ones. null = the lookup failed
    /// or timed out, empty = "no such address". Different addresses alone prove nothing (CDNs do that).
    /// </summary>
    public static DnsVerdict Classify(IReadOnlyList<(string Host, IPAddress[]? Answer, IPAddress[]? Trusted)> answers)
    {
        var known = answers.Where(a => a.Trusted is { Length: > 0 }).ToList();
        if (known.Count == 0) return DnsVerdict.Unknown;

        foreach (var a in known)
        {
            if (a.Answer == null) continue;                                                        // timeout: not proof
            if (a.Answer.Length == 0) return DnsVerdict.Poisoned;                                  // "doesn't exist", but it does
            if (a.Answer.All(IsBogus) && !a.Trusted!.Any(IsBogus)) return DnsVerdict.Poisoned;     // 127.0.0.1, 10.x, 0.0.0.0…
        }

        // Unrelated sites all pointing at one address that is right for none of them: a block page.
        var wrong = known.Where(a => a.Answer is { Length: > 0 } && !Agrees(a.Answer, a.Trusted!)).ToList();
        if (wrong.SelectMany(a => a.Answer!.Distinct().Select(ip => (ip, Site: RegistrableName(a.Host))))
            .GroupBy(x => x.ip).Any(g => g.Select(x => x.Site).Distinct().Count() >= 2))
            return DnsVerdict.Poisoned;

        return wrong.Count == 0 && known.All(a => a.Answer != null) ? DnsVerdict.Clean : DnsVerdict.Unknown;
    }

    private static bool Agrees(IPAddress[] answer, IPAddress[] trusted) =>
        answer.Any(a => trusted.Any(t => a.Equals(t) || SameSlash16(a, t)));

    private static bool SameSlash16(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes(), y = b.GetAddressBytes();
        return x.Length == 4 && y.Length == 4 && x[0] == y[0] && x[1] == y[1];
    }

    /// <summary>Addresses that can't belong to a public website.</summary>
    internal static bool IsBogus(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.Equals(IPAddress.IPv6Any);
        return b[0] is 0 or 10 or 127 || b[0] >= 224 || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
               (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    /// <summary>Last two labels; enough to treat cdn.example.com and example.com as one site.</summary>
    private static string RegistrableName(string host) => string.Join('.', host.Split('.').TakeLast(2));

    private static string Show(IPAddress[]? a) => a == null ? "?" : a.Length == 0 ? "none" : a[0].ToString();

    private static async Task<IPAddress[]?> Limit(Func<CancellationToken, Task<IPAddress[]?>> lookup, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { return await lookup(cts.Token).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private static async Task<IPAddress[]?> SystemAsync(string host, CancellationToken ct)
    {
        try { return await System.Net.Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData) { return Array.Empty<IPAddress>(); }
    }

    private static async Task<IPAddress[]?> TrustedAsync(HttpClient http, string host, CancellationToken ct)
    {
        foreach (var server in Doh)
        {
            try
            {
                using var one = CancellationTokenSource.CreateLinkedTokenSource(ct);
                one.CancelAfter(TimeSpan.FromMilliseconds(1200)); // leaves time for the second server
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{server}?name={Uri.EscapeDataString(host)}&type=A");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
                using var resp = await http.SendAsync(req, one.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(one.Token).ConfigureAwait(false);
                if (ParseDohJson(body) is { } ips) return ips;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* try the next server */ }
        }
        return null;
    }

    internal static IPAddress[]? ParseDohJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Status", out var status) || status.GetInt32() is not (0 or 3)) return null;
        if (!doc.RootElement.TryGetProperty("Answer", out var answers)) return Array.Empty<IPAddress>();
        return answers.EnumerateArray()
            .Where(a => a.GetProperty("type").GetInt32() == 1)
            .Select(a => IPAddress.TryParse(a.GetProperty("data").GetString(), out var ip) ? ip : null)
            .OfType<IPAddress>().ToArray();
    }

    /// <summary>Plain UDP DNS query straight to one server (bypasses the Windows resolver and its cache).</summary>
    private static async Task<IPAddress[]?> UdpAsync(string host, IPAddress server, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(1, 65536);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(server, 53);
        await udp.SendAsync(BuildQuery(host, id), ct).ConfigureAwait(false);
        while (true)
        {
            var packet = (await udp.ReceiveAsync(ct).ConfigureAwait(false)).Buffer;
            if (packet.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(packet) == id) return ParseResponse(packet);
        }
    }

    internal static byte[] BuildQuery(string host, ushort id)
    {
        var q = new MemoryStream();
        q.Write(new byte[] { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (var label in host.Split('.'))
        {
            q.WriteByte((byte)label.Length);
            q.Write(Encoding.ASCII.GetBytes(label));
        }
        q.Write(new byte[] { 0, 0, 1, 0, 1 }); // end of name, type A, class IN
        return q.ToArray();
    }

    /// <summary>A records in a DNS response; null if it is malformed or an error other than "no such name".</summary>
    internal static IPAddress[]? ParseResponse(ReadOnlySpan<byte> b)
    {
        try
        {
            var rcode = b[3] & 0x0F;
            if (rcode == 3) return Array.Empty<IPAddress>();
            if (rcode != 0) return null;
            int questions = BinaryPrimitives.ReadUInt16BigEndian(b[4..]), answers = BinaryPrimitives.ReadUInt16BigEndian(b[6..]);
            var pos = 12;
            for (var i = 0; i < questions; i++) pos = SkipName(b, pos) + 4;
            var found = new List<IPAddress>();
            for (var i = 0; i < answers; i++)
            {
                pos = SkipName(b, pos);
                int type = BinaryPrimitives.ReadUInt16BigEndian(b[pos..]), len = BinaryPrimitives.ReadUInt16BigEndian(b[(pos + 8)..]);
                if (type == 1 && len == 4) found.Add(new IPAddress(b.Slice(pos + 10, 4)));
                pos += 10 + len;
            }
            return found.ToArray();
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    private static int SkipName(ReadOnlySpan<byte> b, int pos)
    {
        while (true)
        {
            if (b[pos] == 0) return pos + 1;
            if ((b[pos] & 0xC0) == 0xC0) return pos + 2; // compression pointer ends the name
            pos += b[pos] + 1;                           // always moves forward, so this can't loop forever
        }
    }
}
