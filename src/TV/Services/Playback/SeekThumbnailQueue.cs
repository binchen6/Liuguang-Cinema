namespace TV.Services.Playback;

// All requests and continuations run on the seek bar's UI context. Let a cold
// decoder finish opening while pointer events replace the next target.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "LoadAsync owns and disposes its cancellation source after the provider returns.")]
internal sealed class SeekThumbnailQueue(Action<SeekThumbnail> display, Action? clearDisplay = null)
{
    internal Func<long, long, CancellationToken, Task<SeekThumbnail?>>? Provider { get; set; }
    internal Func<long, long, SeekThumbnail?>? CachePeek { get; set; }
    internal Func<bool>? IsDecodeDeferred { get; set; }
    internal Func<int>? DwellDelayMs { get; set; }
    private long _target = -1;
    private long _duration;
    private long _displayed = -1;
    private long _displayedDuration;
    private long _mediaGeneration;
    private long _displayedGeneration = -1;
    private bool _visualCleared;
    private long _retryAfterMs;
    private CancellationTokenSource? _active;

    internal void Request(long position, long duration)
    {
        if (Provider is null || duration <= 0) return;
        var bucket = SeekThumbnailService.QuantizeBucketMs(position, duration);
        var sameDisplayed = bucket == _displayed && duration == _displayedDuration && _displayedGeneration == _mediaGeneration;
        if (bucket == _target && duration == _duration &&
            (_active is not null || (sameDisplayed && !_visualCleared) || Environment.TickCount64 < _retryAfterMs)) return;
        _target = bucket;
        _duration = duration;
        if (sameDisplayed && !_visualCleared) return;
        if (CachePeek?.Invoke(bucket, duration) is { } cached)
        {
            _visualCleared = false;
            _displayed = bucket;
            _displayedDuration = duration;
            _displayedGeneration = _mediaGeneration;
            display(cached);
            return;
        }
        // Entering an uncached bucket must immediately hide stale pixels from the previous timestamp.
        if (clearDisplay is not null && !_visualCleared)
        {
            _visualCleared = true;
            clearDisplay();
        }
        if (IsDecodeDeferred?.Invoke() == true)
        {
            _retryAfterMs = Environment.TickCount64 + 600;
            return;
        }
        if (_active is null)
        {
            _active = new CancellationTokenSource();
            _ = LoadAsync(_active, _mediaGeneration);
        }
    }

    private async Task LoadAsync(CancellationTokenSource request, long mediaGeneration)
    {
        using (request)
        {
            try
            {
                var fastRetriedBucket = -1L;
                while (Provider is { } provider && mediaGeneration == _mediaGeneration &&
                    (_target != _displayed || _duration != _displayedDuration || _displayedGeneration != mediaGeneration || _visualCleared))
                {
                    var bucket = _target;
                    var duration = _duration;
                    var dwellMs = DwellDelayMs?.Invoke() ?? 0;
                    if (dwellMs > 0)
                    {
                        await Task.Delay(dwellMs, request.Token);
                        if (request.IsCancellationRequested || mediaGeneration != _mediaGeneration) return;
                        if (_target != bucket || _duration != duration) continue;
                    }
                    if (IsDecodeDeferred?.Invoke() == true) break;
                    var attemptStarted = Environment.TickCount64;
                    SeekThumbnail? frame = null;
                    try { frame = await provider(bucket, duration, request.Token); }
                    catch (Exception ex) when (!request.IsCancellationRequested)
                    {
                        Diagnostics.Log($"进度缩略图读取失败: {ex.GetType().Name}");
                    }
                    if (request.IsCancellationRequested || mediaGeneration != _mediaGeneration) return;
                    if (_target != bucket || _duration != duration) continue;
                    if (frame is not null && (_displayed != bucket || _displayedDuration != duration || _displayedGeneration != mediaGeneration || _visualCleared))
                    {
                        _visualCleared = false;
                        _displayed = bucket;
                        _displayedDuration = duration;
                        _displayedGeneration = mediaGeneration;
                        display(frame);
                    }
                    else if (frame is null && IsDecodeDeferred?.Invoke() != true && fastRetriedBucket != bucket &&
                        Environment.TickCount64 - attemptStarted <= 350)
                    {
                        fastRetriedBucket = bucket;
                        continue;
                    }
                    break;
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex) { Diagnostics.Log($"进度缩略图显示失败: {ex.GetType().Name}"); }
            finally
            {
                if (ReferenceEquals(_active, request))
                {
                    _active = null;
                    _retryAfterMs = Environment.TickCount64 + 1500;
                }
            }
        }
    }

    internal void ClearBackoff() => _retryAfterMs = 0;

    internal void InvalidateMedia()
    {
        _mediaGeneration++;
        Reset();
    }

    internal void Reset()
    {
        var previous = _active;
        _active = null;
        _target = _displayed = -1;
        _duration = _displayedDuration = 0;
        _displayedGeneration = -1;
        _visualCleared = false;
        _retryAfterMs = 0;
        previous?.Cancel();
    }
}
