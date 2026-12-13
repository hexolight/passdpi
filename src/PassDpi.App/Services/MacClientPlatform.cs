using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using PassDpi.Core;
using PassDpi.Core.Mac;
using PassDpi.Core.Platform;
using PassDpi.Core.Unix;

namespace PassDpi.App.Services;

/// <summary>
/// macOS: launchd daemon, Unix socket in the root-owned install folder, elevation through macOS's own
/// administrator password dialog.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacClientPlatform : IClientPlatform
{
    public IServiceControl Service => HostPlatform.Current.Service;

    public string? CurrentUserId => Libc.GetUserId().ToString(CultureInfo.InvariantCulture);

    public string? LastElevatedError { get; private set; }

    public bool CanInstallFromFolder => false;

    public async Task<PipeClient?> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        // Only root can create anything in the socket folder; refuse a socket anywhere else.
        if (!UnixSecurity.IsRootOnlyWritable(AppPaths.MacRuntimeDir)) return null;
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(AppPaths.MacSocketPath), timeout.Token).ConfigureAwait(false);

            // The other end must be root and, when launchd tells us its pid, the PassDPI service's own process.
            var (pid, uid) = Libc.PeerCredentials(socket);
            var servicePid = Service.ProcessId();
            if (uid != 0 || (servicePid != 0 && pid != servicePid))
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

    public Task<int> RunElevatedAsync(IReadOnlyList<string> args)
    {
        LastElevatedError = null;
        return Task.Run(() =>
        {
            var argv = new List<string> { Environment.ProcessPath! };
            argv.AddRange(args);
            var code = AppleScript.RunAsAdministrator(argv, out var error);
            if (code != 0 && code != AppleScript.Cancelled) LastElevatedError = error;
            return code;
        });
    }
}
