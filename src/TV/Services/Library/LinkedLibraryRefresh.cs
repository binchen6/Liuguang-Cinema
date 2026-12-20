namespace TV.Services.Library;

// Called on the UI dispatcher. A page load owns the same gate until its old
// snapshot is displayed. Coalesce arrivals while waiting, then read fresh data.
internal sealed class LinkedLibraryRefresh
{
    private bool _busy, _pending, _includeFavorites;

    internal async Task QueueAsync(SemaphoreSlim gate, bool includeFavorites, Func<bool, Task> refresh)
    {
        _pending = true;
        _includeFavorites |= includeFavorites;
        if (_busy) return;
        _busy = true;
        await gate.WaitAsync();
        try
        {
            while (_pending)
            {
                var full = _includeFavorites;
                _pending = _includeFavorites = false;
                await refresh(full);
            }
        }
        finally
        {
            _busy = false;
            gate.Release();
        }
    }
}
