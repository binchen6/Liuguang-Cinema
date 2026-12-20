using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Http;

public enum SiteVerificationKind
{
    ImageCaptcha,
    BrowserChallenge,
    SeedCatalog,
    BilibiliLogin,
    BilibiliPermission
}

public sealed record ImageCaptchaChallenge(
    Uri FormActionUri,
    Uri CaptchaImageUri,
    string CodeFieldName,
    IReadOnlyList<KeyValuePair<string, string>> HiddenFields,
    string SeedCookies,
    Uri RefererUri,
    string UserAgent)
{
    internal IReadOnlyList<string> SeedSetCookies { get; init; } = [];
    internal string? ResultSelector { get; init; }
}

public sealed class SiteVerificationRequiredException : Exception
{
    public SiteVerificationRequiredException(
        string siteKey,
        string siteName,
        Uri targetUri,
        SiteVerificationKind kind,
        string message,
        ImageCaptchaChallenge? imageChallenge = null)
        : base(message)
    {
        SiteKey = siteKey;
        SiteName = siteName;
        TargetUri = targetUri;
        Kind = kind;
        ImageChallenge = imageChallenge;
    }

    public string SiteKey { get; }
    public string SiteName { get; }
    public Uri TargetUri { get; }
    public SiteVerificationKind Kind { get; }
    public ImageCaptchaChallenge? ImageChallenge { get; }
    internal TV.Services.Vod.Native.BilibiliPagePermission? BilibiliPermission { get; init; }
    public string ActionText => Kind switch
    {
        SiteVerificationKind.BilibiliLogin => "登录 B 站",
        SiteVerificationKind.BilibiliPermission => "选择 B 站账号使用方式",
        _ => "完成验证"
    };
}

public sealed record SiteSession(
    string Origin,
    string CookieHeader,
    string UserAgent,
    DateTimeOffset SavedAt,
    DateTimeOffset ExpiresAt)
{
    public bool IsExpired => ExpiresAt <= DateTimeOffset.UtcNow;
}

/// <summary>
/// Persists user-verified per-origin cookies and matching User-Agent encrypted with DPAPI.
/// Cookies are strictly scoped to their exact scheme+host+port origin and never forwarded cross-origin.
/// </summary>
public sealed class SiteSessionStore
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(12);
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private const int MaxCacheEntries = 256;
    private readonly DatabaseService _database;
    private readonly ConcurrentDictionary<string, SiteSession?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public SiteSessionStore(DatabaseService database) => _database = database;

    public static string NormalizeOrigin(Uri uri) => uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    private static SemaphoreSlim Gate(string origin) => Gates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(origin) % (uint)Gates.Length];

    // Browser verification is independent from the QR login. In particular, a historic
    // browser session must never replace the account cookie after logout or an account switch.
    internal static string VerificationHeader(Uri uri, string header)
    {
        if (!SiteVerification.IsTarget(uri) || string.IsNullOrWhiteSpace(header) || header.Length > 32768 ||
            header.Any(char.IsControl)) return "";
        var bili = SiteVerification.IsBilibili(uri);
        if (bili && (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort)) return "";
        return string.Join("; ", header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part =>
            {
                var split = part.IndexOf('=');
                if (split <= 0 || split + 1 == part.Length || part.Length > 4096 ||
                    part[..split].Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_|~".Contains(c)) ||
                    part[(split + 1)..].Equals("deleted", StringComparison.OrdinalIgnoreCase)) return false;
                return !bili || part[..split] is "buvid3" or "buvid4" or "buvid_fp" or "buvid_fp_plain" or "b_nut" or
                    "b_lsid" or "_uuid" or "bili_ticket" or "bili_ticket_expires";
            }));
    }

    public SiteSession? TryGetCached(Uri uri)
    {
        if (!SiteVerification.IsTarget(uri)) return null;
        var origin = NormalizeOrigin(uri);
        if (_cache.TryGetValue(origin, out var session) && session is not null && !session.IsExpired)
            return session;
        return null;
    }

    public async Task<SiteSession?> GetAsync(Uri uri, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!SiteVerification.IsTarget(uri)) return null;
        var origin = NormalizeOrigin(uri);
        if (_cache.TryGetValue(origin, out var cached))
            return cached is not null && !cached.IsExpired ? cached : null;

        var gate = Gate(origin);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(origin, out cached))
                return cached is not null && !cached.IsExpired ? cached : null;
            var raw = await _database.GetSettingAsync(SettingKey(origin), token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
            {
                CacheValue(origin, null);
                return null;
            }
            var plain = SecretStore.Unprotect(raw);
            if (string.IsNullOrWhiteSpace(plain))
            {
                CacheValue(origin, null);
                return null;
            }
            var session = JsonSerializer.Deserialize<SiteSession>(plain);
            if (session != null && !string.IsNullOrWhiteSpace(session.CookieHeader))
                session = session with { CookieHeader = VerificationHeader(uri, session.CookieHeader) };
            if (session is null || session.IsExpired || string.IsNullOrWhiteSpace(session.CookieHeader) ||
                !string.Equals(session.Origin, origin, StringComparison.OrdinalIgnoreCase) ||
                !SiteVerification.ValidUserAgent(session.UserAgent) || session.SavedAt > DateTimeOffset.UtcNow ||
                session.ExpiresAt - session.SavedAt > DefaultTtl)
            {
                CacheValue(origin, null);
                return null;
            }
            CacheValue(origin, session);
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"读取站点验证会话失败 ({origin}): {ex.GetType().Name}");
            return null;
        }
        finally { gate.Release(); }
    }

    public Task SaveAsync(Uri uri, string cookieHeader, string userAgent, TimeSpan? ttl = null, CancellationToken token = default) =>
        SaveVerifiedAsync(uri, cookieHeader, userAgent, ttl is { } lifetime && lifetime < DefaultTtl
            ? DateTimeOffset.UtcNow.Add(lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero) : null, token);

    internal async Task<bool> SaveVerifiedAsync(Uri uri, string cookieHeader, string userAgent,
        DateTimeOffset? expires, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        cookieHeader = VerificationHeader(uri, cookieHeader);
        if (cookieHeader.Length == 0 || !SiteVerification.ValidUserAgent(userAgent)) return false;
        var origin = NormalizeOrigin(uri);
        var gate = Gate(origin);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (expires <= now) return false;
            var session = new SiteSession(origin, cookieHeader, userAgent.Trim(), now,
                expires is { } until && until < now + DefaultTtl ? until : now + DefaultTtl);
            var key = SettingKey(origin);
            var before = await _database.GetSettingAsync(key, token).ConfigureAwait(false);
            var stored = SecretStore.Protect(JsonSerializer.Serialize(session));
            token.ThrowIfCancellationRequested();
            await _database.SetSettingAsync(key, stored, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || session.IsExpired)
            {
                // Cancellation can race SQLite's commit. Restore only this attempt,
                // while holding the same lock as reads, invalidation and replacement.
                await _database.SetSettingAsync(key, before ?? "", CancellationToken.None).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return false;
            }
            CacheValue(origin, session);
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task ClearAsync(Uri uri, CancellationToken token = default)
    {
        if (!SiteVerification.IsTarget(uri)) return;
        var origin = NormalizeOrigin(uri);
        var gate = Gate(origin);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _database.SetSettingAsync(SettingKey(origin), string.Empty, token).ConfigureAwait(false);
            CacheValue(origin, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"清除站点验证会话失败 ({origin}): {ex.GetType().Name}");
        }
        finally { gate.Release(); }
    }

    public static string MergeCookies(string existing, IEnumerable<string> setCookieHeaders)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            foreach (var part in existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOf('=');
                if (eq > 0) map[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
        }
        foreach (var header in setCookieHeaders)
        {
            if (string.IsNullOrWhiteSpace(header)) continue;
            var first = header.Split(';', 2)[0];
            var eq = first.IndexOf('=');
            if (eq > 0)
            {
                var name = first[..eq].Trim();
                var value = first[(eq + 1)..].Trim();
                if (name.Length == 0) continue;
                var attributes = header.Split(';', StringSplitOptions.TrimEntries).Skip(1)
                    .Select(attribute => attribute.Split('=', 2, StringSplitOptions.TrimEntries)).ToArray();
                var maxAge = attributes.FirstOrDefault(attribute => attribute.Length == 2 && attribute[0].Equals("max-age", StringComparison.OrdinalIgnoreCase));
                var expires = attributes.FirstOrDefault(attribute => attribute.Length == 2 && attribute[0].Equals("expires", StringComparison.OrdinalIgnoreCase));
                var expired = maxAge is not null && long.TryParse(maxAge[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                    ? seconds <= 0
                    : expires != null && DateTimeOffset.TryParse(expires[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)
                        && until <= DateTimeOffset.UtcNow;
                if (value.Length == 0 || value.Equals("deleted", StringComparison.OrdinalIgnoreCase) || expired)
                    map.Remove(name);
                else
                    map[name] = value;
            }
        }
        return string.Join("; ", map.Select(pair => $"{pair.Key}={pair.Value}"));
    }

    private void CacheValue(string origin, SiteSession? session)
    {
        if (_cache.Count >= MaxCacheEntries)
        {
            foreach (var pair in _cache)
            {
                if (pair.Value is null || pair.Value.IsExpired)
                    _cache.TryRemove(pair.Key, out _);
            }
            if (_cache.Count >= MaxCacheEntries)
            {
                foreach (var pair in _cache.OrderBy(p => p.Value?.SavedAt ?? DateTimeOffset.MinValue).Take(_cache.Count - (MaxCacheEntries - 64)))
                    _cache.TryRemove(pair.Key, out _);
            }
        }
        if (session is null && _cache.Count >= MaxCacheEntries) return;
        _cache[origin] = session;
    }

    private static string SettingKey(string origin) =>
        "site.session." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin)))[..24];
}
