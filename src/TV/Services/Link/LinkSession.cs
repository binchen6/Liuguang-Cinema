using System.Collections.Concurrent;
using System.Text.Json;
using TV.Services.Vod;

namespace TV.Services.Link;

internal enum LinkMedium { Lan, Usb, Bluetooth }

/// <summary>One authenticated connection. Pending operations never cross a reconnect.</summary>
internal sealed class LinkSession(Stream stream, CancellationToken lifetime, LinkMedium medium = LinkMedium.Lan) : IDisposable
{
    internal LinkMedium Medium { get; } = medium;
    internal bool Bluetooth => Medium==LinkMedium.Bluetooth;
    internal bool Usb => Medium==LinkMedium.Usb;
    internal object CatalogStamp { get; } = new();
    // In-process identity only. The pairing secret never leaves SiteLink.
    internal object PairingStamp { get; set; } = new();
    internal CancellationToken Lifetime => _stop.Token;
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private readonly SemaphoreSlim _writer = new(1, 1);
    // Non-media queries keep their own pool; range reads have a dedicated priority pool
    // so cross-site search/aggregation can never starve playback chunks.
    private readonly SemaphoreSlim _capacity = medium==LinkMedium.Bluetooth ? new(3, 3) : new(6, 6);
    private readonly PriorityGate _rangeGate = new(medium==LinkMedium.Bluetooth ? 2 : 4);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _sequence;
    private volatile Dictionary<string, bool> _sites = new(StringComparer.Ordinal);
    private int _sitesVersion;
    internal int SitesVersion => Volatile.Read(ref _sitesVersion);
    private volatile HashSet<string> _playback = new(StringComparer.Ordinal);
    private volatile HashSet<string> _interaction = new(StringComparer.Ordinal);
    private volatile HashSet<string> _browseCards = new(StringComparer.Ordinal);
    private volatile HashSet<string> _mediaRange = new(StringComparer.Ordinal);
    private int _closed;
    internal volatile bool Ready;
    private readonly SemaphoreSlim _syncSignal = new(0, 1);
    private const int LibraryRequest = 1, ProgressRequest = 2;
    private int _syncDemand;
    private sealed record SyncWaiter(long Id, TaskCompletionSource<JsonElement> Reply);
    private volatile SyncWaiter? _syncReply;
    private long _syncId;
    internal LinkSyncGrant SyncGrant { get; private set; }
    internal volatile string SyncStatus = "";

    internal void NegotiateSync(LinkScope scopes, SyncDirection direction, JsonElement auth)
    {
        SyncGrant = LinkSyncGrant.Negotiate(scopes, direction, auth);
        SyncStatus = (scopes, direction, SyncGrant) switch
        {
            (LinkScope.None, _, _) => "在电脑上选择同步内容",
            (_, SyncDirection.None, _) => "请选择同步方向",
            (_, _, { Legacy: true, Direction: SyncDirection.None }) => "手机版本不支持单向同步，请更新手机应用。目录仍可使用。",
            (_, _, { Direction: SyncDirection.None }) => "两端没有共同允许的方向，已暂停同步。请核对两端设置。",
            (_, _, { Scopes: LinkScope.None }) => "请在手机上也开启对应类别",
            _ => LinkSyncGrant.Label(SyncGrant.Direction) + " · 准备同步"
        };
    }

    internal void RequestSync() => SignalSync(LibraryRequest);

    internal void RequestProgress()
    {
        if (SyncGrant is not { History: true }) return;
        if (SyncGrant.Progress) SignalSync(ProgressRequest);
        else if (SyncGrant.Scopes == LinkScope.History) RequestSync();
    }

    private void SignalSync(int demand)
    {
        // Preserve manual requests arriving during a seek burst. Exactly one
        // worker consumes the signal and all flags accumulated until then.
        if (Volatile.Read(ref _closed) != 0) return;
        if (Interlocked.Or(ref _syncDemand, demand) == 0)
        {
            try
            {
                if (Volatile.Read(ref _closed) == 0) _syncSignal.Release();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException) { }
        }
    }

    internal async Task SynchronizeAsync(LinkSync sync, string binding)
    {
        var token = _stop.Token;
        var grant = SyncGrant;
        if (!grant.Enabled) return;
        var label = LinkSyncGrant.Label(grant.Direction);
        var sendRows = grant.Send;
        var requestRows = grant.Receive;
        var previousPending = int.MaxValue;
        var burst = 0;
        var progress = false;
        var resumePages = false;
        var nextSweep = Environment.TickCount64 + 30_000;
        int updatedDesktop = 0, updatedPhone = 0, waiting = 0;
        while (!token.IsCancellationRequested)
        {
            var advance = false;
            try
            {
                var scopes = progress ? LinkScope.History : grant.Scopes;
                var send = progress ? grant.Send : sendRows;
                var receive = progress ? grant.Receive : requestRows;
                if (!progress) SyncStatus = label + " · 正在核对…";
                var rows = !send ? new List<SyncItem>() : progress
                    ? await sync.ProgressSnapshotAsync(binding, token).ConfigureAwait(false)
                    : await sync.SnapshotAsync(scopes, token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(progress ? (Bluetooth ? 20 : 9) : (Bluetooth ? 45 : 25)));
                var id = Interlocked.Increment(ref _syncId);
                var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _syncReply = new(id, reply);
                var clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                object message = progress
                    ? new { kind = "sync", id, scopes = (int)scopes, syncDirection = (int)grant.Direction, clock, skipReplyRows = !receive, rows, progress = true }
                    : grant.Legacy
                        ? new { kind = "sync", id, scopes = (int)scopes, clock, skipReplyRows = !receive, rows }
                        : new { kind = "sync", id, scopes = (int)scopes, syncDirection = (int)grant.Direction, clock, skipReplyRows = !receive, rows };
                await SendAsync(message, timeout.Token).ConfigureAwait(false);
                var frame = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                if (frame.String("error") != "") throw new InvalidDataException("手机同步处理失败，将重新核对。");
                grant.CheckReply(frame, receive, progress);
                var phone = Math.Clamp(frame.GetProperty("applied").GetInt32(), 0, LinkSyncPolicy.Limit);
                var phoneDeferred = Math.Clamp(frame.GetProperty("deferred").GetInt32(), 0, LinkSyncPolicy.Limit);
                var phonePending = frame.TryGetProperty("remaining", out var remaining) && remaining.TryGetInt32(out var n) ? Math.Clamp(n,0,100_000) : 0;
                var phoneExcluded = frame.TryGetProperty("excluded", out var excluded) && excluded.TryGetInt32(out var e) ? Math.Clamp(e,0,100_000) : 0;
                var paged = frame.TryGetProperty("paged", out var flag) && flag.ValueKind == JsonValueKind.True;
                // An outbound-only round can remember delivered digests, never merge a reply.
                var (count, deferred) = await sync.MergeAsync(receive ? scopes : LinkScope.None,
                    rows, frame, token, binding, progress).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!progress)
                {
                    if (send) sync.Delivered(rows);
                    updatedDesktop += count;
                    updatedPhone += phone;
                    waiting += deferred + phoneDeferred;
                    var pending = (grant.Send ? sync.PendingBatch : 0) + phonePending;
                    SyncStatus = $"{label} · {DateTime.Now:HH:mm:ss} 已同步" +
                        (grant.Receive ? $" · 电脑更新 {updatedDesktop} 条" : "") +
                        (grant.Send ? $" · 手机更新 {updatedPhone} 条" : "") +
                        (waiting == 0 ? "" : $" · {waiting} 条等待仓库匹配、网络或容量恢复") +
                        (pending == 0 ? "" : $" · {pending} 条待后续分批核对") +
                        (sync.Excluded + phoneExcluded == 0 ? "" : $" · {sync.Excluded + phoneExcluded} 条不符合安全同步范围");
                    // Older peers report a rotating queue. Only drain bounded, shrinking
                    // sweeps, and stop asking a finished side to repeat its first page.
                    advance = paged && pending > 0 && pending < previousPending && ++burst < 32;
                    previousPending = pending;
                    sendRows = grant.Send && sync.PendingBatch > 0;
                    requestRows = grant.Receive && phonePending > 0;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                SyncStatus = "同步超时，将自动重试";
                Diagnostics.Log("联动同步超时");
            }
            catch (InvalidDataException ex)
            {
                SyncStatus = ex.Message.Contains("范围") ? "同步范围已变化，正在重新协商" : "同步数据需要重新核对";
                Diagnostics.Log($"联动同步校验失败: {ex.Message}");
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                SyncStatus = "同步数据格式异常，将自动重试";
                Diagnostics.Log($"联动同步数据异常: {ex.GetType().Name}");
            }
            catch (IOException ex)
            {
                SyncStatus = "连接中断，恢复后继续同步";
                Diagnostics.Log($"联动同步连接中断: {ex.GetType().Name}");
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                SyncStatus = "暂时无法完成同步，将自动重试";
                Diagnostics.Log($"联动同步失败: {ex.GetType().Name}");
            }
            finally { _syncReply = null; }
            if (resumePages)
            {
                progress = resumePages = false;
                continue;
            }
            if (advance)
            {
                await Task.Delay(Bluetooth ? 500 : 250, token).ConfigureAwait(false);
                if ((Volatile.Read(ref _syncDemand) & ProgressRequest) != 0 && _syncSignal.Wait(0))
                {
                    var demand = Interlocked.Exchange(ref _syncDemand, 0);
                    if ((demand & LibraryRequest) != 0) RequestSync();
                    progress = resumePages = true;
                }
                continue;
            }
            sendRows = grant.Send;
            requestRows = grant.Receive;
            previousPending = int.MaxValue;
            burst = updatedDesktop = updatedPhone = waiting = 0;
            if (!progress) nextSweep = Environment.TickCount64 + 30_000;
            progress = false;
            var wait = (int)Math.Clamp(nextSweep - Environment.TickCount64, 0, 30_000);
            if (await _syncSignal.WaitAsync(wait, token).ConfigureAwait(false))
            {
                await Task.Delay(Bluetooth ? 350 : 180, token).ConfigureAwait(false);
                progress = Interlocked.Exchange(ref _syncDemand, 0) == ProgressRequest &&
                    Environment.TickCount64 < nextSweep;
            }
        }
    }

    internal int Count => _sites.Count;

    internal bool Supports(string digest, bool search) => Ready && !_stop.IsCancellationRequested &&
        _sites.TryGetValue(digest, out var available) && (!search || available);

    internal bool SupportsPlayback(string digest) => Supports(digest,false) && _playback.Contains(digest);
    internal bool SupportsRange(string digest) => !Bluetooth && SupportsPlayback(digest) && _mediaRange.Contains(digest);
    internal bool SupportsInteraction(string digest) => Supports(digest,false) && _interaction.Contains(digest);
    private bool PhoneEntry { get; set; }
    internal bool SupportsPhoneEntry(string digest) => PhoneEntry && SupportsInteraction(digest);
    internal bool SupportsBrowseCards(string digest) => Supports(digest,false) && _browseCards.Contains(digest);

    internal void SetSites(JsonElement frame)
    {
        var list = frame.GetProperty("sites");
        if (list.GetArrayLength() > 4096) throw new InvalidDataException("站点数量超限。");
        var sites = new Dictionary<string, bool>(StringComparer.Ordinal);
        var playback = new HashSet<string>(StringComparer.Ordinal);
        var interaction = new HashSet<string>(StringComparer.Ordinal);
        var browseCards = new HashSet<string>(StringComparer.Ordinal);
        var mediaRange = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            var digest = item.String("hash");
            if (!LinkWire.IsKey(digest) || !sites.TryAdd(digest, item.GetProperty("search").GetBoolean()))
                throw new InvalidDataException("站点标识重复或无效。");
            if (item.TryGetProperty("playback",out var capability) && capability.ValueKind == JsonValueKind.True)
                playback.Add(digest);
            if (item.TryGetProperty("interaction",out var action) && action.ValueKind == JsonValueKind.True)
                interaction.Add(digest);
            if (item.TryGetProperty("browseCards",out var browse) && browse.ValueKind == JsonValueKind.True)
                browseCards.Add(digest);
            if (!Bluetooth && playback.Contains(digest) && item.TryGetProperty("mediaRange",out var range) &&
                range.ValueKind == JsonValueKind.True) mediaRange.Add(digest);
        }
        PhoneEntry = frame.TryGetProperty("phoneEntry",out var local) && local.ValueKind == JsonValueKind.True;
        _interaction = interaction;
        _browseCards = browseCards;
        _mediaRange = mediaRange;
        _playback = playback;
        _sites = sites;
        Interlocked.Increment(ref _sitesVersion);
    }

    private async Task SendAsync(object message, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Never abandon half a frame on a live stream if just one caller leaves the page.
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 24 : 6));
            try { await LinkWire.WriteAsync(stream, message, timeout.Token).ConfigureAwait(false); }
            catch { Dispose(); throw; }
        }
        finally
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                try { _writer.Release(); }
                catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException) { }
            }
        }
    }

    internal async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(48));
            var frame = await LinkWire.ReadAsync(stream, idle.Token).ConfigureAwait(false);
            switch (frame.String("kind"))
            {
                case "syncNow":
                    if (frame.TryGetProperty("progress", out var progress))
                    {
                        if (!SyncGrant.Progress || progress.ValueKind != JsonValueKind.True)
                            throw new InvalidDataException("播放进度同步未获授权。");
                        RequestProgress();
                    }
                    else RequestSync();
                    break;
                case "synced":
                    if (_syncReply is { } waiter && frame.GetProperty("id").GetInt64() == waiter.Id)
                        waiter.Reply.TrySetResult(frame);
                    break;
                case "ping":
                    await SendAsync(new { kind = "pong" }, token).ConfigureAwait(false);
                    break;
                case "result":
                    var id = frame.GetProperty("id").GetInt64();
                    if (_pending.TryGetValue(id, out var pending)) pending.TrySetResult(frame);
                    break;
                default: throw new InvalidDataException("未知联动消息。");
            }
        }
    }

    internal async Task<JsonElement> QueryAsync(string hash, string op, string value, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken token, string? card = null, bool phoneEntry = false,
        bool lowPriority = false, Action? onRangeSent = null)
    {
        bool Available() => Supports(hash, op == "search") &&
            (op != "range" || SupportsRange(hash)) &&
            (op != "play" || SupportsPlayback(hash)) && (op != "action" || SupportsInteraction(hash)) &&
            (op != "folder" && card == null || SupportsBrowseCards(hash)) &&
            (!phoneEntry || op == "action" && SupportsPhoneEntry(hash));
        if (!Available()) throw Unavailable();
        if (op is not ("home" or "category" or "detail" or "search" or "play" or "action" or "folder" or "range") ||
            value.Length > 8192 || value.Any(char.IsControl) || page is <= 0 or > 100000 || filters?.Count > 32 ||
            filters?.Any(pair => pair.Key.Length is 0 or > 128 || pair.Key.Any(char.IsControl) ||
                pair.Value.Length > 2048 || pair.Value.Any(char.IsControl)) == true ||
            card != null && (op != "detail" || page != 1 || filters != null || !LinkEpisode.ValidHandle(card)) ||
            op == "folder" && filters != null ||
            op == "range" && (page != 1 || !LinkRangeMedia.ValidWindow(filters)) ||
            op is "action" or "play" or "folder" or "range" && !LinkEpisode.ValidHandle(value))
            throw new InvalidDataException("联动请求参数超限。");
        if (op == "action" && filters is { Count: > 0 })
        {
            filters = new Dictionary<string,string>(filters,StringComparer.Ordinal);
            if (!LinkForm.CanSend(filters))
                throw Unavailable("表单字段、确认状态或输入内容不适合转发，请在手机核对。内容未发送。");
        }
        if (phoneEntry && (page != 1 || filters is not { Count: 1 } || !LinkForm.CanSend(filters)))
            throw Unavailable("接力只允许发送本次确认，请重新打开本站。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        var rangeOp = op == "range";
        // Queue wait and wire transfer have separate clocks: range requests only start
        // their 24s (LAN/USB/Wi-Fi) / 40s (BT) transfer budget once a gate slot is held.
        if (!rangeOp)
            timeout.CancelAfter(TimeSpan.FromSeconds(phoneEntry ? 130 : Bluetooth ? 40 : 24));
        var id = Interlocked.Increment(ref _sequence);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = false;
        try
        {
            if (rangeOp) await _rangeGate.AcquireAsync(lowPriority, timeout.Token).ConfigureAwait(false);
            else await _capacity.WaitAsync(timeout.Token).ConfigureAwait(false);
            held = true;
            if (rangeOp)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 40 : 24));
                onRangeSent?.Invoke();
            }
            _pending[id] = reply;
            object query = phoneEntry ? new { kind = "query", id, hash, op, value, page, filters, phoneEntry = true }
                : card == null ? new { kind = "query", id, hash, op, value, page, filters }
                : new { kind = "query", id, hash, op, value, page, filters, card };
            await SendAsync(query, timeout.Token).ConfigureAwait(false);
            var response = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (response.String("hash") != hash || !Available()) throw Unavailable();
            if (op == "play" && response.String("error") == "episode-expired")
                throw new SiteUnavailableException("手机上的分集已过期，请重新打开详情。","link-episode-expired");
            if (response.String("error").Length != 0)
                throw Unavailable(ErrorMessage(response.String("error"), op, Bluetooth, SupportsRange(hash)));
            if (!response.TryGetProperty("data",out var payload) || payload.ValueKind != JsonValueKind.Object)
                throw Unavailable("手机未返回有效数据，请重新打开本站。");
            return payload;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (phoneEntry) throw Unavailable("未收到手机接力回执。请在手机核对，本次请求不会自动重发。");
            if (op == "action" && held) throw Unavailable("未收到操作回执，请在手机查看是否已生效，避免重复提交。");
            throw Unavailable(_stop.IsCancellationRequested ? "手机已断开，请恢复连接后重试。" : "手机读取超时，请重试。");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { throw Unavailable(); }
        finally
        {
            if (_pending.TryRemove(id, out _) && !reply.Task.IsCompleted && !_stop.IsCancellationRequested)
                _ = CancelAsync(id);
            if (held && Volatile.Read(ref _closed) == 0)
            {
                if (rangeOp) _rangeGate.Release();
                else
                {
                    try { _capacity.Release(); }
                    catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException) { }
                }
            }
        }
    }

    private sealed class PriorityGate
    {
        private sealed class Waiter
        {
            internal readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal LinkedListNode<Waiter>? Node;
            internal bool Granted;
        }

        private readonly object _sync = new();
        private readonly int _limit;
        private int _held;
        private readonly LinkedList<Waiter> _high = new();
        private readonly LinkedList<Waiter> _low = new();

        internal PriorityGate(int limit) => _limit = limit;

        internal Task AcquireAsync(bool lowPriority, CancellationToken token)
        {
            if (token.IsCancellationRequested) return Task.FromCanceled(token);
            lock (_sync)
            {
                if (_held < _limit && (lowPriority ? _high.Count == 0 && _low.Count == 0 : _high.Count == 0))
                {
                    _held++;
                    return Task.CompletedTask;
                }
                var waiter = new Waiter();
                waiter.Node = (lowPriority ? _low : _high).AddLast(waiter);
                if (token.CanBeCanceled)
                    token.Register(static state =>
                    {
                        var (gate, item) = ((PriorityGate Gate, Waiter Item))state!;
                        gate.Cancel(item);
                    }, (this, waiter));
                return waiter.Completion.Task;
            }
        }

        private void Cancel(Waiter waiter)
        {
            lock (_sync)
            {
                if (waiter.Granted || waiter.Node is null) return;
                waiter.Node.List?.Remove(waiter.Node);
                waiter.Node = null;
            }
            waiter.Completion.TrySetCanceled();
        }

        internal void Release()
        {
            List<Waiter>? granted = null;
            lock (_sync)
            {
                if (_held > 0) _held--;
                while (_held < _limit)
                {
                    var queue = _high.First is not null ? _high : _low.First is not null ? _low : null;
                    if (queue is null) break;
                    var waiter = queue.First!.Value;
                    queue.RemoveFirst();
                    waiter.Node = null;
                    waiter.Granted = true;
                    _held++;
                    (granted ??= []).Add(waiter);
                }
            }
            if (granted is not null)
                foreach (var waiter in granted) waiter.Completion.TrySetResult(true);
        }
    }

    internal static string ErrorMessage(string code, string op = "home", bool bluetooth = false, bool supportsRange = false) => code switch
    {
        "bili-verification" => "请在手机的「站点解析深度联动」中完成 B 站验证，再回来重试。若提示已过期，请重新发起原操作。",
        "bili-local" => "请在手机上打开原站点，核对本站的 B 站授权并完成人工验证后重试。",
        "bili-expired" => "手机上的 B 站登录已失效，请在手机重新登录并核对本站授权后重试。",
        "bili-denied" => "手机当前的 B 站账号没有这项权限，请在手机核对账号和内容权限，或更换可用的线路。",
        "unsupported" => "该站点不支持电脑端的这项操作，请在手机上打开本站完成操作，或换用支持该功能的站点。",
        "site-read-failed" => "手机读取本站内容失败，请在手机上打开本站查看具体提示，检查目录、登录状态或刷新页面。",
        "read-failed" => "手机处理本次请求时出现异常，请在手机上打开本站重试；若持续出现请检查目录组件版本。",
        "not-shared" => "手机尚未允许共享本站，或共享已关闭，请在手机「站点解析深度联动」中开启本站共享。",
        "untrusted" => "手机上的目录组件尚未核对授权或已变更，请先在手机上核对并启用该组件后重试。",
        "changed" => "手机上的站点、组件或账号状态已变化，请刷新当前页面或重新打开本站后重试。",
        "missing-search" => "此组件没有实现搜索，请在手机上使用分类浏览，或换用支持搜索的站点。",
        "empty-search" => "站点搜索没有返回数据，请在手机上重试、调整关键词或更换站点。",
        "missing-player" => "此组件没有实现播放解析，当前分集也没有可用直链，请在手机上检查线路或更换来源。",
        "proxy-only" => "此组件只提供内置代理，没有可供电脑直接播放的地址，请在手机播放或更换支持直链的线路。",
        "empty-player" => "站点播放接口未返回内容，请在手机上检查线路或原站授权状态。",
        "guarded-player" => "站点未返回播放信息，请在手机上核对原站授权后再重试。",
        "dir-pipe-empty" => "手机目录进程未返回内容，请重新打开本站或检查组件版本。",
        "dir-process" => "手机目录组件进程已中断，请稍后重试或检查组件版本。",
        "dir-init-interrupted" => "手机组件初始化时进程中断，已停止自动重试，请在手机上刷新仓库或检查组件版本。",
        "dir-transport" => "手机目录网络会话已结束，请重新打开本站或刷新当前页面。",
        "dir-starting" => "手机站点组件仍在初始化，请稍后刷新本站。",
        "dir-update" => "手机站点组件加载失败，请在手机上检查网络或刷新仓库。",
        "dir-verification" => "手机站点尚未完成验证，请在手机上检查网络后刷新。",
        "dir-provider-dependency" => "手机站点调用的组件缺失，请在手机上刷新仓库或更新组件。",
        "dir-archive" => "手机组件文件不完整，或没有可用的 Android 目录，请在手机上重新核对组件。",
        "dir-native" => "手机目录原生库加载失败，请在手机诊断信息中核对当前组件。",
        "dir-native-abi" => "手机组件原生库与当前手机架构不一致，需要对应 ABI 的组件版本。",
        "dir-native-conflict" => "手机原生库被另一目录加载器占用，请在手机上重新打开本站建立目录会话。",
        "dir-native-version" => "手机组件包含多个无法区分的同名原生库，请在手机上核对组件版本与依赖。",
        "dir-native-missing" => "手机组件未提供所需的原生库，请在手机上核对完整组件及依赖。",
        "dir-native-dependency" => "手机原生库缺少依赖库或符号，请在手机上更新完整组件。",
        "dir-native-jni" => "手机原生库与组件接口不一致，请在手机上核对配套组件版本。",
        "dir-native-namespace" => "手机原生库请求了系统不允许访问的依赖，无法在手机上加载此组件。",
        "dir-native-format" => "手机原生库格式不受当前手机系统支持，需要适配当前系统的组件版本。",
        "dir-storage" => "手机目录需要单独的文件缓存空间，请在手机上允许文件访问权限后重试。",
        "dir-permission" => "手机组件依赖的权限在当前环境不可用，请在手机上检查权限设置或更换站点。",
        "dir-missing" => "手机此版本组件没有匹配的站点入口，请在手机上刷新仓库。",
        "dir-dependency" => "手机目录依赖的类不完整，请在手机上检查或更新组件版本。",
        "dir-contract" => "手机站点接口与当前手机应用版本不匹配，请更新手机应用或目录组件。",
        "dir-network" => "手机站点未返回数据，请检查手机网络或在手机上更换线路后重试。",
        "dir-init" => "手机目录组件初始化失败，请在手机上核对组件版本或切换站点。",
        "dir-parameter" => "手机站点初始化参数不可用，请在手机上刷新仓库后重试。",
        "dir-query" => "手机站点目录读取失败，请在手机重试原操作或更换其他站点。",
        "dir-window" => "站点原生窗口未能打开或已关闭，请保持手机应用在前台后重试。",
        "timeout" => "手机读取超时，请检查站点网络后重试。",
        "network" => "手机访问站点时网络异常，请检查手机网络或稍后重试。",
        "expired" => op == "action" ? "菜单或授权已过期，请重新打开本站。" : "站点或分集已过期，请刷新当前页面。",
        "media" when bluetooth => "这条线路依赖手机取流。请改用数据线或局域网，并在手机为本站允许媒体转发。",
        "media" when !supportsRange => "请在手机「站点解析深度联动」或「片源管理」为本站允许媒体转发，或改选公开线路。",
        "media" => "当前媒体无法按分段文件转发，请在手机播放或更换线路。",
        "interaction" => "请在手机首页点顶部站点名，选同一仓库和站点，完成扫码或确认后回电脑刷新本站。",
        "interaction-permission" => "请在手机「站点解析深度联动」统一允许电脑交互，或在「片源管理」核对本站的「允许电脑交互」。没有该选项时请在手机本站操作。",
        "confirmation" => "此操作需要先勾选确认，不能自动执行。",
        "phone" => "请在手机首页点顶部站点名，选同一仓库和站点，完成账号输入或原生窗口操作。核对结果后回电脑刷新本站，避免重复提交。",
        "large" => "站点单页数据过大，请换一个分类或缩小搜索范围。",
        "permission" => "手机未授予读取权限，请在手机上允许后重试。",
        "debug" => "手机数据线调试未授权或已断开，请核对 USB 调试授权。",
        "bluetooth" => "手机蓝牙未就绪，请重新配对或切换连接方式。",
        "certificate" => "证书校验失败，请重新核对绑定关系。",
        _ => "手机未能完成本次读取，请在手机上打开该站点核对状态后重试。"
    };

    private async Task CancelAsync(long id)
    {
        try { await SendAsync(new { kind = "cancel", id }, _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    internal static SiteUnavailableException Unavailable(string message = "手机未连接或仓库已变化，请确认两端使用同一来源后重试。") =>
        new(message, "android-link-unavailable");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Ready = false;
        _stop.Cancel();
        stream.Dispose();
    }

    internal void ReleaseResources()
    {
        Dispose();
        // Dispose _stop asynchronously after in-flight continuations have stopped touching
        // Lifetime tokens, so the parent lifetime source does not retain child registrations.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                _stop.Dispose();
            }
            catch (ObjectDisposedException) { }
        });
    }
}
