using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Models;
using TV.Services;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class VodCardViewModel : ObservableObject
{
    private readonly AppServices _services;
    private Task? _visualLoad;
    private Task? _featureLoad;
    private BitmapImage? _widePoster;
    private bool _compactFeature;
    private int _searchSourceCount = 1;

    public VodCardViewModel(VodItem item, AppServices services)
    {
        Item = item;
        _services = services;
        SourceSite = Services.Link.LinkSync.SiteFor(services,item);
    }

    public VodItem Item { get; private set; }
    internal SourceSite? SourceSite { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FeatureArt))]
    private BitmapImage? _poster;
    public BitmapImage? FeatureArt => _widePoster ?? Poster;
    [ObservableProperty] private string _rating = string.Empty;
    [ObservableProperty] private bool _isMetadataLoading;
    internal double SearchScore { get; init; }
    internal bool HasPreloadedDetail { get; set; }
    internal bool FromSearchSet { get; set; }
    internal int SourceRevision { get; set; }
    internal long SearchLoadedAt { get; set; }
    internal long DetailLoadedAt { get; set; }
    internal (string From, string Urls, List<PlaybackLine> Lines)? ParsedEpisodes { get; set; }
    internal IReadOnlyList<VodCardViewModel> MatchedSources { get; set; } = [];
    public string SourceName => Item.SiteName;
    public string SearchSourceLabel => SearchSourceCount > 1 ? $"{SearchSourceCount} 个片源" : SourceName;
    public int SearchSourceCount
    {
        get => _searchSourceCount;
        internal set
        {
            if (SetProperty(ref _searchSourceCount, value)) OnPropertyChanged(nameof(SearchSourceLabel));
        }
    }
    public string Badge => Item.LinkedFolder ? "目录" : Item.LinkedTitle ? "全站找片" :
        Item.Remarks?.Trim() is { Length: > 0 } remark && remark is not ("0" or "-" or "暂无") ? remark : "";
    public string SpotlightMetadata => MetadataLine(Item, _compactFeature);
    internal void SetCompactFeature(bool compact)
    {
        if (_compactFeature == compact) return;
        _compactFeature = compact;
        OnPropertyChanged(nameof(SpotlightMetadata));
    }
    public string FeatureCast => string.Join("   ", (Item.Actor ?? "").Split(
        ['/', '、', ',', '，', '|', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(value => value is not ("未知" or "暂无")).Take(3));
    public string FeatureLine => !string.IsNullOrEmpty(Rating) && Rating.All(ch => char.IsDigit(ch) || ch == '.')
        ? Rating + " 分" : Badge.Length == 0 ? SpotlightMetadata : Badge;
    internal static string MetadataLine(VodItem item, bool compact = false)
    {
        var remark = item.Remarks?.Trim() ?? "";
        var year = item.Year?.Trim() ?? "";
        if (remark is "0" or "-" or "暂无") remark = "";
        if (item.TypeName == "音乐" && remark == "仅目录" && !string.IsNullOrWhiteSpace(item.Director))
            return string.Join("  ·  ", new[] { item.Director, year, remark }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (year.Length == 4 && remark.StartsWith(year + "-", StringComparison.Ordinal))
        {
            if (compact) remark = "";
            else year = "";
        }
        if (!string.IsNullOrWhiteSpace(item.Rating) && remark.Contains(item.Rating, StringComparison.Ordinal)) remark = "";
        if (compact)
        {
            var type = (item.TypeName ?? "").Split(['/', '、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            var region = (item.Area ?? "").Split(['/', '、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return string.Join("  ·  ", new[] { year, type, region, remark }
                .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(3));
        }
        return string.Join("  ·  ", new[] { year, item.TypeName, item.Area, remark }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Take(4));
    }
    public string SearchMetadata => string.Join(" · ", new[] { Item.Year, Item.TypeName, Item.Remarks }.Where(value => !string.IsNullOrWhiteSpace(value)));

    partial void OnRatingChanged(string value)
    {
        OnPropertyChanged(nameof(SpotlightMetadata));
        OnPropertyChanged(nameof(FeatureLine));
    }

    private bool _priorityLoaded;

    private bool _largeArtwork;
    private int _visualRevision;
    private int _visibleViews;
    // The async loader owns and disposes its token even when a card is recycled.
    private Action? _cancelVisual;

    // A card may be on the search page, the detail page and a grid at
    // the same time. Only the last ordinary grid releases its bitmap.
    internal void AttachCover()
    {
        _visibleViews++;
        _ = LoadVisualAsync();
    }

    internal void DetachCover()
    {
        if (_visibleViews == 0 || --_visibleViews > 0 || _priorityLoaded || _largeArtwork) return;
        StopVisual();
        Poster = null;
    }

    internal void OnContainerRecycled()
    {
        _priorityLoaded = false;
        _largeArtwork = false;
        if (_visibleViews <= 0)
        {
            StopVisual();
            Poster = null;
        }
    }

    private void StopVisual()
    {
        ++_visualRevision;
        _visualLoad = null;
        IsMetadataLoading = false;
        var previous = _cancelVisual;
        _cancelVisual = null;
        previous?.Invoke();
    }

    public Task LoadVisualAsync(bool priority = false, bool largeArtwork = false)
    {
        if (_visualLoad is not null && (Poster is not null || !_visualLoad.IsCompleted) &&
            (!priority || _priorityLoaded) && (!largeArtwork || _largeArtwork)) return _visualLoad;
        _priorityLoaded |= priority;
        _largeArtwork |= priority || largeArtwork;
        var previous = _cancelVisual;
        var work = new CancellationTokenSource();
        _cancelVisual = work.Cancel;
        var current = RunVisualAsync(_priorityLoaded, _largeArtwork, ++_visualRevision, work);
        _visualLoad = current;
        previous?.Invoke();
        return current;
    }

    private async Task RunVisualAsync(bool priority, bool large, int revision, CancellationTokenSource work)
    {
        try { await LoadCoreAsync(priority, large, revision, work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"封面加载失败 {ex.GetType().Name}"); }
        finally
        {
            if (_visualRevision == revision) _cancelVisual = null;
            work.Dispose();
        }
    }

    // Only the wide lead tile requests a second image. A failed or portrait
    // "slide" must never replace the normal cover used by the grid or detail.
    internal Task LoadFeatureAsync()
    {
        if (_featureLoad is { IsCompleted: false } || _widePoster is not null) return _featureLoad ?? Task.CompletedTask;
        return _featureLoad = LoadFeatureCoreAsync(Item);
    }

    private async Task LoadFeatureCoreAsync(VodItem item)
    {
        var address = item.WidePicture?.Trim() ?? "";
        if (address.StartsWith("//", StringComparison.Ordinal)) address = "https:" + address;
        if (address == item.BestPicture || !Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0) return;
        var image = await _services.Images.GetImageAsync(address, highRes: true);
        if (!ReferenceEquals(Item, item) || image is not { PixelHeight: > 0, PixelWidth: > 0 } ||
            image.PixelWidth < image.PixelHeight * 1.12) return;
        _widePoster = image;
        OnPropertyChanged(nameof(FeatureArt));
    }

    public void ReplaceItem(VodItem item)
    {
        var featured = _featureLoad is not null;
        _featureLoad = null;
        if (Item.WidePicture != item.WidePicture) _widePoster = null;
        var changed = !string.Equals(Item.BestPicture, item.BestPicture, StringComparison.Ordinal);
        var reload = _visualLoad is { IsCompleted: false } || changed && (_visibleViews > 0 || _visualLoad is not null);
        var large = _largeArtwork;
        var priority = _priorityLoaded;
        StopVisual();
        _priorityLoaded = false;
        _largeArtwork = false;
        IsMetadataLoading = false;
        if (changed) Poster = null;
        if (Item.SiteKey != item.SiteKey || Item.LinkedSiteDigest != item.LinkedSiteDigest ||
            Item.LibrarySiteDigest != item.LibrarySiteDigest)
        {
            SourceSite = Services.Link.LinkSync.SiteFor(_services,item);
            SourceRevision = SourceSite is null ? 0 : _services.Vod.CatalogRevision(SourceSite);
            SearchLoadedAt = 0;
        }
        Item = item;
        OnPropertyChanged(nameof(FeatureArt));
        if (featured) _ = LoadFeatureAsync();
        Rating = item.Rating ?? string.Empty;
        OnPropertyChanged(nameof(Item));
        if (reload) _ = LoadVisualAsync(priority, large);
        OnPropertyChanged(nameof(SearchMetadata));
        OnPropertyChanged(nameof(FeatureCast));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(FeatureLine));
        OnPropertyChanged(nameof(SpotlightMetadata));
    }

    private async Task LoadCoreAsync(bool priority, bool large, int revision, CancellationToken token)
    {
        var item = Item;
        IsMetadataLoading = false;
        var primaryUrl = item.BestPicture;
        if (Poster is null || large)
        {
            if (Poster == null && large && _services.Images.TryGetPreview(primaryUrl) is { } preview)
                Poster = preview;
            var urls = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(primaryUrl)) urls.Add(primaryUrl);
            if (item.WidePicture is { Length: > 0 } alternate && !urls.Contains(alternate)) urls.Add(alternate);
            if (item.DoubanPicture is { Length: > 0 } linked && !urls.Contains(linked) &&
                !item.LinkedTemporary && NativeVodProviderRouter.AllowsAutomaticTitleSearch(item.SiteKey, SourceSite))
                urls.Add(linked);
            var fetched = await FetchCoverWithHedgeAsync(urls, large, token);
            if (revision != _visualRevision) return;
            if (fetched is not null) Poster = fetched;
        }
        Rating = item.Rating ?? string.Empty;
        if (item.LinkedTemporary || !NativeVodProviderRouter.AllowsAutomaticTitleSearch(item.SiteKey, SourceSite)) return;
        if (!priority && Poster is not null && !string.IsNullOrWhiteSpace(Rating)) return;
        IsMetadataLoading = true;
        try
        {
            // Fast path: when a card has no cover (empty URL or broken source), immediately backfill
            // via Douban's lightweight cached JSON suggest (~100ms) even on non-priority grid cards.
            if (Poster is null)
            {
                var coverMeta = await _services.Douban.GetCoverAsync(item, token);
                if (revision != _visualRevision) return;
                if (coverMeta is not null && !string.IsNullOrWhiteSpace(coverMeta.Picture))
                {
                    item.DoubanId = string.IsNullOrWhiteSpace(item.DoubanId) ? coverMeta.SubjectId : item.DoubanId;
                    item.DoubanPicture = coverMeta.Picture;
                    var fetched = await _services.Images.GetImageAsync(coverMeta.Picture, large, token);
                    if (revision != _visualRevision) return;
                    if (fetched is not null) Poster = fetched;
                }
            }
            if (!priority && Poster is not null && !string.IsNullOrWhiteSpace(Rating)) return;
            var metadata = priority ? await _services.Douban.GetMetadataAsync(item, token) : await _services.Douban.GetCachedMetadataAsync(item, token);
            if (revision != _visualRevision) return;
            if (metadata is null) return;
            item.DoubanId = metadata.SubjectId;
            if (Poster is null && !string.IsNullOrWhiteSpace(metadata.Picture))
            {
                item.DoubanPicture = metadata.Picture;
                var fetched = await _services.Images.GetImageAsync(metadata.Picture, large, token);
                if (revision != _visualRevision) return;
                if (fetched is not null) Poster = fetched;
            }
            if (revision != _visualRevision) return;
            if (!string.IsNullOrWhiteSpace(metadata.Rating))
            {
                item.Rating = metadata.Rating;
                Rating = item.Rating;
            }
            if (string.IsNullOrWhiteSpace(item.Description) && !string.IsNullOrWhiteSpace(metadata.Summary)) item.Content = metadata.Summary;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"海报元数据加载失败: {ex.GetType().Name}"); }
        finally
        {
            if (revision == _visualRevision) IsMetadataLoading = false;
        }
    }

    // Start primary immediately; if it hasn't answered in 1.2s (or fails early), start the next
    // candidate concurrently. First non-null bitmap wins and releases the remaining reader slots.
    private Task<BitmapImage?> FetchCoverWithHedgeAsync(List<string> urls, bool large, CancellationToken token) =>
        HedgeFirstNonNullAsync(urls, (url, ct) => _services.Images.GetImageAsync(url, large, ct), TimeSpan.FromMilliseconds(1200), token);

    internal static async Task<T?> HedgeFirstNonNullAsync<T>(
        IReadOnlyList<string> urls,
        Func<string, CancellationToken, Task<T?>> fetch,
        TimeSpan hedgeDelay,
        CancellationToken token) where T : class
    {
        if (urls.Count == 0) return null;
        if (urls.Count == 1)
        {
            token.ThrowIfCancellationRequested();
            try { return await fetch(urls[0], token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<T?>>(urls.Count);
        var started = 0;
        void LaunchNext()
        {
            if (started >= urls.Count) return;
            pending.Add(fetch(urls[started++], linked.Token));
        }
        LaunchNext();
        try
        {
            while (pending.Count > 0 || started < urls.Count)
            {
                token.ThrowIfCancellationRequested();
                if (pending.Count == 0) { LaunchNext(); continue; }
                var any = Task.WhenAny(pending);
                Task<T?> completed;
                if (started < urls.Count)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var delay = Task.Delay(hedgeDelay, delayCts.Token);
                    var raced = await Task.WhenAny(any, delay);
                    if (!ReferenceEquals(raced, any))
                    {
                        LaunchNext();
                        continue;
                    }
                    delayCts.Cancel();
                    completed = await any;
                }
                else
                {
                    completed = await any;
                }
                pending.Remove(completed);
                T? image;
                try { image = await completed; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { image = null; }
                if (image is not null) return image;
                if (started < urls.Count) LaunchNext();
            }
            return null;
        }
        finally
        {
            linked.Cancel();
        }
    }
}
