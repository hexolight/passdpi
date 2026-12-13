using PassDpi.Core.Protocol;
using PassDpi.Engine;

namespace PassDpi.Probe;

/// <summary>Everything the automatic test does to the outside world, so its search logic can be tested without a network.</summary>
public interface ITestEnvironment
{
    Task<bool> StartAsync(EngineProfile profile, CancellationToken ct);
    void Stop();
    /// <summary>One round over all sites, in parallel.</summary>
    Task<ProbeResult> ProbeAsync(IReadOnlyList<TestSite> sites, CancellationToken ct);
    Task<DnsReport> CheckDnsAsync(IReadOnlyList<string> hosts, CancellationToken ct);
    /// <summary>Download speed, or null if it couldn't be measured.</summary>
    Task<double?> MeasureMbpsAsync(CancellationToken ct);
    Task<bool> QuicWorksAsync(string host, CancellationToken ct);
}

public sealed class LiveTestEnvironment : ITestEnvironment
{
    private static readonly TimeSpan SiteTimeout = TimeSpan.FromSeconds(2.5);
    private readonly IEngine _engine;

    public LiveTestEnvironment(IEngine engine) => _engine = engine;

    public async Task<bool> StartAsync(EngineProfile profile, CancellationToken ct)
    {
        var ok = await _engine.StartAsync(profile, ct).ConfigureAwait(false);
        SiteProber.FlushDns(); // answers cached under the previous profile must not leak into this one
        return ok;
    }

    public void Stop()
    {
        _engine.Stop();
        SiteProber.FlushDns();
    }

    /// <summary>Through the engine when it is a running proxy (SpoofDPI); straight to the sites otherwise.</summary>
    private HttpClient Client => SiteProber.ClientFor(_engine.IsRunning ? _engine.Proxy : null);

    public Task<ProbeResult> ProbeAsync(IReadOnlyList<TestSite> sites, CancellationToken ct) =>
        SiteProber.ProbeAsync(sites, SiteTimeout, ct, Client);

    public Task<DnsReport> CheckDnsAsync(IReadOnlyList<string> hosts, CancellationToken ct) =>
        DnsCheck.RunAsync(SiteProber.Http, hosts, SiteTimeout, ct);

    public Task<double?> MeasureMbpsAsync(CancellationToken ct) => SpeedMeter.MeasureAsync(Client, ct);

    /// <summary>
    /// A proxy engine carries no QUIC: programs that use it reach sites over TCP, so there is nothing to block.
    /// </summary>
    public Task<bool> QuicWorksAsync(string host, CancellationToken ct) => _engine.Proxy != null
        ? Task.FromResult(true)
        : QuicProbe.WorksAsync(host, TimeSpan.FromSeconds(1), ct);
}
