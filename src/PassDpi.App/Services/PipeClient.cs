using PassDpi.Core.Protocol;

namespace PassDpi.App.Services;

/// <summary>
/// Client side of the control channel: newline-delimited JSON over an already verified stream
/// (see <see cref="IClientPlatform.ConnectAsync"/>).
/// </summary>
public sealed class PipeClient : IDisposable
{
    private readonly Stream _stream;
    private readonly Dictionary<int, TaskCompletionSource<PipeMessage>> _pending = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _nextId;
    private int _started;

    public event Action<PipeMessage>? EventReceived;
    public event Action? Disconnected;

    public PipeClient(Stream stream) => _stream = stream;

    /// <summary>Starts reading. Call after subscribing to the events.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(ReadLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await MessageFraming.ReadLineAsync(_stream, buffer, chunk, _cts.Token).ConfigureAwait(false);
                if (line == null) break;
                var msg = MessageFraming.Deserialize(line);
                if (msg == null) continue;
                if (msg.Kind == MessageKind.Response)
                {
                    TaskCompletionSource<PipeMessage>? tcs;
                    lock (_gate) { _pending.Remove(msg.Id, out tcs); }
                    tcs?.TrySetResult(msg);
                }
                else if (msg.Kind == MessageKind.Event)
                {
                    EventReceived?.Invoke(msg);
                }
            }
        }
        catch { }
        finally
        {
            lock (_gate)
            {
                foreach (var t in _pending.Values) t.TrySetException(new IOException("disconnected"));
                _pending.Clear();
            }
            try { _stream.Dispose(); } catch { }
            if (!_cts.IsCancellationRequested) Disconnected?.Invoke();
        }
    }

    public async Task<PipeMessage> SendAsync(PipeMessage req, int timeoutMs = 15000)
    {
        req.Kind = MessageKind.Request;
        req.Id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[req.Id] = tcs;

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try { await MessageFraming.WriteAsync(_stream, req, _cts.Token).ConfigureAwait(false); }
        finally { _writeLock.Release(); }

        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != tcs.Task)
        {
            lock (_gate) _pending.Remove(req.Id);
            throw new TimeoutException();
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _stream.Dispose(); } catch { }
    }
}
