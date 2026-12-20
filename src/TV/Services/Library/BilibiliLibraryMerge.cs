using TV.Models;
using TV.Services.Persistence;
using TV.Services.Vod.Native;

namespace TV.Services.Library;

/// <summary>Account rows live only in the visible library. They never become import or sync operations.</summary>
internal static class BilibiliLibraryMerge
{
    // A video may be saved in several folders. Only a repeated page inside the same folder
    // proves that this folder is no longer advancing.
    internal static bool ContinueFolder(BilibiliListPage page, HashSet<string> seenPages) =>
        page.HasMore && (page.Items.Count == 0 ||
            seenPages.Add(string.Join('|', page.Items.Select(item => item.Id).Order(StringComparer.Ordinal))));

    internal static IEnumerable<HistoryEntry> History(IReadOnlyList<HistoryEntry> local, IReadOnlyList<HistoryEntry> account, int revision)
    {
        if (account.Count == 0) return local;
        return local.Concat(account.Where(row => row.AccountRevision == revision))
            .OrderByDescending(row => row.UpdatedAt).DistinctBy(row => row.Id, StringComparer.Ordinal);
    }

    internal static IEnumerable<FavoriteEntry> Favorites(IReadOnlyList<FavoriteEntry> local, IReadOnlyList<FavoriteEntry> account, int revision)
    {
        if (account.Count == 0) return local;
        // Prefer the local copy so that removing it remains a strictly local operation.
        return local.Concat(account.Where(row => row.AccountRevision == revision))
            .DistinctBy(row => row.Id, StringComparer.Ordinal).OrderByDescending(row => row.AddedAt);
    }

    internal static IEnumerable<FavoriteEntry> FromPage(BilibiliListPage page, BilibiliFolder folder, int revision) =>
        page.Items.Where(item => item.SiteKey == BilibiliVodProvider.LibraryKey).Select(item => new FavoriteEntry
        {
            Id = DatabaseService.GetVodId(BilibiliVodProvider.LibraryKey, item.Id),
            Title = item.Name, Picture = item.Picture, Kind = "Vod", Subtitle = "B 站收藏 · " + folder.Name,
            AddedAt = page.Added?.GetValueOrDefault(item.Id) ?? DateTimeOffset.MinValue,
            AccountRevision = revision, AccountItem = item
        });
}
