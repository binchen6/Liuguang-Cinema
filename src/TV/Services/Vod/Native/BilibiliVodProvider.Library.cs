using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Playback;

namespace TV.Services.Vod.Native;

public sealed partial class BilibiliVodProvider
{
    internal const string LibraryKey = "app:personal:bilibili";

    internal static bool ReservedKey(string? key) => string.Equals(key?.Trim(), LibraryKey, StringComparison.OrdinalIgnoreCase);

    private static bool PositiveId(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;

    // Old desktop builds also used BV...@aid for an ordinary video.
    internal static bool ValidLibraryItem(VodItem item)
    {
        if (!ReservedKey(item.SiteKey)) return true;
        if (item is not { SiteKey: LibraryKey, SiteName: "哔哩哔哩", FromLinkedDevice: false,
            LinkedAction: false, LibrarySiteDigest: null, LinkedSiteDigest: null, Id.Length: > 0 and <= 40 }) return false;
        var id = item.Id;
        return IsBvid(id) || PositiveId(id) ||
            (id.StartsWith("ss", StringComparison.Ordinal) || id.StartsWith("ep", StringComparison.Ordinal)) && PositiveId(id[2..]) ||
            id.Length > 13 && id[12] == '@' && IsBvid(id[..12]) && PositiveId(id[13..]);
    }

    internal static bool ValidLibraryPlayback(PlaybackRequest request)
    {
        if (!ReservedKey(request.SiteKey) && !ReservedKey(request.Item?.SiteKey)) return true;
        if (request is not { Kind: PlaybackKind.Vod, SiteKey: LibraryKey, IsIncomingCast: false, LinkedSiteDigest: null,
            Headers.Count: 0, Url.Length: > 0 and <= 80, Item: { SiteKey: LibraryKey, PlayFrom: "B站",
                PlayUrl.Length: > 0 } item } || !ValidLibraryItem(item) || request.VodId != item.Id) return false;
        var parts = request.Url.Split('+');
        if (parts.Length is < 2 or > 3 || !PositiveId(parts[0]) || !PositiveId(parts[1])) return false;
        var series = item.Id.StartsWith("ss", StringComparison.Ordinal) || item.Id.StartsWith("ep", StringComparison.Ordinal);
        if (series != (parts.Length == 3) || series && (!parts[2].StartsWith("ep", StringComparison.Ordinal) ||
            !PositiveId(parts[2][2..]))) return false;
        if (PositiveId(item.Id) && item.Id != parts[0] ||
            item.Id.Length > 13 && item.Id[12] == '@' && item.Id[13..] != parts[0]) return false;
        return request.Lines?.ElementAtOrDefault(request.LineIndex)?.Episodes?.ElementAtOrDefault(request.EpisodeIndex)?.Url == request.Url &&
            item.PlayUrl.Split('#').Any(part => part.EndsWith("$" + request.Url, StringComparison.Ordinal));
    }

    internal static SourceSite NewLibrarySite() => new()
    {
        Key = LibraryKey, Name = "哔哩哔哩", Api = "csp_Bili", Type = 3, IsPersonalBilibili = true,
        Searchable = 0, Filterable = 0, QuickSearch = 0, Changeable = 0
    };

    internal static BilibiliListPage ParseLibraryPage(JsonElement data, int section, int page, int followStatus = 0)
    {
        var favorite = section == 0;
        var list = Value(data, favorite ? "medias" : "list");
        if (list.ValueKind == JsonValueKind.Null) return new([], false, 0);
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("B 站列表格式无法识别。");
        var entries = new List<VodItem>();
        var added = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unavailable = 0;
        foreach (var item in list.EnumerateArray())
        {
            var name = PlaybackParsing.StripHtml(Text(item, "title")).Trim();
            string id;
            string director;
            string label;
            if (favorite)
            {
                // Audio, deleted entries and article IDs must not be interpreted as video IDs.
                var bvid = Text(item, "bvid");
                if (!IsBvid(bvid)) bvid = Text(item, "bv_id");
                var aid = Long(item, "id");
                if (Long(item, "type") != 2 || name is "" or "已失效视频" or "失效视频" ||
                    (Long(item, "attr") & 9) != 0 || (!IsBvid(bvid) && aid <= 0))
                {
                    unavailable++;
                    continue;
                }
                id = IsBvid(bvid) ? bvid : aid.ToString(CultureInfo.InvariantCulture);
                director = Text(Value(item, "upper"), "name");
                var seconds = Long(item, "duration");
                label = seconds is > 0 and <= 604800
                    ? seconds < 3600 ? $"{seconds / 60}:{seconds % 60:00}" : $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
                    : "";
            }
            else
            {
                // Some API versions return a mixed list despite the requested status.
                // Older entries may not expose the field, so only filter known mismatches.
                var status = Long(item, "follow_status");
                if (followStatus is >= 1 and <= 3 && status is >= 1 and <= 3 && status != followStatus) continue;
                var season = Long(item, "season_id");
                if (season <= 0 || name.Length == 0) { unavailable++; continue; }
                id = "ss" + season.ToString(CultureInfo.InvariantCulture);
                director = Text(item, "season_type_name");
                label = Text(Value(item, "new_ep"), "index_show");
                if (label.Length == 0) label = Text(item, "index_show");
            }
            if (!seen.Add(id)) continue;
            if (favorite && Long(item, "fav_time") is > 0 and < 253402300800L and var timestamp)
                added[id] = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            entries.Add(new VodItem
            {
                SiteKey = LibraryKey, SiteName = "哔哩哔哩", Id = id, Name = name,
                Picture = LibraryPicture(item), Director = director, Remarks = label,
                TypeName = favorite ? "视频" : section == 1 ? "番剧" : "电视剧"
            });
        }
        var total = favorite ? Long(Value(data, "info"), "media_count") : Long(data, "total");
        var more = Value(data, "has_more").ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.Number => Long(data, "has_more") > 0,
            _ => (long)page * (favorite ? 20 : 30) < total
        };
        return new(entries, more && list.GetArrayLength() > 0, unavailable, added);
    }

    internal static string LibraryPicture(JsonElement item, string field = "cover")
    {
        var cover = Text(item, field);
        if (cover.StartsWith("//", StringComparison.Ordinal)) cover = "https:" + cover;
        if (!Uri.TryCreate(cover, UriKind.Absolute, out var picture) || picture.Scheme is not ("https" or "http") ||
            !picture.IsDefaultPort || picture.UserInfo.Length > 0 || !picture.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase))
            return "";
        return new UriBuilder(picture) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
    }

    private async Task<VodItem> ReadSeasonAsync(SourceSite site, string id, CancellationToken token)
    {
        if (!NumericId(id[2..])) throw new InvalidDataException("番剧编号无效。");
        var cookie = account is null ? null : await account.GetPlaybackCookieAsync(token).ConfigureAwait(false);
        var useEpisode = id.StartsWith("ep", StringComparison.Ordinal);
        var data = await ReadApiQueryAsync(site, "/pgc/view/web/season", (useEpisode ? "ep_id=" : "season_id=") + id[2..], token, cookie,
            allowLoginRetry: false).ConfigureAwait(false);
        if (!useEpisode) return ParseSeason(id, data);
        var season = Text(data, "season_id");
        if (!NumericId(season)) throw new InvalidDataException("B 站没有返回剧集编号。");
        var detail = ParseSeason("ss" + season, data);
        var matches = detail.PlayUrl.Split('#').Where(part => part.EndsWith("+" + id, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("原剧集已不在这份 B 站正片列表。");
        detail.BilibiliRequestedPart = matches[0][(matches[0].LastIndexOf('$') + 1)..];
        detail.Id = id;
        return detail;
    }

    internal static VodItem ParseSeason(string id, JsonElement data)
    {
        var title = PlaybackParsing.StripHtml(Text(data, "title"));
        if (title.Length == 0 || "ss" + Text(data, "season_id") != id) throw new InvalidDataException("B 站未返回对应剧集。");
        var episodes = new List<string>();
        var seen = new HashSet<long>();
        foreach (var episode in Array(data, "episodes"))
        {
            // A season may interleave next-episode trailers with the same sequence
            // number as a later full episode. Filter before deduplication or autoplay.
            var badge = Text(episode, "badge").Trim();
            if (badge.Length == 0) badge = Text(Value(episode, "badge_info"), "text").Trim();
            if (badge is "预告" or "预告片" or "花絮" or "试看" or "PV" ||
                Long(episode, "section_type") == 1 && Text(episode, "show_title").Contains("预告", StringComparison.Ordinal))
                continue;
            var epid = Long(episode, "id");
            var aid = Long(episode, "aid");
            var cid = Long(episode, "cid");
            if (epid <= 0 || aid <= 0 || cid <= 0 || !seen.Add(epid)) continue;
            var number = Text(episode, "title").Trim();
            var access = badge is "会员" or "付费" or "大会员" or "会员专享" ? badge : "";
            var label = string.Join(" ", new[] { NumericId(number) ? $"第{number}集" : number, access, Text(episode, "long_title") }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            var entry = EpisodeEntry(aid.ToString(CultureInfo.InvariantCulture), cid.ToString(CultureInfo.InvariantCulture), label);
            if (entry is not null) episodes.Add(entry + "+ep" + epid.ToString(CultureInfo.InvariantCulture));
        }
        if (episodes.Count == 0) throw new InvalidDataException("B 站未向当前账号提供可用正片。");
        var publish = Text(Value(data, "publish"), "pub_time");
        return new VodItem
        {
            SiteKey = LibraryKey, SiteName = "哔哩哔哩", Id = id, Name = title, Picture = LibraryPicture(data),
            Content = PlaybackParsing.StripHtml(Text(data, "evaluate")), Actor = Text(data, "actors"),
            TypeName = Text(data, "season_type_name"), Year = publish.Length >= 4 && NumericId(publish[..4]) ? publish[..4] : "",
            Remarks = Text(Value(data, "new_ep"), "index_show"), Area = string.Join(" / ", Array(data, "areas")
                .Select(area => Text(area, "name")).Where(area => area.Length > 0)), PlayFrom = "B站", PlayUrl = string.Join('#', episodes)
        };
    }

    private async Task<JsonElement> ReadSeasonPlaybackAsync(SourceSite site, string ep, string cid,
        int quality, string format, string? cookie, CancellationToken token)
    {
        var query = FormattableString.Invariant($"ep_id={ep}&cid={cid}&qn={quality}&{format}");
        var data = await ReadApiQueryAsync(site, "/pgc/player/web/playurl", query, token, cookie,
            allowLoginRetry: false).ConfigureAwait(false);
        CheckSeasonRights(data);
        return data;
    }

    internal static void CheckSeasonRights(JsonElement data)
    {
        if (Long(data, "is_drm") > 0 || Value(data, "is_drm").ValueKind == JsonValueKind.True ||
            Long(data, "drm_type") > 0)
            throw new NotSupportedException("该剧集需要 B 站官方客户端的版权保护组件。");
        if (Long(data, "is_preview") > 0 || Value(data, "is_preview").ValueKind == JsonValueKind.True)
            throw new InvalidOperationException("当前账号仅有试看权限，请在 B 站确认正片权限。");
    }
}
