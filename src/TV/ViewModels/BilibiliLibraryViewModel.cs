using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Http;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class BilibiliLibraryViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly BilibiliAccountService _account;
    private readonly Action<VodCardViewModel> _open;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private CancellationTokenSource? _load;
    private BilibiliIdentity? _identity;
    private bool _settingFolder;
    private bool _disposed;
    private int _section = -1;
    private int _page;
    private BilibiliCursor? _historyCursor;
    private readonly HashSet<BilibiliCursor> _seenHistoryCursors = [];
    private int _skipped;
    private string _submitted = "";
    private bool _active;
    private const string OrderKey = "ui.bilibili.favoriteOrder";
    private const string StatusKey = "ui.bilibili.followStatus";
    private Task? _loadOptions;
    private Task _saveOptions = Task.CompletedTask;
    private bool _optionsReady;
    private bool _refreshOnReturn;
    private bool _resumePaging;
    private bool _verificationAppend;
    private CancellationTokenSource? _syncCheck;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingVerification))]
    private SiteVerificationRequiredException? _pendingVerification;
    internal SiteVerificationRequiredException? VerificationRequest => PendingVerification ?? _account.SyncVerification;
    public bool HasPendingVerification => VerificationRequest != null;

    public ObservableCollection<BilibiliFolder> Folders { get; } = [];
    public ObservableCollection<VodCardViewModel> Videos { get; } = [];
    [ObservableProperty] private BilibiliFolder? _selectedFolder;
    [ObservableProperty] private string _accountLabel = "B 站账号";
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTools))] private bool _signedIn;
    [ObservableProperty] private bool _needsLogin;
    [ObservableProperty] private int _favoriteOrder;
    [ObservableProperty] private int _followStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanFilterDiscovery))] private int _category;
    [ObservableProperty] private int _searchOrder;
    [ObservableProperty] private int _searchDuration;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchLabel))] private bool _canContinueSearch;

    public string SearchLabel => CanContinueSearch ? "继续查找" : "搜索";

    internal const int Discovery = 3;
    internal const int History = 4;
    internal int RequestedSection { get; set; } = Discovery;
    public bool IsFavorites => _section == 0;
    public bool IsDiscovery => _section == Discovery;
    public bool IsFollowing => _section is 1 or 2;
    public bool ShowTools => IsDiscovery || SignedIn;
    public bool CanFilterDiscovery => Category >= 2 || _submitted.Length > 0;
    public string CategoryOptions { get; } = BilibiliVodProvider.DiscoveryCategories;
    public string SectionName => _section switch
    {
        0 => "B 站收藏", 1 => "我的追番", 2 => "我的追剧", History => "B 站历史", _ => "发现视频"
    };
    public string Placeholder => _section switch
    {
        0 => "搜索当前收藏夹", 1 => "搜索追番", 2 => "搜索追剧", History => "查找 B 站观看历史", _ => "全站搜索、BV 号或视频链接"
    };

    internal BilibiliLibraryViewModel(AppServices services, Action<VodCardViewModel> open)
    {
        _services = services;
        _open = open;
        _account = services.BilibiliAccount;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _account.SessionChanged += OnSessionChanged;
        _account.SyncVerificationChanged += OnSyncVerificationChanged;
    }

    internal Task EnsureOptionsAsync() => _loadOptions ??= ReadOptionsAsync();

    private async Task ReadOptionsAsync()
    {
        try
        {
            var (order, status) = await _services.Database.GetSettingPairAsync(OrderKey, StatusKey, CancellationToken.None);
            if (_disposed) return;
            FavoriteOrder = int.TryParse(order, out var sort) && sort is >= 0 and <= 2 ? sort : 0;
            FollowStatus = int.TryParse(status, out var filter) && filter is >= 0 and <= 3 ? filter : 0;
        }
        catch (Exception ex) { Diagnostics.Log("B 站列表偏好读取失败 " + ex.GetType().Name); }
        finally { _optionsReady = true; }
    }

    partial void OnFavoriteOrderChanged(int value)
    {
        if (value is >= 0 and <= 2) OptionsChanged(IsFavorites);
    }

    partial void OnFollowStatusChanged(int value)
    {
        if (value is >= 0 and <= 3) OptionsChanged(IsFollowing);
    }

    partial void OnCategoryChanged(int value)
    {
        if (!_active || !IsDiscovery || value < 0) return;
        Query = _submitted = "";
        _ = LoadAsync();
    }

    partial void OnSearchOrderChanged(int value)
    {
        if (_active && IsDiscovery && CanFilterDiscovery && value >= 0) _ = LoadAsync();
    }

    partial void OnSearchDurationChanged(int value)
    {
        if (_active && IsDiscovery && CanFilterDiscovery && value >= 0) _ = LoadAsync();
    }

    private void OptionsChanged(bool affectsSection)
    {
        if (_disposed || !_optionsReady) return;
        _saveOptions = SaveOptionsAsync(_saveOptions, FavoriteOrder, FollowStatus);
        if (!affectsSection || !SignedIn) return;
        if (_active) _ = LoadAsync();
        else _refreshOnReturn = true;
    }

    private async Task SaveOptionsAsync(Task previous, int order, int status)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _services.Database.SetSettingPairAsync(
                (OrderKey, order.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                (StatusKey, status.ToString(System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { Diagnostics.Log("B 站列表偏好保存失败 " + ex.GetType().Name); }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        ClearPersonal();
        OnPropertyChanged(nameof(HasPendingVerification));
        _services.Vod.InvalidateSiteCache(_services.Config.FindSite(BilibiliVodProvider.LibraryKey));
        if (_active) _ = LoadAsync(refreshIdentity: true);
    });

    private void OnSyncVerificationChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(HasPendingVerification));
        if (PendingVerification == null && _account.SyncProblem is { } message) Notice = message;
    });

    internal Task ActivateAsync(int section, bool force = false)
    {
        if (_disposed || section is < 0 or > History) return Task.CompletedTask;
        RequestedSection = section;
        var changed = section != _section;
        _active = true;
        if (changed)
        {
            _section = section;
            Query = _submitted = "";
            OnPropertyChanged(nameof(IsFavorites));
            OnPropertyChanged(nameof(IsDiscovery));
            OnPropertyChanged(nameof(IsFollowing));
            OnPropertyChanged(nameof(ShowTools));
            OnPropertyChanged(nameof(CanFilterDiscovery));
            OnPropertyChanged(nameof(SectionName));
            OnPropertyChanged(nameof(Placeholder));
        }
        if (_identity is { } current && current.Revision != _account.AccountRevision) ClearPersonal();
        if (!changed && !force && !_refreshOnReturn && (Busy || Videos.Count > 0))
        {
            if (!Busy && _resumePaging) HasMore = true;
            return Task.CompletedTask;
        }
        _refreshOnReturn = false;
        return LoadAsync(refreshIdentity: force || _identity is null);
    }

    internal void Suspend()
    {
        _active = false;
        Cancel();
    }

    private void Cancel()
    {
        _syncCheck?.Cancel();
        _syncCheck = null;
        var old = _load;
        _load = null;
        old?.Cancel();
        Busy = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _account.SessionChanged -= OnSessionChanged;
        _account.SyncVerificationChanged -= OnSyncVerificationChanged;
        Suspend();
        ClearPersonal();
    }

    private void SetFolders(IReadOnlyList<BilibiliFolder> folders, long? selected)
    {
        _settingFolder = true;
        try
        {
            PageWindow.Reconcile(Folders, folders);
            SelectedFolder = folders.FirstOrDefault(folder => folder.Id == selected) ?? (folders.Count > 0 ? folders[0] : null);
        }
        finally { _settingFolder = false; }
    }

    private void ClearPersonal()
    {
        Cancel();
        PendingVerification = null;
        _identity = null;
        AccountLabel = "B 站账号";
        Videos.Clear();
        SetFolders([], null);
        _page = _skipped = 0;
        _historyCursor = null;
        _seenHistoryCursors.Clear();
        Query = _submitted = EmptyText = Notice = "";
        SignedIn = NeedsLogin = HasMore = CanContinueSearch = _resumePaging = false;
    }

    partial void OnSelectedFolderChanged(BilibiliFolder? value)
    {
        if (!_active || !IsFavorites || _settingFolder || value is null) return;
        Query = _submitted = "";
        _ = LoadAsync();
    }

    partial void OnQueryChanged(string value)
    {
        CanContinueSearch = false;
        if (value.Trim() != _submitted) PendingVerification = null;
    }

    internal Task RetryVerifiedAsync(SiteVerificationRequiredException challenge, int revision)
    {
        if (!_active || !IsDiscovery && _account.PrivateMode || !ReferenceEquals(challenge, VerificationRequest) ||
            _account.AccountRevision != revision) return Task.CompletedTask;
        if (ReferenceEquals(challenge, _account.SyncVerification)) return CheckSyncAccountAsync(challenge, revision);
        if (Query.Trim() != _submitted) return Task.CompletedTask;
        _services.Vod.InvalidateSiteCache(_services.Config.FindSite(BilibiliVodProvider.LibraryKey));
        return LoadAsync(append: _verificationAppend);
    }

    private async Task CheckSyncAccountAsync(SiteVerificationRequiredException challenge, int revision)
    {
        _syncCheck?.Cancel();
        using var operation = new CancellationTokenSource();
        _syncCheck = operation;
        bool Current() => !operation.IsCancellationRequested && _active && _account.AccountRevision == revision &&
            ReferenceEquals(challenge, VerificationRequest);
        try
        {
            var user = await _account.IdentifyAsync(operation.Token);
            if (Current() && (user == null || !_account.ConfirmSyncVerification(challenge, user)))
                Notice = "无法确认原账号，写回仍已暂停。请检查 B 站登录。";
        }
        catch (Exception)
        {
            if (Current()) Notice = "尚未通过 B 站账号复核，写回仍已暂停。可重新验证或检查登录。";
        }
        finally { if (ReferenceEquals(operation, _syncCheck)) _syncCheck = null; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchAsync()
    {
        if (!_active || !ShowTools) return Task.CompletedTask;
        if (CanContinueSearch && Query.Trim() == _submitted) return LoadAsync(append: true);
        _submitted = Query.Trim();
        return LoadAsync();
    }

    [RelayCommand]
    private Task MoreAsync() => _active && HasMore && !Busy ? LoadAsync(append: true) : Task.CompletedTask;

    internal bool HasCurrentAccount => IsDiscovery || _identity?.Revision == _account.AccountRevision;

    internal void Open(VodCardViewModel card)
    {
        if (_active && HasCurrentAccount && Videos.Contains(card))
            _open(new VodCardViewModel(card.Item.Copy(), _services) { Poster = card.Poster });
    }

    private async Task LoadAsync(bool append = false, bool refreshIdentity = false)
    {
        if (_disposed || !_active) return;
        Cancel();
        using var cts = new CancellationTokenSource();
        _load = cts;
        var token = cts.Token;
        var section = _section;
        var keyword = _submitted;
        Busy = true;
        PendingVerification = null;
        _resumePaging = append;
        NeedsLogin = HasMore = CanContinueSearch = false;
        EmptyText = Notice = "";
        if (!append)
        {
            Videos.Clear();
            _page = _skipped = 0;
            _historyCursor = null;
            _seenHistoryCursors.Clear();
            OnPropertyChanged(nameof(CanFilterDiscovery));
        }
        try
        {
            await EnsureOptionsAsync();
            token.ThrowIfCancellationRequested();
            if (section == Discovery)
            {
                AccountLabel = _identity?.Name ?? (_account.HasLogin ? "管理账号" : "扫码登录");
                var result = await _services.Bilibili.DiscoverAsync(Category, keyword, SearchOrder, SearchDuration, _page + 1, token);
                token.ThrowIfCancellationRequested();
                _page++;
                var added = PageWindow.NewRows(Videos, result.Items.Select(item => new VodCardViewModel(item, _services)), c => c.Item.Id);
                foreach (var card in added) Videos.Add(card);
                HasMore = added.Count > 0 && result.HasMore;
                if (Videos.Count == 0) EmptyText = keyword.Length > 0 ? "未找到匹配的视频" : "这个分类暂时没有视频";
                Notice = _account.PrivateMode ? "B 站隐私模式已开启" : _account.SyncProblem ?? "";
                return;
            }
            if (_account.PrivateMode)
            {
                EmptyText = "已隐藏 B 站账号内容。可在同步设置中关闭隐私模式。";
                return;
            }
            if (refreshIdentity || _identity is null)
            {
                var current = await _account.IdentifyAsync(token);
                token.ThrowIfCancellationRequested();
                if (current is null)
                {
                    SignedIn = false;
                    _identity = null;
                    SetFolders([], null);
                    AccountLabel = "B 站账号";
                    NeedsLogin = true;
                    EmptyText = "登录哔哩哔哩";
                    return;
                }
                if (_identity?.Mid != current.Mid) SetFolders([], null);
                _identity = current;
                AccountLabel = current.Name;
                SignedIn = true;
            }
            var user = _identity;
            if (section == 0 && (refreshIdentity || Folders.Count == 0))
            {
                var folders = await _account.GetFoldersAsync(user, token);
                token.ThrowIfCancellationRequested();
                SetFolders(folders, SelectedFolder?.Id);
            }
            var folder = SelectedFolder?.Id ?? 0;
            if (section == 0 && folder == 0)
            {
                EmptyText = "暂无收藏夹";
                return;
            }

            // Follow lists have no server-side keyword search. Scan in order with a fixed budget
            // for an explicit search and stop as soon as the viewport has material to display.
            var limit = section != 0 && keyword.Length > 0 ? 16 : 4;
            var previous = Videos.Count;
            for (var i = 0; i < limit; i++)
            {
                BilibiliListPage page;
                if (section == History)
                {
                    var result = await _account.ReadHistoryAsync(user, _historyCursor, token);
                    token.ThrowIfCancellationRequested();
                    _historyCursor = result.Next is { } next && _seenHistoryCursors.Add(next) ? next : null;
                    page = new(result.Rows.Select(row => row.Item).ToArray(), _historyCursor != null, result.Unavailable);
                }
                else page = await _account.ReadLibraryAsync(user, section, folder, _page + 1, keyword, FavoriteOrder, FollowStatus, token);
                token.ThrowIfCancellationRequested();
                if (user.Revision != _account.AccountRevision) throw new BilibiliSessionExpiredException();
                _page++;
                _skipped += page.Unavailable;
                var newItems = PageWindow.NewRows(Videos, page.Items.Select(item => new VodCardViewModel(item, _services)), c => c.Item.Id);
                foreach (var card in newItems)
                {
                    if (section != 0 && keyword.Length > 0 && !card.Item.Name.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)) continue;
                    Videos.Add(card);
                }
                if (!page.HasMore || page.Items.Count > 0 && newItems.Count == 0) break;
                if (Videos.Count > previous) { HasMore = true; break; }
                if (i == limit - 1 && Query.Trim() == keyword)
                {
                    CanContinueSearch = true;
                    Notice = $"已查找前 {_page} 页";
                }
            }
            if (_skipped > 0 && Notice.Length == 0) Notice = $"已跳过 {_skipped} 项非视频或失效内容";
            if (Notice.Length == 0) Notice = _account.SyncProblem ?? "";
            if (Videos.Count == 0)
                EmptyText = CanContinueSearch ? "当前范围没有匹配的视频" : keyword.Length > 0 ? "未找到匹配的视频" :
                    section == 0 ? "这个收藏夹暂无可用视频" : section == 1 ? "暂无追番" : section == 2 ? "暂无追剧" : "暂无观看历史";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SiteVerificationRequiredException ex) when (BilibiliVodProvider.OfficialChallenge(ex))
        {
            if (token.IsCancellationRequested || Query.Trim() != keyword) return;
            _verificationAppend = append;
            PendingVerification = ex;
            Notice = "B 站要求在官方页面完成安全验证。";
        }
        catch (SiteVerificationRequiredException ex) when (section == Discovery && BilibiliVodProvider.OfficialLogin(ex))
        {
            if (token.IsCancellationRequested || Query.Trim() != keyword) return;
            NeedsLogin = true;
            if (Videos.Count == 0) EmptyText = ex.Message;
            else Notice = ex.Message;
        }
        catch (BilibiliSessionExpiredException ex)
        {
            if (token.IsCancellationRequested) return;
            ClearPersonal();
            EmptyText = ex.Message;
            NeedsLogin = true;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Diagnostics.Log("B 站个人列表读取失败 " + ex.GetType().Name);
            var message = ex is InvalidDataException or InvalidOperationException ? ex.Message : "B 站暂时无法连接，请刷新重试。";
            if (Videos.Count == 0) EmptyText = message;
            else Notice = message;
            CanContinueSearch = append && Query.Trim() == keyword;
        }
        finally
        {
            if (ReferenceEquals(_load, cts))
            {
                _load = null;
                _resumePaging = false;
                Busy = false;
            }
        }
    }
}
