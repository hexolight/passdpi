using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using PassDpi.Core;
using PassDpi.Core.Linux;
using PassDpi.Core.Unix;

namespace PassDpi.Service;

/// <summary>
/// Hands out connections to the control channel, already restricted to the installing user. What is sent over
/// them is the same everywhere (<see cref="PipeServer"/>).
/// </summary>
public interface IControlListener : IDisposable
{
    Task<Stream> AcceptAsync(CancellationToken ct);
}

/// <summary>
/// Windows named pipe. The DACL allows only the installing user (and SYSTEM); network logons are explicitly denied.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeListener : IControlListener
{
    private readonly Func<string> _ownerSid;
    private readonly ILog _log;
    private bool _first = true;

    public WindowsPipeListener(Func<string> ownerSid, ILog log)
    {
        _ownerSid = ownerSid;
        _log = log;
    }

    internal static PipeSecurity BuildSecurity(string ownerSid)
    {
        var sec = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        sec.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        sec.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        // The creating account needs CreateNewInstance for the 2nd..Nth instances (SYSTEM as a service).
        var self = WindowsIdentity.GetCurrent().User;
        if (self != null && self != system)
            sec.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));

        SecurityIdentifier owner;
        try { owner = new SecurityIdentifier(ownerSid); }
        catch (Exception) { owner = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null); }
        sec.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return sec;
    }

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        while (true)
        {
            NamedPipeServerStream? server = null;
            try
            {
                var options = PipeOptions.Asynchronous | (_first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                server = NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.InOut, PipeServer.MaxClients,
                    PipeTransmissionMode.Byte, options, 4096, 4096, BuildSecurity(_ownerSid()));
                _first = false;
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var s = server;
                server = null;
                return s;
            }
            catch (UnauthorizedAccessException) when (_first)
            {
                // FirstPipeInstance failed: someone else already owns this pipe name (squatting).
                server?.Dispose();
                _log.Error("Another process already created the control pipe. Refusing to share it; retrying in 10 s.");
                await Task.Delay(10000, ct).ConfigureAwait(false);
            }
            catch
            {
                server?.Dispose();
                throw;
            }
        }
    }

    public void Dispose() { }
}

/// <summary>
/// Unix socket in a folder only root can write to: /run/passdpi on Linux (created by systemd), and on macOS a folder
/// in the install folder that the service creates itself. Every connection's peer credentials are checked: only
/// the installing user (and root) may talk to the service.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class UnixSocketListener : IControlListener
{
    private readonly Func<string> _ownerUid;
    private readonly ILog _log;
    private Socket? _socket;

    public UnixSocketListener(Func<string> ownerUid, ILog log)
    {
        _ownerUid = ownerUid;
        _log = log;
    }

    private Socket Listen()
    {
        if (_socket != null) return _socket;
        var dir = AppPaths.UnixRuntimeDir;
        var path = AppPaths.UnixSocketPath;
        // launchd has no RuntimeDirectory: create it (root-owned, 0755 so the user can reach the socket).
        if (OperatingSystem.IsMacOS()) UnixSecurity.EnsureSecureDirectory(dir, usersCanRead: true);
        if (!UnixSecurity.IsRootOnlyWritable(dir))
            throw new UnauthorizedAccessException($"{dir} is not a root-only folder.");
        if (File.Exists(path)) File.Delete(path); // left over from a previous run; only root can have put it there
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            s.Bind(new UnixDomainSocketEndPoint(path));
            // Anyone may connect; the peer credentials decide who is served.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead |
                                       UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            s.Listen(PipeServer.MaxClients);
        }
        catch
        {
            s.Dispose();
            throw;
        }
        return _socket = s;
    }

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        var listener = Listen();
        while (true)
        {
            var client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            try
            {
                var (pid, uid) = Libc.PeerCredentials(client);
                if (uid == 0 || uid.ToString(System.Globalization.CultureInfo.InvariantCulture) == _ownerUid())
                    return new NetworkStream(client, ownsSocket: true);
                _log.Warn($"Refused a control connection from uid {uid} (pid {pid}): only the installing user may connect.");
            }
            catch (Exception ex) { _log.Warn($"Control connection: {ex.Message}"); }
            client.Dispose();
        }
    }

    public void Dispose()
    {
        _socket?.Dispose();
        try { File.Delete(AppPaths.UnixSocketPath); } catch { }
    }
}
