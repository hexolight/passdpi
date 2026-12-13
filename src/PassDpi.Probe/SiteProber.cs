using System.Diagnostics;
using System.Net;
using PassDpi.Core.Platform;
using PassDpi.Core.Protocol;

namespace PassDpi.Probe;

/// <param name="Ok">Opened in every round; a site that only opens sometimes is not "working".</param>
/// <param name="OkRounds">How many of <paramref name="Rounds"/> rounds succeeded.</param>
/// <param name="H3">The site advertises HTTP/3 (Alt-Svc header), so browsers will try QUIC.</param>
public sealed record SiteResult(string Url, bool IsControl, bool Ok, int Millis, string? Error,
    int OkRounds = 0, int Rounds = 1, bool H3 = false)
{
    public string Host => new Uri(Url).Host;
}

public sealed record ProbeResult(IReadOnlyList<SiteResult> Sites)
{
    public bool ControlOk => Sites.Where(s => s.IsControl).Any(s => s.Ok);
    public int TargetCount => Sites.Count(s => !s.IsControl);
    public int TargetOk => Sites.Count(s => !s.IsControl && s.Ok);
    /// <summary>Share of blocked-site candidates that opened. 0 if the control sites failed (we broke the connection).</summary>
    public double Score => !ControlOk || TargetCount == 0 ? 0 : (double)TargetOk / TargetCount;
    /// <summary>Share of all single attempts (every site, every round) that worked.</summary>
    public double Stability => Sites.Count == 0 ? 0 : (double)Sites.Sum(s => s.OkRounds) / Sites.Sum(s => s.Rounds);

    /// <summary>Combines rounds over the same site list; a site is Ok only if every round worked.</summary>
    public static ProbeResult Merge(IReadOnlyList<ProbeResult> rounds)
    {
        if (rounds.Count == 1) return rounds[0];
        var merged = new List<SiteResult>();
        for (var i = 0; i < rounds[0].Sites.Count; i++)
        {
            var per = rounds.Select(r => r.Sites[i]).ToList();
            var ok = per.Where(x => x.Ok).ToList();
            merged.Add(new SiteResult(per[0].Url, per[0].IsControl, ok.Count == per.Count,
                (int)(ok.Count > 0 ? ok : per).Average(x => x.Millis),
                per.FirstOrDefault(x => !x.Ok)?.Error, ok.Count, per.Count, per.Any(x => x.H3)));
        }
        return new ProbeResult(merged);
    }
}

/// <summary>
/// Opens HTTPS connections to the test sites, all in parallel. A site counts as reachable when the TLS handshake
/// completes with a certificate valid for that host and the response headers arrive; bodies are never downloaded.
/// </summary>
public static class SiteProber
{
    /// <summary>
    /// The one HttpClient used for everything. Connections are never reused ("Connection: close" and zero pool
    /// lifetime), so a result can't come from a connection opened under the previous profile.
    /// </summary>
    public static readonly HttpClient Http = CreateClient(null);

    private static readonly object ProxiedGate = new();
    private static (Uri Proxy, HttpClient Client)? _proxied;

    /// <summary>The direct client, or one that sends everything through a proxy engine (one client per address).</summary>
    public static HttpClient ClientFor(Uri? proxy)
    {
        if (proxy == null) return Http;
        lock (ProxiedGate)
        {
            if (_proxied is { } p && p.Proxy == proxy) return p.Client;
            _proxied = (proxy, CreateClient(proxy));
            return _proxied.Value.Client;
        }
    }

    private static HttpClient CreateClient(Uri? proxy)
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            PooledConnectionIdleTimeout = TimeSpan.Zero,
            AllowAutoRedirect = false,
            UseCookies = false,
            // Never the system proxy: either straight to the site, or explicitly through the engine.
            UseProxy = proxy != null,
            Proxy = proxy != null ? new WebProxy(proxy) { BypassProxyOnLocal = false } : null,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // every request has its own, shorter time limit
            DefaultRequestVersion = HttpVersion.Version11,
        };
        http.DefaultRequestHeaders.ConnectionClose = true;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PassDPI-Probe");
        return http;
    }

    /// <summary>Clears the system DNS cache so a new profile's DNS redirection is actually exercised.</summary>
    public static void FlushDns() => HostPlatform.Current.FlushDnsCache();

    /// <summary>One round: every site once, in parallel.</summary>
    public static async Task<ProbeResult> ProbeAsync(IReadOnlyList<TestSite> sites, TimeSpan timeout, CancellationToken ct,
        HttpClient? client = null) =>
        new(await Task.WhenAll(sites.Select(s => ProbeOne(client ?? Http, s, timeout, ct))).ConfigureAwait(false));

    private static async Task<SiteResult> ProbeOne(HttpClient http, TestSite site, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var sw = Stopwatch.StartNew();
        SiteResult Failed(string error) => new(site.Url, site.IsControl, false, (int)sw.ElapsedMilliseconds, error, 0, 1);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, site.Url);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var h3 = resp.Headers.TryGetValues("Alt-Svc", out var alt) && alt.Any(v => v.Contains("h3=", StringComparison.Ordinal));
            return new SiteResult(site.Url, site.IsControl, true, (int)sw.ElapsedMilliseconds, null, 1, 1, h3);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed("timeout");
        }
        catch (HttpRequestException ex)
        {
            return Failed(ex.InnerException?.GetType().Name ?? ex.HttpRequestError.ToString());
        }
    }
}
