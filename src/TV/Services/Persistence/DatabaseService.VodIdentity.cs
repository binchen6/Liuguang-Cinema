using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TV.Models;
using TV.Services.Link;

namespace TV.Services.Persistence;

public sealed partial class DatabaseService
{
    // Keep the legacy key wherever it is safe. A collision gets a second,
    // deterministic key in the existing table, so deletes and episode FKs keep working.
    private readonly record struct VodOwner(string Site,string Work,string? Digest,bool Ambiguous)
    {
        internal bool CanResolve => Digest != null ? LinkWire.IsKey(Digest) : !Ambiguous;
        internal string Basic => GetVodId(Site,Work);
        internal string? Scoped => Digest == null ? null : "vod2:" + Digest + ":" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Site.Length}:{Site}{Work}")));

        internal static VodOwner Of(VodItem item) =>
            new(item.SiteKey,item.Id,item.LinkedSiteDigest ?? item.LibrarySiteDigest,item.AmbiguousLibraryKey);

        internal static VodOwner Of(PlaybackRequest request) =>
            new(request.SiteKey,request.VodId,request.LinkedSiteDigest ?? request.Item?.LinkedSiteDigest ??
                request.Item?.LibrarySiteDigest,request.Item?.AmbiguousLibraryKey == true);

        internal bool Accepts(VodOwner existing) =>
            Site == existing.Site && Work == existing.Work &&
            (existing.Digest == null ? !Ambiguous && (Digest == null || !RepositorySiteKeyConverter.IsEscaped(Site))
                                     : existing.Digest == Digest);

        // Read just the identity, not thousands of episodes, headers or URLs.
        internal static VodOwner? Read(string json,bool history)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var item = history && root.TryGetProperty("Item",out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested : root;
                var key = root.String("SiteKey");
                var work = root.String(history ? "VodId" : "vod_id");
                var digest = root.String("LinkedSiteDigest");
                if (digest.Length == 0) digest = item.String("LinkedSiteDigest");
                if (digest.Length == 0) digest = item.String("LibrarySiteDigest");
                return new(key,work,digest.Length == 0 ? null : digest,false);
            }
            catch (JsonException) { return null; }
        }
    }

    internal static string PendingHistoryId(PlaybackRequest request) => request.Kind == PlaybackKind.Vod
        ? VodOwner.Of(request).Scoped ?? $"pending:{request.SiteKey.Length}:{request.SiteKey}{request.VodId}" : GetRequestId(request);

    private static async Task<string?> ResolveRecordIdAsync(SqliteConnection connection,SqliteTransaction? transaction,
        VodOwner owner,bool history,bool allowNewScope,CancellationToken token,bool requireExisting = false,bool preferScoped = false)
    {
        if (!owner.CanResolve) return null;
        var basic = owner.Basic;
        var scoped = owner.Scoped;
        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = history
            ? "SELECT id,kind,request FROM history WHERE id IN ($basic,$scoped) ORDER BY id=$scoped DESC LIMIT 1"
            : "SELECT id,kind,data FROM favorites WHERE id IN ($basic,$scoped) ORDER BY id=$scoped DESC LIMIT 1";
        read.Parameters.AddWithValue("$basic",basic);
        read.Parameters.AddWithValue("$scoped",scoped ?? basic);
        await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return requireExisting ? null : preferScoped ? scoped : basic;
        var id = reader.GetString(0);
        if (reader.GetString(1) == "Vod" && VodOwner.Read(reader.GetString(2),history) is { } existing &&
            owner.Accepts(existing)) return id;
        // Never repurpose a scoped key or overwrite a legacy row of uncertain origin.
        return allowNewScope && id != scoped ? scoped : null;
    }

    private static async Task<string> RestoreRecordIdAsync(SqliteConnection connection,SqliteTransaction transaction,
        string id,string json,bool history,CancellationToken token)
    {
        if (!id.StartsWith("vod:",StringComparison.Ordinal) && !id.StartsWith("vod2:",StringComparison.Ordinal)) return id;
        var owner = VodOwner.Read(json,history);
        if (owner is not { } record || id != record.Basic && id != record.Scoped)
        {
            // Old backups sometimes have a redacted URL in the key. Preserve
            // an unoccupied old key, but never let it replace another owner.
            await using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = history ? "SELECT request FROM history WHERE id=$id" : "SELECT data FROM favorites WHERE id=$id";
            check.Parameters.AddWithValue("$id",id);
            var existing = await check.ExecuteScalarAsync(token).ConfigureAwait(false);
            if (id.StartsWith("vod:",StringComparison.Ordinal) && (existing == null || existing as string == json)) return id;
            throw new InvalidDataException("备份中的作品标识与现有记录冲突，未覆盖原数据。");
        }
        // An offline backup cannot establish that an unknown legacy row belongs
        // to this source. Preserve an authenticated secondary key even when a
        // snapshot is restored in descending date order onto a clean database.
        return await ResolveRecordIdAsync(connection,transaction,record with { Ambiguous = record.Digest != null },
            history,true,token,preferScoped:id == record.Scoped).ConfigureAwait(false)
            ?? throw new InvalidDataException("备份中的作品无法确认原仓库，未覆盖原数据。");
    }

    internal async Task<HistoryEntry?> GetVodHistoryAsync(VodItem item,CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        var owner = VodOwner.Of(item);
        if (!owner.CanResolve) return null;
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,title,picture,kind,subtitle,position,duration,updated,request FROM history
            WHERE id IN ($basic,$scoped) ORDER BY id=$scoped DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$basic",owner.Basic);
        command.Parameters.AddWithValue("$scoped",owner.Scoped ?? owner.Basic);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetString(3) != "Vod") return null;
        var row = ReadHistoryEntry(reader);
        return VodOwner.Read(row.RequestJson,true) is { } actual && owner.Accepts(actual) ? row : null;
    }

    internal async Task<bool> IsVodFavoriteAsync(VodItem item,CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await using var connection = await OpenAsync(token).ConfigureAwait(false);
        return await ResolveRecordIdAsync(connection,null,VodOwner.Of(item),false,false,token,
            requireExisting:true).ConfigureAwait(false) != null;
    }

    internal Task SetVodFavoriteAsync(VodItem item,bool favorite,CancellationToken token = default) =>
        favorite && item.LinkedTemporary ? Task.FromException(new InvalidDataException("手机临时目录条目无法保存。")) :
        SetFavoriteCoreAsync(GetVodId(item.SiteKey,item.Id),item.Name,item.BestPicture,"Vod",item.SiteName,
            JsonSerializer.Serialize(item,JsonUtil.Options),favorite,VodOwner.Of(item),token);
}
