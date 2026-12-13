using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using PassDpi.Core;
using PassDpi.Core.Linux;
using PassDpi.Core.Unix;

namespace PassDpi.Engine.Zapret;

/// <summary>
/// zapret2's nfqws2 on Linux. nfqws2 reads packets from an NFQUEUE; the <see cref="NftRules"/> table sends it the
/// first packets of each web connection. Owns the single nfqws2 child process and that table.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ZapretEngine : IEngine
{
    public string Name => "zapret2";
    public string Version => ZapretManifest.Version;
    public IProfileCatalog Profiles => ZapretCatalog.Instance;

    private static readonly TimeSpan MaxStartWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    private const string QueueFile = "/proc/net/netfilter/nfnetlink_queue";

    private readonly string _engineDir;
    private readonly ILog _log;
    private readonly object _gate = new();
    private Process? _proc;
    private bool _stopping;
    private int _outputLines;

    public event Action<int>? Crashed;

    public EngineProfile? Current { get; private set; }
    public bool IsRunning { get { lock (_gate) return _proc is { HasExited: false }; } }

    public ZapretEngine(string engineDir, ILog log)
    {
        _engineDir = engineDir;
        _log = log;
    }

    public string ExePath => Path.Combine(_engineDir, ZapretManifest.ExeName);

    public bool VerifyInstalled(out string? problem) => ZapretFiles.Verify(_engineDir, out problem);

    /// <summary>The fixed part of every command line; the profile only adds filters and desync calls.</summary>
    internal IReadOnlyList<string> BaseArgs() => new[]
    {
        $"--qnum={NftRules.QueueNum}",
        "--fwmark=0x" + NftRules.FwMark.ToString("x8", CultureInfo.InvariantCulture),
        "--lua-init=@" + Path.Combine(_engineDir, ZapretManifest.LibLua),
        "--lua-init=@" + Path.Combine(_engineDir, ZapretManifest.AntiDpiLua),
    };

    public async Task<bool> StartAsync(EngineProfile profile, CancellationToken ct)
    {
        Stop();

        if (!ZapretFiles.Verify(_engineDir, out var problem))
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

        // nfqws2 is ready once its queue is bound; the kernel lists bound queues in /proc.
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < MaxStartWait && !exited.Task.IsCompleted && !IsQueueBound())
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
        if (!IsQueueBound()) _log.Warn("nfqws2 is running but its queue isn't listed yet; continuing.");

        var rules = Nft(NftRules.Build(profile));
        if (rules != null)
        {
            _log.Error($"Could not add the firewall rules: {rules}");
            Stop();
            return false;
        }
        _log.Info($"Engine ready after {waited.ElapsedMilliseconds} ms.");
        return true;
    }

    private static bool IsQueueBound()
    {
        try
        {
            foreach (var line in File.ReadLines(QueueFile))
            {
                var first = line.TrimStart().Split(' ', 2)[0];
                if (first == NftRules.QueueNum.ToString(CultureInfo.InvariantCulture)) return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Runs an nft script; null on success, otherwise the error text.</summary>
    private static string? Nft(string script)
    {
        try
        {
            var r = Exec.Run("nft", new[] { "-f", "-" }, script, timeoutMs: 10000);
            return r.Ok ? null : (r.Err.Trim() is { Length: > 0 } e ? e : $"exit code {r.Code}");
        }
        catch (Exception ex) { return ex.Message; }
    }

    private void OnOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (Interlocked.Increment(ref _outputLines) <= 40) _log.Info("[nfqws2] " + line.Trim());
    }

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
            // Without nfqws2 the "bypass" rules let traffic through untouched, but remove them anyway.
            Nft(NftRules.Delete);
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
        if (Nft(NftRules.Delete) is { } err) _log.Warn($"Removing firewall rules: {err}");
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
            _log.Info("Engine stopped.");
        }
        catch (Exception ex) { _log.Warn($"Stopping engine: {ex.Message}"); }
        finally { p.Dispose(); }
    }

    private static string? ExeOf(Process p)
    {
        try { return File.ResolveLinkTarget($"/proc/{p.Id}/exe", returnFinalTarget: false)?.FullName ?? p.MainModule?.FileName; }
        catch { return null; }
    }

    public void KillOrphans()
    {
        foreach (var p in Process.GetProcessesByName(ZapretManifest.ExeName))
        {
            try
            {
                var path = ExeOf(p);
                if (path != null && (path == ExePath || path == ExePath + " (deleted)"))
                {
                    _log.Warn($"Killing leftover engine process {p.Id}");
                    p.Kill();
                }
                else if (path != null) _log.Warn($"Another nfqws2 is running ({path}). It may conflict with PassDPI.");
            }
            catch { /* exited */ }
            finally { p.Dispose(); }
        }
    }

    /// <summary>nfqws (zapret 1) and nfqws2 processes that aren't ours; they would distort every test.</summary>
    public List<string> FindForeignEngines()
    {
        var list = new List<string>();
        foreach (var name in new[] { "nfqws", "nfqws2", "tpws", "tpws2" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = ExeOf(p);
                    if (path == null || (path != ExePath && path != ExePath + " (deleted)")) list.Add(path ?? $"PID {p.Id}");
                }
                catch { list.Add($"PID {p.Id}"); }
                finally { p.Dispose(); }
            }
        return list;
    }

    public void RemoveSystemChanges(ILog log)
    {
        if (Nft(NftRules.Delete) is { } err) log.Warn($"Removing firewall rules: {err}");
        else log.Info($"Removed nftables table {NftRules.Family} {NftRules.Table}");
    }

    public void Dispose() => Stop();
}
