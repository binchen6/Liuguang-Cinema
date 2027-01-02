using System.Collections.Concurrent;

namespace TV.Services.Http;

internal static class SharedRequests
{
    private sealed class Slot : IDisposable
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly bool Cancellable;
        internal int Readers;
        internal int Attached;
        internal bool Completed;
        internal bool Cancelling;

        internal Slot(bool cancellable) => Cancellable = cancellable;

        public void Dispose() => Cancellation.Dispose();
    }

    private static readonly ConcurrentDictionary<object, Slot> Active = new();

    // Start the factory only after GetOrAdd publishes the Lazy value.
    internal static Task<T> ReadAsync<T>(ConcurrentDictionary<string, Lazy<Task<T>>> pending,
        string key, Func<Task<T>> factory, CancellationToken token = default) =>
        ReadAsync(pending, key, _ => factory(), false, token);

    internal static Task<T> ReadAsync<T>(ConcurrentDictionary<string, Lazy<Task<T>>> pending,
        string key, Func<CancellationToken, Task<T>> factory, CancellationToken token = default) =>
        ReadAsync(pending, key, factory, true, token);

    private static async Task<T> ReadAsync<T>(ConcurrentDictionary<string, Lazy<Task<T>>> pending,
        string key, Func<CancellationToken, Task<T>> factory, bool cancellableFactory, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var slot = new Slot(cancellableFactory);
            var candidate = new Lazy<Task<T>>(() => RunAsync(factory, slot.Cancellation.Token),
                LazyThreadSafetyMode.ExecutionAndPublication);
            Active[candidate] = slot;
            var entry = pending.GetOrAdd(key, candidate);
            if (!ReferenceEquals(entry, candidate)) { Active.TryRemove(candidate, out _); slot.Dispose(); }
            var task = entry.Value;
            if (Active.TryGetValue(entry, out var state) && Interlocked.CompareExchange(ref state.Attached, 1, 0) == 0)
            {
                _ = task.ContinueWith(completed =>
                {
                    _ = task.Exception; // Observe failures if every waiter was cancelled.
                    Active.TryRemove(entry, out _);
                    pending.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
                    lock (state) { state.Completed = true; }
                    state.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            var readers = state;
            if (readers == null)
            {
                return await task.WaitAsync(token).ConfigureAwait(false);
            }
            bool joined = false, finished = false;
            lock (readers)
            {
                if (readers.Completed || task.IsCompleted) finished = true;
                else if (!readers.Cancelling) { readers.Readers++; joined = true; }
            }
            if (finished) return await task.WaitAsync(token).ConfigureAwait(false);
            if (!joined)
            {
                pending.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
                continue;
            }
            try { return await task.WaitAsync(token).ConfigureAwait(false); }
            finally
            {
                var last = false;
                lock (readers)
                {
                    readers.Readers--;
                    if (readers.Readers == 0 && !readers.Completed && !readers.Cancelling && readers.Cancellable)
                    {
                        // Only cancellable factories release their pending slot on last-reader exit;
                        // non-cancellable work stays joinable until it finishes naturally.
                        readers.Cancelling = true;
                        last = true;
                    }
                }
                if (last)
                {
                    pending.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
                    try { readers.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }

    private static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> factory, CancellationToken token) =>
        await factory(token).ConfigureAwait(false);
}
