using TV.Models;
using System.Collections.ObjectModel;
using System.Net;
using TV.Services.Http;

namespace TV.Services.Cloud;

internal static class CloudMediaCredentials
{
    // Carry the account lifetime with the header set. Unlike WebDAV or ordinary HTTP origins,
    // a cloud media cookie belongs to the exact signed URL returned by the account API.
    private sealed class Bound(IDictionary<string, string> headers, CancellationToken lifetime)
        : ReadOnlyDictionary<string, string>(headers)
    {
        internal CancellationToken Lifetime { get; } = lifetime;
    }

    internal static bool IsPrivateHeader(string name) => name.Trim().ToLowerInvariant() is
        "cookie" or "cookie2" or "authorization" or "proxy-authorization" or "x-share-token" or "x-access-token";

    internal static CancellationToken Lifetime(IReadOnlyDictionary<string, string> headers) =>
        headers is Bound bound ? bound.Lifetime : default;

    // /file/download can issue a fresh media cookie. Merge into a private snapshot for
    // this particular signed URL only. Respect Domain/Path/Secure and host-only scope.
    internal static string DownloadCookie(CloudProviderKind provider, Uri issuer, Uri media, string requestCookie,
        IReadOnlyList<string> responseCookies)
    {
        if (provider is not (CloudProviderKind.Quark or CloudProviderKind.UC) || !CanSendCookie(provider, issuer) ||
            !CanSendCookie(provider, media) || issuer.AbsolutePath != "/1/clouddrive/file/download") return "";
        if (responseCookies.Count == 0) return requestCookie;
        var issued = new CookieContainer(128, 128, 8192);
        foreach (var header in responseCookies.Take(128))
        {
            if (header.Length is 0 or > 8192 || header.Any(char.IsControl)) continue;
            try { issued.SetCookies(issuer, header); }
            catch (CookieException) { /* A malformed cookie cannot authorize another origin. */ }
        }
        var snapshot = new CloudCookieJar();
        snapshot.MergeHeader(requestCookie);
        foreach (Cookie cookie in issued.GetCookies(media))
            if (!cookie.Expired && cookie.Value.Length > 0)
                snapshot.MergeHeader(cookie.Name + "=" + cookie.Value);
        return snapshot.ToHeader();
    }

    internal static CloudPlayResult Bind(CloudPlayResult media, CloudProviderKind provider, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(media.Url, UriKind.Absolute, out var origin) || !MediaRequestHeaders.IsHttpAddress(origin))
            throw new InvalidDataException("网盘媒体地址无效。");
        return media with { Headers = new Bound(Filter(media.Headers, CanSendCookie(provider, origin)), lifetime) };
    }

    internal static IReadOnlyDictionary<string, string> ForTarget(IReadOnlyDictionary<string, string> headers, Uri origin, Uri target,
        bool indirect = false, string? agent = null)
    {
        var scoped = MediaRequestHeaders.ForTarget(headers, origin, target);
        if (headers is Bound bound)
        {
            bound.Lifetime.ThrowIfCancellationRequested();
            var copy = Filter(scoped, !indirect && origin.AbsoluteUri == target.AbsoluteUri);
            if (agent is not null) copy.TryAdd("User-Agent", agent);
            return new Bound(copy, bound.Lifetime);
        }
        if (agent is null) return scoped;
        var ordinary = new Dictionary<string, string>(scoped, StringComparer.OrdinalIgnoreCase);
        ordinary.TryAdd("User-Agent", agent);
        return ordinary;
    }

    private static Dictionary<string, string> Filter(IReadOnlyDictionary<string, string> headers, bool cookie) =>
        headers.Where(pair => !IsPrivateHeader(pair.Key) || cookie && pair.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    internal static bool CanSendCookie(CloudProviderKind provider, Uri destination) =>
        destination.Scheme == Uri.UriSchemeHttps && destination.IsDefaultPort && destination.UserInfo.Length == 0 &&
        provider switch
        {
            CloudProviderKind.UC => Matches(destination, "uc.cn") || Matches(destination, "ucweb.com"),
            CloudProviderKind.Quark => Matches(destination, "quark.cn"),
            CloudProviderKind.Baidu => Matches(destination, "baidu.com") || Matches(destination, "baidupcs.com"),
            _ => false
        };

    private static bool Matches(Uri uri, string domain) =>
        uri.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        uri.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
