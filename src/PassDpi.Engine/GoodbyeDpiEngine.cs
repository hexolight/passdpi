using System.Diagnostics;
using System.Runtime.Versioning;
using PassDpi.Core;
using PassDpi.Core.Native;

namespace PassDpi.Engine;

/// <summary>
/// GoodbyeDPI (Windows only, it needs the WinDivert driver). Owns the single goodbyedpi.exe child process.
/// Event driven: no polling, the OS tells us when the process exits.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GoodbyeDpiEngine : IEngine
{
    public string Name => "GoodbyeDPI";
    public string Version => EngineManifest.Version;
    public IProfileCatalog Profiles => GoodbyeDpiCatalog.Instance;

    private const string WinDivertService = "WinDivert";
    private const uint ServiceRunning = 4;
    private static readonly TimeSpan MaxStartWait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    private readonly string _engineDir;
    private readonly ILog _log;
    private readonly object _gate = new();
    private readonly JobObject _job = new();
    private Process? _proc;
    private bool _stopping;
    private int _outputLines;

    /// <summary>Raised when the engine exits without us asking it to (exit code).</summary>
    public event Action<int>? Crashed;

    public EngineProfile? Current { get; private set; }
    public bool IsRunning { get { lock (_gate) return _proc is { HasExited: false }; } }

    public GoodbyeDpiEngine(string engineDir, ILog log)
    {
        _engineDir = engineDir;
        _log = log;
    }

    public string ExePath => Path.Combine(_engineDir, EngineManifest.ExeName);

    public bool VerifyInstalled(out string? problem) => EngineFiles.Verify(_engineDir, out problem);

    /// <summary>Removes the WinDivert kernel driver service, but only if it was loaded from our folder.</summary>
    public void RemoveSystemChanges(ILog log)
    {
        foreach (var name in new[] { "WinDivert", "WinDivert14" })
        {
            try
            {
                var bin = ServiceControl.GetBinaryPath(name);
                if (bin == null) continue;
                // Kernel driver paths look like "\??\C:\Program Files\PassDPI\engine\WinDivert64.sys".
                if (bin.Contains(AppPaths.InstallDir + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    ServiceControl.Stop(name, TimeSpan.FromSeconds(5));
                    ServiceControl.Delete(name);
                    log.Info($"Removed driver service {name}");
                }
                else log.Info($"Driver service {name} belongs to another program ({bin}); left untouched.");
            }
            catch (Exception ex) { log.Warn($"Driver cleanup ({name}): {ex.Message}"); }
        }
    }

    /// <summary>
    /// Starts the engine and waits until it reports the filter active (or a short grace period
    /// passes with the process still alive). Returns false if it exited or failed verification.
    /// </summary>
    public async Task<bool> StartAsync(EngineProfile profile, CancellationToken ct)
    {
        Stop();

        if (!EngineFiles.Verify(_engineDir, out var problem))
        {
            _log.Error($"Engine files failed verification: {problem}. Refusing to start.");
            return false;
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = new ProcessStartInfo(ExePath)
        {
            WorkingDirectory = _engineDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in profile.Args) psi.ArgumentList.Add(a);

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _outputLines = 0;
        p.OutputDataReceived += (_, e) => OnOutput(e.Data, ready);
        p.ErrorDataReceived += (_, e) => OnOutput(e.Data, ready);
        p.Exited += (_, _) => OnExited(p, ready);

        int pid;
        try
        {
            lock (_gate)
            {
                _stopping = false;
                p.Start();
                try { _job.Assign(p.Handle); }
                catch (Exception ex) { _log.Warn($"Could not assign engine to job object: {ex.Message}"); }
                pid = p.Id;
                _proc = p;
                Current = profile;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
        }
        catch (Exception ex)
        {
            // For example, antivirus blocked or locked the file. Report "didn't start" so the caller retries.
            _log.Error($"Could not start the engine: {ex.Message}");
            Stop();
            return false;
        }
        _log.Info($"Engine started (pid {pid}): {profile.Name} [{profile.ArgsText}]");

        // goodbyedpi's stdout is block-buffered when redirected, so "Filter activated" never arrives in time.
        // Poll for the state it reaches right after that line instead. Measured: the bypass works 30-90 ms after
        // launch; the old fixed wait was 2.5 s, which stays as the upper limit.
        var waited = Stopwatch.StartNew();
        var lastCpu = TimeSpan.MinValue;
        var calm = 0;
        while (waited.Elapsed < MaxStartWait && !ready.Task.IsCompleted)
        {
            await Task.WhenAny(ready.Task, Task.Delay(PollInterval, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IsWaitingForPackets(p, out var cpu)) { calm = 0; lastCpu = cpu; continue; }
            calm = cpu == lastCpu ? calm + 1 : 0;
            lastCpu = cpu;
            if (calm >= 2) break; // idle over three polls in a row
        }

        lock (_gate)
        {
            // Order matters: once the process is no longer ours, it may already be disposed.
            if (_proc != p || p.HasExited)
            {
                _log.Warn($"Engine exited during startup (code {SafeExit(p)}).");
                return false;
            }
        }
        _log.Info($"Engine ready after {waited.ElapsedMilliseconds} ms.");
        return true;
    }

    /// <summary>
    /// The engine has loaded WinDivert.dll, the driver is running, and the main thread is blocked waiting, which is
    /// where goodbyedpi sits once its filters are open. (Waiting for the driver to load doesn't count: it isn't running yet.)
    /// </summary>
    private static bool IsWaitingForPackets(Process p, out TimeSpan cpu)
    {
        cpu = TimeSpan.Zero;
        try
        {
            p.Refresh();
            cpu = p.TotalProcessorTime;
            if (ServiceControl.GetState(WinDivertService) != ServiceRunning) return false;
            if (!p.Modules.Cast<ProcessModule>().Any(m => string.Equals(m.ModuleName, "WinDivert.dll", StringComparison.OrdinalIgnoreCase)))
                return false;
            var main = p.Threads.Cast<ProcessThread>().MinBy(t => t.StartTime);
            return main?.ThreadState == System.Diagnostics.ThreadState.Wait;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false; // still starting, or already gone (the caller checks for that)
        }
    }

    private void OnOutput(string? line, TaskCompletionSource ready)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (line.Contains("Filter activated", StringComparison.OrdinalIgnoreCase)) ready.TrySetResult();
        // Cap per-run output so a verbose flag can't flood the log.
        if (Interlocked.Increment(ref _outputLines) <= 40) _log.Info("[goodbyedpi] " + line.Trim());
    }

    private void OnExited(Process p, TaskCompletionSource ready)
    {
        ready.TrySetResult();
        bool owned, unexpected;
        lock (_gate)
        {
            // If Stop() already detached this process, Stop owns it and disposes it after waiting.
            owned = _proc == p;
            unexpected = owned && !_stopping;
            if (owned) { _proc = null; Current = null; }
        }
        var code = SafeExit(p);
        if (owned) p.Dispose();
        if (unexpected)
        {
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
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
            _log.Info("Engine stopped.");
        }
        catch (Exception ex) { _log.Warn($"Stopping engine: {ex.Message}"); }
        finally { p.Dispose(); }
    }

    /// <summary>Kills goodbyedpi.exe processes left over from our engine folder (e.g. after a crash).</summary>
    public void KillOrphans()
    {
        foreach (var p in Process.GetProcessesByName("goodbyedpi"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase))
                {
                    _log.Warn($"Killing leftover engine process {p.Id}");
                    p.Kill();
                }
                else if (path != null)
                {
                    _log.Warn($"Another GoodbyeDPI is running ({path}). It may conflict with PassDPI.");
                }
            }
            catch { /* access denied / exited */ }
            finally { p.Dispose(); }
        }
    }

    /// <summary>
    /// Paths of goodbyedpi.exe processes that are not ours (e.g. a copy the user runs by hand).
    /// They already rewrite traffic, so they would make every test result meaningless.
    /// </summary>
    public List<string> FindForeignEngines()
    {
        var list = new List<string>();
        foreach (var p in Process.GetProcessesByName("goodbyedpi"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path == null || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase))
                    list.Add(path ?? $"PID {p.Id}");
            }
            catch { list.Add($"PID {p.Id}"); }
            finally { p.Dispose(); }
        }
        return list;
    }

    public void Dispose()
    {
        Stop();
        _job.Dispose();
    }
}
