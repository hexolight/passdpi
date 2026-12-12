using PassDpi.Core.Native;
using PassDpi.Core.Protocol;
using PassDpi.Core.Validation;
using PassDpi.Probe;
using PassDpi.Settings;
using Xunit;

namespace PassDpi.Tests;

public class ProtocolTests
{
    [Fact]
    public void Roundtrip_request()
    {
        var m = new PipeMessage { Kind = MessageKind.Request, Id = 7, Command = Command.Apply, ProfileId = "m9" };
        var back = MessageFraming.Deserialize(MessageFraming.Serialize(m))!;
        Assert.Equal(Command.Apply, back.Command);
        Assert.Equal("m9", back.ProfileId);
        Assert.Equal(7, back.Id);
    }

    [Theory]
    [InlineData("{\"kind\":\"Request\",\"id\":1,\"command\":\"RunShell\"}")]
    [InlineData("{\"kind\":\"Request\",\"id\":1,\"command\":5}")]
    [InlineData("not json")]
    public void Unknown_or_malformed_commands_are_rejected(string json)
    {
        var m = MessageFraming.Deserialize(json);
        Assert.True(m == null || m.Command == null || !Enum.IsDefined(m.Command.Value));
    }

    [Fact]
    public async Task Framing_reads_lines_and_caps_size()
    {
        var ms = new MemoryStream();
        await MessageFraming.WriteAsync(ms, new PipeMessage { Id = 1 }, default);
        await MessageFraming.WriteAsync(ms, new PipeMessage { Id = 2 }, default);
        ms.Position = 0;
        var buf = new MemoryStream(); var chunk = new byte[16];
        Assert.Equal(1, MessageFraming.Deserialize((await MessageFraming.ReadLineAsync(ms, buf, chunk, default))!)!.Id);
        Assert.Equal(2, MessageFraming.Deserialize((await MessageFraming.ReadLineAsync(ms, buf, chunk, default))!)!.Id);
        Assert.Null(await MessageFraming.ReadLineAsync(ms, buf, chunk, default));

        var huge = new MemoryStream(new byte[MessageFraming.MaxMessageBytes + 10]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MessageFraming.ReadLineAsync(huge, new MemoryStream(), new byte[4096], default));
    }
}

public class SiteValidatorTests
{
    [Theory]
    [InlineData("discord.com", "https://discord.com/")]
    [InlineData("https://www.roblox.com", "https://www.roblox.com/")]
    [InlineData("https://www.google.com/generate_204", "https://www.google.com/generate_204")]
    public void Normalizes(string input, string expected)
    {
        Assert.True(SiteValidator.TryNormalize(input, out var url));
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData("http://discord.com")]
    [InlineData("https://1.1.1.1")]
    [InlineData("https://localhost")]
    [InlineData("https://user:pw@example.com")]
    [InlineData("https://example.com:8443")]
    [InlineData("file:///C:/Windows")]
    [InlineData("")]
    public void Rejects(string input) => Assert.False(SiteValidator.TryNormalize(input, out _));

    [Fact]
    public void List_needs_control_and_target()
    {
        Assert.Null(SiteValidator.Normalize(new[] { new TestSite { Url = "discord.com" } }, out _));
        Assert.Null(SiteValidator.Normalize(new[] { new TestSite { Url = "google.com", IsControl = true } }, out _));
        Assert.NotNull(SiteValidator.Normalize(SiteValidator.Defaults(), out _));
    }
}

public class SettingsTests
{
    [Fact]
    public void Fingerprint_hash_is_salted_and_stable()
    {
        var a = NetworkFingerprint.Compute(new byte[32], "Wireless|Home|192.168.1.1|AABB");
        var b = NetworkFingerprint.Compute(new byte[32], "Wireless|Home|192.168.1.1|AABB");
        var salt = new byte[32]; salt[0] = 1;
        var c = NetworkFingerprint.Compute(salt, "Wireless|Home|192.168.1.1|AABB");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.DoesNotContain("Home", a);
    }

    [Fact]
    public void Network_hash_text_is_unchanged_so_saved_networks_are_still_recognized()
    {
        // Saved network memory is keyed by this exact text; changing it would make every known network look new.
        var salt = new byte[32]; salt[5] = 7;
        var wifi = new PassDpi.Core.Platform.NetworkSnapshot("Wireless80211", "Home", "192.168.1.1", "AABBCCDDEEFF", "Wi-Fi", true);
        var id = NetworkFingerprint.FromSnapshot(salt, wifi);
        Assert.Equal(NetworkFingerprint.Compute(salt, "Wireless80211|Home|192.168.1.1|AABBCCDDEEFF"), id.Hash);
        Assert.Equal(NetworkFingerprint.Compute(salt, "Wireless80211|Home|192.168.1.1"), id.Partial);
        Assert.Equal("Home", id.Label);
        Assert.True(id.Complete);

        var cable = new PassDpi.Core.Platform.NetworkSnapshot("Ethernet", null, "192.168.0.1", "", "Ethernet", false);
        var c = NetworkFingerprint.FromSnapshot(salt, cable);
        Assert.Equal(NetworkFingerprint.Compute(salt, "Ethernet||192.168.0.1|"), c.Hash);
        Assert.Equal("Ethernet (192.168.0.1)", c.Label);
        Assert.False(c.Complete); // MAC unreadable

        // A Wi-Fi network whose name couldn't be read is incomplete too.
        Assert.False(NetworkFingerprint.FromSnapshot(salt, wifi with { Ssid = null }).Complete);
    }

    [Fact]
    public void Unreadable_gateway_mac_does_not_make_a_known_network_look_new()
    {
        var full = new NetworkIdentity("FULL", "Home", "PART", Complete: true);
        var noMac = new NetworkIdentity("OTHER", "Home", "PART", Complete: false);
        var mem = new NetworkMemoryFile();

        Assert.Equal("FULL", NetworkFingerprint.Stabilize(noMac, full, mem).Hash);  // same as the current network
        Assert.Equal("OTHER", NetworkFingerprint.Stabilize(noMac, null, mem).Hash); // really unknown

        mem.Networks["OLD"] = new NetworkRecord { Partial = "PART", TestedUtc = DateTime.UtcNow.AddDays(-2) };
        mem.Networks["NEW"] = new NetworkRecord { Partial = "PART", TestedUtc = DateTime.UtcNow };
        mem.Networks["ELSEWHERE"] = new NetworkRecord { Partial = "X", TestedUtc = DateTime.UtcNow.AddDays(1) };
        mem.Networks["LEGACY"] = new NetworkRecord { TestedUtc = DateTime.UtcNow.AddDays(1) };
        Assert.Equal("NEW", NetworkFingerprint.Stabilize(noMac, null, mem).Hash);

        // With a readable MAC, a different router with the same address is still a different network.
        Assert.Equal("OTHER", NetworkFingerprint.Stabilize(noMac with { Complete = true }, full, mem).Hash);
    }

    [Fact]
    public void Store_roundtrip_and_revalidates_sites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "passdpi-set-" + Guid.NewGuid());
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "s.json"), Path.Combine(dir, "n.json"));
            store.SaveSettings(new ServiceSettings { Enabled = false, OwnerSid = "S-1-5-21-1", Sites = new() { new TestSite { Url = "http://bad" } } });
            var s = store.LoadSettings();
            Assert.False(s.Enabled);
            Assert.Equal("S-1-5-21-1", s.OwnerSid);
            Assert.Equal(SiteValidator.Defaults().Count, s.Sites.Count); // invalid list replaced by defaults

            var mem = new NetworkMemoryFile();
            mem.Networks["ABC"] = new NetworkRecord { ProfileId = "m9", Score = 1, TestedUtc = DateTime.UtcNow };
            store.SaveNetworks(mem);
            Assert.Equal("m9", store.LoadNetworks().Networks["ABC"].ProfileId);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Service_sddl_rejects_malformed_sid()
    {
        Assert.Throws<ArgumentException>(() => ServiceControl.BuildServiceSddl("S-1-5;(A;;GA;;;WD)"));
        Assert.Contains("(A;;CCLCRPLORC;;;S-1-5-21-1-2-3-1001)", ServiceControl.BuildServiceSddl("S-1-5-21-1-2-3-1001"));
    }
}

public class ProbeScoreTests
{
    [Fact]
    public void Score_is_zero_when_control_fails()
    {
        var r = new ProbeResult(new[]
        {
            new SiteResult("https://a.com/", false, true, 100, null),
            new SiteResult("https://g.com/", true, false, 0, "timeout"),
        });
        Assert.Equal(0, r.Score);
    }

    [Fact]
    public void Score_is_share_of_targets()
    {
        var r = new ProbeResult(new[]
        {
            new SiteResult("https://a.com/", false, true, 100, null),
            new SiteResult("https://b.com/", false, false, 0, "timeout"),
            new SiteResult("https://g.com/", true, true, 50, null),
        });
        Assert.Equal(0.5, r.Score);
    }

    // Measured on a real Turkish ISP: -9 opened every blocked site but intermittently broke a normal
    // site (felt as slowdowns, game errors, Discord drops); -5 opened 2 of 3 and broke nothing.
    private static ProbeResult Measured(bool wattpad, bool cloudflareControl) => new(new[]
    {
        new SiteResult("https://discord.com/", false, true, 90, null, 2, 2),
        new SiteResult("https://www.roblox.com/", false, true, 350, null, 2, 2),
        new SiteResult("https://www.wattpad.com/", false, wattpad, 400, wattpad ? null : "SocketException", wattpad ? 2 : 0, 2),
        new SiteResult("https://www.google.com/generate_204", true, true, 120, null, 2, 2),
        new SiteResult("https://www.cloudflare.com/", true, cloudflareControl, 220, cloudflareControl ? null : "Win32Exception", cloudflareControl ? 2 : 1, 2),
    });

    private static readonly HashSet<string> Healthy = new() { "https://www.google.com/generate_204", "https://www.cloudflare.com/" };

    [Fact]
    public void Clean_profile_beats_one_that_breaks_normal_sites()
    {
        var m9 = Measured(wattpad: true, cloudflareControl: false);
        var m5 = Measured(wattpad: false, cloudflareControl: true);
        Assert.False(ProfileTester.IsClean(m9, Healthy));
        Assert.True(ProfileTester.IsClean(m5, Healthy));
        Assert.True(ProfileTester.IsBetter(Cand(m5, true), Cand(m9, false), TestPriority.Speed));
        Assert.False(ProfileTester.IsBetter(Cand(m9, false), Cand(m5, true), TestPriority.Speed));
    }

    private static Candidate Cand(ProbeResult r, bool clean, double loss = 0) =>
        new(PassDpi.Engine.ProfileCatalog.Find("m5", null)!, r, clean, loss);

    [Fact]
    public void Ties_go_to_a_clearly_smaller_slowdown_otherwise_the_lighter_one_stays()
    {
        var r = Measured(false, true);
        Assert.True(ProfileTester.IsBetter(Cand(r, true, 5), Cand(r, true, 30), TestPriority.Speed));
        Assert.False(ProfileTester.IsBetter(Cand(r, true, 5), Cand(r, true, 12), TestPriority.Speed)); // within noise
        Assert.True(ProfileTester.IsBetter(Cand(Measured(true, true), true, 50), Cand(r, true, 0), TestPriority.Speed)); // more sites first
    }

    [Fact]
    public void Clean_profile_that_opens_nothing_does_not_win()
    {
        var useless = new ProbeResult(Measured(false, true).Sites.Select(s => s.IsControl ? s : s with { Ok = false, OkRounds = 0 }).ToList());
        var m9 = Measured(true, false);
        Assert.True(ProfileTester.IsBetter(Cand(m9, false), Cand(useless, true), TestPriority.Speed));
    }

    [Fact]
    public void Flaky_site_is_not_ok_and_lowers_score()
    {
        var r = new ProbeResult(new[]
        {
            new SiteResult("https://a.com/", false, false, 100, "timeout", 1, 2),
            new SiteResult("https://g.com/", true, true, 50, null, 2, 2),
        });
        Assert.Equal(0, r.Score);
    }
}
