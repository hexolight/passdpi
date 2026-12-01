using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PassDpi.Core;
using PassDpi.Core.Protocol;

// Usage: PassDpi.Bench [--profiles all|id,id,...] [--rounds 5] [--dl 3] [--pace 15] [--off-every 6]
//                      [--no-upload] [--quic] [--out results.json]
//        PassDpi.Bench --idle 60        (CPU used by the service and engine while nothing is measured)
// Needs the PassDPI service; run as the user who installed it. Restores the previous state at the end.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = Encoding.UTF8;

string Arg(string name, string fallback)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

if (args.Contains("--idle"))
{
    var secs = int.Parse(Arg("--idle", "60"));
    var a = Cpu.Snapshot();
    await Task.Delay(TimeSpan.FromSeconds(secs));
    var b = Cpu.Snapshot();
    foreach (var name in new[] { "PassDpi.Service.exe", "goodbyedpi.exe" })
        if (a.TryGetValue(name, out var x) && b.TryGetValue(name, out var y))
            Console.WriteLine($"{name}: {(y.CpuMs - x.CpuMs):0.0} ms CPU in {secs} s = {(y.CpuMs - x.CpuMs) / (secs * 10.0):0.000}% of one core, base priority {y.Priority}");
    return;
}

var rounds = int.Parse(Arg("--rounds", "5"));
var dlRuns = int.Parse(Arg("--dl", "3"));
var offEvery = int.Parse(Arg("--off-every", "6"));
var outFile = Arg("--out", "bench.json");
var timeout = TimeSpan.FromSeconds(3);
var withUpload = !args.Contains("--no-upload");
var withQuic = args.Contains("--quic");
// Be a polite client: the speed endpoint rate-limits (429 after ~20 quick 10 MB downloads). Wait between
// transfers, and stop ALL transfers for the rest of the run at the first error. Never switch servers instead.
var pace = TimeSpan.FromSeconds(int.Parse(Arg("--pace", "15")));
string? transfersStopped = null;

// Fragmentation-only candidates (documented flags, no fake packets), to see if something lighter than -5 works.
var composites = new Dictionary<string, string>
{
    ["x-native"] = "-f 2 -e 2 --native-frag --max-payload",
    ["x-reverse"] = "-f 2 -e 2 --reverse-frag --max-payload",
    ["x-sni-native"] = "-f 2 -e 2 --native-frag --frag-by-sni --max-payload",
    ["x-sni-reverse"] = "-f 2 -e 2 --reverse-frag --frag-by-sni --max-payload",
};

var before = await Pipe.Send(new PipeMessage { Command = Command.GetStatus });
var st = before.Status!;
var sites = st.Sites.Select(s => (Host: new Uri(s.Url).Host, s.IsControl)).ToList();
if (sites.All(s => s.Host != "gateway.discord.gg")) sites.Add(("gateway.discord.gg", false)); // where Discord drops show up

var wanted = Arg("--profiles", "all");
var ids = wanted == "all"
    ? composites.Keys.Concat(st.Profiles.Where(p => p.Id != "custom").Select(p => p.Id)).ToList()
    : wanted.Split(',').ToList();

// Interleave engine-off runs: their spread is the noise floor.
var plan = new List<string> { "off" };
for (var i = 0; i < ids.Count; i++)
{
    plan.Add(ids[i]);
    if ((i + 1) % offEvery == 0 && i + 1 < ids.Count) plan.Add("off");
}
plan.Add("off");

var dns = NetworkInterface.GetAllNetworkInterfaces()
    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
    .SelectMany(n => n.GetIPProperties().DnsAddresses)
    .First(a => a.AddressFamily == AddressFamily.InterNetwork);
Console.WriteLine($"service {st.Version}, DNS {dns}, {rounds} rounds, {dlRuns}x10 MB download, {plan.Count} runs, sites: {string.Join(", ", sites.Select(s => s.Host + (s.IsControl ? "*" : "")))}");

var results = new List<Row>();
var total = Stopwatch.StartNew();
try
{
    foreach (var id in plan)
    {
        var row = new Row { Id = id };
        await Pipe.Send(new PipeMessage { Command = Command.Stop });
        if (id != "off")
        {
            var sw = Stopwatch.StartNew();
            var target = id;
            if (composites.TryGetValue(id, out var custom))
            {
                var set = await Pipe.Send(new PipeMessage { Command = Command.SetCustomArgs, CustomArgs = custom });
                if (!set.Ok) { Console.WriteLine($"{id}: {set.Error}"); continue; }
                target = "custom";
            }
            var ap = await Pipe.Send(new PipeMessage { Command = Command.Apply, ProfileId = target });
            if (!ap.Ok) { Console.WriteLine($"{id}: {ap.Error}"); continue; }
            ServiceStatus? s;
            do
            {
                await Task.Delay(50);
                s = (await Pipe.Send(new PipeMessage { Command = Command.GetStatus })).Status;
            } while (s!.State != EngineState.Running && s.State != EngineState.Error && sw.Elapsed < TimeSpan.FromSeconds(15));
            if (s.State != EngineState.Running) { Console.WriteLine($"{id}: did not start ({s.LastMessage})"); continue; }
            row.StartMs = sw.ElapsedMilliseconds;
        }
        await Task.Delay(500);

        for (var r = 0; r < rounds; r++)
        {
            var probes = await Task.WhenAll(sites.Select(s => Net.Probe(s.Host, dns, timeout)));
            for (var k = 0; k < sites.Count; k++) row.Probes.Add(new Sample(sites[k].Host, sites[k].IsControl, probes[k]));
        }

        double EngineCpu() => id != "off" && Cpu.Snapshot().TryGetValue("goodbyedpi.exe", out var c) ? c.CpuMs : double.NaN;
        var downCpu = 0.0;
        for (var d = 0; d < dlRuns && transfersStopped == null; d++)
        {
            await Task.Delay(pace);
            var c0 = EngineCpu(); // after the pause, so idle traffic isn't counted
            var (mbps, err) = await Net.Download(10_000_000);
            downCpu += EngineCpu() - c0;
            if (mbps is { } m) row.Down.Add(m);
            else { row.Errors.Add("down " + err); transfersStopped = err; Console.WriteLine($"!! download failed ({err}); no more transfers in this run"); }
        }
        if (row.Down.Count > 0 && row.Errors.Count == 0 && double.IsFinite(downCpu)) row.CpuMsPerDown = downCpu / row.Down.Count;
        if (withUpload && transfersStopped == null)
        {
            await Task.Delay(pace);
            var c0 = EngineCpu();
            var (mbps, err) = await Net.Upload(5_000_000);
            if (mbps is { } m)
            {
                row.Up.Add(m);
                if (EngineCpu() - c0 is var used && double.IsFinite(used)) row.CpuMsUp = used;
            }
            else { row.Errors.Add("up " + err); transfersStopped = err; Console.WriteLine($"!! upload failed ({err}); no more transfers in this run"); }
        }

        if (withQuic)
            foreach (var s in sites) row.Quic[s.Host] = await Net.Http3(s.Host, timeout);

        results.Add(row);
        Console.WriteLine($"[{total.Elapsed:mm\\:ss}] {row.Summary()}");
    }
}
finally
{
    // Put back exactly what was there before.
    await Pipe.Send(new PipeMessage { Command = Command.SetCustomArgs, CustomArgs = st.CustomArgs });
    if (st.Enabled) await Pipe.Send(new PipeMessage { Command = Command.Apply, ProfileId = st.ManualProfileId });
    else await Pipe.Send(new PipeMessage { Command = Command.Stop });
    File.WriteAllText(outFile, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
    Console.WriteLine($"restored; wrote {Path.GetFullPath(outFile)} after {total.Elapsed:mm\\:ss}");
}

// ------------------------------------------------------------------ table
var off = results.Where(r => r.Id == "off").ToList();
if (off.Count == 0) return;
Console.WriteLine();
Console.WriteLine($"Engine off ({off.Count} runs): latency {string.Join("/", off.Select(o => o.ControlLatency.ToString("0")))} ms, " +
                  $"download {string.Join("/", off.Select(o => Stat.Median(o.Down).ToString("0")))} Mbps, upload {string.Join("/", off.Select(o => Stat.Median(o.Up).ToString("0")))} Mbps");
Console.WriteLine("| Profile | Blocked sites | Normal sites | DNS ms | TCP+TLS ms | TTFB ms | Latency vs off | Down Mbps | vs off | Up Mbps | vs off | CPU ms/10 MB | CPU ms up |");
Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
foreach (var (r, idx) in results.Select((r, idx) => (r, idx)).Where(x => x.r.Id != "off"))
{
    // The line itself drifts over minutes, so compare with the engine-off runs right before and after this profile.
    var near = new[] { results.Take(idx).LastOrDefault(o => o.Id == "off"), results.Skip(idx).FirstOrDefault(o => o.Id == "off") }.OfType<Row>().ToList();
    double offLat = near.Average(o => o.ControlLatency), offDown = Stat.Median(near.SelectMany(o => o.Down)), offUp = Stat.Median(near.SelectMany(o => o.Up));
    Console.WriteLine($"| {r.Id} | {r.TargetOk}/{r.TargetAll} | {r.ControlOk}/{r.ControlAll} | {r.Dns:0} | {r.Tls:0} | {r.Ttfb:0} | {r.ControlLatency - offLat:+0;-0;0} ms ({Pct(r.ControlLatency, offLat)}) | " +
                      $"{Stat.Median(r.Down):0} | {Pct(Stat.Median(r.Down), offDown)} | {Stat.Median(r.Up):0} | {Pct(Stat.Median(r.Up), offUp)} | {r.CpuMsPerDown:0} | {r.CpuMsUp:0} |");
}

static string Pct(double v, double b) => b > 0 ? $"{(v / b - 1) * 100:+0;-0;0}%" : "-";

// ------------------------------------------------------------------ types

internal sealed record ProbeTiming(bool Ok, double Dns, double Tls, double Ttfb, string? Error, string? Ip);

internal sealed record Sample(string Host, bool IsControl, ProbeTiming T);

internal sealed class Row
{
    public string Id { get; set; } = "";
    public long StartMs { get; set; }
    public List<Sample> Probes { get; set; } = new();
    public List<double> Down { get; set; } = new();
    public List<double> Up { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public Dictionary<string, string> Quic { get; set; } = new();
    public double? CpuMsPerDown { get; set; }
    public double? CpuMsUp { get; set; }

    private IEnumerable<Sample> Controls => Probes.Where(p => p.IsControl);
    private IEnumerable<ProbeTiming> OkControls => Controls.Where(p => p.T.Ok).Select(p => p.T);
    public int TargetAll => Probes.Count(p => !p.IsControl);
    public int TargetOk => Probes.Count(p => !p.IsControl && p.T.Ok);
    public int ControlAll => Controls.Count();
    public int ControlOk => Controls.Count(p => p.T.Ok);
    // Latency is compared on the normal sites only: blocked ones have no engine-off value to compare with.
    public double Dns => Stat.Median(OkControls.Select(t => t.Dns));
    public double Tls => Stat.Median(OkControls.Select(t => t.Tls));
    public double Ttfb => Stat.Median(OkControls.Select(t => t.Ttfb));
    public double ControlLatency => Dns + Tls + Ttfb;

    public string Summary()
    {
        var perHost = Probes.GroupBy(p => p.Host + (p.IsControl ? "*" : "")).Where(g => g.Any(x => !x.T.Ok))
            .Select(g => $"{g.Key}={g.Count(x => x.T.Ok)}/{g.Count()}({string.Join(",", g.Where(x => !x.T.Ok).Select(x => x.T.Error).Distinct())})");
        return $"{Id,-13} start {StartMs,5} ms | blocked {TargetOk}/{TargetAll} normal {ControlOk}/{ControlAll} | dns {Dns:0} tls {Tls:0} ttfb {Ttfb:0} | " +
               $"down {string.Join("/", Down.Select(d => d.ToString("0")))} up {string.Join("/", Up.Select(d => d.ToString("0")))} | cpu {CpuMsPerDown:0}/{CpuMsUp:0} ms" +
               (Errors.Count > 0 ? " | ERR " + string.Join("; ", Errors) : "") +
               (Quic.Count > 0 ? " | h3 " + string.Join(" ", Quic.Select(q => q.Key + "=" + q.Value)) : "") +
               (perHost.Any() ? " | " + string.Join(" ", perHost) : "");
    }
}

internal static class Stat
{
    public static double Median(IEnumerable<double> xs)
    {
        var a = xs.OrderBy(x => x).ToArray();
        return a.Length == 0 ? double.NaN : a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }
}

internal static class Pipe
{
    private static int _id;

    public static async Task<PipeMessage> Send(PipeMessage m)
    {
        m.Kind = MessageKind.Request;
        m.Id = ++_id;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var p = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await p.ConnectAsync(5000, cts.Token);
        await MessageFraming.WriteAsync(p, m, cts.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (await MessageFraming.ReadLineAsync(p, buffer, chunk, cts.Token) is { } line)
            if (MessageFraming.Deserialize(line) is { Kind: MessageKind.Response } resp && resp.Id == m.Id) return resp;
        throw new IOException("Service closed the pipe");
    }
}

internal static class Net
{
    /// <summary>One cold visit: raw DNS query (no Windows cache), TCP + TLS with certificate check, first response byte.</summary>
    public static async Task<ProbeTiming> Probe(string host, IPAddress dnsServer, TimeSpan timeout)
    {
        double dns = 0, tls = 0;
        IPAddress? ip = null;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var sw = Stopwatch.StartNew();
            ip = await ResolveA(host, dnsServer, cts.Token);
            dns = sw.Elapsed.TotalMilliseconds;
            if (ip == null) return new(false, dns, 0, 0, "no-A-record", null);

            sw.Restart();
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await sock.ConnectAsync(new IPEndPoint(ip, 443), cts.Token);
            await using var ssl = new SslStream(new NetworkStream(sock));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cts.Token);
            tls = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            await ssl.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: Mozilla/5.0\r\nAccept: */*\r\nConnection: close\r\n\r\n"), cts.Token);
            var n = await ssl.ReadAsync(new byte[1], cts.Token);
            return n > 0 ? new(true, dns, tls, sw.Elapsed.TotalMilliseconds, null, ip.ToString()) : new(false, dns, tls, 0, "closed", ip.ToString());
        }
        catch (OperationCanceledException) { return new(false, dns, tls, 0, ip == null ? "dns-timeout" : tls == 0 ? "tls-timeout" : "ttfb-timeout", ip?.ToString()); }
        catch (Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return new(false, dns, tls, 0, ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name, ip?.ToString());
        }
    }

    private static async Task<IPAddress?> ResolveA(string host, IPAddress server, CancellationToken ct)
    {
        var q = new MemoryStream();
        var id = (ushort)Random.Shared.Next(1, 65535);
        q.Write([(byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in host.Split('.')) { q.WriteByte((byte)label.Length); q.Write(Encoding.ASCII.GetBytes(label)); }
        q.Write([0, 0, 1, 0, 1]);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(server, 53);
        await udp.SendAsync(q.ToArray(), ct);
        while (true)
        {
            var b = (await udp.ReceiveAsync(ct)).Buffer;
            if (b.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(b) != id) continue;
            int answers = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(6)), pos = SkipName(b, 12) + 4;
            for (var i = 0; i < answers; i++)
            {
                pos = SkipName(b, pos);
                int type = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(pos)), len = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(pos + 8));
                if (type == 1 && len == 4) return new IPAddress(b.AsSpan(pos + 10, 4));
                pos += 10 + len;
            }
            return null;
        }
    }

    private static int SkipName(byte[] b, int pos)
    {
        while (true)
        {
            if (b[pos] == 0) return pos + 1;
            if ((b[pos] & 0xC0) == 0xC0) return pos + 2;
            pos += b[pos] + 1;
        }
    }

    private static HttpClient Fresh() => new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(30) };

    public static async Task<(double? Mbps, string? Error)> Download(int bytes)
    {
        try
        {
            using var http = Fresh();
            using var resp = await http.GetAsync($"https://speed.cloudflare.com/__down?bytes={bytes}", HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return (null, $"HTTP {(int)resp.StatusCode}, Retry-After: {resp.Headers.RetryAfter?.ToString() ?? "none"}");
            var sw = Stopwatch.StartNew();
            await using var s = await resp.Content.ReadAsStreamAsync();
            var buf = new byte[65536];
            long got = 0;
            int n;
            while ((n = await s.ReadAsync(buf)) > 0) got += n;
            return got == bytes ? (got * 8 / sw.Elapsed.TotalSeconds / 1e6, null) : (null, $"short read {got}");
        }
        catch (Exception ex) { return (null, ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message); }
    }

    /// <summary>HTTP/3 only, no fallback: tells whether the site is reachable over QUIC.</summary>
    public static async Task<string> Http3(string host, TimeSpan timeout)
    {
        try
        {
            using var http = Fresh();
            using var cts = new CancellationTokenSource(timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/") { Version = HttpVersion.Version30, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            var sw = Stopwatch.StartNew();
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return $"ok({sw.ElapsedMilliseconds})";
        }
        catch (OperationCanceledException) { return "timeout"; }
        catch (Exception ex) { return ex.GetBaseException().GetType().Name; }
    }

    public static async Task<(double? Mbps, string? Error)> Upload(int bytes)
    {
        try
        {
            using var http = Fresh();
            var sw = Stopwatch.StartNew();
            using var resp = await http.PostAsync("https://speed.cloudflare.com/__up", new ByteArrayContent(new byte[bytes]));
            return resp.IsSuccessStatusCode ? (bytes * 8.0 / sw.Elapsed.TotalSeconds / 1e6, null) : (null, ((int)resp.StatusCode).ToString());
        }
        catch (Exception ex) { return (null, ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message); }
    }
}

/// <summary>Process CPU times via NtQuerySystemInformation: readable without admin even for LocalSystem processes.</summary>
internal static partial class Cpu
{
    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int needed);

    public static unsafe Dictionary<string, (double CpuMs, int Priority)> Snapshot()
    {
        var size = 1 << 20;
        while (true)
        {
            var mem = Marshal.AllocHGlobal(size);
            try
            {
                var rc = NtQuerySystemInformation(5, mem, size, out var needed); // SystemProcessInformation
                if (rc == unchecked((int)0xC0000004)) { size = needed + 65536; continue; }
                if (rc != 0) throw new InvalidOperationException($"NtQuerySystemInformation 0x{rc:X8}");
                var map = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
                var p = (byte*)mem;
                while (true)
                {
                    var nameLen = *(ushort*)(p + 56);
                    var namePtr = *(char**)(p + 64);
                    if (namePtr != null)
                        map[new string(namePtr, 0, nameLen / 2)] = ((*(long*)(p + 40) + *(long*)(p + 48)) / 10_000.0, *(int*)(p + 72));
                    var next = *(uint*)p;
                    if (next == 0) return map;
                    p += next;
                }
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }
}
