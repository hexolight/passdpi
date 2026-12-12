using System.Net;
using System.Security.Cryptography;
using PassDpi.Core;
using PassDpi.Core.Protocol;
using PassDpi.Engine;
using PassDpi.Probe;
using Xunit;

namespace PassDpi.Tests;

/// <summary>A fake network: what opens depends on the running profile.</summary>
internal sealed class FakeNetwork : ITestEnvironment
{
    public const string Discord = "https://discord.com/", Wattpad = "https://www.wattpad.com/";
    public const string Google = "https://www.google.com/", AmongUs = "https://matchmaker.among.us/";

    public static readonly List<TestSite> Sites = new()
    {
        new() { Url = Discord }, new() { Url = Wattpad },
        new() { Url = Google, IsControl = true }, new() { Url = AmongUs, IsControl = true },
    };

    public EngineProfile? Running;
    public readonly List<string> Started = new();
    public int OffProbes, SpeedChecks;

    /// <summary>(running profile or null, site url, round of this run) → opens?</summary>
    public Func<EngineProfile?, string, int, bool> Opens = (_, _, _) => true;
    public Func<EngineProfile?, double?> Mbps = _ => 100;
    public Func<EngineProfile?, int> Millis = _ => 100;
    public DnsReport Dns = new(DnsVerdict.Clean, true, "");
    public Func<string, bool> Quic = _ => true;
    public TimeSpan ProbeDelay = TimeSpan.Zero;
    private int _round;

    public Task<bool> StartAsync(EngineProfile p, CancellationToken ct)
    {
        Running = p; _round = 0; Started.Add(p.Id);
        return Task.FromResult(true);
    }

    public void Stop() { Running = null; _round = 0; }

    public async Task<ProbeResult> ProbeAsync(IReadOnlyList<TestSite> sites, CancellationToken ct)
    {
        if (ProbeDelay > TimeSpan.Zero && Running != null) await Task.Delay(ProbeDelay, ct);
        if (Running == null) OffProbes++;
        var round = _round++;
        return new ProbeResult(sites.Select(s =>
        {
            var ok = Opens(Running, s.Url, round);
            return new SiteResult(s.Url, s.IsControl, ok, Millis(Running), ok ? null : "reset", ok ? 1 : 0, 1, H3: true);
        }).ToList());
    }

    public Task<DnsReport> CheckDnsAsync(IReadOnlyList<string> hosts, CancellationToken ct) => Task.FromResult(Dns);
    public Task<double?> MeasureMbpsAsync(CancellationToken ct) { SpeedChecks++; return Task.FromResult(Mbps(Running)); }
    public Task<bool> QuicWorksAsync(string host, CancellationToken ct)
    {
        Assert.Null(Running); // measured with the engine off
        return Task.FromResult(Quic(host));
    }

    /// <summary>The ISP measured with tools/PassDpi.Bench: only fake-packet modes help, and only -5 breaks nothing.</summary>
    public static FakeNetwork MeasuredIsp() => new()
    {
        Opens = (p, url, round) => (p?.BaseId, url) switch
        {
            (null, Discord or Wattpad) => false,
            ("m5", Discord) => true,
            ("m7" or "m8" or "m9", Discord or Wattpad) => true,
            ("m7" or "m8" or "m9", AmongUs) => round != 1, // intermittent
            (_, Discord or Wattpad) => false,
            _ => true,
        },
    };

    public Task<TestReport> Run(TestPriority priority = TestPriority.Speed, string? key = null, TimeSpan? limit = null, ProfileTester? tester = null) =>
        (tester ?? new ProfileTester(this, NullLog.Instance) { TimeLimitOverride = limit })
        .RunAsync(new TestRequest(Sites, priority, key), _ => { }, CancellationToken.None);
}

public class TestSearchTests
{
    private static bool Blocked(string url) => url is FakeNetwork.Discord or FakeNetwork.Wattpad;

    [Theory]
    [InlineData(TestPriority.Speed)]
    [InlineData(TestPriority.Compatibility)]
    public async Task Measured_isp_gets_minus5_without_dns_or_quic_block(TestPriority priority)
    {
        var net = FakeNetwork.MeasuredIsp();
        var r = await net.Run(priority);
        Assert.Equal(TestOutcome.Found, r.Outcome);
        Assert.Equal("m5", r.Best!.Id);
        Assert.Null(net.Running);
        Assert.InRange(net.SpeedChecks, 1, 4);
    }

    [Fact]
    public async Task Speed_stops_at_the_lightest_suitable_profile_and_compatibility_tries_all()
    {
        FakeNetwork Net() => new() { Opens = (p, url, _) => p is { BaseId: not "l1" } || !Blocked(url) };
        var speed = Net();
        Assert.Equal("l2", (await speed.Run()).Best!.Id);
        Assert.Equal(new[] { "l1", "l2" }, speed.Started);

        var compat = Net();
        Assert.Equal("l2", (await compat.Run(TestPriority.Compatibility)).Best!.Id); // all equal: lightest stays
        Assert.Equal(ProfileCatalog.TestOrder, compat.Started);
    }

    [Fact]
    public async Task Slow_suitable_profile_gets_at_most_two_more_candidates()
    {
        var net = new FakeNetwork
        {
            Opens = (p, url, _) => p != null || !Blocked(url),
            Mbps = p => p?.Id switch { null => 100, "l1" => 40, "l2" => 60, _ => 55 },
        };
        var r = await net.Run();
        Assert.Equal(new[] { "l1", "l2", "m4" }, net.Started);
        Assert.Equal("l2", r.Best!.Id);
    }

    [Fact]
    public async Task One_noisy_slow_download_does_not_change_the_winner()
    {
        // The first download with l1 is slow by chance, the second is normal.
        var n = 0;
        var net = new FakeNetwork { Opens = (p, url, _) => p != null || !Blocked(url), Mbps = p => p?.Id == "l1" && n++ == 0 ? 65 : 100 };
        Assert.Equal("l1", (await net.Run()).Best!.Id);
        Assert.Equal(new[] { "l1" }, net.Started);
        Assert.Equal(3, net.SpeedChecks); // baseline + two
    }

    [Fact]
    public async Task An_unmeasured_profile_does_not_beat_a_measured_one_on_speed()
    {
        // Every measurement looks 35% slow, then the transfer budget runs out: heavier, unmeasured profiles must not win.
        var net = new FakeNetwork { Opens = (p, url, _) => p != null || !Blocked(url), Mbps = p => p == null ? 100 : 65 };
        Assert.Equal("l1", (await net.Run(TestPriority.Compatibility)).Best!.Id);
        Assert.Equal(4, net.SpeedChecks); // never more than baseline + three
    }

    [Theory]
    [InlineData(DnsVerdict.Clean, true, "")]
    [InlineData(DnsVerdict.Poisoned, true, "-cfdns")]
    [InlineData(DnsVerdict.Poisoned, false, "-ydns")]
    public async Task Dns_redirection_is_used_only_when_poisoned(DnsVerdict verdict, bool cloudflareOk, string suffix)
    {
        var net = new FakeNetwork { Opens = (p, url, _) => p != null || !Blocked(url), Dns = new(verdict, cloudflareOk, "") };
        Assert.Equal("l1" + suffix, (await net.Run()).Best!.Id);
    }

    [Fact]
    public async Task Inconclusive_dns_check_tries_redirection_last()
    {
        var net = new FakeNetwork
        {
            Opens = (p, url, _) => !Blocked(url) || p?.Id == "m5-ydns",
            Dns = new(DnsVerdict.Unknown, false, ""),
        };
        Assert.Equal("m5-ydns", (await net.Run()).Best!.Id);
        Assert.Equal(new[] { "m5-cfdns", "m5-ydns" }, net.Started.TakeLast(2));
    }

    [Theory]
    [InlineData(true, true, "l1")]     // QUIC works: no block
    [InlineData(false, true, "l1-q")]  // only the blocked site's QUIC fails
    [InlineData(false, false, "l1")]   // QUIC is unavailable in general, so it says nothing about blocking
    public async Task Quic_block_is_added_only_when_quic_to_a_site_is_blocked(bool discordOk, bool controlOk, string expected)
    {
        var net = new FakeNetwork
        {
            Opens = (p, url, _) => p != null || !Blocked(url),
            Quic = h => h == "discord.com" ? discordOk : controlOk,
        };
        if (discordOk) net.Quic = _ => true;
        else if (controlOk) net.Quic = h => h != "discord.com";
        Assert.Equal(expected, (await net.Run()).Best!.Id);
    }

    [Fact]
    public async Task A_refused_speed_check_stops_all_transfers_and_still_finds_a_profile()
    {
        var refusedAtStart = FakeNetwork.MeasuredIsp();
        refusedAtStart.Mbps = _ => null;
        Assert.Equal("m5", (await refusedAtStart.Run()).Best!.Id);
        Assert.Equal(1, refusedAtStart.SpeedChecks);

        var refusedLater = new FakeNetwork { Opens = (p, url, _) => p != null || !Blocked(url), Mbps = p => p == null ? 100 : null };
        await refusedLater.Run(TestPriority.Compatibility);
        Assert.Equal(2, refusedLater.SpeedChecks);
    }

    [Fact]
    public async Task Baseline_is_cached_per_network()
    {
        var net = FakeNetwork.MeasuredIsp();
        var tester = new ProfileTester(net, NullLog.Instance);
        await net.Run(key: "home", tester: tester);
        var first = net.OffProbes;
        await net.Run(key: "home", tester: tester);
        Assert.Equal(first, net.OffProbes);
        await net.Run(key: "cafe", tester: tester);
        Assert.True(net.OffProbes > first);
    }

    [Fact]
    public async Task Time_limit_uses_the_best_so_far_or_reports_it()
    {
        // 3 rounds of 60 ms for the first working profile, then it runs out of time.
        var found = new FakeNetwork { Opens = (p, url, _) => (p?.BaseId == "l1" && url == FakeNetwork.Discord) || !Blocked(url), ProbeDelay = TimeSpan.FromMilliseconds(60) };
        var r = await found.Run(limit: TimeSpan.FromMilliseconds(450));
        Assert.Equal((TestOutcome.Found, "l1"), (r.Outcome, r.Best!.Id));
        Assert.True(found.Started.Count < ProfileCatalog.TestOrder.Count);
        Assert.Null(found.Running);

        var none = new FakeNetwork { Opens = (_, url, _) => !Blocked(url), ProbeDelay = TimeSpan.FromMilliseconds(200) };
        Assert.Equal(TestOutcome.TimeLimit, (await none.Run(limit: TimeSpan.FromMilliseconds(300))).Outcome);
    }

    [Fact]
    public async Task Cancel_is_reported_as_cancelled_not_as_time_limit()
    {
        var net = new FakeNetwork { Opens = (_, url, _) => !Blocked(url), ProbeDelay = TimeSpan.FromSeconds(5) };
        using var cts = new CancellationTokenSource(50);
        var r = await new ProfileTester(net, NullLog.Instance).RunAsync(new TestRequest(FakeNetwork.Sites, TestPriority.Speed), _ => { }, cts.Token);
        Assert.Equal(TestOutcome.Cancelled, r.Outcome);
        Assert.Null(net.Running);
    }

    [Fact]
    public async Task Progress_reports_position_and_time_left_within_the_limit()
    {
        var seen = new List<TestProgress>();
        await new ProfileTester(FakeNetwork.MeasuredIsp(), NullLog.Instance)
            .RunAsync(new TestRequest(FakeNetwork.Sites, TestPriority.Speed), seen.Add, CancellationToken.None);
        var running = seen.Where(p => p.Phase == "Running").ToList();
        Assert.All(running, p => Assert.InRange(p.EtaSeconds!.Value, 1, 30));
        Assert.Contains(running, p => p.Index == 3 && p.Total == ProfileCatalog.TestOrder.Count);
    }

    [Fact]
    public async Task Verify_checks_at_most_twice()
    {
        var net = new FakeNetwork();
        var tester = new ProfileTester(net, NullLog.Instance) { VerifyRetryDelay = TimeSpan.Zero };
        await tester.VerifyAsync(FakeNetwork.Sites, _ => true, CancellationToken.None);
        Assert.Equal(1, net.OffProbes);
        await tester.VerifyAsync(FakeNetwork.Sites, _ => false, CancellationToken.None);
        Assert.Equal(3, net.OffProbes);
    }
}

public class EngineNeutralTests
{
    /// <summary>A made-up engine with two modes, to show the test isn't tied to GoodbyeDPI.</summary>
    private sealed class TwoModeCatalog : IProfileCatalog
    {
        private static EngineProfile P(string id) => new(id, id, new[] { "--" + id });
        public IReadOnlyList<EngineProfile> BuiltIn { get; } = new[] { P("a"), P("b") };
        public IReadOnlyList<string> TestOrder { get; } = new[] { "a", "b" };
        public string FallbackBaseId => "b";
        public EngineProfile Get(string baseId, DnsMode dns, bool blockQuic = false) => P(baseId + (dns == DnsMode.None ? "" : "-dns"));
        public EngineProfile WithQuicBlock(EngineProfile profile) => P(profile.Id + "-q");
        public EngineProfile? Find(string? id, string? customArgs) => id == null ? null : P(id);
        public IReadOnlyList<string>? ValidateCustomArgs(string? input, out string? error) { error = "no"; return null; }
    }

    [Fact]
    public async Task The_test_uses_the_engine_it_is_given()
    {
        var net = new FakeNetwork { Opens = (p, url, _) => p?.Id == "b" || url is not (FakeNetwork.Discord or FakeNetwork.Wattpad) };
        var r = await new ProfileTester(net, NullLog.Instance, new TwoModeCatalog())
            .RunAsync(new TestRequest(FakeNetwork.Sites, TestPriority.Speed), _ => { }, CancellationToken.None);
        Assert.Equal("b", r.Best!.Id);
        Assert.Equal(new[] { "a", "b" }, net.Started);
    }
}

public class RecoveryTests
{
    private static readonly EngineProfile M5 = ProfileCatalog.Find("m5", null)!;

    private static async Task<(CheckResult, FakeNetwork)> Check(Func<EngineProfile?, string, int, bool> opens)
    {
        var net = new FakeNetwork { Opens = opens };
        await net.StartAsync(M5, CancellationToken.None);
        var tester = new ProfileTester(net, NullLog.Instance) { VerifyRetryDelay = TimeSpan.Zero };
        return (await tester.CheckAsync(true, FakeNetwork.Sites, r => r.Score > 0, CancellationToken.None), net);
    }

    [Fact] // The reported outage: this used to count as "the profile stopped working" and turned protection off.
    public async Task Internet_outage_is_not_blamed_on_the_profile() =>
        Assert.Equal(CheckResult.NoInternet, (await Check((_, _, _) => false)).Item1);

    [Fact]
    public async Task Profile_that_breaks_every_normal_site_is_blamed() =>
        Assert.Equal(CheckResult.NotWorking, (await Check((p, _, _) => p == null)).Item1);

    [Fact]
    public async Task Blocked_sites_failing_on_a_working_connection_is_blamed() =>
        Assert.Equal(CheckResult.NotWorking, (await Check((_, url, _) => url is not (FakeNetwork.Discord or FakeNetwork.Wattpad))).Item1);

    [Fact]
    public async Task One_second_glitch_is_survived_without_stopping_the_engine()
    {
        var (result, net) = await Check((_, _, round) => round > 0);
        Assert.Equal(CheckResult.Works, result);
        Assert.Same(M5, net.Running);
    }

    [Theory]
    [InlineData(RetryKind.Check, 5, 60)]
    [InlineData(RetryKind.Start, 5, 60)]
    [InlineData(RetryKind.Test, 60, 1800)]
    public void There_is_always_a_next_attempt(RetryKind kind, int first, int max)
    {
        Assert.Equal(first, Recovery.Delay(kind, 0).TotalSeconds);
        for (var i = 1; i < 100; i++) Assert.True(Recovery.Delay(kind, i) >= Recovery.Delay(kind, i - 1));
        Assert.Equal(max, Recovery.Delay(kind, int.MaxValue).TotalSeconds);
    }

    [Fact]
    public void Crash_loops_slow_down_but_never_give_up()
    {
        Assert.Equal(new double[] { 2, 4, 8, 16, 32, 60, 60 }, Enumerable.Range(1, 7).Select(n => Recovery.CrashDelay(n).TotalSeconds));
        Assert.Equal(60, Recovery.CrashDelay(int.MaxValue).TotalSeconds);
    }

    [Fact]
    public async Task Automatic_retries_download_nothing_and_a_later_user_test_still_measures()
    {
        var net = FakeNetwork.MeasuredIsp();
        var tester = new ProfileTester(net, NullLog.Instance);
        var r = await tester.RunAsync(new TestRequest(FakeNetwork.Sites, TestPriority.Speed, "home", MeasureSpeed: false), _ => { }, CancellationToken.None);
        Assert.Equal("m5", r.Best!.Id);
        Assert.Equal(0, net.SpeedChecks);
        await net.Run(key: "home", tester: tester);
        Assert.True(net.SpeedChecks > 0);
    }
}

public class DnsCheckTests
{
    private static IPAddress[] Ip(params string[] a) => a.Select(IPAddress.Parse).ToArray();

    [Fact]
    public void Classifies_answers()
    {
        var good = ("discord.com", (IPAddress[]?)Ip("162.159.128.233"), (IPAddress[]?)Ip("162.159.135.232")); // same network
        Assert.Equal(DnsVerdict.Clean, DnsCheck.Classify(new[] { good }));
        Assert.Equal(DnsVerdict.Poisoned, DnsCheck.Classify(new[] { good, ("a.com", Ip("127.0.0.1"), Ip("52.1.1.1")) }));
        Assert.Equal(DnsVerdict.Poisoned, DnsCheck.Classify(new[] { good, ("a.com", Ip(), Ip("52.1.1.1")) }));
        // One wrong address for two unrelated sites = block page; for two hosts of one site it proves nothing.
        Assert.Equal(DnsVerdict.Poisoned, DnsCheck.Classify(new[] { ("a.com", (IPAddress[]?)Ip("9.9.1.1"), (IPAddress[]?)Ip("52.1.1.1")), ("b.com", Ip("9.9.1.1"), Ip("3.1.1.1")) }));
        Assert.Equal(DnsVerdict.Unknown, DnsCheck.Classify(new[] { ("x.a.com", (IPAddress[]?)Ip("9.9.1.1"), (IPAddress[]?)Ip("52.1.1.1")), ("y.a.com", Ip("9.9.1.1"), Ip("3.1.1.1")) }));
        // A different CDN address, a timeout, or no trusted answer: can't tell.
        Assert.Equal(DnsVerdict.Unknown, DnsCheck.Classify(new[] { ("a.com", (IPAddress[]?)Ip("13.1.1.1"), (IPAddress[]?)Ip("52.1.1.1")) }));
        Assert.Equal(DnsVerdict.Unknown, DnsCheck.Classify(new[] { good, ("a.com", (IPAddress[]?)null, Ip("52.1.1.1")) }));
        Assert.Equal(DnsVerdict.Unknown, DnsCheck.Classify(new[] { ("a.com", (IPAddress[]?)Ip("127.0.0.1"), (IPAddress[]?)null) }));
    }

    [Fact]
    public void Parses_responses_and_survives_garbage()
    {
        var q = DnsCheck.BuildQuery("a.com", 0x1234);
        // Same question + one A record whose name is a pointer to offset 12.
        var resp = q.Concat(new byte[] { 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4 }).ToArray();
        resp[2] = 0x81; resp[3] = 0x80; resp[7] = 1;
        Assert.Equal(Ip("1.2.3.4"), DnsCheck.ParseResponse(resp));
        resp[3] = 0x83; // NXDOMAIN
        Assert.Empty(DnsCheck.ParseResponse(resp)!);
        resp[3] = 0x82; // SERVFAIL
        Assert.Null(DnsCheck.ParseResponse(resp));

        resp[3] = 0x80;
        for (var n = 0; n < resp.Length; n++) DnsCheck.ParseResponse(resp.AsSpan(0, n)); // truncated: no exception, no hang
        for (var i = 0; i < 200; i++) DnsCheck.ParseResponse(RandomNumberGenerator.GetBytes(64));
    }

    [Fact]
    public void Parses_doh_json()
    {
        Assert.Equal(Ip("1.2.3.4"), DnsCheck.ParseDohJson("""{"Status":0,"Answer":[{"name":"a","type":5,"data":"b."},{"name":"b","type":1,"data":"1.2.3.4"}]}"""));
        Assert.Empty(DnsCheck.ParseDohJson("""{"Status":3}""")!);
        Assert.Null(DnsCheck.ParseDohJson("""{"Status":2}"""));
    }
}

public class QuicProbeTests
{
    [Fact]
    public void Derives_the_rfc9001_appendix_a_client_keys()
    {
        var k = QuicProbe.ClientKeys(Convert.FromHexString("8394c8f03e515708"));
        Assert.Equal("1F369613DD76D5467730EFCBE3B1A22D", Convert.ToHexString(k.Key));
        Assert.Equal("FA044B2F42A3FD3B46FB255C", Convert.ToHexString(k.Iv));
        Assert.Equal("9F50449E04A0E810283A1E9933ADEDD2", Convert.ToHexString(k.Hp));
    }

    [Fact]
    public void Initial_packet_is_1200_bytes_and_decrypts_to_a_client_hello_with_the_sni()
    {
        byte[] dcid = { 1, 2, 3, 4, 5, 6, 7, 8 }, scid = { 9, 10, 11, 12, 13, 14, 15, 16 };
        var packet = QuicProbe.BuildInitial("discord.com", dcid, scid);
        Assert.Equal(1200, packet.Length);

        // Undo header protection, then decrypt, the way a server would.
        var keys = QuicProbe.ClientKeys(dcid);
        const int pn = 1 + 4 + 1 + 8 + 1 + 8 + 1 + 2;
        using var aes = Aes.Create();
        aes.Key = keys.Hp;
        var mask = aes.EncryptEcb(packet.AsSpan(pn + 4, 16), PaddingMode.None);
        packet[0] ^= (byte)(mask[0] & 0x0F);
        for (var i = 0; i < 4; i++) packet[pn + i] ^= mask[1 + i];
        Assert.Equal(0xC3, packet[0]);
        Assert.Equal(1200 - pn, ((packet[pn - 2] & 0x3F) << 8) | packet[pn - 1]);

        var plain = new byte[1200 - pn - 4 - 16];
        using var gcm = new AesGcm(keys.Key, 16);
        gcm.Decrypt(keys.Iv, packet.AsSpan(pn + 4, plain.Length), packet.AsSpan(1184), plain, packet.AsSpan(0, pn + 4));
        Assert.Equal(new byte[] { 0x06, 0x00 }, plain[..2]);
        Assert.Equal(0x01, plain[4]); // ClientHello
        Assert.True(plain.AsSpan().IndexOf("discord.com"u8) > 0);
    }

    [Fact]
    public void Only_packets_addressed_to_our_connection_id_count_as_a_reply()
    {
        byte[] scid = { 1, 2, 3, 4 };
        Assert.True(QuicProbe.IsReply(new byte[] { 0xC0, 0, 0, 0, 1, 4, 1, 2, 3, 4, 0 }, scid));
        Assert.False(QuicProbe.IsReply(new byte[] { 0xC0, 0, 0, 0, 1, 4, 9, 9, 9, 9, 0 }, scid));
        Assert.False(QuicProbe.IsReply(new byte[] { 0x40, 0, 0, 0, 1, 4, 1, 2, 3, 4, 0 }, scid));
        Assert.False(QuicProbe.IsReply(new byte[] { 0xC0 }, scid));
    }
}

public class SpeedMeterTests
{
    [Fact]
    public void Backoff_honours_retry_after()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(TimeSpan.FromSeconds(1058), SpeedMeter.Backoff(TimeSpan.FromSeconds(1058), null, now));
        Assert.Equal(TimeSpan.FromMinutes(5), SpeedMeter.Backoff(null, now.AddMinutes(5), now));
        Assert.Equal(TimeSpan.FromMinutes(30), SpeedMeter.Backoff(null, null, now));
        Assert.Equal(TimeSpan.FromMinutes(1), SpeedMeter.Backoff(TimeSpan.Zero, null, now));
    }
}
