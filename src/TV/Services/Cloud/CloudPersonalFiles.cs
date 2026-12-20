using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Vod.Native;

namespace TV.Services.Cloud;

// The URI stored in the local media library is a locator, never proof of an account grant.
// Only native directory rows carry an in-memory origin. Restored entries must match an
// existing local record and be looked up again in the current account's official listing.
internal sealed class CloudPersonalFiles(DatabaseService database)
{
    private sealed record Origin(CancellationToken Account);
    private sealed record Issued(CloudFile File, long At, CancellationToken Account);
    private readonly ConditionalWeakTable<CloudDriveItem, Origin> _rows = new();
    private readonly ConcurrentDictionary<string, Issued> _issued = new(StringComparer.Ordinal);

    internal void Observe(CloudProviderKind provider, CloudDriveListing listing, CancellationToken account)
    {
        account.ThrowIfCancellationRequested();
        foreach (var entry in listing.Items)
            if (entry.Provider == provider && !entry.IsFolder)
                _rows.GetValue(entry, _ => new Origin(account));
    }

    internal string Issue(CloudDriveItem entry)
    {
        if (!_rows.TryGetValue(entry, out var origin) || origin.Account.IsCancellationRequested ||
            entry.IsFolder || !CloudShareLink.IsIdentifier(entry.Id))
            throw Unverified();
        var file = FromEntry(entry);
        var address = CloudDriveService.GetPlaybackId(file);
        if (_issued.Count >= 1024)
            foreach (var old in _issued.OrderBy(row => row.Value.At).Take(128)) _issued.TryRemove(old);
        var grant = new Issued(file, Environment.TickCount64, origin.Account);
        _issued[address] = grant;
        if (origin.Account.IsCancellationRequested)
        {
            _issued.TryRemove(new(address, grant));
            throw Unverified();
        }
        return address;
    }

    internal void Revoke(CloudProviderKind provider)
    {
        foreach (var item in _issued)
            if (item.Value.File.Provider == provider) _issued.TryRemove(item);
    }

    internal static bool HasLocalOwner(PlaybackRequest? request, SourceSite? site, string id) =>
        request is { Kind: PlaybackKind.Vod, IsIncomingCast: false, Item: { FromLinkedDevice: false } item } &&
        request.LinkedSiteDigest is null && item.LinkedSiteDigest is null &&
        request.Url == id && request.VodId == id && item.Id == id && item.SiteKey == request.SiteKey &&
        (site is null ? request.SiteKey == "MDrive" :
            site.Key == request.SiteKey && MyDriveVodProvider.Supports(site));

    internal async Task<CloudFile> ResolveAsync(PlaybackRequest? request, SourceSite? site, string id,
        CloudProviderKind provider, string fileId, Func<string, int, CancellationToken, Task<CloudDriveListing>> search,
        CancellationToken account, CancellationToken token)
    {
        if (!HasLocalOwner(request, site, id)) throw Unverified();
        if (_issued.TryGetValue(id, out var grant) && grant.Account == account &&
            grant.File.Provider == provider && grant.File.FileId == fileId && !account.IsCancellationRequested)
            return grant.File;

        var owner = request!.Item!;
        var saved = await database.GetVodHistoryAsync(owner, token).ConfigureAwait(false);
        if (!HasLocalOwner(saved?.ReadRequest(), site, id) &&
            !await database.IsVodFavoriteAsync(owner, token).ConfigureAwait(false))
            throw Unverified();

        var uri = new Uri(id);
        var name = CloudShareLink.ReadQuery(uri, "name");
        var parent = CloudShareLink.ReadQuery(uri, "parent");
        var drive = CloudShareLink.ReadQuery(uri, "token");
        if (name.Length is 0 or > 512 || name.Any(char.IsControl) || name != owner.Name ||
            !long.TryParse(CloudShareLink.ReadQuery(uri, "size"), out var size) || size < 0) throw Unverified();
        for (var page = 1; page <= 10; page++)
        {
            account.ThrowIfCancellationRequested();
            var listing = await search(name, page, token).ConfigureAwait(false);
            var match = UniqueEntry(listing, provider, fileId, name, size, parent, drive);
            if (match is not null)
            {
                account.ThrowIfCancellationRequested();
                return FromEntry(match);
            }
            if (!listing.HasMore) break;
        }
        throw Unverified();
    }

    internal static CloudDriveItem? UniqueEntry(CloudDriveListing listing, CloudProviderKind provider, string fileId,
        string name, long size, string parent, string drive)
    {
        var rows = listing.Items.Where(item => item.Provider == provider && item.Id == fileId &&
            item.Token == drive).Take(2).ToArray();
        if (rows.Length == 0) return null;
        if (rows.Length != 1 || rows[0].IsFolder || rows[0].Name != name || size > 0 && rows[0].Size != size ||
            provider != CloudProviderKind.Baidu && parent.Length > 0 && rows[0].ParentId != parent)
            throw Unverified();
        return rows[0];
    }

    private static CloudFile FromEntry(CloudDriveItem entry) =>
        new(entry.Provider, "drive", entry.Id, entry.Token, entry.Name, entry.Size,
            ParentDirectoryId: entry.ParentId, DrivePath: entry.Path);

    private static CloudShareDecisionException Unverified() =>
        new("无法在当前账号中确认这份个人文件，请从“我的云盘”重新打开。");
}
