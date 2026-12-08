using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Playback;

internal sealed record SeekThumbnail(int Width, int Height, byte[] Bgra, long TimestampMs = 0);

internal sealed record HlsPreviewSegment(string Url, long StartMs);

internal readonly record struct SeekPreviewLayout(
    double TimeMs,
    double PreviewWidth,
    double PreviewHeight,
    double HorizontalOffset,
    double VerticalOffset,
    double CaretOffsetX);

/// <summary>
/// Pure, DPI-safe geometric placement calculator for the seek bar hover preview popup.
/// Accounts for WinUI Slider thumb inset padding, narrow windows, high DPI scaling, and
/// left/right viewport edge clamping while keeping the caret aligned to the hovered time.
/// </summary>
internal static class SeekPreviewPlacement
{
    internal const double DefaultThumbInset = 9.0;
    internal const double FullImageWidth = 208.0;
    internal const double FullImageHeight = 117.0; // exact 16:9
    internal const double TimeFooterHeight = 26.0;
    internal const double CaretSize = 8.0;

    internal static double PositionFromPointer(double pointerX, double trackWidth, double durationMs, double thumbInset = DefaultThumbInset)
    {
        if (trackWidth <= 1 || durationMs <= 0) return 0;
        var inset = Math.Min(Math.Max(0, thumbInset), trackWidth * 0.25);
        var usable = Math.Max(1.0, trackWidth - inset * 2.0);
        var ratio = Math.Clamp((pointerX - inset) / usable, 0.0, 1.0);
        return ratio * durationMs;
    }

    internal static double PointerFromPosition(double positionMs, double trackWidth, double durationMs, double thumbInset = DefaultThumbInset)
    {
        if (trackWidth <= 1 || durationMs <= 0) return 0;
        var inset = Math.Min(Math.Max(0, thumbInset), trackWidth * 0.25);
        var usable = Math.Max(1.0, trackWidth - inset * 2.0);
        return inset + Math.Clamp(positionMs / durationMs, 0.0, 1.0) * usable;
    }

    internal static SeekPreviewLayout Compute(
        double pointerX,
        double trackWidth,
        double durationMs,
        bool hasImage,
        string timeText,
        double leftSlack = 48.0,
        double rightSlack = 48.0,
        double thumbInset = DefaultThumbInset,
        double? explicitTimeMs = null)
    {
        var timeMs = explicitTimeMs.HasValue
            ? Math.Clamp(explicitTimeMs.Value, 0, Math.Max(0, durationMs))
            : PositionFromPointer(pointerX, trackWidth, durationMs, thumbInset);

        var clampedPointer = Math.Clamp(pointerX, 0, Math.Max(0, trackWidth));
        var totalBarWidth = Math.Max(120.0, trackWidth + Math.Max(0, leftSlack) + Math.Max(0, rightSlack));

        double previewWidth;
        double previewHeight;
        if (hasImage)
        {
            // Scale smoothly on narrow windows or 175%-200% DPI so the preview NEVER clips horizontally.
            var maxCardWidth = Math.Clamp(totalBarWidth - 24.0, 136.0, FullImageWidth);
            previewWidth = Math.Round(maxCardWidth);
            var imgHeight = Math.Round(previewWidth * 9.0 / 16.0);
            previewHeight = imgHeight + TimeFooterHeight;
        }
        else
        {
            previewWidth = timeText.Length > 5 ? 76.0 : 58.0;
            previewHeight = TimeFooterHeight;
        }

        // Clamp horizontal offset strictly within the player bar bounds (using left/right time-label slack).
        var minOffset = -Math.Max(0, leftSlack - 6.0);
        var maxOffset = Math.Max(minOffset, trackWidth + Math.Max(0, rightSlack - 6.0) - previewWidth);
        var desiredOffset = clampedPointer - previewWidth / 2.0;
        var horizontalOffset = Math.Clamp(desiredOffset, minOffset, maxOffset);
        var verticalOffset = -(previewHeight + CaretSize + 6.0);
        var caretOffsetX = Math.Clamp(clampedPointer - horizontalOffset - CaretSize / 2.0, 10.0, Math.Max(10.0, previewWidth - CaretSize - 10.0));

        return new SeekPreviewLayout(timeMs, previewWidth, previewHeight, horizontalOffset, verticalOffset, caretOffsetX);
    }

    internal static int ComputeBucketSeconds(long durationMs) => durationMs switch
    {
        <= 300_000 => 1,      // <= 5 min: 1s precision
        <= 1_800_000 => 2,    // <= 30 min: 2s
        <= 5_400_000 => 4,    // <= 90 min: 4s
        _ => 5                // > 90 min: 5s
    };
}

/// <summary>
/// Decodes hover thumbnails with one reusable player and a bounded LRU cache.
/// </summary>
internal sealed class SeekThumbnailService : IDisposable
{
    private const int Width = 288;
    private const int Height = 162;
    private const int Pitch = Width * 4;
    private const int FrameBytes = Pitch * Height;
    private const int MaxCacheEntries = 128; // <= ~23.6 MB, enough for adjacent prefetch and long scrubbing sessions
    private const long MaxFutureFrameMs = 2000;
    private const float CatchUpRate = 6f;
    internal const int ThumbnailWidth = Width;
    internal const int ThumbnailHeight = Height;
    private static readonly TimeSpan IdleReleaseDelay = TimeSpan.FromMinutes(2);
    internal const string PreviewUserAgent = "LiuguangSeekPreview/1.0";
    internal volatile bool SuspendRemoteCapture;
    // Background PrepareAsync prewarms only the playlist during playback and decodes a target-time frame while paused.
    // Live hover uses a lightweight preview rendition when available, otherwise a bounded multi-thread decode.
    internal volatile bool MainPlaybackActive;
    internal volatile bool AudioPipelineUnderPressure;
    internal volatile int ActiveMainVideoHeight;

    private sealed class Capture(long targetMs, long toleranceMs, int mediaEpoch, long fallbackSegmentStartMs = -1)
    {
        internal long TargetMs { get; } = targetMs;
        internal long ToleranceMs { get; } = toleranceMs;
        internal int MediaEpoch { get; } = mediaEpoch;
        internal long FallbackSegmentStartMs { get; } = fallbackSegmentStartMs;
        internal long StartedTick { get; } = Stopwatch.GetTimestamp();
        internal long FirstDecodedMs = -1;
        internal long LastDecodedMs = -1;
        internal int DecodedFrames;
        internal byte[]? PendingFallbackPixels;
        internal volatile bool SeekIssued;
        internal TaskCompletionSource<SeekThumbnail> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One native decoder instance, kept as a unit so that a stalled core can be detached whole:
    // its active Media, frame buffer and video callbacks stay alive with it while the service starts a fresh one.
    private sealed class DecoderCore(LibVLC vlc, MediaPlayer player, nint frame)
    {
        internal LibVLC Vlc { get; } = vlc;
        internal MediaPlayer Player { get; } = player;
        internal nint Frame { get; } = frame;
        internal Media? ActiveMedia { get; set; }
        // Referenced for as long as libvlc may still invoke the video callbacks.
        internal MediaPlayer.LibVLCVideoLockCb? Lock { get; set; }
        internal MediaPlayer.LibVLCVideoDisplayCb? Display { get; set; }
        // Media position reported through TimeChanged. The player must never be queried from a video
        // callback: libvlc_media_player_get_time needs the player lock that Stop() holds while it waits
        // for the video output thread to join, and that thread is the one running the callback.
        internal long TimeMs = -1;
        internal long TimelineOffsetMs;
        internal int MediaEpoch;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SourceHttpClient _http;
    private readonly bool _ownsHttp;
    private sealed record PreviewPlaylist(string CaptureUrl, string Text, Uri FinalUri);
    private volatile PreviewPlaylist? _previewPlaylist;
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Url, SeekThumbnail Frame)> _lru = [];
    private readonly ConcurrentStack<byte[]> _framePool = new();
    private readonly Timer _idleTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private DecoderCore? _core;
    private MediaPlayer? Player => _core?.Player;
    private string? _activeCaptureUrl;
    private string? _activeSessionUrl;
    private volatile Capture? _capture;
    private volatile bool _disposed;
    private volatile bool _disabled;
    private int _disposalStarted;
    private long _releaseAfterMs;
    private long _lastPlaybackGateLogMs;
    private int _cacheVersion;
    private readonly object _neighborPrefetchSync = new();
    private CancellationTokenSource? _neighborPrefetch;
    private int _neighborGeneration;
    // Cores whose native stop exceeded NativeStopTimeout. Kept rooted until their background stop finishes,
    // at which point ReclaimStalledCore disposes them and restores stalled budget cleanly.
    private static readonly List<DecoderCore> StalledCores = new();
    private static int _stalledCount;
    private const int MaxStalledCores = 3;
    private static readonly TimeSpan NativeStopTimeout = TimeSpan.FromSeconds(3);

    internal SeekThumbnailService(SourceHttpClient? http = null)
    {
        _http = http ?? new SourceHttpClient();
        _ownsHttp = http is null;
        _lifetimeToken = _lifetime.Token;
        _idleTimer = new Timer(_ => _ = ReleaseWarmDecoderAsync(whenIdle: true), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal static long QuantizeBucketMs(long positionMs, long durationMs)
    {
        var bucketSec = SeekPreviewPlacement.ComputeBucketSeconds(durationMs);
        var lastPreviewMs = Math.Max(0, durationMs - 750);
        var clamped = durationMs > 0 ? Math.Clamp(positionMs, 0, lastPreviewMs) : Math.Max(0, positionMs);
        return (clamped / (bucketSec * 1000L)) * (bucketSec * 1000L);
    }

    internal static bool IsFrameTimestampUsable(long decodedMs, long targetMs, long toleranceMs) =>
        decodedMs >= targetMs - Math.Min(toleranceMs, 500) && decodedMs <= targetMs + MaxFutureFrameMs;

    private static long ToleranceMs(long durationMs) =>
        Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);

    internal bool TryPeekCached(PlaybackRequest request, long positionMs, long durationMs, out SeekThumbnail? frame)
    {
        frame = null;
        if (_disposed || !IsSupported(request) || positionMs < 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        if (TryGetCached(BuildKey(request.Url, bucketMs), out frame) &&
            (IsFrameTimestampUsable(frame!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
             QuantizeBucketMs(frame.TimestampMs, durationMs) == bucketMs)) return true;
        frame = null;
        return false;
    }

    /// <summary>
    /// Tier 1 zero-overhead passive harvesting: copies an already-decoded frame from the main renderer
    /// when playback enters an uncached seek bucket, avoiding any second decoder or network I/O.
    /// </summary>
    internal bool TryIngestPassiveFrame(PlaybackRequest request, long positionMs, long durationMs,
        Func<byte[], int, int, bool> copyBgra)
    {
        if (_disposed || !IsSupported(request) || positionMs < 0 || durationMs <= 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out _)) return false;
        var version = Volatile.Read(ref _cacheVersion);
        var buffer = RentFrameBuffer();
        if (!copyBgra(buffer, Width, Height))
        {
            ReturnFrameBuffer(buffer);
            return false;
        }
        Cache(key, request.Url, new SeekThumbnail(Width, Height, buffer, positionMs), version);
        return true;
    }

    internal bool IsHeavySingleRendition(PlaybackRequest request) =>
        string.IsNullOrWhiteSpace(request.PreviewUrl) &&
        (Math.Max(request.MainVideoHeight, ActiveMainVideoHeight) >= 1440 ||
         request.CurrentStreamBandwidthBps >= 12_000_000);

    internal bool IsLiveDecodeAllowed(PlaybackRequest request, bool userInitiated = false)
    {
        if (_disposed || _disabled || !IsSupported(request)) return false;
        var captureUrl = ResolveCaptureUrl(request);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        if (SuspendRemoteCapture && !isLocal && !userInitiated) return false;
        if (!MainPlaybackActive) return true;
        return !AudioPipelineUnderPressure || !string.IsNullOrWhiteSpace(request.PreviewUrl) || !IsHeavySingleRendition(request);
    }

    // During playback, prewarm only the lightweight playlist. While paused, decode one target-time frame.
    // Never queue background work ahead of a hover already waiting for the decoder.
    internal async Task PrepareAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || _disabled || SuspendRemoteCapture || !IsSupported(request) || durationMs <= 0) return;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        if (!await _gate.WaitAsync(0, cancellation.Token).ConfigureAwait(false)) return;
        try
        {
            if (_disposed || _disabled || SuspendRemoteCapture) return;
            var captureUrl = ResolveCaptureUrl(request);
            if (MainPlaybackActive)
            {
                await ResolveHlsPreviewSegmentAsync(request, captureUrl, ResolveCaptureHeaders(request), positionMs, cancellation.Token).ConfigureAwait(false);
                return;
            }
            if (string.Equals(_activeCaptureUrl, captureUrl, StringComparison.Ordinal) &&
                Player?.State is VLCState.Playing or VLCState.Paused) return;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var version = Volatile.Read(ref _cacheVersion);
            var bucket = QuantizeBucketMs(positionMs, durationMs);
            var tolerance = Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);
            var frame = await CaptureCoreAsync(request, bucket, tolerance, cancellation.Token).ConfigureAwait(false);
            if (frame is not null && !cancellation.IsCancellationRequested)
                Cache(BuildKey(request.Url, bucket), request.Url, frame, version);
        }
        finally
        {
            if (!_disposed)
            {
                _releaseAfterMs = Environment.TickCount64 + (long)IdleReleaseDelay.TotalMilliseconds;
                _idleTimer.Change(IdleReleaseDelay, Timeout.InfiniteTimeSpan);
            }
            _gate.Release();
        }
    }

    internal async Task<SeekThumbnail?> CaptureAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || !IsSupported(request) || positionMs < 0) return null;
        var neighborGeneration = CancelNeighborPrefetch();
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out var cached) &&
            (IsFrameTimestampUsable(cached!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
             QuantizeBucketMs(cached.TimestampMs, durationMs) == bucketMs))
        {
            ScheduleNeighborPrefetch(request, bucketMs, durationMs, neighborGeneration);
            return cached;
        }
        if (_disabled) return null;
        if (!IsLiveDecodeAllowed(request, userInitiated: true))
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastPlaybackGateLogMs);
            if (now - prev >= 30_000 && Interlocked.CompareExchange(ref _lastPlaybackGateLogMs, now, prev) == prev)
                Diagnostics.Log("高负载单路视频：音频压力解除后继续当前悬停帧解码");
            return null;
        }

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        var captureToken = cancellation.Token;
        var completed = false;
        await _gate.WaitAsync(captureToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            if (TryGetCached(key, out cached) &&
                (IsFrameTimestampUsable(cached!.TimestampMs, positionMs, ToleranceMs(durationMs)) ||
                 QuantizeBucketMs(cached.TimestampMs, durationMs) == bucketMs))
            {
                completed = true;
                return cached;
            }
            if (_disabled) return null;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var cacheVersion = Volatile.Read(ref _cacheVersion);
            var frame = await CaptureCoreAsync(request, positionMs, ToleranceMs(durationMs), captureToken).ConfigureAwait(false);
            if (frame is not null && !captureToken.IsCancellationRequested)
            {
                Cache(key, request.Url, frame, cacheVersion);
                completed = true;
            }
            return frame;
        }
        finally
        {
            if (!_disposed)
            {
                _releaseAfterMs = Environment.TickCount64 + (long)IdleReleaseDelay.TotalMilliseconds;
                _idleTimer.Change(IdleReleaseDelay, Timeout.InfiniteTimeSpan);
            }
            _gate.Release();
            if (completed && !captureToken.IsCancellationRequested)
                ScheduleNeighborPrefetch(request, bucketMs, durationMs, neighborGeneration);
        }
    }

    internal void CancelPrefetch() => CancelNeighborPrefetch();

    private int CancelNeighborPrefetch()
    {
        var generation = Interlocked.Increment(ref _neighborGeneration);
        CancellationTokenSource? pending;
        lock (_neighborPrefetchSync)
        {
            pending = _neighborPrefetch;
            _neighborPrefetch = null;
        }
        if (pending is not null)
        {
            try { pending.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return generation;
    }

    private void ScheduleNeighborPrefetch(PlaybackRequest request, long bucketMs, long durationMs, int generation)
    {
        if (_disposed || _disabled || durationMs <= 0 || generation != Volatile.Read(ref _neighborGeneration) ||
            !IsLiveDecodeAllowed(request)) return;
        // Avoid background neighbor downloads on heavy single-rendition online streams during active playback.
        var captureUrl = ResolveCaptureUrl(request);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        if (!isLocal && MainPlaybackActive && IsHeavySingleRendition(request)) return;
        var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        CancellationTokenSource? previous;
        lock (_neighborPrefetchSync)
        {
            if (generation != Volatile.Read(ref _neighborGeneration))
            {
                owner.Dispose();
                return;
            }
            previous = _neighborPrefetch;
            _neighborPrefetch = owner;
        }
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _ = PrefetchNeighborsAsync(request, bucketMs, durationMs, generation, owner);
    }

    private async Task PrefetchNeighborsAsync(PlaybackRequest request, long bucketMs, long durationMs,
        int generation, CancellationTokenSource owner)
    {
        using (owner)
        {
            var entered = false;
            var token = owner.Token;
            try
            {
                await Task.Delay(90, token).ConfigureAwait(false);
                await _gate.WaitAsync(token).ConfigureAwait(false);
                entered = true;
                var stepMs = SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 1000L;
                var toleranceMs = Math.Clamp(stepMs * 350L / 1000L, 600, 1500);
                for (var direction = 1; direction >= -1; direction -= 2)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref _neighborGeneration) || !IsLiveDecodeAllowed(request)) return;
                    var adjacent = bucketMs + direction * stepMs;
                    if (adjacent < 0 || adjacent >= durationMs) continue;
                    adjacent = QuantizeBucketMs(adjacent, durationMs);
                    if (adjacent == bucketMs || TryGetCached(BuildKey(request.Url, adjacent), out _)) continue;
                    var cacheVersion = Volatile.Read(ref _cacheVersion);
                    var frame = await CaptureCoreAsync(request, adjacent, toleranceMs, token).ConfigureAwait(false);
                    if (frame is not null && !token.IsCancellationRequested)
                        Cache(BuildKey(request.Url, adjacent), request.Url, frame, cacheVersion);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Diagnostics.Log("相邻缩略图预取结束: " + ex.GetType().Name); }
            finally
            {
                if (entered) _gate.Release();
                lock (_neighborPrefetchSync)
                    if (ReferenceEquals(_neighborPrefetch, owner)) _neighborPrefetch = null;
            }
        }
    }

    internal (long Bytes, int Count) GetMemoryCacheStats()
    {
        if (_disposed) return default;
        lock (_cacheSync)
        {
            long bytes = 0;
            foreach (var node in _lru) bytes += node.Frame.Bgra.Length;
            return (bytes, _cache.Count);
        }
    }

    internal (long FreedBytes, int ClearedItems) ClearCache()
    {
        if (_disposed) return default;
        long bytes = 0;
        var count = 0;
        lock (_cacheSync)
        {
            _cacheVersion++;
            count = _cache.Count;
            foreach (var node in _lru) bytes += node.Frame.Bgra.Length;
            _cache.Clear();
            _lru.Clear();
        }
        _ = ReleaseWarmDecoderAsync();
        return (bytes, count);
    }

    internal void ReleaseSession(string? url = null)
    {
        if (_disposed) return;
        CancelNeighborPrefetch();
        _previewPlaylist = null;
        lock (_cacheSync)
        {
            _cacheVersion++;
            if (string.IsNullOrEmpty(url))
            {
                _cache.Clear();
                _lru.Clear();
            }
            else
            {
                var node = _lru.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (string.Equals(node.Value.Url, url, StringComparison.Ordinal))
                    {
                        _lru.Remove(node);
                        _cache.Remove(node.Value.Key);
                    }
                    node = next;
                }
            }
        }
        _ = ReleaseWarmDecoderAsync(url);
    }

    private async Task ReleaseWarmDecoderAsync(string? onlyUrl = null, bool whenIdle = false)
    {
        if (_disposed) return;
        try
        {
            // Stop() can wait on native decoder threads, including when the gate is already free.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await _gate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                if (_disposed || _core is null) return;
                if (whenIdle && Environment.TickCount64 < _releaseAfterMs) return;
                if (!string.IsNullOrEmpty(onlyUrl) &&
                    !string.Equals(_activeSessionUrl, onlyUrl, StringComparison.Ordinal) &&
                    !string.Equals(_activeCaptureUrl, onlyUrl, StringComparison.Ordinal)) return;
                await StopActiveMediaAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private static bool IsSupported(PlaybackRequest request) =>
        request.Kind == PlaybackKind.Vod &&
        !request.IsMusic &&
        !request.IsDiscImage &&
        request.Magnet is null &&
        !string.IsNullOrWhiteSpace(request.Url);

    private static string BuildKey(string url, long bucketMs) => $"{url}|{bucketMs}";

    private static string ResolveCaptureUrl(PlaybackRequest request) =>
        !string.IsNullOrWhiteSpace(request.PreviewUrl) ? request.PreviewUrl : request.Url;

    private static readonly Dictionary<string, string> EmptyHeaders = new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> ResolveCaptureHeaders(PlaybackRequest request) =>
        !string.IsNullOrWhiteSpace(request.PreviewUrl) ? (request.PreviewHeaders ?? EmptyHeaders) : request.Headers;

    private async Task<HlsPreviewSegment?> ResolveHlsPreviewSegmentAsync(PlaybackRequest request, string captureUrl,
        IReadOnlyDictionary<string, string> headers, long targetMs, CancellationToken token)
    {
        if (!Uri.TryCreate(captureUrl, UriKind.Absolute, out var playlistUri) || playlistUri.Scheme is not ("http" or "https")) return null;
        var mayBeHls = !string.IsNullOrWhiteSpace(request.PreviewUrl) ||
            HlsManifest.IsPlaylist(captureUrl, null) ||
            request.HlsVodTimelineProvider is not null;
        if (!mayBeHls) return null;
        try
        {
            var preview = _previewPlaylist;
            if (preview is null || !string.Equals(preview.CaptureUrl, captureUrl, StringComparison.Ordinal))
            {
                async Task<HttpPayload?> ReadPlaylistAsync(string url, IReadOnlyDictionary<string, string> requestHeaders)
                {
                    IReadOnlyDictionary<string, string> effectiveHeaders = requestHeaders;
                    if (Uri.TryCreate(url, UriKind.Absolute, out var targetUri) && targetUri.IsLoopback)
                    {
                        var copy = new Dictionary<string, string>(requestHeaders, StringComparer.OrdinalIgnoreCase)
                        {
                            ["User-Agent"] = PreviewUserAgent
                        };
                        effectiveHeaders = copy;
                    }
                    var payload = await _http.GetBytesAsync(url, effectiveHeaders, maxBytes: 1024 * 1024,
                        cancellationToken: token, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromMilliseconds(2000)).ConfigureAwait(false);
                    var text = Encoding.UTF8.GetString(payload.Content);
                    return HlsManifest.IsManifest(text) ? payload : null;
                }
                var payload = await ReadPlaylistAsync(captureUrl, headers).ConfigureAwait(false);
                if (payload is null) return null;
                var text = Encoding.UTF8.GetString(payload.Content);
                if (!HlsManifest.IsMediaPlaylist(text))
                {
                    var selection = HlsManifest.SelectQualities(text, new QualityOption("自动", 0), null);
                    if (selection?.PreviewVariantUri is not { } reference ||
                        !Uri.TryCreate(payload.FinalUri, reference, out var variant) || !MediaRequestHeaders.IsHttpAddress(variant)) return null;
                    payload = await ReadPlaylistAsync(variant.AbsoluteUri,
                        MediaRequestHeaders.ForTarget(headers, playlistUri, variant)).ConfigureAwait(false);
                    if (payload is null) return null;
                    text = Encoding.UTF8.GetString(payload.Content);
                }
                var selected = HlsManifest.FindPreviewSegment(text, payload.FinalUri, targetMs);
                if (selected is null) return null;
                _previewPlaylist = new PreviewPlaylist(captureUrl, text, payload.FinalUri);
                preview = _previewPlaylist;
            }
            return preview is null ? null : HlsManifest.FindPreviewSegment(preview.Text, preview.FinalUri, targetMs);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
            TimeoutException or InvalidDataException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<SeekThumbnail?> CaptureCoreAsync(
        PlaybackRequest request,
        long targetMs,
        long toleranceMs,
        CancellationToken token,
        bool allowWarmRetry = true)
    {
        EnsureCore();
        var core = _core;
        if (core is null) return null;
        var player = core.Player;
        var captureUrl = ResolveCaptureUrl(request);
        IReadOnlyDictionary<string, string> captureHeaders = ResolveCaptureHeaders(request);
        var isLocal = Uri.TryCreate(captureUrl, UriKind.Absolute, out var uri) && uri.IsFile;
        HlsPreviewSegment? segment = null;
        if (!isLocal)
        {
            segment = await ResolveHlsPreviewSegmentAsync(request, captureUrl, captureHeaders, targetMs, token).ConfigureAwait(false);
            if (segment is not null && Uri.TryCreate(segment.Url, UriKind.Absolute, out var segmentUri))
            {
                captureHeaders = MediaRequestHeaders.ForTarget(captureHeaders, uri!, segmentUri);
                captureUrl = segment.Url;
            }
        }
        var reuseWarm = allowWarmRetry && segment is null &&
            string.Equals(_activeCaptureUrl, captureUrl, StringComparison.Ordinal) &&
            core.ActiveMedia is not null &&
            player.State is VLCState.Playing or VLCState.Paused &&
            (isLocal || player.IsSeekable);

        if (!reuseWarm && !await StopActiveMediaAsync().ConfigureAwait(false)) return null;
        if (_core is not { } active) return null;
        core = active;
        player = core.Player;
        var warmTimeoutMs = isLocal ? 2600 : 6500;
        var coldTimeoutMs = isLocal ? 3500 : 9000;
        var mediaEpoch = reuseWarm ? Volatile.Read(ref core.MediaEpoch) : Interlocked.Increment(ref core.MediaEpoch);
        var localTargetMs = Math.Max(0, targetMs - (segment?.StartMs ?? 0));
        Volatile.Write(ref core.TimelineOffsetMs, segment?.StartMs ?? 0);
        if (!reuseWarm) Volatile.Write(ref core.TimeMs, -1);
        var fallbackSegStart = segment is not null && IsFrameTimestampUsable(segment.StartMs, targetMs, toleranceMs) ? segment.StartMs : -1L;
        var capture = new Capture(targetMs, toleranceMs, mediaEpoch, fallbackSegStart);
        _capture = capture;
        var retryColdAfterWarmFailure = false;
        try
        {
            if (reuseWarm)
            {
                Volatile.Write(ref core.TimeMs, -1);
                SetCaptureRate(player, targetMs > 0 ? CatchUpRate : 1f);
                player.Time = targetMs;
                capture.SeekIssued = true;
                // A prior SetPause(true) can still be queued while State says
                // Playing. Always enqueue resume after seek, so that pending
                // pause cannot strand the first hover waiting for a frame.
                player.SetPause(false);
                return await WaitForWarmCaptureAsync(capture, warmTimeoutMs, isLocal ? 1000 : 2200, token).ConfigureAwait(false);
            }

            var media = new Media(core.Vlc, captureUrl, FromType.FromLocation);
            core.ActiveMedia = media;
            media.AddOption(":no-audio");
            media.AddOption(":no-spu");
            media.AddOption(":no-osd");
            media.AddOption(":no-video-title-show");
            var isHlsPlaylist = HlsManifest.IsPlaylist(captureUrl, null) || (segment is null && request.HlsVodTimelineProvider is not null);
            var useHardware = Math.Max(request.MainVideoHeight, ActiveMainVideoHeight) >= 1440 && segment is null &&
                !isHlsPlaylist && !VideoColorCompatibility.IsTenBitColor(request.ColorKind) &&
                (Path.GetExtension(uri?.AbsolutePath) ?? string.Empty).ToLowerInvariant() is not ".ts" and not ".m2ts";
            player.EnableHardwareDecoding = useHardware;
            media.AddOption(useHardware ? ":avcodec-hw=any" : ":avcodec-hw=none");
            // A 288px preview needs one stable light rendition, not ABR ramp-up
            // and repeated decoder/segment switches toward the main video's quality.
            media.AddOption(":adaptive-logic=lowest");
            media.AddOption(":adaptive-maxwidth=480");
            media.AddOption(":adaptive-maxheight=360");
            media.AddOption(":avcodec-threads=2");
            media.AddOption(":avcodec-fast");
            media.AddOption(":avcodec-skiploopfilter=all");
            if (segment is not null && localTargetMs > 500)
                media.AddOption(":rate=" + CatchUpRate.ToString(CultureInfo.InvariantCulture));
            media.AddOption(":swscale-mode=0");
            media.AddOption(":network-caching=450");
            media.AddOption(":file-caching=250");
            var deferSeek = !isLocal && segment is null && localTargetMs > 0 && !isHlsPlaylist;
            if (localTargetMs > 0 && !deferSeek)
                media.AddOption(":start-time=" + (localTargetMs / 1000d).ToString("F3", CultureInfo.InvariantCulture));
            var isLoopback = Uri.TryCreate(captureUrl, UriKind.Absolute, out var playbackUri) && playbackUri.IsLoopback;
            if (isLoopback)
                media.AddOption($":http-user-agent={PreviewUserAgent}");
            foreach (var (key, value) in captureHeaders)
            {
                if (!isLoopback && key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    media.AddOption($":http-referrer={value}");
            }
            _activeCaptureUrl = captureUrl;
            _activeSessionUrl = request.Url;
            player.Media = media;
            capture.SeekIssued = !deferSeek;
            if (!player.Play())
            {
                await StopActiveMediaAsync().ConfigureAwait(false);
                return null;
            }
            player.SetPause(false);
            if (deferSeek)
            {
                var started = Environment.TickCount64;
                while (player.State != VLCState.Playing || !player.IsSeekable)
                {
                    if (player.State is VLCState.Error or VLCState.Ended || Environment.TickCount64 - started >= coldTimeoutMs)
                        throw new TimeoutException("预览输入未能进入可定位状态。");
                    await Task.Delay(15, token).ConfigureAwait(false);
                }
                Volatile.Write(ref core.TimeMs, -1);
                SetCaptureRate(player, CatchUpRate);
                player.Time = targetMs;
                capture.SeekIssued = true;
            }
            else if (segment is null && localTargetMs > 500 && !isLocal)
            {
                // HLS/non-deferred remote inputs may land at the segment/keyframe start several seconds before targetMs;
                // apply catch-up rate once Playing so the decoder crosses into the target window quickly.
                var catchupStarted = Environment.TickCount64;
                while (!capture.Result.Task.IsCompleted && player.State != VLCState.Playing &&
                       player.State is not (VLCState.Error or VLCState.Ended) &&
                       Environment.TickCount64 - catchupStarted < Math.Min(3000, coldTimeoutMs))
                {
                    await Task.Delay(15, token).ConfigureAwait(false);
                }
                if (!capture.Result.Task.IsCompleted && player.State == VLCState.Playing)
                    SetCaptureRate(player, CatchUpRate);
            }
            var remainingMs = Math.Max(1, coldTimeoutMs - Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds);
            return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(_core, core) && player.State is VLCState.Opening or VLCState.Buffering)
                await StopActiveMediaAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"缩略图捕获失败: {ex.GetType().Name} (warm={reuseWarm}, target={targetMs}ms, frames={capture.DecodedFrames}, first={capture.FirstDecodedMs}, last={capture.LastDecodedMs})");
            if (ReferenceEquals(_core, core)) await StopActiveMediaAsync().ConfigureAwait(false);
            if (reuseWarm && allowWarmRetry && !token.IsCancellationRequested && !_disposed && !_disabled)
                retryColdAfterWarmFailure = true;
            else
                return null;
        }
        finally
        {
            _capture = null;
            if (Interlocked.Exchange(ref capture.PendingFallbackPixels, null) is { } leftover) ReturnFrameBuffer(leftover);
            // Display callbacks can precede IsPlaying becoming true. Pausing
            // unconditionally also prevents the warm decoder running unseen.
            if (!retryColdAfterWarmFailure && ReferenceEquals(_core, core))
            {
                SetCaptureRate(player, 1f);
                try { player.SetPause(true); } catch { }
            }
        }

        if (retryColdAfterWarmFailure)
            return await CaptureCoreAsync(request, targetMs, toleranceMs, token, allowWarmRetry: false).ConfigureAwait(false);
        return null;
    }

    private static async Task<SeekThumbnail> WaitForWarmCaptureAsync(Capture capture, int timeoutMs,
        int noFrameTimeoutMs, CancellationToken token)
    {
        var started = Environment.TickCount64;
        while (true)
        {
            var limit = capture.DecodedFrames == 0 ? noFrameTimeoutMs : timeoutMs;
            var remaining = limit - (Environment.TickCount64 - started);
            if (remaining <= 0) throw new TimeoutException("缩略图暖解码器未能及时输出目标帧。");
            var delay = Task.Delay((int)Math.Min(200, remaining), token);
            var completed = await Task.WhenAny(capture.Result.Task, delay).ConfigureAwait(false);
            if (ReferenceEquals(completed, capture.Result.Task))
                return await capture.Result.Task.ConfigureAwait(false);
            await delay.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the active media within a bounded wait. Returns false when the native input thread did not
    /// finish: the stalled core is then detached whole (keeping ActiveMedia alive) and reclaimed automatically
    /// once its background stop completes.
    /// </summary>
    private async Task<bool> StopActiveMediaAsync()
    {
        var core = _core;
        _activeCaptureUrl = null;
        _activeSessionUrl = null;
        if (core is null) return true;
        Volatile.Write(ref core.TimeMs, -1);
        Interlocked.Increment(ref core.MediaEpoch);
        try
        {
            var busy = core.Player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening;
            if (busy)
            {
                var (completed, stopTask) = await StopNativeAsync(core.Player).ConfigureAwait(false);
                if (!completed)
                {
                    DetachCore(core, stopTask);
                    return false;
                }
            }
            var media = core.ActiveMedia;
            core.ActiveMedia = null;
            media?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("缩略图解码器停止: " + ex.GetType().Name);
            var media = core.ActiveMedia;
            core.ActiveMedia = null;
            media?.Dispose();
            return true;
        }
    }

    // libvlc's Stop() joins the input thread. When that thread is stuck in a read that cannot be
    // interrupted the call never returns promptly, so it is isolated on a worker and bounded by a timeout.
    private static async Task<(bool Completed, Task StopTask)> StopNativeAsync(MediaPlayer player)
    {
        var stop = Task.Run(() => { try { player.Stop(); } catch (Exception ex) { Diagnostics.Log("缩略图解码器停止: " + ex.GetType().Name); } });
        var finished = await Task.WhenAny(stop, Task.Delay(NativeStopTimeout)).ConfigureAwait(false);
        if (ReferenceEquals(finished, stop)) return (true, stop);
        Diagnostics.Log($"缩略图解码器停止超过 {NativeStopTimeout.TotalSeconds:0} 秒无响应");
        return (false, stop);
    }

    private void DetachCore(DecoderCore core, Task? pendingStop = null)
    {
        if (!ReferenceEquals(_core, core)) return;
        _core = null;
        lock (StalledCores) StalledCores.Add(core);
        var count = Interlocked.Increment(ref _stalledCount);
        if (count >= MaxStalledCores)
        {
            _disabled = true;
            Diagnostics.Log("缩略图解码器反复无响应，暂时停用进度条预览直至卡死线程恢复");
        }
        if (pendingStop is not null)
        {
            _ = pendingStop.ContinueWith(_ => ReclaimStalledCore(core), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private unsafe void ReclaimStalledCore(DecoderCore core)
    {
        bool removed;
        lock (StalledCores) removed = StalledCores.Remove(core);
        if (!removed) return;
        try
        {
            core.ActiveMedia?.Dispose();
            core.ActiveMedia = null;
            core.Player.Dispose();
            NativeMemory.AlignedFree((void*)core.Frame);
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(core.Vlc);
#pragma warning restore CA1816
        }
        catch (Exception ex)
        {
            Diagnostics.Log("缩略图卡死实例回收异常: " + ex.GetType().Name);
        }
        var remaining = Interlocked.Decrement(ref _stalledCount);
        if (remaining < MaxStalledCores && !_disposed)
            _disabled = false;
    }

    private unsafe void EnsureCore()
    {
        if (_core is not null || _disabled) return;
        PlayerService.EnsureVlcRuntimeInitialized();
        var vlc = new LibVLC("--no-audio", "--no-spu", "--no-osd", "--no-video-title-show", "--no-stats", "--no-lua");
        var player = new MediaPlayer(vlc) { EnableHardwareDecoding = false, Mute = true };
        var core = new DecoderCore(vlc, player, (nint)NativeMemory.AlignedAlloc(FrameBytes, 32));
        core.Lock = (_, planes) => { Marshal.WriteIntPtr(planes, core.Frame); return core.Frame; };
        core.Display = (_, picture) => DisplayFrame(core, picture);
        player.SetVideoFormat("RV32", Width, Height, Pitch);
        player.SetVideoCallbacks(core.Lock, null, core.Display);
        player.TimeChanged += (_, e) =>
        {
            var offset = Volatile.Read(ref core.TimelineOffsetMs);
            if (Volatile.Read(ref core.TimeMs) < 0)
                Diagnostics.Log($"缩略图首个时钟: native={e.Time}ms, offset={offset}ms");
            // Some standalone MPEG-TS segments preserve original stream PTS instead of rebasing to 0.
            // Avoid double-adding TimelineOffsetMs when e.Time is already in absolute timeline coordinates.
            var effectiveMs = offset > 0 && e.Time >= Math.Max(30_000, offset - 30_000) ? e.Time : offset + e.Time;
            Volatile.Write(ref core.TimeMs, effectiveMs);
        };
        player.EncounteredError += (_, _) => FailCapture(core, ended: false);
        player.EndReached += (_, _) => FailCapture(core, ended: true);
        _core = core;
    }

    private void FailCapture(DecoderCore core, bool ended)
    {
        if (!ReferenceEquals(_core, core) || _capture is not { } capture) return;
        if (ended && capture.FallbackSegmentStartMs >= 0 && Interlocked.Exchange(ref capture.PendingFallbackPixels, null) is { } fallbackPixels)
        {
            if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, fallbackPixels, capture.FallbackSegmentStartMs)))
            {
                var elapsedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
                Diagnostics.Log($"缩略图捕获成功(分片首帧): {Width}x{Height}, target={capture.TargetMs}ms, decoded={capture.FallbackSegmentStartMs}ms, elapsed={elapsedMs:0}ms, frames={capture.DecodedFrames}");
                return;
            }
            ReturnFrameBuffer(fallbackPixels);
            return;
        }
        if (Interlocked.Exchange(ref capture.PendingFallbackPixels, null) is { } unused) ReturnFrameBuffer(unused);
        capture.Result.TrySetException(new IOException("无法读取目标时间的视频帧。"));
    }

    private byte[] RentFrameBuffer() => _framePool.TryPop(out var buffer) ? buffer : new byte[FrameBytes];

    private void ReturnFrameBuffer(byte[]? buffer)
    {
        if (buffer is { Length: FrameBytes } && _framePool.Count < 4)
            _framePool.Push(buffer);
    }

    private static void SetCaptureRate(MediaPlayer player, float rate)
    {
        try { player.SetRate(rate); }
        catch (VLCException ex) { Diagnostics.Log("缩略图追赶倍率设置失败: " + ex.Message); }
        catch (ObjectDisposedException) { }
    }

    private unsafe void DisplayFrame(DecoderCore core, nint picture)
    {
        var capture = _capture;
        if (capture is null || !ReferenceEquals(core, _core) || !capture.SeekIssued || capture.Result.Task.IsCompleted || picture == 0) return;
        if (Volatile.Read(ref core.MediaEpoch) != capture.MediaEpoch) return;

        capture.DecodedFrames++;
        var decodedMs = Volatile.Read(ref core.TimeMs);
        if (decodedMs < 0)
        {
            // Short standalone HLS segments can deliver their first frame before TimeChanged fires.
            // Retain the first frame only when the segment's exact timeline start already falls inside the target window.
            if (capture.FallbackSegmentStartMs >= 0 && capture.PendingFallbackPixels is null)
            {
                var stash = RentFrameBuffer();
                Marshal.Copy(picture, stash, 0, stash.Length);
                SetOpaqueAlpha(stash);
                capture.PendingFallbackPixels = stash;
            }
            return;
        }
        if (capture.FirstDecodedMs < 0) capture.FirstDecodedMs = decodedMs;
        capture.LastDecodedMs = decodedMs;

        if (!IsFrameTimestampUsable(decodedMs, capture.TargetMs, capture.ToleranceMs)) return;

        if (Interlocked.Exchange(ref capture.PendingFallbackPixels, null) is { } staleFallback) ReturnFrameBuffer(staleFallback);

        var bytes = RentFrameBuffer();
        Marshal.Copy(picture, bytes, 0, bytes.Length);
        SetOpaqueAlpha(bytes);
        if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, bytes, decodedMs)))
        {
            var elapsedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
            Diagnostics.Log($"缩略图捕获成功: {Width}x{Height}, target={capture.TargetMs}ms, decoded={decodedMs}ms, elapsed={elapsedMs:0}ms, frames={capture.DecodedFrames}, first={capture.FirstDecodedMs}, last={capture.LastDecodedMs}");
        }
        else
        {
            ReturnFrameBuffer(bytes);
        }
    }

    private static void SetOpaqueAlpha(byte[] bgra)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        for (var i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000u;
    }

    private bool TryGetCached(string key, out SeekThumbnail? frame)
    {
        lock (_cacheSync)
        {
            if (!_cache.TryGetValue(key, out var node))
            {
                frame = null;
                return false;
            }
            _lru.Remove(node);
            _lru.AddFirst(node);
            frame = node.Value.Frame;
            return true;
        }
    }

    private void Cache(string key, string url, SeekThumbnail frame, int version)
    {
        lock (_cacheSync)
        {
            if (version != _cacheVersion) return;
            if (_cache.Remove(key, out var existing)) _lru.Remove(existing);
            var node = new LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>((key, url, frame));
            _lru.AddFirst(node);
            _cache[key] = node;
            while (_cache.Count > MaxCacheEntries && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _cache.Remove(last.Value.Key);
            }
        }
    }

    public unsafe void Dispose()
    {
        if (Interlocked.Exchange(ref _disposalStarted, 1) != 0) return;
        _disposed = true;
        CancelNeighborPrefetch();
        _lifetime.Cancel();
        _idleTimer.Dispose();
        if (_ownsHttp) _http.Dispose();
        // A capture parked inside a stalled native call must never keep the application from exiting.
        if (!_gate.Wait(TimeSpan.FromSeconds(2)))
        {
            Diagnostics.Log("缩略图解码器忙，退出时保留其原生实例");
            if (_core is { } busy) DetachCore(busy);
            return;
        }
        try
        {
            var core = _core;
            _core = null;
            _activeCaptureUrl = null;
            _activeSessionUrl = null;
            lock (_cacheSync)
            {
                _cache.Clear();
                _lru.Clear();
            }
            while (_framePool.TryPop(out _)) { }
            if (core is null) return;
            var active = core.Player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening;
            if (active)
            {
                var (completed, stopTask) = StopNativeAsync(core.Player).GetAwaiter().GetResult();
                if (!completed)
                {
                    Diagnostics.Log("缩略图解码器停止超时，退出时保留其原生实例");
                    DetachCore(core, stopTask);
                    return;
                }
            }
            core.ActiveMedia?.Dispose();
            core.ActiveMedia = null;
            core.Player.Dispose();
            NativeMemory.AlignedFree((void*)core.Frame);
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(core.Vlc);
#pragma warning restore CA1816
        }
        finally
        {
            _gate.Release();
            _lifetime.Dispose();
        }
    }
}
