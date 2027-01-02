using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Vod;
using TV.Services.Spider;

namespace TV.Services.Link;

/// <summary>Read only the supported fields. No deserialization of host commands or playback requests.</summary>
internal static class LinkCatalog
{
    internal const string Folder = "lgc-folder:";
    internal const string Entry = "lgc-entry:";
    internal const string Title = "lgc-title:";
    internal static bool Handle(string id, string prefix) =>
        id.StartsWith(prefix,StringComparison.Ordinal) && LinkEpisode.ValidHandle(id[prefix.Length..]);

    internal static CmsResponse Parse(JsonElement data, SourceSite site, string operation, string value,
        bool phonePlayback = false, bool interaction = false, bool browseCards = false, string? expectedCard = null)
    {
        if (data.ValueKind != JsonValueKind.Object) throw LinkSession.Unavailable("手机返回了无效的目录。");
        static string Str(JsonElement item, string name, int max = 512)
        {
            var raw = item.String(name);
            var text = raw.Length > 0 && char.IsWhiteSpace(raw[0]) || raw.Length > 0 && char.IsWhiteSpace(raw[^1])
                ? raw.Trim() : raw;
            return text.Length <= max ? text : "";
        }
        static int Number(JsonElement item, string field)
        {
            if (!item.TryGetProperty(field, out var prop)) return 0;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var number)) return Math.Max(0, number);
            // Compatibility with string-valued paging metadata from older catalogs.
            // Do not coerce true, fractional numbers or overflow to a page count.
            if (prop.ValueKind != JsonValueKind.String || prop.GetString() is not { Length: > 0 and <= 10 } digits ||
                digits.AsSpan().ContainsAnyExceptInRange('0','9')) return 0;
            return int.TryParse(digits,System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out var parsed) ? parsed : 0;
        }
        var siteDigest = LinkIdentity.Digest(site);
        var result = new CmsResponse
        {
            FromLinkedDevice = true,
            Page = Number(data, "page"), PageCount = Number(data, "pagecount"),
            Limit = Number(data, "limit"), Total = Number(data, "total")
        };
        if (data.TryGetProperty("detailNotice",out var notice))
        {
            // A challenge belongs to the query, never to a movie. It can only
            // be opened by the user through the separately authorized menu.
            if (operation != "detail" || !browseCards || !interaction || data.TryGetProperty("list",out _) ||
                notice.ValueKind != JsonValueKind.Object || Str(notice,"vod_tag") != "action" ||
                !Handle(Str(notice,"vod_id"),"lgc-action:") || Str(notice,"vod_name").Length == 0)
                throw LinkSession.Unavailable("手机站点交互已变化，请重新打开详情。");
            result.List.Add(new VodItem { Id = Str(notice,"vod_id"), Name = Str(notice,"vod_name"),
                SiteKey = site.Key, SiteName = site.Name, FromLinkedDevice = true, LinkedAction = true,
                LinkedSiteDigest = siteDigest });
            return result;
        }
        if (data.TryGetProperty("filters", out var filters) && filters.ValueKind == JsonValueKind.Object)
        {
            const int limit = 128 * 1024;
            if (operation == "category")
            {
                // A category response may repeat all siblings. Accept only the
                // requested category and keep an explicit [] distinct from omission.
                if (filters.TryGetProperty(value, out var groups) && groups.ValueKind == JsonValueKind.Array &&
                    groups.GetRawText().Length <= limit)
                    result.Filters = JsonSerializer.SerializeToElement(
                        new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [value] = groups });
            }
            else if (operation == "home" && filters.GetRawText().Length <= limit)
                result.Filters = filters.Clone();
        }
        if (data.TryGetProperty("class", out var classes) && classes.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in classes.EnumerateArray().Take(256))
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = Str(entry, "type_id");
                var label = Str(entry, "type_name", 120);
                if (id.Length != 0 && label.Length != 0) result.Categories.Add(new VodCategory { Id = id, Name = label });
            }
        }
        var episodes = (operation is "detail" or "search") && (phonePlayback || LinkEpisode.Endpoint(site,"","id") != null)
            ? siteDigest : "";
        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Take(512))
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var id = Str(entry, "vod_id", 8192);
                var name = Str(entry, "vod_name");
                if (id.Length == 0 || name.Length == 0 || operation == "detail" && id != value) continue;
                var tag = Str(entry,"vod_tag");
                var folder = tag == "folder";
                var title = tag == "title";
                var card = entry.TryGetProperty("lgc_card",out _) ? Str(entry,"lgc_card",32) : null;
                var node = entry.TryGetProperty("lgc_node",out _) ? Str(entry,"lgc_node",32) : null;
                if (tag == "action" && (!interaction || operation == "detail" || !Handle(id,"lgc-action:")) ||
                    folder && (!browseCards || operation == "detail" || !Handle(id,Folder)) ||
                    title && (!browseCards || (operation == "detail" ? expectedCard == null : !Handle(id,Title))) ||
                    card != null && (!browseCards || !LinkEpisode.ValidHandle(card) || folder || tag == "action") ||
                    node != null && (!browseCards || !LinkEpisode.ValidHandle(node) ||
                        !folder && !id.StartsWith(Entry,StringComparison.Ordinal)) ||
                    operation == "detail" && card != expectedCard ||
                    id.StartsWith(Entry,StringComparison.Ordinal) && (card == null || id != Entry + card) ||
                    id.StartsWith(Folder,StringComparison.Ordinal) && !folder ||
                    id.StartsWith(Title,StringComparison.Ordinal) && !title ||
                    id.StartsWith("lgc-action:",StringComparison.Ordinal) && tag != "action") continue;
                var item = new VodItem
                {
                    SiteKey = site.Key, SiteName = site.Name, Id = id, Name = name, FromLinkedDevice = true,
                    LinkedSiteDigest = siteDigest,
                    LinkedAction = tag == "action", LinkedFolder = folder, LinkedTitle = title, LinkedCard = card,
                    LinkedNode = node,
                    Picture = PublicUrl(Str(entry, "vod_pic", 4096)),
                    WidePicture = PublicUrl(Str(entry, "vod_pic_slide", 4096)),
                    TypeId = Str(entry, "type_id"), TypeName = Str(entry, "type_name"),
                    Year = Str(entry, "vod_year"), Area = Str(entry, "vod_area"), SiteRating = Str(entry, "vod_score"),
                    Actor = Str(entry, "vod_actor", 2048), Director = Str(entry, "vod_director"),
                    Content = Str(entry, "vod_content", 32768), Remarks = Str(entry, "vod_remarks")
                };
                if (!folder && !title && !item.LinkedAction &&
                    (operation == "detail" || operation == "search" && entry.TryGetProperty("vod_play_url",out _)))
                {
                    var playFrom = Str(entry, "vod_play_from", 8192);
                    item.PlayFrom = playFrom;
                    item.PlayUrl = Str(entry, "vod_play_url", 1024 * 1024);
                    var before = operation == "search" ? item.PlayUrl.Count(c => c == '#') : -1;
                    SanitizeLines(item, episodes, phonePlayback);
                    if (before >= 0 && (before == 0 || before != item.PlayUrl.Count(c => c == '#') ||
                        !string.Equals(item.PlayFrom, playFrom, StringComparison.Ordinal)))
                    {
                        // A truncated or partially rejected result still needs a real detail request.
                        item.PlayUrl = item.PlayFrom = "";
                    }
                }
                result.List.Add(item);
            }
        }
        if (operation == "home" && result.Categories.Count == 0 &&
            (result.List.Count == 0 || SpiderVodClient.IsLoadingPlaceholderOnly(result)))
            throw LinkSession.Unavailable("手机没有返回有效分类或片单。");
        if (operation == "detail" && result.List.Count != 1) throw LinkSession.Unavailable("手机返回的作品与当前选择不一致。");
        return result;
    }

    internal static Dictionary<string,string> MediaHeaders(SourceSite? site, bool linked)
    {
        var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (site is null) return result;
        foreach (var (key, value) in site.GetHeaders())
        {
            if (!linked) result[key] = value;
            else AddPublicHeader(result,key,value);
        }
        return result;
    }

    internal static void AddPublicHeader(Dictionary<string,string> result, string key, string value)
    {
        // The catalog chooses the CDN. Never forward cookies, credentials,
        // arbitrary headers or a signed referrer to another host.
        if (value.Length > 512 || value.Any(char.IsControl)) return;
        if (key.Equals("User-Agent",StringComparison.OrdinalIgnoreCase)) result["User-Agent"] = value;
        else if (key.Equals("Referer",StringComparison.OrdinalIgnoreCase) && PublicUrl(value) is { Length: > 0 } url)
            result["Referer"] = new Uri(url).GetLeftPart(UriPartial.Authority) + "/";
    }

    internal static string PublicUrl(string raw) => PublicAddress(raw,descriptor:false);

    // Metadata is matched against a phone-owned descriptor only. This does
    // not give the desktop permission to fetch anything at a custom port.
    internal static string PublicDescriptor(string raw) => PublicAddress(raw,descriptor:true);

    private static string PublicAddress(string raw, bool descriptor)
    {
        if (raw.Length is 0 or > 16384 || raw.Any(char.IsControl) || raw.Contains('|') || raw.Contains('\\') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !SourceHttpClient.IsPublicHttpAddress(uri) ||
            uri.UserInfo.Length != 0 || uri.IsLoopback || uri.Port is < 1 or > 65535 ||
            !descriptor && !uri.IsDefaultPort || DnsResolverService.IsLocalOrLanHost(uri.IdnHost) ||
            uri.HostNameType == UriHostNameType.Dns && !uri.IdnHost.Contains('.')) return "";
        var decoded = raw;
        for (var round = 0; round <= 2; round++)
        {
            if (decoded.Any(char.IsControl) || System.Text.RegularExpressions.Regex.IsMatch(decoded,
                @"(?i)(?:^|[?&;/\s])(?:cookie|sessdata|bduss|stoken|__puus|__pus|__kps|bili_jct|lg_site|access[-_]?token|refresh[-_]?token|authorization|password|passwd|api[-_]?key|client[-_]?secret)\s*[:=]",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100))) return "";
            if (!decoded.Contains('%')) break;
            decoded = Uri.UnescapeDataString(decoded);
        }
        return uri.AbsoluteUri;
    }

    private static void SanitizeLines(VodItem item, string digest, bool phonePlayback)
    {
        var names = new List<string>();
        var groups = new List<string>();
        foreach (var line in PlaybackParsing.ParseLines(item).Take(64))
        {
            var episodes = new List<string>();
            foreach (var episode in line.Episodes.Take(5000))
            {
                if (episode.Name.Length > 256 || episode.Name.Any(char.IsControl)) continue;
                if (phonePlayback && digest.Length == 64 && episode.Url.StartsWith(LinkEpisode.PhoneMarker,StringComparison.Ordinal) &&
                    LinkEpisode.ValidHandle(episode.Url[LinkEpisode.PhoneMarker.Length..]))
                {
                    episodes.Add(episode.Name + "$" + LinkEpisode.PhoneMarker + digest + ":" + episode.Url[LinkEpisode.PhoneMarker.Length..]);
                    continue;
                }
                if (digest.Length == 64 && line.Name.Length is > 0 and <= 256 && !line.Name.Any(char.IsControl) &&
                    episode.Url.StartsWith(LinkEpisode.Marker,StringComparison.Ordinal) &&
                    episode.Url[LinkEpisode.Marker.Length..] is var id && LinkEpisode.ValidId(id))
                {
                    episodes.Add(episode.Name + "$" + LinkEpisode.Marker + digest + ":" + id);
                    continue;
                }
                var url = PublicUrl(episode.Url);
                if (url.Length == 0 || !PlayUrlResolver.IsDirectMediaUrl(url) || url.Contains("$$$", StringComparison.Ordinal)) continue;
                episodes.Add(episode.Name + "$" + url);
            }
            if (episodes.Count == 0) continue;
            names.Add(line.Name);
            groups.Add(string.Join('#', episodes));
        }
        item.PlayFrom = string.Join("$$$", names);
        item.PlayUrl = string.Join("$$$", groups);
    }
}
