using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using QRCoder;
using TV.Models;

namespace TV.Services.Cloud;

public sealed class CloudLoginService
{
    private sealed class State
    {
        public required CloudLoginSession Session { get; init; }
        internal CancellationToken Account { get; set; }
        internal SemaphoreSlim Poll { get; } = new(1, 1);
        internal CancellationTokenSource Revoked { get; } = new();
        public Dictionary<string, string> Parameters { get; } = new();
        public string Token { get; set; } = string.Empty;
        public IReadOnlyList<string> DriveGrant { get; set; } = [];
        public string AliHost { get; set; } = "https://passport.aliyundrive.com/newlogin/qrcode/";
        public bool UcUseGet { get; set; }
        public CookieContainer? BaiduCookies { get; init; }
        public IReadOnlyList<string> QuarkQrCookies { get; set; } = [];
    }

    private static readonly Uri BaiduPassport = new("https://passport.baidu.com/");
    private static readonly Uri BaiduDrive = new("https://pan.baidu.com/");
    private static readonly Uri BaiduDriveLanding = new(BaiduDrive, "disk/main");
    private readonly CloudHttpClient _http;
    private readonly CloudHttpClient _ucAccountHttp;
    private readonly CloudDriveService _cloud;
    private readonly ConcurrentDictionary<string, State> _states = new();

    public CloudLoginService(CloudHttpClient http, CloudDriveService cloud, CloudHttpClient ucAccountHttp)
    {
        _http = http;
        _ucAccountHttp = ucAccountHttp;
        _cloud = cloud;
    }

    public const string UcAccountEndpoint = "https://pc-api.uc.cn/1/clouddrive/file/sort?pr=UCBrowser&fr=pc&pdir_fid=0&_page=1&_size=1";
    private const string QuarkAccountEndpoint = "https://drive-pc.quark.cn/1/clouddrive/file/sort?pr=ucpro&fr=pc&pdir_fid=0&_page=1&_size=1";

    public async Task<bool> VerifyAliTokenAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var account = _cloud.AccountSession(CloudProviderKind.Ali);
        var oauth = await AliOAuth.RefreshAsync(_http, token, cancellationToken).ConfigureAwait(false);
        if (oauth is null) return false;
        if (oauth.RefreshToken.Length > 0)
            await _cloud.CompleteAliLoginAsync(oauth, account, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> VerifyBaiduCookieAsync(string cookie, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cookie) || !cookie.Split(';', StringSplitOptions.TrimEntries)
            .Any(value => value.StartsWith("BDUSS=", StringComparison.Ordinal) && value.Length > 6)) return false;
        var headers = new Dictionary<string, string> { ["Cookie"] = cookie, ["Referer"] = "https://pan.baidu.com/" };
        var login = await _ucAccountHttp.GetAsync("https://pan.baidu.com/api/loginStatus", headers, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.Check(CloudProviderKind.Baidu, login);
        if (login.StatusCode == HttpStatusCode.OK)
        {
            if (!CloudAccountReply.Accepted(login.Json))
                throw new InvalidDataException("百度网盘未确认当前登录状态。");
            if (String(login.Json, "errno") == "0" && String(Path(login.Json, "res"), "uname").Length > 0) return true;
        }
        else if (login.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
            throw new InvalidDataException("百度网盘暂时无法验证登录状态，请稍后重试。");
        var result = await _ucAccountHttp.GetAsync("https://pan.baidu.com/api/quota?checkfree=1&checkexpire=1", headers, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.Check(CloudProviderKind.Baidu, result);
        if (result.StatusCode != HttpStatusCode.OK || !CloudAccountReply.Accepted(result.Json) || String(result.Json, "errno") != "0")
            throw new InvalidDataException("百度网盘未确认当前登录状态。");
        return true;
    }

    public async Task<bool> VerifyUcCookieAsync(string cookie, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return false;
        var response = await _ucAccountHttp.GetAsync(UcAccountEndpoint, new Dictionary<string, string>
            { ["Cookie"] = cookie, ["Referer"] = "https://drive.uc.cn/" }, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.CheckDirectory(CloudProviderKind.UC, response);
        return true;
    }

    public async Task<CloudLoginSession> StartAsync(CloudProviderKind provider, CancellationToken cancellationToken = default)
    {
        var account = _cloud.AccountSession(provider);
        using var current = CancellationTokenSource.CreateLinkedTokenSource(account, cancellationToken);
        cancellationToken = current.Token;
        var state = provider switch
        {
            CloudProviderKind.Ali => await StartAliAsync(cancellationToken).ConfigureAwait(false),
            CloudProviderKind.Quark => await StartQuarkAsync(cancellationToken).ConfigureAwait(false),
            CloudProviderKind.UC => await StartUcAsync(cancellationToken).ConfigureAwait(false),
            CloudProviderKind.Baidu => await StartBaiduAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new NotSupportedException("不支持此网盘。")
        };
        cancellationToken.ThrowIfCancellationRequested();
        state.Account = account;
        if (_states.Count >= 64)
            foreach (var pair in _states.OrderBy(pair => pair.Value.Session.ExpiresAt).Take(16)) Cancel(pair.Key);
        _states[state.Session.Id] = state;
        return state.Session;
    }

    public CloudLoginSession? Get(string id) => _states.TryGetValue(id, out var state) ? state.Session : null;
    public void Cancel(string id)
    {
        if (_states.TryRemove(id, out var state)) state.Revoked.Cancel();
    }

    public async Task<CloudLoginSession> PollAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!_states.TryGetValue(id, out var state)) throw new InvalidOperationException("登录会话已失效，请重新生成二维码。");
        var session = state.Session;
        using var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, state.Revoked.Token);
        var token = current.Token;
        await state.Poll.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (session.Status == "登录成功") return session;
            if (state.Account.IsCancellationRequested || session.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                session.Status = "二维码已过期";
                return session;
            }
            if (session.Provider == CloudProviderKind.Baidu) await PollBaiduAsync(state, token).ConfigureAwait(false);
            else if (session.Provider == CloudProviderKind.Ali) await PollAliAsync(state, token).ConfigureAwait(false);
            else if (session.Provider == CloudProviderKind.UC) await PollUcAsync(state, token).ConfigureAwait(false);
            else await PollQuarkAsync(state, token).ConfigureAwait(false);
            return session;
        }
        finally { state.Poll.Release(); }
    }

    private Task CommitAsync(State state, string credential, CancellationToken token) =>
        CommitAsync(state, credential, null, token);

    private async Task CommitAsync(State state, string credential, AliOAuthToken? grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (state.Account.IsCancellationRequested || state.Session.ExpiresAt <= DateTimeOffset.UtcNow ||
            !_states.TryGetValue(state.Session.Id, out var active) || !ReferenceEquals(state, active))
        {
            state.Session.Status = "二维码已过期";
            return;
        }
        if (string.IsNullOrWhiteSpace(credential)) throw new InvalidDataException("未取得网盘登录凭据。");
        if (grant is null)
            await _cloud.CompleteLoginAsync(state.Session.Provider, credential, state.Account, token).ConfigureAwait(false);
        else
            await _cloud.CompleteAliLoginAsync(grant, state.Account, token).ConfigureAwait(false);
        state.Token = string.Empty;
        state.DriveGrant = [];
        state.QuarkQrCookies = [];
        state.Session.Status = "登录成功";
    }

    private async Task<State> StartAliAsync(CancellationToken cancellationToken)
    {
        const string query = "generate.do?appName=aliyun_drive&fromSite=52&appEntrance=web&isMobile=false&lang=zh_CN&returnUrl=&bizParams=&_bx-v=2.2.3";
        var host = "https://passport.aliyundrive.com/newlogin/qrcode/";
        CloudHttpResult result;
        try
        {
            result = await _http.GetAsync(host + query, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (String(Path(result.Json, "content", "data"), "codeContent").Length == 0)
            {
                host = "https://passport.alipan.com/newlogin/qrcode/";
                result = await _http.GetAsync(host + query, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            host = "https://passport.alipan.com/newlogin/qrcode/";
            result = await _http.GetAsync(host + query, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        var data = Path(result.Json, "content", "data");
        var content = String(data, "codeContent");
        if (content.Length == 0) throw new InvalidOperationException("阿里二维码生成失败，请点击刷新重试。");
        var session = CreateSession(CloudProviderKind.Ali, content);
        var state = new State { Session = session, AliHost = host };
        state.Parameters["t"] = String(data, "t");
        state.Parameters["ck"] = String(data, "ck");
        state.Parameters["appName"] = "aliyun_drive";
        state.Parameters["appEntrance"] = "web";
        state.Parameters["isMobile"] = "false";
        state.Parameters["lang"] = "zh_CN";
        state.Parameters["returnUrl"] = string.Empty;
        state.Parameters["fromSite"] = "52";
        state.Parameters["bizParams"] = string.Empty;
        state.Parameters["navlanguage"] = "zh-CN";
        state.Parameters["navPlatform"] = "Win32";
        return state;
    }

    private async Task<State> StartQuarkAsync(CancellationToken cancellationToken)
    {
        var clientId = "386";
        var url = "https://uop.quark.cn/cas/ajax/getTokenForQrcodeLogin?client_id=" + clientId + "&v=1.2&request_id=" + Guid.NewGuid();
        var result = await _http.GetAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
        var token = String(Path(result.Json, "data", "members"), "token");
        if (token.Length == 0)
        {
            clientId = "532";
            url = "https://uop.quark.cn/cas/ajax/getTokenForQrcodeLogin?client_id=" + clientId + "&v=1.2&request_id=" + Guid.NewGuid();
            result = await _http.GetAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
            token = String(Path(result.Json, "data", "members"), "token");
        }
        if (token.Length == 0) throw new InvalidOperationException("夸克二维码生成失败，请点击刷新重试。");
        var content = "https://su.quark.cn/4_eMHBJ?uc_param_str=&token=" + Uri.EscapeDataString(token) + "&client_id=" + clientId;
        var state = new State { Session = CreateSession(CloudProviderKind.Quark, content), Token = token, QuarkQrCookies = result.Cookies };
        state.Parameters["client_id"] = clientId;
        state.Parameters["v"] = "1.2";
        state.Parameters["request_id"] = Guid.NewGuid().ToString();
        return state;
    }

    private async Task<CloudHttpResult> UcQrRequestAsync(string action, string? token, bool useGet, CancellationToken ct)
    {
        var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string> { ["Origin"] = "https://broccoli.uc.cn", ["Referer"] = "https://broccoli.uc.cn/" };
        if (useGet)
        {
            var query = $"client_id=381&v=1.2&request_id={requestId}" + (token is not null ? "&token=" + Uri.EscapeDataString(token) : string.Empty);
            return await _ucAccountHttp.GetAsync("https://api.open.uc.cn/cas/ajax/" + action + "?" + query, headers, ct).ConfigureAwait(false);
        }
        var form = new Dictionary<string, string> { ["client_id"] = "381", ["v"] = "1.2", ["request_id"] = requestId };
        if (token is not null) form["token"] = token;
        return await _ucAccountHttp.PostFormAsync("https://api.open.uc.cn/cas/ajax/" + action, form, headers, ct).ConfigureAwait(false);
    }

    private async Task<State> StartUcAsync(CancellationToken ct)
    {
        var useGet = false;
        CloudHttpResult response;
        try
        {
            response = await UcQrRequestAsync("getTokenForQrcodeLogin", null, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            useGet = true;
            response = await UcQrRequestAsync("getTokenForQrcodeLogin", null, true, ct).ConfigureAwait(false);
        }
        var token = String(Path(response.Json, "data", "members"), "token");
        if (String(response.Json, "status") != "2000000" || token.Length == 0)
            throw new InvalidOperationException("UC 二维码生成失败，请点击刷新重试。");
        var content = "https://su.uc.cn/1_n0ZCv?uc_param_str=dsdnfrpfbivesscpgimibtbmnijblauputogpintnwktprchmt&token="
            + Uri.EscapeDataString(token) + "&client_id=381&uc_biz_str=S%3Acustom%7CC%3Atitlebar_fix";
        return new State { Session = CreateSession(CloudProviderKind.UC, content), Token = token, UcUseGet = useGet };
    }

    private async Task<State> StartBaiduAsync(CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        var path = "v2/api/getqrcode?lp=pc&tpl=netdisk&apiver=v3&tt=" +
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = await SendBaiduAsync(new Uri(BaiduPassport, path), cookies, cancellationToken).ConfigureAwait(false);
        if (result.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("百度二维码生成失败。");
        var payload = ReadJsonp(result.Text);
        var sign = String(payload, "sign");
        var image = String(payload, "imgurl");
        if (sign.Length == 0 || image.Length == 0) throw new InvalidOperationException("百度二维码生成失败。");
        if (!image.StartsWith("http", StringComparison.OrdinalIgnoreCase)) image = "https://" + image.TrimStart('/');
        if (!Uri.TryCreate(image, UriKind.Absolute, out var address) || address.Scheme != "https" ||
            address.UserInfo.Length != 0 || !address.IsDefaultPort ||
            !address.IdnHost.EndsWith(".baidu.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("百度二维码地址无效。");
        var qr = await SendBaiduAsync(address, cookies, cancellationToken).ConfigureAwait(false);
        if (qr.StatusCode != System.Net.HttpStatusCode.OK || qr.Content.Length < 8 || qr.Content[0] != 0x89 || qr.Content[1] != 0x50)
            throw new InvalidDataException("百度二维码图片读取失败。");
        var session = new CloudLoginSession
        {
            Id = Guid.NewGuid().ToString("N"), Provider = CloudProviderKind.Baidu,
            Content = "https://wappass.baidu.com/wp/?qrlogin=&sign=" + Uri.EscapeDataString(sign),
            QrPng = qr.Content, Status = "等待扫码", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(3)
        };
        return new State { Session = session, Token = sign, BaiduCookies = cookies };
    }

    private async Task PollBaiduAsync(State state, CancellationToken cancellationToken)
    {
        var cookies = state.BaiduCookies ?? throw new InvalidOperationException("百度扫码会话已失效。");
        CloudRawResult response;
        try
        {
            var poll = new Uri(BaiduPassport, "channel/unicast?channel_id=" + Uri.EscapeDataString(state.Token) + "&tpl=netdisk&apiver=v3&callback=");
            response = await SendBaiduAsync(poll, cookies, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            state.Session.Status = "等待扫码";
            return;
        }
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("百度扫码状态读取失败。");
        var root = ReadJsonp(response.Text);
        var channel = Path(root, "channel_v");
        if (channel.ValueKind == JsonValueKind.String && channel.GetString() is { Length: > 0 } json)
            channel = ReadJsonp(json);
        if (String(root, "errno") != "0" || channel.ValueKind != JsonValueKind.Object)
        {
            state.Session.Status = "等待扫码";
            return;
        }
        var scanStatus = String(channel, "status");
        if (scanStatus != "0")
        {
            state.Session.Status = scanStatus == "1" ? "已扫码，请在手机确认" : "等待扫码";
            return;
        }
        var temporary = String(channel, "v");
        if (temporary.Length == 0) throw new InvalidDataException("百度扫码成功但未返回登录票据。");
        state.Session.Status = "正在验证百度登录";
        var exchange = new Uri(BaiduPassport, "v3/login/main/qrbdusslogin?bduss=" + Uri.EscapeDataString(temporary) +
            "&tpl=netdisk&loginVersion=v4&qrcode=1&apiver=v3&callback=bd__cbs__login&u=" + Uri.EscapeDataString(BaiduDriveLanding.AbsoluteUri));
        var login = await SendBaiduAsync(exchange, cookies, cancellationToken).ConfigureAwait(false);
        if ((int)login.StatusCode is < 200 or >= 400) throw new InvalidOperationException("百度登录票据兑换失败。");
        if (cookies.GetCookies(BaiduDrive)["BDUSS"] is null)
        {
            foreach (var value in ReadBaiduSessionCookies(login.Text)) cookies.SetCookies(BaiduDrive, value);
        }
        if (cookies.GetCookies(BaiduDrive)["BDUSS"] is null) throw new InvalidOperationException("百度未返回登录凭据，请重新扫码。");

        // The Drive landing page exchanges the Passport login for Drive-scoped STOKEN and PANPSC cookies.
        await OpenBaiduDriveSessionAsync(cookies, cancellationToken).ConfigureAwait(false);
        var cookie = cookies.GetCookieHeader(BaiduDrive);
        if (!await VerifyBaiduCookieAsync(cookie, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("百度网盘会话验证失败，请重新扫码。");
        cancellationToken.ThrowIfCancellationRequested();
        await CommitAsync(state, cookie, cancellationToken).ConfigureAwait(false);
    }

    private static JsonElement ReadJsonp(string text)
    {
        var json = text.TrimStart('\uFEFF').Trim();
        if (!json.StartsWith('{'))
        {
            var start = json.IndexOf('(');
            var end = json.LastIndexOf(')');
            if (start >= 0 && end > start) json = json[(start + 1)..end];
        }
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private async Task<CloudRawResult> SendBaiduAsync(Uri address, CookieContainer cookies, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { ["Referer"] = BaiduPassport.AbsoluteUri };
        var cookie = cookies.GetCookieHeader(address);
        if (cookie.Length > 0) headers["Cookie"] = cookie;
        var result = await _ucAccountHttp.SendRawAsync(HttpMethod.Get, address.AbsoluteUri,
            headers, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var value in result.Cookies)
        {
            try { cookies.SetCookies(address, value); }
            catch (CookieException) { }
        }
        return result;
    }

    private async Task OpenBaiduDriveSessionAsync(CookieContainer cookies, CancellationToken cancellationToken)
    {
        var address = BaiduDriveLanding;
        for (var hop = 0; hop < 8; hop++)
        {
            var response = await SendBaiduAsync(address, cookies, cancellationToken).ConfigureAwait(false);
            Diagnostics.Log($"百度网盘会话: {address.IdnHost}, HTTP {(int)response.StatusCode}, Set-Cookie 数量={response.Cookies.Count}");
            if (response.StatusCode == HttpStatusCode.OK && address.IdnHost == BaiduDrive.IdnHost) return;
            var next = BaiduLoginRedirect(address, response);
            if (next is null) throw new InvalidOperationException("百度网盘未建立登录会话。");
            address = next;
        }
        throw new InvalidOperationException("百度网盘登录跳转次数过多，请重新扫码。");
    }

    private static Uri? BaiduLoginRedirect(Uri address, CloudRawResult response)
    {
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
            response.RedirectLocation is not { } location || !Uri.TryCreate(address, location, out var next) ||
            next.Scheme != "https" || next.UserInfo.Length != 0 || !next.IsDefaultPort) return null;
        return next.IdnHost is "pan.baidu.com" or "passport.baidu.com" or "wappass.baidu.com" ? next : null;
    }

    private static List<string> ReadBaiduSessionCookies(string text)
    {
        JsonElement session;
        try { session = Path(ReadJsonp(text), "data", "session"); }
        catch (JsonException) { return []; }
        var values = new List<string>();
        foreach (var name in new[] { "bduss", "ptoken", "stoken" })
        {
            var value = Path(session, name) is { ValueKind: JsonValueKind.String } token ? token.GetString() : null;
            if (!string.IsNullOrEmpty(value) && value.All(c => c is >= '!' and <= '~' and not ('"' or ',' or ';' or '\\')))
                values.Add(name.ToUpperInvariant() + "=" + value);
        }
        return values;
    }

    private async Task PollUcAsync(State state, CancellationToken ct)
    {
        if (state.DriveGrant.Count == 0)
        {
            var response = await UcQrRequestAsync("getServiceTicketByQrcodeToken", state.Token, state.UcUseGet, ct).ConfigureAwait(false);
            var status = String(response.Json, "status");
            if (status == "50004001") { state.Session.Status = "等待扫码"; return; }
            if ((int)response.StatusCode >= 400 || status.Length == 0) throw new InvalidOperationException("UC 扫码状态读取失败。");
            if (status != "2000000") { state.Session.Status = "二维码已过期"; return; }
            var ticket = String(Path(response.Json, "data", "members"), "service_ticket");
            if (ticket.Length == 0) throw new InvalidOperationException("UC 未返回登录票据。");
            var account = await _ucAccountHttp.GetAsync("https://drive.uc.cn/account/info?st=" + Uri.EscapeDataString(ticket),
                new Dictionary<string, string> { ["Referer"] = "https://drive.uc.cn/" }, ct).ConfigureAwait(false);
            if (account.StatusCode != System.Net.HttpStatusCode.OK || Path(account.Json, "success").ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("UC 网盘未确认登录。");
            state.DriveGrant = account.Cookies;
        }
        state.Session.Status = "正在验证 UC 登录";
        var cookie = await VerifyDriveGrantAsync(CloudProviderKind.UC, [], state.DriveGrant, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await CommitAsync(state, cookie, ct).ConfigureAwait(false);
    }

    private async Task PollAliAsync(State state, CancellationToken cancellationToken)
    {
        var result = await _http.PostFormAsync(state.AliHost + "query.do?appName=aliyun_drive&fromSite=52&_bx-v=2.2.3", state.Parameters, cancellationToken: cancellationToken).ConfigureAwait(false);
        var data = Path(result.Json, "content", "data");
        var status = String(data, "qrCodeStatus");
        state.Session.Status = status switch { "CONFIRMED" => "正在登录", "SCANNED" => "已扫码，请在手机确认", "EXPIRED" => "二维码已过期", _ => "等待扫码" };
        if (status != "CONFIRMED") return;
        if (result.StatusCode != System.Net.HttpStatusCode.OK) throw AliReply.Invalid();
        _ = AliReply.Layers(result.Json);
        _ = AliReply.Layers(Path(result.Json, "content"));
        var business = AliReply.One([data], "bizExt", "biz_ext");
        var encoded = business.ValueKind == JsonValueKind.Object ? business.GetRawText() : AliReply.Text([data], "bizExt", "biz_ext");
        if (encoded.Length == 0) throw new InvalidDataException("阿里登录确认中未返回授权数据。");
        var grant = ReadAliGrant(encoded);
        var token = AliOAuth.Credential(AliReply.Text(AliReply.Identity(grant), "refreshToken","refresh_token"));
        var oauth = await AliOAuth.RefreshAsync(_http, token, cancellationToken).ConfigureAwait(false);
        if (oauth is null) throw new InvalidOperationException("阿里扫码已确认，但官方 Token 验证失败，请重试。");
        await CommitAsync(state, oauth.RefreshToken, oauth.WithScope(grant), cancellationToken).ConfigureAwait(false);
    }

    internal static JsonElement ReadAliGrant(string encoded)
    {
        if (encoded.Length is 0 or > 65_536) throw AliReply.Invalid();
        try
        {
            using var decoded = encoded.TrimStart().StartsWith('{')
                ? JsonDocument.Parse(encoded) : JsonDocument.Parse(DecodeBase64(encoded));
            var value = AliReply.One(AliReply.Layers(decoded.RootElement),"pds_login_result","pdsLoginResult");
            if (value.ValueKind == JsonValueKind.Object) return value.Clone();
            if (value.ValueKind != JsonValueKind.String) throw AliReply.Invalid();
            using var nested = JsonDocument.Parse(value.GetString()!);
            return nested.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { throw AliReply.Invalid(); }
    }

    private async Task PollQuarkAsync(State state, CancellationToken cancellationToken)
    {
        if (state.DriveGrant.Count == 0)
        {
            await ReadQuarkTicketAsync(state, cancellationToken).ConfigureAwait(false);
            if (state.DriveGrant.Count == 0) return;
        }
        state.Session.Status = "正在验证夸克登录";
        var cookie = await VerifyDriveGrantAsync(CloudProviderKind.Quark, state.QuarkQrCookies, state.DriveGrant, cancellationToken)
            .ConfigureAwait(false);
        await CommitAsync(state, cookie, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadQuarkTicketAsync(State state, CancellationToken cancellationToken)
    {
        var query = string.Join('&', state.Parameters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))) + "&token=" + Uri.EscapeDataString(state.Token);
        var result = await _http.GetAsync("https://uop.quark.cn/cas/ajax/getServiceTicketByQrcodeToken?" + query, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("夸克扫码状态读取失败。");
        var status = String(result.Json, "status");
        var ticket = String(Path(result.Json, "data", "members"), "service_ticket");
        if (ticket.Length == 0)
        {
            state.Session.Status = status == "2000001" ? "已扫码，请在手机确认" : "等待扫码";
            return;
        }
        state.Session.Status = "正在登录";
        var account = await _ucAccountHttp.GetAsync("https://pan.quark.cn/account/info?st=" + Uri.EscapeDataString(ticket) + "&lw=scan", cancellationToken: cancellationToken).ConfigureAwait(false);
        if ((int)account.StatusCode is < 200 or >= 300 || account.Cookies.Count == 0 ||
            Path(account.Json, "success").ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("夸克账号未建立登录会话。");
        state.DriveGrant = account.Cookies;
    }

    internal async Task<string> VerifyDriveGrantAsync(CloudProviderKind provider, IReadOnlyList<string> qr,
        IReadOnlyList<string> account, CancellationToken cancellationToken)
    {
        if (provider is not (CloudProviderKind.UC or CloudProviderKind.Quark) || account.Count == 0)
            throw new InvalidDataException("网盘未返回可核对的授权信息。");
        var uc = provider == CloudProviderKind.UC;
        var endpoint = uc ? UcAccountEndpoint : QuarkAccountEndpoint;
        var home = uc ? "https://drive.uc.cn/" : "https://pan.quark.cn/";
        var cookies = new CookieContainer(256, 128, 16_384);
        void Apply(string address, IReadOnlyList<string> values)
        {
            var issuer = new Uri(address);
            foreach (var value in values)
            {
                try { cookies.SetCookies(issuer, value); }
                catch (CookieException) { throw new InvalidDataException("网盘未返回可核对的登录凭据。"); }
            }
        }
        string Shared()
        {
            // A local root-path lookup on a different sibling excludes
            // cookies issued for only the QR, account or verification host.
            var cookie = cookies.GetCookieHeader(new Uri(uc ? "https://www.uc.cn/" : "https://drive.quark.cn/"));
            if (cookie.Length == 0) throw new InvalidDataException("网盘未授予目录访问权限。");
            return cookie;
        }
        if (!uc) Apply("https://uop.quark.cn/cas/ajax/getTokenForQrcodeLogin", qr);
        Apply(home + "account/info", account);
        var result = await _ucAccountHttp.GetAsync(endpoint,
            new Dictionary<string, string> { ["Cookie"] = Shared(), ["Referer"] = home },
            cancellationToken).ConfigureAwait(false);
        CloudAccountReply.CheckDirectory(provider, result);
        Apply(endpoint, result.Cookies);
        return Shared();
    }

    private static CloudLoginSession CreateSession(CloudProviderKind provider, string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        return new CloudLoginSession { Id = Guid.NewGuid().ToString("N"), Provider = provider, Content = content, QrPng = qr.GetGraphic(12) };
    }

    private static byte[] DecodeBase64(string value)
    {
        var normalized = string.Concat(value.Where(c => c is not (' ' or '\r' or '\n' or '\t'))).Replace('-', '+').Replace('_', '/');
        if (normalized.Length % 4 != 0) normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4), '=');
        return Convert.FromBase64String(normalized);
    }
    private static JsonElement Path(JsonElement element, params string[] path) => path.Aggregate(element, (current, name) => current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out var value) ? value : default);
    private static string String(JsonElement element, string name) => Path(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? string.Empty : Path(element, name).ValueKind == JsonValueKind.Number ? Path(element, name).GetRawText() : string.Empty;
}
