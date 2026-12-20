using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Persistence;

internal static class CloudDirectoryPagingRegressions
{
    private static string Batch(string drive, string id, string? next = "", bool empty = false)
    {
        object[] files = empty ? [] : [new { drive_id = drive, file_id = id, parent_file_id = "root", name = "sample.mp4", type = "file" }];
        return JsonSerializer.Serialize(new { items = files, next_marker = next });
    }

    private sealed class Transport : HttpMessageHandler
    {
        internal string Primary = "a", Resource = "a", Backup = "b";
        internal string? Information;
        internal string Authentication = """{"access_token":"fixture","expires_in":7200}""";
        internal int AccountReads, TokenReads, DriveReads;
        internal string? Personal;
        internal readonly ConcurrentQueue<(string Drive, string Marker)> Reads = new();
        internal readonly ConcurrentQueue<(string Action, string Drive, string File)> Playback = new();
        internal Func<string, (HttpStatusCode Status, string Payload)>? Media;
        internal Func<string, string, CancellationToken, Task<string>> Respond =
            (id, _, _) => Task.FromResult(Batch(id, "file"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(text, Encoding.UTF8, "application/json")
            };

            var url = request.RequestUri!;
            if (request.Method == HttpMethod.Get)
            {
                var search = url.AbsolutePath.EndsWith("/search", StringComparison.Ordinal);
                var page = url.Query.Contains("page=2", StringComparison.Ordinal) ? 2 : 1;
                if (url.Host == "pan.baidu.com")
                    return Ok(JsonSerializer.Serialize(new { errno = 0, has_more = page == 1,
                        list = new[] { new { fs_id = page, server_filename = "sample.mp4" } } }));
                if (url.Host is "pc-api.uc.cn" or "drive-pc.quark.cn")
                    return Ok(JsonSerializer.Serialize(new { code = 0, status = 200,
                        data = new { list = new[] { new { fid = "file" + page, file_name = "sample.mp4" } } },
                        metadata = new { _total = 2, _size = 1, has_more = search ? page == 1 : (bool?)null } }));
                throw new InvalidOperationException("Unexpected directory fixture host.");
            }
            if (url.Host == "auth.alipan.com" && url.AbsolutePath == "/v2/account/token")
            {
                Interlocked.Increment(ref TokenReads);
                return Ok(Authentication);
            }
            if (url.Host != "api.alipan.com") throw new InvalidOperationException("Unexpected account fixture host.");
            if (url.AbsolutePath == "/v2/user/get")
            {
                Interlocked.Increment(ref AccountReads);
                return Ok(Information ?? JsonSerializer.Serialize(new { default_drive_id = Primary, resource_drive_id = Resource, backup_drive_id = Backup }));
            }
            if (url.AbsolutePath == "/v2/drive/list_my_drives" && Personal != null)
            {
                if (request.Headers.Authorization?.Scheme != "Bearer" ||
                    request.Headers.Authorization.Parameter != "fixture") throw new InvalidDataException();
                Interlocked.Increment(ref DriveReads);
                return Ok(Personal);
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var drive = body.RootElement.GetProperty("drive_id").GetString()!;
            if (url.AbsolutePath is "/v2/file/get_download_url" or "/v2/file/get_video_preview_play_info" or "/v2/file/get_audio_play_info")
            {
                var action = url.Segments[^1];
                Playback.Enqueue((action, drive, body.RootElement.GetProperty("file_id").GetString()!));
                var (status, payload) = (Media ?? throw new InvalidOperationException("Unexpected media request."))(action);
                var message = Ok(payload);
                message.StatusCode = status;
                return message;
            }
            if (url.AbsolutePath is not ("/adrive/v3/file/list" or "/adrive/v3/file/search"))
                throw new InvalidOperationException("Unexpected account fixture path.");
            var marker = body.RootElement.TryGetProperty("marker", out var next) ? next.GetString()! : "";
            Reads.Enqueue((drive, marker));
            return Ok(await Respond(drive, marker, token));
        }
    }

    private static async Task<bool> Invalid(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidDataException) { return true; }
        return false;
    }

    private static async Task<bool> Rejected(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) when (error is InvalidDataException or CloudAuthenticationException or CloudShareDecisionException) { return true; }
        return false;
    }

    private static JsonElement Document(string payload) => JsonSerializer.Deserialize<JsonElement>(payload);

    private static async Task<bool> Fails<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return true; }
        return false;
    }

    private sealed class AccountProof : HttpMessageHandler
    {
        internal Func<HttpRequestMessage, HttpResponseMessage>? Respond;
        internal int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            return Task.FromResult((Respond ?? throw new InvalidOperationException("Unexpected account request."))(request));
        }
    }

    private static HttpResponseMessage Message(string payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private static async Task CheckAliShareAsync(Action<bool, string> check, CancellationToken token)
    {
        const string share = "https://www.alipan.com/s/source/folder/folder";
        var route = new AccountProof();
        using var http = new CloudHttpClient(route, allowAutoRedirect: false);
        using var provider = new AliCloudProvider(http, _ => throw new InvalidOperationException("A share cannot read an account."));
        var mode = "ok";
        var listed = 0;
        var leaked = false;
        route.Respond = request =>
        {
            leaked |= request.Headers.Contains("Authorization") || request.Headers.Contains("Cookie");
            var action = request.RequestUri!.Segments[^1];
            if (action == "get_share_by_anonymous")
                return Message("""{"data":{"shareId":"source","shareName":"fixture"}}""");
            if (action == "get_share_token")
                return Message("""{"code":0,"data":{"share_id":"source","shareToken":"fixture"}}""");
            if (action != "list_by_share" || request.Headers.GetValues("x-share-token").Single() != "fixture")
                throw new InvalidOperationException("Unexpected share endpoint.");
            listed++;
            return mode switch
            {
                "refused" => Message("{}", HttpStatusCode.Forbidden),
                "different" => Message("""{"data":{"shareId":"other","items":[]}}"""),
                "cycle" => Message("""{"items":[],"next_marker":"next"}"""),
                _ when listed == 1 => Message("""{"data":{"items":[],"nextMarker":"next"}}"""),
                _ => Message("""{"data":{"items":[{"fileId":"sample","parentFileId":"folder","fileName":"sample.mp4","fileType":"file"}]}}""")
            };
        };
        var result = await provider.GetShareAsync(share, token);
        check(result.Name == "fixture" && result.Files.Single().FileId == "sample" && listed == 2 && !leaked,
            "Ali share tokens and listings accept nested aliases without reading or sending account credentials");
        listed = 0;
        mode = "cycle";
        check(await Invalid(() => provider.GetShareAsync(share, token)) && listed == 2,
            "Ali share listings reject an advancing page followed by the same cursor");
        mode = "different";
        check(await Invalid(() => provider.GetShareAsync(share, token)), "Ali does not reattribute a mismatched share");
        mode = "refused";
        check(await Fails<CloudShareDecisionException>(() => provider.GetShareAsync(share, token)) && !leaked,
            "Ali anonymous permission failures never request a host account rescan");
    }

    private static async Task CheckAccountsAsync(DatabaseService database, Action<bool, string> check, CancellationToken token)
    {
        var route = new AccountProof();
        using var http = new CloudHttpClient(route, allowAutoRedirect: false);
        using var cloud = new CloudDriveService(database);
        var login = new CloudLoginService(http, cloud, http);
        var clean = false;
        route.Respond = request =>
        {
            clean = request.RequestUri?.Host == "drive-pc.quark.cn" && request.Headers.GetValues("Cookie").Single() == "session=first";
            var reply = Message("""{"code":0,"status":200,"data":{"list":[]}}""");
            reply.Headers.TryAddWithoutValidation("Set-Cookie", "session=second; Domain=.quark.cn; Path=/; Secure");
            reply.Headers.TryAddWithoutValidation("Set-Cookie", "private=stay; Path=/; Secure");
            return reply;
        };
        var verified = await login.VerifyDriveGrantAsync(CloudProviderKind.Quark, ["qr=private; Path=/; Secure"],
            ["session=first; Domain=.quark.cn; Path=/; Secure", "narrow=ignored; Domain=.quark.cn; Path=/account; Secure"], token);
        check(clean && verified == "session=second" && route.Calls == 1,
            "Quark QR login verifies the official directory before committing, excludes narrow cookies and keeps a valid rotation");
        check(await Invalid(() => login.VerifyDriveGrantAsync(CloudProviderKind.Quark, [], ["private=stay; Path=/; Secure"], token)) &&
            route.Calls == 1, "An account-only Quark cookie cannot be sent to a sibling API host");
        route.Respond = request =>
        {
            clean = request.RequestUri?.Host == "pc-api.uc.cn" && request.Headers.GetValues("Cookie").Single() == "session=initial";
            var reply = Message("""{"code":0,"data":{"list":[]}}""");
            reply.Headers.TryAddWithoutValidation("Set-Cookie", "session=renewed; Domain=.uc.cn; Path=/; Secure");
            return reply;
        };
        verified = await login.VerifyDriveGrantAsync(CloudProviderKind.UC, [],
            ["session=initial; Domain=.uc.cn; Path=/; Secure", "private=stay; Path=/; Secure"], token);
        check(clean && verified == "session=renewed", "UC reuses only the validated account-wide rotation during QR login");
        route.Respond = _ => Message("""{"code":0,"success":false,"data":{"list":[]}}""");
        check(await Invalid(() => login.VerifyDriveGrantAsync(CloudProviderKind.Quark, [], ["session=first; Domain=.quark.cn; Path=/; Secure"], token)) &&
            await Invalid(() => login.VerifyUcCookieAsync("session=fixture", token)),
            "An array in a refused Quark or UC response is never evidence of a login");
        route.Respond = _ => Message("""{"status":200,"data":{"list":[],"needAuth":true}}""");
        check(await Fails<CloudShareDecisionException>(() => login.VerifyUcCookieAsync("session=fixture", token)),
            "A nested UC permission refusal is distinct from an expired account");

        foreach (var response in new[] { -6, -7, 31045, 429 })
        {
            var before = route.Calls;
            route.Respond = _ => Message(JsonSerializer.Serialize(new { errno = response }));
            Task Read() => login.VerifyBaiduCookieAsync("BDUSS=fixture", token);
            var rejected = response is -6 or 31045 ? await Fails<CloudAuthenticationException>(Read) :
                await Fails<CloudShareDecisionException>(Read);
            check(rejected && route.Calls == before + 1,
                "Baidu authentication expiry, permission refusal and rate limits stop without a second quota request");
        }
        var start = route.Calls;
        route.Respond = _ => Message("""{"errno":"0","res":{"uname":"fixture"}}""");
        check(!await login.VerifyBaiduCookieAsync("NOT_BDUSS=fixture", token) &&
            await login.VerifyBaiduCookieAsync("BDUSS=fixture", token) && route.Calls == start + 1,
            "Baidu requires the exact credential name and accepts a confirmed string status");
        route.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("loginStatus", StringComparison.Ordinal)
            ? Message("{}", HttpStatusCode.NotFound) : Message("""{"errno":0}""");
        check(await login.VerifyBaiduCookieAsync("BDUSS=fixture", token) && route.Calls == start + 3,
            "Baidu can verify via the existing quota endpoint only when the status operation is unavailable or incomplete");

        foreach (var provider in new[] { CloudProviderKind.UC, CloudProviderKind.Quark })
        {
            using var drive = new QuarkCloudProvider(http, provider, _ => Task.FromResult("session=fixture"), database);
            route.Respond = _ => Message("{}", HttpStatusCode.Unauthorized);
            var share = provider == CloudProviderKind.Quark ? "https://pan.quark.cn/s/fixture" : "https://drive.uc.cn/s/fixture";
            check(await Fails<CloudAuthenticationException>(() => drive.VerifyCookieAsync(token)) &&
                await Fails<CloudShareDecisionException>(() => drive.GetShareAsync(share, token)),
                $"{provider} never requests a second account login for an anonymous share refusal");
            route.Respond = request => request.RequestUri!.Query.Contains("_page=2", StringComparison.Ordinal)
                ? Message("""{"code":0,"data":{"list":[{"fid":"picked","pdir_fid":"0","file_name":"流光影院","dir":true}]},"has_more":false}""")
                : Message("""{"code":0,"data":{"list":[{"fid":"other","file_name":"other.mp4"}]},"has_more":true}""");
            check(await drive.FindSaveFolderAsync("session=fixture", token) == "picked",
                $"{provider} transfer folder discovery continues after a short page");
            route.Respond = _ => Message("""{"code":0,"data":{"list":[{"fid":"repeat","file_name":"流光影院","dir":true}]},"has_more":true}""");
            check(await Fails<CloudShareDecisionException>(() => drive.FindSaveFolderAsync("session=fixture", token)),
                $"{provider} rejects a repeating save target before any create or transfer");
            var sawLocal = false;
            route.Respond = request =>
            {
                var api = request.RequestUri!;
                if (api.AbsolutePath == "/1/clouddrive/file/download")
                {
                    var domain = provider == CloudProviderKind.UC ? "cdn.uc.cn" : "drive.quark.cn";
                    return Message(JsonSerializer.Serialize(new { status = 200, code = 0,
                        data = new[] { new { fid = "file", status = 1, download_url = $"https://{domain}/sample.srt" } } }));
                }
                var header = request.Headers.GetValues("Cookie").Single();
                sawLocal |= header.Contains("apiOnly=value", StringComparison.Ordinal);
                var valid = Message("""{"code":0,"data":{"list":[]}}""");
                valid.Headers.TryAddWithoutValidation("Set-Cookie", "apiOnly=value; Path=/1/clouddrive/file; Secure");
                return valid;
            };
            var key = provider == CloudProviderKind.UC ? "cloud.ucCookie" : "cloud.quarkCookie";
            var previous = await database.GetSettingAsync(key, token);
            await drive.VerifyCookieAsync(token);
            await drive.VerifyCookieAsync(token);
            var media = await drive.PlayAsync(new CloudFile(provider, "drive", "file", "", "sample.srt", 30), "原画", token);
            check(sawLocal && media.Headers["Cookie"] == "session=fixture" && previous == await database.GetSettingAsync(key, token),
                $"{provider} keeps a directory cookie usable on its authorized path without leaking it to media or persistent account state");
        }
    }

    private static async Task CheckAliAsync(Action<bool, string> check, CancellationToken token)
    {
        static bool Rejects(Action operation)
        {
            try { operation(); }
            catch (Exception error) when (error is InvalidDataException or CloudAuthenticationException) { return true; }
            return false;
        }
        const string resource = """{"owner":"owner","owner_type":"user","drive_type":"normal","category":"resource","drive_id":"bb"}""";
        const string backup = """{"owner":"owner","ownerType":"user","driveType":"normal","category":"backup","driveId":"aa","status":"enabled"}""";
        static JsonElement Roles(params string[] values) => Document("{\"items\":[" + string.Join(',', values) + "]}");
        var spaces = Roles(backup, resource, resource.Replace(":\"owner\"", ":\"other\"").Replace("bb", "cc"),
            resource.Replace("normal", "team"), resource.Replace("user", "group"));
        check(AliCloudProvider.PersonalDrives(spaces, "owner", "", "") == ("bb", "aa") &&
            AliCloudProvider.PersonalDrives(spaces, "unrelated", "", "") == ("", "") &&
            AliCloudProvider.PersonalDrives(Document("""{"items":[],"next_marker":"more"}"""), "owner", "known", "") == ("known", ""),
            "Ali personal discovery accepts only normal same-owner resource and backup roles on a complete page");
        check(Rejects(() => AliCloudProvider.PersonalDrives(Roles(resource, resource.Replace("bb", "cc")), "owner", "", "")) &&
            Rejects(() => AliCloudProvider.PersonalDrives(Roles(resource, backup.Replace("aa", "bb")), "owner", "", "")) &&
            Rejects(() => AliCloudProvider.PersonalDrives(spaces, "owner", "stale", "")) &&
            Rejects(() => AliCloudProvider.PersonalDrives(Document("""{"code":403,"items":[]}"""), "owner", "", "")),
            "Ali ambiguous secondary roles and rejected pages cannot override the primary grant");
        using (var discovery = new Transport
        {
            Information = """{"default_drive_id":"aa","user_id":"owner"}""",
            Personal = spaces.GetRawText()
        })
        using (var client = new CloudHttpClient(discovery, allowAutoRedirect: true))
        using (var cloud = new AliCloudProvider(client, _ => Task.FromResult("fixture")))
        {
            var roots = await cloud.ListFolderAsync("root", "/", 1, token);
            var second = await cloud.ListFolderAsync("root", "/", 1, token);
            check(roots.Items.Select(item => item.Token).SequenceEqual(new[] { "bb", "aa" }) &&
                second.Items.Count == 2 && discovery.DriveReads == 1 && discovery.Reads.IsEmpty,
                "Ali backup-only profile discovers personal resources once without reading any file");
        }
        var grantText = """{"data":{"pdsLoginResult":{"refreshToken":"fixture","userId":"owner"}}}""";
        var grant = CloudLoginService.ReadAliGrant(Convert.ToBase64String(Encoding.UTF8.GetBytes(grantText)));
        var login = AliOAuth.Read(Document("""{"code":0,"data":{"accessToken":"session","refreshToken":"next","expiresIn":45,"user_id":"owner","resourceDriveId":11}}"""), "old", false);
        var identity = AliCloudProvider.DriveInfo(login, grant);
        var active = Document("""{"status":"enabled","access_token":"session","user_id":"owner","default_drive_id":"aa","expires_in":20}""");
        var renewed = AliOAuth.Read(active, "old", false);
        check(renewed.ExpiresIn == 20 && AliCloudProvider.DriveInfo(renewed, active).DefaultDrive == "aa" &&
            Rejects(() => AliReply.Layers(active)) && Rejects(() => AliReply.Share(active, "share")) &&
            Rejects(() => AliOAuth.Read(Document("""{"status":"disabled","accessToken":"A"}"""), "old", false)) &&
            Rejects(() => AliOAuth.Read(Document("""{"status":"enabled","code":403,"accessToken":"A"}"""), "old", false)) &&
            Rejects(() => AliOAuth.Read(Document("""{"status":"enabled","data":{"need_auth":true,"accessToken":"A"}}"""), "old", false)),
            "Ali enabled is a token and profile status only, never a file status or authorization override");
        check(identity.ResourceDrive == "11" && identity.UserId == "owner" && login.RefreshToken == "next" &&
            !login.ToString().Contains("session", StringComparison.Ordinal) &&
            AliCloudProvider.CacheSeconds(login.ExpiresIn) is > 0 and < 45 &&
            AliCloudProvider.CacheSeconds(1) == 1 && AliCloudProvider.CacheSeconds(7200) < 7200,
            "Ali QR and token aliases bind to one owner, redact credentials and never extend a short token lifetime");
        check(Rejects(() => CloudLoginService.ReadAliGrant("""{"pds_login_result":{},"data":{"pdsLoginResult":{}}}""")) &&
            Rejects(() => AliOAuth.Read(Document("""{"access_token":"A","data":{"accessToken":"B"}}"""), "old", false)) &&
            Rejects(() => AliOAuth.Read(Document("""{"accessToken":"A","refresh_token":"x","refreshToken":"y"}"""), "old", false)) &&
            Rejects(() => AliOAuth.Read(Document("""{"accessToken":"A","expiresIn":0}"""), "old", false)) &&
            Rejects(() => AliOAuth.Read(Document("""{"accessToken":"A","data":{"success":false}}"""), "old", false)) &&
            Rejects(() => AliCloudProvider.DriveInfo(login, Document("""{"user_id":"different"}"""))),
            "Ali conflicting, denied or expired grants stop before account replacement");

        var fixture = new Transport
        {
            Resource = "b", Backup = "",
            Authentication = """{"data":{"accessToken":"session","expiresIn":7200,"resourceDriveId":"b"}}""",
            Information = """{"default_drive_id":"a"}"""
        };
        using var http = new CloudHttpClient(fixture, allowAutoRedirect: false);
        using var provider = new AliCloudProvider(http, _ => Task.FromResult("fixture"));
        var verified = await provider.VerifyCredentialAsync("fixture", token);
        var rechecked = await provider.VerifyCredentialAsync("fixture", token);
        var root = await provider.ListFolderAsync("", "/", 1, token);
        check(verified && rechecked && fixture.TokenReads == 1 &&
            root.Items.Select(row => row.Name).SequenceEqual(new[] { "资源库", "默认盘" }) &&
            root.Items.Select(row => row.Token).SequenceEqual(new[] { "b", "a" }),
            "An active Ali grant survives verification and first directory read without rotation or a fabricated backup");
        fixture.Authentication = """{"access_token":"fixture","expires_in":7200}""";
        fixture.Information = null;
        var space = root.Items.First();
        fixture.Respond = (_, _, _) => Task.FromResult("""{"code":0,"data":{"driveId":"b","items":[{"fileId":"child","fileName":"folder","parentFileId":"root","fileType":"folder"}]}}""");
        var folder = (await provider.ListFolderAsync(space.Id, space.Path, 1, token)).Items.Single();
        fixture.Respond = (_, _, _) => Task.FromResult("""{"data":{"parentFileId":"child","items":[{"driveId":"b","fileId":"file","fileName":"sample.mp4","parentFileId":"child","fileType":"file"}]}}""");
        var child = (await provider.ListFolderAsync(folder.Id, folder.Path, 1, token)).Items.Single();
        check(folder.IsFolder && child.Token == "b" && child.Id == "file" && child.ParentId == "child" &&
            await Invalid(() => provider.ListFolderAsync("child", folder.Path, 1, token)) &&
            fixture.Reads.All(row => row.Drive == "b"),
            "Aliases in nested Ali folder responses keep the selected space and exact parent");
        foreach (var invalid in new[]
        {
            """{"driveId":"a","data":{"items":[]}}""", """{"data":{"items":[],"parentFileId":"elsewhere"}}""",
            """{"items":[{"file_id":"id","fileId":"different","name":"x"}]}""",
            """{"items":[{"fileId":"id","name":"x","parent_file_id":"outside"}]}""",
            """{"next_marker":"one","data":{"items":[],"nextMarker":"two"}}""",
            """{"items":[],"has_more":true}""", """{"items":[],"hasMore":false,"nextMarker":"two"}""",
            """{"data":{"items":[],"success":false}}"""
        })
        {
            fixture.Respond = (_, _, _) => Task.FromResult(invalid);
            check(await Invalid(() => provider.ListFolderAsync(folder.Id, folder.Path, 1, token)),
                "Ali directory rejects an ambiguous identity, missing cursor or an explicit refusal");
        }
        fixture.Respond = (drive, marker, _) => Task.FromResult(marker.Length == 0 ? Batch(drive, "one", "two") :
            """{"data":{"items":[{"fileId":"save","fileType":"folder","name":"流光影院","parentFileId":"root"}]}}""");
        check(await provider.FindSaveFolderAsync("b", token) == "save",
            "Ali locates a unique save folder beyond the first root page");
        fixture.Respond = (_, marker, _) => Task.FromResult(marker.Length == 0
            ? """{"items":[{"fileId":"save","type":"folder","name":"流光影院"}],"nextMarker":"two"}"""
            : """{"items":[{"fileId":"again","type":"folder","name":"流光影院"}]}""");
        check(await Invalid(() => provider.FindSaveFolderAsync("b", token)),
            "Ali transfer target proof stops on duplicate folder names on different pages");
        check(AliCloudProvider.ExtractCopiedFileId(Document("""{"responses":[{"id":"0","status":201,"body":{"drive_id":"b","parentFileId":"save","file_id":"new"}}]}"""), "b", "save") == "new" &&
            AliCloudProvider.ExtractCopiedFileId(Document("""{"data":{"fileId":"new","toDriveId":"b","toParentFileId":"save"}}"""), "b", "save") == "new" &&
            Rejects(() => AliCloudProvider.ExtractCopiedFileId(Document("""{"drive_id":"a","file_id":"new"}"""), "b", "save")) &&
            Rejects(() => AliCloudProvider.ExtractCopiedFileId(Document("""{"fileId":"new","toParentFileId":"other"}"""), "b", "save")) &&
            Rejects(() => AliCloudProvider.ExtractCopiedFileId(Document("""{"responses":[{"body":{"file_id":"new"}}]}"""), "b", "save")) &&
            Rejects(() => AliCloudProvider.ExtractCopiedFileId(Document("""{"responses":[{"status":403,"body":{"file_id":"new"}}]}"""), "b", "save")),
            "Only one successful Ali copy response with a consistent destination may be recorded");
        await CheckAliPlaybackAsync(provider, fixture, check, token);
    }

    private static async Task CheckAliPlaybackAsync(AliCloudProvider provider, Transport fixture,
        Action<bool, string> check, CancellationToken token)
    {
        const string address = """{"code":0,"data":{"driveId":"b","fileInfo":{"file_id":"file"},"downloadUrl":"https://cdn.example.invalid/original.mp4"}}""";
        var file = new CloudFile(CloudProviderKind.Ali, "drive", "file", "b", "sample.mp4", 100);
        fixture.Media = _ => (HttpStatusCode.OK, address);
        check(await Invalid(() => provider.PlayAsync(file with { FileToken = "" }, "自动", token)) &&
            await Invalid(() => provider.PlayAsync(file with { FileToken = "unknown" }, "自动", token)) &&
            await Invalid(() => provider.PlayAsync(file with { FileId = "root" }, "自动", token)) && fixture.Playback.IsEmpty,
            "An unbound multi-space Ali file or an unknown space is rejected before a media request");
        var original = await provider.PlayAsync(file, "原画", token);
        check(original.Url == "https://cdn.example.invalid/original.mp4" &&
            original.ResolvedQuality is { IsOriginal: true } && !original.Headers.ContainsKey("Authorization") &&
            !original.Headers.ContainsKey("Cookie") && fixture.Playback.Single() == ("get_download_url", "b", "file"),
            "Ali original addresses stay bound to the chosen drive and do not inherit API credentials");
        foreach (var invalid in new[]
        {
            """{"data":{"fileInfo":{"drive_id":"a"},"downloadUrl":"https://cdn.example.invalid/base.mp4"}}""",
            """{"data":{"file_id":"other","url":"https://cdn.example.invalid/base.mp4"}}""",
            """{"data":{"need_pay":true,"url":""}}""", """{"success":false,"url":""}""", """{}""",
            """{"url":"https://cdn.example.invalid/a.mp4","download_url":"https://cdn.example.invalid/b.mp4"}""",
            """{"url":"https://127.0.0.1/private.mp4"}"""
        })
        {
            fixture.Playback.Clear();
            fixture.Media = _ => (HttpStatusCode.OK, invalid);
            check(await Rejected(() => provider.PlayAsync(file, "自动", token)) && fixture.Playback.Count == 1,
                "An invalid or refused Ali original never falls through to a preview");
        }
        fixture.Media = action => (HttpStatusCode.OK, action switch
        {
            "get_download_url" => """{"code":0,"file_id":"file","url":""}""",
            "get_audio_play_info" => """{"audioPlayInfo":{"templateList":[{"status":"success","url":"https://cdn.example.invalid/audio.m4a"}]}}""",
            _ => """{"data":{"videoPreviewPlayInfo":{"driveId":"b","liveTranscodingTaskList":[{"templateId":"LD","status":"finished","url":"https://cdn.example.invalid/low.m3u8"},{"templateId":"HD","status":"finished","url":"https://cdn.example.invalid/high.m3u8"},{"templateId":"FHD","status":"queued","url":"https://cdn.example.invalid/unready.m3u8"}]}}}"""
        });
        fixture.Playback.Clear();
        check(await Invalid(() => provider.PlayAsync(file, "原画", token)) &&
            await Invalid(() => provider.PlayAsync(file with { Name = "sample.srt" }, "自动", token)) &&
            fixture.Playback.All(row => row.Action == "get_download_url"),
            "Ali subtitles and explicit original requests never use an automatic preview");
        fixture.Playback.Clear();
        var video = await provider.PlayAsync(file, "自动", token);
        var audio = await provider.PlayAsync(file with { Name = "sample.flac" }, "自动", token);
        check(video.Url == "https://cdn.example.invalid/high.m3u8" && video.Notice is { Length: > 0 } &&
            audio.Url == "https://cdn.example.invalid/audio.m4a" && fixture.Playback.Count == 4 &&
            fixture.Playback.All(row => row.Drive == "b" && row.File == "file"),
            "Only a successful empty original enables the matching ready Ali video or audio preview");
        fixture.Media = action => (HttpStatusCode.OK, action == "get_download_url" ? """{"success":true}""" :
            """{"video_preview_play_info":{"live_transcoding_task_list":[{"status":"finished","driveId":"a","url":"https://cdn.example.invalid/mismatch.m3u8"}]}}""");
        check(await Invalid(() => provider.PlayAsync(file, "自动", token)),
            "Ali preview tasks attributed to another space cannot supply a playback address");

        fixture.Playback.Clear();
        var reads = fixture.TokenReads;
        fixture.Media = _ => fixture.Playback.Count == 1 ? (HttpStatusCode.Unauthorized, "{}") : (HttpStatusCode.OK, address);
        var renewed = await provider.PlayAsync(file, "原画", token);
        check(renewed.Url == original.Url && fixture.TokenReads == reads + 1 && fixture.Playback.Count == 2 &&
            fixture.Playback.All(row => row.Drive == "b" && row.File == "file"),
            "A read-only Ali 401 refresh retries the original file once with unchanged account scope");
        fixture.Playback.Clear();
        fixture.Resource = "a";
        check(await Rejected(() => provider.PlayAsync(file, "原画", token)) && fixture.Playback.Count == 1,
            "An Ali 401 that removes the selected space cannot retry the id against the default space");
        fixture.Playback.Clear();
        fixture.Primary = "new";
        fixture.Resource = "new";
        check(await Rejected(() => provider.PlayAsync(file with { FileToken = "a" }, "原画", token)) && fixture.Playback.Count == 1,
            "An Ali refresh without a common owner or space cannot silently adopt another account");
        provider.InvalidateAccountCache();
        fixture.Playback.Clear();
        fixture.Media = _ =>
        {
            provider.InvalidateAccountCache();
            return (HttpStatusCode.OK, """{"url":"https://cdn.example.invalid/stale.mp4"}""");
        };
        check(await Rejected(() => provider.PlayAsync(file with { FileToken = "" }, "原画", token)) &&
            fixture.Playback.Single().Drive == "new",
            "A late Ali address is discarded after logout even if the single-space request succeeded");
    }

    private sealed class BaiduProof : HttpMessageHandler
    {
        internal string Scenario = "duplicate";
        internal int Transfers, Reads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var url = request.RequestUri!;
            var second = url.Query.Contains("page=2", StringComparison.Ordinal);
            if (url.Host != "pan.baidu.com") throw new InvalidOperationException("Unexpected fixture host.");
            string payload;
            if (url.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal))
                payload = """{"share_uk":1,"shareid":2,"bdstoken":"fixture"}""";
            else if (url.AbsolutePath == "/share/list")
                payload = second
                    ? """{"errno":0,"has_more":0,"list":[{"fs_id":4,"server_filename":"sample.mp4","size":120,"isdir":0}]}"""
                    : """{"errno":0,"has_more":1,"list":[{"fs_id":3,"server_filename":"readme.txt","size":10,"isdir":0}]}""";
            else if (url.AbsolutePath == "/api/create") payload = """{"errno":-8}""";
            else if (url.AbsolutePath == "/api/list")
            {
                Reads++;
                payload = Scenario switch
                {
                    "conflict" => """{"errno":0,"total":4,"has_more":false,"list":[{"fs_id":3,"server_filename":"another.mp4","isdir":0}]}""",
                    "empty" => """{"errno":0,"list":[],"has_more":true}""",
                    "bad" => """{"errno":0,"list":[{}]}""",
                    "duplicate" when second => """{"errno":0,"list":[{"fs_id":5,"server_filename":"SAMPLE.mp4","size":120,"isdir":0}]}""",
                    _ => """{"errno":0,"list":[{"fs_id":3,"server_filename":"another.mp4","isdir":0}],"has_more":true}"""
                };
            }
            else if (url.AbsolutePath == "/share/transfer")
            {
                Transfers++;
                throw new InvalidOperationException("An unverified directory must not permit a transfer.");
            }
            else throw new InvalidOperationException("Unexpected fixture endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    internal static async Task RunAsync(DatabaseService database, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var fixture = new Transport();
        using var http = new CloudHttpClient(fixture, allowAutoRedirect: false);
        static Task<string> Credential(CancellationToken _) => Task.FromResult("session=fixture");
        using var provider = new AliCloudProvider(http, Credential);

        var root = await provider.ListFolderAsync("root", "/", 1, token);
        check(root.Items.Select(item => item.Token).SequenceEqual(new[] { "a", "b" }) &&
            root.Items.All(item => item.IsFolder) && !root.HasMore && fixture.Reads.IsEmpty,
            "Ali root lists only distinct authorized spaces and never reads a private child implicitly");
        var backup = await provider.ListFolderAsync(root.Items[1].Id, root.Items[1].Path, 1, token);
        check(backup.Items.Single().Token == "b" &&
            await Invalid(() => provider.ListFolderAsync("__drive__:unlisted:root", "/", 1, token)),
            "Ali virtual folder keeps its drive and rejects an unlisted space");
        fixture.Reads.Clear();
        fixture.Respond = (drive, marker, _) => Task.FromResult((drive, marker) switch
        {
            ("a", "") => Batch("a", "same"),
            ("b", "") => Batch("b", "same", "b2"),
            ("b", "b2") => Batch("b", "second", "b3"),
            ("b", "b3") => Batch("b", "last"),
            _ => "{}"
        });
        var one = await provider.SearchFolderAsync("movie", 1, token);
        var two = await provider.SearchFolderAsync("movie", 2, token);
        var three = await provider.SearchFolderAsync("movie", 3, token);
        check(one.HasMore && two.HasMore && !three.HasMore && one.Items.Count == 2 &&
            one.Items.Select(item => item.Token).Distinct().Count() == 2 && one.Items.Select(item => item.Id).Distinct().Count() == 1 &&
            two.Items.Single().Id == "second" && three.Items.Single().Id == "last" &&
            fixture.Reads.Count == 4 && fixture.Reads.Count(x => x.Drive == "a") == 1,
            "Ali backup pages continue after the resource drive ends and same identifiers in distinct spaces survive");
        check(await Invalid(() => provider.SearchFolderAsync("movie", 4, token)) &&
            await Invalid(() => provider.SearchFolderAsync("other", 2, token)) && fixture.Reads.Count == 4,
            "Missing, end-of-list and unrelated Ali cursors cannot replay the first page");

        fixture.Reads.Clear();
        fixture.Respond = (drive, marker, _) => Task.FromResult(marker.Length == 0
            ? Batch(drive, "start", drive + "-continue")
            : marker == drive + "-continue" ? Batch(drive, "end-" + drive) : "{}");
        one = await provider.SearchFolderAsync("both", 1, token);
        two = await provider.SearchFolderAsync("both", 2, token);
        check(one.HasMore && !two.HasMore && two.Items.Select(item => item.Id).SequenceEqual(new[] { "end-a", "end-b" }) &&
            fixture.Reads.Count == 4, "Ali simultaneous pagination never reuses the other drive's cursor");

        var failOnce = 1;
        fixture.Respond = (drive, marker, _) => Task.FromResult(marker.Length == 0 ? Batch(drive, "one", "two")
            : drive == "b" && Interlocked.Exchange(ref failOnce, 0) == 1 ? "{}"
            : Batch(drive, "valid", marker == "two" ? "three" : ""));
        await provider.SearchFolderAsync("atomic", 1, token);
        var failed = await Invalid(() => provider.SearchFolderAsync("atomic", 2, token));
        var noPartialPage = await Invalid(() => provider.SearchFolderAsync("atomic", 3, token));
        var retry = await provider.SearchFolderAsync("atomic", 2, token);
        check(failed && noPartialPage && retry.Items.Count == 2 && retry.HasMore,
            "A failed space does not commit half a cursor set and a retry reuses both original positions");

        fixture.Respond = (drive, marker, _) => Task.FromResult(marker.Length == 0 ? Batch(drive, "", "empty", empty: true)
            : Batch(drive, "visible"));
        var visible = await provider.SearchFolderAsync("empty", 1, token);
        check(visible.Items.Count == 2 && !visible.HasMore,
            "A bounded advancing empty batch reaches visible rows without forcing an empty UI page");
        fixture.Respond = (drive, marker, _) => Task.FromResult(Batch(drive, "same", "loop"));
        await provider.SearchFolderAsync("loop", 1, token);
        check(await Invalid(() => provider.SearchFolderAsync("loop", 2, token)),
            "An Ali marker cycle stops before a repeated page can be published");
        fixture.Respond = (drive, marker, _) => Task.FromResult(Batch("wrong", "other"));
        check(await Invalid(() => provider.SearchFolderAsync("crossed", 1, token)),
            "An Ali directory row from a different drive cannot acquire the selected drive identity");

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = 1;
        fixture.Respond = async (drive, marker, ct) =>
        {
            if (drive == "a" && Interlocked.Exchange(ref slow, 0) == 1)
            {
                entered.TrySetResult(true);
                await resume.Task.WaitAsync(ct);
                return Batch(drive, "stale", "stale");
            }
            return marker.Length == 0 ? Batch(drive, "fresh", "next") : Batch(drive, marker);
        };
        var old = provider.SearchFolderAsync("race", 1, token);
        await entered.Task.WaitAsync(token);
        try { await provider.SearchFolderAsync("race", 1, token); }
        finally { resume.TrySetResult(true); }
        var rejected = await Invalid(() => old);
        two = await provider.SearchFolderAsync("race", 2, token);
        check(rejected && two.Items.All(item => item.Id == "next"),
            "An older Ali page cannot overwrite the refreshed query's cursors");
        provider.InvalidateAccountCache();
        fixture.Primary = "a";
        fixture.Resource = "a";
        fixture.Backup = "a";
        check(await Invalid(() => provider.SearchFolderAsync("race", 2, token)) &&
            (await provider.SearchFolderAsync("single", 1, token)).Items.Count == 1,
            "Account invalidation drops prior Ali cursors and deduplicates aliases for the same drive");

        provider.InvalidateAccountCache();
        fixture.Information = """{"default_drive_id":10,"data":{"defaultDriveId":"10","resourceDriveId":"11","backupDriveId":12}}""";
        var nested = await provider.ListFolderAsync("root", "/", 1, token);
        check(nested.Items.Select(item => item.Token).SequenceEqual(new[] { "11", "12", "10" }),
            "Ali drive information handles nested official aliases, numeric ids and a distinct default space");
        foreach (var conflicting in new[]
        {
            """{"default_drive_id":"a","data":{"defaultDriveId":"b"}}""",
            """{"data":{"resource_drive_id":"a","resource_drive_id":"b"}}""",
            """{"user_id":"one","data":{"userId":"other","defaultDriveId":"a"}}""",
            """{"code":"Denied","data":{"defaultDriveId":"a"}}""",
            """{"data":{"backupDriveId":["a"],"defaultDriveId":"a"}}"""
        })
        {
            provider.InvalidateAccountCache();
            fixture.Information = conflicting;
            var before = fixture.AccountReads;
            var denied = false;
            try { await provider.ListFolderAsync("root", "/", 1, token); }
            catch (CloudAuthenticationException) { denied = true; }
            check(denied && fixture.AccountReads == before + 1,
                "Conflicting or rejected Ali account information stops before fallback and before a directory request");
        }
        var hint = new AliOAuthToken("fixture", "", 7200, true, DefaultDriveId: "one", UserId: "owner");
        using var mismatch = JsonDocument.Parse("""{"data":{"userId":"other","defaultDriveId":"one"}}""");
        var stoppedOwner = false;
        try { _ = AliCloudProvider.DriveInfo(hint, mismatch.RootElement); }
        catch (CloudAuthenticationException) { stoppedOwner = true; }
        check(stoppedOwner, "Ali identity returned by drive information cannot replace the login identity");
        await CheckAliAsync(check, token);
        await CheckAliShareAsync(check, token);
        await CheckAccountsAsync(database, check, token);

        using var baidu = new BaiduCloudProvider(http, Credential, database);
        using var quark = new QuarkCloudProvider(http, CloudProviderKind.Quark, Credential, database);
        using var uc = new QuarkCloudProvider(http, CloudProviderKind.UC, Credential, database);
        foreach (var drive in new ICloudDriveProvider[] { baidu, quark, uc })
        {
            var rootPage = await drive.ListFolderAsync("root", "/", 1, token);
            var search = await drive.SearchFolderAsync("media", 1, token);
            var last = await drive.SearchFolderAsync("media", 2, token);
            check(rootPage.HasMore && search.HasMore && !last.HasMore && last.Items.Count == 1,
                $"{drive.Kind} honors short pages and top-level provider metadata for directory and search");
        }
        using var stop = JsonDocument.Parse("""{"has_more":false,"metadata":{"_total":999}}""");
        using var unknown = JsonDocument.Parse("""{"data":{"metadata":{"_total":0}}}""");
        check(!CloudDirectoryPaging.HasMore(stop.RootElement, 1, 100) &&
            CloudDirectoryPaging.HasMore(unknown.RootElement, 1, 100) &&
            !CloudDirectoryPaging.HasMore(unknown.RootElement, 1, 0) &&
            !CloudDirectoryPaging.HasMore(unknown.RootElement, 10_000, 100),
            "Numeric paging honors a terminal flag, unknown totals and the empty or maximum page boundary");

        var proof = new BaiduProof();
        using var proofHttp = new CloudHttpClient(proof, allowAutoRedirect: false);
        using var personal = new BaiduCloudProvider(proofHttp, Credential, database);
        personal.ShareActions.Prompt = (_, _) => Task.FromResult(0);
        var share = await personal.GetShareAsync("https://pan.baidu.com/s/1" + Guid.NewGuid().ToString("N"), token);
        var selected = share.Files.Single();
        check(selected.FileId == "4", "Baidu honors an explicit short share page and exposes the selected media on page two");
        foreach (var scenario in new[] { "duplicate", "repeated", "conflict", "empty", "bad" })
        {
            proof.Scenario = scenario;
            proof.Reads = 0;
            var stopped = false;
            try { await personal.PlayAsync(selected, "原画", token); }
            catch (CloudShareDecisionException) { stopped = true; }
            check(stopped && proof.Reads == (scenario is "duplicate" or "repeated" ? 2 : 1) && proof.Transfers == 0,
                $"Baidu pre-transfer directory proof stops before a write on {scenario} pages");
        }
    }
}
