using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Http;
using TV.Services.Library;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class LibraryViewModel
{
    private readonly List<HistoryEntry> _accountHistory = [];
    private readonly List<FavoriteEntry> _accountFavorites = [];
    private readonly HashSet<BilibiliCursor> _seenCursors = [];
    private readonly HashSet<string> _folderPages = new(StringComparer.Ordinal);
    private CancellationTokenSource? _accountRead;
    private BilibiliIdentity? _accountUser;
    private BilibiliCursor? _cursor;
    private IReadOnlyList<BilibiliFolder> _accountFolders = [];
    private int _folderIndex, _folderPage;

    [ObservableProperty] private bool _accountLoading;
    [ObservableProperty] private bool _accountHasMore;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAccountVerification))]
    private SiteVerificationRequiredException? _accountVerification;
    public bool HasAccountVerification => AccountVerification != null;

    internal Task RetryVerifiedAccountAsync(SiteVerificationRequiredException challenge, int revision)
    {
        if (!ReferenceEquals(challenge, AccountVerification) || revision != _services.BilibiliAccount.AccountRevision ||
            _services.BilibiliAccount.PrivateMode || !_pageVisible || AccountLoading) return Task.CompletedTask;
        return ReadAccountPageAsync();
    }

    private void OnBilibiliChanged(object? sender, EventArgs args) =>
        _dispatcher.TryEnqueue(() => { if (Volatile.Read(ref _disposed) == 0) RestartAccount(); });

    private void ClearAccount()
    {
        var previous = _accountRead;
        _accountRead = null;
        previous?.Cancel();
        AccountLoading = AccountHasMore = false;
        AccountVerification = null;
        _accountUser = null;
        _cursor = null;
        _accountFolders = [];
        _seenCursors.Clear();
        _folderPages.Clear();
        _folderIndex = _folderPage = 0;
        _accountHistory.Clear();
        _accountFavorites.Clear();
    }

    private void RestartAccount()
    {
        var hadEntries = _accountHistory.Count + _accountFavorites.Count != 0;
        ClearAccount();
        if (hadEntries) ApplySearch();
        if (!_pageVisible || !IsHistoryTab && !IsFavoritesTab || _services.PlayerOnly ||
            !_services.BilibiliAccount.HasLogin || _services.BilibiliAccount.PrivateMode) return;
        _ = ReadAccountPageAsync();
    }

    [RelayCommand]
    private Task MoreAccountAsync() =>
        AccountHasMore && !AccountLoading ? ReadAccountPageAsync() : Task.CompletedTask;

    private async Task ReadAccountPageAsync()
    {
        if (!_pageVisible || AccountLoading || !IsHistoryTab && !IsFavoritesTab || Volatile.Read(ref _disposed) != 0) return;
        var service = _services.BilibiliAccount;
        if (service.PrivateMode || !service.HasLogin) return;
        using var current = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _accountRead = current;
        AccountLoading = true;
        AccountVerification = null;
        AccountHasMore = false;
        var tab = SelectedTab;
        var token = current.Token;
        var revision = service.AccountRevision;
        bool Active() => ReferenceEquals(_accountRead, current) && _pageVisible && tab == SelectedTab &&
            revision == service.AccountRevision && !service.PrivateMode && Volatile.Read(ref _disposed) == 0;
        try
        {
            var user = _accountUser ?? await service.IdentifyAsync(token);
            if (!Active() || user is null || user.Revision != revision) return;
            _accountUser = user;
            if (IsFavoritesTab && _accountFolders.Count == 0)
            {
                var folders = await service.GetFoldersAsync(user, token);
                if (!Active()) return;
                _accountFolders = folders;
            }
            // Skip a bounded number of pages containing only deleted, duplicate or local rows.
            var before = IsHistoryTab ? History.Count : Favorites.Count;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (IsHistoryTab)
                {
                    var page = await service.ReadHistoryAsync(user, _cursor, token);
                    if (!Active()) return;
                    _accountHistory.AddRange(PageWindow.NewRows(_accountHistory, page.Rows.Select(row => row.ForLibrary(revision)), row => row.Id));
                    _cursor = page.Next;
                    AccountHasMore = _cursor is not null && _seenCursors.Add(_cursor);
                }
                else
                {
                    if (_folderIndex >= _accountFolders.Count) return;
                    var folder = _accountFolders[_folderIndex];
                    var page = await service.ReadLibraryAsync(user, 0, folder.Id, _folderPage + 1, "", 0, 0, token);
                    if (!Active()) return;
                    var added = PageWindow.NewRows(_accountFavorites, BilibiliLibraryMerge.FromPage(page, folder, revision), row => row.Id);
                    _accountFavorites.AddRange(added);
                    if (BilibiliLibraryMerge.ContinueFolder(page, _folderPages)) _folderPage++;
                    else { _folderIndex++; _folderPage = 0; _folderPages.Clear(); }
                    AccountHasMore = _folderIndex < _accountFolders.Count;
                }
                ApplySearch();
                if (!AccountHasMore || (IsHistoryTab ? History.Count : Favorites.Count) > before || SearchQuery.Length > 0) break;
            }
        }
        catch (SiteVerificationRequiredException ex) when (BilibiliVodProvider.OfficialChallenge(ex))
        {
            if (!Active() || token.IsCancellationRequested) return;
            AccountHasMore = false;
            AccountVerification = ex;
        }
        catch (BilibiliSessionExpiredException)
        {
            if (Active()) { ClearAccount(); ApplySearch(); ReportError("B 站登录已过期，请重新扫码。"); }
        }
        catch (Exception ex)
        {
            if (!Active()) return;
            AccountHasMore = false;
            Diagnostics.Log("B 站媒体库读取失败 " + ex.GetType().Name);
            ReportError("暂时无法更新 B 站账号内容。可刷新重试，本机数据已保留。");
        }
        finally
        {
            if (ReferenceEquals(_accountRead, current)) { _accountRead = null; AccountLoading = false; }
        }
    }

    private void OpenAccountItem(VodItem? item, int revision)
    {
        if (!_pageVisible || item?.SiteKey != BilibiliVodProvider.LibraryKey || _services.BilibiliAccount.PrivateMode ||
            revision != _services.BilibiliAccount.AccountRevision || _accountUser?.Revision != revision)
        {
            ReportError("B 站账号状态已变更，请刷新后重试。");
            return;
        }
        OpenSavedDetail(item.Copy());
    }
}
