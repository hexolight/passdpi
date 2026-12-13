using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using PassDpi.Core;
using PassDpi.Core.Platform;

namespace PassDpi.Service;

public static class Program
{
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Console.Error.WriteLine("The PassDPI service doesn't support this operating system yet.");
            return 1;
        }

        if (args.Contains("--console"))
        {
            // Developer mode: run in the foreground (needs administrator/root rights).
            var host = new ServiceHost();
            host.Start(console: true);
            Console.WriteLine("PassDPI service running in console mode. Press Enter to stop.");
            Console.ReadLine();
            host.Stop();
            return 0;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return RunAsDaemon();

        if (OperatingSystem.IsWindows()) ServiceBase.Run(new PassDpiService());
        return 0;
    }

    /// <summary>
    /// systemd (Type=simple) or launchd starts the process and stops it with SIGTERM. Exit code 0 after an uninstall
    /// keeps either from restarting it (Restart=on-failure, KeepAlive only after a crash).
    /// </summary>
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private static int RunAsDaemon()
    {
        if (!Core.Unix.Libc.IsRoot)
        {
            Console.Error.WriteLine("The PassDPI service must run as root (it is started by systemd or launchd).");
            return 1;
        }
        var host = new ServiceHost();
        using var done = new ManualResetEventSlim();
        host.StopRequested += done.Set;
        void OnSignal(PosixSignalContext ctx) { ctx.Cancel = true; done.Set(); }
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var intr = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        host.Start(console: false);
        done.Wait();
        host.Stop();
        return 0;
    }
}

/// <summary>Windows Service wrapper. OnStart returns immediately; the work happens in the background.</summary>
[SupportedOSPlatform("windows")]
public sealed class PassDpiService : ServiceBase
{
    private readonly ServiceHost _host = new();

    public PassDpiService()
    {
        ServiceName = AppPaths.ServiceName;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = false;
        _host.StopRequested += () => Task.Run(Stop);
    }

    protected override void OnStart(string[] args) => _host.Start(console: false);
    protected override void OnStop() => _host.Stop();
    protected override void OnShutdown() => _host.Stop();
}

/// <summary>Wires logger, controller, control channel and network watcher together.</summary>
public sealed class ServiceHost
{
    private FileLog? _log;
    private Controller? _controller;
    private PipeServer? _pipe;
    private NetworkWatcher? _watcher;
    private int _stopped;

    public event Action? StopRequested;

    public void Start(bool console)
    {
        _log = new FileLog(AppPaths.LogDir);
        if (console) _log.LineWritten += Console.WriteLine;
        try
        {
            _controller = new Controller(_log, EngineFactory.ForThisSystem(AppPaths.EngineDir, _log), HostPlatform.Current);
            _controller.LoadState();
            _pipe = new PipeServer(_controller, CreateListener(_controller, _log), _log);
            _log.LineWritten += line => _pipe?.PushLog(line);
            _controller.UninstallRequested += OnUninstall;
            _pipe.Start();
            _watcher = new NetworkWatcher(_controller.OnNetworkChangedAsync, TimeSpan.FromSeconds(3));
            _ = Task.Run(async () =>
            {
                try { await _controller.StartAsync().ConfigureAwait(false); }
                catch (Exception ex) { _log.Error($"Startup: {ex}"); }
            });
        }
        catch (Exception ex)
        {
            _log.Error($"Fatal during start: {ex}");
            throw;
        }
    }

    private static IControlListener CreateListener(Controller controller, ILog log)
    {
        if (OperatingSystem.IsWindows()) return new WindowsPipeListener(() => controller.OwnerSid, log);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return new UnixSocketListener(() => controller.OwnerSid, log);
        throw new PlatformNotSupportedException();
    }

    private void OnUninstall()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false); // let the response reach the UI
            _watcher?.Dispose();
            _controller?.PerformUninstall();
            StopRequested?.Invoke();
        });
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        _watcher?.Dispose();
        _pipe?.Dispose();
        _controller?.Dispose();
        _log?.Close();
    }
}
