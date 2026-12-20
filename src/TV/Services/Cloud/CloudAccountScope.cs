namespace TV.Services.Cloud;

// One scope per provider. An account change revokes the old scope before waiting for in-flight
// I/O, and new readers cannot observe a mixture of old cached data and new credentials.
internal sealed class CloudAccountScope : IDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private CancellationTokenSource? _current = new();
    private bool _disposed;
    private int _revision;

    internal int Revision => Volatile.Read(ref _revision);

    internal CancellationToken Capture()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _current?.Token ?? throw new CloudShareDecisionException("正在切换网盘账号，请稍后重试。");
        }
    }

    internal async Task ReplaceAsync(Func<Task> replace, CancellationToken token, CancellationToken? expected = null)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CancellationTokenSource previous;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                previous = _current!;
                token.ThrowIfCancellationRequested();
                if (expected is { } session && previous.Token != session)
                    throw new CloudShareDecisionException("网盘账号已变更，请重新生成二维码。");
                _current = null;
                Interlocked.Increment(ref _revision);
            }
            try
            {
                await previous.CancelAsync().ConfigureAwait(false);
                await replace().ConfigureAwait(false);
            }
            finally
            {
                previous.Dispose();
                lock (_sync)
                    if (!_disposed) _current = new();
            }
        }
        finally { _writer.Release(); }
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            previous = _current;
            _current = null;
        }
        previous?.Cancel();
        previous?.Dispose();
    }
}
