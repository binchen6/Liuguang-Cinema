using System.Collections.Concurrent;

namespace TV.Services.Http;

internal static class SharedRequests
{
    // The entry lives until the work completes, even when one caller stops waiting.
    // Start the factory only after GetOrAdd publishes the Lazy, including synchronous results.
    internal static Task<T> ReadAsync<T>(ConcurrentDictionary<string, Lazy<Task<T>>> pending,
        string key, Func<Task<T>> factory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var entry = pending.GetOrAdd(key, _ => new Lazy<Task<T>>(() => RunAsync(factory)));
        var task = entry.Value;
        _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception; // Observe failures if every waiter was cancelled.
            pending.TryRemove(new KeyValuePair<string, Lazy<Task<T>>>(key, entry));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }

    private static async Task<T> RunAsync<T>(Func<Task<T>> factory) => await factory().ConfigureAwait(false);
}
