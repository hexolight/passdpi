using System.Reflection;
using PassDpi.Core;
using PassDpi.Core.Platform;
using PassDpi.Core.Protocol;
using PassDpi.Core.Validation;
using PassDpi.Engine;
using PassDpi.Probe;
using PassDpi.Settings;

namespace PassDpi.Service;

/// <summary>
/// The service's state machine. Every operation that touches the engine runs under one
/// async lock (<see cref="_op"/>), so a network change, a crash restart and a UI command can
/// never fight over the engine process. It only talks to the engine and the operating system through
/// <see cref="IEngine"/> and <see cref="IHostPlatform"/>.
/// </summary>
public sealed class Controller : IDisposable
{
    private readonly FileLog _log;
    private readonly SettingsStore _store = new();
    private readonly IEngine _engine;
    private readonly IHostPlatform _platform;
    private readonly ProfileTester _tester;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly object _stateGate = new();

    private ServiceSettings _settings = new();
    private NetworkMemoryFile _memory = new();
    private byte[] _salt = Array.Empty<byte>();
    private NetworkIdentity? _network;
    private EngineState _state = EngineState.Off;
    private string? _lastMessage;
    private bool _engineInstalled;
    private CancellationTokenSource? _testCts;
    private Task? _testTask;

    // Automatic recovery: a one-shot timer that exists only while something is wrong (see Recovery).
    private readonly object _retryGate = new();
    private Timer? _retryTimer;
    private int _retryGeneration;            // a user action makes already queued retries stale
    private int _retryCount;
    private RetryKind _retryKind;
    private volatile bool _needsRecovery;
    private volatile bool _restoreAfterCancel; // the user pressed Cancel (not a command that takes over anyway)

    private int _crashCount;
    private DateTime _lastStartUtc;

    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>Raised for every message that should be pushed to connected UIs.</summary>
    public event Action<PipeMessage>? Broadcast;

    /// <summary>Raised when the UI asked to uninstall; the host stops the service afterwards.</summary>
    public event Action? UninstallRequested;

    public static string Version =>
        typeof(Controller).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public string OwnerSid => _settings.OwnerSid;

    public Controller(FileLog log, IEngine engine, IHostPlatform platform)
    {
        _log = log;
        _engine = engine;
        _platform = platform;
        _engine.Crashed += OnEngineCrashed;
        _tester = new ProfileTester(new LiveTestEnvironment(_engine), log, _engine.Profiles);
    }

    // ------------------------------------------------------------------ lifecycle

    public void LoadState()
    {
        _platform.EnsureSecureDirectory(AppPaths.DataDir, usersCanRead: false);
        if (Directory.Exists(AppPaths.InstallDir) && !_platform.IsDirectoryProtected(AppPaths.InstallDir))
        {
            _log.Warn("Install folder allowed non-admin writes; restoring the protected permissions.");
            _platform.EnsureSecureDirectory(AppPaths.InstallDir, usersCanRead: true);
        }
        _settings = _store.LoadSettings();
        _memory = _store.LoadNetworks();
        _salt = NetworkFingerprint.LoadOrCreateSalt(AppPaths.SaltFile);
        _engineInstalled = _engine.VerifyInstalled(out var problem);
        if (!_engineInstalled) _log.Warn($"Engine not ready: {problem}");
        _log.Info($"PassDPI service {Version} started. Enabled={_settings.Enabled}, mode={(_settings.ManualProfileId ?? "auto")}");
    }

    public async Task StartAsync()
    {
        _engine.KillOrphans();
        if (_settings.Enabled) await EnsureForCurrentNetworkAsync("service start").ConfigureAwait(false);
        else SetState(EngineState.Off, "Disabled", "Disabled");
    }

    public void Shutdown()
    {
        _shutdown.Cancel();
        _testCts?.Cancel();
        ResetRecovery();
        _engine.Stop();
        _log.Info("Service stopping.");
    }

    public void Dispose()
    {
        Shutdown();
        _engine.Dispose();
    }

    // ------------------------------------------------------------------ network handling

    /// <summary>Called (debounced) by the network watcher.</summary>
    public async Task OnNetworkChangedAsync()
    {
        try { await HandleNetworkChangeAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            // Network APIs can fail while adapters come and go. Don't lose the event: check again shortly.
            _log.Warn($"Network change: {ex.Message}");
            ScheduleRetry(RetryKind.Check, "the network state couldn't be read");
        }
    }

    private async Task HandleNetworkChangeAsync()
    {
        if (_shutdown.IsCancellationRequested || !_settings.Enabled) return;
        var id = await ResolveNetworkAsync().ConfigureAwait(false);
        if (id?.Hash == _network?.Hash)
        {
            // Same network: nothing to do, unless we're waiting for something to recover. Then this event may be it.
            if (!_needsRecovery || IsTesting) return;
            _log.Info("Connection changed while waiting to recover; checking now.");
            await EnsureForCurrentNetworkAsync("connection change").ConfigureAwait(false);
            return;
        }
        _log.Info(id == null ? "Network lost." : $"Network changed: {id.Label}");

        // A test for the old network is meaningless now.
        if (_testCts != null) { _testCts.Cancel(); try { await (_testTask ?? Task.CompletedTask).ConfigureAwait(false); } catch { } }
        await EnsureForCurrentNetworkAsync("network change").ConfigureAwait(false);
    }

    /// <summary>The current network. If it can't be identified completely, waits briefly, then matches it without the MAC.</summary>
    private async Task<NetworkIdentity?> ResolveNetworkAsync()
    {
        var id = NetworkFingerprint.GetCurrent(_salt);
        if (id is { Complete: false })
        {
            await Task.Delay(1000, _shutdown.Token).ConfigureAwait(false);
            id = NetworkFingerprint.GetCurrent(_salt);
        }
        return id == null ? null : NetworkFingerprint.Stabilize(id, _network, _memory);
    }

    // ------------------------------------------------------------------ recovery

    /// <summary>Everything is fine (or the user took over): forget pending retries.</summary>
    private void ResetRecovery()
    {
        lock (_retryGate)
        {
            _retryGeneration++;
            _retryTimer?.Dispose();
            _retryTimer = null;
            _retryCount = 0;
            _needsRecovery = false;
        }
    }

    /// <summary>
    /// Like <see cref="ResetRecovery"/>, for when the engine should be running. If it crashed during the check that
    /// just passed, resetting would erase the crash's retry, so look at the engine afterwards. (The engine is marked
    /// as gone before the crash is reported, so a crash is either seen here or schedules its own retry later.)
    /// </summary>
    private void MarkRunningHealthy()
    {
        ResetRecovery();
        if (_engine.IsRunning) return;
        SetState(EngineState.Starting, "The engine stopped unexpectedly; restarting.", "CrashRestart");
        ScheduleRetry(RetryKind.Start, "the engine stopped during a check");
    }

    /// <summary>A user command decides what happens next: drop automatic retries and start counting from zero.</summary>
    private void UserTookOver()
    {
        ResetRecovery();
        _crashCount = 0;
    }

    private void ScheduleRetry(RetryKind kind, string why, TimeSpan? delayOverride = null)
    {
        lock (_retryGate)
        {
            if (_shutdown.IsCancellationRequested || !_settings.Enabled) return;
            if (kind != _retryKind) _retryCount = 0;
            _retryKind = kind;
            var delay = delayOverride ?? Recovery.Delay(kind, _retryCount++);
            _needsRecovery = true;
            var generation = ++_retryGeneration;
            _retryTimer?.Dispose();
            _retryTimer = new Timer(_ => _ = EnsureForCurrentNetworkAsync($"automatic retry: {why}", generation), null, delay, Timeout.InfiniteTimeSpan);
            _log.Info($"Will try again in {delay.TotalSeconds:0} s ({why}).");
        }
    }

    /// <summary>Runs <see cref="EnsureCoreAsync"/>; an unexpected error never leaves the service without a next attempt.</summary>
    /// <param name="generation">Set for automatic retries: skipped if something newer happened in the meantime.</param>
    private async Task EnsureForCurrentNetworkAsync(string reason, int? generation = null)
    {
        try { await EnsureCoreAsync(reason, generation).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            _log.Error($"{reason}: {ex}");
            SetState(_engine.IsRunning ? EngineState.Running : EngineState.Error, "Unexpected error: " + ex.Message, "StartFailed");
            ScheduleRetry(RetryKind.Start, "unexpected error");
        }
    }

    /// <summary>
    /// Brings the engine to the right state for the current network:
    /// manual profile → just run it; remembered profile → run + quick verify; otherwise → full test.
    /// No Internet is never a reason to give up a profile: it keeps running and is checked again later.
    /// </summary>
    private async Task EnsureCoreAsync(string reason, int? generation)
    {
        bool needTest = false;
        var expected = 0;
        await _op.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            if (generation is { } g && g != Volatile.Read(ref _retryGeneration)) return;
            _network = await ResolveNetworkAsync().ConfigureAwait(false);
            if (!_settings.Enabled) { _engine.Stop(); SetState(EngineState.Off, "Disabled", "Disabled"); return; }
            // Look again if the files were bad before: antivirus may have restored them since.
            if (!_engineInstalled) _engineInstalled = _engine.VerifyInstalled(out _);
            if (!_engineInstalled)
            {
                SetState(EngineState.Error, "GoodbyeDPI files are missing or invalid. Reinstall PassDPI.", "EngineMissing");
                ScheduleRetry(RetryKind.Start, "engine files are missing or invalid");
                return;
            }

            if (_settings.ManualProfileId != null)
            {
                var p = _engine.Profiles.Find(_settings.ManualProfileId, _settings.CustomArgs);
                if (p == null) { SetState(EngineState.Error, "Selected profile is invalid.", "ProfileInvalid"); return; }
                if (await StartProfileLocked(p, $"manual profile ({reason})").ConfigureAwait(false)) MarkRunningHealthy();
                return;
            }

            if (_network == null)
            {
                _log.Info("No network with a default gateway; waiting for one.");
                SetState(_engine.IsRunning ? EngineState.Running : EngineState.Off, "No network", "NoNetwork");
                ScheduleRetry(RetryKind.Check, "no network"); // in case the "network is back" event comes too early
                return;
            }

            if (_memory.Networks.TryGetValue(_network.Hash, out var rec))
            {
                if (rec.Partial == null && _network is { Complete: true, Partial.Length: > 0 })
                {
                    rec.Partial = _network.Partial; // records from older versions learn it once
                    SaveMemory();
                }
                if (rec.ProfileId.Length == 0 && _engine.FindForeignEngines().Count > 0)
                {
                    // "Sites open with the engine off" proves nothing while another GoodbyeDPI is active.
                    SetState(EngineState.Error, "Another GoodbyeDPI is running. Close it and run the test again.", "OtherEngine");
                    ScheduleRetry(RetryKind.Check, "another GoodbyeDPI is running");
                    return;
                }
                if (rec.ProfileId.Length == 0)
                {
                    // Remembered "no blocking here": confirm with the engine off.
                    _engine.Stop();
                    switch (await _tester.CheckAsync(false, _settings.Sites, x => x.Score >= 1.0, _shutdown.Token).ConfigureAwait(false))
                    {
                        case CheckResult.Works:
                            SetState(EngineState.Off, "No blocking detected on this network", "NoBlocking");
                            ResetRecovery();
                            return;
                        case CheckResult.NoInternet:
                            SetState(EngineState.Off, "No Internet connection; waiting for it to come back.", "WaitingInternet");
                            ScheduleRetry(RetryKind.Check, "no Internet");
                            return;
                    }
                    needTest = true;
                }
                else if (_engine.Profiles.Find(rec.ProfileId, _settings.CustomArgs) is { } p)
                {
                    // A start failure says nothing about the profile; StartProfileLocked schedules the retry.
                    if (!await StartProfileLocked(p, $"remembered for this network ({reason})").ConfigureAwait(false)) return;
                    switch (await _tester.CheckAsync(true, _settings.Sites, x => x.Score > 0 && x.Score >= rec.Score - 0.34, _shutdown.Token).ConfigureAwait(false))
                    {
                        case CheckResult.Works:
                            SetState(EngineState.Running, $"Verified: {p.Name}", "Verified");
                            MarkRunningHealthy();
                            return;
                        case CheckResult.NoInternet:
                            // Keep protecting: when the Internet is back, it works at once. Only the check is repeated.
                            if (await StartProfileLocked(p, "no Internet, keeping the profile").ConfigureAwait(false))
                            {
                                SetState(EngineState.Running, "No Internet connection; the profile keeps running.", "WaitingInternet");
                                ScheduleRetry(RetryKind.Check, "no Internet");
                            }
                            return;
                    }
                    _log.Info("Remembered profile no longer works well here; re-testing.");
                    // Give the test something to fall back to if the check above had to stop it.
                    if (!_engine.IsRunning && !await StartProfileLocked(p, "kept until the test finishes").ConfigureAwait(false)) return;
                    needTest = true;
                }
                else needTest = true;
            }
            else needTest = true;
            expected = Volatile.Read(ref _retryGeneration);
        }
        finally { _op.Release(); }

        // Automatic retries don't download anything to measure speed: a long outage must not use up data.
        if (needTest) await RunTestAsync(expected, measureSpeed: generation == null).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ test

    private Task StartTestInBackground()
    {
        _testTask = Task.Run(() => RunTestAsync());
        return Task.CompletedTask;
    }

    private int _testRunning;
    public bool IsTesting => Volatile.Read(ref _testRunning) == 1;

    /// <param name="expectedGeneration">Set for automatic tests: skipped if a user command or newer retry came first.</param>
    private async Task RunTestAsync(int? expectedGeneration = null, bool measureSpeed = true)
    {
        if (Interlocked.CompareExchange(ref _testRunning, 1, 0) != 0) return;
        try { await _op.WaitAsync(_shutdown.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { Volatile.Write(ref _testRunning, 0); return; }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _restoreAfterCancel = false;
        _testCts = cts;
        var previous = _engine.IsRunning ? _engine.Current : null; // brought back if the test is inconclusive
        try
        {
            if (!_settings.Enabled) return; // turned off while this was waiting its turn
            if (expectedGeneration is { } g && g != Volatile.Read(ref _retryGeneration)) return;
            _network = await ResolveNetworkAsync().ConfigureAwait(false);

            var foreign = _engine.FindForeignEngines();
            if (foreign.Count > 0)
            {
                // Another GoodbyeDPI already rewrites traffic: the baseline would look unblocked and every
                // profile would be measured on top of it. Refuse rather than remember a wrong result.
                var msg = $"Another GoodbyeDPI is running ({string.Join(", ", foreign)}). Close it and run the test again.";
                _log.Warn(msg);
                Push(new PipeMessage
                {
                    Kind = MessageKind.Event, Event = EventType.TestProgress,
                    Progress = new TestProgress { Phase = "Failed", Message = msg, Code = "OtherEngine" },
                });
                SetState(EngineState.Error, msg, "OtherEngine");
                ScheduleRetry(RetryKind.Check, "another GoodbyeDPI is running");
                return;
            }

            SetState(EngineState.Testing, "Testing profiles…", "Testing");
            _log.Info($"Starting automatic test on {(_network?.Label ?? "unknown network")} (priority: {_settings.Priority})");

            var request = new TestRequest(_settings.Sites, _settings.Priority, _network?.Hash,
                _engine.Profiles.Find(ProfileCatalog.CustomId, _settings.CustomArgs), measureSpeed);
            var report = await _tester.RunAsync(request,
                p => Push(new PipeMessage { Kind = MessageKind.Event, Event = EventType.TestProgress, Progress = p }),
                cts.Token).ConfigureAwait(false);

            _log.Info($"Test finished: {report.Outcome}. {report.Message}");
            Push(new PipeMessage
            {
                Kind = MessageKind.Event, Event = EventType.TestProgress,
                Progress = new TestProgress
                {
                    Phase = report.Outcome switch { TestOutcome.Found or TestOutcome.NoBlocking => "Done", TestOutcome.Cancelled => "Cancelled", _ => "Failed" },
                    ProfileId = report.Best?.Id ?? "", ProfileName = report.Best?.Name ?? "",
                    Score = report.Score, Message = report.Message, Code = report.Outcome.ToString(),
                }
            });

            switch (report.Outcome)
            {
                case TestOutcome.Found:
                    Remember(report.Best!.Id, report.Score);
                    if (await StartProfileLocked(report.Best!, "test winner").ConfigureAwait(false))
                    {
                        SetState(EngineState.Running, report.Message, "Found");
                        MarkRunningHealthy();
                    }
                    break;
                case TestOutcome.NoBlocking:
                    Remember("", 1);
                    SetState(EngineState.Off, report.Message, "NoBlocking");
                    ResetRecovery();
                    break;
                case TestOutcome.Cancelled:
                    // Other commands cancel a test too, but they set the right state themselves right after this.
                    if (!_restoreAfterCancel || !await RestoreAsync(previous, "Cancelled", report.Message).ConfigureAwait(false))
                        SetState(EngineState.Off, report.Message, "Cancelled");
                    else MarkRunningHealthy();
                    break;
                case TestOutcome.AllFailed:
                    // Every profile was tried on a working connection: stay off, as promised, but look again later.
                    SetState(EngineState.Error, report.Message, "AllFailed");
                    ScheduleRetry(RetryKind.Test, "no profile worked");
                    break;
                case TestOutcome.NoInternet:
                    if (!await RestoreAsync(previous, "WaitingInternet", report.Message).ConfigureAwait(false))
                        SetState(EngineState.Error, report.Message, "NoInternet");
                    ScheduleRetry(RetryKind.Check, "no Internet");
                    break;
                default: // TimeLimit, EngineBroken: inconclusive
                    if (!await RestoreAsync(previous, "KeptProfile", report.Message).ConfigureAwait(false))
                        SetState(EngineState.Error, report.Message, report.Outcome.ToString());
                    ScheduleRetry(RetryKind.Test, report.Outcome.ToString());
                    break;
            }
        }
        catch (OperationCanceledException) { SetState(EngineState.Off, "Test cancelled.", "Cancelled"); }
        catch (Exception ex)
        {
            _engine.Stop();
            _log.Error($"Test failed: {ex}");
            SetState(EngineState.Error, "Test failed: " + ex.Message, "TestError");
            ScheduleRetry(RetryKind.Start, "the test failed");
        }
        finally
        {
            _testCts = null;
            cts.Dispose();
            _op.Release();
            Volatile.Write(ref _testRunning, 0);
        }
    }

    private void Remember(string profileId, double score)
    {
        if (_network == null) return;
        _memory.Networks[_network.Hash] = new NetworkRecord
        {
            ProfileId = profileId, Score = score, TestedUtc = DateTime.UtcNow,
            Partial = _network.Partial.Length > 0 ? _network.Partial : null,
        };
        SaveMemory();
    }

    private void SaveMemory()
    {
        try { _store.SaveNetworks(_memory); } catch (Exception ex) { _log.Warn($"Saving network memory: {ex.Message}"); }
    }

    /// <summary>Starts the profile that ran before an inconclusive test again. False if there was none or it didn't start.</summary>
    private async Task<bool> RestoreAsync(EngineProfile? previous, string code, string message)
    {
        if (previous == null || !_settings.Enabled) return false;
        if (!await StartProfileLocked(previous, "running before the test").ConfigureAwait(false)) return false;
        SetState(EngineState.Running, message, code);
        return true;
    }

    // ------------------------------------------------------------------ engine

    /// <summary>Profile that "Connect" uses: pinned manual profile, else this network's memory, else the last one that worked.</summary>
    private EngineProfile? SavedProfile(out bool noBlockingHere)
    {
        noBlockingHere = false;
        if (_settings.ManualProfileId != null) return _engine.Profiles.Find(_settings.ManualProfileId, _settings.CustomArgs);
        if (_network != null && _memory.Networks.TryGetValue(_network.Hash, out var rec))
        {
            if (rec.ProfileId.Length == 0) { noBlockingHere = true; return null; }
            var p = _engine.Profiles.Find(rec.ProfileId, _settings.CustomArgs);
            if (p != null) return p;
        }
        return _settings.LastProfileId != null ? _engine.Profiles.Find(_settings.LastProfileId, _settings.CustomArgs) : null;
    }

    /// <summary>"Connect": start the saved profile now. No test and no verify-then-retest, by design.</summary>
    private async Task ConnectSavedAsync()
    {
        await _op.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        try
        {
            if (!_settings.Enabled) return; // turned off in the meantime
            _network = await ResolveNetworkAsync().ConfigureAwait(false);
            if (!_engineInstalled) { SetState(EngineState.Error, "GoodbyeDPI files are missing or invalid. Reinstall PassDPI.", "EngineMissing"); return; }
            var p = SavedProfile(out var noBlocking);
            if (noBlocking) { _engine.Stop(); SetState(EngineState.Off, "No blocking detected on this network", "NoBlocking"); return; }
            if (p == null) { SetState(EngineState.Off, "No saved profile yet. Run the test first.", "NoSavedProfile"); return; }
            if (await StartProfileLocked(p, "saved profile (connect)").ConfigureAwait(false))
                SetState(EngineState.Running, $"Connected: {p.Name}", "Connected");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Error($"Connect: {ex}");
            SetState(EngineState.Error, "Unexpected error: " + ex.Message, "StartFailed");
            ScheduleRetry(RetryKind.Start, "unexpected error");
        }
        finally { _op.Release(); }
    }

    /// <summary>Starts a profile and updates the state. On failure it also schedules a retry.</summary>
    private async Task<bool> StartProfileLocked(EngineProfile p, string why)
    {
        // Already running exactly this profile: don't restart it (a restart drops live connections).
        if (_engine.IsRunning && _engine.Current is { } cur && cur.Id == p.Id && cur.ArgsText == p.ArgsText)
        {
            SetState(EngineState.Running, $"Active: {p.Name}", "Active");
            return true;
        }
        SetState(EngineState.Starting, $"Starting {p.Name}", "Starting");
        _lastStartUtc = DateTime.UtcNow;
        var ok = await _engine.StartAsync(p, _shutdown.Token).ConfigureAwait(false);
        if (ok)
        {
            _log.Info($"Applied {p.Name} — {why}");
            if (_settings.LastProfileId != p.Id) { _settings.LastProfileId = p.Id; Save(); }
            SetState(EngineState.Running, $"Active: {p.Name}", "Active");
        }
        else
        {
            SetState(EngineState.Error, $"GoodbyeDPI failed to start with {p.Name}. See the log.", "StartFailed");
            ScheduleRetry(RetryKind.Start, "the engine didn't start");
        }
        return ok;
    }

    private void OnEngineCrashed(int exitCode)
    {
        // Engine stops during tests are expected; and only restart if the user wants it on.
        if (_state == EngineState.Testing || !_settings.Enabled || _shutdown.IsCancellationRequested) return;

        // Only a long enough run resets the count, so a crash loop really slows down (to one try per minute).
        if (DateTime.UtcNow - _lastStartUtc > Recovery.StableRun) _crashCount = 0;
        _crashCount++;
        var delay = Recovery.CrashDelay(_crashCount);
        SetState(EngineState.Starting, $"Engine crashed (code {exitCode}); restarting in {delay.TotalSeconds:0}s", "CrashRestart");
        ScheduleRetry(RetryKind.Start, $"engine crash {_crashCount} in a row", delay);
    }

    // ------------------------------------------------------------------ commands

    public async Task<PipeMessage> HandleAsync(PipeMessage req)
    {
        var resp = new PipeMessage { Kind = MessageKind.Response, Id = req.Id, Ok = true };
        try
        {
            switch (req.Command)
            {
                case Command.Hello:
                case Command.GetStatus:
                    resp.Status = BuildStatus();
                    break;

                case Command.GetLogs:
                    resp.Logs = _log.Snapshot();
                    break;

                case Command.StartTest:
                    if (IsTesting) return Fail(resp, "busy");
                    if (!_engineInstalled) return Fail(resp, "engine-missing");
                    _settings.Enabled = true;
                    _settings.ManualProfileId = null;
                    Save();
                    UserTookOver();
                    await StartTestInBackground().ConfigureAwait(false);
                    break;

                case Command.CancelTest:
                    _restoreAfterCancel = true; // bring back what ran before the test
                    _testCts?.Cancel();
                    break;

                case Command.Apply:
                    if (req.ProfileId != null && _engine.Profiles.Find(req.ProfileId, _settings.CustomArgs) == null)
                        return Fail(resp, "unknown-profile");
                    _testCts?.Cancel();
                    _settings.Enabled = true;
                    _settings.ManualProfileId = req.ProfileId; // null = automatic
                    Save();
                    UserTookOver();
                    _ = Task.Run(() => EnsureForCurrentNetworkAsync("user request"));
                    break;

                case Command.Connect:
                    _testCts?.Cancel();
                    _settings.Enabled = true;
                    Save();
                    UserTookOver();
                    _ = Task.Run(ConnectSavedAsync);
                    break;

                case Command.Stop:
                    _settings.Enabled = false;
                    Save();
                    UserTookOver();
                    _testCts?.Cancel();
                    await _op.WaitAsync().ConfigureAwait(false);
                    try { _engine.Stop(); SetState(EngineState.Off, "Turned off", "Disabled"); }
                    finally { _op.Release(); }
                    break;

                case Command.SetAutoStart:
                    if (req.Flag == null) return Fail(resp, "missing flag");
                    _platform.Service.SetAutoStart(req.Flag.Value);
                    _log.Info($"Start with Windows: {(req.Flag.Value ? "on (Automatic)" : "off (Manual)")}");
                    break;

                case Command.SetPriority:
                    if (req.Priority == null) return Fail(resp, "missing priority");
                    _settings.Priority = req.Priority.Value; // used by the next test
                    Save();
                    _log.Info($"Test priority: {_settings.Priority}");
                    break;

                case Command.SetTestSites:
                    var sites = SiteValidator.Normalize(req.Sites, out var siteErr);
                    if (sites == null) return Fail(resp, "sites: " + siteErr);
                    _settings.Sites = sites;
                    Save();
                    _log.Info($"Test sites updated ({sites.Count}).");
                    break;

                case Command.SetCustomArgs:
                    if (string.IsNullOrWhiteSpace(req.CustomArgs))
                    {
                        _settings.CustomArgs = null;
                        if (_settings.ManualProfileId == ProfileCatalog.CustomId) _settings.ManualProfileId = null;
                    }
                    else
                    {
                        var parsed = _engine.Profiles.ValidateCustomArgs(req.CustomArgs, out var argErr);
                        if (parsed == null) return Fail(resp, "args: " + argErr);
                        _settings.CustomArgs = string.Join(' ', parsed);
                    }
                    Save();
                    break;

                case Command.Uninstall:
                    _log.Info("Uninstall requested by the user.");
                    UninstallRequested?.Invoke();
                    break;

                default:
                    return Fail(resp, "unknown command");
            }
            resp.Status ??= BuildStatus();
        }
        catch (Exception ex)
        {
            _log.Error($"{req.Command} failed: {ex.Message}");
            return Fail(resp, ex.Message);
        }
        return resp;
    }

    private static PipeMessage Fail(PipeMessage resp, string error)
    {
        resp.Ok = false;
        resp.Error = error;
        return resp;
    }

    private void Save()
    {
        try { _store.SaveSettings(_settings); }
        catch (Exception ex) { _log.Warn($"Saving settings: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ uninstall

    /// <summary>Stops everything and removes PassDPI. The caller stops the service afterwards.</summary>
    public void PerformUninstall()
    {
        _testCts?.Cancel();
        _engine.Stop();
        _engine.RemoveSystemChanges(_log);
        try { _platform.Service.Delete(); _log.Info("Service marked for deletion."); }
        catch (Exception ex) { _log.Warn($"Deleting service: {ex.Message}"); }
        _platform.DeleteShortcuts(_log);
        _log.Close();
        Uninstall.DeleteDataDir(_log);
        _platform.ScheduleInstallDirRemoval(_log);
    }

    // ------------------------------------------------------------------ status

    private string? _lastCode;

    private void SetState(EngineState s, string? message, string? code = null)
    {
        lock (_stateGate)
        {
            _state = s;
            if (message != null) { _lastMessage = message; _lastCode = code; }
        }
        Push(new PipeMessage { Kind = MessageKind.Event, Event = EventType.Status, Status = BuildStatus() });
    }

    private void Push(PipeMessage m)
    {
        try { Broadcast?.Invoke(m); } catch { }
    }

    public ServiceStatus BuildStatus()
    {
        var active = _engine.Current;
        bool auto;
        try { auto = _platform.Service.IsAutoStart(); } catch { auto = false; }
        var profiles = _engine.Profiles.BuiltIn.Select(p => new ProfileInfo { Id = p.Id, Name = p.Name, Arguments = p.ArgsText }).ToList();
        if (_settings.CustomArgs != null)
            profiles.Add(new ProfileInfo { Id = ProfileCatalog.CustomId, Name = "Custom", Arguments = _settings.CustomArgs });
        EngineProfile? saved = null;
        try { saved = SavedProfile(out _); } catch { /* memory being rewritten; status is best effort */ }

        lock (_stateGate)
        {
            return new ServiceStatus
            {
                Version = Version,
                State = _state,
                Enabled = _settings.Enabled,
                AutoStart = auto,
                Priority = _settings.Priority,
                EngineInstalled = _engineInstalled,
                ActiveProfileId = active?.Id,
                ActiveProfileName = active?.Name,
                ManualProfileId = _settings.ManualProfileId,
                SavedProfileId = saved?.Id,
                SavedProfileName = saved?.Name,
                NetworkLabel = _network?.Label,
                NetworkKnown = _network != null && _memory.Networks.ContainsKey(_network.Hash),
                LastMessage = _lastMessage,
                LastCode = _lastCode,
                CustomArgs = _settings.CustomArgs,
                Sites = _settings.Sites,
                Profiles = profiles,
            };
        }
    }
}
