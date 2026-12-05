using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Playback;

internal sealed record SeekThumbnail(int Width, int Height, byte[] Bgra, long TimestampMs = 0);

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
    private const int MaxCacheEntries = 32; // <= ~5.9 MB ceiling
    private static readonly TimeSpan IdleReleaseDelay = TimeSpan.FromMinutes(2);
    internal const string PreviewUserAgent = "LiuguangSeekPreview/1.0";
    internal volatile bool SuspendRemoteCapture;
    // A preview frame costs a second software decoder pass over the same stream. While the main player renders
    // audio that load is what pushes libvlc's output past its flush threshold, so previews stay cache-only.
    internal volatile bool MainPlaybackActive;

    private sealed class Capture(long targetMs, long toleranceMs, bool warm, long previousMs)
    {
        internal long TargetMs { get; } = targetMs;
        internal long ToleranceMs { get; } = toleranceMs;
        internal bool Warm { get; } = warm;
        internal long PreviousMs { get; } = previousMs;
        internal long StartedTick { get; } = Stopwatch.GetTimestamp();
        internal volatile bool SeekIssued;
        internal int FramesNearTarget = warm ? -1 : 0;
        internal int DecodedAfterSeek;
        internal TaskCompletionSource<SeekThumbnail> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One native decoder instance, kept as a unit so that a stalled core can be detached whole:
    // its frame buffer and video callbacks stay alive with it while the service starts a fresh one.
    private sealed class DecoderCore(LibVLC vlc, MediaPlayer player, nint frame)
    {
        internal LibVLC Vlc { get; } = vlc;
        internal MediaPlayer Player { get; } = player;
        internal nint Frame { get; } = frame;
        // Referenced for as long as libvlc may still invoke the video callbacks.
        internal MediaPlayer.LibVLCVideoLockCb? Lock { get; set; }
        internal MediaPlayer.LibVLCVideoDisplayCb? Display { get; set; }
        // Media position reported through TimeChanged. The player must never be queried from a video
        // callback: libvlc_media_player_get_time needs the player lock that Stop() holds while it waits
        // for the video output thread to join, and that thread is the one running the callback.
        internal long TimeMs = -1;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Url, SeekThumbnail Frame)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Url, SeekThumbnail Frame)> _lru = [];
    private readonly Timer _idleTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private DecoderCore? _core;
    private MediaPlayer? Player => _core?.Player;
    private Media? _media;
    private string? _activeUrl;
    private volatile Capture? _capture;
    private volatile bool _disposed;
    private volatile bool _disabled;
    private int _disposalStarted;
    private long _releaseAfterMs;
    private long _lastSuspendLogMs;
    private long _lastPlaybackGateLogMs;
    private int _cacheVersion;
    // Cores whose native stop never returned. They are parked for the remaining process lifetime:
    // their input thread may still be running and calling the video callbacks, so nothing may be freed.
    private static readonly List<DecoderCore> StalledCores = new();
    private static int _stalledCount;
    private const int MaxStalledCores = 3;
    private static readonly TimeSpan NativeStopTimeout = TimeSpan.FromSeconds(3);

    internal SeekThumbnailService()
    {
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

    internal bool TryPeekCached(PlaybackRequest request, long positionMs, long durationMs, out SeekThumbnail? frame)
    {
        frame = null;
        if (_disposed || !IsSupported(request) || positionMs < 0) return false;
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        return TryGetCached(BuildKey(request.Url, bucketMs), out frame);
    }

    // Warm only one nearby frame, after main playback is healthy. Never queue
    // background work ahead of a hover already waiting for the decoder.
    internal async Task PrepareAsync(PlaybackRequest request, long positionMs, long durationMs, CancellationToken token)
    {
        if (_disposed || _disabled || SuspendRemoteCapture || MainPlaybackActive || !IsSupported(request) || durationMs <= 0) return;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        if (!await _gate.WaitAsync(0, cancellation.Token).ConfigureAwait(false)) return;
        try
        {
            if (_disposed || _disabled || SuspendRemoteCapture) return;
            if (string.Equals(_activeUrl, request.Url, StringComparison.Ordinal) &&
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
        var bucketMs = QuantizeBucketMs(positionMs, durationMs);
        var key = BuildKey(request.Url, bucketMs);
        if (TryGetCached(key, out var cached)) return cached;
        if (_disabled) return null;
        if (SuspendRemoteCapture && !(Uri.TryCreate(request.Url, UriKind.Absolute, out var localCheck) && localCheck.IsFile))
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastSuspendLogMs);
            if (now - prev >= 30_000 && Interlocked.CompareExchange(ref _lastSuspendLogMs, now, prev) == prev)
                Diagnostics.Log("缩略图捕获已暂停: 弱网护航中");
            return null;
        }
        if (MainPlaybackActive)
        {
            var now = Environment.TickCount64;
            var prev = Interlocked.Read(ref _lastPlaybackGateLogMs);
            if (now - prev >= 30_000 && Interlocked.CompareExchange(ref _lastPlaybackGateLogMs, now, prev) == prev)
                Diagnostics.Log("播放中仅显示已缓存的预览帧，暂停后可解码新帧");
            return null;
        }

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        var captureToken = cancellation.Token;
        await _gate.WaitAsync(captureToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            if (TryGetCached(key, out cached)) return cached;
            if (_disabled) return null;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var cacheVersion = Volatile.Read(ref _cacheVersion);
            var toleranceMs = Math.Clamp(SeekPreviewPlacement.ComputeBucketSeconds(durationMs) * 350L, 600, 1500);
            var frame = await CaptureCoreAsync(request, bucketMs, toleranceMs, captureToken).ConfigureAwait(false);
            if (frame is not null && !captureToken.IsCancellationRequested) Cache(key, request.Url, frame, cacheVersion);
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
                if (!string.IsNullOrEmpty(onlyUrl) && !string.Equals(_activeUrl, onlyUrl, StringComparison.Ordinal)) return;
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

    private async Task<SeekThumbnail?> CaptureCoreAsync(PlaybackRequest request, long targetMs, long toleranceMs, CancellationToken token)
    {
        EnsureCore();
        var core = _core;
        if (core is null) return null;
        var player = core.Player;
        var reuseWarm = string.Equals(_activeUrl, request.Url, StringComparison.Ordinal) &&
            _media is not null &&
            player.State is VLCState.Playing or VLCState.Paused;

        if (!reuseWarm && !await StopActiveMediaAsync().ConfigureAwait(false)) return null;
        if (_core is not { } active) return null;
        core = active;
        player = core.Player;
        var isLocal = Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && uri.IsFile;
        var warmTimeoutMs = isLocal ? 2600 : 4500;
        var coldTimeoutMs = isLocal ? 3500 : 6500;
        var previousMs = reuseWarm ? player.Time : -1;
        var capture = new Capture(targetMs, toleranceMs, reuseWarm, previousMs);
        _capture = capture;
        try
        {
            if (reuseWarm)
            {
                player.Time = targetMs;
                capture.SeekIssued = true;
                // A prior SetPause(true) can still be queued while State says
                // Playing. Always enqueue resume after seek, so that pending
                // pause cannot strand the first hover waiting for a frame.
                player.SetPause(false);
                return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(warmTimeoutMs), token).ConfigureAwait(false);
            }

            _media = new Media(core.Vlc, request.Url, FromType.FromLocation);
            _media.AddOption(":no-audio");
            _media.AddOption(":no-spu");
            _media.AddOption(":no-video-title-show");
            // A 288px preview needs one stable light rendition, not ABR ramp-up
            // and repeated decoder/segment switches toward the main video's quality.
            _media.AddOption(":adaptive-logic=lowest");
            _media.AddOption(":avcodec-threads=4");
            _media.AddOption(":avcodec-fast");
            _media.AddOption(":avcodec-skiploopfilter=all");
            _media.AddOption(":network-caching=450");
            _media.AddOption(":file-caching=250");
            if (targetMs > 0)
                _media.AddOption(":start-time=" + (targetMs / 1000d).ToString("F3", CultureInfo.InvariantCulture));
            var isLoopback = uri is { IsLoopback: true };
            if (isLoopback)
                _media.AddOption($":http-user-agent={PreviewUserAgent}");
            foreach (var (key, value) in request.Headers)
            {
                if (!isLoopback && key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) _media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                    _media.AddOption($":http-referrer={value}");
            }
            _activeUrl = request.Url;
            player.Media = _media;
            capture.SeekIssued = true;
            if (!player.Play())
            {
                await StopActiveMediaAsync().ConfigureAwait(false);
                return null;
            }
            return await capture.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(coldTimeoutMs), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(_core, core) && player.State is VLCState.Opening or VLCState.Buffering)
                await StopActiveMediaAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"缩略图捕获失败: {ex.GetType().Name}");
            if (ReferenceEquals(_core, core)) await StopActiveMediaAsync().ConfigureAwait(false);
            return null;
        }
        finally
        {
            _capture = null;
            // Display callbacks can precede IsPlaying becoming true. Pausing
            // unconditionally also prevents the warm decoder running unseen.
            if (ReferenceEquals(_core, core)) { try { player.SetPause(true); } catch { } }
        }
    }

    /// <summary>
    /// Stops the active media within a bounded wait. Returns false when the native input thread did not
    /// finish: the stalled core is then detached and the service continues without previews for this call.
    /// </summary>
    private async Task<bool> StopActiveMediaAsync()
    {
        var core = _core;
        var media = _media;
        _media = null;
        _activeUrl = null;
        if (core is null) return true;
        try
        {
            var busy = core.Player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening;
            if (busy && !await StopNativeAsync(core.Player).ConfigureAwait(false))
            {
                DetachCore(core);
                return false;
            }
            media?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("缩略图解码器停止: " + ex.GetType().Name);
            media?.Dispose();
            return true;
        }
    }

    // libvlc's Stop() joins the input thread. When that thread is stuck in a read that cannot be
    // interrupted the call never returns, so it is isolated on a worker and bounded by a timeout.
    private static async Task<bool> StopNativeAsync(MediaPlayer player)
    {
        var stop = Task.Run(() => { try { player.Stop(); } catch (Exception ex) { Diagnostics.Log("缩略图解码器停止: " + ex.GetType().Name); } });
        var finished = await Task.WhenAny(stop, Task.Delay(NativeStopTimeout)).ConfigureAwait(false);
        if (ReferenceEquals(finished, stop)) return true;
        Diagnostics.Log($"缩略图解码器停止超过 {NativeStopTimeout.TotalSeconds:0} 秒无响应");
        return false;
    }

    private void DetachCore(DecoderCore core)
    {
        if (!ReferenceEquals(_core, core)) return;
        _core = null;
        lock (StalledCores) StalledCores.Add(core);
        var count = Interlocked.Increment(ref _stalledCount);
        if (count >= MaxStalledCores)
        {
            _disabled = true;
            Diagnostics.Log("缩略图解码器反复无响应，本次运行已停用进度条预览");
        }
    }

    private unsafe void EnsureCore()
    {
        if (_core is not null || _disabled) return;
        PlayerService.EnsureVlcRuntimeInitialized();
        var vlc = new LibVLC("--no-audio", "--no-spu", "--no-video-title-show", "--no-stats", "--no-lua");
        var player = new MediaPlayer(vlc) { EnableHardwareDecoding = false, Mute = true };
        var core = new DecoderCore(vlc, player, (nint)NativeMemory.AlignedAlloc(FrameBytes, 32));
        core.Lock = (_, planes) => { Marshal.WriteIntPtr(planes, core.Frame); return core.Frame; };
        core.Display = (_, picture) => DisplayFrame(core, picture);
        player.SetVideoFormat("RV32", Width, Height, Pitch);
        player.SetVideoCallbacks(core.Lock, null, core.Display);
        player.TimeChanged += (_, e) => core.TimeMs = e.Time;
        player.EncounteredError += (_, _) => FailCapture(core);
        player.EndReached += (_, _) => FailCapture(core);
        _core = core;
    }

    private void FailCapture(DecoderCore core)
    {
        if (ReferenceEquals(_core, core)) _capture?.Result.TrySetException(new IOException("无法读取目标时间的视频帧。"));
    }

    private void DisplayFrame(DecoderCore core, nint picture)
    {
        var capture = _capture;
        if (capture is null || !ReferenceEquals(core, _core) || !capture.SeekIssued || capture.Result.Task.IsCompleted || picture == 0) return;

        var decodedMs = core.TimeMs;
        if (decodedMs < 0) return;

        var nearTarget = Math.Abs(decodedMs - capture.TargetMs) <= capture.ToleranceMs;
        if (nearTarget)
        {
            if (Interlocked.Increment(ref capture.FramesNearTarget) <= 0) return;
        }
        else
        {
            // Real-world MP4/MKV/HLS streams frequently have 4-10s keyframe intervals; once the decoder
            // has clearly jumped off the previous frame into the target keyframe neighborhood, accept it
            // promptly instead of timing out while waiting at 1x decode pace.
            if (capture.Warm && capture.PreviousMs >= 0)
            {
                var movedFromPrevious = Math.Abs(decodedMs - capture.PreviousMs) >
                    Math.Min(900, Math.Max(250, Math.Abs(capture.TargetMs - capture.PreviousMs) / 2));
                if (!movedFromPrevious) return;
            }
            else if (capture.TargetMs > 1500 && decodedMs < 500)
            {
                return;
            }
            var withinKeyframeWindow = decodedMs <= capture.TargetMs + 1500 && decodedMs >= capture.TargetMs - 10_000;
            if (!withinKeyframeWindow) return;
            var afterSeekFrames = Interlocked.Increment(ref capture.DecodedAfterSeek);
            if (capture.Warm)
            {
                var waitedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
                if (afterSeekFrames < 2 && waitedMs < 450) return;
            }
        }

        var bytes = new byte[FrameBytes];
        Marshal.Copy(picture, bytes, 0, bytes.Length);
        // RV32 reserves this byte as padding. WinUI interprets it as premultiplied alpha.
        for (var alpha = 3; alpha < bytes.Length; alpha += 4) bytes[alpha] = byte.MaxValue;
        if (capture.Result.TrySetResult(new SeekThumbnail(Width, Height, bytes, decodedMs)))
        {
            var elapsedMs = Stopwatch.GetElapsedTime(capture.StartedTick).TotalMilliseconds;
            Diagnostics.Log($"缩略图捕获成功: {Width}x{Height}, target={capture.TargetMs}ms, decoded={decodedMs}ms, elapsed={elapsedMs:0}ms");
        }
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
        _lifetime.Cancel();
        // A capture parked inside a stalled native call must never keep the application from exiting.
        if (!_gate.Wait(TimeSpan.FromSeconds(2)))
        {
            Diagnostics.Log("缩略图解码器忙，退出时保留其原生实例");
            if (_core is { } busy) DetachCore(busy);
            return;
        }
        try
        {
            _idleTimer.Dispose();
            var core = _core;
            _core = null;
            var media = _media;
            _media = null;
            _activeUrl = null;
            lock (_cacheSync)
            {
                _cache.Clear();
                _lru.Clear();
            }
            if (core is null) return;
            var active = core.Player.State is VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening;
            if (active && !StopNativeAsync(core.Player).GetAwaiter().GetResult())
            {
                Diagnostics.Log("缩略图解码器停止超时，退出时保留其原生实例");
                DetachCore(core);
                return;
            }
            media?.Dispose();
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
