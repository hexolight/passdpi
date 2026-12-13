using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using PassDpi.Core;
using PassDpi.Core.Platform;

namespace PassDpi.App.Services;

/// <summary>What the UI needs from the operating system to reach and manage the PassDPI service.</summary>
public interface IClientPlatform
{
    /// <summary>The service manager's view of PassDPI's service (state, start).</summary>
    IServiceControl Service { get; }

    /// <summary>Opens the control channel, only if the other end really is the PassDPI service.</summary>
    Task<PipeClient?> ConnectAsync(int timeoutMs, CancellationToken ct);

    /// <summary>The installing user's identity, given to the installer so only they may use the channel.</summary>
    string? CurrentUserId { get; }

    /// <summary>Runs this program again with administrator rights and waits. -1223: the user declined.</summary>
    Task<int> RunElevatedAsync(IReadOnlyList<string> args);

    /// <summary>The error the last elevated run reported, if it couldn't show it itself (Linux).</summary>
    string? LastElevatedError { get; }

    /// <summary>Whether the engine can be installed from a folder the user picks (GoodbyeDPI on Windows).</summary>
    bool CanInstallFromFolder { get; }
}

public static class ClientPlatform
{
    /// <summary>Null on systems the UI doesn't support yet.</summary>
    public static IClientPlatform? Current { get; } = Create();

    private static IClientPlatform? Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsClientPlatform();
        if (OperatingSystem.IsLinux()) return new LinuxClientPlatform();
        if (OperatingSystem.IsMacOS()) return new MacClientPlatform();
        return null;
    }
}

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsClientPlatform : IClientPlatform
{
    public string? LastElevatedError => null;
    public bool CanInstallFromFolder => true;

    public IServiceControl Service => HostPlatform.Current.Service;

    public string? CurrentUserId
    {
        get { using var id = WindowsIdentity.GetCurrent(); return id.User?.Value; }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(nint pipe, out uint pid);

    public async Task<PipeClient?> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

            // The server must be the PassDPI service process, not something that grabbed the name.
            var servicePid = Service.ProcessId();
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var serverPid) ||
                servicePid == 0 || serverPid != servicePid)
            {
                pipe.Dispose();
                return null;
            }
        }
        catch (Exception)
        {
            pipe.Dispose();
            return null;
        }
        return new PipeClient(pipe);
    }

    public async Task<int> RunElevatedAsync(IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            psi.Arguments = string.Join(' ', args.Select(Quote));
            using var p = Process.Start(psi);
            if (p == null) return -1;
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return -1223; } // user said no
    }

    private static string Quote(string a) =>
        a.Length > 0 && a.IndexOfAny([' ', '\t', '"']) < 0 ? a : "\"" + a.TrimEnd('\\').Replace("\"", "") + "\"";
}
