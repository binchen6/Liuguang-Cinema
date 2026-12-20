using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Link;

/// <summary>Single-file input bound to one authenticated phone session. Neither an
/// HTTP listener nor a user-controlled URL participates in desktop playback.</summary>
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
    internal CancellationToken Lifetime => _session.Lifetime;

    internal bool CanReconnect(PlaybackRequest request, LinkSession? next) =>
        !Active && next != null && !ReferenceEquals(next,_session) &&
        ReferenceEquals(next.PairingStamp,_session.PairingStamp) && next.SupportsRange(_digest) &&
        request.SiteKey == _site.Key && request.Url == _episode &&
        LinkIdentity.Digest(_site) == _digest && LinkSync.CanRenew(request,_session.CatalogStamp);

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

    internal static bool ValidWindow(IReadOnlyDictionary<string,string>? fields)
    {
        static bool Number(string value, out long number) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number.ToString(CultureInfo.InvariantCulture) == value;
        return fields is { Count: 2 } && fields.TryGetValue("offset",out var start) &&
            fields.TryGetValue("length",out var length) && Number(start,out var at) && Number(length,out var count) &&
            count is > 0 and <= Window && at >= 0 && at <= Limit - count;
    }

    internal static bool Recognize(ReadOnlySpan<byte> data) => data.Length >= 16 && (
        data[0] == 0 && data[4..].StartsWith("ftyp"u8) ||
        data.StartsWith("RIFF"u8) && (data[8..].StartsWith("WAVE"u8) || data[8..].StartsWith("AVI "u8)) ||
        data.StartsWith("OggS"u8) || data.StartsWith("fLaC"u8) || data.StartsWith("ID3"u8) ||
        data.StartsWith("FLV"u8) || data[..4] is [0x1a,0x45,0xdf,0xa3] ||
        data.Length >= 377 && data[0] == 0x47 && data[188] == 0x47 && data[376] == 0x47);

    // ValueEquals compares the UTF-8 value directly, including escaped JSON.
    // Never materialize a second 512 KiB payload as a UTF-16 string.
    private static bool Canonical(JsonElement body, byte[] bytes)
    {
        var length = Base64.GetMaxEncodedToUtf8Length(bytes.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            return Base64.EncodeToUtf8(bytes,buffer,out _,out var written) == OperationStatus.Done &&
                written == length && body.ValueEquals(buffer.AsSpan(0,written));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
    }

    private static byte[] Payload(JsonElement data, string handle, long offset, int count, bool opening)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != (opening ? 4 : 3) ||
            data.String("mediaRange") != handle || !data.TryGetProperty("offset",out var position) ||
            position.ValueKind != JsonValueKind.Number || !position.TryGetInt64(out var at) || at != offset ||
            !data.TryGetProperty("bytes",out var body) || body.ValueKind != JsonValueKind.String ||
            !body.TryGetBytesFromBase64(out var bytes) || bytes.Length != count || !Canonical(body,bytes) ||
            opening && !Recognize(bytes))
            throw new InvalidDataException("手机返回的分段内容与请求不符。");
        return bytes;
    }

    internal static LinkRangeMedia Create(LinkSession session, SourceSite site, string digest, string episode,
        JsonElement data)
    {
        var prefix = LinkEpisode.PhoneMarker + digest + ":";
        if (!session.SupportsRange(digest) || LinkIdentity.Digest(site) != digest ||
            !episode.StartsWith(prefix,StringComparison.Ordinal) || !LinkEpisode.ValidHandle(episode[prefix.Length..]) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("size",out var length) ||
            length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var size) || size is < 16 or > Limit ||
            !LinkEpisode.ValidHandle(data.String("mediaRange")))
            throw LinkSession.Unavailable("手机未授权此媒体或文件长度无效。");
        var handle = data.String("mediaRange");
        var first = Payload(data,handle,0,(int)Math.Min(Opening,size),true);
        return new(session,site,digest,episode,handle,size,first);
    }

    internal LinkRangeInput CreateInput(PlaybackRequest request)
    {
        if (!Active || !ReferenceEquals(request.PhoneMedia,this) || request.Item?.FromLinkedDevice != true ||
            !ReferenceEquals(request.Item.LinkedCatalogSession,_session.CatalogStamp) ||
            request.Item.LinkedSiteDigest != _digest || request.Item.SiteKey != _site.Key ||
            request.Url != _episode || request.SiteKey != _site.Key || LinkIdentity.Digest(_site) != _digest ||
            request.LinkedSiteDigest != null && request.LinkedSiteDigest != _digest ||
            request.Kind != PlaybackKind.Vod || request.Magnet != null || request.IsIncomingCast)
            throw LinkSession.Unavailable();
        return new LinkRangeInput(this);
    }

    internal async Task<byte[]> ReadAsync(long offset, CancellationToken cancellation)
    {
        if (!Active || offset < 0 || offset >= Size || LinkIdentity.Digest(_site) != _digest)
            throw LinkSession.Unavailable();
        var count = (int)Math.Min(Window, Size - offset);
        var fields = new Dictionary<string,string>
        {
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["length"] = count.ToString(CultureInfo.InvariantCulture)
        };
        var data = await _session.QueryAsync(_digest,"range",_handle,1,fields,cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (!Active || LinkIdentity.Digest(_site) != _digest) throw LinkSession.Unavailable();
        return Payload(data,_handle,offset,count,false);
    }
}

/// <summary>One block in use and at most one cancellable look-ahead.
/// StopMedia cancels before libvlc joins its native read thread.</summary>
internal sealed class LinkRangeInput : MediaInput
{
    private readonly object _sync = new();
    private readonly LinkRangeMedia _source;
    private readonly CancellationTokenSource _stop;
    private byte[] _block;
    private long _start;
    private long _position;
    private long _pendingAt;
    private Task<byte[]>? _pending;
    private CancellationTokenSource? _read;
    private bool _disposed;
    private bool _opened;

    internal LinkRangeInput(LinkRangeMedia source)
    {
        _source = source;
        _block = source.First;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(source.Lifetime);
        CanSeek = true;
    }

    private bool Active => !_disposed && !_stop.IsCancellationRequested && _source.Active;

    public override bool Open(out ulong size)
    {
        lock (_sync)
        {
            size = (ulong)_source.Size;
            _position = 0;
            return _opened = Active;
        }
    }

    private void Abandon()
    {
        var read = _read;
        _read = null;
        var pending = _pending;
        _pending = null;
        if (pending == null || read == null) return;
        read.Cancel();
        _ = pending.ContinueWith(t =>
        {
            _ = t.Exception;
            read.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private Task<byte[]> Fetch(long at)
    {
        if (_pending != null && _pendingAt == at) return _pending;
        Abandon();
        _pendingAt = at;
        _read = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        return _pending = _source.ReadAsync(at,_read.Token);
    }

    public override int Read(nint buffer, uint length)
    {
        Task<byte[]>? waiting = null;
        try
        {
            lock (_sync)
            {
                if (!Active || !_opened) return -1;
                if (length == 0 || _position == _source.Size) return 0;
                if (buffer == 0) return -1;
                if (_position < _start || _position >= _start + _block.Length)
                {
                    if (_position < _source.First.Length)
                    {
                        _start = 0;
                        _block = _source.First;
                    }
                    else waiting = Fetch(_position);
                }
                if (waiting == null) return CopyBlock(buffer,length);
            }
            // A slow peer cannot hold the callback lock across I/O. Seek, close
            // and stop must be able to retire this read without waiting for TLS.
            var block = waiting.GetAwaiter().GetResult();
            lock (_sync)
            {
                if (!Active || !_opened || !ReferenceEquals(waiting,_pending) || _pendingAt != _position) return -1;
                _start = _position;
                _block = block;
                _pending = null;
                _read?.Dispose();
                _read = null;
                return CopyBlock(buffer,length);
            }
        }
        catch (Exception)
        {
            // Only a current read may abort the input. A superseded callback
            // must not cancel the next seek's request.
            lock (_sync)
                if (waiting == null || ReferenceEquals(waiting,_pending)) CancelPending();
            return -1;
        }
    }

    private int CopyBlock(nint buffer, uint length)
    {
        var from = (int)(_position - _start);
        var amount = (int)Math.Min(length, _block.Length - from);
        if (!Active || !_opened) return -1;
        Marshal.Copy(_block,from,buffer,amount);
        _position += amount;
        var next = _start + _block.Length;
        if (next < _source.Size && Active) _ = Fetch(next);
        return amount;
    }

    public override bool Seek(ulong offset)
    {
        lock (_sync)
        {
            if (!Active || !_opened || offset > (ulong)_source.Size) return false;
            _position = (long)offset;
            if (_position != _pendingAt) Abandon();
            return true;
        }
    }

    internal void CancelPending()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    public override void Close()
    {
        lock (_sync)
        {
            _opened = false;
            Abandon();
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
                Abandon();
                _stop.Dispose();
                _block = [];
            }
        }
        base.Dispose(disposing);
    }
}
