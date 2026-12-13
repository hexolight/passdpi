using PassDpi.Core;
using PassDpi.Core.Protocol;

namespace PassDpi.Service;

/// <summary>
/// The control channel's protocol: requests are parsed into the closed <see cref="Command"/> set, and status/log
/// events are pushed to every connected client. Who may connect is decided by the <see cref="IControlListener"/>.
/// </summary>
public sealed class PipeServer : IDisposable
{
    public const int MaxClients = 4;

    private readonly Controller _controller;
    private readonly IControlListener _listener;
    private readonly ILog _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxClients, MaxClients);
    private readonly List<Client> _clients = new();
    private readonly object _gate = new();
    private Task? _acceptLoop;

    private sealed class Client
    {
        public required Stream Stream;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
    }

    public PipeServer(Controller controller, IControlListener listener, ILog log)
    {
        _controller = controller;
        _listener = listener;
        _log = log;
        _controller.Broadcast += m => _ = BroadcastAsync(m);
    }

    public void Start() => _acceptLoop = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await _slots.WaitAsync(_cts.Token).ConfigureAwait(false);
                Stream stream;
                try { stream = await _listener.AcceptAsync(_cts.Token).ConfigureAwait(false); }
                catch { _slots.Release(); throw; }
                var client = new Client { Stream = stream };
                _ = Task.Run(() => ServeAsync(client));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.Warn($"Control channel accept error: {ex.Message}");
                try { await Task.Delay(1000, _cts.Token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task ServeAsync(Client c)
    {
        lock (_gate) _clients.Add(c);
        var buffer = new MemoryStream();
        var chunk = new byte[4096];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await MessageFraming.ReadLineAsync(c.Stream, buffer, chunk, _cts.Token).ConfigureAwait(false);
                if (line == null) break;
                var req = MessageFraming.Deserialize(line);
                PipeMessage resp;
                if (req == null || req.Kind != MessageKind.Request || req.Command == null)
                    resp = new PipeMessage { Kind = MessageKind.Response, Id = req?.Id ?? 0, Ok = false, Error = "bad request" };
                else
                    resp = await _controller.HandleAsync(req).ConfigureAwait(false);

                await SendAsync(c, resp).ConfigureAwait(false);

                if (req?.Command == Command.Uninstall && resp.Ok) break;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { }
        finally
        {
            lock (_gate) _clients.Remove(c);
            try { c.Stream.Dispose(); } catch { }
            _slots.Release();
        }
    }

    private static async Task SendAsync(Client c, PipeMessage m)
    {
        await c.WriteLock.WaitAsync().ConfigureAwait(false);
        try { await MessageFraming.WriteAsync(c.Stream, m, CancellationToken.None).ConfigureAwait(false); }
        finally { c.WriteLock.Release(); }
    }

    private async Task BroadcastAsync(PipeMessage m)
    {
        Client[] targets;
        lock (_gate) targets = _clients.ToArray();
        foreach (var c in targets)
        {
            try { await SendAsync(c, m).ConfigureAwait(false); }
            catch { /* client went away; ServeAsync cleans up */ }
        }
    }

    public void PushLog(string line)
    {
        lock (_gate) if (_clients.Count == 0) return;
        _ = BroadcastAsync(new PipeMessage { Kind = MessageKind.Event, Event = EventType.Log, Logs = new() { line } });
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_gate)
            foreach (var c in _clients) { try { c.Stream.Dispose(); } catch { } }
        try { _acceptLoop?.Wait(2000); } catch { }
        _listener.Dispose();
    }
}
