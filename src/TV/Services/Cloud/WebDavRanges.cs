using System.Net;
using System.Net.Http.Headers;

namespace TV.Services.Cloud;

// One negotiation per authenticated media URL. Do not trust a range advertised
// by PROPFIND alone, or assume two byte ranges describe the same version.
internal sealed class WebDavRanges : IDisposable
{
    internal const int ProbeSize = 64 * 1024;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private TaskCompletionSource<bool>? _opening;
    private bool _finished;
    private int _disposed;
    internal CancellationToken Token { get; }

    internal WebDavRanges() => Token = _lifetime.Token;

    internal static int BlockSize(int threads, int chunkBytes) =>
        CloudReadAhead.BlockSize(threads, chunkBytes, webDav: true);

    internal async Task<Probe?> BeginAsync()
    {
        // Concurrent decoder probes wait only for classification, never for the
        // file download. A suffix or tiny metadata read leaves negotiation open.
        while (true)
        {
            Task wait;
            lock (_sync)
            {
                Token.ThrowIfCancellationRequested();
                if (_finished) return null;
                if (_opening == null)
                {
                    _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return new Probe(this);
                }
                wait = _opening.Task;
            }
            await wait.WaitAsync(Token).ConfigureAwait(false);
        }
    }

    private void Release(bool finished)
    {
        lock (_sync)
        {
            _finished = finished;
            _opening!.TrySetResult(true);
            _opening = null;
        }
    }

    internal sealed class Probe(WebDavRanges owner) : IDisposable
    {
        private int _released;

        internal void Finish()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release(true);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime.Cancel(); }
        finally { _lifetime.Dispose(); }
    }

    internal sealed record Version(EntityTagHeaderValue? StrongTag, DateTimeOffset? Modified)
    {
        internal static Version? Read(HttpResponseMessage response)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true ||
                response.Content.Headers.ContentEncoding.Any(v => !v.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;
            if (response.Headers.ETag is { } tag)
                return tag.IsWeak || tag.Tag == "*" ? null : new(tag, null);
            // A coarse timestamp close to the server clock cannot distinguish
            // two writes during the same second.
            return response.Content.Headers.LastModified is { } modified && response.Headers.Date is { } date &&
                date - modified >= TimeSpan.FromSeconds(60) ? new(null, modified) : null;
        }

        internal RangeConditionHeaderValue Condition => StrongTag is { } tag
            ? new RangeConditionHeaderValue(tag)
            : new RangeConditionHeaderValue(Modified!.Value);
    }
}
