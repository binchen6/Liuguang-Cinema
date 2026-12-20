using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Services;
using TV.Services.Http;
using TV.Services.Vod;

namespace TV.ViewModels;

public sealed partial class SearchViewModel
{
    private CancellationTokenSource? _pageRead;
    [ObservableProperty] private bool _moreSearchResults;
    [ObservableProperty] private bool _loadingResultsPage;

    private void UpdateMoreSearch() =>
        MoreSearchResults = !ShowsHistory && _run != null && Query.Trim() == SubmittedQuery &&
            Scope?.Group is { State: SiteSearchState.Finished, HasMore: true, Hits.Count: > 0 };

    internal async Task RetryVerifiedSearchAsync(SearchGroup group, SiteVerificationRequiredException challenge)
    {
        if (!_groups.Contains(group) || !ReferenceEquals(group.PendingVerification, challenge) ||
            !group.CanVerify || Query.Trim() != SubmittedQuery) return;
        if (group.State == SiteSearchState.Finished && group.Hits.Count > 0)
        {
            if (Scope?.Group != group || _pageRead != null || ShowsHistory || _run == null) return;
            group.PendingVerification = null;
            group.CanVerify = false;
            group.Status = "";
            group.HasMore = true;
            UpdateMoreSearch();
            await MoreResultsAsync();
            return;
        }
        services.Vod.InvalidateSiteCache(group.Site);
        await RetryAsync(group);
    }

    internal void CancelPage()
    {
        var previous = _pageRead;
        _pageRead = null;
        previous?.Cancel();
        LoadingResultsPage = false;
    }

    [RelayCommand]
    private async Task MoreResultsAsync()
    {
        // "All sites" deliberately has no paging command. It must not start a second
        // round of queries against every repository as the user approaches the bottom.
        if (!MoreSearchResults || _pageRead != null || _run is not { } run || Query.Trim() != SubmittedQuery ||
            Scope?.Group is not { State: SiteSearchState.Finished, HasMore: true, Hits.Count: > 0 } group ||
            !run.TryEnter()) return;
        using var current = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token);
        _pageRead = current;
        LoadingResultsPage = true;
        var token = current.Token;
        var scopeRevision = _scopeRevision;
        var site = group.Site;
        var previous = group.Hits[0];
        var revision = previous.SourceRevision;
        var session = previous.Item.LinkedCatalogSession;
        bool Active() => ReferenceEquals(current, _pageRead) && ReferenceEquals(_run, run) && !token.IsCancellationRequested &&
            scopeRevision == _scopeRevision && Scope?.Group == group && !ShowsHistory && Query.Trim() == SubmittedQuery;
        bool SameSource() => revision == services.Vod.CatalogRevision(site) &&
            ReferenceEquals(session, services.Vod.PhoneSession(site, search: true));
        void Stop(string reason, SiteVerificationRequiredException? challenge = null)
        {
            group.HasMore = false;
            group.Status = reason;
            group.PendingVerification = challenge;
            group.CanVerify = challenge != null;
            group.CanRetry = challenge == null;
        }
        try
        {
            await run.Requests.WaitAsync(token);
            try
            {
                if (!Active()) return;
                if (!SameSource()) { Stop("站点已更新，请重试"); return; }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(session == null ? Math.Clamp(site.Timeout, 5, 35) :
                    services.SiteLink.CurrentSession?.Bluetooth == true ? 41 : 25));
                var next = group.Page + 1;
                var response = await services.Vod.SearchAsync(site, group.MatchedQuery, next, deadline.Token);
                if (!Active()) return;
                if (!SameSource() || response.FromLinkedDevice != (session != null) ||
                    session != null && response.List.Any(item => !ReferenceEquals(item.LinkedCatalogSession, session)))
                {
                    Stop("站点已更新，请重试");
                    return;
                }
                if (response.Page != 0 && response.Page != next) { group.HasMore = false; return; }
                var seen = group.Hits.Select(hit => hit.Item.BrowseKey).ToHashSet(StringComparer.Ordinal);
                var matcher = run.Relevance ??= new SearchRelevance(SubmittedQuery);
                var hits = await Task.Run(() => response.List.Where(item => !string.IsNullOrWhiteSpace(item.Id) &&
                    !string.IsNullOrWhiteSpace(item.Name) && !Services.Spider.SpiderVodClient.IsLoadingPlaceholderItem(item) &&
                    seen.Add(item.BrowseKey)).Take(80).Select(item =>
                {
                    token.ThrowIfCancellationRequested();
                    return (Item: item, Score: matcher.Score(item), Key: GetWorkKey(item));
                }).Where(hit => !group.Expanded || hit.Score >= 515).ToArray(), token);
                if (!Active()) return;
                if (!SameSource()) { Stop("站点已更新，请重试"); return; }
                group.HasMore = SearchAttempts.HasNext(response, next, hits.Length);
                if (hits.Length == 0) return;
                var loaded = Environment.TickCount64;
                var added = hits.Select(hit => new VodCardViewModel(hit.Item, services)
                {
                    SearchScore = hit.Score, SourceRevision = revision, SearchLoadedAt = loaded
                }).ToArray();
                for (var i = 0; i < added.Length; i++) _workKeys[added[i]] = hits[i].Key;
                var oldCount = group.Hits.Count;
                group.Hits = [.. group.Hits, .. added];
                group.Page = next;
                _byTitle[group] = group.Hits.ToLookup(hit => _workKeys[hit]?.Name ?? "", StringComparer.Ordinal);
                HarvestSessionTitles(added.Where(hit => !hit.Item.LinkedTemporary).Take(20).Select(hit => hit.Item.Name));
                UpdateGroupRows(group, oldCount);
            }
            finally { run.Requests.Release(); }
        }
        catch (SiteVerificationRequiredException ex) { if (Active()) Stop("续载需要安全验证", ex); }
        catch (Exception ex)
        {
            if (!Active()) return;
            Stop(ex is TimeoutException or OperationCanceledException ? "续载超时，已保留原结果" : "续载失败，已保留原结果");
            Diagnostics.Log("站点搜索续载失败 " + ex.GetType().Name);
        }
        finally
        {
            run.Exit();
            if (ReferenceEquals(current, _pageRead))
            {
                _pageRead = null;
                LoadingResultsPage = false;
                UpdateProgress();
            }
        }
    }
}
