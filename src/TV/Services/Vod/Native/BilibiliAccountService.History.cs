using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Vod.Native;

internal sealed record BilibiliCursor(long Max, long ViewAt, string Business);
internal sealed record BilibiliHistoryPage(IReadOnlyList<BilibiliHistory> Rows, BilibiliCursor? Next, int Unavailable);

internal sealed record BilibiliHistory(VodItem Item, long Aid, long Cid, long EpisodeId,
    long PositionMs, long DurationMs, DateTimeOffset UpdatedAt)
{
    internal HistoryEntry ForLibrary(int revision) => new()
    {
        Id = DatabaseService.GetVodId(BilibiliVodProvider.LibraryKey, Item.Id),
        Title = Item.Name, Picture = Item.Picture, Kind = "Vod",
        Subtitle = Item.Remarks.Length > 0 ? "B 站历史 · " + Item.Remarks : "B 站历史",
        PositionMs = PositionMs, DurationMs = DurationMs, UpdatedAt = UpdatedAt,
        AccountRevision = revision, AccountItem = Item
    };

    // History can outlive a part or its order. Never fall back to an index, name or another episode.
    internal bool Matches(string address)
    {
        var parts = address.Split('+');
        if (parts.Length != (EpisodeId == 0 ? 2 : 3) || !long.TryParse(parts[0], NumberStyles.None,
            CultureInfo.InvariantCulture, out var aid) || aid <= 0) return false;
        if (EpisodeId == 0 && Aid > 0 && aid != Aid) return false;
        if (Cid > 0 && parts[1] != Cid.ToString(CultureInfo.InvariantCulture)) return false;
        return EpisodeId > 0 ? parts[2] == "ep" + EpisodeId.ToString(CultureInfo.InvariantCulture) : Cid > 0;
    }
}

public sealed partial class BilibiliAccountService
{
    private readonly object _historyLock = new();
    private readonly Dictionary<string, BilibiliHistory> _recent = new(StringComparer.Ordinal);

    internal static string HistoryPath(BilibiliCursor? cursor)
    {
        const string path = "/x/web-interface/history/cursor?ps=30";
        if (cursor is null) return path;
        if (!ValidCursor(cursor)) throw new InvalidDataException("B 站历史游标无效。");
        return path + FormattableString.Invariant($"&max={cursor.Max}&view_at={cursor.ViewAt}&business={cursor.Business}");
    }

    private static bool ValidCursor(BilibiliCursor cursor) =>
        cursor.Max > 0 && cursor.ViewAt > 0 && cursor.Business.Length is > 0 and <= 32 &&
        cursor.Business.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal async Task<BilibiliHistoryPage> ReadHistoryAsync(BilibiliIdentity user, BilibiliCursor? cursor, CancellationToken token)
    {
        var data = await ReadPersonalAsync(user, HistoryPath(cursor), token).ConfigureAwait(false);
        var page = ParseHistory(data, cursor, DateTimeOffset.UtcNow);
        lock (_historyLock)
        {
            EnsureCurrent(user.Revision, token);
            if (!PrivateMode)
            {
                if (cursor == null) _recent.Clear();
                foreach (var row in page.Rows)
                    if (!_recent.TryGetValue(row.Item.Id, out var old) || row.UpdatedAt > old.UpdatedAt)
                        _recent[row.Item.Id] = row;
                if (_recent.Count > 600)
                    foreach (var id in _recent.Keys.Take(_recent.Count - 600).ToArray()) _recent.Remove(id);
            }
        }
        return page;
    }

    internal BilibiliHistory? Recent(string id, DateTimeOffset local)
    {
        lock (_historyLock)
            return !PrivateMode && _recent.TryGetValue(id, out var row) && row.UpdatedAt > local ? row : null;
    }

    internal static BilibiliHistoryPage ParseHistory(JsonElement data, BilibiliCursor? previous, DateTimeOffset now)
    {
        var list = Value(data, "list");
        if (list.ValueKind == JsonValueKind.Null) return new([], null, 0);
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("B 站历史记录格式无法识别。");
        static long Read(JsonElement value, string key) => BilibiliVodProvider.Long(value, key);
        var rows = new List<BilibiliHistory>();
        var unavailable = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var history = Value(entry, "history");
            var kind = Text(history, "business");
            var id = BilibiliVodProvider.HistoryId(history, entry);
            var title = PlaybackParsing.StripHtml(Text(entry, "title")).Trim();
            var time = Read(entry, "view_at");
            var cid = Read(history, "cid");
            var epid = kind == "pgc" ? Read(history, "epid") : 0;
            var progress = Read(entry, "progress");
            var duration = Read(entry, "duration");
            if (id.Length == 0 || title.Length == 0 || time <= 0 || time > now.ToUnixTimeSeconds() + 300 ||
                kind == "archive" && cid <= 0 || kind == "pgc" && epid <= 0 || progress is < -1 or > 604800 ||
                duration is < 0 or > 604800 || duration > 0 && progress > duration + 5)
            {
                unavailable++;
                continue;
            }
            var position = progress == -1 ? duration : duration > 0 ? Math.Min(duration, progress) : progress;
            var label = Text(history, "part").Trim();
            if (label.Length == 0) label = Text(entry, "show_title").Trim();
            var item = new VodItem
            {
                SiteKey = BilibiliVodProvider.LibraryKey, SiteName = "哔哩哔哩", Id = id, Name = title,
                Picture = BilibiliVodProvider.LibraryPicture(entry), Director = Text(entry, "author_name"),
                Remarks = progress == -1 ? "已看完" : label, TypeName = kind == "pgc" ? "剧集" : "视频"
            };
            rows.Add(new(item, kind == "archive" ? Read(history, "oid") : 0, cid, epid,
                position * 1000, duration * 1000, DateTimeOffset.FromUnixTimeSeconds(time)));
        }
        var raw = Value(data, "cursor");
        var cursor = new BilibiliCursor(Read(raw, "max"), Read(raw, "view_at"), Text(raw, "business"));
        var next = list.GetArrayLength() > 0 && ValidCursor(cursor) && cursor != previous &&
            (previous == null || cursor.ViewAt <= previous.ViewAt) && Value(data, "has_more").ValueKind != JsonValueKind.False
                ? cursor : null;
        return new(rows.OrderByDescending(row => row.UpdatedAt).DistinctBy(row => row.Item.Id).ToArray(), next, unavailable);
    }
}

public sealed partial class BilibiliVodProvider
{
    internal static string HistoryId(JsonElement history, JsonElement entry)
    {
        if (Text(history, "business") == "archive")
        {
            var bvid = Text(history, "bvid");
            if (IsBvid(bvid)) return bvid;
            return Long(history, "oid") is > 0 and var aid ? aid.ToString(CultureInfo.InvariantCulture) : "";
        }
        if (Text(history, "business") != "pgc") return "";
        var season = Long(entry, "season_id");
        if (season <= 0) season = Long(history, "season_id");
        if (season > 0) return "ss" + season.ToString(CultureInfo.InvariantCulture);
        foreach (var address in new[] { Text(entry, "uri"), Text(history, "uri") })
            if (Uri.TryCreate(address, UriKind.Absolute, out _) && DirectVideo(address) is { } id &&
                id.StartsWith("ss", StringComparison.Ordinal)) return id;
        var episode = Long(history, "epid");
        return episode > 0 ? "ep" + episode.ToString(CultureInfo.InvariantCulture) : "";
    }
}
