using PassDpi.Core.Linux;
using PassDpi.Engine;
using PassDpi.Engine.Zapret;
using PassDpi.Setup;
using Xunit;

namespace PassDpi.Tests;

public class ZapretCatalogTests
{
    private static readonly ZapretCatalog C = ZapretCatalog.Instance;

    [Fact]
    public void Test_order_is_lightest_first_and_fallback_exists()
    {
        Assert.Equal(new[] { "z1", "z2", "z3", "z4", "z5", "z6" }, C.TestOrder);
        Assert.Contains(C.FallbackBaseId, C.TestOrder);
        Assert.Equal(C.TestOrder.Count * 3, C.BuiltIn.Count); // each mode with no DNS, Cloudflare and Yandex
    }

    [Fact]
    public void Every_builtin_profile_passes_the_custom_whitelist()
    {
        // Built-in strategies use nothing a user couldn't type themselves.
        foreach (var p in C.BuiltIn)
            Assert.NotNull(ZapretArgumentWhitelist.Validate(p.ArgsText, out _));
    }

    [Fact]
    public void Addons_are_reflected_in_id_traits_and_dns()
    {
        var p = C.Get("z4", DnsMode.Yandex, blockQuic: true);
        Assert.Equal("z4-ydns-q", p.Id);
        Assert.Equal(DnsMode.Yandex, p.Dns);
        Assert.True(p.Traits.HasFlag(ProfileTraits.DnsRedirect) && p.Traits.HasFlag(ProfileTraits.BlocksQuic));
        Assert.Equal("z1-cfdns-q", C.WithQuicBlock(C.Get("z1", DnsMode.Cloudflare)).Id);
        Assert.Same(p, C.Find("z4-ydns-q", null));
    }

    [Fact]
    public void Custom_profile_keeps_args_and_can_get_the_quic_block()
    {
        var p = C.Find("custom", "--filter-tcp=443 --lua-desync=multisplit:pos=2")!;
        Assert.Equal(new[] { "--filter-tcp=443", "--lua-desync=multisplit:pos=2" }, p.Args);
        Assert.True(C.WithQuicBlock(p).Traits.HasFlag(ProfileTraits.BlocksQuic));
        Assert.Null(C.Find("custom", "--lua-init=@/etc/shadow"));
    }

    [Theory]
    [InlineData("--filter-tcp=443 --payload=tls_client_hello --lua-desync=fake:blob=fake_default_tls:tcp_md5 --lua-desync=multidisorder:pos=1,midsld")]
    [InlineData("--filter-udp=443 --filter-l7=quic --payload=quic_initial --lua-desync=fake:blob=fake_default_quic:repeats=6")]
    [InlineData("--filter-tcp=80,443 --hostlist-domains=example.com,discord.gg --lua-desync=multisplit:pos=1:seqovl=5 --new --filter-tcp=443 --lua-desync=pass")]
    [InlineData("--out-range=-d10 --lua-desync=fakedsplit:pos=method+2:ip_autottl=-1,3-20")]
    public void Documented_strategies_are_accepted(string args) =>
        Assert.NotNull(ZapretArgumentWhitelist.Validate(args, out _));

    [Theory]
    [InlineData("--lua-init=@/etc/shadow --lua-desync=fake")]           // runs a file as Lua
    [InlineData("--lua-init=os.execute('id') --lua-desync=fake")]       // inline Lua
    [InlineData("--lua-desync=luaexec:code=os.exit()")]                 // arbitrary Lua through a desync call
    [InlineData("--blob=x:@/etc/shadow --lua-desync=fake:blob=x")]      // file read into a blob
    [InlineData("--lua-desync=fake:blob=@/etc/passwd")]                 // '@' anywhere in a value
    [InlineData("--debug=@/root/x --lua-desync=fake")]                  // writes a file
    [InlineData("--qnum=0 --lua-desync=fake")]                          // changes how the engine runs
    [InlineData("--user=root --lua-desync=fake")]
    [InlineData("@/etc/nfqws.conf")]                                    // config file
    [InlineData("--lua-desync=fake:fool=os_exit")]                      // calls a named Lua function
    [InlineData("--lua-desync=fake:blob='x y'")]                        // quotes
    [InlineData("--filter-tcp=443")]                                    // nothing to do
    [InlineData("--hostlist=/etc/hosts --lua-desync=fake")]             // list from a file
    public void Dangerous_or_useless_arguments_are_rejected(string args) =>
        Assert.Null(ZapretArgumentWhitelist.Validate(args, out _));
}

public class NftRulesTests
{
    [Fact]
    public void Base_table_queues_web_traffic_and_skips_own_packets()
    {
        var s = NftRules.Build(ZapretCatalog.Instance.Get("z1", DnsMode.None));
        Assert.StartsWith("table inet passdpi\ndelete table inet passdpi\n", s); // idempotent replace
        Assert.Contains("meta mark & 0x40000000 != 0 return", s);
        Assert.Contains("tcp dport { 80, 443 } ct original packets 1-12 queue num 200 bypass", s);
        Assert.Contains("meta mark & 0x40000000 != 0 notrack", s);
        Assert.DoesNotContain("udp", s);
        Assert.DoesNotContain("dnat", s);
        Assert.DoesNotContain("reject", s);
    }

    [Fact]
    public void Addons_add_quic_reject_and_dns_redirect()
    {
        var s = NftRules.Build(ZapretCatalog.Instance.Get("z4", DnsMode.Yandex, blockQuic: true));
        Assert.Contains("udp dport 443 reject", s);
        Assert.Contains("dnat ip to 77.88.8.8:1253", s);
        Assert.Contains("dnat ip6 to [2a02:6b8::feed:0ff]:1253", s);
        Assert.Contains("ip daddr != 127.0.0.0/8", s); // the local stub resolver is left alone
    }

    [Fact]
    public void Custom_udp_filters_also_queue_udp_443()
    {
        var p = ZapretCatalog.Instance.Find("custom", "--filter-udp=443 --lua-desync=fake:blob=fake_default_quic")!;
        Assert.Contains("udp dport 443 ct original packets 1-12 queue num 200 bypass", NftRules.Build(p));
    }
}

public class LinuxPlatformTests
{
    [Fact]
    public void Default_route_with_lowest_metric_wins()
    {
        var lines = new[]
        {
            "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT",
            "wlan0\t00000000\t0101A8C0\t0003\t0\t0\t600\t00000000\t0\t0\t0",
            "eth0\t00000000\t0100A8C0\t0003\t0\t0\t100\t00000000\t0\t0\t0",
            "eth0\t0000A8C0\t00000000\t0001\t0\t0\t100\t00FFFFFF\t0\t0\t0",
        };
        Assert.Equal(("eth0", "192.168.0.1"), LinuxHostPlatform.ParseDefaultRoute(lines));
    }

    [Fact]
    public void No_default_route_gives_null()
    {
        var lines = new[] { "Iface\tDestination\tGateway", "eth0\t0000A8C0\t00000000\t0001\t0\t0\t100\t00FFFFFF\t0\t0\t0" };
        Assert.Null(LinuxHostPlatform.ParseDefaultRoute(lines));
    }
}

public class LinuxInstallerTests
{
    [Fact]
    public void Polkit_rule_only_allows_the_owner_to_start_and_stop_passdpi()
    {
        var rule = LinuxInstaller.PolkitRule("alice");
        Assert.Contains("subject.user == \"alice\"", rule);
        Assert.Contains("action.lookup(\"unit\") == \"passdpi.service\"", rule);
        Assert.DoesNotContain("enable", rule);
        Assert.Throws<ArgumentException>(() => LinuxInstaller.PolkitRule("x\"); evil(\""));
    }

    [Fact]
    public void Unit_file_runs_the_installed_service()
    {
        var unit = LinuxInstaller.UnitFile("/opt/passdpi/passdpi-service");
        Assert.Contains("ExecStart=/opt/passdpi/passdpi-service\n", unit);
        Assert.Contains("RuntimeDirectory=passdpi", unit);
        Assert.Contains("WantedBy=multi-user.target", unit);
    }

    [Fact]
    public void Largest_png_is_taken_from_the_app_icon()
    {
        var ico = File.ReadAllBytes(Path.Combine(RepoRoot(), "src", "PassDpi.App", "Assets", "passdpi.ico"));
        var png = LinuxInstaller.LargestPng(ico)!;
        Assert.Equal(0x89, png[0]);
        Assert.Equal(256, (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]); // IHDR width
    }

    internal static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "PassDpi.sln"))) dir = Path.GetDirectoryName(dir)!;
        return dir;
    }
}

public class ZapretFilesTests
{
    /// <summary>
    /// Runs against the real release archive when PASSDPI_ZAPRET2_ARCHIVE points to zapret2-v1.0.8.tar.gz
    /// (the archive is 9.5 MB, so it isn't kept in the repository).
    /// </summary>
    [Fact]
    public void Real_archive_yields_the_pinned_files()
    {
        var path = Environment.GetEnvironmentVariable("PASSDPI_ZAPRET2_ARCHIVE");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var archive = File.ReadAllBytes(path);
        foreach (var arch in new[] { "x64", "arm64" })
        {
            var (files, license) = ZapretFiles.Extract(archive, arch);
            Assert.Equal(new[] { "nfqws2", "zapret-antidpi.lua", "zapret-lib.lua" }, files.Keys.Order());
            Assert.NotNull(license);
            Assert.Equal(0x7F, files["nfqws2"][0]); // ELF
        }
    }

    [Fact]
    public void Tampered_archive_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => ZapretFiles.Extract(new byte[] { 1, 2, 3 }, "x64"));
    }
}
