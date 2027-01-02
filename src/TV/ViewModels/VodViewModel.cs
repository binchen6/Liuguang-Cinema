using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using TV.Models;
using TV.Services;
using TV.Services.Http;
using TV.Services.Metadata;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.ViewModels;

public sealed partial class VodViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Action<PlaybackRequest> _play;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private CancellationTokenSource _cts = new();
    private int _page = 1;
    private bool _initialized;
    private bool _disposed;
    private bool _recommendationsDirty;
    private bool? _preferDouban;
    private bool _suppressSelection;
    private CancellationTokenSource _detailCts = new();
    private CancellationTokenSource _sourceAggCts = new();
    private readonly Dictionary<string, (DateTimeOffset Expires, IReadOnlyList<VodItem> Items)> _sourceAggregationCache = new(StringComparer.OrdinalIgnoreCase);
    private string _activeAggregationKey = string.Empty;
    private readonly List<VodCardViewModel> _browseCards = [];
    private readonly VodCategoryFilterSet _siteFilters = new();
    private object? LinkStamp => _services.SiteLink.CurrentSession is { Ready: true } session ? session.CatalogStamp : null;
    private object? _observedLink;
    private object? _homeSession;
    private object? _detailSession;
    private bool _preparingSites;
    private bool _stopping;
    private SourceSite? _preferredHome;

    public VodViewModel(AppServices services, Action<PlaybackRequest> play)
    {
        _services = services;
        _play = request =>
        {
            CancelSourceAggregationForPlayback();
            play(request);
        };
        _observedLink = LinkStamp;
        _services.Config.Changed += OnConfigChanged;
        _services.SiteLink.Changed += OnSiteLinkChanged;
        _services.Database.EpisodeOrderChanged += OrderChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.Config.Changed -= OnConfigChanged;
        _services.SiteLink.Changed -= OnSiteLinkChanged;
        _services.Database.EpisodeOrderChanged -= OrderChanged;
        try { _cts.Cancel(); _cts.Dispose(); } catch (ObjectDisposedException) { }
        try { _detailCts.Cancel(); _detailCts.Dispose(); } catch (ObjectDisposedException) { }
        try { _sourceAggCts.Cancel(); _sourceAggCts.Dispose(); } catch (ObjectDisposedException) { }
    }

    public event EventHandler? DetailRequested;
    public ObservableCollection<SourceRepository> Repositories { get; } = [];
    public ObservableCollection<SourceSite> Sites { get; } = [];
    public ObservableCollection<VodCategory> Categories { get; } = [];
    public ObservableCollection<VodCardViewModel> Items { get; } = [];
    public ObservableCollection<VodCardViewModel> ShelfItems { get; } = [];
    private bool _showSpotlight = true;
    public bool ShowGallery { get; private set; }

    internal void SetSpotlight(bool show)
    {
        if (show == _showSpotlight) return;
        _showSpotlight = show;
        RebuildShelf();
    }

    private void RebuildShelf()
    {
        ShowGallery = _showSpotlight && Items.Count >= 7;
        PageWindow.Reconcile(ShelfItems, Items, ShowGallery ? 3 : 0);
        OnPropertyChanged(nameof(ShowGallery));
    }
    public ObservableCollection<PlaybackLine> Lines { get; } = [];
    public EpisodeCollection Episodes { get; } = [];
    public List<string> TypeFilters { get; } = ["全部", "电影", "电视剧", "动漫", "综艺"];
    public List<string> YearFilters { get; } = BuildYearFilters();
    public ObservableCollection<VodCategoryFilterChoice> CategoryFilters { get; } = [];
    public bool HasCategoryFilters => CategoryFilters.Count > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilterBadge), nameof(HasActiveFilters))]
    private int _activeFilterCount;
    public string FilterBadge => ActiveFilterCount > 0 ? $"筛选 · {ActiveFilterCount}" : "筛选";
    public bool HasActiveFilters => ActiveFilterCount > 0;

    private static List<string> BuildYearFilters()
    {
        var years = new List<string> { "全部" };
        for (var year = DateTime.Now.Year; year >= 1990; year--)
            years.Add(year.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return years;
    }

    [ObservableProperty] private SourceRepository? _activeRepository;
    [ObservableProperty] private string _activeRepositoryName = Services.Configuration.SourceConfigService.EmptyRepositoryName;
    [ObservableProperty] private SourceSite? _selectedSite;
    private SourceSite? _lastContentSite;
    private string _loadedRepositoryId = string.Empty;
    private ConfigDocument? _loadedDocument;
    private bool _refreshingRepository;
    [ObservableProperty] private VodCategory? _selectedCategory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailSources)), NotifyPropertyChangedFor(nameof(HasAlternateSources))]
    private VodCardViewModel? _selectedCard;
    public IReadOnlyList<VodCardViewModel> DetailSources => SelectedCard?.MatchedSources is { Count: > 0 } sources
        ? sources : SelectedCard is { } selected ? [selected] : [];
    public bool HasAlternateSources => DetailSources.Count > 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverview)),
        NotifyPropertyChangedFor(nameof(DetailMetadata)), NotifyPropertyChangedFor(nameof(IsLocalDetail)),
        NotifyPropertyChangedFor(nameof(DetailRating)), NotifyPropertyChangedFor(nameof(DetailOverview)),
        NotifyPropertyChangedFor(nameof(DetailGenres))]
    private VodItem? _detail;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverview)),
        NotifyPropertyChangedFor(nameof(DetailMetadata)), NotifyPropertyChangedFor(nameof(DetailRating)),
        NotifyPropertyChangedFor(nameof(DetailOverview)), NotifyPropertyChangedFor(nameof(DetailGenres))]
    private TmdbMetadata? _tmdbOverlay;
    public bool IsLocalDetail => Detail?.IsLocalSelection == true;
    public string DetailMetadata
    {
        get
        {
            var line = Detail is null ? "" : VodCardViewModel.MetadataLine(Detail);
            var genres = DetailGenres;
            return genres.Length == 0 ? line : line.Length == 0 ? genres : line + "  ·  " + genres;
        }
    }
    public string DetailGenres => TmdbService.GenresText(TmdbOverlay);
    public string DetailRating => TmdbService.DisplayRating(Detail, TmdbOverlay);
    public string DetailOverview => TmdbService.DisplayOverview(Detail, TmdbOverlay);
    public bool HasOverview => !string.IsNullOrWhiteSpace(Detail?.Description) ||
        !string.IsNullOrWhiteSpace(Detail?.Director) || !string.IsNullOrWhiteSpace(Detail?.Actor) ||
        TmdbOverlay is { } tmdb && (!string.IsNullOrWhiteSpace(tmdb.Overview) || tmdb.Cast.Count > 0 || tmdb.Genres.Count > 0);
    [ObservableProperty] private bool _reverseEpisodes;
    partial void OnReverseEpisodesChanged(bool value) => UpdateEpisodes();

    [ObservableProperty] private PlaybackLine? _selectedLine;
    [ObservableProperty] private Episode? _currentEpisode;
    [ObservableProperty] private string _primaryPlayText = "播放";
    private long _resumePositionMs;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isDetailLoading;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _statusMessage = "正在准备片源…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingVerification))]
    private SiteVerificationRequiredException? _pendingVerification;
    public bool HasPendingVerification => PendingVerification is not null;
    private (SiteVerificationRequiredException Challenge, VodCategory? Category, int Revision, int Page, bool Append)? _verifyPage;

    internal async Task RetryVerifiedBrowseAsync(SiteVerificationRequiredException challenge)
    {
        if (_disposed || !ReferenceEquals(PendingVerification, challenge) || SelectedSite is not { } site) return;
        if (_verifyPage is { } pending && ReferenceEquals(challenge, pending.Challenge))
        {
            if (!ReferenceEquals(pending.Category, SelectedCategory) || pending.Revision != _services.Vod.CatalogRevision(site) ||
                !ReferenceEquals(_homeSession, _services.Vod.PhoneSession(site))) return;
            _verifyPage = null;
            await LoadPageAsync(pending.Page, pending.Append);
            return;
        }
        PendingVerification = null;
        await LoadHomeAsync();
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSiteUnavailablePage)), NotifyPropertyChangedFor(nameof(SiteUnavailableMessage)),
        NotifyPropertyChangedFor(nameof(SiteUnavailableTitle)), NotifyPropertyChangedFor(nameof(SiteUnavailableCause)),
        NotifyPropertyChangedFor(nameof(ShowSiteLinkGuide))]
    private Services.Vod.SiteUnavailableException? _siteUnavailable;
    public bool ShowSiteLinkGuide => _services.SiteLink.Enabled && Services.Link.LinkIdentity.Eligible(SiteUnavailable);

    private void OnSiteLinkChanged()
    {
        _dispatcher?.TryEnqueue(async () =>
        {
            if (_disposed || _stopping) return;
            OnPropertyChanged(nameof(ShowSiteLinkGuide));
            var stamp = LinkStamp;
            // Transport progress and settings also raise Changed. They must not
            // reset today's category, cancel a search or reopen a detail page.
            if (ReferenceEquals(stamp,_observedLink)) return;
            _observedLink = stamp;
            LinkedNotice = null;
            _sourceAggregationCache.Clear();
            _sourceAggCts.Cancel();
            IsFindingSources = HasAggregatedSources = false;
            AutoSourceStatus = string.Empty;
            try
            {
                if (SelectedCard is { MatchedSources.Count: > 1 } selected)
                {
                    var remaining = selected.MatchedSources.Where(source =>
                        ReferenceEquals(selected,source) || CurrentSource(source)).ToArray();
                    if (remaining.Length != selected.MatchedSources.Count)
                    {
                        foreach (var source in remaining) source.MatchedSources = remaining;
                        OnPropertyChanged(nameof(DetailSources));
                        OnPropertyChanged(nameof(HasAlternateSources));
                    }
                }
                if (SelectedCard is { SourceSite: { } origin } card && !card.Item.LinkedAction &&
                    !ReferenceEquals(_detailSession,_services.Vod.PhoneSession(origin)))
                {
                    if (_services.Vod.UsePhone(origin)) _ = SelectDetailAsync(card,refresh:true);
                    else
                    {
                        _detailCts.Cancel();
                        _detailSession = null;
                        IsDetailLoading = false;
                        DetailStatus = "手机目录已断开，重新连接后将刷新分集。";
                    }
                }
                if (!_initialized || _preparingSites || _loadedDocument is not { } config ||
                    !ReferenceEquals(config,_services.Config.Current)) return;
                if (_preferredHome is { } preferred && !ReferenceEquals(preferred,SelectedSite) && _services.Vod.UsePhone(preferred))
                    SelectedSite = preferred;
                else if (SelectedSite is { } site && !ReferenceEquals(_homeSession,_services.Vod.PhoneSession(site)))
                {
                    NotifySpecialSiteProperties();
                    DisplayHome(site,new CmsResponse());
                    _ = LoadHomeAsync();
                }
                var sites = Sites.ToArray();
                var access = await Task.Run(() => sites.Select(_services.Vod.PickerAccess).ToArray());
                if (_disposed || _stopping || !ReferenceEquals(stamp,LinkStamp) ||
                    !ReferenceEquals(config,_loadedDocument)) return;
                for (var i = 0; i < sites.Length; i++) sites[i].PickerAccess = access[i];
            }
            catch (Exception ex) { Diagnostics.Log($"刷新联动站点失败: {ex.GetType().Name}"); }
        });
    }
    public bool ShowSiteUnavailablePage => SiteUnavailable is not null && !IsLoading;
    public string SiteUnavailableTitle => SiteUnavailable?.Reason switch
    {
        "external-code-disabled" => "需要启用外部适配器",
        "runtime-missing" => "需要补齐运行环境",
        "missing-site-api" => "站点缺少接口",
        "invalid-cms-api" => "站点地址不可用",
        "pack-info-only" => "当前仓库未提供可用接口",
        "pack-unadaptable" => "该站点暂缺可用的桌面接口",
        "arm-so-protected" => "站点依赖 Android 原生库",
        "android-link-unavailable" => "手机目录读取受阻",
        "encrypted-native-ext" => "站点配置已加密",
        "remote-dex-loader" => "站点依赖远端代码加载",
        "amns-bddj-session" => "需要百度账号会话",
        "csharp-playback-unavailable" => "缺少 C# 播放映射",
        "catalog-init-failed" => "目录适配器初始化失败",
        "catalog-read-failed" => "读取目录失败",
        "amns-hxq-signature" or "amns-hema-session" or "amns-tsty-signature" or "native-crypto-unverified" => "站点适配尚未完成",
        _ => "此站点暂不可用"
    };
    public string SiteUnavailableCause => SiteUnavailable is null || SiteUnavailable.Reason == "android-link-unavailable"
        ? string.Empty : "原因：" + SiteUnavailable.Cause;
    public string SiteUnavailableMessage => SiteUnavailable?.Message ?? string.Empty;
    public bool HasSiteTool => SelectedSite is { Tool: not SourceTool.None } site && !_services.Vod.UsePhone(site);
    // Keep the phone's catalog active. A desktop filter hiding the last card
    // does not mean the phone cannot show its menus.
    public bool ShowPhoneSettingsGuide => !IsLoading && SelectedSite is { Tool: SourceTool.Settings } site &&
        (_browseCards.Count == 0 ||
         _services.SiteLink.CurrentSession?.SupportsInteraction(Services.Link.LinkIdentity.Digest(site)) != true);
    public bool IsPushSite => SelectedSite?.Tool == SourceTool.Push;
    public bool ShowSpecialSiteJumpPage => HasSiteTool && Items.Count == 0 && !IsLoading;
    public bool ShowEmptyRepositoryState => ActiveRepository is null && Items.Count == 0 && !IsLoading && !ShowSpecialSiteJumpPage;

    public string SpecialSiteEyebrow => SelectedSite?.Tool switch
    {
        SourceTool.Settings => "SETTINGS · 应用设置与配置",
        SourceTool.CloudDrive => "CLOUD DRIVE · 网盘资源中心",
        SourceTool.Files => "LIBRARY · 本地与自建媒体库",
        SourceTool.Push => "PUSH & CAST · 推送与投屏接收",
        SourceTool.Market => "HUB · 网盘市场与扩展中心",
        _ => string.Empty
    };

    public string SpecialSiteTitle => SelectedSite?.Tool switch
    {
        SourceTool.Settings => "仓库设置与应用设置",
        SourceTool.CloudDrive => "个人网盘与云端媒体",
        SourceTool.Files => "本地文件与自建影视库",
        SourceTool.Push => "推送直链与投屏接收",
        SourceTool.Market => "网盘资源与应用扩展",
        _ => string.Empty
    };

    public string SpecialSiteSubtitle => SelectedSite?.Tool switch
    {
        SourceTool.Settings => "仓库提供的设置请在手机打开，或连接已授权的手机使用共享菜单。下方的电脑设置只管理本机应用和网盘账号。",
        SourceTool.CloudDrive => "此站点对应个人云盘浏览与授权配置。请前往「网盘」页面扫码登录或浏览夸克、阿里、UC、百度等云端资源，支持原画直播与多清晰度切换。",
        SourceTool.Files => "此站点对应本地文件、WebDAV、AList 或自建媒体库入口。请前往「自建影视库 / 本地媒体」页面统一管理与播放。",
        SourceTool.Push => "此站点用于接收外部视频直链、网盘分享链接或手机端投屏。可直接粘贴链接立即播放，或前往「投屏」开启局域网接收。",
        SourceTool.Market => "此站点是仓库内置的网盘合集、壁纸或应用工具入口。可直接前往「网盘」浏览云端资源，或在「设置」检查适配包与应用更新。",
        _ => string.Empty
    };

    internal static string GuideName(string? name, string fallback) =>
        !string.IsNullOrWhiteSpace(name) && Services.Link.LinkSyncPolicy.Text(name,64) &&
        !name.Any(c => c is '/' or '\\' or ':' or '?' or '#' or '=' or '%' or '@' or '<' or '>' ||
            char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
            ? name.Trim() : fallback;

    public string SpecialSiteOriginLabel => SelectedSite is { } site
        ? "来源站点：" + GuideName(site.Name,"当前站点")
        : string.Empty;

    public string SpecialSitePrimaryAction => SelectedSite?.Tool switch
    {
        SourceTool.Settings => "前往应用设置",
        SourceTool.CloudDrive => "打开网盘页面",
        SourceTool.Files => "打开自建影视库",
        SourceTool.Push => "粘贴并播放链接",
        SourceTool.Market => "打开网盘页面",
        _ => string.Empty
    };

    public string SpecialSiteSecondaryAction => SelectedSite?.Tool switch
    {
        SourceTool.Settings => "打开网盘账号",
        SourceTool.CloudDrive => "前往应用设置",
        SourceTool.Files => "前往应用设置",
        SourceTool.Push => "打开投屏接收",
        SourceTool.Market => "管理资源包与更新",
        _ => string.Empty
    };

    public bool HasSpecialSiteSecondaryAction => !string.IsNullOrEmpty(SpecialSiteSecondaryAction);

    public string SiteToolAction => SpecialSitePrimaryAction;
    [ObservableProperty] private string _detailStatus = string.Empty;
    [ObservableProperty] private SiteVerificationRequiredException? _detailVerification;

    internal bool CanVerifyDetail(SiteVerificationRequiredException challenge) =>
        !_disposed && !_detailCts.IsCancellationRequested && ReferenceEquals(challenge, DetailVerification) &&
        SelectedCard is { } card && Services.Link.LinkSync.SiteFor(_services, card.Item) is { } site &&
        site.Key == challenge.SiteKey && ReferenceEquals(_services.Vod.PhoneSession(site), _detailSession);

    internal Task RetryVerifiedDetailAsync(SiteVerificationRequiredException challenge)
    {
        if (!CanVerifyDetail(challenge) || SelectedCard is not { } card) return Task.CompletedTask;
        _services.Vod.InvalidateSiteCache(Services.Link.LinkSync.SiteFor(_services, card.Item));
        return SelectDetailAsync(card, refresh: true);
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLinkedNotice))]
    private VodItem? _linkedNotice;
    public bool HasLinkedNotice => LinkedNotice != null;

    internal Task ReloadLinkedNoticeAsync(VodItem notice) =>
        ReferenceEquals(notice, LinkedNotice) && SelectedCard is { } card && !_disposed &&
        card.SourceSite is { } site && _services.Vod.CurrentItem(site, notice)
            ? SelectDetailAsync(card, refresh:true) : Task.CompletedTask;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private string _typeFilter = "全部";
    [ObservableProperty] private string _yearFilter = "全部";
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private string _downloadStatus = string.Empty;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string _episodeFilter = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FindSourcesButtonText))]
    private bool _isFindingSources;
    [ObservableProperty] private string _autoSourceStatus = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FindSourcesButtonText))]
    private bool _hasAggregatedSources;
    public string FindSourcesButtonText => IsFindingSources ? "查找中…" : HasAggregatedSources ? "重新查找" : "查找片源";

    [RelayCommand]
    private Task FindSourcesAsync() => AggregateSourcesCoreAsync(forceRefresh: true);

    private void TriggerAutoAggregateSources(VodCardViewModel card, VodItem detail)
    {
        if (detail.LinkedTemporary) return;
        if (card.FromSearchSet)
        {
            _activeAggregationKey = BuildAggregationCacheKey(detail);
            HasAggregatedSources = true;
            AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : string.Empty;
            return;
        }
        if (!Services.Vod.Native.NativeVodProviderRouter.AllowsAutomaticTitleSearch(detail.SiteKey, card.SourceSite) ||
            string.IsNullOrWhiteSpace(detail.Name)) return;
        var workKey = BuildAggregationCacheKey(detail);
        if (workKey.Length == 0) return;

        // Switching between already-aggregated sources of the SAME show reuses the existing source list (0 requests).
        if (string.Equals(_activeAggregationKey, workKey, StringComparison.OrdinalIgnoreCase) && DetailSources.Count > 1)
        {
            HasAggregatedSources = true;
            AutoSourceStatus = $"已整合 {DetailSources.Count} 个片源";
            return;
        }

        if (_sourceAggregationCache.TryGetValue(workKey, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
        {
            _activeAggregationKey = workKey;
            MergeAggregatedCandidates(card, cached.Items);
            HasAggregatedSources = true;
            AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : string.Empty;
            return;
        }

        _ = AggregateSourcesCoreAsync(forceRefresh: false, targetCard: card, targetDetail: detail);
    }

    private void CancelSourceAggregationForPlayback()
    {
        try { _sourceAggCts.Cancel(); } catch (ObjectDisposedException) { }
        IsFindingSources = false;
        AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : string.Empty;
    }

    private async Task AggregateSourcesCoreAsync(bool forceRefresh, VodCardViewModel? targetCard = null, VodItem? targetDetail = null)
    {
        var card = targetCard ?? SelectedCard;
        var current = targetDetail ?? Detail;
        if (_disposed || card is null || current is null || current.LinkedTemporary || current.SiteKey == "local") return;
        if (IsFindingSources && !forceRefresh) return;

        var prevAgg = _sourceAggCts;
        var owner = new CancellationTokenSource();
        _sourceAggCts = owner;
        var ownerToken = owner.Token;
        try { prevAgg.Cancel(); prevAgg.Dispose(); } catch (ObjectDisposedException) { }

        var workKey = BuildAggregationCacheKey(current);
        _activeAggregationKey = workKey;
        IsFindingSources = true;
        AutoSourceStatus = "正在自动整合其他片源…";
        if (forceRefresh) DetailStatus = "";
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
        var hitGate = new object();
        var pendingHits = new List<VodItem>();
        void FlushPendingHits()
        {
            VodItem[] batch;
            lock (hitGate)
            {
                if (pendingHits.Count == 0) return;
                batch = pendingHits.ToArray();
                pendingHits.Clear();
            }
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_sourceAggCts, owner) || !ReferenceEquals(SelectedCard, card)) return;
                MergeAggregatedCandidates(card, batch);
                if (!ownerToken.IsCancellationRequested)
                    AutoSourceStatus = $"正在整合片源… 已找到 {DetailSources.Count} 个";
            });
        }
        var drainTask = Task.Run(async () =>
        {
            while (!drainCts.IsCancellationRequested)
            {
                try { await Task.Delay(300, drainCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                FlushPendingHits();
            }
        }, CancellationToken.None);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var candidates = await _services.SourceRecovery.FindAsync(current, limit: 8, onCandidateFound: hit =>
            {
                lock (hitGate) pendingHits.Add(hit);
            }, timeout.Token);
            if (_disposed || !ReferenceEquals(SelectedCard, card) || ownerToken.IsCancellationRequested || !ReferenceEquals(_sourceAggCts, owner)) return;

            MergeAggregatedCandidates(card, candidates);
            if (workKey.Length > 0)
            {
                if (_sourceAggregationCache.Count >= 32)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var expired in _sourceAggregationCache.Where(kv => kv.Value.Expires <= now).Select(kv => kv.Key).ToArray())
                        _sourceAggregationCache.Remove(expired);
                    if (_sourceAggregationCache.Count >= 32)
                        _sourceAggregationCache.Remove(_sourceAggregationCache.OrderBy(kv => kv.Value.Expires).First().Key);
                }
                _sourceAggregationCache[workKey] = (DateTimeOffset.UtcNow.AddMinutes(5), candidates);
            }

            HasAggregatedSources = true;
            AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : "暂未发现其他可用片源";
            if (forceRefresh)
                DetailStatus = candidates.Count > 0 ? "" : "未找到其他片源";
        }
        catch (OperationCanceledException)
        {
            if (forceRefresh && !ownerToken.IsCancellationRequested && ReferenceEquals(_sourceAggCts, owner) && ReferenceEquals(SelectedCard, card))
                DetailStatus = "换源检索超时，可稍后重试。";
        }
        catch (Exception ex)
        {
            if (forceRefresh && !ownerToken.IsCancellationRequested && ReferenceEquals(_sourceAggCts, owner) && ReferenceEquals(SelectedCard, card))
                DetailStatus = "换源检索失败：" + ex.Message;
            else
                Diagnostics.Log($"自动片源整合异常: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            try { drainCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await drainTask; } catch { }
            FlushPendingHits();
            if (!_disposed && ReferenceEquals(_sourceAggCts, owner) && ReferenceEquals(SelectedCard, card))
            {
                IsFindingSources = false;
                if (ownerToken.IsCancellationRequested)
                    AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : string.Empty;
            }
        }
    }

    private bool CurrentSource(VodCardViewModel card) =>
        !card.Item.LinkedTemporary && card.SourceSite is { } site &&
        ReferenceEquals(site,Services.Link.LinkSync.SiteFor(_services,card.Item)) &&
        card.SourceRevision == _services.Vod.CatalogRevision(site) && _services.Vod.CurrentItem(site,card.Item);

    private void MergeAggregatedCandidates(VodCardViewModel activeCard, IReadOnlyList<VodItem> candidates)
    {
        if (candidates.Count == 0) return;
        var existingBySite = DetailSources.ToDictionary(s => s.Item.SiteKey, StringComparer.OrdinalIgnoreCase);
        var updated = new List<VodCardViewModel>(DetailSources);
        var changed = false;
        foreach (var item in candidates)
        {
            if (item.LinkedTemporary || Services.Link.LinkSync.SiteFor(_services,item) is not { } source ||
                !_services.Vod.CurrentItem(source,item)) continue;
            if (existingBySite.TryGetValue(item.SiteKey, out var existing))
            {
                if (!existing.HasPreloadedDetail && existing.Item.Id == item.Id && !string.IsNullOrWhiteSpace(item.PlayUrl))
                {
                    existing.ReplaceItem(item);
                    existing.HasPreloadedDetail = true;
                    existing.DetailLoadedAt = Environment.TickCount64;
                    existing.ParsedEpisodes = null;
                }
                continue;
            }
            var vm = new VodCardViewModel(item, _services)
            {
                Poster = activeCard.Poster,
                Rating = activeCard.Rating,
                FromSearchSet = true,
                HasPreloadedDetail = !string.IsNullOrWhiteSpace(item.PlayUrl),
                DetailLoadedAt = Environment.TickCount64,
                SourceRevision = Services.Link.LinkSync.SiteFor(_services,item) is { } site ? _services.Vod.CatalogRevision(site) : 0
            };
            existingBySite[item.SiteKey] = vm;
            updated.Add(vm);
            changed = true;
        }
        if (!changed) return;
        var array = updated.ToArray();
        foreach (var source in array) source.MatchedSources = array;
        OnPropertyChanged(nameof(DetailSources));
        OnPropertyChanged(nameof(HasAlternateSources));
    }

    private static string BuildAggregationCacheKey(VodItem item)
    {
        var folded = MediaMatching.FoldTraditionalChinese(PlaybackParsing.CleanTitle(item.Name));
        var (baseTitle, season) = MediaMatching.ExtractBaseAndSeason(folded);
        var norm = Services.Vod.SearchScoring.Normalize(baseTitle);
        if (norm.Length == 0) return string.Empty;
        var year = item.Year.Length == 4 ? item.Year : string.Empty;
        return $"{norm}|s{season ?? 1}|{year}|{Services.Vod.SearchScoring.CanonicalType(item)}";
    }

    partial void OnEpisodeFilterChanged(string value) => UpdateEpisodes();

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            if (_recommendationsDirty) await LoadHomeAsync();
            return;
        }
        _initialized = true;
        await ReloadCoreAsync(allowFallback: true);
    }

    internal void UseRecommendationSource(bool preferDouban)
    {
        _preferDouban = preferDouban;
        _recommendationsDirty = true;
    }

    [RelayCommand]
    private Task<bool> ReloadAsync()
    {
        _services.Vod.InvalidateSiteCache(SelectedSite);
        return ReloadCoreAsync(allowFallback: false);
    }

    /// <summary>右键仓库切换按钮：强制重新拉取当前仓库配置并刷新点播内容。</summary>
    [RelayCommand]
    private async Task RefreshRepositoryAsync()
    {
        if (IsLoading) return;
        try
        {
            _refreshingRepository = true;
            StatusMessage = "正在刷新当前仓库…";
            await _services.Config.LoadAsync(true);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            StatusMessage = "刷新仓库失败：" + ex.Message;
            return;
        }
        finally
        {
            _refreshingRepository = false;
        }
        if (!ReferenceEquals(_loadedDocument, _services.Config.Current) ||
            _services.Config.ActiveRepositoryId != _loadedRepositoryId)
        {
            var reloaded = await ReloadCoreAsync(allowFallback: _services.Config.ActiveRepositoryId != _loadedRepositoryId);
            if (reloaded) StatusMessage = "已刷新当前仓库内容";
        }
        else
        {
            SyncRepositoriesFromConfig();
            StatusMessage = "已刷新当前仓库内容";
        }
    }

    [RelayCommand]
    private async Task SelectRepositoryAsync(SourceRepository? repository)
    {
        if (repository is null) return;
        if (string.Equals(repository.Id, _services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            await _services.Config.SelectRepositoryAsync(repository.Id);
        }
        catch (Exception ex)
        {
            StatusMessage = "切换仓库失败：" + ex.Message;
        }
    }

    private void SyncRepositoriesFromConfig()
    {
        Repositories.Clear();
        foreach (var repo in _services.Config.Repositories) Repositories.Add(repo);
        ActiveRepository = _services.Config.ActiveRepository;
        ActiveRepositoryName = ActiveRepository?.Name ?? Services.Configuration.SourceConfigService.EmptyRepositoryName;
        OnPropertyChanged(nameof(ShowEmptyRepositoryState));
    }

    private static string HomeSiteSettingKey(string repoId) => $"source.homeSite.{repoId}";

    private async Task<bool> ReloadCoreAsync(bool allowFallback)
    {
        var token = BeginRequest();
        _preparingSites = true;
        IsLoading = true;
        StatusMessage = "正在加载片源配置…";
        Diagnostics.Log("Vod reload started");
        try
        {
            var config = await _services.Config.LoadAsync(false, token);
            token.ThrowIfCancellationRequested();
            config = _services.Config.Current ?? config;
            SyncRepositoriesFromConfig();
            var repoId = _services.Config.ActiveRepositoryId;
            var previous = _loadedDocument;
            _loadedRepositoryId = repoId;
            _loadedDocument = config;
            if (previous != null && !ReferenceEquals(previous, config)) ResetRepositoryState(previous, config);
            var homeSite = (!allowFallback ? SelectedSite?.Key : null)
                ?? await _services.Database.GetSettingAsync(HomeSiteSettingKey(repoId), token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(config, _services.Config.Current)) return false;
            // Inspect each distinct route away from the UI thread. Do not publish
            // results from a previous selection if the source was refreshed mid-read.
            var router = _services.Vod;
            var snapshot = config.Sites.ToArray();
            object? stamp;
            CatalogAccess[] availability;
            do
            {
                stamp = LinkStamp;
                availability = await Task.Run(() => snapshot.Select(site =>
                {
                    token.ThrowIfCancellationRequested();
                    return router.PickerAccess(site);
                }).ToArray(), token);
            } while (!ReferenceEquals(stamp,LinkStamp));
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(config, _services.Config.Current)) return false;
            for (var i = 0; i < snapshot.Length; i++) snapshot[i].PickerAccess = availability[i];
            Diagnostics.Log($"Vod config loaded: repo={repoId}, {config.Sites.Count} sites");
            _suppressSelection = true;
            try
            {
                Sites.Clear();
                foreach (var site in snapshot) Sites.Add(site);
                var preferred = Sites.FirstOrDefault(site => site.Key == homeSite &&
                    (router.UsePhone(site) || site.Tool == SourceTool.None && !Services.Vod.Native.MyDriveVodProvider.Supports(site)));
                _preferredHome = preferred is { PickerAvailable: false } ? preferred : null;
                SelectedSite = preferred is { PickerAvailable: true } ? preferred
                    : AlternateHomeSites().FirstOrDefault()
                    ?? Sites.FirstOrDefault(site => site.PickerAvailable && site.Tool == SourceTool.None)
                    ?? Sites.FirstOrDefault(site => site.PickerAvailable) ?? Sites.FirstOrDefault();
            }
            finally { _suppressSelection = false; }
            if (SelectedSite is null)
            {
                _siteFilters.Reset();
                UpdateCategoryFilters(null);
                Categories.Clear();
                ReplaceItems([]);
                StatusMessage = _services.Config.ActiveRepository is null ? "请在「设置 → 片源」导入仓库。" : "当前仓库没有点播站点。";
                return false;
            }
            await LoadHomeAsync(allowFallback);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (OperationCanceledException ex)
        {
            // 链接令牌触发的超时取消不应把「The operation was canceled.」原文透出
            Diagnostics.Log($"片源加载取消: {ex.GetType().Name}");
            StatusMessage = "请求超时或已取消，请稍后重试。";
            return false;
        }
        catch (Exception ex) { StatusMessage = ex.Message; return false; }
        finally { if (!token.IsCancellationRequested) { _preparingSites = false; IsLoading = false; } }
    }

    public bool IsDiySite => SelectedSite is { } site && !_services.Vod.UsePhone(site) && Services.Vod.Native.DiyVodProvider.Supports(site);

    internal async Task SetDiyEndpointAsync(SourceSite site, string address)
    {
        if (!Services.Vod.Native.DiyVodProvider.Supports(site) || _disposed || site != SelectedSite) return;
        if (address.Length > 0 && Services.Vod.Native.DiyVodProvider.Normalize(address) is null)
            throw new ArgumentException("请填写公网 HTTPS 接口地址，去掉账号、参数和片段。");
        await _services.Database.SetSettingAsync(Services.Vod.Native.DiyVodProvider.Setting(site), address);
        _services.Vod.InvalidateSiteCache(site);
        if (!_disposed && site == SelectedSite) await LoadHomeAsync();
    }

    private async Task LoadHomeAsync(bool allowFallback = false)
    {
        if (_disposed || SelectedSite is not { } site) return;
        _preparingSites = false;
        var session = _homeSession = _services.Vod.PhoneSession(site);
        _recommendationsDirty = false;
        var token = BeginRequest();
        IsLoading = true;
        PendingVerification = null;
        SiteUnavailable = null;
        StatusMessage = $"正在读取 {site.Name}…";
        try
        {
            if (session == null && site.Tool is (SourceTool.Settings or SourceTool.CloudDrive or SourceTool.Push))
            {
                DisplayHome(site, new CmsResponse());
                StatusMessage = SpecialSiteTitle;
                return;
            }
            if (session == null && site.Tool is (SourceTool.Files or SourceTool.Market))
            {
                try
                {
                    var result = await _services.Vod.GetHomeAsync(site, token);
                    token.ThrowIfCancellationRequested();
                    DisplayHome(site, result);
                    if (result.List.Count == 0) StatusMessage = SpecialSiteTitle;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Diagnostics.Log($"特殊工具站点加载回退至功能跳转页 ({site.Key}): {ex.GetType().Name}");
                    DisplayHome(site, new CmsResponse());
                    StatusMessage = SpecialSiteTitle;
                }
                return;
            }
            // A known limitation wins over recommendations and disk cache.
            // Otherwise a restricted site may briefly show unrelated titles
            // or block behind the recommendations request before the notice.
            if (_services.Vod.CatalogNotice(site) is { } notice)
            {
                DisplayUnavailable(site, notice);
                return;
            }
            var custom = Services.Vod.Native.DiyVodProvider.Supports(site);
            if (session == null && (custom && Services.Vod.Native.DiyVodProvider.Normalize(
                    _services.Database.TryGetCachedSetting(Services.Vod.Native.DiyVodProvider.Setting(site))) is null ||
                Services.Vod.Native.PanSooVodProvider.Supports(site) &&
                    string.IsNullOrWhiteSpace(_services.Database.TryGetCachedSetting(Services.Vod.Native.PanSooVodProvider.Setting))))
            {
                DisplayHome(site, new CmsResponse());
                StatusMessage = custom ? "点击「设置接口」添加 CMS 地址。" : "请在设置的网盘页填写九七盘搜 API Key。";
                return;
            }
            var useSiteOnly = session != null || Services.Vod.Native.NativeVodProviderRouter.DynamicCatalog(site);
            allowFallback &= !useSiteOnly;
            var siteTask = ReadHomeResultAsync(site, allowFallback, token);
            var preferDouban = !useSiteOnly && (_preferDouban ?? await _services.Database.GetSettingAsync("vod.recommendations", token) == "1");
            var trendingTask = preferDouban ? ReadTrendingSafeAsync(token) : null;
            var searchOnly = Services.Vod.Native.NativeVodProviderRouter.IsSearchOnly(site);
            var cached = !searchOnly && !useSiteOnly ? await ReadHomeCacheAsync(site, allowFallback, token) : null;
            token.ThrowIfCancellationRequested();
            if (cached is { } cachedHome)
            {
                // 启动时先用本地缓存立即出内容（即使已过期），随后网络结果到达再静默替换：
                // 这样「打开就能用」，避免每次都等远端站点超时。
                DisplayHome(cachedHome.Site, cachedHome.Response, provisional: true);
                IsLoading = false;
                Diagnostics.Log($"Vod home from cache: {cachedHome.Site.Key}, fresh={cachedHome.IsFresh}, {cachedHome.Response.List.Count} items");
            }
            var selectedTrending = trendingTask is null ? null : await trendingTask;
            var (response, homeStatus, unavailable, verification) = await siteTask;
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(session,_services.Vod.PhoneSession(site))) return;
            PendingVerification = verification;
            if (unavailable is not null)
            {
                DisplayUnavailable(site, unavailable);
                return;
            }
            if (selectedTrending is { Count: > 0 })
            {
                token.ThrowIfCancellationRequested();
                foreach (var item in selectedTrending) item.SiteKey = site.Key;
                DisplayHome(site, new CmsResponse { List = selectedTrending.ToList(), Page = 1, PageCount = 1 }, true);
                IsLoading = false;
                var siteHome = response;
                if (siteHome is not null)
                {
                    _siteFilters.Reset(site,_services.Vod.PhoneSession(site),_services.Vod.CatalogRevision(site),siteHome.Filters);
                    foreach (var category in siteHome.Categories) Categories.Add(category);
                    UpdateCategoryFilters(SelectedCategory);
                    if (siteHome.List.Count > 0) _ = SaveHomeCacheAsync(site, siteHome, token);
                }
                return;
            }
            // 首选站点失败时，先尝试其它可用站点的首页（延续 1.1.9 行为），
            // 全部失败后才回退豆瓣推荐——否则每次启动都会被误判成“只能看豆瓣”。
            if (allowFallback && !searchOnly && (response is null || response.List.Count == 0 && response.Categories.Count == 0))
            {
                var alternate = await FindAvailableHomeAsync(site, token);
                token.ThrowIfCancellationRequested();
                if (alternate is { } available)
                {
                    site = available.Site;
                    response = available.Response;
                    _homeSession = _services.Vod.PhoneSession(site);
                    if (response.FromLinkedDevice != (_homeSession != null) ||
                        response.FromLinkedDevice && response.List.Any(item => !ReferenceEquals(item.LinkedCatalogSession,_homeSession)))
                    {
                        await LoadHomeAsync();
                        return;
                    }
                }
            }
            if (!useSiteOnly && (response is null || response.List.Count == 0 && response.Categories.Count == 0))
            {
                if (cached is { } previous && previous.Site.Key == site.Key && response is null)
                {
                    DisplayHome(previous.Site, previous.Response);
                    IsLoading = false;
                    return;
                }
                var trending = await (trendingTask ?? ReadTrendingSafeAsync(token));
                token.ThrowIfCancellationRequested();
                if (trending.Count > 0)
                {
                    foreach (var item in trending) item.SiteKey = site.Key;
                    var categories = response?.Categories ?? [];
                    DisplayHome(site, new CmsResponse { List = trending.ToList(), Categories = categories, Filters = response?.Filters ?? default,
                        Page = 1, PageCount = 1 }, true);
                    return;
                }
            }
            token.ThrowIfCancellationRequested();
            if (cached is { } fallback && (response is null || response.List.Count == 0 && response.Categories.Count == 0))
            {
                // 站点这次没取到内容：优先回退到本地缓存（哪怕已过期），
                // 不要直接把首页换成豆瓣推荐，否则用户会以为站点配置失效。
                DisplayHome(fallback.Site, fallback.Response);
                IsLoading = false;
                return;
            }
            if (response is null)
            {
                if (cached is null)
                {
                    DisplayHome(site, new CmsResponse());
                    StatusMessage = PendingVerification is not null ? PendingVerification.Message
                        : homeStatus switch
                        {
                            HttpStatusCode.Forbidden => "该站点拒绝访问（403）",
                            HttpStatusCode.PreconditionFailed => "站点拒绝当前请求（412）。请检查账号会话或切换线路。",
                            _ => "片源暂不可用"
                        };
                }
                return;
            }

            DisplayHome(site, response);
            Diagnostics.Log($"Vod home from network: {site.Key}, {response.List.Count} items");
            if (response.List.Count > 0) _ = SaveHomeCacheAsync(site, response, token);
            if (_browseCards.Count == 0 && Categories.FirstOrDefault(category => category.Id.Length > 0) is { } firstCategory)
            {
                _suppressSelection = true;
                try { SelectedCategory = firstCategory; UpdateCategoryFilters(firstCategory); }
                finally { _suppressSelection = false; }
                await LoadPageAsync(1, false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Diagnostics.Log($"读取首页失败 ({site.Key}): {ex}");
            if (!token.IsCancellationRequested)
            {
                DisplayHome(site, new CmsResponse());
                StatusMessage = ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden }
                    ? "该站点拒绝访问（403）" : "片源暂不可用";
            }
        }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    private void DisplayUnavailable(SourceSite site, Services.Vod.SiteUnavailableException notice)
    {
        DisplayHome(site, new CmsResponse());
        HasMore = false;
        PendingVerification = null;
        SiteUnavailable = notice;
        StatusMessage = SiteUnavailableTitle;
    }

    private async Task<(CmsResponse? Response, HttpStatusCode? Status, Services.Vod.SiteUnavailableException? Unavailable,
        SiteVerificationRequiredException? Verification)> ReadHomeResultAsync(SourceSite site, bool allowFallback, CancellationToken token)
    {
        try { return (await TryReadHomeAsync(site, allowFallback, token), null, null, null); }
        catch (Services.Vod.SiteUnavailableException ex) when (!token.IsCancellationRequested)
        {
            return (null, null, ex, null);
        }
        catch (SiteVerificationRequiredException ex)
        {
            Diagnostics.Log($"读取首页需要验证 ({site.Key}): {ex.Kind}");
            return (null, HttpStatusCode.Forbidden, null, ex);
        }
        catch (NotSupportedException ex) when (!token.IsCancellationRequested)
        {
            // Keep an unsupported adapter on the unified notice page instead of silently
            // replacing the selected site with Douban recommendations.
            Diagnostics.Log($"读取首页不支持 ({site.Key}): {ex.GetType().Name} - {ex.Message}");
            return (null, null, new Services.Vod.SiteUnavailableException(
                string.IsNullOrWhiteSpace(ex.Message) ? "此站点暂未提供可用的桌面适配。" : ex.Message), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException)
        {
            Diagnostics.Log($"读取首页失败 ({site.Key}): {ex.Message}");
            return (null, (ex as HttpRequestException)?.StatusCode, null, null);
        }
    }

    private async Task<IReadOnlyList<VodItem>> ReadTrendingSafeAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try { return await _services.Douban.GetTrendingAsync(deadline.Token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Diagnostics.Log($"推荐内容不可用: {ex.GetType().Name}");
            return [];
        }
    }

    private void DisplayHome(SourceSite site, CmsResponse response, bool fromDouban = false, bool provisional = false)
    {
        _suppressSelection = true;
        try
        {
        SelectedSite = site;
            _siteFilters.Reset(site,_services.Vod.PhoneSession(site),_services.Vod.CatalogRevision(site),response.Filters);
        var nextCategories = new List<VodCategory>(response.Categories.Count + 1);
        if ((fromDouban || !response.UsesFirstCategory) &&
            (response.List.Count > 0 || !response.FromLinkedDevice && response.Categories.Count > 0))
            nextCategories.Add(new VodCategory
            {
                Id = string.Empty,
                Name = fromDouban ? "豆瓣推荐" : response.HomeCategoryName is { Length: > 0 } name ? name : "推荐"
            });
        var account = !response.FromLinkedDevice && _services.Vod.UsesBilibiliAccount(site);
        nextCategories.AddRange(account
                ? response.Categories.Where(category => !Services.Vod.Native.BilibiliVodProvider.IsLoginCategory(category.Id))
                : response.Categories);
        if (account && nextCategories.Count > 0)
            nextCategories.Add(new VodCategory { Id = "peizhi", Name = "B 站账号" });

        var previousCategoryId = SelectedCategory?.Id;
        var sameCategories = Categories.Count == nextCategories.Count;
        for (var i = 0; sameCategories && i < nextCategories.Count; i++)
        {
            sameCategories = string.Equals(Categories[i].Id, nextCategories[i].Id, StringComparison.Ordinal)
                && string.Equals(Categories[i].Name, nextCategories[i].Name, StringComparison.Ordinal);
        }

        // 同站切回「最新影片」或缓存→网络刷新分类未变时，复用现有列表实例避免销毁重建导致胶囊闪烁/失锚
        if (!sameCategories)
        {
            Categories.Clear();
            foreach (var category in nextCategories) Categories.Add(category);
        }
        var preserved = sameCategories && previousCategoryId is not null
            ? Categories.FirstOrDefault(category => string.Equals(category.Id, previousCategoryId, StringComparison.Ordinal))
            : null;
        SelectedCategory = preserved ?? Categories.FirstOrDefault();
        UpdateCategoryFilters(SelectedCategory);
        }
        finally { _suppressSelection = false; }
        ReplaceItems(response.List);
        _page = 1;
        // Page two must wait for the definitive first page. A provisional home may even be a fallback site.
        HasMore = !provisional && response.PageCount > 1;
        StatusMessage = Items.Count > 0 ? "" : "暂无推荐";
        if (Items.Count > 0) Diagnostics.Log($"Vod home ready: {site.Key}, {Items.Count} items");
    }

    private IEnumerable<SourceSite> AlternateHomeSites()
    {
        foreach (var api in new[] { "csp_BttwooGuard", "csp_AueteGuard", "csp_Dm84Guard" })
            if (Sites.FirstOrDefault(site => site.PickerAvailable && site.Api.Equals(api, StringComparison.OrdinalIgnoreCase)) is { } site)
                yield return site;
        foreach (var site in Sites.Where(site => site.PickerAvailable && site.Type is 0 or 1 or 4))
            yield return site;
    }

    internal static CmsResponse? NormalizeHomeResponse(CmsResponse? response)
    {
        if (response is null || response.List.Count == 0) return response;
        var items = response.List.Where(item => !Services.Spider.SpiderVodClient.IsLoadingPlaceholderItem(item) &&
            !item.Id.StartsWith("pack-info:", StringComparison.Ordinal)).ToList();
        if (items.Count == response.List.Count) return response;
        if (items.Count == 0 && response.Categories.Count == 0) return null;
        return new CmsResponse
        {
            FromLinkedDevice = response.FromLinkedDevice,
            Categories = response.Categories,
            List = items,
            Page = response.Page,
            PageCount = response.PageCount,
            Total = response.Total == response.List.Count ? items.Count : response.Total,
            Filters = response.Filters,
            HomeCategoryId = response.HomeCategoryId, HomeCategoryName = response.HomeCategoryName
        };
    }

    private async Task<CmsResponse?> TryReadHomeAsync(SourceSite site, bool startup, CancellationToken token, TimeSpan? timeout = null,
        bool ignoreAdapterBoundary = false)
    {
        if (!startup) return NormalizeHomeResponse(await _services.Vod.GetHomeAsync(site, token));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // 首页候选站点可能较慢（比特首屏实测 >5s），启动路径给足时间，避免误判失败后回退豆瓣；
        // 真正的“快速可用”由上一次成功首页的本地缓存保证。
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(
            Services.Vod.Native.ChangZhangVodProvider.IsChangZhangApi(site.Api) ||
            Services.Vod.Native.GuaziScheduleProvider.Supports(site) || Services.Vod.Native.RenderedFeedProvider.Supports(site) ? 20 : 12));
        try { return NormalizeHomeResponse(await _services.Vod.GetHomeAsync(site, deadline.Token)); }
        catch (Exception ex) when (!token.IsCancellationRequested && (ignoreAdapterBoundary ||
            ex is not (Services.Vod.SiteUnavailableException or SiteVerificationRequiredException)))
        {
            Diagnostics.Log($"首页候选不可用 ({site.Key}): {ex.Message}");
            return null;
        }
    }

    private async Task<(SourceSite Site, CmsResponse Response)?> FindAvailableHomeAsync(SourceSite preferred, CancellationToken token)
    {
        using var remaining = CancellationTokenSource.CreateLinkedTokenSource(token);
        var candidates = AlternateHomeSites().Where(site => site.Key != preferred.Key).Take(3)
            .Select(async site => (Site: site, Response: await TryReadHomeAsync(site, true, remaining.Token, TimeSpan.FromSeconds(5),
                ignoreAdapterBoundary: true))).ToList();
        try
        {
            while (candidates.Count > 0)
            {
                var completed = await Task.WhenAny(candidates);
                candidates.Remove(completed);
                var (site, response) = await completed;
                if (response is { List.Count: > 0 }) return (site, response);
            }
            return null;
        }
        finally { await remaining.CancelAsync(); }
    }

    private async Task<(SourceSite Site, CmsResponse Response, bool IsFresh)?> ReadHomeCacheAsync(SourceSite site, bool includeAlternates, CancellationToken token)
    {
        var candidates = (includeAlternates
            ? new[] { site }.Concat(AlternateHomeSites().Where(other => other.Key != site.Key))
            : new[] { site }).ToArray();
        var keys = candidates.Select(HomeCatalogKey).ToArray();
        var entries = await _services.Database.GetMetadataAsync(keys, token);
        var now = DateTimeOffset.UtcNow;

        bool TryNormalize(string json, out CmsResponse? usable)
        {
            usable = null;
            try
            {
                if (JsonSerializer.Deserialize<CmsResponse>(json, JsonUtil.Options) is not { List.Count: > 0 } parsed ||
                    NormalizeHomeResponse(parsed) is not { List.Count: > 0 } normalized) return false;
                normalized.List = normalized.List.Select(Services.Vod.VodClientRouter.DesktopCard).ToList();
                usable = normalized;
                return true;
            }
            catch (JsonException) { return false; }
        }

        bool Eligible(SourceSite candidate) => !_services.Vod.UsePhone(candidate) &&
            !Services.Vod.Native.NativeVodProviderRouter.DynamicCatalog(candidate);

        for (var i = 0; i < candidates.Length; i++)
        {
            if (!Eligible(candidates[i]) || !entries.TryGetValue(keys[i], out var entry) || entry.ExpiresAt <= now) continue;
            if (TryNormalize(entry.Json, out var fresh)) return (candidates[i], fresh!, true);
        }
        for (var i = 0; i < candidates.Length; i++)
        {
            if (!Eligible(candidates[i]) || !entries.TryGetValue(keys[i], out var entry) || entry.ExpiresAt > now) continue;
            if (TryNormalize(entry.Json, out var stale)) return (candidates[i], stale!, false);
        }
        return null;
    }

    private async Task SaveHomeCacheAsync(SourceSite site, CmsResponse response, CancellationToken token)
    {
        // A live schedule can change within minutes. Do not restore yesterday's room assignments.
        if (response.FromLinkedDevice || Services.Vod.Native.NativeVodProviderRouter.DynamicCatalog(site) ||
            NormalizeHomeResponse(response) is not { List.Count: > 0 } normalized) return;
        response = normalized;
        try
        {
            var cached = new CmsResponse { Categories = response.Categories, List = response.List.Take(80).ToList(),
                PageCount = response.PageCount, Filters = response.Filters, HomeCategoryId = response.HomeCategoryId, HomeCategoryName = response.HomeCategoryName };
            await _services.Database.SaveMetadataAsync(HomeCatalogKey(site), JsonSerializer.Serialize(cached, JsonUtil.Options), DateTimeOffset.UtcNow.AddHours(12), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"首页缓存保存失败 ({site.Key}): {ex.Message}"); }
    }

    private static string HomeCatalogKey(SourceSite site) =>
        Services.Configuration.SourceConfigService.HomeCatalogKey(site);

    private async Task LoadCategoryAsync()
    {
        if (SelectedSite is null || SelectedCategory is null || _suppressSelection) return;
        if (SelectedCategory.Id.Length == 0) { await LoadHomeAsync(); return; }
        BeginRequest();
        await LoadPageAsync(1, false);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsLoading || !HasMore || SelectedSite is null || HasPendingVerification || _disposed) return;
        await LoadPageAsync(_page + 1, true);
    }

    private async Task LoadPageAsync(int page, bool append)
    {
        if (_disposed) return;
        var site = SelectedSite;
        if (site is null) return;
        var session = _services.Vod.PhoneSession(site);
        if (!ReferenceEquals(_homeSession,session)) { await LoadHomeAsync(); return; }
        var revision = _services.Vod.CatalogRevision(site);
        if (!_siteFilters.Current(site,session,revision)) { await LoadHomeAsync(); return; }
        var token = _cts.Token;
        IsLoading = true;
        if (!append) HasMore = false;
        _verifyPage = null;
        PendingVerification = null;
        SiteUnavailable = null;
        try
        {
            var filters = HasCategoryFilters ? VodCategoryFilterSet.Selected(CategoryFilters) : null;
            var category = SelectedCategory;
            var response = await _services.Vod.GetCategoryAsync(site, category?.Id ?? string.Empty, page, filters, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(site,SelectedSite) || !ReferenceEquals(category,SelectedCategory) ||
                revision != _services.Vod.CatalogRevision(site) || !ReferenceEquals(session,_services.Vod.PhoneSession(site)) ||
                response.FromLinkedDevice != (session != null) ||
                session != null && response.List.Any(item => !ReferenceEquals(item.LinkedCatalogSession,session))) return;
            var filterChange = category != null && _services.Vod.CanFilterCategory(site) &&
                _siteFilters.Merge(site,session,revision,category.Id,response.Filters);
            if (filterChange) UpdateCategoryFilters(category, filters);
            if (!append) _browseCards.Clear();
            var newCards = response.List
                .Where(item => !Services.Spider.SpiderVodClient.IsLoadingPlaceholderItem(item))
                .Select(item => new VodCardViewModel(item, _services)).ToList();
            if (append)
                newCards = PageWindow.NewRows(_browseCards, newCards, c =>
                (c.Item.SiteKey, string.IsNullOrWhiteSpace(c.Item.Id) ? c.Item.Name : c.Item.BrowseKey));
            _browseCards.AddRange(newCards);
            if (append && SortIndex == 0 && !filterChange)
            {
                AppendBrowseCards(newCards);
                if (_showSpotlight && !ShowGallery && Items.Count >= 7) RebuildShelf();
            }
            else
                ApplyBrowseFilters();
            _page = page;

            HasMore = newCards.Count > 0 && (response.PageCount == 0 || response.PageCount > page);
            StatusMessage = Items.Count > 0 ? "" : "该分类暂时没有内容";
            if (session != null && filterChange && !VodCategoryFilterSet.Matches(filters, CategoryFilters))
            {
                // The next request would otherwise append unfiltered results to this filtered page.
                HasMore = false;
                StatusMessage = "站点已更新可选条件，请重新筛选或打开分类。";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Services.Vod.SiteUnavailableException ex)
        {
            if (!token.IsCancellationRequested)
            {
                if (append) { HasMore = false; StatusMessage = ex.Message; }
                else DisplayUnavailable(site, ex);
            }
        }
        catch (SiteVerificationRequiredException ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(site, SelectedSite) &&
                ReferenceEquals(session, _services.Vod.PhoneSession(site)) && revision == _services.Vod.CatalogRevision(site))
            {
                _verifyPage = (ex, SelectedCategory, revision, page, append);
                PendingVerification = ex;
                StatusMessage = ex.Message;
            }
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested) StatusMessage = "请求超时或已取消，请稍后重试。";
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusMessage = ex.Message; }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    private async Task SelectDetailAsync(VodCardViewModel? card, bool refresh = false)
    {
        var previous = _detailCts;
        _detailCts = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        var token = _detailCts.Token;
        LinkedNotice = null;
        DetailVerification = null;
        if (card is null || card.Item.LinkedAction || card.Item.LinkedFolder)
        {
            _detailSession = null;
            try { _sourceAggCts.Cancel(); } catch (ObjectDisposedException) { }
            IsDetailLoading = false;
            IsFindingSources = false;
            HasAggregatedSources = false;
            AutoSourceStatus = string.Empty;
            TmdbOverlay = null;
            Detail = null;
            return;
        }

        var nextKey = BuildAggregationCacheKey(card.Item);
        if (card.FromSearchSet || !string.Equals(nextKey, _activeAggregationKey, StringComparison.OrdinalIgnoreCase))
        {
            try { _sourceAggCts.Cancel(); } catch (ObjectDisposedException) { }
            IsFindingSources = false;
            HasAggregatedSources = false;
            AutoSourceStatus = string.Empty;
        }

        var previousSelection = refresh && SelectedLine is { } priorLine && CurrentEpisode is { } priorEpisode
            ? new PlaybackRequest { Lines = [priorLine], EpisodeIndex = priorLine.Episodes.IndexOf(priorEpisode),
                StartPositionMs = _resumePositionMs } : null;
        var site = Services.Link.LinkSync.SiteFor(_services,card.Item);
        var requestedPart = site?.IsPersonalBilibili == true ? card.Item.BilibiliRequestedPart : null;
        var session = _detailSession = site is null ? null : _services.Vod.PhoneSession(site);
        var sameSite = site is not null && ReferenceEquals(site, card.SourceSite);
        var startedRevision = site is null ? 0 : _services.Vod.CatalogRevision(site);
        var freshSearch = sameSite && card.SearchLoadedAt != 0 &&
            Environment.TickCount64 - card.SearchLoadedAt < 45_000 &&
            _services.Vod.HasSearchPlayback(site!, card.Item, card.SourceRevision);
        var canReuse = !refresh && (freshSearch || card.HasPreloadedDetail && !string.IsNullOrWhiteSpace(card.Item.PlayUrl) &&
            (site is null && card.Item.IsLocalSelection ||
            sameSite && card.SourceRevision == _services.Vod.CatalogRevision(site!) && card.DetailLoadedAt > 0 &&
                (!card.Item.FromLinkedDevice && session == null && !Services.Vod.Native.NativeVodProviderRouter.DynamicCatalog(site!) &&
                    Environment.TickCount64 - card.DetailLoadedAt < 240_000 ||
                card.Item.FromLinkedDevice && session is not null && ReferenceEquals(session, card.Item.LinkedCatalogSession) &&
                    Environment.TickCount64 - card.DetailLoadedAt < 180_000)));
        IsDetailLoading = !canReuse;
        DetailStatus = string.Empty;
        if (!IsDownloading) DownloadStatus = string.Empty;
        TmdbOverlay = null;
        Detail = card.Item.Copy();
        Lines.Clear();
        SelectedLine = null;
        Episodes.Clear();
        EpisodeFilter = string.Empty;
        ReverseEpisodes = false;
        IsFavorite = false;
        CurrentEpisode = null;
        PrimaryPlayText = "播放";
        _resumePositionMs = 0;
        if (!refresh) DetailRequested?.Invoke(this, EventArgs.Empty);
        try
        {
            if (card.Item.SiteKey == "local" && !card.Item.IsLocalSelection)
                throw new InvalidDataException("无法确认本地文件，请从本地媒体重新打开。");
            _ = card.LoadVisualAsync(true);
            if ((card.Item.LinkedSiteDigest ?? card.Item.LibrarySiteDigest) is { } digest &&
                (site is null || Services.Link.LinkIdentity.Digest(site) != digest))
                throw new InvalidDataException("无法唯一确认原仓库，请检查片源配置。");
            Services.Link.LinkSync.BindLibraryItem(_services,site,card.Item);
            // Parallelize DB favorite/history lookups alongside detail fetch so first paint is never stalled serially.
            var initialDbKey = DatabaseKey(card.Item);
            var favoriteTask = !string.IsNullOrEmpty(card.Item.Id) && !card.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase)
                ? _services.Database.IsVodFavoriteAsync(card.Item, token)
                : Task.FromResult(false);
            var historyTask = !string.IsNullOrEmpty(card.Item.Id) && !card.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase)
                ? _services.Database.GetVodHistoryAsync(card.Item, token)
                : Task.FromResult<HistoryEntry?>(null);

            VodItem detail;
            Task<IReadOnlyList<VodItem>>? related = null;
            if (canReuse)
            {
                // 0ms switch when selecting an already-aggregated or cached alternate source.
                detail = card.Item.Copy();
            }
            else if (card.Item.IsLocalSelection && Path.IsPathFullyQualified(card.Item.Id))
            {
                detail = await ReadLocalDetailAsync(card.Item, token);
            }
            else if (card.Item.LinkedTitle || !card.Item.FromLinkedDevice &&
                card.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase))
                detail = card.Item.Copy();
            else if (site is null)
                detail = card.Item.Copy();
            else
                detail = await ReadDetailWithFallbackAsync(site, card, token);

            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(SelectedCard,card)) return;
            if (detail.LinkedAction || detail.LinkedTitle)
            {
                if (site == null || !ReferenceEquals(site,Services.Link.LinkSync.SiteFor(_services,detail)) ||
                    !_services.Vod.CurrentItem(site,detail) || !ReferenceEquals(session,detail.LinkedCatalogSession) ||
                    startedRevision != _services.Vod.CatalogRevision(site))
                    throw new InvalidDataException("手机目录已变化，请重新打开。");
                if (detail.LinkedAction)
                {
                    LinkedNotice = detail;
                    DetailStatus = "本站需要先完成交互。请核对操作，再重新读取详情。";
                    return;
                }
            }
            if (detail.LinkedTitle || !card.Item.FromLinkedDevice &&
                card.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase))
            {
                // A standalone recommendation has no playable id. One search supplies both
                // the first usable detail and its alternatives. Do not wait on the slowest site.
                var first = new TaskCompletionSource<VodItem>(TaskCreationOptions.RunContinuationsAsynchronously);
                related = _services.SourceRecovery.FindAsync(detail, 8, hit => first.TrySetResult(hit), token);
                await Task.WhenAny(first.Task, related);
                token.ThrowIfCancellationRequested();
                if (first.Task.IsCompletedSuccessfully) detail = await first.Task;
                else
                {
                    var available = await related;
                    detail = available.Count > 0 ? available[0] : throw new InvalidDataException("当前没有匹配的可播放线路。");
                }
                if (!ReferenceEquals(SelectedCard, card)) return;
                card.FromSearchSet = true;
                card.MatchedSources = [card];
            }
            if (detail.LinkedAction) throw new InvalidDataException("请从站点菜单打开此操作。");
            var hasUnexpandedCloud = !detail.FromLinkedDevice && detail.SiteKey != "local" &&
                Services.Cloud.CloudDriveService.ContainsUnexpandedShareUrl(detail.PlayUrl);
            token.ThrowIfCancellationRequested();
            var initialLines = canReuse && card.ParsedEpisodes is { } cached && cached.From == detail.PlayFrom && cached.Urls == detail.PlayUrl
                ? cached.Lines : await ParseDetailLinesAsync(detail, token);
            var hasDirectLines = hasUnexpandedCloud &&
                initialLines.Any(line => line.Episodes.Any(ep => !Services.Cloud.CloudDriveService.ContainsUnexpandedShareUrl(ep.Url)));

            // If ONLY cloud share links exist, expand synchronously before painting lines;
            // if direct playable lines already exist, paint them immediately and expand cloud shares progressively!
            if (hasUnexpandedCloud && !hasDirectLines)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card)) return;
                Detail = detail.Copy();
                detail = await _services.Cloud.ExpandAsync(detail, token);
                initialLines = await ParseDetailLinesAsync(detail, token);
                hasUnexpandedCloud = false;
            }

            if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card)) return;
            if (site is not null && (startedRevision != _services.Vod.CatalogRevision(site) ||
                !ReferenceEquals(session,_services.Vod.PhoneSession(site)) ||
                !ReferenceEquals(site, Services.Link.LinkSync.SiteFor(_services,card.Item))) ||
                detail.FromLinkedDevice && (Services.Link.LinkSync.SiteFor(_services,detail) is not { } linkedSite ||
                    !_services.Vod.CurrentItem(linkedSite,detail)))
            {
                DetailStatus = "片源已更新，请重新打开";
                return;
            }
            if (detail.FromLinkedDevice && detail.SiteKey == card.Item.SiteKey && detail.Id == card.Item.Id)
                detail.LinkedSiteDigest ??= card.Item.LinkedSiteDigest;
            Services.Link.LinkSync.BindLibraryItem(_services,Services.Link.LinkSync.SiteFor(_services,detail),detail);
            card.ReplaceItem(detail);
            _detailSession = detail.LinkedCatalogSession;
            card.HasPreloadedDetail = !string.IsNullOrWhiteSpace(detail.PlayUrl) && !hasUnexpandedCloud;
            if (!canReuse || card.DetailLoadedAt == 0)
                card.DetailLoadedAt = freshSearch ? 0 : Environment.TickCount64;
            if (card.SourceSite is { } loadedSite)
                card.SourceRevision = _services.Vod.CatalogRevision(loadedSite);
            card.ParsedEpisodes = card.HasPreloadedDetail ? (detail.PlayFrom, detail.PlayUrl, initialLines) : null;
            if (detail.SiteKey == "local") _ = card.LoadVisualAsync(true);
            Detail = detail;
            ApplyParsedLines(initialLines);
            if (detail.TypeName != "音乐" && string.IsNullOrEmpty(detail.Lyrics))
                _ = ApplyTmdbOverlayAsync(detail, card, token);

            var finalDbKey = DatabaseKey(detail);
            var historyEntry = finalDbKey == initialDbKey
                ? await historyTask
                : await _services.Database.GetVodHistoryAsync(detail, token);
            var isFav = finalDbKey == initialDbKey
                ? await favoriteTask
                : await _services.Database.IsVodFavoriteAsync(detail, token);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card)) return;

            if (site?.IsPersonalBilibili == true) ApplyBilibiliHistory(detail, historyEntry, requestedPart);
            else ApplyHistoryEntry(historyEntry);
            if (previousSelection != null && Services.Link.LinkSync.ResumeEpisode(previousSelection,initialLines) is { } preserved)
            {
                SelectedLine = Lines[preserved.Line];
                CurrentEpisode = SelectedLine.Episodes[preserved.Episode];
                _resumePositionMs = previousSelection.StartPositionMs;
                PrimaryPlayText = _resumePositionMs > 0 ? "继续观看" : "播放";
            }
            IsFavorite = isFav;
            if (Lines.Count == 0 && detail.FromLinkedDevice)
            {
                DetailStatus = "手机未提供可在电脑播放的线路。请在手机检查站点授权，或手动选择其他片源。";
                return;
            }
            if (Lines.Count == 0 && Services.Vod.Native.NativeVodProviderRouter.CatalogPage(card.SourceSite, detail) is null)
                DetailStatus = "本站暂无播放线路";
            else if (detail.LinkedTemporary)
                DetailStatus = "此文件使用手机临时标识，离开当前连接后请重新打开目录。不会保存收藏和进度。";

            if (hasUnexpandedCloud)
                _ = ExpandCloudSharesProgressivelyAsync(card, detail, token);

            TriggerAutoAggregateSources(card, detail);
            if (related is not null) _ = FinishMetaSourcesAsync(card, related, _sourceAggCts, token);
        }
        catch (OperationCanceledException) { }
        catch (SiteVerificationRequiredException ex)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card) || site?.Key != ex.SiteKey) return;
            DetailVerification = ex;
            DetailStatus = ex.Message;
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) DetailStatus = ex.Message; }
        finally
        {
            if (!token.IsCancellationRequested && ReferenceEquals(SelectedCard, card)) IsDetailLoading = false;
        }
    }

    private async Task ApplyTmdbOverlayAsync(VodItem source, VodCardViewModel card, CancellationToken token)
    {
        try
        {
            var result = await _services.Tmdb.GetDetailAsync(source, token).ConfigureAwait(false);
            _dispatcher.TryEnqueue(() =>
            {
                if (result is null || token.IsCancellationRequested || _disposed || !ReferenceEquals(SelectedCard, card)) return;
                if (!string.Equals(Detail?.Id, source.Id, StringComparison.Ordinal) ||
                    !string.Equals(Detail?.SiteKey, source.SiteKey, StringComparison.Ordinal)) return;
                TmdbOverlay = result;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"TMDB 详情增强失败: {ex.GetType().Name}"); }
    }

    private static Task<List<PlaybackLine>> ParseDetailLinesAsync(VodItem detail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return detail.PlayUrl is { Length: >= 8192 }
            ? Task.Run(() => PlaybackParsing.ParseLines(detail), token)
            : Task.FromResult(PlaybackParsing.ParseLines(detail));
    }

    private void ApplyParsedLines(IReadOnlyList<PlaybackLine> parsed)
    {
        var previous = SelectedLine;
        var previousLineName = previous?.Name;
        var episode = CurrentEpisode;
        Lines.Clear();
        foreach (var line in parsed) Lines.Add(line);
        _suppressSelection = true;
        try { SelectedLine = (previousLineName is not null ? Lines.FirstOrDefault(l => l.Name == previousLineName) : null) ?? Lines.FirstOrDefault(); }
        finally { _suppressSelection = false; }
        UpdateEpisodes();
        var matched = WatchedEpisode.Match(previous, episode, SelectedLine);
        CurrentEpisode = matched ?? FirstOrderedEpisode;
        if (matched is null)
        {
            _resumePositionMs = 0;
            PrimaryPlayText = "播放";
        }
    }

    private async Task ExpandCloudSharesProgressivelyAsync(VodCardViewModel card, VodItem detail, CancellationToken token)
    {
        try
        {
            var expanded = await _services.Cloud.ExpandAsync(detail.Copy(), token);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card)) return;
            var expandedLines = await ParseDetailLinesAsync(expanded, token);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card)) return;
            card.ReplaceItem(expanded);
            card.HasPreloadedDetail = !string.IsNullOrWhiteSpace(expanded.PlayUrl);
            card.DetailLoadedAt = Environment.TickCount64;
            card.ParsedEpisodes = card.HasPreloadedDetail ? (expanded.PlayFrom, expanded.PlayUrl, expandedLines) : null;
            Detail = expanded;
            ApplyParsedLines(expandedLines);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"渐进网盘线路展开失败: {ex.GetType().Name} {ex.Message}"); }
    }

    public void OpenFavorite(VodItem item) => SelectedCard = new VodCardViewModel(item, _services);

    private async Task<VodItem> ReadLocalDetailAsync(VodItem item, CancellationToken token)
    {
        var request = Services.Library.LocalMediaService.CreateRequest(item.Id);
        var description = await _services.LocalArtwork.ReadAsync(item.Id, item.Name, token);
        var detail = item.Copy();
        detail.Name = description.Title;
        detail.Picture = description.Picture.Length > 0 ? description.Picture : item.Picture;
        detail.Year = description.Year;
        detail.Content = description.Summary;
        detail.DoubanId = description.SubjectId;
        detail.TypeName = request.IsMusic ? "音乐" : "视频";
        detail.PlayFrom = "本地文件";
        detail.PlayUrl = Services.Library.LocalMediaService.DetailPlayUrl(request.Url);
        return detail;
    }

    private void ApplyBilibiliHistory(VodItem detail, HistoryEntry? local, string? requested)
    {
        var account = _services.BilibiliAccount;
        if (account.PrivateMode) local = null;
        var remote = account.Recent(detail.Id, local?.UpdatedAt ?? DateTimeOffset.MinValue);
        string? previous = null;
        if (remote == null && local != null)
        {
            try
            {
                if (local.ReadRequest() is { } saved && saved.SiteKey == detail.SiteKey && saved.VodId == detail.Id &&
                    Services.Vod.Native.BilibiliVodProvider.ValidLibraryPlayback(saved))
                    previous = saved.Url;
            }
            catch (JsonException) { }
        }
        if (requested == null && remote == null && local == null) requested = detail.BilibiliRequestedPart;
        if (requested == null && remote == null && local == null)
        {
            CurrentEpisode = FirstOrderedEpisode;
            return;
        }
        bool Matches(string address) => remote?.Matches(address) ?? (previous != null && previous == address);
        var choices = SelectedLine?.Episodes.Where(episode => requested != null ? episode.Url == requested : Matches(episode.Url))
            .Take(2).ToArray();
        if (choices is not { Length: 1 })
        {
            CurrentEpisode = null;
            PrimaryPlayText = "请选择分集";
            DetailStatus = "无法确认原 B 站分集，请手动选择或重新打开视频。";
            return;
        }
        CurrentEpisode = choices[0];
        if (!Matches(CurrentEpisode.Url)) return;
        var position = remote?.PositionMs ?? local?.PositionMs ?? 0;
        var duration = remote?.DurationMs ?? local?.DurationMs ?? 0;
        var complete = duration > 0 && position >= duration;
        _resumePositionMs = complete ? 0 : HistoryEntry.ResumePosition(position, duration);
        PrimaryPlayText = complete ? "重新播放" : _resumePositionMs > 0 ? "继续观看" : "播放";
    }

    private void ApplyHistoryEntry(HistoryEntry? entry)
    {
        CurrentEpisode = FirstOrderedEpisode;
        if (entry is null) return;
        PlaybackRequest? saved;
        try { saved = JsonSerializer.Deserialize<PlaybackRequest>(entry.RequestJson, JsonUtil.Options); }
        catch (JsonException ex)
        {
            Diagnostics.Log($"播放记录格式无效: {ex.GetType().Name}");
            return;
        }
        if (saved is null) return;
        if ((saved.LinkedSiteDigest ?? saved.Item?.LinkedSiteDigest) is { } digest)
        {
            if (SelectedCard?.SourceSite is not { } site ||
                !ReferenceEquals(site,Services.Link.LinkSync.BoundSite(_services,saved.SiteKey,digest)) ||
                Services.Link.LinkSync.ResumeEpisode(saved,Lines) is not { } pick) return;
            saved.LineIndex = pick.Line;
            saved.EpisodeIndex = pick.Episode;
        }
        else if (WatchedEpisode.Capture(saved, entry.PositionMs, entry.DurationMs, entry.UpdatedAt) is { } checkpoint)
        {
            var available = saved.Copy();
            available.Lines = Lines.ToList();
            if (checkpoint.CreateResumeRequest(available) is not { } matched) return;
            saved = matched;
        }
        if (Lines.ElementAtOrDefault(saved.LineIndex) is { } line && !ReferenceEquals(SelectedLine, line))
        {
            _suppressSelection = true;
            try { SelectedLine = line; }
            finally { _suppressSelection = false; }
            UpdateEpisodes();
        }
        if (SelectedLine?.Episodes.ElementAtOrDefault(saved.EpisodeIndex) is not { } target) return;
        CurrentEpisode = target;
        _resumePositionMs = HistoryEntry.ResumePosition(entry.PositionMs, entry.DurationMs);
        if (_resumePositionMs > 0) PrimaryPlayText = "继续观看";
    }

    private async Task<VodItem> ReadDetailWithFallbackAsync(SourceSite site, VodCardViewModel card, CancellationToken token)
    {
        try
        {
            var detail = await _services.Vod.GetCardDetailAsync(site,card.Item,token);
            return ReferenceEquals(card.SourceSite, site)
                ? Services.Vod.VodClientRouter.CompleteDetail(site, card.Item.Id, detail, card.Item) : detail;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or SiteVerificationRequiredException) && card.Item.PlayUrl.Length > 0 &&
            ReferenceEquals(card.SourceSite, site) && card.SourceRevision == _services.Vod.CatalogRevision(site) &&
            !_services.Vod.UsePhone(site) && !card.Item.FromLinkedDevice && card.SearchLoadedAt == 0)
        {
            return card.Item.Copy();
        }
    }

    private async Task FinishMetaSourcesAsync(VodCardViewModel card, Task<IReadOnlyList<VodItem>> results,
        CancellationTokenSource owner, CancellationToken token)
    {
        try
        {
            var sources = await results;
            if (_disposed || token.IsCancellationRequested || !ReferenceEquals(SelectedCard, card) ||
                !ReferenceEquals(owner, _sourceAggCts)) return;
            MergeAggregatedCandidates(card, sources);
            AutoSourceStatus = DetailSources.Count > 1 ? $"已整合 {DetailSources.Count} 个片源" : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"片单其他来源加载失败: {ex.GetType().Name}"); }
    }

    partial void OnTypeFilterChanged(string value) => ApplyBrowseFilters();
    partial void OnYearFilterChanged(string value) => ApplyBrowseFilters();
    partial void OnSortIndexChanged(int value) => ApplyBrowseFilters();

    /// <summary>「全部」与空串都视为不过滤年份。</summary>
    private string NormalizedYearFilter()
    {
        var year = YearFilter.Trim();
        return year is "" or "全部" ? string.Empty : year;
    }

    private void UpdateActiveFilterCount()
    {
        var count = CategoryFilters.Count(filter => !string.IsNullOrEmpty(filter.Selected.Value));
        if (!HasCategoryFilters)
        {
            if (TypeFilter is not "全部") count++;
            if (NormalizedYearFilter().Length > 0) count++;
            if (SortIndex > 0) count++;
        }
        ActiveFilterCount = count;
    }

    /// <summary>一键清除全部客户端与服务端筛选条件。</summary>
    [RelayCommand]
    private void ResetFilters()
    {
        _suppressSelection = true;
        try
        {
            TypeFilter = "全部";
            YearFilter = "全部";
            SortIndex = 0;
            foreach (var filter in CategoryFilters)
                if (!string.IsNullOrEmpty(filter.Selected.Value)) filter.Selected = filter.Default;
        }
        finally { _suppressSelection = false; }
        if (HasCategoryFilters) _ = LoadCategoryAsync();
        else ApplyBrowseFilters();
        UpdateActiveFilterCount();
    }

    private void AppendBrowseCards(IEnumerable<VodCardViewModel> newCards)
    {
        var added = new List<VodCardViewModel>();
        if (HasCategoryFilters)
        {
            foreach (var card in newCards) { Items.Add(card); ShelfItems.Add(card); added.Add(card); }
            _services.Images.Prefetch(added.Select(c => c.Item.BestPicture), maxCount: 16);
            return;
        }
        var year = NormalizedYearFilter();
        foreach (var card in newCards)
        {
            if (Services.Vod.SearchScoring.MatchesType(card.Item, TypeFilter) &&
                (year.Length == 0 || card.Item.Year.Contains(year, StringComparison.Ordinal)))
            {
                Items.Add(card);
                ShelfItems.Add(card);
                added.Add(card);
            }
        }
        if (added.Count > 0) _services.Images.Prefetch(added.Select(c => c.Item.BestPicture), maxCount: 16);
    }

    private void ApplyBrowseFilters()
    {
        UpdateActiveFilterCount();
        if (HasCategoryFilters)
        {
            ReplaceCards(_browseCards);
            return;
        }
        var year = NormalizedYearFilter();
        var filtered = _browseCards
            .Where(card => Services.Vod.SearchScoring.MatchesType(card.Item, TypeFilter))
            .Where(card => year.Length == 0 || card.Item.Year.Contains(year, StringComparison.Ordinal));
        ReplaceCards(SortIndex switch
        {
            1 => filtered.OrderByDescending(card => card.Item.Year),
            2 => filtered.OrderByDescending(card => double.TryParse(card.Item.Rating, System.Globalization.CultureInfo.InvariantCulture, out var score) ? score : 0d),
            _ => filtered
        });
    }

    private void NotifySpecialSiteProperties()
    {
        OnPropertyChanged(nameof(IsDiySite));
        OnPropertyChanged(nameof(HasSiteTool));
        OnPropertyChanged(nameof(ShowPhoneSettingsGuide));
        OnPropertyChanged(nameof(IsPushSite));
        OnPropertyChanged(nameof(ShowSpecialSiteJumpPage));
        OnPropertyChanged(nameof(SpecialSiteEyebrow));
        OnPropertyChanged(nameof(SpecialSiteTitle));
        OnPropertyChanged(nameof(SpecialSiteSubtitle));
        OnPropertyChanged(nameof(SpecialSiteOriginLabel));
        OnPropertyChanged(nameof(SpecialSitePrimaryAction));
        OnPropertyChanged(nameof(SpecialSiteSecondaryAction));
        OnPropertyChanged(nameof(HasSpecialSiteSecondaryAction));
        OnPropertyChanged(nameof(SiteToolAction));
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPhoneSettingsGuide));
        OnPropertyChanged(nameof(ShowSpecialSiteJumpPage));
        OnPropertyChanged(nameof(ShowEmptyRepositoryState));
        OnPropertyChanged(nameof(ShowSiteUnavailablePage));
    }

    partial void OnSelectedSiteChanged(SourceSite? value)
    {
        SiteUnavailable = null;
        NotifySpecialSiteProperties();
        if (!_disposed && _initialized && !_suppressSelection && value is not null)
        {
            _preferredHome = null;
            if (value.Tool == SourceTool.None)
                _lastContentSite = value;
            _siteFilters.Reset();
            UpdateCategoryFilters(null);
            if (value.Tool == SourceTool.None)
                _ = _services.Database.SetSettingAsync(HomeSiteSettingKey(_services.Config.ActiveRepositoryId), value.Key);
            _ = LoadHomeAsync();
        }
    }

    internal void PlayPushedLink(Uri uri)
    {
        _play(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = uri.Host, Url = uri.AbsoluteUri, SiteKey = SelectedSite?.Key ?? "",
            Subtitle = "推送接收", IsMusic = AudioMedia.IsAudio(uri.AbsoluteUri)
        });
    }

    partial void OnSelectedCategoryChanged(VodCategory? value)
    {
        foreach (var category in Categories) category.IsSelected = ReferenceEquals(category, value);
        if (!_suppressSelection) UpdateCategoryFilters(value);
        if (_initialized && !_suppressSelection && value is not null) _ = LoadCategoryAsync();
    }

    private void UpdateCategoryFilters(VodCategory? category, IReadOnlyDictionary<string,string>? previous = null)
    {
        var site = SelectedSite;
        var available = site != null && category != null &&
            _siteFilters.Current(site,_services.Vod.PhoneSession(site),_services.Vod.CatalogRevision(site)) &&
            _services.Vod.CanFilterCategory(site);
        var choices = _siteFilters.Open(available ? category?.Id : null, () =>
        {
            if (_disposed || _stopping || _suppressSelection || site == null ||
                !ReferenceEquals(site,SelectedSite) || !ReferenceEquals(category,SelectedCategory) ||
                !_siteFilters.Current(site,_services.Vod.PhoneSession(site),_services.Vod.CatalogRevision(site))) return;
            UpdateActiveFilterCount();
            _ = LoadCategoryAsync();
        }, previous);
        CategoryFilters.Clear();
        foreach (var choice in choices) CategoryFilters.Add(choice);
        OnPropertyChanged(nameof(HasCategoryFilters));
        UpdateActiveFilterCount();
    }

    partial void OnSelectedCardChanged(VodCardViewModel? value) => _ = SelectDetailAsync(value);

    partial void OnSelectedLineChanged(PlaybackLine? value)
    {
        if (!_suppressSelection)
        {
            _resumePositionMs = 0;
            PrimaryPlayText = "播放";
            EpisodeFilter = string.Empty;
            UpdateEpisodes();
            CurrentEpisode = FirstOrderedEpisode;
        }
    }

    internal Episode? FirstOrderedEpisode=>OrderedEpisodes.Count>0 ? OrderedEpisodes[0] : null;
    internal EpisodeOrderTarget? OrderTarget { get; private set; }
    public IReadOnlyList<Episode> OrderedEpisodes { get; private set; } = [];
    private void OrderChanged(string key) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed || OrderTarget?.Work!=key) return;
        // Keep an actual checkpoint. Only an unplayed default follows a new first episode.
        UpdateEpisodes();
        if (_resumePositionMs==0 && PrimaryPlayText=="播放") CurrentEpisode=FirstOrderedEpisode;
    });
    private void UpdateEpisodes()
    {
        if (Detail is not { } detail || SelectedLine is not { } line)
        {
            OrderTarget=null;
            OrderedEpisodes=[];
        }
        else
        {
            if (!ReferenceEquals(OrderTarget?.Line,line))
            {
                var digest=detail.LinkedSiteDigest;
                if (digest==null && SelectedCard?.SourceSite is { } site) digest=Services.Link.LinkIdentity.Digest(site);
                OrderTarget=EpisodeOrderTarget.Create(digest,detail.SiteKey,detail.Id,Lines,line);
            }
            OrderedEpisodes=OrderTarget?.Read(_services.Database).Rows ?? line.Episodes;
        }
        OnPropertyChanged(nameof(OrderedEpisodes));
        Episodes.Replace(EpisodeCollection.Filter(OrderedEpisodes,EpisodeFilter,ReverseEpisodes));
    }

    [RelayCommand]
    private void PlayEpisode(Episode? episode)
    {
        if (CreatePlaybackRequest(episode) is { } request) _play(request);
    }

    private PlaybackRequest? CreatePlaybackRequest(Episode? episode)
    {
        if (episode is null || Detail is null || Detail.LinkedAction || SelectedLine is null) return null;
        var lineIndex = Lines.IndexOf(SelectedLine);
        var episodeIndex = SelectedLine.Episodes.IndexOf(episode);
        if (lineIndex < 0 || episodeIndex < 0) return null;
        if (Detail.SiteKey == "local")
        {
            if (!Detail.IsLocalSelection) { DetailStatus = "无法确认本地文件，请从本地媒体重新打开。"; return null; }
            if (!File.Exists(Detail.Id)) { DetailStatus = "本地文件已移动或删除。"; return null; }
            var local = Services.Library.LocalMediaService.CreateRequest(Detail.Id);
            local.Item = Detail;
            local.Picture = Detail.BestPicture;
            local.StartPositionMs = _resumePositionMs;
            return local;
        }
        var site = Services.Link.LinkSync.SiteFor(_services,Detail);
        if (site == null && (Detail.LinkedSiteDigest ?? Detail.LibrarySiteDigest) != null)
        {
            DetailStatus = "无法确认原仓库，请重新打开详情。";
            return null;
        }
        return new PlaybackRequest
        {
            Kind = Services.Vod.Native.NativeVodProviderRouter.IsLiveRoom(site) ? PlaybackKind.Live : PlaybackKind.Vod,
            Title = Detail.Name, Subtitle = $"{Detail.SiteName} · {SelectedLine?.Name} · {episode.Name}",
            Url = episode.Url, SiteKey = Detail.SiteKey, VodId = Detail.Id, Picture = Detail.BestPicture,
            StartPositionMs = ReferenceEquals(episode, CurrentEpisode) ? _resumePositionMs : 0,
            Item = Detail, Lines = Lines.ToList(), LineIndex = lineIndex, EpisodeIndex = episodeIndex,
            LinkedSiteDigest = Detail.LinkedSiteDigest,
            Sources = DetailSources.Count <= 1 ? [] : DetailSources
                .Where(card => CurrentSource(card) && !card.Item.Id.StartsWith("msearch:", StringComparison.OrdinalIgnoreCase))
                .Select(card => new PlaybackSource(card.SourceSite!, card.Item.Copy(), card.SourceRevision, card.SearchLoadedAt,
                    card.HasPreloadedDetail ? card.DetailLoadedAt : 0)).ToArray(),
            Headers = Services.Link.LinkCatalog.MediaHeaders(site, Detail.FromLinkedDevice)
        };
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task SaveEpisodeAsync(Episode? episode, CancellationToken token)
    {
        if (episode is null || IsDownloading || CreatePlaybackRequest(episode) is not { } request) return;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatus = "正在解析下载地址…";
        PlaybackRequest? media = null;
        try
        {
            media = await _services.Playback.ResolveForDownloadAsync(request, token);
            if (!await OpenMagnetDownloadAsync(media, token)) { DownloadStatus = ""; return; }
            var extension = await _services.Downloads.GetExtensionAsync(media, token);
            var title = episode.Name;
            if (Path.GetExtension(title).Equals(extension, StringComparison.OrdinalIgnoreCase))
                title = Path.GetFileNameWithoutExtension(title);
            var invalid = Path.GetInvalidFileNameChars();
            var filename = string.Concat($"{request.Title} · {title}".Select(c => invalid.Contains(c) ? '_' : c));
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = filename[..Math.Min(filename.Length, 100)].TrimEnd('.', ' '),
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.VideosLibrary
            };
            picker.FileTypeChoices.Add(extension == ".m3u8" ? "离线 HLS 播放列表" : "媒体文件", [extension]);
            var destination = await picker.PickSaveFileAsync();
            if (destination is null) { DownloadStatus = string.Empty; return; }
            token.ThrowIfCancellationRequested();
            DownloadStatus = $"正在下载 {episode.Name}";
            await _services.Downloads.SaveAsync(media, destination.Path, new Progress<double>(value => DownloadProgress = value), token);
            await _services.Database.SaveDownloadAsync(new DownloadEntry(destination.Path, request.Title, episode.Name), token);
            DownloadStatus = "已保存到媒体库";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { DownloadStatus = "下载已取消"; }
        catch (Exception ex) { DownloadStatus = "下载失败：" + ex.Message; }
        finally
        {
            if (media?.Magnet is { } magnet) await magnet.DisposeAsync();
            if (media is not null) _services.Cloud.ReleaseMedia(media.Url);
            IsDownloading = false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task SaveEpisodesAsync(IList<Episode>? episodes, CancellationToken token)
    {
        if (episodes is null || episodes.Count == 0 || Detail is null || IsDownloading) return;
        var requests = new List<(Episode Episode, PlaybackRequest Request)>();
        foreach (var episode in episodes)
            if (CreatePlaybackRequest(episode) is { } request) requests.Add((episode, request));
        if (requests.Count == 0) return;
        IsDownloading = true;
        DownloadProgress = 0;
        var completed = 0;
        var failed = new List<string>();
        try
        {
            var configured = await _services.Database.GetSettingAsync("downloads.defaultFolder", token);
            var directory = string.IsNullOrWhiteSpace(configured) ? AppPaths.DefaultDownloads : configured;
            Directory.CreateDirectory(directory);
            for (var index = 0; index < requests.Count; index++)
            {
                var (episode, request) = requests[index];
                DownloadStatus = $"正在解析 {index + 1}/{requests.Count}：{episode.Name}";
                PlaybackRequest? media = null;
                try
                {
                    media = await _services.Playback.ResolveForDownloadAsync(request, token);
                    if (!await OpenMagnetDownloadAsync(media, token)) { failed.Add($"{episode.Name}：已跳过磁力线路"); continue; }
                    var extension = await _services.Downloads.GetExtensionAsync(media, token);
                    var filename = DownloadFileName(request, episode, extension);
                    var destination = AvailableDownloadPath(Path.Combine(directory, filename + extension));
                    DownloadStatus = $"正在下载 {index + 1}/{requests.Count}：{episode.Name}";
                    await _services.Downloads.SaveAsync(media, destination,
                        new Progress<double>(value => DownloadProgress = (index + value / 100d) * 100d / requests.Count), token);
                    await _services.Database.SaveDownloadAsync(new DownloadEntry(destination, request.Title, episode.Name), token);
                    completed++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { failed.Add($"{episode.Name}：{ex.Message}"); }
                finally
                {
                    if (media?.Magnet is { } magnet) await magnet.DisposeAsync();
                    if (media is not null) _services.Cloud.ReleaseMedia(media.Url);
                }
            }
            DownloadProgress = (double)completed / requests.Count * 100;
            DownloadStatus = $"已完成 {completed}/{requests.Count} 集，保存到 {directory}" +
                (failed.Count > 0 ? $"\n{failed.Count} 集失败：{string.Join("；", failed.Take(3))}" : string.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DownloadStatus = $"下载已取消，已完成的 {completed} 集保留在媒体库。";
        }
        catch (Exception ex) { DownloadStatus = "下载目录不可用：" + ex.Message; }
        finally { IsDownloading = false; }
    }

    private static async Task<bool> OpenMagnetDownloadAsync(PlaybackRequest media, CancellationToken token)
    {
        if (!MagnetPlayback.IsMagnet(media.Url)) return true;
        if (!await App.Window.ConfirmMagnetPlaybackAsync(token, download: true)) return false;
        media.Magnet = await MagnetPlayback.OpenAsync(media.Url, token);
        return true;
    }

    [RelayCommand]
    private void CancelDownload()
    {
        SaveEpisodeCommand.Cancel();
        SaveEpisodesCommand.Cancel();
    }

    private static string DownloadFileName(PlaybackRequest request, Episode episode, string extension)
    {
        var title = Path.GetExtension(episode.Name).Equals(extension, StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(episode.Name) : episode.Name;
        var invalid = Path.GetInvalidFileNameChars();
        var filename = string.Concat($"{request.Title} · {title}".Select(c => invalid.Contains(c) ? '_' : c));
        return filename[..Math.Min(filename.Length, 100)].TrimEnd('.', ' ');
    }

    private static string AvailableDownloadPath(string path)
    {
        if (!File.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; index < 10000; index++)
        {
            var candidate = Path.Combine(directory, $"{name} ({index}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
        throw new IOException("无法为下载文件分配不重复的文件名。");
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (Detail is not { } detail || detail.LinkedAction) return;
        if (detail.LinkedTemporary || HasLinkedNotice)
        {
            DetailStatus = "请先选择可长期识别的作品再收藏。";
            return;
        }
        var desired = !IsFavorite;
        IsFavorite = desired;
        try
        {
            await _services.Database.SetVodFavoriteAsync(detail,desired);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(Detail, detail)) IsFavorite = !desired;
            DetailStatus = "收藏保存失败：" + ex.Message;
            return;
        }
        if (desired && detail.BilibiliDetailRevision.HasValue &&
            await _services.BilibiliAccount.AddFavoriteAsync(detail) is { } message && ReferenceEquals(Detail, detail))
            DetailStatus = message;
    }

    private static (string Site,string Work,string? Source,bool Ambiguous) DatabaseKey(VodItem item) =>
        (item.SiteKey,item.Id,item.LinkedSiteDigest ?? item.LibrarySiteDigest,item.AmbiguousLibraryKey);

    private void ResetRepositoryState(ConfigDocument previous, ConfigDocument current)
    {
        _sourceAggCts.Cancel();
        _sourceAggregationCache.Clear();
        _activeAggregationKey = string.Empty;
        IsFindingSources = HasAggregatedSources = false;
        AutoSourceStatus = string.Empty;
        _lastContentSite = null;
        PendingVerification = null;
        SiteUnavailable = null;
        _siteFilters.Reset();
        _suppressSelection = true;
        try
        {
            SelectedCategory = null;
            Categories.Clear();
            UpdateCategoryFilters(null);
            ReplaceItems([]);
        }
        finally { _suppressSelection = false; }

        // Never resolve a previously open item ID through a replacement source.
        // The player owns a separate request and can finish the current episode.
        if (SelectedCard?.SourceSite is not { } old || !previous.Sites.Any(s => s.Key == old.Key &&
            (ReferenceEquals(s, old) || HomeCatalogKey(s) == HomeCatalogKey(old)))) return;
        var replacement = current.Sites.FirstOrDefault(s => s.Key == old.Key);
        if (replacement != null && HomeCatalogKey(replacement) == HomeCatalogKey(old)) return;
        SelectedCard = null;
        Lines.Clear();
        SelectedLine = null;
        Episodes.Clear();
        CurrentEpisode = null;
        DetailStatus = replacement == null ? "原站点已移除" : "站点已更新，请重新选择作品";
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _dispatcher.TryEnqueue(async () =>
        {
            if (_disposed) return;
            try
            {
                SyncRepositoriesFromConfig();
                if (!_initialized || _refreshingRepository || _services.Config.Current is not { } config ||
                    ReferenceEquals(config, _loadedDocument) || _loadedDocument == null && IsLoading) return;
                // Even a same-key refresh replaces site instances. Cancel in-flight work
                // before adopting the latest list and recompute the selected site's home.
                await ReloadCoreAsync(allowFallback: _services.Config.ActiveRepositoryId != _loadedRepositoryId);
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"站点配置变更同步失败: {ex.GetType().Name}");
            }
        });
    }

    private void ReplaceItems(IEnumerable<VodItem> items)
    {
        // Carry only the decoded bitmap across refresh. A new response owns its detail, lines and share state.
        var cached = _browseCards.Where(card => card.Poster is not null && card.SourceSite is not null && card.Item.Id.Length > 0)
            .DistinctBy(card => (card.SourceSite, card.Item.Id, card.Item.BestPicture))
            .ToDictionary(card => (card.SourceSite, card.Item.Id, card.Item.BestPicture), card => card.Poster);
        _browseCards.Clear();
        foreach (var item in items)
        {
            var card = new VodCardViewModel(item, _services);
            if (cached.TryGetValue((card.SourceSite, item.Id, item.BestPicture), out var image)) card.Poster = image;
            _browseCards.Add(card);
        }
        ApplyBrowseFilters();
    }

    private void ReplaceCards(IEnumerable<VodCardViewModel> cards)
    {
        PageWindow.Reconcile(Items, cards as IReadOnlyList<VodCardViewModel> ?? cards.ToArray());
        RebuildShelf();
        OnPropertyChanged(nameof(ShowPhoneSettingsGuide));
        OnPropertyChanged(nameof(ShowSpecialSiteJumpPage));
        OnPropertyChanged(nameof(ShowEmptyRepositoryState));
        if (Items.Count > 0)
            _services.Images.Prefetch(Items.Select(c => c.Item.BestPicture), maxCount: 20);
    }

    private CancellationToken BeginRequest()
    {
        HasMore = false;
        var previous = _cts;
        _cts = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        return _cts.Token;
    }

    internal Task? CancelPendingWork()
    {
        if (_disposed) return null;
        _stopping = true;
        _services.Config.Changed -= OnConfigChanged;
        _services.SiteLink.Changed -= OnSiteLinkChanged;
        _cts.Cancel();
        _detailCts.Cancel();
        _sourceAggCts.Cancel();
        SaveEpisodeCommand.Cancel();
        SaveEpisodesCommand.Cancel();
        var tasks = new[] { SaveEpisodeCommand.ExecutionTask, SaveEpisodesCommand.ExecutionTask }.Where(task => task is not null).ToArray();
        return tasks.Length > 0 ? Task.WhenAll(tasks!) : null;
    }
}
