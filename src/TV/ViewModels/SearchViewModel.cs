using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using TV.Services.Vod.Native;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Http;
using TV.Services.Playback;
using TV.Services.Vod;

namespace TV.ViewModels;

public sealed partial class SearchScope(string name, SourceSite? site = null) : ObservableObject
{
    public string Name { get; private set; } = name;
    public SourceSite? Site { get; private set; } = site;
    [ObservableProperty] private SearchGroup? _group;

    internal void UpdateSite(SourceSite site)
    {
        Site = site;
        OnPropertyChanged(nameof(Site));
        if (!string.Equals(Name, site.Name, StringComparison.Ordinal))
        {
            Name = site.Name;
            OnPropertyChanged(nameof(Name));
        }
    }
}
internal enum SiteSearchState { Queued, Searching, Finished, Failed, Paused }

public sealed partial class SearchGroup(SourceSite site) : ObservableObject
{
    internal SourceSite Site { get; } = site;
    internal bool MayBroaden { get; set; }
    internal bool Expanded { get; set; }
    internal int Page { get; set; }
    internal bool HasMore { get; set; }
    internal string MatchedQuery { get; set; } = "";
    internal IReadOnlyList<VodCardViewModel> Hits { get; set; } = [];
    internal SiteSearchState State { get; set; }
    internal bool IsPending => State is SiteSearchState.Queued or SiteSearchState.Searching;
    public string Name => Site.Name;
    internal SiteVerificationRequiredException? PendingVerification { get; set; }
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canVerify;
    [ObservableProperty] private string _status = "等待搜索";

}

public sealed partial class SearchViewModel(AppServices services, Action<VodCardViewModel> open) : ObservableObject, IDisposable
{
    private sealed class SearchRun(CancellationTokenSource cancellation, SemaphoreSlim requests)
    {
        public SearchRelevance? Relevance { get; set; }
        private int _disposed;
        private int _active;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public SemaphoreSlim Requests { get; } = requests;

        public bool TryEnter()
        {
            while (true)
            {
                var current = Volatile.Read(ref _active);
                if (current < 0) return false;
                if (Interlocked.CompareExchange(ref _active, current + 1, current) == current) return true;
            }
        }

        public void Exit()
        {
            if (Interlocked.Decrement(ref _active) == 0 && Volatile.Read(ref _disposed) != 0)
                DisposeCore();
        }

        public void CancelAndRelease()
        {
            try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Interlocked.CompareExchange(ref _active, -1, 0) == 0)
                DisposeCore();
        }

        private void DisposeCore()
        {
            try { Cancellation.Dispose(); } catch (ObjectDisposedException) { }
            try { Requests.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
    private sealed class BatchRowsCollection : ObservableCollection<VodCardViewModel>
    {
        internal void ReplaceAll(List<VodCardViewModel> next)
        {
            if (Count == next.Count && Items.SequenceEqual(next)) return;
            var keep = new HashSet<VodCardViewModel>(next);
            foreach (var old in Items) if (!keep.Contains(old)) old.SearchSourceCount = 1;
            Items.Clear();
            foreach (var item in next) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private sealed record CachedSuggestions(string[] Titles, DateTimeOffset ExpiresAt);
    private readonly record struct WorkKey(string Name, string Year, string Type, string Area);
    private SearchRun? _run;
    private Task? _readHistory;
    private readonly List<SearchGroup> _groups = [];
    private readonly Dictionary<WorkKey, List<List<VodCardViewModel>>> _visibleWorks = [];
    private readonly Dictionary<VodCardViewModel, WorkKey?> _workKeys = [];
    private readonly Dictionary<SearchGroup, ILookup<string, VodCardViewModel>> _byTitle = [];
    private readonly Dictionary<string, CachedSuggestions> _suggestCache = new(StringComparer.CurrentCultureIgnoreCase);
    private readonly List<string> _sessionTitles = [];
    private readonly HashSet<string> _sessionTitleSet = new(StringComparer.CurrentCultureIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _slowSuggestSites = new(StringComparer.Ordinal);
    private readonly SearchScope _all = new("全部站点");
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private bool _configSubscribed;
    private ConfigDocument? _scopeConfig;
    private object? LinkStamp => services.SiteLink.CurrentSession is { Ready: true } session ? session.CatalogStamp : null;
    private object? _scopeLink;
    private string _scopePeer = "";
    private HashSet<SourceSite> _linkedSites = [];
    private int _scopeRevision;
    private CancellationTokenSource? _scopeScanCts;
    private int _scopeScanGeneration;
    private string _scopeSemanticKey = string.Empty;
    private bool _disposed;
    private CancellationTokenSource? _rowFlushCts;
    private bool _rowsDirty;
    internal event EventHandler? ScopesChanged;
    private int _maximumRequests = Services.Vod.SourceRecoveryService.DefaultSearchConcurrency;

    public ObservableCollection<VodCardViewModel> Rows { get; } = new BatchRowsCollection();
    public ObservableCollection<string> RecentSearches { get; } = [];
    public ObservableCollection<SearchScope> Scopes { get; } = [];
    public IReadOnlyList<string> Types { get; } = ["全部", "电影", "电视剧", "动漫", "综艺"];
    internal Func<IEnumerable<string>>? SuggestionCatalog { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    private string _query = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ResultsHeading))] private string _submittedQuery = string.Empty;
    [ObservableProperty] private bool _showsHistory = true;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _hasHistory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ResultsHeading))] private string _status = string.Empty;
    [ObservableProperty] private SearchScope? _scope;
    [ObservableProperty] private string _selectedType = "全部";
    [ObservableProperty] private string _year = string.Empty;
    [ObservableProperty] private int _sortIndex;
    public string ResultsHeading => $"{SubmittedQuery} · {Status}";

    public async Task PrepareAsync()
    {
        if (!_configSubscribed)
        {
            _configSubscribed = true;
            services.Config.Changed += OnConfigChanged;
            services.SiteLink.Changed += OnSiteLinkChanged;
        }
        if (services.Config.Current is { } config) SetScopes(config);
        await (_readHistory ??= ReadHistoryAsync());
        try
        {
            if (int.TryParse(await services.Database.GetSettingAsync("search.concurrency"), out var limit))
                _maximumRequests = Math.Clamp(limit, 1, 36);
        }
        catch (Exception ex) { Diagnostics.Log($"读取搜索并发设置失败: {ex.GetType().Name}"); }
    }

    private void OnSiteLinkChanged()
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_configSubscribed || ReferenceEquals(_scopeLink,LinkStamp) ||
                services.Config.Current is not { } config) return;
            SetScopes(config,linkChanged:true);
        });
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_configSubscribed && services.Config.Current is { } config) SetScopes(config);
        });
    }

    private bool CanSubmit() => !string.IsNullOrWhiteSpace(Query);

    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        var keyword = Query.Trim();
        if (keyword.Length == 0) return;

        CancelPending();
        foreach (var choice in Scopes) choice.Group = null;
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _maximumRequests = int.TryParse(services.Database.TryGetCachedSetting("search.concurrency"),out var limit)
            ? Math.Clamp(limit, 1, 36) : Services.Vod.SourceRecoveryService.DefaultSearchConcurrency;
        var run = new SearchRun(cancellation, new SemaphoreSlim(_maximumRequests, _maximumRequests))
            { Relevance = new SearchRelevance(keyword) };
        _run = run;
        _groups.Clear();
        _workKeys.Clear();
        _byTitle.Clear();
        ClearRows();
        SubmittedQuery = keyword;
        ShowsHistory = false;
        IsSearching = true;
        Status = "正在准备站点…";
        _ = RememberAsync(keyword);
        try
        {
            var config = services.Config.Current ?? await services.Config.LoadAsync(false, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(services.Config.Current, config))
            {
                CancelPending();
                ShowsHistory = true;
                return;
            }
            await SetScopesNowAsync(config, false, token);
            token.ThrowIfCancellationRequested();
            var explicitScope = Scope?.Site;
            var candidateChoices = Scopes.Where(choice => choice.Site is not null)
                .OrderByDescending(choice => explicitScope is not null && choice.Site == explicitScope)
                .ThenBy(choice => Services.Vod.SourceRecoveryService.ComputeSitePriority(choice.Site!));
            _groups.AddRange(candidateChoices.Select(choice => new SearchGroup(choice.Site!)));
            if (_groups.Count == 0)
            {
                Status = "暂无可搜索站点";
                return;
            }
            if (run.Relevance.Alternate() != null)
            {
                foreach (var group in _groups.Where(g => g.Site.Tool == SourceTool.None &&
                    !BilibiliVodProvider.Supports(g.Site) && !g.Site.Api.Contains("douban",StringComparison.OrdinalIgnoreCase)).Take(8))
                    group.MayBroaden = true;
            }
            var scopeBySite = Scopes.Where(c => c.Site is not null).ToDictionary(c => c.Site!);
            foreach (var group in _groups)
                if (scopeBySite.TryGetValue(group.Site, out var scope)) scope.Group = group;
            UpdateProgress();
            await Task.WhenAll(_groups.Select(group => SearchSiteAsync(group, run, token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Diagnostics.Log($"搜索准备失败: {ex.GetType().Name}");
                Status = "载入站点失败，请重试";
            }
        }
        finally { if (_run == run && _groups.Count == 0) IsSearching = false; }
    }

    internal void CancelPending()
    {
        CancelPage();
        var run = _run;
        _run = null;
        if (run is null) return;
        run.CancelAndRelease();
        foreach (var group in _groups.Where(group => group.IsPending))
        {
            group.State = SiteSearchState.Paused;
            group.Status = "已暂停";
            group.CanRetry = true;
        }
        IsSearching = false;
        if (_groups.Count > 0) UpdateProgress();
    }

    public void Dispose()
    {
        _disposed = true;
        if (_configSubscribed)
        {
            _configSubscribed = false;
            services.Config.Changed -= OnConfigChanged;
            services.SiteLink.Changed -= OnSiteLinkChanged;
        }
        try { _scopeScanCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _rowFlushCts?.Cancel(); } catch (ObjectDisposedException) { }
        CancelPending();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RetryAsync(SearchGroup group)
    {
        if ((!group.CanRetry && !group.CanVerify) || !_groups.Contains(group)) return;
        var run = _run ??= new SearchRun(new CancellationTokenSource(), new SemaphoreSlim(_maximumRequests, _maximumRequests));
        await SearchSiteAsync(group, run, run.Cancellation.Token);
    }

    private async Task SearchSiteAsync(SearchGroup group, SearchRun run, CancellationToken token)
    {
        if (!run.TryEnter()) return;
        try
        {
            var query = SubmittedQuery;
            group.CanRetry = false;
            group.CanVerify = false;
            group.PendingVerification = null;
            group.HasMore = false;
            group.State = SiteSearchState.Queued;
            group.Status = "等待搜索";
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                CmsResponse response;
                bool expanded;
                int revision;
                object? session;
                SearchRelevance matcher;
                await run.Requests.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    group.State = SiteSearchState.Searching;
                    group.Status = "正在搜索";
                    IsSearching = true;
                    session = services.Vod.PhoneSession(group.Site,search:true);
                    var budget = TimeSpan.FromSeconds(session == null ? Math.Clamp(group.Site.Timeout, 5, 35) :
                        services.SiteLink.CurrentSession?.Bluetooth == true ? 41 : 25);
                    deadline.CancelAfter(budget);
                    revision = services.Vod.CatalogRevision(group.Site);
                    matcher = run.Relevance ??= new SearchRelevance(query);
                    (response,expanded) = await SearchAttempts.RunAsync(query, group.MayBroaden ? matcher.Alternate() : null,
                        (word,stop) => services.Vod.SearchAsync(group.Site, word, 1, stop), budget,deadline.Token,token);
                }
                finally { run.Requests.Release(); }
                token.ThrowIfCancellationRequested();
                // Keep title folding, scoring and duplicate checks away from WinUI and outside the network semaphore.
                var items = await Task.Run(() => response.List.Where(item => !string.IsNullOrWhiteSpace(item.Id) &&
                        !string.IsNullOrWhiteSpace(item.Name) &&
                        !Services.Spider.SpiderVodClient.IsLoadingPlaceholderItem(item))
            .DistinctBy(item => item.BrowseKey, StringComparer.Ordinal).Take(80)
                    .Select(item =>
                    {
                        token.ThrowIfCancellationRequested();
                        return (Item: item, Score: matcher.Score(item), Key: GetWorkKey(item));
                    }).Where(hit => !expanded || hit.Score >= 515)
                    .ToArray(), token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(run, _run) || !_groups.Contains(group) ||
                    revision != services.Vod.CatalogRevision(group.Site) ||
                    !ReferenceEquals(session,services.Vod.PhoneSession(group.Site,search:true)) ||
                    response.FromLinkedDevice != (session != null) || session != null &&
                    items.Any(hit => !ReferenceEquals(hit.Item.LinkedCatalogSession,session)))
                {
                    if (ReferenceEquals(run, _run) && _groups.Contains(group))
                    {
                        group.State = SiteSearchState.Paused;
                        group.Status = "站点已更新，请重试";
                        group.CanRetry = true;
                    }
                    return;
                }
                foreach (var previous in group.Hits) _workKeys.Remove(previous);
                var loaded = Environment.TickCount64;
                group.Hits = items.Select(hit => new VodCardViewModel(hit.Item, services)
                {
                    SearchScore = hit.Score, SourceRevision = revision, SearchLoadedAt = loaded
                }).ToArray();
                for (var i = 0; i < items.Length; i++) _workKeys[group.Hits[i]] = items[i].Key;
                _byTitle[group] = group.Hits.ToLookup(hit => _workKeys[hit]?.Name ?? string.Empty, StringComparer.Ordinal);
                HarvestSessionTitles(group.Hits.Where(hit => !hit.Item.LinkedTemporary).Take(20).Select(hit => hit.Item.Name));
                group.Expanded = expanded;
                group.State = SiteSearchState.Finished;
                group.Page = 1;
                group.MatchedQuery = expanded ? matcher.Alternate() ?? query : query;
                group.HasMore = SearchAttempts.HasNext(response, 1, items.Length);
                UpdateGroupStatus(group);
                RequestRowsFlush();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
            catch (SiteVerificationRequiredException ex)
            {
                if (token.IsCancellationRequested) return;
                group.State = SiteSearchState.Failed;
                group.PendingVerification = ex;
                group.CanVerify = true;
                group.CanRetry = false;
                group.Status = ex.Kind switch
                {
                    SiteVerificationKind.ImageCaptcha => "需要验证码",
                    SiteVerificationKind.BilibiliLogin => "需要登录 B 站",
                    _ => "需要安全验证"
                };
                Diagnostics.Log($"站点搜索需要验证 ({group.Site.Key}): {ex.Kind}");
            }
            catch (Services.Vod.SiteUnavailableException ex)
            {
                if (token.IsCancellationRequested) return;
                if (ex.Reason is "android-native-library" or "arm-so-protected" or "encrypted-native-ext"
                    or "remote-dex-loader" or "native-crypto-unverified")
                    services.SourceRecovery.MarkUnsupportedNativeSite(group.Site);
                group.State = SiteSearchState.Failed;
                group.Status = ex.Cause;
                group.CanRetry = !ex.IsPermanent;
                Diagnostics.Log($"站点搜索尚不可用 ({group.Site.Key}): {ex.Reason}");
            }
            catch (NotSupportedException ex)
            {
                if (token.IsCancellationRequested) return;
                group.State = SiteSearchState.Failed;
                group.Status = "此站点当前不支持该搜索方式";
                group.CanRetry = true;
                Diagnostics.Log($"站点搜索不支持 ({group.Site.Key}): {ex.GetType().Name}");
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                group.State = SiteSearchState.Failed;
                group.Status = ex switch
                {
                    OperationCanceledException or TimeoutException => "搜索超时",
                    HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "站点接口变更（404）",
                    HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "站点拒绝访问（403）",
                    HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed } => "站点拒绝请求（412）",
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "站点请求过多（429）",
                    HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => "站点服务暂不可用",
                    InvalidDataException { Message: "站点搜索需要验证码。" } => "站点需要验证码",
                    InvalidDataException { Message: "站点响应为空。" } => "站点响应为空",
                    InvalidDataException { Message: "站点响应格式无法识别。" } or System.Text.Json.JsonException => "站点响应格式异常",
                    _ => "搜索失败"
                };
                group.CanRetry = true;
                Diagnostics.Log($"站点搜索失败 ({group.Site.Key} / {group.Site.Api}): {ex.GetType().Name} - {ex.Message}");
            }
            finally { if (_run == run) UpdateProgress(); }
        }
        finally { run.Exit(); }
    }

    private void SetScopes(ConfigDocument config, bool linkChanged = false)
    {
        try { _scopeScanCts?.Cancel(); } catch (ObjectDisposedException) { }
        var cts = new CancellationTokenSource();
        _scopeScanCts = cts;
        _ = SetScopesNowAsync(config, linkChanged, cts.Token);
    }

    private async Task SetScopesNowAsync(ConfigDocument config, bool linkChanged, CancellationToken token)
    {
        var generation = Interlocked.Increment(ref _scopeScanGeneration);
        var stamp = LinkStamp;
        var binding = services.SiteLink.Paired ? services.SiteLink.CertificateId : "";
        var snapshot = config.Sites.ToArray();
        var router = services.Vod;
        var recovery = services.SourceRecovery;
        try
        {
            var (linked, available) = await Task.Run(() =>
            {
                var linkedSet = snapshot.Where(site => router.UsePhone(site)).ToHashSet();
                var found = snapshot.Where(site => router.CanSearch(site))
                    .Where(site => !recovery.IsUnsupportedNativeSite(site))
                    .OrderBy(Services.Vod.SourceRecoveryService.ComputeSitePriority)
                    .ToArray();
                return (linkedSet, found);
            }, token);
            if (token.IsCancellationRequested || _disposed || generation != Volatile.Read(ref _scopeScanGeneration) ||
                !ReferenceEquals(stamp, LinkStamp) || !ReferenceEquals(services.Config.Current, config)) return;
            ApplyScannedScopes(config, available, linked, linkChanged, stamp, binding);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_disposed) Diagnostics.Log($"搜索范围更新失败: {ex.GetType().Name}"); }
    }

    private bool SyncScopesCollection(List<SearchScope> desired)
    {
        var changed = false;
        for (var i = Scopes.Count - 1; i >= 0; i--)
        {
            if (desired.Contains(Scopes[i])) continue;
            Scopes.RemoveAt(i);
            changed = true;
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Scopes.Count && ReferenceEquals(Scopes[i], desired[i])) continue;
            var existing = Scopes.IndexOf(desired[i]);
            if (existing >= 0) Scopes.Move(existing, i);
            else Scopes.Insert(i, desired[i]);
            changed = true;
        }
        return changed;
    }

    internal static bool ScopeMatchesSite(SourceSite? scopeSite, SourceSite groupSite) =>
        scopeSite is null || string.Equals(scopeSite.Key, groupSite.Key, StringComparison.Ordinal);

    private static string ScopeSemanticKey(IEnumerable<SourceSite> available, HashSet<SourceSite> linked)
    {
        static string RawJson(System.Text.Json.JsonElement el) =>
            el.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null ? "" : el.GetRawText();
        return string.Join("\n", available.Select(site => string.Join("|",
            site.Key, site.Name, site.Type, site.Api, site.DesktopApi ?? "", site.Jar, site.EffectiveJar, site.PlayUrl,
            site.Searchable, site.QuickSearch, site.Filterable, site.Timeout, RawJson(site.Ext), RawJson(site.Header),
            Services.Vod.SourceRecoveryService.ComputeSitePriority(site), linked.Contains(site) ? 1 : 0)));
    }

    private void ApplyScannedScopes(ConfigDocument config, SourceSite[] available, HashSet<SourceSite> linked,
        bool linkChanged, object? stamp, string binding)
    {
        var semanticKey = ScopeSemanticKey(available, linked);
        var routeChanged = !ReferenceEquals(stamp,_scopeLink) && (linked.Count > 0 || _linkedSites.Count > 0);
        var samePeer = binding.Length > 0 && _scopePeer == binding;
        var sameConfig = ReferenceEquals(config,_scopeConfig);
        var selectedKey = Scope?.Site?.Key;

        if (semanticKey == _scopeSemanticKey && ReferenceEquals(stamp, _scopeLink) && _scopeConfig is not null)
        {
            _scopeConfig = config;
            _scopePeer = binding;
            return;
        }

        var existingBySite = new Dictionary<string, SearchScope>(StringComparer.Ordinal);
        foreach (var entry in Scopes)
            if (entry.Site is { } site && !existingBySite.ContainsKey(site.Key)) existingBySite[site.Key] = entry;

        if (!linkChanged && _scopeConfig is not null && (samePeer || binding.Length == 0))
        {
            // Repository document replaced, but scope membership is unchanged for surviving keys:
            // keep in-flight searches, keywords and completed results intact.
            var availableKeys = available.Select(site => site.Key).ToHashSet(StringComparer.Ordinal);
            var removed = _groups.Where(group => !availableKeys.Contains(group.Site.Key)).ToArray();
            foreach (var group in removed)
            {
                _groups.Remove(group);
                _byTitle.Remove(group);
                foreach (var hit in group.Hits) _workKeys.Remove(hit);
            }
            var desired = new List<SearchScope> { _all };
            foreach (var site in available)
            {
                if (existingBySite.TryGetValue(site.Key, out var scope))
                {
                    scope.UpdateSite(site);
                    desired.Add(scope);
                }
                else desired.Add(new SearchScope(site.Name, site));
            }
            var scopesChanged = SyncScopesCollection(desired);
            _scopePeer = binding;
            _scopeLink = stamp;
            _linkedSites = linked;
            _scopeSemanticKey = semanticKey;
            _scopeConfig = config;
            // Scope instance was reused above for surviving keys, so Scope never resets to _all
            // and OnScopeChanged does not cancel paging.
            if (Scope is null || !Scopes.Contains(Scope))
                Scope = selectedKey is not null
                    ? Scopes.FirstOrDefault(entry => string.Equals(entry.Site?.Key, selectedKey, StringComparison.Ordinal)) ?? _all
                    : _all;
            if (removed.Length > 0) FlushRowsNow();
            else UpdateProgress();
            if (scopesChanged) ScopesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // A new session may advertise exactly the same keys. Keep completed
        // desktop results, discard session-bound cards and cancel the old run.
        var resume = linkChanged && samePeer && sameConfig && routeChanged && _run != null && !ShowsHistory &&
            SubmittedQuery.Length != 0 && Query.Trim() == SubmittedQuery;
        var retained = _groups.Where(group => resume && group.State == SiteSearchState.Finished &&
                !_linkedSites.Contains(group.Site) && !linked.Contains(group.Site) &&
                group.Hits.All(hit => hit.SourceRevision == services.Vod.CatalogRevision(group.Site)))
            .ToDictionary(group => group.Site);
        _linkedSites = linked;
        if (_scopeConfig is not null || _run != null)
        {
            CancelPending();
            _groups.Clear();
            _byTitle.Clear();
            _workKeys.Clear();
            ClearRows();
            if (!resume)
            {
                ShowsHistory = true;
                SubmittedQuery = Status = string.Empty;
            }
            _suggestCache.Clear();
            _slowSuggestSites.Clear();
            _sessionTitles.Clear();
            _sessionTitleSet.Clear();
        }
        _scopeRevision++;
        _scopePeer = binding;
        _scopeLink = stamp;
        _scopeSemanticKey = semanticKey;
        _scopeConfig = config;
        var rebuilt = new List<SearchScope> { _all };
        foreach (var site in available)
        {
            if (existingBySite.TryGetValue(site.Key, out var scope))
            {
                scope.UpdateSite(site);
                rebuilt.Add(scope);
            }
            else rebuilt.Add(new SearchScope(site.Name, site));
        }
        SyncScopesCollection(rebuilt);
        foreach (var entry in Scopes) entry.Group = null;
        Scope = selectedKey is not null
            ? Scopes.FirstOrDefault(entry => string.Equals(entry.Site?.Key, selectedKey, StringComparison.Ordinal)) ?? _all
            : _all;
        if (resume)
        {
            var run = new SearchRun(new CancellationTokenSource(),new SemaphoreSlim(_maximumRequests,_maximumRequests))
                { Relevance = new SearchRelevance(SubmittedQuery) };
            _run = run;
            foreach (var choice in Scopes.Where(entry => entry.Site != null).OrderByDescending(entry => entry == Scope))
            {
                var site = choice.Site!;
                var group = retained.GetValueOrDefault(site) ?? new SearchGroup(site);
                choice.Group = group;
                _groups.Add(group);
                if (group.State != SiteSearchState.Finished) continue;
                foreach (var hit in group.Hits) _workKeys[hit] = GetWorkKey(hit.Item);
                _byTitle[group] = group.Hits.ToLookup(hit => _workKeys[hit]?.Name ?? string.Empty,StringComparer.Ordinal);
                HarvestSessionTitles(group.Hits.Where(hit => !hit.Item.LinkedTemporary).Take(20).Select(hit => hit.Item.Name));
            }
            FlushRowsNow();
            if (_groups.Count == 0) Status = "暂无可搜索站点";
            foreach (var group in _groups.Where(group => group.IsPending).ToArray())
                _ = SearchSiteAsync(group,run,run.Cancellation.Token);
        }
        ScopesChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenResult(VodCardViewModel card)
    {
        if (card.Item.LinkedAction || card.Item.LinkedFolder) return;
        var sources = new List<VodCardViewModel> { card };
        var selectedKey = KeyFor(card);
        foreach (var group in _groups.Where(group => group.Site.Key != card.Item.SiteKey))
        {
            if (selectedKey is not { } key || !_byTitle.TryGetValue(group, out var index)) continue;
            var matches = index[key.Name].Where(hit => SameWork(card.Item, hit.Item, key, KeyFor(hit))).Take(2).ToArray();
            if (matches.Length == 1 && ReferenceEquals(Services.Link.LinkSync.SiteFor(services,matches[0].Item),group.Site) &&
                services.Vod.CurrentItem(group.Site,matches[0].Item) &&
                matches[0].SourceRevision == services.Vod.CatalogRevision(group.Site) &&
                sources.All(other => SameWork(other.Item, matches[0].Item, KeyFor(other), KeyFor(matches[0]))))
                sources.Add(matches[0]);
        }
        // Directory-only hits are useful when there is no regular result. Once the work
        // already has real providers, do not send a metadata id back through title search.
        if (sources.Any(source => !source.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase)))
            sources.RemoveAll(source => source.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase));
        var reuse = sources.Count > 1 || !IsSearching && Scope?.Site is null;
        var details = sources.Select(source => new VodCardViewModel(source.Item.Copy(), services)
        {
            Poster = source.Poster,
            Rating = source.Rating,
            FromSearchSet = reuse,
            SourceRevision = source.SourceRevision,
            SearchLoadedAt = source.SearchLoadedAt
        }).ToArray();
        foreach (var detail in details) detail.MatchedSources = details;
        open(details[0]);
    }

    private WorkKey? KeyFor(VodCardViewModel card) =>
        _workKeys.TryGetValue(card, out var key) ? key : GetWorkKey(card.Item);

    internal static bool SameWork(VodItem left, VodItem right) =>
        SameWork(left, right, GetWorkKey(left), GetWorkKey(right));

    private static bool SameWork(VodItem left, VodItem right, WorkKey? leftWork, WorkKey? rightWork)
    {
        if (leftWork is not { } leftKey || rightWork is not { } rightKey) return false;
        if (leftKey.Name != rightKey.Name) return false;
        if (leftKey.Type.Length > 0 && rightKey.Type.Length > 0 && leftKey.Type != rightKey.Type) return false;
        if (leftKey.Year.Length == 4 && rightKey.Year.Length == 4 && leftKey.Year != rightKey.Year) return false;
        return (leftKey.Area.Length == 0 || rightKey.Area.Length == 0 || leftKey.Area == rightKey.Area) &&
            SearchScoring.ShareCompatibleDirector(left.Director, right.Director);
    }

    private static WorkKey? GetWorkKey(VodItem item)
    {
        if (item.LinkedTemporary) return null;
        var folded = MediaMatching.FoldTraditionalChinese(PlaybackParsing.CleanTitle(item.Name));
        var (baseTitle, season) = MediaMatching.ExtractBaseAndSeason(folded);
        var name = SearchScoring.Normalize(baseTitle);
        if (name.Length == 0) return null;
        if (season is >= 2) name += $"#s{season.Value}";
        var year = item.Year.Length == 4 && item.Year.All(char.IsAsciiDigit) ? item.Year : string.Empty;
        var type = SearchScoring.CanonicalType(item);
        return new(name, year, type, SearchScoring.NormalizeArea(item.Area));
    }

    private void UpdateGroupStatus(SearchGroup group)
    {
        if (group.State != SiteSearchState.Finished) return;
        var year = Year.Trim();
        bool Matches(VodCardViewModel card) => SearchScoring.MatchesType(card.Item, SelectedType) &&
            (year.Length == 0 || card.Item.Year.Contains(year, StringComparison.Ordinal));
        var total = group.Hits.Count(Matches);
        if (!group.CanRetry && !group.CanVerify)
            group.Status = total > 0 ? $"{total} 条{(group.Expanded ? "相关" : "")}结果" : group.Hits.Count > 0 ? "筛选无结果" : "无结果";
    }

    private void RequestRowsFlush()
    {
        _rowsDirty = true;
        if (_rowFlushCts is { IsCancellationRequested: false }) return;
        var cts = new CancellationTokenSource();
        _rowFlushCts = cts;
        _ = FlushRowsLaterAsync(cts);
    }

    private async Task FlushRowsLaterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(100, cts.Token).ConfigureAwait(false);
            _dispatcher.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_rowFlushCts, cts)) return;
                _rowFlushCts = null;
                cts.Dispose();
                if (!_rowsDirty || _disposed) return;
                _rowsDirty = false;
                RebuildRowsNow();
                UpdateProgress();
            });
        }
        catch (OperationCanceledException) { }
    }

    private void FlushRowsNow()
    {
        if (_rowFlushCts is { } pending)
        {
            _rowFlushCts = null;
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
            pending.Dispose();
        }
        _rowsDirty = false;
        RebuildRowsNow();
        if (_groups.Count > 0) UpdateProgress();
    }

    private void RebuildRowsNow()
    {
        _visibleWorks.Clear();
        var year = Year.Trim();
        var scopeSite = Scope?.Site;
        var candidates = new List<VodCardViewModel>();
        var prefetch = new List<string>();
        foreach (var group in _groups)
        {
            if (group.State != SiteSearchState.Finished) continue;
            UpdateGroupStatus(group);
            if (!ScopeMatchesSite(scopeSite, group.Site)) continue;
            var visible = new List<VodCardViewModel>();
            foreach (var card in group.Hits)
            {
                if (!SearchScoring.MatchesType(card.Item, SelectedType) ||
                    year.Length > 0 && !card.Item.Year.Contains(year, StringComparison.Ordinal)) continue;
                card.SearchSourceCount = 1;
                visible.Add(card);
            }
            if (visible.Count == 0) continue;
            var ambiguous = group.Hits.Select(KeyFor).Where(key => key.HasValue).Select(key => key.GetValueOrDefault())
                .GroupBy(key => key).Where(items => items.Skip(1).Any()).Select(items => items.Key).ToHashSet();
            foreach (var card in visible)
            {
                if (scopeSite is null && KeyFor(card) is { } key && !ambiguous.Contains(key) &&
                    TryMergeVisibleWork(key, card)) continue;
                candidates.Add(card);
            }
            prefetch.AddRange(visible.Take(12).Select(card => card.Item.BestPicture));
        }
        List<VodCardViewModel> sorted = SortIndex == 1
            ? candidates.OrderByDescending(card => card.Item.Year, StringComparer.Ordinal)
                .ThenByDescending(card => card.SearchScore).ToList()
            : candidates.OrderByDescending(card => card.SearchScore).ToList();
        ((BatchRowsCollection)Rows).ReplaceAll(sorted);
        if (prefetch.Count > 0)
            services.Images.Prefetch(prefetch.Distinct().Take(12).Select(url => url), maxCount: 12);
    }

    private bool TryMergeVisibleWork(WorkKey key, VodCardViewModel card)
    {
        // Bucket by canonical title + coarse type so an entry missing Year can still coalesce with a dated entry
        // while SameWork strictly rejects conflicting 4-digit years.
        var bucketKey = new WorkKey(key.Name, string.Empty, key.Type, string.Empty);
        if (!_visibleWorks.TryGetValue(bucketKey, out var works))
            _visibleWorks[bucketKey] = works = [];
        var matches = works.Where(sources => sources.All(source =>
            source.Item.SiteKey != card.Item.SiteKey && SameWork(source.Item, card.Item, KeyFor(source), key))).Take(2).ToArray();
        if (matches.Length != 1)
        {
            works.Add([card]);
            return false;
        }
        var match = matches[0];
        match.Add(card);
        match[0].SearchSourceCount = match.Count;
        return true;
    }

    private void ClearRows()
    {
        foreach (var card in Rows) card.SearchSourceCount = 1;
        Rows.Clear();
        _visibleWorks.Clear();
    }

    private void UpdateProgress()
    {
        UpdateMoreSearch();
        var remaining = _groups.Count(group => group.IsPending);
        IsSearching = remaining > 0;
        var hits = Rows.Count;
        var completed = _groups.Count - remaining;
        var failed = _groups.Count(group => group.State == SiteSearchState.Failed);
        Status = Scope?.Site is not null ? $"{Scope.Name} · {Scope.Group?.Status ?? $"{hits} 条结果"}"
            : IsSearching ? $"{completed} / {_groups.Count} 站 · {hits} 条结果"
            : failed == 1 && _groups.Count == 1 ? $"{_groups[0].Name} · {_groups[0].Status}"
            : failed > 0 ? $"{hits} 条结果 · {failed} 个站点未完成，可切换站点查看原因"
            : $"{hits} 条结果 · {_groups.Count} 个站点";
    }

    partial void OnScopeChanged(SearchScope? value)
    {
        CancelPage();
        _scopeRevision++;
        ApplyFilters();
    }
    partial void OnSelectedTypeChanged(string value) => ApplyFilters();
    partial void OnYearChanged(string value) => ApplyFilters();
    partial void OnSortIndexChanged(int value) => ApplyFilters();

    partial void OnQueryChanged(string value)
    {
        if (value.Trim() != SubmittedQuery) CancelPage();
        UpdateMoreSearch();
        if (!string.IsNullOrWhiteSpace(value)) return;
        CancelPending();
        ShowsHistory = true;
    }

    private bool _deferFilters;

    internal void ResetFilters()
    {
        _deferFilters = true;
        try { SelectedType = "全部"; Year = ""; SortIndex = 0; }
        finally { _deferFilters = false; }
        ApplyFilters();
    }

    private void ApplyFilters()
    {
        if (_deferFilters) return;
        FlushRowsNow();
    }

    private async Task ReadHistoryAsync()
    {
        try
        {
            if (await services.Database.GetSettingAsync("search.history") is { } json)
                foreach (var word in (JsonSerializer.Deserialize<string[]>(json) ?? []).Where(word => !string.IsNullOrWhiteSpace(word)).Take(10))
                    RecentSearches.Add(word);
            HasHistory = RecentSearches.Count > 0;
        }
        catch (Exception ex) { Diagnostics.Log($"读取搜索设置失败: {ex.GetType().Name}"); }
    }

    private async Task RememberAsync(string query)
    {
        await (_readHistory ??= ReadHistoryAsync());
        var match = RecentSearches.FirstOrDefault(word => word.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (match is not null) RecentSearches.Remove(match);
        RecentSearches.Insert(0, query);
        if (RecentSearches.Count > 10) RecentSearches.RemoveAt(10);
        await SaveHistoryAsync();
    }

    [RelayCommand]
    private async Task RemoveHistoryAsync(string query)
    {
        if (RecentSearches.Remove(query)) await SaveHistoryAsync();
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        RecentSearches.Clear();
        await SaveHistoryAsync();
    }

    private async Task SaveHistoryAsync()
    {
        HasHistory = RecentSearches.Count > 0;
        try { await services.Database.SetSettingAsync("search.history", JsonSerializer.Serialize(RecentSearches)); }
        catch (Exception ex) { Diagnostics.Log($"保存搜索记录失败: {ex.GetType().Name}"); }
    }

    private void HarvestSessionTitles(IEnumerable<string> titles)
    {
        foreach (var raw in titles)
        {
            var title = raw?.Trim();
            if (string.IsNullOrEmpty(title) || !SearchPredictions.Displayable(title) || !_sessionTitleSet.Add(title)) continue;
            _sessionTitles.Add(title);
            if (_sessionTitles.Count > 240)
            {
                var oldest = _sessionTitles[0];
                _sessionTitles.RemoveAt(0);
                _sessionTitleSet.Remove(oldest);
            }
        }
    }

    private string SuggestCacheKey(string query) => $"{Scope?.Site?.Key ?? "*"}|{query.Trim()}";

    internal bool HasFreshSuggestionCache(string query)
    {
        var key = SuggestCacheKey(query);
        return _suggestCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Synchronous 0ms prediction pass combining search history, in-memory VOD/Library catalog,
    /// session-seen titles, exact TTL cache, and prefix-matched cached remote predictions.
    /// </summary>
    internal IReadOnlyList<string> GetInstantSuggestions(string query)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0) return [];

        var remotePool = new List<string>();
        var now = DateTimeOffset.UtcNow;
        var exactKey = SuggestCacheKey(trimmed);
        if (_suggestCache.TryGetValue(exactKey, out var exact) && exact.ExpiresAt > now)
        {
            remotePool.AddRange(exact.Titles);
        }
        else if (trimmed.Length >= 2)
        {
            // Prefix cache reuse: if user typed "流浪" then "流浪地", filter the cached "流浪" pool at 0ms.
            var scopePrefix = $"{Scope?.Site?.Key ?? "*"}|";
            for (var len = Math.Min(trimmed.Length-1,128); len >= 2; len--)
            {
                var prefixKey = scopePrefix + trimmed[..len];
                if (_suggestCache.TryGetValue(prefixKey, out var cached) && cached.ExpiresAt > now)
                {
                    remotePool.AddRange(cached.Titles.Where(t => t.Contains(trimmed, StringComparison.CurrentCultureIgnoreCase)));
                    if (remotePool.Count >= 8) break;
                }
            }
        }

        return MergeAndRankSuggestions(trimmed, remotePool);
    }

    /// <summary>
    /// Streams remote suggestions from Douban fast-suggest and up to 2 healthy sites in parallel,
    /// invoking <paramref name="onUpdate"/> immediately as EACH source returns instead of waiting for the slowest site.
    /// </summary>
    internal async Task StreamRemoteSuggestionsAsync(string query, Action<IReadOnlyList<string>> onUpdate, CancellationToken token)
    {
        var trimmed = query.Trim();
        if (trimmed.Length < 2) return;

        var now = DateTimeOffset.UtcNow;
        var revision = _scopeRevision;
        var cacheKey = SuggestCacheKey(trimmed);
        // Snapshot observable collections on their owner. Phonetics and fuzzy
        // ranking of the local library run once per keystroke off the UI thread.
        var history = RecentSearches.ToArray();
        var local = _sessionTitles.Concat(SuggestionCatalog?.Invoke() ?? []).Take(2400).ToArray();
        var rank = new SearchPredictions(trimmed);
        var localWork = Task.Run(() =>
        {
            rank.Add(history,0,token);
            rank.Add(local,1,token);
        },token);
        async Task PublishAsync(IReadOnlyList<string> extra)
        {
            await localWork;
            if (token.IsCancellationRequested || revision != _scopeRevision) return;
            var titles = await Task.Run(() =>
            {
                rank.Add(extra,2,token);
                return rank.Best();
            },token);
            if (!token.IsCancellationRequested && revision == _scopeRevision) onUpdate(titles);
        }
        if (_suggestCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
        {
            await PublishAsync(cached.Titles);
            return;
        }

        var remoteTasks = new List<Task<IReadOnlyList<string>>>();

        // Source A: Douban lightweight JSON suggest (~80-180ms, skips immediately when douban.enabled=false)
        if (Scope?.Site is null) remoteTasks.Add(FetchDoubanSuggestionsAsync(trimmed, token));

        // Source B: Up to 2 healthy searchable sites (prioritizing fast native endpoints, skipping recently-timed-out sites)
        if (services.Config.Current is { } config)
        {
            var candidates = (Scope?.Site is { } selected ? new[] { selected }.AsEnumerable() : config.Sites)
                    .Where(site => site.Tool == SourceTool.None && site.QuickSearch != 0)
                    .Where(services.Vod.CanSearch)
                    .Where(site => !services.SourceRecovery.IsUnsupportedNativeSite(site))
                    .Where(site => !_slowSuggestSites.TryGetValue(site.Key, out var until) || until <= now)
                    .OrderByDescending(site => site.Type is 1 or 4)
                    .ThenByDescending(site => site.Api.Equals("csp_BttwooGuard", StringComparison.OrdinalIgnoreCase))
                    .Take(2)
                    .ToArray();

            foreach (var site in candidates) remoteTasks.Add(FetchSiteSuggestionsAsync(site, trimmed, revision, token));
        }

        var remoteAccumulated = new List<string>();
        var remoteSeen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var anyRemoteFinished = false;
        await PublishAsync([]);

        while (remoteTasks.Count > 0)
        {
            var finished = await Task.WhenAny(remoteTasks);
            remoteTasks.Remove(finished);
            if (token.IsCancellationRequested || revision != _scopeRevision) return;

            IReadOnlyList<string> batch;
            try { batch = await finished; }
            catch { continue; }

            anyRemoteFinished = true;
            var added = false;
            foreach (var title in batch)
            {
                var clean = title.Trim();
                if (SearchPredictions.Displayable(clean) && remoteSeen.Add(clean))
                {
                    remoteAccumulated.Add(clean);
                    added = true;
                }
            }
            if (added)
            {
                HarvestSessionTitles(remoteAccumulated);
                await PublishAsync(remoteAccumulated);
            }
        }

        if (token.IsCancellationRequested || revision != _scopeRevision || !anyRemoteFinished) return;

        if (_suggestCache.Count >= 64)
        {
            var expired = _suggestCache.Where(kv => kv.Value.ExpiresAt <= DateTimeOffset.UtcNow).Select(kv => kv.Key).ToArray();
            foreach (var key in expired) _suggestCache.Remove(key);
            if (_suggestCache.Count >= 64) _suggestCache.Clear();
        }
        _suggestCache[cacheKey] = new CachedSuggestions(remoteAccumulated.ToArray(), DateTimeOffset.UtcNow.AddMinutes(5));
    }

    internal async Task<IReadOnlyList<string>> SuggestAsync(string query, CancellationToken token)
    {
        var latest = GetInstantSuggestions(query);
        if (latest.Count >= 6 || query.Trim().Length < 2) return latest;
        await StreamRemoteSuggestionsAsync(query, updated => latest = updated, token);
        return latest;
    }

    private async Task<IReadOnlyList<string>> FetchDoubanSuggestionsAsync(string query, CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(1600));
            return await services.Douban.SuggestTitlesAsync(query, deadline.Token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Diagnostics.Log($"豆瓣搜索建议跳过: {ex.GetType().Name}");
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> FetchSiteSuggestionsAsync(SourceSite site, string query, int revision, CancellationToken token)
    {
        var session = services.Vod.PhoneSession(site,search:true);
        try
        {
            if (session != null) await Task.Delay(220,token);
            if (revision != _scopeRevision || !ReferenceEquals(session,services.Vod.PhoneSession(site,search:true))) return [];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(session == null ? 1800 : 3200));
            var response = await services.Vod.SearchSuggestionsAsync(site, query, deadline.Token);
            if (revision != _scopeRevision || !ReferenceEquals(session,services.Vod.PhoneSession(site,search:true))) return [];
            return response.List
                .Where(item => !item.LinkedTemporary && !Services.Spider.SpiderVodClient.IsLoadingPlaceholderItem(item))
                .Select(item => item.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Take(6)
                .ToArray();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (revision == _scopeRevision && ex is (OperationCanceledException or TimeoutException))
                _slowSuggestSites[site.Key] = DateTimeOffset.UtcNow.AddMinutes(3);
            Diagnostics.Log($"搜索建议不可用 ({site.Key}): {ex.GetType().Name}");
            return [];
        }
    }

    private string[] MergeAndRankSuggestions(string query, IEnumerable<string> remoteTitles)
    {
        var seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var scored = new List<(string Title, int Tier, int Length)>(16);

        void Add(string? raw, int baseTier, bool requireMatch)
        {
            var title = raw?.Trim();
            if (string.IsNullOrEmpty(title) || !SearchPredictions.Displayable(title)) return;
            var starts = title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase);
            var contains = starts || title.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            if (requireMatch && !contains) return;
            if (!seen.Add(title)) return;
            var tier = baseTier + (starts ? 0 : contains ? 2 : 4);
            scored.Add((title, tier, title.Length));
        }

        // Priority: History (0) -> Local/Session catalog (1) -> Remote fast predictions (2)
        foreach (var word in RecentSearches) Add(word, 0, requireMatch: true);
        if (SuggestionCatalog is not null)
            foreach (var title in SuggestionCatalog().Take(320)) Add(title, 1, requireMatch: true);
        foreach (var title in _sessionTitles) Add(title, 1, requireMatch: true);
        foreach (var title in remoteTitles) Add(title, 2, requireMatch: false);

        return scored
            .OrderBy(item => item.Tier)
            .ThenBy(item => item.Length)
            .Select(item => item.Title)
            .Take(8)
            .ToArray();
    }

}
