using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Link;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

// Only identifiers survive parsing. No supplied URL, header, cookie, parser or
// query string is used as an authenticated request target.
internal sealed record BilibiliPage(string Id, int? Page, long? Cid)
{
    internal bool Season => Id.StartsWith("ep", StringComparison.Ordinal) || Id.StartsWith("ss", StringComparison.Ordinal);

    internal static BilibiliPage? Parse(string raw)
    {
        if (raw.Length is < 20 or > 8192 || !raw.Contains("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains('\\') || raw.Any(char.IsControl) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Scheme is not ("https" or "http") || uri.IdnHost is not ("www.bilibili.com" or "m.bilibili.com" or "bilibili.com"))
            return null;
        var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath[..^1] : uri.AbsolutePath;
        if (path.StartsWith("/video/", StringComparison.Ordinal))
        {
            path = path[7..];
            if (!(path.StartsWith("BV", StringComparison.Ordinal) && path.Length == 12 && path.All(char.IsAsciiLetterOrDigit) ||
                  path.StartsWith("av", StringComparison.Ordinal) && Positive(path[2..]) != null)) return null;
        }
        else if (path.StartsWith("/bangumi/play/", StringComparison.Ordinal))
        {
            path = path[14..];
            if (!(path.StartsWith("ep", StringComparison.Ordinal) || path.StartsWith("ss", StringComparison.Ordinal)) ||
                Positive(path[2..]) == null) return null;
        }
        else return null;

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (query.GetValues(null) is { } unnamed && unnamed.Any(key => key.Equals("p", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("cid", StringComparison.OrdinalIgnoreCase))) throw InvalidPart();
        long? Read(string name)
        {
            var values = query.GetValues(name);
            if (values == null) return null;
            if (values.Length != 1 || Positive(values[0]) is not { } value) throw InvalidPart();
            return value;
        }
        var page = Read("p");
        if (page != null && (page > int.MaxValue || path.StartsWith("ep", StringComparison.Ordinal) ||
            path.StartsWith("ss", StringComparison.Ordinal))) throw InvalidPart();
        return new BilibiliPage(path, (int?)page, Read("cid"));
    }

    private static long? Positive(string value) => value.Length is > 0 and <= 19 && value[0] != '0' &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    private static InvalidDataException InvalidPart() => new("请检查 B 站链接中的分 P 或剧集编号，无法确定唯一正片。");

    internal string Select(JsonElement detail)
    {
        static long Number(JsonElement node, string field) => BilibiliVodProvider.Long(node, field);
        static string Value(JsonElement node, string field) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(field, out var value) ? value.ToString() : "";
        if (Id.StartsWith("BV", StringComparison.Ordinal) && Value(detail, "bvid") != Id ||
            Id.StartsWith("av", StringComparison.Ordinal) && Value(detail, "aid") != Id[2..] ||
            Id.StartsWith("ss", StringComparison.Ordinal) && Value(detail, "season_id") != Id[2..] ||
            detail.ValueKind != JsonValueKind.Object || !detail.TryGetProperty(Season ? "episodes" : "pages", out var rows) ||
            rows.ValueKind != JsonValueKind.Array) throw InvalidPart();
        var episode = Id.StartsWith("ep", StringComparison.Ordinal);
        var matches = rows.EnumerateArray().Where((row, index) =>
            row.ValueKind == JsonValueKind.Object && (Cid == null || Number(row, "cid") == Cid) &&
            (Season ? !episode || Value(row, "id") == Id[2..] :
                Page == null && Cid != null || (row.TryGetProperty("page", out _) ? Number(row, "page") : index + 1) == (Page ?? 1)))
            .Take(2).ToArray();
        if (matches.Length != 1) throw InvalidPart();
        var part = matches[0];
        var aid = Number(Season ? part : detail, "aid");
        var cid = Number(part, "cid");
        if (aid <= 0 || cid <= 0) throw InvalidPart();
        var result = FormattableString.Invariant($"{aid}+{cid}");
        if (!Season) return result;
        var ep = Number(part, "id");
        if (ep <= 0 || Number(detail, "season_id") <= 0) throw InvalidPart();
        result += "+ep" + ep.ToString(CultureInfo.InvariantCulture);
        var allowed = BilibiliVodProvider.ParseSeason("ss" + Value(detail, "season_id"), detail);
        if (!allowed.PlayUrl.Split('#').Any(line => line.EndsWith("$" + result, StringComparison.Ordinal))) throw InvalidPart();
        return result;
    }
}

internal sealed class BilibiliPagePermission(SourceSite site, int revision, string identity)
{
    internal SourceSite Site { get; } = site;
    internal int Revision { get; } = revision;
    internal string Identity { get; } = identity;

    // Keep the display name separate from the host. Do not disclose a subscription
    // path, query, user info, local file name or any substrings supplied as headers.
    internal string OriginLabel
    {
        get
        {
            var label = Site.Name;
            var name = label.Length is > 0 and <= 48 && label.All(c => char.IsLetterOrDigit(c) ||
                c is ' ' or '-' or '_' or '·' or '|' or '┃' or '(' or ')' or '（' or '）')
                ? $"站点「{label}」\n" : "";
            var origin = "本地或未标注来源的仓库";
            var raw = Site.RepositoryUrl;
            if (!raw.Any(char.IsControl) && !raw.Contains('\\') &&
                Uri.TryCreate(raw, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
            {
                origin = "网络仓库";
                if (address.HostNameType == UriHostNameType.Dns)
                {
                    try
                    {
                        var host = address.IdnHost.TrimEnd('.');
                        if (host.Length is > 0 and <= 253 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                            origin = "仓库域名 " + host;
                    }
                    catch (UriFormatException) { /* No displayable IDN. */ }
                }
            }
            var suffix = Identity.Length == 64 && Identity.All(char.IsAsciiHexDigit) ? " · 识别码 " + Identity[^8..] : "";
            return name + origin + suffix;
        }
    }
}

public sealed partial class BilibiliVodProvider
{
    private sealed record PageChoice(BilibiliPagePermission Permission, bool Allow);
    private readonly ConditionalWeakTable<SourceSite, PageChoice> _pageChoices = new();

    private static string PageIdentity(SourceSite site) =>
        LinkIdentity.Digest(site, site.RepositoryUrl + "\n" + site.LocalLinkIdentity);

    internal bool MayChooseAccount(SourceSite site) => account is { HasLogin: true, PrivateMode: false } &&
        !ReservedKey(site.Key) && !site.RequiresPhoneVideo && !IsBevaShelf(site);

    internal bool CanDecide(BilibiliPagePermission access) =>
        account != null && account.AccountRevision == access.Revision && !account.PrivateMode && access.Identity == PageIdentity(access.Site);

    internal bool Decide(BilibiliPagePermission access, bool allow)
    {
        if (!CanDecide(access) || !MayChooseAccount(access.Site)) return false;
        _pageChoices.AddOrUpdate(access.Site, new PageChoice(access, allow));
        return true;
    }

    private PageChoice? Choice(SourceSite site) =>
        _pageChoices.TryGetValue(site, out var choice) && CanDecide(choice.Permission) ? choice : null;

    internal bool? PageAccountChoice(SourceSite site) => Choice(site)?.Allow;

    internal SiteVerificationRequiredException ChooseAccount(SourceSite site) =>
        new(site.Key, site.Name, new Uri(BilibiliAccountService.Site), SiteVerificationKind.BilibiliPermission,
            "请选择此站点的 B 站官方视频以游客身份或使用本机账号播放。")
        {
            BilibiliPermission = new BilibiliPagePermission(site, account?.AccountRevision ?? -1, PageIdentity(site))
        };

    internal async Task<SpiderPlayResult> ResolveOfficialPageAsync(SourceSite source, BilibiliPage page, QualityOption quality,
        bool forDownload, bool? hdrOutput, bool colorRestoration, CancellationToken token, Func<bool>? current = null)
    {
        token.ThrowIfCancellationRequested();
        if (current?.Invoke() == false) throw new InvalidOperationException("视频来源已变化，请重新打开详情。");
        var revision = account?.AccountRevision;
        var choice = Choice(source);
        if (choice == null && MayChooseAccount(source) && !forDownload) throw ChooseAccount(source);
        var signed = choice?.Allow == true && MayChooseAccount(source);
        var provider = signed ? this : new BilibiliVodProvider(http, cloud);
        var site = NewLibrarySite();
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (current?.Invoke() == false) throw new InvalidOperationException("视频来源已变化，请重新打开详情。");
            if (revision != account?.AccountRevision || !ReferenceEquals(choice, Choice(source)))
                throw new BilibiliSessionExpiredException();
        }
        try
        {
            Check();
            var data = page.Season
                ? await provider.ReadApiQueryAsync(site, "/pgc/view/web/season",
                    (page.Id.StartsWith("ep", StringComparison.Ordinal) ? "ep_id=" : "season_id=") + page.Id[2..],
                    token, allowLoginRetry: false).ConfigureAwait(false)
                : await provider.ReadWbiApiAsync(site, "/x/web-interface/view", token,
                    page.Id.StartsWith("BV", StringComparison.Ordinal) ? ("bvid", page.Id) : ("aid", page.Id[2..]))
                    .ConfigureAwait(false);
            Check();
            var episode = page.Select(data);
            var result = await provider.ResolvePlayAsync(site, "B站", episode, quality, forDownload, hdrOutput, colorRestoration, token)
                .ConfigureAwait(false);
            try { Check(); }
            catch
            {
                cloud?.ReleaseMedia(result.Url);
                foreach (var track in result.AudioTracks ?? []) cloud?.ReleaseMedia(track.AbsoluteUri);
                throw;
            }
            return result with { ReplaceHeaders = true };
        }
        catch (SiteVerificationRequiredException challenge)
        {
            Check();
            if (OfficialLogin(challenge) && !signed && MayChooseAccount(source)) throw ChooseAccount(source);
            if (OfficialLogin(challenge) && account?.PrivateMode == true)
                throw new InvalidOperationException("隐私模式下此站点以游客身份访问，B 站要求登录。");
            if (!OfficialLogin(challenge) && !OfficialChallenge(challenge)) throw;
            throw new SiteVerificationRequiredException(source.Key, source.Name, challenge.TargetUri, challenge.Kind, challenge.Message);
        }
    }
}
