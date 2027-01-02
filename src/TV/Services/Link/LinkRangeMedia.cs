using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services.Vod;

namespace TV.Services.Link;

internal sealed class LinkRangeMedia
{
    internal const int Opening = 64 * 1024;
    internal const int Window = 384 * 1024;
    internal const long Limit = 8L * 1024 * 1024 * 1024 * 1024;
    private readonly LinkSession _session;
    private readonly SourceSite _site;
    private readonly string _digest;
    private readonly string _episode;
    private readonly string _handle;
    internal byte[] First { get; }
    internal long Size { get; }
    internal bool Active => _session.SupportsRange(_digest);
    internal bool Bluetooth => _session.Bluetooth;
    internal CancellationToken Lifetime => _session.Lifetime;

    internal bool CanReconnect(PlaybackRequest request, LinkSession? next)
    {
        return !Active && next != null && !ReferenceEquals(next, _session) &&
            ReferenceEquals(next.PairingStamp, _session.PairingStamp) && next.SupportsRange(_digest) &&
            request.SiteKey == _site.Key && request.Url == _episode &&
            LinkIdentity.Digest(_site) == _digest && LinkSync.CanRenew(request, _session.CatalogStamp);
    }

    private LinkRangeMedia(LinkSession session, SourceSite site, string digest, string episode, string handle,
        long size, byte[] first)
    {
        _session = session;
        _site = site;
        _digest = digest;
        _episode = episode;
        _handle = handle;
        Size = size;
        First = first;
    }

    internal static bool ValidWindow(IReadOnlyDictionary<string, string>? fields)
    {
        static bool Number(string value, out long number)
        {
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                number.ToString(CultureInfo.InvariantCulture) == value;
        }
        return fields is { Count: 2 } &&
            fields.TryGetValue("offset", out var start) &&
            fields.TryGetValue("length", out var length) &&
            Number(start, out var at) && Number(length, out var count) &&
            count is > 0 and <= Window && at >= 0 && at <= Limit - count;
    }

    internal static bool Recognize(ReadOnlySpan<byte> data)
    {
        return data.Length >= 16 && (
            data[0] == 0 && data[4..].StartsWith("ftyp"u8) ||
            data.StartsWith("RIFF"u8) && (data[8..].StartsWith("WAVE"u8) || data[8..].StartsWith("AVI "u8)) ||
            data.StartsWith("OggS"u8) || data.StartsWith("fLaC"u8) || data.StartsWith("ID3"u8) ||
            data.StartsWith("FLV"u8) || data[..4] is [0x1a, 0x45, 0xdf, 0xa3] ||
            data.Length >= 377 && data[0] == 0x47 && data[188] == 0x47 && data[376] == 0x47);
    }

    private static bool Canonical(JsonElement body, byte[] bytes)
    {
        var length = Base64.GetMaxEncodedToUtf8Length(bytes.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            return Base64.EncodeToUtf8(bytes, buffer, out _, out var written) == OperationStatus.Done &&
                written == length && body.ValueEquals(buffer.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }

    private static byte[] Payload(JsonElement data, string handle, long offset, int count, bool opening)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            data.EnumerateObject().Count() != (opening ? 4 : 3) ||
            data.String("mediaRange") != handle ||
            !data.TryGetProperty("offset", out var position) ||
            position.ValueKind != JsonValueKind.Number ||
            !position.TryGetInt64(out var at) || at != offset ||
            !data.TryGetProperty("bytes", out var body) ||
            body.ValueKind != JsonValueKind.String ||
            !body.TryGetBytesFromBase64(out var bytes) ||
            bytes.Length != count || !Canonical(body, bytes) ||
            (opening && !FitsRecognize(bytes)))
            throw new InvalidDataException("手机返回的分段内容与请求不符。");
        return bytes;
    }

    private static bool FitsRecognize(byte[] bytes) => Recognize(bytes);

    internal static LinkRangeMedia Create(LinkSession session, SourceSite site, string digest, string episode,
        JsonElement data)
    {
        var prefix = LinkEpisode.PhoneMarker + digest + ":";
        if (!session.SupportsRange(digest) || LinkIdentity.Digest(site) != digest ||
            !episode.StartsWith(prefix, StringComparison.Ordinal) || !LinkEpisode.ValidHandle(episode[prefix.Length..]) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("size", out var length) ||
            length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var size) || size is < 16 or > Limit ||
            !LinkEpisode.ValidHandle(data.String("mediaRange")))
            throw LinkSession.Unavailable("手机未授权此媒体或文件长度无效。");
        var handle = data.String("mediaRange");
        var first = Payload(data, handle, 0, (int)Math.Min(Opening, size), true);
        return new LinkRangeMedia(session, site, digest, episode, handle, size, first);
    }

    internal LinkRangeInput CreateInput(PlaybackRequest request)
    {
        if (!Active || !ReferenceEquals(request.PhoneMedia, this) || request.Item?.FromLinkedDevice != true ||
            !ReferenceEquals(request.Item.LinkedCatalogSession, _session.CatalogStamp) ||
            request.Item.LinkedSiteDigest != _digest || request.Item.SiteKey != _site.Key ||
            request.Url != _episode || request.SiteKey != _site.Key ||
            request.LinkedSiteDigest != null && request.LinkedSiteDigest != _digest ||
            request.Kind != PlaybackKind.Vod || request.Magnet != null || request.IsIncomingCast)
            throw LinkSession.Unavailable();
        return new LinkRangeInput(this);
    }

    internal async Task<byte[]> ReadAsync(long offset, CancellationToken cancellation, bool lowPriority = false, Action? onSent = null)
    {
        var count = (int)Math.Min(Window, Size - offset);
        var fields = new Dictionary<string, string>
        {
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["length"] = count.ToString(CultureInfo.InvariantCulture)
        };
        for (var attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Active || offset < 0 || offset >= Size) throw LinkSession.Unavailable();
            JsonElement data;
            try
            {
                data = await _session.QueryAsync(_digest, "range", _handle, 1, fields, cancellation,
                    lowPriority: lowPriority, onRangeSent: onSent).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && !cancellation.IsCancellationRequested && Active &&
                (ex is SiteUnavailableException || ex is TimeoutException || ex is OperationCanceledException))
            {
                continue;
            }
            cancellation.ThrowIfCancellationRequested();
            if (!Active) throw LinkSession.Unavailable();
            return Payload(data, _handle, offset, count, false);
        }
    }
}

/// <summary>Aligned 384 KiB block LRU (12 blocks) plus three pipelined look-ahead chunks.
/// StopMedia cancels before libvlc joins its native read thread.</summary>
internal sealed class LinkRangeInput : MediaInput
{
    private const int CacheCapacity = 12;
    private const int LookaheadCount = 3;

    private sealed class CacheEntry
    {
        internal long Start;
        internal byte[] Data = Array.Empty<byte>();
        internal long End => Start + Data.Length;
    }

    private sealed class PendingFetch
    {
        internal long Key;
        internal bool LowPriority;
        internal volatile bool Sent;
        internal readonly CancellationTokenSource Cancellation;
        internal readonly TaskCompletionSource<byte[]> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal PendingFetch(long key, bool lowPriority, CancellationToken parent)
        {
            Key = key;
            LowPriority = lowPriority;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(parent);
        }
    }

    private readonly object _sync = new();
    private readonly LinkRangeMedia _source;
    private readonly CancellationTokenSource _stop;
    private readonly List<CacheEntry> _cache = new();
    private readonly Dictionary<long, PendingFetch> _inflight = new();
    private long _position;
    private bool _disposed;
    private bool _opened;

    internal LinkRangeInput(LinkRangeMedia source)
    {
        _source = source;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(source.Lifetime);
        CanSeek = true;
    }

    private bool Active => !_disposed && !_stop.IsCancellationRequested && _source.Active;

    private static long Align(long position)
    {
        if (position < LinkRangeMedia.Opening) return 0;
        return LinkRangeMedia.Opening + ((position - LinkRangeMedia.Opening) / LinkRangeMedia.Window) * LinkRangeMedia.Window;
    }

    public override bool Open(out ulong size)
    {
        lock (_sync)
        {
            size = (ulong)_source.Size;
            _position = 0;
            _cache.Clear();
            _cache.Add(new CacheEntry { Start = 0, Data = _source.First });
            _opened = Active;
        }
        return _opened;
    }

    private int FindCacheIndex(long position)
    {
        for (var i = 0; i < _cache.Count; i++)
        {
            if (position >= _cache[i].Start && position < _cache[i].End) return i;
        }
        return -1;
    }

    private void StoreLocked(long start, byte[] data)
    {
        for (var i = 0; i < _cache.Count; i++)
        {
            if (_cache[i].Start != start) continue;
            _cache.RemoveAt(i);
            break;
        }
        _cache.Insert(0, new CacheEntry { Start = start, Data = data });
        while (_cache.Count > CacheCapacity) _cache.RemoveAt(_cache.Count - 1);
    }

    private PendingFetch GetOrCreatePendingLocked(long key, bool lowPriority, List<PendingFetch> launch)
    {
        if (_inflight.TryGetValue(key, out var existing))
        {
            if (lowPriority || !existing.LowPriority) return existing;
            if (existing.Sent)
            {
                // Already handed to the phone: join the in-flight request instead of duplicating it.
                return existing;
            }
            // Still queued for a gate slot: retire the low-priority wait and requeue at demand priority.
            existing.LowPriority = false;
            CancelQuietly(existing.Cancellation);
            _inflight.Remove(key);
        }
        var pending = new PendingFetch(key, lowPriority, _stop.Token);
        _inflight[key] = pending;
        launch.Add(pending);
        return pending;
    }

    private void CollectPrefetchLocked(long position, List<PendingFetch> launch)
    {
        var firstTarget = position < LinkRangeMedia.Opening
            ? LinkRangeMedia.Opening
            : Align(position) + LinkRangeMedia.Window;
        var maxPrefetch = _source.Bluetooth ? 1 : 2;
        for (var i = 0; i < LookaheadCount; i++)
        {
            var target = firstTarget + (long)i * LinkRangeMedia.Window;
            if (target >= _source.Size) break;
            if (FindCacheIndex(target) >= 0 || _inflight.ContainsKey(target)) continue;
            if (_inflight.Values.Count(p => p.LowPriority) >= maxPrefetch) break;
            GetOrCreatePendingLocked(target, true, launch);
        }
    }

    private void Launch(List<PendingFetch> batch)
    {
        foreach (var pending in batch) _ = PumpAsync(pending);
    }

    private async Task PumpAsync(PendingFetch pending)
    {
        var key = pending.Key;
        try
        {
            var data = await _source.ReadAsync(key, pending.Cancellation.Token, pending.LowPriority,
                () => pending.Sent = true).ConfigureAwait(false);
            lock (_sync)
            {
                if (_inflight.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                    _inflight.Remove(key);
                if (Active) StoreLocked(key, data);
            }
            pending.Completion.TrySetResult(data);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (_inflight.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                    _inflight.Remove(key);
            }
            pending.Completion.TrySetCanceled();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_inflight.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                    _inflight.Remove(key);
            }
            pending.Completion.TrySetException(ex);
        }
        finally
        {
            try { pending.Cancellation.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public override int Read(nint buffer, uint length)
    {
        try
        {
            while (true)
            {
                var toStart = new List<PendingFetch>();
                var ready = -1;
                Task<byte[]>? waiting = null;
                long demandStart = 0;

                lock (_sync)
                {
                    if (!Active || !_opened) return -1;
                    if (length == 0 || _position >= _source.Size) return 0;
                    if (buffer == 0) return -1;
                    var position = _position;
                    var index = FindCacheIndex(position);
                    if (index >= 0)
                    {
                        var entry = _cache[index];
                        if (index != 0)
                        {
                            _cache.RemoveAt(index);
                            _cache.Insert(0, entry);
                        }
                        var from = (int)(position - entry.Start);
                        var amount = (int)Math.Min(length, entry.Data.Length - from);
                        Marshal.Copy(entry.Data, from, buffer, amount);
                        _position += amount;
                        CollectPrefetchLocked(_position, toStart);
                        ready = amount;
                    }
                    else
                    {
                        demandStart = Align(position);
                        var pending = GetOrCreatePendingLocked(demandStart, false, toStart);
                        waiting = pending.Completion.Task;
                    }
                }
                Launch(toStart);
                if (ready >= 0) return ready;

                var block = waiting!.GetAwaiter().GetResult();
                toStart = new List<PendingFetch>();
                lock (_sync)
                {
                    if (!Active || !_opened) return -1;
                    var position = _position;
                    var index = FindCacheIndex(position);
                    if (index >= 0)
                    {
                        var entry = _cache[index];
                        var from = (int)(position - entry.Start);
                        var amount = (int)Math.Min(length, entry.Data.Length - from);
                        Marshal.Copy(entry.Data, from, buffer, amount);
                        _position += amount;
                        CollectPrefetchLocked(_position, toStart);
                        ready = amount;
                    }
                    else if (position >= demandStart && position < demandStart + block.Length)
                    {
                        StoreLocked(demandStart, block);
                        var from = (int)(position - demandStart);
                        var amount = (int)Math.Min(length, block.Length - from);
                        Marshal.Copy(block, from, buffer, amount);
                        _position += amount;
                        CollectPrefetchLocked(_position, toStart);
                        ready = amount;
                    }
                }
                Launch(toStart);
                if (ready >= 0) return ready;
            }
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (Exception)
        {
            // A single failed block already removed its own _inflight entry. Keep cached
            // blocks and unrelated in-flight fetches alive instead of aborting the pool.
            return -1;
        }
    }

    private void DropPendingLocked()
    {
        foreach (var pending in _inflight.Values) CancelQuietly(pending.Cancellation);
        _inflight.Clear();
    }

    private static void CancelQuietly(CancellationTokenSource cancellation)
    {
        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    public override bool Seek(ulong offset)
    {
        List<CancellationTokenSource>? abandon = null;
        lock (_sync)
        {
            if (!Active || !_opened || offset > (ulong)_source.Size) return false;
            _position = (long)offset;
            var minKeep = _position - LinkRangeMedia.Window;
            var maxKeep = _position + 4L * LinkRangeMedia.Window;
            List<long>? removeKeys = null;
            foreach (var pair in _inflight)
            {
                var pending = pair.Value;
                var containsTarget = _position >= pending.Key && _position < pending.Key + LinkRangeMedia.Window;
                var keepPrefetch = pending.LowPriority &&
                    pending.Key + LinkRangeMedia.Window > minKeep && pending.Key < maxKeep;
                if (containsTarget || keepPrefetch) continue;
                abandon ??= new List<CancellationTokenSource>();
                abandon.Add(pending.Cancellation);
                removeKeys ??= new List<long>();
                removeKeys.Add(pair.Key);
            }
            if (removeKeys != null)
            {
                foreach (var k in removeKeys) _inflight.Remove(k);
            }
        }
        if (abandon != null) foreach (var cancellation in abandon) CancelQuietly(cancellation);
        return true;
    }

    internal void CancelPending()
    {
        lock (_sync) DropPendingLocked();
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public override void Close()
    {
        lock (_sync)
        {
            _opened = false;
            DropPendingLocked();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelPending();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                DropPendingLocked();
                _stop.Dispose();
                _cache.Clear();
            }
        }
        base.Dispose(disposing);
    }
}
