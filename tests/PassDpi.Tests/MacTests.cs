using PassDpi.Core;
using PassDpi.Core.Mac;
using PassDpi.Engine;
using PassDpi.Engine.Spoof;
using Xunit;

namespace PassDpi.Tests;

public class SpoofCatalogTests
{
    private static readonly SpoofCatalog C = SpoofCatalog.Instance;

    [Fact]
    public void Test_order_is_lightest_first_and_fallback_exists()
    {
        Assert.Equal(new[] { "s1", "s2", "s3", "s4", "s5", "s6" }, C.TestOrder);
        Assert.Contains(C.FallbackBaseId, C.TestOrder);
        Assert.Equal(C.TestOrder.Count * 3, C.BuiltIn.Count);
    }

    [Fact]
    public void Every_builtin_profile_passes_the_custom_whitelist()
    {
        foreach (var p in C.BuiltIn)
        {
            var parsed = SpoofArgumentWhitelist.Validate(p.ArgsText, out var error);
            Assert.True(parsed != null, $"{p.Id}: {error}");
            Assert.Equal(p.Args, parsed); // already in the "--name=value" form the engine gets
        }
    }

    [Fact]
    public void Dns_addons_and_traits()
    {
        var p = C.Get("s5", DnsMode.Cloudflare);
        Assert.Equal("s5-cfdns", p.Id);
        Assert.Equal(DnsMode.Cloudflare, p.Dns);
        Assert.True(p.Traits.HasFlag(ProfileTraits.FakePackets) && p.Traits.HasFlag(ProfileTraits.DnsRedirect));
        Assert.Contains("--dns-mode=system", C.Get("s1", DnsMode.None).Args);
        Assert.Contains("--dns-addr=77.88.8.8:1253", C.Get("s1", DnsMode.Yandex).Args);
        Assert.Equal(ProfileTraits.None, C.Get("s3", DnsMode.None).Traits);
    }

    [Fact]
    public void Quic_block_does_not_exist_for_a_proxy()
    {
        var p = C.Get("s2", DnsMode.None, blockQuic: true);
        Assert.Equal("s2", p.Id);
        Assert.Same(p, C.WithQuicBlock(p));
        Assert.False(p.Traits.HasFlag(ProfileTraits.BlocksQuic));
    }

    [Fact]
    public void Find_resolves_builtin_and_custom()
    {
        Assert.Same(C.Get("s4", DnsMode.Yandex), C.Find("s4-ydns", null));
        Assert.Null(C.Find("z4", null));
        var custom = C.Find(ProfileCatalog.CustomId, "--desync-tls-split-mode chunk:5 --desync-tls-disorder");
        Assert.NotNull(custom);
        Assert.Equal(new[] { "--desync-tls-split-mode=chunk:5", "--desync-tls-disorder" }, custom!.Args);
    }
}

public class SpoofWhitelistTests
{
    [Theory]
    [InlineData("--desync-tls-fake-seq-offset -10000", "--desync-tls-fake-seq-offset=-10000")]
    [InlineData("--desync-tls-fake-seq-offset=-10000", "--desync-tls-fake-seq-offset=-10000")]
    [InlineData("--ipv6=false", "--ipv6=false")]
    [InlineData("--desync-tls-disorder=true", "--desync-tls-disorder=true")]
    [InlineData("--dns-mode https --dns-https-url https://dns.google/dns-query", "--dns-mode=https --dns-https-url=https://dns.google/dns-query")]
    [InlineData("--desync-safe-sni www.example.com", "--desync-safe-sni=www.example.com")]
    public void Accepts_and_normalises(string input, string expected) =>
        Assert.Equal(expected.Split(' '), SpoofArgumentWhitelist.Validate(input, out _));

    [Theory]
    [InlineData("--listen-addr 0.0.0.0:8080")]          // would expose the proxy to the network
    [InlineData("--app-mode socks5")]
    [InlineData("--auto-configure-network")]
    [InlineData("--config /tmp/x.toml")]                // reads a file
    [InlineData("--clean")]
    [InlineData("--log-level debug")]
    [InlineData("--desync-tls-fake-preflight-data /etc/passwd")]
    [InlineData("--desync-tls-split-mode chunk:0")]
    [InlineData("--desync-tls-split-mode evil")]
    [InlineData("--desync-tls-fake-preflight 9999")]
    [InlineData("--dns-addr 1.1.1.1")]                  // no port
    [InlineData("--dns-https-url http://1.1.1.1/dns-query")] // not https
    [InlineData("--dns-https-url https://x/a?b=$(id)")]
    [InlineData("--ipv6")]                              // needs an explicit value
    [InlineData("--desync-tls-split-mode")]             // missing value
    [InlineData("serve")]
    [InlineData("")]
    public void Rejects(string input) => Assert.Null(SpoofArgumentWhitelist.Validate(input, out _));

    [Fact]
    public void Rejects_overlong_input() =>
        Assert.Null(SpoofArgumentWhitelist.Validate(string.Join(' ', Enumerable.Repeat("--desync-tls-disorder", 41)), out _));
}

public class SpoofEngineTests
{
    [Fact]
    public void Base_args_listen_on_loopback_and_read_no_config()
    {
        var args = SpoofDpiEngine.BaseArgs();
        Assert.Equal("serve", args[0]);
        Assert.Contains("--clean", args);
        Assert.Contains($"--listen-addr=127.0.0.1:{SpoofDpiEngine.Port}", args);
        Assert.Contains("--app-mode=http", args);
        Assert.Contains("--auto-configure-network", args);
    }

    [Fact]
    public void Network_services_skip_header_and_keep_disabled()
    {
        const string output = "An asterisk (*) denotes that a network service is disabled.\nWi-Fi\nThunderbolt Bridge\n*USB 10/100/1000 LAN\n\n";
        Assert.Equal(new[] { "Wi-Fi", "Thunderbolt Bridge", "USB 10/100/1000 LAN" }, SpoofDpiEngine.ParseServices(output));
    }

    [Theory]
    [InlineData("URL: http://127.0.0.1:28080/spoofdpi.pac\nEnabled: Yes\n", true)]
    [InlineData("URL: http://127.0.0.1:28080/spoofdpi.pac\nEnabled: No\n", false)]   // already off
    [InlineData("URL: http://proxy.corp.example/proxy.pac\nEnabled: Yes\n", false)]  // someone else's: never touched
    [InlineData("URL: http://127.0.0.1:280800/x.pac\nEnabled: Yes\n", false)]
    [InlineData("URL: (null)\nEnabled: No\n", false)]
    public void Recognises_only_our_pac_url(string output, bool ours) => Assert.Equal(ours, SpoofDpiEngine.IsOurPac(output));

    [Fact]
    public void Archive_with_wrong_hash_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => SpoofFiles.Extract(new byte[] { 1, 2, 3 }, "arm64"));
        Assert.Throws<PlatformNotSupportedException>(() => SpoofManifest.For("riscv64"));
    }

    [Fact]
    public void Manifest_points_at_the_official_release()
    {
        foreach (var arch in new[] { "arm64", "x64" })
        {
            var (url, archive, exe) = SpoofManifest.For(arch);
            Assert.StartsWith($"https://github.com/xvzc/SpoofDPI/releases/download/v{SpoofManifest.Version}/", url);
            Assert.Equal(64, archive.Length);
            Assert.Equal(64, exe.Length);
        }
    }
}

public class MacPlatformTests
{
    [Fact]
    public void Parses_default_route()
    {
        const string output = """
               route to: default
            destination: default
                   mask: default
                gateway: 192.168.1.1
              interface: en0
                  flags: <UP,GATEWAY,DONE,STATIC,PRCLONING,GLOBAL>
            """;
        Assert.Equal(("en0", "192.168.1.1"), MacHostPlatform.ParseDefaultRoute(output));
        Assert.Null(MacHostPlatform.ParseDefaultRoute("route: writing to routing socket: not in table"));
        Assert.Null(MacHostPlatform.ParseDefaultRoute("gateway: fe80::1\ninterface: en0")); // IPv4 only, like the other platforms
    }

    [Fact]
    public void Parses_arp_mac_with_dropped_zeros()
    {
        Assert.Equal("A42BB0010203", MacHostPlatform.ParseArpMac("? (192.168.1.1) at a4:2b:b0:1:2:3 on en0 ifscope [ethernet]\n"));
        Assert.Equal("", MacHostPlatform.ParseArpMac("? (192.168.1.1) at (incomplete) on en0 ifscope [ethernet]\n"));
    }

    [Fact]
    public void Finds_wifi_devices()
    {
        const string output = "\nHardware Port: Ethernet\nDevice: en0\nEthernet Address: aa:bb:cc:dd:ee:ff\n\nHardware Port: Wi-Fi\nDevice: en1\nEthernet Address: 11:22:33:44:55:66\n";
        Assert.Equal(new[] { "en1" }, MacHostPlatform.WifiDevices(output));
    }

    [Fact]
    public void Ssid_is_null_when_redacted()
    {
        Assert.Equal("Ev Ağı", MacHostPlatform.ParseSsid("<dictionary> {\n  SSID : Ev Ağı\n}"));
        Assert.Null(MacHostPlatform.ParseSsid("<dictionary> {\n  SSID : <redacted>\n}"));
        Assert.Null(MacHostPlatform.ParseSsid("<dictionary> {\n  InterfaceType : WiFi\n}"));
    }

    [Fact]
    public void Reads_launchd_state_and_pid_of_the_job_only()
    {
        const string running = "system/com.hexolight.passdpi = {\n\tactive count = 1\n\tpath = /Library/LaunchDaemons/com.hexolight.passdpi.plist\n\tstate = running\n\n\tprogram = /x\n\tendpoints = {\n\t\tstate = waiting\n\t}\n\tpid = 4242\n}";
        Assert.Equal(4u, LaunchdServiceControl.ParseState(running));
        Assert.Equal(4242u, LaunchdServiceControl.ParsePid(running));

        const string idle = "system/com.hexolight.passdpi = {\n\tstate = not running\n\tjob = {\n\t\tpid = 1\n\t}\n}";
        Assert.Equal(1u, LaunchdServiceControl.ParseState(idle));
        Assert.Equal(0u, LaunchdServiceControl.ParsePid(idle));
    }

    [Fact]
    public void Plist_runs_the_fixed_service_path_and_respects_autostart()
    {
        var on = LaunchdServiceControl.Plist(AppPaths.MacInstallDir + "/passdpi-service", runAtLoad: true);
        Assert.Contains("<string>com.hexolight.passdpi</string>", on);
        Assert.Contains("<string>/Library/Application Support/PassDPI/passdpi-service</string>", on);
        Assert.Contains("<key>RunAtLoad</key>\n    <true/>", on);
        Assert.Contains("<key>Crashed</key>", on);
        Assert.DoesNotContain("SuccessfulExit", on);
        Assert.Contains("<key>RunAtLoad</key>\n    <false/>", LaunchdServiceControl.Plist("/x", runAtLoad: false));
        Assert.Contains("&lt;", LaunchdServiceControl.Plist("/a<b", false)); // escaped
    }

    [Fact]
    public void Elevation_script_quotes_every_argument_and_uses_roots_home()
    {
        var script = string.Join('\n', AppleScript.Script);
        Assert.Contains("quoted form of", script);
        Assert.Contains("HOME=/var/root", script);
        Assert.Contains("with administrator privileges", script);
        Assert.DoesNotContain("argv as text", script); // never joined unquoted
        Assert.Contains("'" + AppPaths.MacLaunchdPlist + "'", LaunchdServiceControl.StartScript);
    }

    [Fact]
    public void Paths_are_fixed_and_root_owned_locations()
    {
        Assert.StartsWith(AppPaths.MacInstallDir + "/", AppPaths.MacSocketPath);
        Assert.StartsWith("/Library/LaunchDaemons/", AppPaths.MacLaunchdPlist);
        Assert.DoesNotContain("/var/run", AppPaths.MacRuntimeDir);
    }
}
