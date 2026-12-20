using System.Net;
using System.Text.Json;
using QRCoder;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Vod.Native;

internal sealed class BilibiliLoginCode(string key, byte[] image, int revision)
{
    internal string Key { get; } = key;
    internal byte[] Image { get; } = image;
    internal int Revision { get; } = revision;
    // A QR response may require a second, interactive check before nav confirms the
    // new account. Never put this short-lived candidate in the current account slot.
    private string? _candidate;
    private long _deadline;
    internal long Remaining => _deadline == 0 ? 0 : Math.Max(0, _deadline - Environment.TickCount64);
    internal bool Expired => _deadline != 0 && Remaining == 0;
    internal bool CanResume => !Expired && _candidate != null;
    internal void Defer(string protectedGrant)
    {
        if (_deadline == 0) _deadline = Environment.TickCount64 + 180_000;
        if (!Expired) _candidate = protectedGrant;
    }
    internal string? TakeCandidate() => Interlocked.Exchange(ref _candidate, null);
    internal void Discard() => _candidate = null;
    public override string ToString() => "Bilibili";
}
internal enum BilibiliLoginState { WaitingForScan, WaitingForConfirmation, Expired, SignedIn }
internal sealed record BilibiliLoginResult(BilibiliLoginState State, string? AccountName = null);

public sealed partial class BilibiliAccountService(DatabaseService database, DnsResolverService? dns = null,
    SiteSessionStore? verification = null) : IDisposable
{
    internal const string Api = "https://api.bilibili.com";
    internal const string Site = "https://www.bilibili.com/";
    private const string CredentialKey = "vod.bilibili.session";
    private const string Passport = "https://passport.bilibili.com";
    private const string LoginPath = Passport + "/x/passport-login/web/qrcode/";
#if WINUI_PLAYBACK_QA
    private readonly CloudHttpClient _http = WindowBilibiliFixture.IsEnabled
        ? new CloudHttpClient(new WindowBilibiliFixture(), allowAutoRedirect: false)
        : new CloudHttpClient(dns, allowAutoRedirect: false);
#else
    private readonly CloudHttpClient _http = new(dns, allowAutoRedirect: false);
#endif

    internal async Task<BilibiliLoginCode> CreateQrAsync(CancellationToken token)
    {
        var revision = AccountRevision;
        var response = await GetAsync(LoginPath + "generate", null, token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        var data = RequireData(response.Json);
        var key = Text(data, "qrcode_key");
        var address = Text(data, "url");
        if (key.Length is 0 or > 256 || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0 ||
            uri.Host is not ("account.bilibili.com" or "passport.bilibili.com"))
            throw new InvalidDataException("B 站没有返回有效的扫码地址。");

        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(address, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(qrData);
        return new BilibiliLoginCode(key, qr.GetGraphic(6), revision);
    }

    internal async Task<BilibiliLoginResult> PollAsync(BilibiliLoginCode login, CancellationToken token)
    {
        EnsureCurrent(login.Revision, token);
        var response = await GetAsync(LoginPath + "poll?qrcode_key=" + Uri.EscapeDataString(login.Key), null, token)
            .ConfigureAwait(false);
        EnsureCurrent(login.Revision, token);
        var data = RequireData(response.Json);
        switch (Code(data))
        {
            case 86101: return new BilibiliLoginResult(BilibiliLoginState.WaitingForScan);
            case 86090: return new BilibiliLoginResult(BilibiliLoginState.WaitingForConfirmation);
            case 86038: return new BilibiliLoginResult(BilibiliLoginState.Expired);
            case 0: break;
            default: throw new InvalidDataException("B 站未能完成扫码登录，请刷新二维码。");
        }

        var session = ReadSession(response.Cookies);
        if (session.Length == 0) throw new InvalidDataException("B 站没有签发可用的登录会话。");
        var csrf = ReadCookie(response.Cookies, "bili_jct");
        var grant = new SessionGrant(session, ValidCsrf(csrf) ? csrf : "", 0, 0, false);
        return await ConfirmLoginAsync(login, grant, token).ConfigureAwait(false);
    }

    internal async Task<BilibiliLoginResult> ResumeLoginAsync(BilibiliLoginCode login, CancellationToken token)
    {
        var candidate = login.TakeCandidate();
        EnsureCurrent(login.Revision, token);
        if (candidate == null || login.Expired || ReadGrant(candidate) is not { Session.Length: > 0 } grant)
            return new BilibiliLoginResult(BilibiliLoginState.Expired);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(TimeSpan.FromMilliseconds(login.Remaining));
        try { return await ConfirmLoginAsync(login, grant, attempt.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new BilibiliLoginResult(BilibiliLoginState.Expired);
        }
    }

    private async Task<BilibiliLoginResult> ConfirmLoginAsync(BilibiliLoginCode login, SessionGrant grant, CancellationToken token)
    {
        EnsureCurrent(login.Revision, token);
        string? name;
        try { name = await VerifyAsync("SESSDATA=" + grant.Session, token).ConfigureAwait(false); }
        catch (SiteVerificationRequiredException challenge) when (BilibiliVodProvider.OfficialChallenge(challenge))
        {
            EnsureCurrent(login.Revision, token);
            login.Defer(ProtectSession(grant));
            throw;
        }
        EnsureCurrent(login.Revision, token);
        if (name is null) throw new InvalidDataException("B 站未确认登录会话，请重新扫码。");
        if (login.Expired) return new BilibiliLoginResult(BilibiliLoginState.Expired);
        await UpdateSessionAsync(ProtectSession(grant), login.Revision, token).ConfigureAwait(false);
        return new BilibiliLoginResult(BilibiliLoginState.SignedIn, name);
    }

    // A session that expired or can no longer be decrypted still needs a local removal action.
    internal async Task<bool> HasStoredSessionAsync(CancellationToken token) =>
        !string.IsNullOrWhiteSpace(await database.GetSettingAsync(CredentialKey, token).ConfigureAwait(false));

    internal async Task<string?> GetAccountNameAsync(CancellationToken token)
    {
        var revision = AccountRevision;
        var cookie = await GetPlaybackCookieAsync(token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        var name = cookie is null ? null : await VerifyAsync(cookie, token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        return name;
    }

    internal Task SignOutAsync(CancellationToken token) => UpdateSessionAsync(string.Empty, AccountRevision, token);
    internal Task SignOutAsync(int expectedRevision, CancellationToken token) =>
        UpdateSessionAsync(string.Empty, expectedRevision, token);

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private int _sessionUsers;
    private int _accountRevision;
    internal int AccountRevision => Volatile.Read(ref _accountRevision);
    internal string? AudioPreference => database.TryGetCachedSetting("bili.audio");
    internal bool HasLogin => ReadGrant(database.TryGetCachedSetting(CredentialKey)).Session.Length != 0;
    internal event EventHandler? SessionChanged;

    private async Task EnterSessionAsync(CancellationToken token)
    {
        lock (_historyLock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _sessionUsers++;
        }
        try { await _sessionGate.WaitAsync(token).ConfigureAwait(false); }
        catch { LeaveSession(entered: false); throw; }
    }

    private void LeaveSession(bool entered = true)
    {
        lock (_historyLock)
        {
            if (entered) _sessionGate.Release();
            if (--_sessionUsers == 0 && _closed) _sessionGate.Dispose();
        }
    }

    private async Task UpdateSessionAsync(string protectedSession, int revision, CancellationToken token)
    {
        await EnterSessionAsync(token).ConfigureAwait(false);
        try
        {
            var previous = await database.GetSettingAsync(CredentialKey, token).ConfigureAwait(false);
            EnsureCurrent(revision, token);
            await database.SetSettingAsync(CredentialKey, protectedSession, token).ConfigureAwait(false);
            if (protectedSession.Length != 0 && token.IsCancellationRequested)
            {
                await database.SetSettingAsync(CredentialKey, previous ?? "", CancellationToken.None).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            InvalidateSession();
        }
        finally { LeaveSession(); }
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal async Task<string?> GetPlaybackCookieAsync(CancellationToken token)
    {
        var session = ReadGrant(await database.GetSettingAsync(CredentialKey, token).ConfigureAwait(false)).Session;
        return IsSessionValue(session) ? "SESSDATA=" + session : null;
    }

    private async Task<string?> VerifyAsync(string cookie, CancellationToken token)
    {
        var response = await GetAsync(Api + "/x/web-interface/nav", cookie, token).ConfigureAwait(false);
        if (Code(response.Json) == -101) return null;
        var data = RequireData(response.Json);
        if (Value(data, "isLogin").ValueKind != JsonValueKind.True || BilibiliVodProvider.Long(data, "mid") <= 0) return null;
        return Text(data, "uname") is { Length: > 0 } name ? name : "B 站用户";
    }

    internal static Dictionary<string, string> AccountHeaders(Uri target, string? cookie, SiteSession? verified)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Referer"] = Site };
        if (SiteVerification.SameOrigin(new Uri(Passport), target) && target.AbsolutePath is
            "/x/passport-login/web/qrcode/generate" or "/x/passport-login/web/qrcode/poll") return headers;
        if (!SiteVerification.SameOrigin(new Uri(Api), target)) throw new InvalidDataException("B 站账号接口来源无效。");
        var fresh = verified is { IsExpired: false } && verified.Origin == SiteSessionStore.NormalizeOrigin(target) &&
            SiteVerification.ValidUserAgent(verified.UserAgent) &&
            SiteSessionStore.VerificationHeader(target, verified.CookieHeader).Length > 0;
        if (fresh) headers["User-Agent"] = verified!.UserAgent;
        var combined = BilibiliVodProvider.AccountHeader(cookie, null, fresh ? verified!.CookieHeader : null);
        if (!string.IsNullOrWhiteSpace(combined)) headers["Cookie"] = combined;
        return headers;
    }

    private async Task<Dictionary<string, string>> HeadersAsync(string address, string? cookie, CancellationToken token)
    {
        var uri = new Uri(address);
        var verified = verification != null && SiteVerification.SameOrigin(new Uri(Api), uri)
            ? await verification.GetAsync(uri, token).ConfigureAwait(false) : null;
        return AccountHeaders(uri, cookie, verified);
    }

    private async Task<CloudHttpResult> GetAsync(string address, string? cookie, CancellationToken token)
    {
        var revision = AccountRevision;
        var headers = await HeadersAsync(address, cookie, token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        var result = await _http.SendRawAsync(HttpMethod.Get, address, headers, cancellationToken: token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        return ReadAccountReply(result);
    }

    private static CloudHttpResult ReadAccountReply(CloudRawResult result)
    {
        var api = SiteVerification.SameOrigin(new Uri(Api), result.FinalUri);
        if (api && BlockedResponse(result.StatusCode, result.Content))
            throw BilibiliVodProvider.VerifySite(BilibiliVodProvider.NewLibrarySite());
        if (result.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"B 站账号接口暂不可用（HTTP {(int)result.StatusCode}）。", null, result.StatusCode);
        try
        {
            using var document = JsonDocument.Parse(result.Content);
            var root = document.RootElement;
            if (api && NeedsVerification(root))
                throw BilibiliVodProvider.VerifySite(BilibiliVodProvider.NewLibrarySite());
            return new CloudHttpResult(result.StatusCode, root.Clone(), result.Cookies);
        }
        catch (JsonException) { throw new InvalidDataException("B 站账号接口返回了无法识别的响应。"); }
    }

    private static string ReadSession(IReadOnlyList<string> headers) => ReadCookie(headers, "SESSDATA");

    private static string ReadCookie(IReadOnlyList<string> headers, string key)
    {
        var cookies = new CookieContainer();
        var issuer = new Uri(Passport);
        foreach (var header in headers)
        {
            try { cookies.SetCookies(issuer, header); }
            catch (CookieException) { }
        }
        var value = cookies.GetCookies(new Uri(Api))[key]?.Value ?? string.Empty;
        return IsSessionValue(value) ? value : string.Empty;
    }

    private static bool IsSessionValue(string value) => value.Length is > 0 and <= 2048 && value.All(character =>
        character is '!' or (>= '#' and <= '+') or (>= '-' and <= ':') or (>= '<' and <= '[') or (>= ']' and <= '~'));

    private static JsonElement RequireData(JsonElement root) => Code(root) == 0 && Value(root, "data") is { ValueKind: JsonValueKind.Object } data
        ? data : throw new InvalidDataException("B 站账号接口暂未返回有效数据。");

    // Check explicit verification signals before expired-login and generic HTTP
    // handling. Some gateways return the API error envelope with a non-200 status,
    // or a human challenge page with the original JSON content type.
    internal static bool BlockedResponse(HttpStatusCode status, byte[] content, bool refreshWbi = false)
    {
        if (status == HttpStatusCode.PreconditionFailed && !refreshWbi) return true;
        ReadOnlySpan<byte> body = content;
        if (body.StartsWith("\uFEFF"u8)) body = body[3..];
        while (!body.IsEmpty && body[0] is 9 or 10 or 13 or 32) body = body[1..];
        if (body.IsEmpty) return false;
        if (body[0] == '<')
            return NativeSiteToolkit.IsBrowserChallenge(
                new HttpExchangeResult(new HttpPayload(content, "text/html", new Uri(Api)), status, [], false),
                System.Text.Encoding.UTF8.GetString(body[..Math.Min(body.Length, 96 * 1024)]));
        if ((int)status is >= 200 and < 300 || body[0] != '{') return false;
        try
        {
            using var error = JsonDocument.Parse(content);
            return NeedsVerification(error.RootElement, refreshWbi);
        }
        catch (JsonException) { return false; }
    }

    internal static bool NeedsVerification(JsonElement root, bool refreshWbi = false) =>
        Code(root) == -352 || !refreshWbi && Code(root) == -412 || Text(root, "code") is "-352" or "-412" ||
        Text(root, "v_voucher").Length > 0 ||
        Text(Value(root, "data"), "v_voucher").Length > 0 || Text(Value(root, "result"), "v_voucher").Length > 0;

    private static int? Code(JsonElement root) =>
        Value(root, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var result) ? result : null;
    private static string Text(JsonElement root, string key) =>
        Value(root, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? string.Empty : string.Empty;
    private static JsonElement Value(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;

    public void Dispose()
    {
        CancellationTokenSource writes;
        lock (_historyLock)
        {
            if (_closed) return;
            _closed = true;
            writes = _writeSession;
            _recent.Clear();
            Interlocked.Increment(ref _accountRevision);
            if (_sessionUsers == 0) _sessionGate.Dispose();
        }
        writes.Cancel();
        writes.Dispose();
        _http.Dispose();
    }
}
