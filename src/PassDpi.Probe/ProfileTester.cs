using System.Diagnostics;
using PassDpi.Core;
using PassDpi.Core.Protocol;
using PassDpi.Engine;

namespace PassDpi.Probe;

public enum TestOutcome { Found, NoBlocking, AllFailed, TimeLimit, NoInternet, EngineBroken, Cancelled }

public sealed record TestReport(TestOutcome Outcome, EngineProfile? Best, double Score, string Message);

/// <param name="NetworkKey">Identifies the network for the baseline cache; null = don't cache.</param>
/// <param name="Custom">The user's own profile, tried last.</param>
/// <param name="MeasureSpeed">False for automatic retries, so they never download anything.</param>
public sealed record TestRequest(IReadOnlyList<TestSite> Sites, TestPriority Priority, string? NetworkKey = null,
    EngineProfile? Custom = null, bool MeasureSpeed = true);

/// <summary>One tested profile.</summary>
/// <param name="Clean">Every control site that reliably opens without the engine still opens with it.</param>
/// <param name="LatencyLoss">How much slower normal sites open than with the engine off, in percent.</param>
/// <param name="DownloadLoss">How much slower downloads are, in percent; null if not measured.</param>
public sealed record Candidate(EngineProfile Profile, ProbeResult Result, bool Clean, double LatencyLoss, double? DownloadLoss = null)
{
    /// <summary>The larger of the known losses.</summary>
    public double LossPercent => Math.Max(LatencyLoss, DownloadLoss ?? 0);
    public double Score => Result.Score;
    /// <summary>Opens every blocked site and breaks nothing.</summary>
    public bool Suitable => Clean && Score >= 1.0;
}

/// <summary>
/// The automatic test. Measures a baseline with the engine off (cached for a few minutes), decides whether DNS
/// redirection is needed, tries the base modes from lightest to heaviest within a time limit, and adds the QUIC
/// block only if QUIC to an opened site is blocked. Always leaves the engine stopped; the caller applies the winner.
/// </summary>
public sealed class ProfileTester
{
    /// <summary>Slowdown above which a suitable profile isn't accepted right away. With the engine off, latency alone varied by about ±10% between runs.</summary>
    public const double MaxLossPercent = 20;
    /// <summary>Smaller differences in slowdown are noise: the lighter profile (tried first) keeps its place.</summary>
    private const double LossTiePercent = 10;
    private const double StabilityTie = 0.02;
    private const int ExtraAfterSlow = 2;
    private const int MaxSpeedChecks = 3; // plus one for the baseline
    private const int BaselineRounds = 2;

    private readonly ITestEnvironment _env;
    private readonly ILog _log;
    private readonly IProfileCatalog _catalog;
    private Baseline? _cache;

    public TimeSpan BaselineLifetime { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan VerifyRetryDelay { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan? TimeLimitOverride { get; init; }

    private sealed record Baseline(string Key, DateTime AtUtc, ProbeResult Probe, DnsReport Dns, double? Mbps, bool SpeedTried);

    /// <param name="catalog">The engine's profiles; GoodbyeDPI's by default.</param>
    public ProfileTester(ITestEnvironment env, ILog log, IProfileCatalog? catalog = null)
    {
        _env = env;
        _log = log;
        _catalog = catalog ?? GoodbyeDpiCatalog.Instance;
    }

    public static TimeSpan TimeLimit(TestPriority p) => TimeSpan.FromSeconds(p == TestPriority.Speed ? 30 : 60);

    /// <summary>
    /// Rounds each profile must pass. Measured: -9 broke 20-60% of connections to some sites; 2 rounds let it
    /// through by luck, 3 caught it every time.
    /// </summary>
    public static int Rounds(TestPriority p) => p == TestPriority.Speed ? 3 : 5;

    public async Task<TestReport> RunAsync(TestRequest req, Action<TestProgress> progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var limit = TimeLimitOverride ?? TimeLimit(req.Priority);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(limit);
        var token = limited.Token;

        Candidate? best = null;
        double baselineScore = 0;
        int tried = 0, total = 0;
        var timedOut = false;
        try
        {
            // 1) Baseline with the engine off: is there Internet, and is anything actually blocked?
            _env.Stop();
            progress(new TestProgress { ProfileId = "baseline", Phase = "Running", EtaSeconds = (int)limit.TotalSeconds });
            var baseline = await GetBaselineAsync(req, token).ConfigureAwait(false);
            if (!baseline.Probe.ControlOk)
                return new TestReport(TestOutcome.NoInternet, null, 0, "Control sites are unreachable even without the engine. Check your Internet connection.");

            // A "control" site that never opens without the engine is actually blocked here (a common
            // misconfiguration): test it as a target, otherwise a profile that fails it would look perfect.
            var blockedControls = baseline.Probe.Sites.Where(s => s.IsControl && s.OkRounds == 0).Select(s => s.Url).ToHashSet();
            foreach (var u in blockedControls)
                _log.Warn($"Control site {new Uri(u).Host} is blocked on this network; testing it as a target. Unmark it as Control in Sites.");
            var sites = req.Sites.Select(s => blockedControls.Contains(s.Url) ? new TestSite { Url = s.Url } : s).ToList();
            var off = new ProbeResult(baseline.Probe.Sites.Select(s => blockedControls.Contains(s.Url) ? s with { IsControl = false } : s).ToList());
            var healthy = off.Sites.Where(s => s.IsControl && s.Ok).Select(s => s.Url).ToHashSet();
            baselineScore = off.Score;
            if (off.Score >= 1.0)
                return new TestReport(TestOutcome.NoBlocking, null, 1, "All test sites open without the engine. No DPI blocking detected on this network.");

            // 2) Candidates, lightest first. DNS redirection only if the normal DNS answers are forged.
            var dns = baseline.Dns.Verdict != DnsVerdict.Poisoned ? DnsMode.None
                : baseline.Dns.CloudflareOk ? DnsMode.Cloudflare : DnsMode.Yandex;
            var queue = _catalog.TestOrder.Select(id => _catalog.Get(id, dns)).ToList();
            if (req.Custom != null) queue.Add(req.Custom);
            total = queue.Count;

            int speedChecks = 0, started = 0, extraLeft = -1;
            var speedOk = req.MeasureSpeed && baseline.Mbps != null;
            var searchStart = clock.Elapsed;
            var fallbackAdded = false;

            for (var i = 0; i < queue.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = queue[i];
                progress(new TestProgress
                {
                    Index = i + 1, Total = queue.Count, ProfileId = p.Id, ProfileName = p.Name, Phase = "Running",
                    EtaSeconds = Eta(clock.Elapsed, searchStart, i, queue.Count, limit),
                });

                var c = await TryAsync(p).ConfigureAwait(false);
                tried = i + 1;
                if (c == null)
                {
                    // If the very first profile can't even start, the driver/engine is broken: don't waste time.
                    if (started == 0 && i == 0)
                        return new TestReport(TestOutcome.EngineBroken, null, 0, "GoodbyeDPI could not start (WinDivert driver failed to load or files are invalid). See the log.");
                    continue;
                }
                if (best == null || IsBetter(c, best, req.Priority)) best = c;

                // 3) When to stop (speed priority only; compatibility priority compares everything).
                if (req.Priority == TestPriority.Speed)
                {
                    if (c.Suitable && c.LossPercent <= MaxLossPercent) break;
                    if (extraLeft > 0 && --extraLeft == 0) break;
                    if (c.Suitable && extraLeft < 0)
                    {
                        extraLeft = ExtraAfterSlow;
                        _log.Info($"{p.Name} works but looks {c.LossPercent:0}% slower than the baseline; trying up to {ExtraAfterSlow} more.");
                    }
                }

                // The DNS check couldn't decide and something is still blocked: give DNS redirection one chance.
                if (i == queue.Count - 1 && !fallbackAdded && dns == DnsMode.None &&
                    baseline.Dns.Verdict == DnsVerdict.Unknown && best.Score < 1.0)
                {
                    fallbackAdded = true;
                    var mode = best.Score > 0 && best.Profile.Id != ProfileCatalog.CustomId ? best.Profile.BaseId : _catalog.FallbackBaseId;
                    queue.Add(_catalog.Get(mode, DnsMode.Cloudflare));
                    queue.Add(_catalog.Get(mode, DnsMode.Yandex));
                    total = queue.Count;
                    _log.Info("DNS check was inconclusive and some sites are still blocked; also trying DNS redirection.");
                }
            }

            // 4) QUIC block only if QUIC to an opened site is blocked while QUIC in general works. The engine doesn't
            //    touch QUIC unless -q is set, so this is measured with the engine off.
            if (best is { Score: > 0 } && best.Score > baselineScore)
            {
                var chosen = best.Profile;
                if (await QuicBlockedAsync(best.Result, token).ConfigureAwait(false))
                    chosen = _catalog.WithQuicBlock(chosen);
                best = best with { Profile = chosen };
            }

            async Task<Candidate?> TryAsync(EngineProfile p)
            {
                if (!await _env.StartAsync(p, token).ConfigureAwait(false))
                {
                    progress(new TestProgress { Index = tried + 1, Total = total, ProfileId = p.Id, ProfileName = p.Name, Phase = "Result", Score = 0, Message = "engine failed to start" });
                    return null;
                }
                started++;
                try
                {
                    var rounds = new List<ProbeResult>();
                    for (var r = 0; r < Rounds(req.Priority); r++)
                    {
                        rounds.Add(await _env.ProbeAsync(sites, token).ConfigureAwait(false));
                        // More rounds can only lower the result, so stop as soon as it can't win any more.
                        if (CannotWin(ProbeResult.Merge(rounds), healthy, best)) break;
                    }
                    var merged = ProbeResult.Merge(rounds);
                    var clean = IsClean(merged, healthy);
                    var latencyLoss = LatencyLoss(off, merged, healthy);

                    // Single short downloads are very noisy (with -5: 65, 69, 99 and 102 Mbps), so one slow result
                    // is measured once more and the better one counts.
                    double? mbps = null, downloadLoss = null;
                    var contender = clean && merged.Score > baselineScore && (best == null || !best.Clean || merged.Score >= best.Score);
                    for (var n = 0; n < 2 && contender && speedOk && speedChecks < MaxSpeedChecks &&
                                    clock.Elapsed < limit - TimeSpan.FromSeconds(6); n++)
                    {
                        speedChecks++;
                        var m = await _env.MeasureMbpsAsync(token).ConfigureAwait(false);
                        if (m == null) { speedOk = false; break; } // refused or failed: no more transfers in this test
                        mbps = Math.Max(mbps ?? 0, m.Value);
                        downloadLoss = Math.Max(0, (1 - mbps.Value / baseline.Mbps!.Value) * 100);
                        if (downloadLoss <= MaxLossPercent) break;
                    }

                    LogResult(p.Name + (clean ? "" : " [breaks normal sites]"), merged,
                        $" | slowdown: latency {latencyLoss:0}%" + (mbps != null ? $", download {downloadLoss:0}% ({mbps:0} Mbps)" : ""));
                    progress(new TestProgress
                    {
                        Index = tried + 1, Total = total, ProfileId = p.Id, ProfileName = p.Name, Phase = "Result",
                        Score = merged.Score, Ok = merged.TargetOk, Count = merged.TargetCount,
                        Message = merged.ControlOk ? null : "control sites failed",
                    });
                    return new Candidate(p, merged, clean, latencyLoss, downloadLoss);
                }
                finally { _env.Stop(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TestReport(TestOutcome.Cancelled, null, 0, "Test cancelled.");
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            _log.Warn($"Time limit of {limit.TotalSeconds:0} s reached after {tried}/{total} profiles; using the best result so far.");
        }
        finally
        {
            _env.Stop(); // never leave a half-tested profile running
        }

        _log.Info($"Test took {clock.Elapsed.TotalSeconds:0.0} s, {tried}/{total} profiles tried.");
        if (best == null || best.Score <= baselineScore)
            return timedOut
                ? new TestReport(TestOutcome.TimeLimit, null, 0, $"No working profile found within {limit.TotalSeconds:0} s ({tried}/{total} tried). The engine was left off.")
                : new TestReport(TestOutcome.AllFailed, null, 0, "No profile improved access on this network. The engine was left off so your connection is unchanged.");

        if (!best.Clean)
            _log.Warn($"No profile was both effective and harmless; {best.Profile.Name} also breaks some normal sites.");
        return new TestReport(TestOutcome.Found, best.Profile, best.Score,
            $"Best profile: {best.Profile.Name} ({best.Result.TargetOk}/{best.Result.TargetCount} sites{(best.Clean ? "" : ", breaks some normal sites")}).");
    }

    /// <summary>Quick check of the current state (used after a network change): one round, and one more only if it isn't good enough.</summary>
    public async Task<ProbeResult> VerifyAsync(IReadOnlyList<TestSite> sites, Func<ProbeResult, bool> goodEnough, CancellationToken ct)
    {
        SiteProber.FlushDns();
        for (var attempt = 1; ; attempt++)
        {
            var r = await _env.ProbeAsync(sites, ct).ConfigureAwait(false);
            LogResult($"Verify {attempt}/2", r);
            if (attempt == 2 || goodEnough(r)) return r;
            // Right after a network change things are often not up yet; two checks in the same instant would be one check.
            await Task.Delay(VerifyRetryDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks the current state and tells "the profile doesn't work" apart from "there is no Internet". If even the
    /// control sites fail with the engine on, they are tried once more with it off (only the engine could explain a
    /// difference). In that case the engine is left stopped; the caller decides what to start.
    /// </summary>
    public async Task<CheckResult> CheckAsync(bool engineOn, IReadOnlyList<TestSite> sites, Func<ProbeResult, bool> goodEnough, CancellationToken ct)
    {
        var r = await VerifyAsync(sites, x => x.ControlOk && goodEnough(x), ct).ConfigureAwait(false);
        if (r.ControlOk) return goodEnough(r) ? CheckResult.Works : CheckResult.NotWorking;
        if (!engineOn) return CheckResult.NoInternet;

        _env.Stop();
        var off = await _env.ProbeAsync(sites, ct).ConfigureAwait(false);
        LogResult("Same check with the engine off", off);
        return off.ControlOk ? CheckResult.NotWorking : CheckResult.NoInternet;
    }

    private async Task<Baseline> GetBaselineAsync(TestRequest req, CancellationToken ct)
    {
        var key = req.NetworkKey + "|" + string.Join("|", req.Sites.Select(s => (s.IsControl ? "*" : "") + s.Url));
        if (req.NetworkKey != null && _cache is { } c && c.Key == key && DateTime.UtcNow - c.AtUtc < BaselineLifetime &&
            (c.SpeedTried || !req.MeasureSpeed))
        {
            _log.Info($"Using the engine-off baseline measured {(DateTime.UtcNow - c.AtUtc).TotalSeconds:0} s ago.");
            return c;
        }

        var dnsTask = _env.CheckDnsAsync(req.Sites.Select(s => new Uri(s.Url).Host).ToList(), ct);
        var rounds = new List<ProbeResult>();
        for (var i = 0; i < BaselineRounds; i++) rounds.Add(await _env.ProbeAsync(req.Sites, ct).ConfigureAwait(false));
        var dns = await dnsTask.ConfigureAwait(false);
        var probe = ProbeResult.Merge(rounds);
        // Only needed when there is something to fix; keeps transfers to the rate-limited endpoint rare.
        var mbps = req.MeasureSpeed && probe.ControlOk && probe.Sites.Any(s => !s.Ok) ? await _env.MeasureMbpsAsync(ct).ConfigureAwait(false) : null;

        LogResult("Baseline (engine off)", probe, mbps != null ? $" | {mbps:0} Mbps" : " | download speed not measured");
        _log.Info($"DNS check: {dns.Verdict} ({dns.Detail})");
        var b = new Baseline(key, DateTime.UtcNow, probe, dns, mbps, req.MeasureSpeed);
        _cache = req.NetworkKey != null && probe.ControlOk ? b : null;
        return b;
    }

    private async Task<bool> QuicBlockedAsync(ProbeResult winner, CancellationToken ct)
    {
        var h3 = winner.Sites.Where(s => s.Ok && s.H3).ToList();
        if (!h3.Any(s => s.IsControl) || h3.All(s => s.IsControl)) return false; // nothing to compare
        var works = await Task.WhenAll(h3.Select(async s => (Site: s, Ok: await _env.QuicWorksAsync(s.Host, ct).ConfigureAwait(false)))).ConfigureAwait(false);
        _log.Info("QUIC check: " + string.Join(", ", works.Select(w => $"{w.Site.Host}{(w.Site.IsControl ? "*" : "")}={(w.Ok ? "ok" : "no answer")}")));
        return works.Any(w => w.Site.IsControl && w.Ok) && works.Any(w => !w.Site.IsControl && !w.Ok);
    }

    private static int Eta(TimeSpan now, TimeSpan searchStart, int done, int total, TimeSpan limit)
    {
        // Before anything has been measured, assume 2 s per profile.
        var per = done == 0 ? 2.0 : (now - searchStart).TotalSeconds / done;
        return (int)Math.Ceiling(Math.Max(1, Math.Min(per * (total - done), (limit - now).TotalSeconds)));
    }

    public static bool IsClean(ProbeResult r, IReadOnlySet<string> healthyControls) =>
        r.Sites.Where(s => healthyControls.Contains(s.Url)).All(s => s.Ok);

    /// <summary>
    /// Ranking. Breaking normal sites is what users feel as slowdowns, game errors and disconnects, so a profile
    /// that doesn't comes first; then the share of blocked sites opened; then (compatibility priority only) how
    /// steady it is; then a clearly smaller slowdown. Otherwise the one tried first (the lighter one) stays.
    /// </summary>
    public static bool IsBetter(Candidate c, Candidate incumbent, TestPriority priority)
    {
        // Only prefer a clean profile if it actually opens something.
        if (c.Score > 0 && incumbent.Score > 0 && c.Clean != incumbent.Clean) return c.Clean;
        if (c.Score != incumbent.Score) return c.Score > incumbent.Score;
        if (c.Score == 0) return false;
        if (priority == TestPriority.Compatibility && Math.Abs(c.Result.Stability - incumbent.Result.Stability) > StabilityTie)
            return c.Result.Stability > incumbent.Result.Stability;
        // A download that wasn't measured isn't "0% slower": compare only what both have.
        return c.DownloadLoss != null && incumbent.DownloadLoss != null
            ? c.LossPercent < incumbent.LossPercent - LossTiePercent
            : c.LatencyLoss < incumbent.LatencyLoss - LossTiePercent;
    }

    /// <summary>True when this partial result already loses to <paramref name="best"/> (more rounds can't improve it).</summary>
    internal static bool CannotWin(ProbeResult soFar, IReadOnlySet<string> healthy, Candidate? best)
    {
        if (soFar.Score == 0) return true;
        if (best == null || best.Score == 0) return false;
        var clean = IsClean(soFar, healthy);
        if (best.Clean && !clean) return true;
        return best.Clean == clean && soFar.Score < best.Score;
    }

    /// <summary>How much slower the healthy control sites open than with the engine off, in percent.</summary>
    internal static double LatencyLoss(ProbeResult off, ProbeResult on, IReadOnlySet<string> healthy)
    {
        var pairs = off.Sites.Zip(on.Sites).Where(p => healthy.Contains(p.First.Url) && p.Second.Ok && p.First.Millis > 0)
            .Select(p => (double)p.Second.Millis / p.First.Millis).OrderBy(x => x).ToList();
        return pairs.Count == 0 ? 0 : Math.Max(0, (Median(pairs) - 1) * 100);
    }

    private static double Median(List<double> sorted)
    {
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private void LogResult(string name, ProbeResult r, string suffix = "")
    {
        var detail = string.Join(", ", r.Sites.Select(s => $"{s.Host}{(s.IsControl ? "*" : "")}=" +
            (s.Ok ? $"ok {s.Millis}ms" : s.OkRounds > 0 ? $"flaky {s.OkRounds}/{s.Rounds} ({s.Error})" : s.Error)));
        _log.Info($"{name}: score {r.Score:P0} | {detail}{suffix}");
    }
}
