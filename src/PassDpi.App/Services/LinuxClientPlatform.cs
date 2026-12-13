using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using PassDpi.Core;
using PassDpi.Core.Linux;
using PassDpi.Core.Unix;
using PassDpi.Core.Platform;

namespace PassDpi.App.Services;

/// <summary>Linux: systemd service, Unix socket in /run/passdpi, elevation through pkexec (polkit).</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxClientPlatform : IClientPlatform
{
    public IServiceControl Service => HostPlatform.Current.Service;

    public string? CurrentUserId => Libc.GetUserId().ToString(CultureInfo.InvariantCulture);

    public string? LastElevatedError { get; private set; }

    public bool CanInstallFromFolder => false;

    public async Task<PipeClient?> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        // Only root can create anything in /run/passdpi; refuse a socket anywhere else.
        if (!UnixSecurity.IsRootOnlyWritable(AppPaths.LinuxRuntimeDir)) return null;
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(AppPaths.LinuxSocketPath), timeout.Token).ConfigureAwait(false);

            // The other end must be root and the PassDPI service's own process.
            var (pid, uid) = Libc.PeerCredentials(socket);
            var servicePid = Service.ProcessId();
            if (uid != 0 || servicePid == 0 || pid != servicePid)
            {
                socket.Dispose();
                return null;
            }
        }
        catch (Exception)
        {
            socket.Dispose();
            return null;
        }
        return new PipeClient(new NetworkStream(socket, ownsSocket: true));
    }

    /// <summary>pkexec asks for the password in the desktop's own polkit dialog. 126: dismissed or not allowed.</summary>
    public async Task<int> RunElevatedAsync(IReadOnlyList<string> args)
    {
        LastElevatedError = null;
        var pkexec = Exec.Find("pkexec");
        if (pkexec == null)
        {
            LastElevatedError = "pkexec (polkit) is not installed. Run this program with sudo and the same arguments instead.";
            return -1;
        }
        var psi = new ProcessStartInfo(pkexec)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add(Environment.ProcessPath!);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return -1;
        var err = p.StandardError.ReadToEndAsync();
        _ = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync().ConfigureAwait(false);
        if (p.ExitCode == 126) return -1223;
        if (p.ExitCode != 0)
        {
            var text = (await err.ConfigureAwait(false)).Trim();
            LastElevatedError = text.Length > 0 ? text : null;
        }
        return p.ExitCode;
    }
}
