using System.Globalization;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Vod.Native;

public sealed partial class BilibiliVodProvider
{
    internal static bool OfficialChallenge(SiteVerificationRequiredException challenge) =>
        challenge is { SiteKey: LibraryKey, Kind: SiteVerificationKind.BrowserChallenge, ImageChallenge: null } &&
        challenge.TargetUri is { IsAbsoluteUri: true, Scheme: "https", IdnHost: "search.bilibili.com", IsDefaultPort: true,
            UserInfo.Length: 0, AbsolutePath: "/", Query.Length: 0, Fragment.Length: 0 };

    internal static string DiscoveryCategories => "热门|排行榜|" +
        string.Join('|', DefaultBiliCategories.Select(category => category.Name));

    internal static string DirectVideo(string input)
    {
        var value = input.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            if (url.Scheme is not ("http" or "https") || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.Host is not ("www.bilibili.com" or "m.bilibili.com" or "bilibili.com")) return "";
            value = url.AbsolutePath.TrimEnd('/');
            if (value.StartsWith("/video/", StringComparison.Ordinal)) value = value[7..];
            else if (value.StartsWith("/bangumi/play/ss", StringComparison.Ordinal) ||
                     value.StartsWith("/bangumi/play/ep", StringComparison.Ordinal)) value = value[14..];
            else return "";
        }
        if (IsBvid(value)) return value;
        if (value.Length < 3 || !long.TryParse(value.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return "";
        return value[..2].ToLowerInvariant() switch
        {
            "av" => id.ToString(CultureInfo.InvariantCulture),
            "ss" => "ss" + id.ToString(CultureInfo.InvariantCulture),
            "ep" => "ep" + id.ToString(CultureInfo.InvariantCulture),
            _ => ""
        };
    }

    internal static string? RequestedPart(JsonElement detail, string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri)) return null;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        long? Number(string key)
        {
            if (query.GetValues(key) is not { } values) return null;
            if (values.Length != 1 || !long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
                throw new InvalidDataException("链接中的 B 站分 P 编号无效。");
            return value;
        }
        var page = Number("p");
        var cid = Number("cid");
        if (page == null && cid == null) return null;
        var match = Array(detail, "pages").Where(part => (page == null || Long(part, "page") == page) &&
            (cid == null || Long(part, "cid") == cid)).Take(2).ToArray();
        var aid = Long(detail, "aid");
        if (match.Length != 1 || aid <= 0 || Long(match[0], "cid") <= 0)
            throw new InvalidDataException("B 站没有返回链接指定的唯一分 P。");
        return FormattableString.Invariant($"{aid}+{Long(match[0], "cid")}");
    }

    internal static (string Keyword, string Order, string Duration) DiscoverySearch(int category, string query, int order, int duration)
    {
        var keyword = query.Trim();
        if (keyword.Length == 0 && category >= 2 && category - 2 < DefaultBiliCategories.Length)
            keyword = DefaultBiliCategories[category - 2].Id;
        var sort = order switch { 1 => "click", 2 => "pubdate", 3 => "dm", 4 => "stow", _ => "totalrank" };
        return (keyword, sort, duration is >= 1 and <= 4 ? duration.ToString(CultureInfo.InvariantCulture) : "0");
    }

    internal async Task<BilibiliListPage> DiscoverAsync(int category, string query, int order, int duration, int page, CancellationToken token)
    {
        if (page is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(page));
        var site = NewLibrarySite();
        var direct = DirectVideo(query);
        if (direct.Length > 0)
        {
            if (page > 1) return new([], false, 0);
            var item = await ReadVideoDetailAsync(site, direct, query, token).ConfigureAwait(false);
            return new([item], false, 0);
        }
        if (Uri.TryCreate(query.Trim(), UriKind.Absolute, out var link) && link.Scheme is "https" or "http")
            throw new InvalidDataException("请使用 B 站视频链接、BV 号、av 号或 ss 号。");
        var (keyword, sort, length) = DiscoverySearch(category, query, order, duration);
        if (keyword.Length > 0)
        {
            var result = await ReadSearchAsync(site, keyword, page, sort, length, token).ConfigureAwait(false);
            return new(result.List, result.List.Count > 0 && (page < result.PageCount ||
                result.PageCount <= 0 && result.Limit > 0 && (long)page * result.Limit < result.Total), 0);
        }
        var ranking = category == 1;
        var data = ranking
            ? await ReadWbiApiAsync(site, "/x/web-interface/ranking/v2", token, ("rid", "0"), ("type", "all")).ConfigureAwait(false)
            : await ReadWbiApiAsync(site, "/x/web-interface/popular", token, ("ps", "20"), ("pn", page.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
        return ParseDiscovery(data, ranking);
    }

    internal static BilibiliListPage ParseDiscovery(JsonElement data, bool ranking)
    {
        var list = Value(data, "list");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("B 站没有返回视频列表。");
        var items = Videos(NewLibrarySite(), data, "list");
        var end = Value(data, "no_more").ValueKind == JsonValueKind.True || Long(data, "no_more") > 0 ||
            Value(data, "has_more").ValueKind == JsonValueKind.False;
        return new(items, !ranking && !end && list.GetArrayLength() > 0, list.GetArrayLength() - items.Count);
    }
}
