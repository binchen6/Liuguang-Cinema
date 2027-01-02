using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TV.Models;
using TV.Services.Link;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService
{
    internal event Action? LinkChanged;
    internal event Action? ProgressChanged;

    // A peer can be ahead by a minute. Compare a queued sample to the time
    // this specific version was seen here before advancing that version.
    internal static long? NextHistoryRevision(DateTimeOffset sample, long stored, long? observedTicks)
    {
        var at = sample.ToUnixTimeMilliseconds();
        if (at > stored || at == stored && observedTicks == null) return at;
        if (observedTicks == null || sample.UtcTicks <= observedTicks.Value ||
            stored > at + LinkSyncPolicy.ClockWindowMs) return null;
        return stored + 1;
    }

    private static async Task ObserveHistoryAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, long version, DateTimeOffset observed, CancellationToken token)
    {
        if (version < observed.ToUnixTimeMilliseconds()) return;
        await using var mark = connection.CreateCommand();
        mark.Transaction = transaction;
        mark.CommandText = "INSERT OR REPLACE INTO history_observation(history_id,updated,observed_ticks) VALUES($id,$at,$ticks)";
        mark.Parameters.AddWithValue("$id",id);
        mark.Parameters.AddWithValue("$at",version);
        mark.Parameters.AddWithValue("$ticks",observed.UtcTicks);
        await mark.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // Store only the source of the current history revision. Deletes cascade, and
    // an older backup or a later local write cannot inherit a stale marker.
    private async Task EnsureLinkedHistoryAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='linked_history'";
        if (await check.ExecuteScalarAsync(token).ConfigureAwait(false) != null) return;
        await using var transaction = connection.BeginTransaction();
        await using var create = connection.CreateCommand();
        create.Transaction = transaction;
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS linked_history (
                history_id TEXT PRIMARY KEY REFERENCES history(id) ON DELETE CASCADE,
                updated INTEGER NOT NULL);
            """;
        await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        if (_settings.ContainsKey("link.received.v1"))
        {
            // Older versions wrote a top-level digest on imported requests. A nested
            // card digest alone is common after local playback and does not qualify.
            await using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT id,updated,request FROM history WHERE kind='Vod' ORDER BY updated DESC LIMIT $limit";
            read.Parameters.AddWithValue("$limit",LinkQueryLimit);
            var markers = new List<(string Id,long At)>();
            await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var raw = reader.GetString(2);
                    if (!raw.Contains(nameof(PlaybackRequest.LinkedSiteDigest),StringComparison.Ordinal)) continue;
                    if (IsImportedHistory(raw)) markers.Add((reader.GetString(0),reader.GetInt64(1)));
                }
            foreach (var (id,at) in markers)
                await MarkLinkedHistoryAsync(connection,transaction,id,at,token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }

    private static bool IsImportedHistory(string raw)
    {
        // Only a synchronized placeholder has no address and a single empty
        // episode. Playing it locally retains provenance, not the remote quota.
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var row = doc.RootElement;
            return row.ValueKind == JsonValueKind.Object &&
                LinkWire.IsKey(row.String(nameof(PlaybackRequest.LinkedSiteDigest))) &&
                row.String("Url").Length == 0 && row.TryGetProperty("Lines",out var lines) &&
                lines.ValueKind == JsonValueKind.Array && lines.GetArrayLength() == 1 &&
                lines[0].ValueKind == JsonValueKind.Object && lines[0].TryGetProperty("Episodes",out var episodes) &&
                episodes.ValueKind == JsonValueKind.Array && episodes.GetArrayLength() == 1 &&
                episodes[0].ValueKind == JsonValueKind.Object && episodes[0].String("Url").Length == 0;
        }
        catch (JsonException) { return false; }
    }

    private static async Task MarkLinkedHistoryAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, long at, CancellationToken token)
    {
        await using var mark = connection.CreateCommand();
        mark.Transaction = transaction;
        mark.CommandText = "INSERT OR REPLACE INTO linked_history(history_id,updated) VALUES($id,$at)";
        mark.Parameters.AddWithValue("$id",id);
        mark.Parameters.AddWithValue("$at",at);
        await mark.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // All comparisons are repeated while holding the same write lock as local playback and preferences.
    // An older reply must not roll back a seek or overwrite a setting changed during the exchange.
    internal async Task<(int Count, bool Preferences, List<SyncItem> Accepted, int Deferred)> ApplyLinkedAsync(IReadOnlyList<SyncItem> rows,
        IReadOnlyDictionary<string, SourceSite> sites, CancellationToken token, IReadOnlySet<string>? unambiguousKeys = null)
    {
        if (rows.Count == 0) return (0, false, [], 0);
        await InitializeAsync(token).ConfigureAwait(false);
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(token).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            var updates = new Dictionary<string,string>();
            var count = 0;
            var accepted = new List<SyncItem>();
            var linked = new Dictionary<string,SyncItem>(StringComparer.Ordinal);
            var deferred = 0;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Scope == (int)LinkScope.Preferences)
                {
                    if (LinkedChoices.Setting(row.Id) is not { } setting ||
                        LinkSyncPolicy.Preference(row.Id, row.Value, true, _settings.GetValueOrDefault(setting)) is not { } value) continue;
                    var clock = LinkSyncPolicy.ClockKey(setting);
                    var local = long.TryParse(_settings.GetValueOrDefault(clock), out var stamp) ? stamp : _settings.ContainsKey(setting) ? 1L : 0L;
                    var existingVal = _settings.GetValueOrDefault(setting) ?? string.Empty;
                    var localWire = _choices.TryGetValue(row.Id, out var existingChoice)
                        ? existingChoice.Value
                        : LinkSyncPolicy.Preference(row.Id, existingVal, false) ?? string.Empty;
                    var losesTie = local == row.At && StringComparer.Ordinal.Compare(row.Value, localWire) <= 0;
                    if (local > row.At || losesTie || !LinkSyncPolicy.Valid(row,LinkScope.Preferences,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) continue;
                    updates[setting] = value;
                    updates[clock] = row.At.ToString(CultureInfo.InvariantCulture);
                    count++;
                    continue;
                }
                if (!sites.TryGetValue(row.Site, out var site) || LinkIdentity.Digest(site) != row.Site)
                { deferred++; continue; }
                var mobileHistory = row.Scope == (int)LinkScope.History;
                PlaybackRequest? previousPlayback = null;
                WatchedEpisode? checkpoint = null;
                var owner = new VodOwner(site.Key,row.Id,row.Site,unambiguousKeys?.Contains(site.Key) != true);
                var historyId = await ResolveRecordIdAsync(connection,transaction,owner,mobileHistory,false,token).ConfigureAwait(false);
                if (historyId == null) { deferred++; continue; }
                // Legacy primary keys omit repository identity. Never overwrite another digest,
                // or an unbound legacy row when the same key exists in multiple repositories.
                await using (var existing = connection.CreateCommand())
                {
                    existing.Transaction = transaction;
                    existing.CommandText = row.Scope == (int)LinkScope.History
                        ? "SELECT kind,request,EXISTS(SELECT 1 FROM linked_history l WHERE l.history_id=h.id AND l.updated=h.updated) FROM history h WHERE h.id=$id"
                        : "SELECT kind,data FROM favorites WHERE id=$id";
                    existing.Parameters.AddWithValue("$id", historyId);
                    await using var reader = await existing.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        string? digest = null;
                        var matches = reader.GetString(0) == "Vod";
                        try
                        {
                            if (row.Scope == (int)LinkScope.History)
                            {
                                mobileHistory = reader.GetBoolean(2);
                                var request = JsonSerializer.Deserialize<PlaybackRequest>(reader.GetString(1), JsonUtil.Options);
                                previousPlayback = request;
                                matches &= request?.SiteKey == site.Key && request.VodId == row.Id;
                                digest = request?.LinkedSiteDigest ?? request?.Item?.LinkedSiteDigest ?? request?.Item?.LibrarySiteDigest;
                            }
                            else
                            {
                                var item = JsonSerializer.Deserialize<VodItem>(reader.GetString(1), JsonUtil.Options);
                                matches &= item?.SiteKey == site.Key && item.Id == row.Id;
                                digest = item?.LinkedSiteDigest ?? item?.LibrarySiteDigest;
                            }
                        }
                        catch (JsonException) { matches = false; }
                        if (!matches || (digest != null ? digest != row.Site : unambiguousKeys?.Contains(site.Key) != true))
                        { deferred++; continue; }
                    }
                }
                var vod = new VodItem { Id = row.Id, Name = row.Title, SiteKey = site.Key, SiteName = site.Name,
                    LinkedSiteDigest = row.Site };
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$id", historyId);
                command.Parameters.AddWithValue("$title", row.Title);
                command.Parameters.AddWithValue("$at", row.At);
                if (row.Scope == (int)LinkScope.Favorites)
                {
                    command.CommandText = """
                        INSERT OR IGNORE INTO favorites(id,title,picture,kind,subtitle,added,data)
                        VALUES($id,$title,'','Vod',$subtitle,$at,$data)
                        """;
                    command.Parameters.AddWithValue("$subtitle", site.Name);
                    command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(vod, JsonUtil.Options));
                }
                else if (row.Scope == (int)LinkScope.History)
                {
                    var request = new PlaybackRequest
                    {
                        Kind = PlaybackKind.Vod, SiteKey = site.Key, VodId = row.Id, Title = row.Title, Item = vod,
                        Subtitle = string.Join(" · ", new[] { site.Name, row.Line, row.Episode }.Where(s => s.Length != 0)),
                        LinkedSiteDigest = row.Site,
                        Lines = [new PlaybackLine { Name = row.Line, Episodes = [new Episode { Name = row.Episode }] }]
                    };
                    // Keep an existing series resumable, but never copy a
                    // URL, credential, or expired session handle into a new
                    // phone checkpoint. Ambiguous episode names stay unresolved.
                    if (previousPlayback != null && previousPlayback.Lines.Any(line => line.Episodes.Count > 1) &&
                        LinkSync.ResumeEpisode(request,previousPlayback.Lines) is { } selected &&
                        previousPlayback.Lines[selected.Line].Name == row.Line)
                    {
                        request.Lines = previousPlayback.Lines.Select(line => new PlaybackLine
                        {
                            Name = line.Name,
                            Episodes = line.Episodes.Select(ep => new Episode { Name = ep.Name }).ToList()
                        }).ToList();
                        request.LineIndex = selected.Line;
                        request.EpisodeIndex = selected.Episode;
                        checkpoint = WatchedEpisode.Capture(request,row.Position,row.Duration,
                            DateTimeOffset.FromUnixTimeMilliseconds(row.At));
                    }
                    command.CommandText = """
                        INSERT INTO history(id,title,picture,kind,subtitle,position,duration,updated,request)
                        VALUES($id,$title,'','Vod',$subtitle,$position,$duration,$at,$data)
                        ON CONFLICT(id) DO UPDATE SET title=excluded.title,subtitle=excluded.subtitle,position=excluded.position,
                            duration=excluded.duration,updated=excluded.updated,request=excluded.request
                        WHERE excluded.updated > history.updated AND history.kind='Vod'
                        """;
                    command.Parameters.AddWithValue("$position", row.Position);
                    command.Parameters.AddWithValue("$duration", row.Duration);
                    command.Parameters.AddWithValue("$subtitle", request.Subtitle);
                    command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(request, JsonUtil.Options));
                }
                else continue;
                var written = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                count += written;
                if (written != 0) accepted.Add(row);
                if (written != 0 && row.Scope == (int)LinkScope.History)
                    await ObserveHistoryAsync(connection,transaction,historyId,row.At,DateTimeOffset.UtcNow,token).ConfigureAwait(false);
                if (written != 0 && checkpoint != null)
                {
                    await WriteEpisodeAsync(connection,transaction,historyId,checkpoint,recording:false,token).ConfigureAwait(false);
                    await TrimEpisodeHistoryAsync(connection,transaction,historyId,token).ConfigureAwait(false);
                }
                if (written != 0 && mobileHistory)
                {
                    await MarkLinkedHistoryAsync(connection,transaction,historyId,row.At,token).ConfigureAwait(false);
                    linked[historyId] = row;
                }
            }
            if (linked.Count > 0)
            {
                // Keep the phone's native history window independently of desktop views.
                // Never acknowledge an older incoming row that did not fit in that window.
                await using var trim = connection.CreateCommand();
                trim.Transaction = transaction;
                trim.CommandText = """
                    DELETE FROM history WHERE id IN (
                        SELECT h.id FROM linked_history l JOIN history h ON l.history_id=h.id AND l.updated=h.updated
                        ORDER BY h.updated DESC,h.rowid DESC LIMIT -1 OFFSET 300
                    ) RETURNING id
                    """;
                await using var removed = await trim.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await removed.ReadAsync(token).ConfigureAwait(false))
                    if (linked.TryGetValue(removed.GetString(0),out var skipped) && accepted.Remove(skipped))
                    { count--; deferred++; }
            }
            token.ThrowIfCancellationRequested();
            await PersistSettingsAsync(connection,transaction,updates,token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            PublishSettings(updates);
            return (count, updates.Count != 0, accepted, deferred);
        }
        finally { _writeLock.Release(); }
    }
}
