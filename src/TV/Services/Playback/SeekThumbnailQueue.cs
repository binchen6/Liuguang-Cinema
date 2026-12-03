namespace TV.Services.Playback;

// All requests and continuations run on the seek bar's UI context. Let a cold
// decoder finish opening while pointer events replace the next target.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "LoadAsync owns and disposes its cancellation source after the provider returns.")]
internal sealed class SeekThumbnailQueue(Action<SeekThumbnail> display)
{
    internal Func<long, long, CancellationToken, Task<SeekThumbnail?>>? Provider { get; set; }
    internal Func<long, long, SeekThumbnail?>? CachePeek { get; set; }
    private long _target = -1;
    private long _duration;
    private long _displayed = -1;
    private long _displayedDuration;
    private long _retryAfterMs;
    private CancellationTokenSource? _active;

    internal void Request(long position, long duration)
    {
        if (Provider is null || duration <= 0) return;
        var bucket = SeekThumbnailService.QuantizeBucketMs(position, duration);
        if (bucket == _target && duration == _duration &&
            (_active is not null || bucket == _displayed && duration == _displayedDuration || Environment.TickCount64 < _retryAfterMs)) return;
        _target = bucket;
        _duration = duration;
        if (bucket == _displayed && duration == _displayedDuration) return;
        if (CachePeek?.Invoke(bucket, duration) is { } cached)
        {
            display(cached);
            _displayed = bucket;
            _displayedDuration = duration;
            return;
        }
        if (_active is null)
        {
            _active = new CancellationTokenSource();
            _ = LoadAsync(_active);
        }
    }

    private async Task LoadAsync(CancellationTokenSource request)
    {
        using (request)
        {
            try
            {
                var fastRetriedBucket = -1L;
                while (Provider is { } provider && (_target != _displayed || _duration != _displayedDuration))
                {
                    var bucket = _target;
                    var duration = _duration;
                    var attemptStarted = Environment.TickCount64;
                    SeekThumbnail? frame = null;
                    try { frame = await provider(bucket, duration, request.Token); }
                    catch (Exception ex) when (!request.IsCancellationRequested)
                    {
                        Diagnostics.Log($"进度缩略图读取失败: {ex.GetType().Name}");
                    }
                    if (request.IsCancellationRequested) return;
                    if (_target != bucket || _duration != duration) continue;
                    if (frame is not null && (_displayed != bucket || _displayedDuration != duration))
                    {
                        display(frame);
                        _displayed = bucket;
                        _displayedDuration = duration;
                    }
                    else if (frame is null && fastRetriedBucket != bucket &&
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

    internal void Reset()
    {
        var previous = _active;
        _active = null;
        _target = _displayed = -1;
        _duration = _displayedDuration = 0;
        _retryAfterMs = 0;
        previous?.Cancel();
    }
}
