using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Configuration;
using TV.Services.Persistence;

namespace TV.Services.Link;

internal sealed class LinkSync(DatabaseService database, Func<SourceConfigService> config)
{
    internal event Action<bool>? Applied;
    internal event Action? ProgressApplied;
    private const string Seen = "link.received.v1";
    private string _snapshotCursor = "";
    private (string Binding, LinkScope Scopes, SyncDirection Direction) _cursorOwner;
    private string _importCursor = "";
    internal void Bind(string binding, LinkScope scopes, SyncDirection direction = SyncDirection.Both)
    {
        if (_cursorOwner == (binding, scopes, direction)) return;
        _snapshotCursor = _importCursor = "";
        PendingBatch = Excluded = 0;
        _cursorOwner = (binding, scopes, direction);
    }
    internal int PendingBatch { get; private set; }
    internal int Excluded { get; private set; }
    internal void Delivered(List<SyncItem> rows)
    {
        _snapshotCursor = PendingBatch > 0 ? rows[^1].Identity : "";
    }
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static Dictionary<string, SourceSite> ByDigest(IReadOnlyList<ImportedRepository> repos) =>
        repos.SelectMany(repo => repo.Document.Sites).Select(site => (Site: site, Digest: LinkIdentity.Digest(site)))
            .Where(pair => pair.Digest.Length != 0).GroupBy(pair => pair.Digest, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Site, StringComparer.Ordinal);

    internal async Task<List<SyncItem>> SnapshotAsync(LinkScope scopes, CancellationToken token)
    {
        Excluded = 0;
        PendingBatch = 0;
        var rows = await ReadSnapshotAsync(scopes, token, countExcluded: true).ConfigureAwait(false);
        var (batch, remaining) = LinkSyncPolicy.Batch(rows, _snapshotCursor);
        PendingBatch = remaining;
        return batch;
    }

    // Independent of the paged sweep. The next complete round still checks all
    // records, including entries deferred because of a missing repository.
    internal async Task<List<SyncItem>> ProgressSnapshotAsync(string binding, CancellationToken token)
    {
        var rows = await ReadSnapshotAsync(LinkScope.History, token, historyLimit: 32).ConfigureAwait(false);
        var seen = await ReadSeenAsync(token).ConfigureAwait(false);
        if (!seen.ContainsKey("@" + binding)) seen.Clear();
        return LinkSyncPolicy.ProgressRows(rows, seen, Now);
    }

    private async Task<Dictionary<string,long>> ReadSeenAsync(CancellationToken token)
    {
        var old = await database.GetSettingAsync(Seen, token).ConfigureAwait(false);
        return old == null ? [] : JsonSerializer.Deserialize<Dictionary<string,long>>(old) ?? [];
    }

    private async Task<List<SyncItem>> ReadSnapshotAsync(LinkScope scopes, CancellationToken token, bool countExcluded = false,
        int historyLimit = DatabaseService.LinkQueryLimit)
    {
        var rows = new List<SyncItem>();
        var now = Now;
        void Exclude() { if (countExcluded) Excluded++; }
        void Add(SyncItem row)
        {
            if (LinkSyncPolicy.Valid(row, scopes, now)) rows.Add(row);
            else Exclude();
        }
        if (scopes.HasFlag(LinkScope.Preferences))
        {
            foreach (var row in await database.LinkedPreferencesAsync(token).ConfigureAwait(false))
                Add(row);
        }
        if ((scopes & ~LinkScope.Preferences) == 0) return rows;
        var repos = await config().GetImportsAsync(token).ConfigureAwait(false);
        if (scopes.HasFlag(LinkScope.Repositories))
        {
            foreach (var repo in repos.Where(e => LinkSyncPolicy.PublicRepository(e.Url)))
                Add(new((int)LinkScope.Repositories, repo.Url, 1, Title: repo.Name));
        }
        var sites = ByDigest(repos);
        // An older build could have saved the literal spelling of a new
        // internal alias. Never attach that row to a new source by key alone.
        var unique = repos.SelectMany(repo => repo.Document.Sites)
            .Where(site => !RepositorySiteKeyConverter.IsEscaped(site.Key))
            .GroupBy(site => site.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => LinkIdentity.Digest(group.Single()), StringComparer.Ordinal);
        string? Resolve(string key, string? digest)
        {
            if (digest != null) return sites.TryGetValue(digest, out var site) && site.Key == key ? digest : null;
            return unique.TryGetValue(key, out var single) && single.Length != 0 ? single : null;
        }
        if (scopes.HasFlag(LinkScope.History))
        {
            foreach (var row in await database.GetHistoryAsync(historyLimit, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod") continue;
                try
                {
                    var play = row.ReadRequest();
                    var digest = play == null ? null : Resolve(play.SiteKey,
                        play.LinkedSiteDigest ?? play.Item?.LinkedSiteDigest ?? play.Item?.LibrarySiteDigest);
                    if (play == null || digest == null) { Exclude(); continue; }
                    var line = play.Lines.ElementAtOrDefault(play.LineIndex);
                    var episode = line?.Episodes.ElementAtOrDefault(play.EpisodeIndex);
                    Add(new((int)LinkScope.History, play.VodId, row.UpdatedAt.ToUnixTimeMilliseconds(), digest,
                        row.Title, line?.Name ?? "", episode?.Name ?? "", row.PositionMs, row.DurationMs));
                }
                catch (JsonException) { Exclude(); }
            }
        }
        if (scopes.HasFlag(LinkScope.Favorites))
        {
            foreach (var row in await database.GetFavoritesAsync(DatabaseService.LinkQueryLimit, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "Vod") continue;
                try
                {
                    var vod = JsonSerializer.Deserialize<VodItem>(row.DataJson, JsonUtil.Options);
                    var digest = vod == null ? null : Resolve(vod.SiteKey, vod.LinkedSiteDigest ?? vod.LibrarySiteDigest);
                    if (vod == null || digest == null) { Exclude(); continue; }
                    Add(new((int)LinkScope.Favorites, vod.Id, row.AddedAt.ToUnixTimeMilliseconds(), digest, row.Title));
                }
                catch (JsonException) { Exclude(); }
            }
        }
        return rows;
    }

    // Remember the last common revision by digest only. Missing entries are not deletion commands.
    // Removing a record locally suppresses re-import until a newer viewing or bookmark.
    internal async Task<(int Applied, int Deferred)> MergeAsync(LinkScope scopes, List<SyncItem> sent,
        JsonElement reply, CancellationToken token, string binding = "", bool progress = false)
    {
        token.ThrowIfCancellationRequested();
        if (progress && ((scopes & ~LinkScope.History) != 0 || sent.Count > LinkSyncPolicy.ProgressLimit ||
            sent.Any(row => row.Scope != (int)LinkScope.History)))
            throw new InvalidDataException("播放进度超出同步范围。");
        var rows = LinkSyncPolicy.Decode(reply, scopes, Now);
        // 'sent' is one wire batch, not the complete local library. Re-read all bounded
        // local revisions so older replies outside that batch are not treated as additions.
        var local = rows.Count == 0 ? new Dictionary<string,SyncItem>(StringComparer.Ordinal) :
            LinkSyncPolicy.Newest(await ReadSnapshotAsync(scopes, token).ConfigureAwait(false))
                .ToDictionary(row => row.Key, StringComparer.Ordinal);
        var seen = await ReadSeenAsync(token).ConfigureAwait(false);
        var deferred = 0;
        var applied = 0;
        // The local certificate rotates on unpair. Deletions from the previous pairing
        // must not suppress first imports from a different phone.
        var marker = "@" + binding;
        var changed = !seen.ContainsKey(marker);
        if (changed) seen.Clear();
        void Remember(SyncItem row)
        {
            if (row.Scope == (int)LinkScope.Preferences || seen.GetValueOrDefault(row.Identity) >= row.At) return;
            seen.Remove(row.Identity);
            seen[row.Identity] = row.At;
            changed = true;
        }
        foreach (var row in sent) Remember(row);
        var additions = rows.Where(row => !local.TryGetValue(row.Key, out var here)
            ? row.At > seen.GetValueOrDefault(row.Identity)
            : row.Scope == (int)LinkScope.Preferences
                ? row.At > here.At || (row.At == here.At && StringComparer.Ordinal.Compare(row.Value, here.Value) > 0)
                : row.At > here.At && row.Scope == (int)LinkScope.History).ToArray();
        var needsLibrary=additions.Any(row => row.Scope!=(int)LinkScope.Preferences);
        var knownRepositories = needsLibrary
            ? (await config().GetImportsAsync(token).ConfigureAwait(false)).Select(repo => repo.Url).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>();
        foreach (var row in additions.Where(r => r.Scope == (int)LinkScope.Repositories && knownRepositories.Contains(r.Id))) Remember(row);
        var repositories = additions.Where(r => r.Scope == (int)LinkScope.Repositories && !knownRepositories.Contains(r.Id)).ToArray();
        var selected = LinkSyncPolicy.Rotate(repositories, _importCursor, 3);
        if (selected.Count > 0) _importCursor = selected[^1].Identity;
        var imports = await Task.WhenAll(selected.Select(async row =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                return (Row: row, Added: await config().AddLinkedRepositoryAsync(row.Id, row.Title, timeout.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or IOException or HttpRequestException
                 or InvalidDataException or JsonException) { return (Row: row, Added: false); }
        })).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var imported in imports)
        {
            if (imported.Added) { applied++; Remember(imported.Row); }
            else deferred++;
        }
        deferred += repositories.Length - selected.Count;
        var records = additions.Where(r => r.Scope != (int)LinkScope.Repositories).ToArray();
        IReadOnlyList<ImportedRepository> importsNow = needsLibrary ? await config().GetImportsAsync(token).ConfigureAwait(false) : [];
        var sites = records.Any(r => r.Site.Length != 0) ? ByDigest(importsNow) : new Dictionary<string,SourceSite>();
        var unambiguousKeys = importsNow.SelectMany(repo => repo.Document.Sites)
            .Where(site => !RepositorySiteKeyConverter.IsEscaped(site.Key))
            .GroupBy(site => site.Key, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var valid = records.Where(r => r.Scope == (int)LinkScope.Preferences || sites.ContainsKey(r.Site)).ToList();
        deferred += records.Length - valid.Count;
        var result = await database.ApplyLinkedAsync(valid, sites, token, unambiguousKeys).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var row in result.Accepted) Remember(row);
        deferred += result.Deferred;
        if (changed)
        {
            if (seen.Count > 1600) seen = seen.TakeLast(1400).ToDictionary();
            seen[marker] = 1;
            await database.SetSettingAsync(Seen, JsonSerializer.Serialize(seen), token).ConfigureAwait(false);
        }
        applied += result.Count;
        if (applied > 0)
        {
            // Full reconciliation can carry nothing but a changed resume point.
            // Notify after the database accepted an actual write, regardless of
            // the wire batch type. A mixed batch must refresh both collections.
            var history = result.Accepted.Count(row => row.Scope == (int)LinkScope.History);
            if (history > 0) ProgressApplied?.Invoke();
            if (applied > history) Applied?.Invoke(result.Preferences);
        }
        return (applied, deferred);
    }

    // A key is only unique inside a repository. Never let switching the active
    // repository change the source of a linked card, favorite or resume point.
    internal static SourceSite? BoundSite(AppServices services, string key, string digest)
    {
        if (!LinkWire.IsKey(digest) || string.IsNullOrEmpty(key)) return null;
        SourceSite? match = null;
        foreach (var repository in services.Config.Repositories)
        foreach (var site in repository.Document.Sites)
        {
            if (site.Key != key || LinkIdentity.Digest(site) != digest) continue;
            if (match != null) return null;
            match = site;
        }
        return match;
    }

    internal static SourceSite? SiteFor(AppServices services, VodItem item) =>
        (item.LinkedSiteDigest ?? item.LibrarySiteDigest) is { } digest
            ? BoundSite(services,item.SiteKey,digest) : services.Config.FindSite(item.SiteKey);

    internal static bool AmbiguousLibraryKey(AppServices services,string key) =>
        key.Length != 0 && key != "local" && key != Vod.Native.BilibiliVodProvider.LibraryKey &&
        (RepositorySiteKeyConverter.IsEscaped(key) || services.Config.Repositories.SelectMany(repo => repo.Document.Sites)
            .Where(candidate => candidate.Key == key).Take(2).Count() > 1);

    // Read a saved object independently of the active repository. An old key
    // with no digest is safe only while it has at most one possible owner.
    internal static bool CanOpenSaved(AppServices services,string key,string? digest) =>
        digest != null ? BoundSite(services,key,digest) != null : !AmbiguousLibraryKey(services,key);

    internal static void BindLibraryItem(AppServices services, SourceSite? site, VodItem item)
    {
        if (site == null || site.Key != item.SiteKey || item.SiteKey.Length == 0 || item.SiteKey == "local" ||
            site.Tool != SourceTool.None && !item.FromLinkedDevice) return;
        item.AmbiguousLibraryKey = AmbiguousLibraryKey(services,site.Key);
        var digest = LinkIdentity.Digest(site);
        if (digest.Length == 0 || !ReferenceEquals(BoundSite(services,site.Key,digest),site)) return;
        if (item.LinkedSiteDigest == null && !item.FromLinkedDevice) item.LibrarySiteDigest = digest;
    }

    // The digest proves provenance. It is also present on a freshly selected,
    // playable episode and does not by itself request another detail lookup.
    internal static bool NeedsResume(PlaybackRequest request, object? currentSession)
    {
        if ((request.LinkedSiteDigest ?? request.Item?.LinkedSiteDigest) == null) return false;
        if (string.IsNullOrWhiteSpace(request.Url)) return true;
        if (!request.Url.StartsWith(LinkEpisode.PhoneMarker,StringComparison.Ordinal) &&
            !request.Url.StartsWith(LinkEpisode.Marker,StringComparison.Ordinal)) return false;
        return currentSession == null || !ReferenceEquals(request.Item?.LinkedCatalogSession,currentSession);
    }

    internal static (int Line, int Episode)? ResumeEpisode(PlaybackRequest request, IReadOnlyList<PlaybackLine> lines)
    {
        var previous = request.Lines.ElementAtOrDefault(request.LineIndex);
        if (previous?.Episodes.ElementAtOrDefault(request.EpisodeIndex) is not { } selected) return null;
        var matches = lines.SelectMany((line,i) => line.Episodes.Select((episode,j) => (line,episode,i,j)))
            .Where(x => selected.Name.Length > 0 ? x.episode.Name == selected.Name : x.line.Episodes.Count == 1)
            .ToArray();
        var exact = matches.Where(x => x.line.Name == previous.Name).ToArray();
        var candidates = exact.Length == 0 ? matches : exact;
        return candidates.Length == 1 ? (candidates[0].i,candidates[0].j) : null;
    }

    internal static bool CanRenew(PlaybackRequest request, object? currentSession) =>
        currentSession != null && request.Item is { FromLinkedDevice: true, LinkedTemporary: false } item &&
        ReferenceEquals(item.LinkedCatalogSession,currentSession) && item.Id == request.VodId && !string.IsNullOrEmpty(item.Id) &&
        item.SiteKey == request.SiteKey && item.LinkedSiteDigest is { } digest && LinkWire.IsKey(digest) &&
        (request.LinkedSiteDigest == null || request.LinkedSiteDigest == digest) &&
        request.Url.StartsWith(LinkEpisode.PhoneMarker + digest + ":",StringComparison.Ordinal) &&
        request.Lines.ElementAtOrDefault(request.LineIndex)?.Episodes.ElementAtOrDefault(request.EpisodeIndex)?.Url == request.Url;

    internal static async Task ResolveResumeAsync(AppServices services, PlaybackRequest request, CancellationToken token,
        object? expiredSession = null, LinkRangeMedia? reconnect = null)
    {
        token.ThrowIfCancellationRequested();
        var connection = services.SiteLink.CurrentSession;
        var currentSession = connection?.CatalogStamp;
        if (reconnect != null && (expiredSession != null || !reconnect.CanReconnect(request,connection)))
            throw LinkSession.Unavailable("请重新连接原手机并检查本站媒体转发权限。");
        if (expiredSession != null && (!ReferenceEquals(expiredSession,currentSession) || !CanRenew(request,currentSession)))
            throw LinkSession.Unavailable("手机会话或原分集已变化，请重新打开详情。");
        if ((request.LinkedSiteDigest ?? request.Item?.LinkedSiteDigest) is not { } digest ||
            expiredSession == null && !NeedsResume(request,currentSession)) return;
        if (request.Item?.LinkedTemporary == true || LinkCatalog.Handle(request.VodId,LinkCatalog.Entry))
            throw LinkSession.Unavailable("手机临时目录已过期，请从原目录重新选择文件。");
        var site = BoundSite(services,request.SiteKey,digest);
        if (site == null || request.Item?.LinkedSiteDigest is { } itemDigest && digest != itemDigest)
            throw LinkSession.Unavailable("无法唯一确认联动记录的仓库和站点，请在片源管理中检查原仓库。");
        var session = services.Vod.PhoneSession(site);
        if (expiredSession != null && !ReferenceEquals(session,expiredSession) ||
            reconnect != null && !ReferenceEquals(session,currentSession)) throw LinkSession.Unavailable();
        if (!string.IsNullOrWhiteSpace(request.Url) && session == null)
            throw LinkSession.Unavailable("原分集需要已授权的手机，请重新连接并打开详情。");
        if (request.Url?.StartsWith(LinkEpisode.PhoneMarker,StringComparison.Ordinal) == true &&
            services.SiteLink.CurrentSession?.SupportsPlayback(digest) != true)
            throw LinkSession.Unavailable("手机尚未向电脑提供本站的分集解析，请检查手机授权或手动选择其他线路。");
        if (session == null && services.Vod.CatalogNotice(site) is { } notice) throw notice;
        var revision = services.Vod.CatalogRevision(site);
        var detail = await services.Vod.GetDetailAsync(site, request.VodId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (detail.LinkedAction || detail.Id != request.VodId || detail.SiteKey != request.SiteKey ||
            BoundSite(services,request.SiteKey,digest) != site ||
            revision != services.Vod.CatalogRevision(site) || session != services.Vod.PhoneSession(site) ||
            detail.FromLinkedDevice != (session != null) ||
            detail.FromLinkedDevice && (detail.LinkedSiteDigest != digest || !ReferenceEquals(session,detail.LinkedCatalogSession)))
            throw LinkSession.Unavailable("作品信息发生变化，请重新选择。");
        var lines = PlaybackParsing.ParseLines(detail);
        var (lineIndex,episodeIndex) = ResumeEpisode(request,lines)
            ?? throw LinkSession.Unavailable("原分集已变化，请从详情页选择正确的集数。");
        var line = lines[lineIndex];
        var episode = line.Episodes[episodeIndex];
        if (reconnect != null && (!ReferenceEquals(connection,services.SiteLink.CurrentSession) ||
            !reconnect.CanReconnect(request,connection) || detail.LinkedTemporary))
            throw LinkSession.Unavailable("重新连接时手机授权或原站点发生变化，请重新选择。");
        if ((expiredSession != null || reconnect != null) &&
            (line.Name != request.Lines[request.LineIndex].Name ||
             !episode.Url.StartsWith(LinkEpisode.PhoneMarker + digest + ":",StringComparison.Ordinal) ||
             episode.Url == request.Url))
            throw LinkSession.Unavailable("原线路或分集已变化，请从详情页重新选择。");
        BindLibraryItem(services,site,detail);
        request.Item = detail;
        request.Lines = lines;
        request.LineIndex = lineIndex;
        request.EpisodeIndex = episodeIndex;
        if (request.Url != episode.Url)
        {
            request.AudioTracks = [];
            request.Subtitles = [];
            request.CloudSubtitles = [];
            request.Danmaku = null;
        }
        request.PhoneMedia = null;
        request.Url = episode.Url;
        request.Picture = detail.BestPicture;
        request.Headers = LinkCatalog.MediaHeaders(site, detail.FromLinkedDevice);
        request.Subtitle = $"{site.Name} · {line.Name} · {episode.Name}";
        request.LinkedSiteDigest = detail.LinkedSiteDigest;
    }
}
