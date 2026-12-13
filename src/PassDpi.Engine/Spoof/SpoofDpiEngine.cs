using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using PassDpi.Core;
using PassDpi.Core.Unix;

namespace PassDpi.Engine.Spoof;

/// <summary>
/// SpoofDPI on macOS: a local HTTP proxy on 127.0.0.1 that changes the TLS ClientHello of the connections it carries.
/// SpoofDPI points the system proxy (a PAC URL) at itself while it runs and undoes that when it exits cleanly, so it
/// is always stopped with SIGTERM; after a crash, PassDPI turns off the proxy setting itself. Owns the single
/// spoofdpi child process.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class SpoofDpiEngine : IEngine
{
    public string Name => "SpoofDPI";
    public string Version => SpoofManifest.Version;
    public IProfileCatalog Profiles => SpoofCatalog.Instance;

    /// <summary>A fixed port outside macOS's range for outgoing connections (49152-65535).</summary>
    public const int Port = 28080;
    public static readonly Uri ProxyUri = new($"http://127.0.0.1:{Port}");
    /// <summary>What SpoofDPI sets as the system's proxy auto-configuration URL.</summary>
    public static readonly string PacUrl = $"http://127.0.0.1:{Port}/spoofdpi.pac";

    public Uri? Proxy => ProxyUri;

    private static readonly TimeSpan MaxStartWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly string _engineDir;
    private readonly ILog _log;
    private readonly object _gate = new();
    private Process? _proc;
    private bool _stopping;
    private int _outputLines;

    public event Action<int>? Crashed;

    public EngineProfile? Current { get; private set; }
    public bool IsRunning { get { lock (_gate) return _proc is { HasExited: false }; } }

    public SpoofDpiEngine(string engineDir, ILog log)
    {
        _engineDir = engineDir;
        _log = log;
    }

    public string ExePath => Path.Combine(_engineDir, SpoofManifest.ExeName);

    public bool VerifyInstalled(out string? problem) => SpoofFiles.Verify(_engineDir, out problem);

    /// <summary>
    /// The fixed part of every command line. --clean: no config file is read (not even /etc/spoofdpi.toml), so only
    /// these arguments and the profile's decide what SpoofDPI does.
    /// </summary>
    internal static IReadOnlyList<string> BaseArgs() => new[]
    {
        "serve",
        "--clean",
        "--no-tui",
        "--app-mode=http",
        $"--listen-addr=127.0.0.1:{Port}",
        "--auto-configure-network",
        "--log-level=info",
    };

    public async Task<bool> StartAsync(EngineProfile profile, CancellationToken ct)
    {
        Stop();

        if (!SpoofFiles.Verify(_engineDir, out var problem))
        {
            _log.Error($"Engine files failed verification: {problem}. Refusing to start.");
            return false;
        }
        if (!UnixSecurity.IsRootOnlyWritable(_engineDir))
        {
            _log.Error($"{_engineDir} can be changed by non-root users. Refusing to start.");
            return false;
        }

        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = new ProcessStartInfo(ExePath)
        {
            WorkingDirectory = _engineDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in BaseArgs()) psi.ArgumentList.Add(a);
        foreach (var a in profile.Args) psi.ArgumentList.Add(a);
        // No config from the environment either.
        psi.Environment.Remove("SPOOFDPI_CONFIG");
        psi.Environment.Remove("XDG_CONFIG_HOME");
        psi.Environment["HOME"] = "/var/empty";

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _outputLines = 0;
        p.OutputDataReceived += (_, e) => OnOutput(e.Data);
        p.ErrorDataReceived += (_, e) => OnOutput(e.Data);
        p.Exited += (_, _) => OnExited(p, exited);

        int pid;
        try
        {
            lock (_gate)
            {
                _stopping = false;
                p.Start();
                pid = p.Id;
                _proc = p;
                Current = profile;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
        }
        catch (Exception ex)
        {
            _log.Error($"Could not start the engine: {ex.Message}");
            Stop();
            return false;
        }
        _log.Info($"Engine started (pid {pid}): {profile.Name} [{profile.ArgsText}]");

        // Ready once spoofdpi itself listens on the port. Checking the owner of the listening socket also catches
        // another program that took the port first: then nothing must be sent there.
        var waited = Stopwatch.StartNew();
        var listening = false;
        while (waited.Elapsed < MaxStartWait && !exited.Task.IsCompleted && !(listening = IsListening(pid)))
            await Task.WhenAny(exited.Task, Task.Delay(PollInterval, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_proc != p || p.HasExited)
            {
                _log.Warn($"Engine exited during startup (code {SafeExit(p)}).");
                return false;
            }
        }
        if (!listening)
        {
            _log.Error($"spoofdpi is running but isn't listening on 127.0.0.1:{Port} (is another program using the port?).");
            Stop();
            return false;
        }
        _log.Info($"Engine ready after {waited.ElapsedMilliseconds} ms.");
        return true;
    }

    /// <summary>True when process <paramref name="pid"/> has a listening TCP socket on the proxy port.</summary>
    private static bool IsListening(int pid)
    {
        var r = Exec.TryRun("lsof", new[] { "-nP", "-a", "-p", pid.ToString(CultureInfo.InvariantCulture),
            $"-iTCP:{Port}", "-sTCP:LISTEN", "-t" }, timeoutMs: 3000);
        return r is { Ok: true } && r.Out.Split('\n').Any(l => l.Trim() == pid.ToString(CultureInfo.InvariantCulture));
    }

    private void OnOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (Interlocked.Increment(ref _outputLines) <= 40) _log.Info("[spoofdpi] " + AnsiRx().Replace(line, "").Trim());
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")] private static partial Regex AnsiRx();

    private void OnExited(Process p, TaskCompletionSource exited)
    {
        exited.TrySetResult();
        bool owned, unexpected;
        lock (_gate)
        {
            owned = _proc == p;
            unexpected = owned && !_stopping;
            if (owned) { _proc = null; Current = null; }
        }
        var code = SafeExit(p);
        if (owned) p.Dispose();
        if (unexpected)
        {
            // A crashed spoofdpi can't undo its proxy setting, and nothing listens there any more: undo it here.
            RemoveSystemChanges(_log);
            _log.Warn($"Engine exited unexpectedly (code {code}).");
            Crashed?.Invoke(code);
        }
    }

    private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }

    public void Stop()
    {
        Process? p;
        lock (_gate)
        {
            p = _proc;
            _stopping = true;
            _proc = null;
            Current = null;
        }
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                // SIGTERM lets spoofdpi put the system proxy back; SIGKILL only if it doesn't exit in time.
                Libc.Signal(p.Id, Libc.SigTerm);
                if (!p.WaitForExit(4000))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                    RemoveSystemChanges(_log);
                }
            }
            _log.Info("Engine stopped.");
        }
        catch (Exception ex) { _log.Warn($"Stopping engine: {ex.Message}"); }
        finally { p.Dispose(); }
    }

    private static string? ExeOf(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch { return null; }
    }

    public void KillOrphans()
    {
        var killed = false;
        foreach (var p in Process.GetProcessesByName(SpoofManifest.ExeName))
        {
            try
            {
                var path = ExeOf(p);
                if (path == ExePath)
                {
                    _log.Warn($"Stopping leftover engine process {p.Id}");
                    Libc.Signal(p.Id, Libc.SigTerm);
                    if (!p.WaitForExit(4000)) p.Kill();
                    killed = true;
                }
                else if (path != null) _log.Warn($"Another spoofdpi is running ({path}). It may conflict with PassDPI.");
            }
            catch { /* exited */ }
            finally { p.Dispose(); }
        }
        if (killed) RemoveSystemChanges(_log);
    }

    /// <summary>spoofdpi processes that aren't ours; they would distort every test.</summary>
    public List<string> FindForeignEngines()
    {
        var list = new List<string>();
        foreach (var p in Process.GetProcessesByName(SpoofManifest.ExeName))
        {
            try
            {
                var path = ExeOf(p);
                if (path != ExePath) list.Add(path ?? $"PID {p.Id}");
            }
            catch { list.Add($"PID {p.Id}"); }
            finally { p.Dispose(); }
        }
        return list;
    }

    /// <summary>
    /// Turns off the automatic proxy configuration on every network service where it still points at our PAC URL.
    /// Settings that point anywhere else are not touched.
    /// </summary>
    public void RemoveSystemChanges(ILog log)
    {
        var list = Exec.TryRun("networksetup", new[] { "-listallnetworkservices" }, timeoutMs: 10000);
        if (list is not { Ok: true }) { log.Warn("Could not list network services to check the proxy setting."); return; }
        foreach (var service in ParseServices(list.Out))
        {
            var r = Exec.TryRun("networksetup", new[] { "-getautoproxyurl", service }, timeoutMs: 10000);
            if (r is not { Ok: true } || !IsOurPac(r.Out)) continue;
            var off = Exec.TryRun("networksetup", new[] { "-setautoproxystate", service, "off" }, timeoutMs: 10000);
            if (off is { Ok: true }) log.Info($"Turned off the PassDPI proxy setting on \"{service}\"");
            else log.Warn($"Could not turn off the proxy setting on \"{service}\"");
        }
    }

    /// <summary>Service names from <c>networksetup -listallnetworkservices</c>; disabled ones start with "*".</summary>
    internal static List<string> ParseServices(string output) => output.Split('\n')
        .Skip(1) // "An asterisk (*) denotes that a network service is disabled."
        .Select(l => l.Trim().TrimStart('*').Trim())
        .Where(l => l.Length > 0)
        .ToList();

    /// <summary>"URL: http://127.0.0.1:28080/spoofdpi.pac" and "Enabled: Yes" from <c>-getautoproxyurl</c>.</summary>
    internal static bool IsOurPac(string output)
    {
        string? url = null;
        var enabled = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("URL:", StringComparison.Ordinal)) url = line[4..].Trim();
            else if (line.StartsWith("Enabled:", StringComparison.Ordinal)) enabled = line[8..].Trim() == "Yes";
        }
        return enabled && url != null && url.StartsWith(ProxyUri.GetLeftPart(UriPartial.Authority) + "/", StringComparison.Ordinal);
    }

    public void Dispose() => Stop();
}
