using System.Net;

namespace TV.Services.Http;

internal static class SiteVerification
{
    internal static bool IsTarget(Uri uri) =>
        SourceHttpClient.IsPublicHttpAddress(uri) && !uri.IsLoopback &&
        (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 ||
         uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Contains('.') &&
         !uri.IdnHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase));

    internal static bool SameOrigin(Uri origin, Uri target) =>
        IsTarget(origin) && IsTarget(target) && MediaRequestHeaders.SameOrigin(origin, target);

    internal static bool IsBilibili(Uri uri) =>
        uri.IdnHost.TrimEnd('.').Equals("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
        uri.IdnHost.TrimEnd('.').EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidUserAgent(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);

    // The WinRT projection reports seconds since the Unix epoch, not a .NET DateTime.
    internal static DateTimeOffset? BrowserExpiry(bool session, double seconds) => session ? null :
        double.IsFinite(seconds) && seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : DateTimeOffset.UnixEpoch;

    internal static bool CanUseForm(Uri page, ImageCaptchaChallenge challenge) =>
        SameOrigin(page, challenge.CaptchaImageUri) && SameOrigin(page, challenge.FormActionUri) &&
        SameOrigin(page, challenge.RefererUri) && !IsBilibili(page) &&
        ValidUserAgent(challenge.UserAgent) && ValidField(challenge.CodeFieldName) &&
        challenge.HiddenFields.Count <= 64 && challenge.HiddenFields.All(field =>
            ValidField(field.Key) && field.Value.Length <= 8192 &&
            !string.Equals(field.Key, challenge.CodeFieldName, StringComparison.OrdinalIgnoreCase));

    private static bool ValidField(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);

    internal static bool IsImageChallenge(string html) =>
        html.Contains("vdimgck", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("系统安全验证", StringComparison.Ordinal) ||
        html.Contains("验证码不正确", StringComparison.Ordinal) ||
        html.Contains("验证码错误", StringComparison.Ordinal) ||
        html.Contains("验证码已过期", StringComparison.Ordinal);
}

// Only the browser's root cookies can become an origin-wide session. During
// image verification the cookie jar also handles narrower paths in memory.
internal sealed class VerificationCookies(Uri origin)
{
    private readonly CookieContainer _jar = new(128, 128, 4096);
    private readonly Uri _root = new(origin.GetLeftPart(UriPartial.Authority) + "/");

    internal void Apply(Uri source, IEnumerable<string> headers)
    {
        if (!SiteVerification.SameOrigin(origin, source)) return;
        foreach (var header in headers)
        {
            if (string.IsNullOrWhiteSpace(header) || header.Length > 8192 || header.Any(char.IsControl)) continue;
            try
            {
                // Never promote a Secure cookie received on an insecure endpoint.
                if (source.Scheme != "https" && header.Split(';', StringSplitOptions.TrimEntries)
                        .Skip(1).Any(part => part.Equals("secure", StringComparison.OrdinalIgnoreCase))) continue;
                _jar.SetCookies(source, header);
            }
            catch (CookieException) { /* Ignore malformed cookies, as the browser does. */ }
        }
    }

    internal void Import(string name, string value, bool secure, DateTimeOffset? expires)
    {
        if (secure && origin.Scheme != "https" || expires <= DateTimeOffset.UtcNow ||
            name.Length == 0 || value.Length == 0 || value.Contains(';') ||
            value.Any(char.IsControl) || name.Any(char.IsControl)) return;
        try
        {
            var cookie = new Cookie(name, value, "/") { Secure = secure };
            if (expires.HasValue) cookie.Expires = expires.Value.UtcDateTime;
            _jar.Add(_root, cookie);
        }
        catch (CookieException) { }
    }

    internal string Header(Uri target) =>
        !SiteVerification.SameOrigin(origin, target) ? "" :
        SiteSessionStore.VerificationHeader(origin, _jar.GetCookieHeader(target));

    internal (string Header, DateTimeOffset? Expires) Snapshot()
    {
        var header = Header(_root);
        var names = header.Split(';', StringSplitOptions.TrimEntries).Select(p => p.Split('=', 2)[0])
            .ToHashSet(StringComparer.Ordinal);
        var expires = _jar.GetCookies(_root).Cast<Cookie>()
            .Where(c => c.Expires != DateTime.MinValue && names.Contains(c.Name))
            .Select(c => (DateTimeOffset?)new DateTimeOffset(c.Expires.ToUniversalTime())).Min();
        return (header, expires);
    }
}
