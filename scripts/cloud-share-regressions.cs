using System;
using System.Collections.Generic;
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
using TV.Services.Link;
using TV.Services.Persistence;
using TV.Services.Vod.Native;

internal static class CloudShareRegressions
{
    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<bool> Rejected(Func<Task> action)
    {
        try { await action(); }
        catch (CloudShareDecisionException) { return true; }
        return false;
    }

    internal static async Task RunAsync(DatabaseService database, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        await CheckSelectionAsync(check, token);
        CheckAccountDisplay(check);
        CheckReplies(check);
        await CheckLifetimesAsync(database, check, token);
        await CheckCopyAsync(database, check, token);
    }

    private static async Task CheckSelectionAsync(Action<bool, string> check, CancellationToken token)
    {
        const string link = "https://pan.quark.cn/s/example?pwd=demo";
        var one = new CloudFile(CloudProviderKind.Quark, "example", "file1", "hidden", "first.mp4", 100, Passcode: "demo");
        var two = one with { FileId = "file2", Name = "second.mp4", Size = 200, ParentDirectoryId = "sub" };
        var share = new CloudShare { Provider = one.Provider, ShareId = one.ShareId, SourceUrl = link, Files = [one, two] };
        var actions = new CloudShareActions();
        check(await Rejected(() => actions.SelectAsync(share, link, token)),
            "A headless multi-file share never silently selects its first row");
        var calls = 0;
        actions.Prompt = (prompt, _) =>
        {
            calls++;
            check(prompt.Labels.Count == 2 && prompt.Labels[1].Contains("second.mp4", StringComparison.Ordinal) &&
                prompt.Labels.All(s => !s.Contains("hidden", StringComparison.Ordinal) && !s.Contains("demo", StringComparison.Ordinal)),
                "File selection presents labels only, without provider secrets");
            return Task.FromResult(1);
        };
        check(await actions.SelectAsync(share, link, token) == two && calls == 1, "An explicit second-file choice is preserved");
        check(await actions.SelectAsync(share, link + "&fid=file2&size=200&pdir_fid=sub", token) == two && calls == 1,
            "An exact single-file locator uses its matched official file");
        foreach (var tail in new[] { "&fid=absent", "&fid=file2&size=100", "&fid=file2&file_id=file1", "&fid=file2&pdir_fid=root" })
            check(await Rejected(() => actions.SelectAsync(share, link + tail, token)), "A conflicting file hint never falls through to a different file");
        actions.Prompt = (_, _) => Task.FromResult(-1);
        check(await Rejected(() => actions.SelectAsync(share, link, token)), "A cancelled file choice cannot become a playback attempt");
        share.Files.Add(two);
        check(await Rejected(() => actions.SelectAsync(share, link + "&fid=file2", token)), "Duplicate official file identities fail closed");
        var raw = """{"provider":"quark","shareId":"example","fid":"file2","size":"200","pdir_fid":"sub","share_fid_token":"ignored"}""";
        var reference = CloudEpisodeReference.Parse("quark@" + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)), "夸克");
        check(reference?.SelectionUrl == "https://pan.quark.cn/s/example?fid=file2&size=200&pdir_fid=sub" &&
            CloudEpisodeReference.Parse(raw, "UC") == null && CloudEpisodeReference.Parse(raw.Replace("size", "file_id"), "") == null,
            "Structured locators discard file tokens and reject conflicting platform or file metadata");
    }

    private static void CheckAccountDisplay(Action<bool, string> check)
    {
        var checks = new CloudAccountChecks();
        var saved = new CloudAccountInfo(CloudProviderKind.UC, CloudAccountState.Saved, "stored");
        var other = saved with { Provider = CloudProviderKind.Quark };
        var valid = saved with { State = CloudAccountState.LoggedIn, Status = "verified" };
        var expired = saved with { State = CloudAccountState.Expired, Status = "expired" };
        var pending = checks.Begin(saved.Provider, 1);
        check(ReferenceEquals(checks.Display(saved, 1), pending) &&
            checks.Complete(pending, valid, 1) && ReferenceEquals(checks.Display(saved, 1), valid) &&
            ReferenceEquals(checks.Display(other, 1), other),
            "A queued credential lookup preserves only the verified provider and account");
        var older = checks.Begin(saved.Provider, 1);
        var newer = checks.Begin(saved.Provider, 1);
        check(!checks.Complete(older, valid, 1) && checks.Complete(newer, expired, 1) &&
            ReferenceEquals(checks.Display(saved, 1), expired) && ReferenceEquals(checks.Display(saved, 2), saved),
            "A delayed verification cannot replace an expiry or survive an account change");
        var replaced = checks.Begin(saved.Provider, 2);
        check(!checks.Complete(replaced, valid, 3) && ReferenceEquals(checks.Display(saved, 3), saved),
            "Cancellation by a newer account cannot display failure or success on that account");
        var revoked = checks.Begin(saved.Provider, 3);
        var empty = saved with { State = CloudAccountState.NotLoggedIn, Status = "none" };
        check(ReferenceEquals(checks.Display(empty, 3), empty) && !checks.Complete(revoked, valid, 3) &&
            ReferenceEquals(checks.Display(saved, 3), saved), "Sign-out drops pending checks even before a revision changes");
        var again = checks.Begin(saved.Provider, 4);
        var another = checks.Begin(other.Provider, 4);
        check(!checks.Complete(another, valid, 4) && checks.Complete(again, valid, 4),
            "Verification results cannot cross providers");
        checks.ClearCompleted();
        check(ReferenceEquals(checks.Display(saved, 4), saved) && ReferenceEquals(checks.Display(other, 4), another),
            "Reopening settings forgets completed results without orphaning an active verification");
    }

    private static void CheckReplies(Action<bool, string> check)
    {
        check(AliCloudProvider.UnsupportedMutationRoute(new CloudHttpResult(HttpStatusCode.NotFound, default, [])) &&
            !AliCloudProvider.UnsupportedMutationRoute(new CloudHttpResult(HttpStatusCode.NotFound, Json("""{"code":"NotFound.File"}"""), [])) &&
            !AliCloudProvider.UnsupportedMutationRoute(new CloudHttpResult(HttpStatusCode.ServiceUnavailable, default, [])),
            "Only an unsupported empty Ali mutation route may choose another endpoint");
        foreach (var provider in new[] { CloudProviderKind.Quark, CloudProviderKind.UC })
        {
            var host = provider == CloudProviderKind.Quark ? "drive.quark.cn" : "drive.uc.cn";
            var expected = "https://" + host + "/test.mp4";
            var suffix = provider == CloudProviderKind.Quark ? "quark.cn" : "uc.cn";
            var api = new Uri($"https://pc-api.{suffix}/1/clouddrive/file/download");
            var target = new Uri(expected);
            var merged = CloudMediaCredentials.DownloadCookie(provider, api, target, "keep=one; ticket=old",
                [$"ticket=new; Domain=.{suffix}; Path=/; Secure", "other=bad; Domain=.invalid; Path=/",
                 "local=hidden; Path=/", $"wrong=hidden; Domain=.{suffix}; Path=/other", "bad\r\nname=value; Path=/"]);
            check(merged == "keep=one; ticket=new" &&
                CloudMediaCredentials.DownloadCookie(provider, api, new Uri("https://external.example.invalid/test.mp4"),
                    "ticket=old", ["ticket=new; Path=/"]) == "" &&
                CloudMediaCredentials.DownloadCookie(provider, api, new Uri("http://" + host + "/test.mp4"),
                    "ticket=old", ["ticket=new; Path=/"]) == "",
                "A signed download includes only scoped replacement cookies and cannot send credentials to another platform");
            var source = $$"""{"status":200,"code":0,"data":[{"fid":"owned","status":1,"download_url":"{{expected}}"}]}""";
            string Read(string body) => CloudPlayerReply.Download(provider, "owned", Json(body));
            check(Read(source) == expected && Read(source.Replace("\"status\":1", "\"status\":\"1\"")) == expected,
                "UC and Quark accept a successful matching download row with file status 1");
            foreach (var reject in new[]
            {
                source.Replace("\"owned\"", "\"other\""), source.Replace("\"fid\":\"owned\",", ""),
                source.Replace("200,", "1,"), source.Replace("\"code\":0", "\"code\":403"),
                source.Replace("\"status\":1", "\"status\":1,\"success\":false"),
                source.Replace("\"status\":1", "\"status\":1,\"needPay\":true"),
                source.Replace("\"status\":1", "\"status\":1,\"message\":\"扫码登录\""),
                source.Replace(host, "other.example.invalid"), source.Replace("https://", "http://"),
                source.Replace("}]}", "},{}]}")
            }) check(Read(reject).Length == 0, "File status 1 cannot override provider, authorization, transport, payment or identity checks");
        }
        check(CloudPlayerReply.Download(CloudProviderKind.Baidu, "2", Json("""{"errno":0,"list":[{"fs_id":1,"dlink":"https://cdn.example.invalid/a.mp4"}]}""")) == "" &&
            CloudPlayerReply.Download(CloudProviderKind.Baidu, "2", Json("""{"errno":0,"list":[{"fs_id":2,"dlink":"https://cdn.example.invalid/a.mp4"},{}]}""")) == "",
            "Baidu requires a single matching metadata row");
        check(CloudPlayerReply.Transcodes(CloudProviderKind.Ali, "item",
            Json("""{"video_preview_play_info":{"live_transcoding_task_list":[{"status":"finished","template_id":"HD","url":"https://cdn.example.invalid/a"},{"status":"queued","template_id":"FHD","url":"https://cdn.example.invalid/b"}]}}"""))
            .Single().Format.Height == 720, "Ali preview uses completed tasks only");
    }

    private static async Task CheckLifetimesAsync(DatabaseService database, Action<bool, string> check, CancellationToken token)
    {
        using var scope = new CloudAccountScope();
        var original = scope.Capture();
        var address = new Uri("https://drive.uc.cn/test.mp4?x=demo");
        var media = CloudMediaCredentials.Bind(new CloudPlayResult(address.AbsoluteUri,
            new Dictionary<string,string> { ["Cookie"] = "fixture", ["Authorization"] = "fixture", ["User-Agent"] = "test" }),
            CloudProviderKind.UC, original);
        check(media.Headers.ContainsKey("Cookie") && !media.Headers.ContainsKey("Authorization") &&
            !CloudMediaCredentials.ForTarget(media.Headers, address, new Uri("https://drive.uc.cn/test.mp4?x=other")).ContainsKey("Cookie") &&
            !CloudMediaCredentials.ForTarget(media.Headers, address, address, indirect: true).ContainsKey("Cookie"),
            "Signed media cookies are not forwarded to redirects, different queries or nested resources");
        using var proxy = new CloudMediaProxy();
        var privateAddress = new Uri(proxy.Register(media, CloudProviderKind.UC, 1, 2));
        var other = new Uri(proxy.Register(new CloudPlayResult("https://public.example.invalid/file.mp4", new Dictionary<string,string>()), null, 1, 2));
        await scope.ReplaceAsync(() =>
        {
            check(original.IsCancellationRequested, "Account cancellation precedes credential replacement");
            proxy.ReleaseProvider(CloudProviderKind.UC);
            return Task.CompletedTask;
        }, token);
        check(scope.Revision == 1 && !scope.Capture().IsCancellationRequested && !proxy.OwnsAddress(privateAddress) && proxy.OwnsAddress(other),
            "An account change revokes old private proxy sessions without stopping unrelated playback");
        var committed = false;
        check(await Rejected(() => scope.ReplaceAsync(() => { committed = true; return Task.CompletedTask; }, token, original)) &&
            !committed && scope.Revision == 1, "A delayed QR confirmation cannot replace a newer account under the write lock");
        var personal = new CloudPersonalFiles(database);
        var entry = new CloudDriveItem(CloudProviderKind.UC, "id", "parent", "test.mp4", "/test.mp4", 45, false);
        personal.Observe(entry.Provider, new CloudDriveListing([entry], false), scope.Capture());
        var locator = personal.Issue(entry);
        check(!LinkSyncPolicy.PortableId(locator) && !NativeVodProviderRouter.AllowsAutomaticTitleSearch("MDrive", null),
            "Personal files cannot join linked sync or automatic title search");
        await scope.ReplaceAsync(() => Task.CompletedTask, token);
        check(await Rejected(() => Task.FromResult(personal.Issue(entry))), "A stale directory row cannot authorize another account");
        var item = new VodItem { SiteKey = "MDrive", Id = locator, Name = entry.Name };
        var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = locator, SiteKey = item.SiteKey, VodId = item.Id, Item = item };
        var requested = 0;
        Task<CloudDriveListing> Search(string name, int page, CancellationToken ct)
        {
            requested++;
            return Task.FromResult(new CloudDriveListing([entry], false));
        }
        var restored = new CloudPersonalFiles(database);
        Task<CloudFile> Resume(SourceSite? site = null) => restored.ResolveAsync(request, site, locator, entry.Provider, entry.Id, Search, scope.Capture(), token);
        check(await Rejected(() => Resume()) && requested == 0, "A fabricated drive locator cannot trigger an account query");
        await database.SaveHistoryAsync(request, 20_000, 50_000, token);
        try
        {
            check(await Rejected(() => Resume(new SourceSite { Key = "MDrive", Api = "csp_Unknown", Type = 3 })) && requested == 0,
                "A repository cannot gain access by reusing a personal library key");
            check((await Resume()).FileId == entry.Id && requested == 1,
                "An existing personal history item resumes only after an exact official directory lookup");
            check(await Rejected(() => Task.FromResult(CloudPersonalFiles.UniqueEntry(
                new CloudDriveListing([entry, entry], false), entry.Provider, entry.Id, entry.Name, entry.Size, entry.ParentId, entry.Token))),
                "A duplicated personal file identity cannot be guessed from its filename");
        }
        finally
        {
            var saved = await database.GetVodHistoryAsync(item, token);
            if (saved != null) await database.DeleteHistoryAsync(saved.Id, token);
        }
    }

    private static async Task CheckCopyAsync(DatabaseService database, Action<bool, string> check, CancellationToken token)
    {
        var route = new CopyRoute();
        var before = await database.GetSettingAsync("cloud.quarkCookie", token);
        using var client = new CloudHttpClient(route, allowAutoRedirect: true);
        using var provider = new QuarkCloudProvider(client, CloudProviderKind.Quark, _ => Task.FromResult("__uid=fixture"), database);
        var file = new CloudFile(provider.Kind, Guid.NewGuid().ToString("N"), "selected", "fromListing", "sample.mp4", 500,
            ParentDirectoryId: "child");
        Task<CloudPlayResult> Play() => provider.PlayAsync(file, "原画", token);
        var prompts = 0;
        var approved = false;
        var uncertain = false;
        provider.ShareActions.Prompt = (prompt, _) =>
        {
            prompts++;
            uncertain = prompt.PreviousUncertain;
            return Task.FromResult(approved ? 0 : -1);
        };
        check(await Rejected(() => Play()) && route.Folders == 0 && route.Copies == 0 && prompts == 1,
            "Declining a transfer performs neither folder creation nor a copy");
        approved = true;
        check(await Rejected(() => provider.ShareActions.WithoutPromptAsync(Play)) && prompts == 1 && route.Copies == 0,
            "A background refresh cannot obtain permission for a new copy");
        check(await Rejected(() => Play()) && !uncertain && route.Copies == 1 && route.Redirects == 0,
            "An ambiguous transfer redirect is not replayed, even on the same origin");
        approved = false;
        check(await Rejected(() => Play()) && uncertain && route.Copies == 1,
            "An uncertain transfer is remembered and needs a fresh explicit choice");
        approved = true;
        route.Accept = true;
        var copies = await Task.WhenAll(Play(), Play());
        check(copies.All(media => media.Url == "https://drive.quark.cn/test.mp4" &&
                media.Headers["Cookie"] == "__uid=fixture; media=rotated") &&
            route.Copies == 2 && route.CorrectBody && prompts == 4, "Concurrent playback reuses one explicitly approved single-file receipt");
        var seen = prompts;
        provider.ClearSavedIds();
        var replay = await Play();
        check(route.Copies == 2 && prompts == seen && replay.Url == copies[0].Url, "A persisted receipt survives a memory-cache reset");
        check(!route.LeakedCookie && before == await database.GetSettingAsync("cloud.quarkCookie", token),
            "A Quark download cookie reaches the selected media only, never another API call or the account store");
        check(await Rejected(() => Task.FromResult(QuarkCloudProvider.SavedFileId(
            Json("""{"data":{"save_as":{"save_as_top_fids":["a","b"]}}}""")))), "A multi-file receipt cannot authorize playback");

        // Auto-transfer preference skips repeated popups and raises lightweight toast, while still prompting on uncertain state.
        var notices = new List<string>();
        provider.ShareActions.AutoTransferNotified = notices.Add;
        await database.SetSettingAsync(CloudShareActions.AutoTransferSettingKey, "true", token);
        try
        {
            var autoFile = new CloudFile(provider.Kind, Guid.NewGuid().ToString("N"), "selected", "fromListing", "auto-next.mkv", 2_223_648_825,
                ParentDirectoryId: "child");
            var promptsBeforeAuto = prompts;
            var autoMedia = await provider.PlayAsync(autoFile, "原画", token);
            check(autoMedia.Url == "https://drive.quark.cn/test.mp4" && prompts == promptsBeforeAuto &&
                  notices.Count == 1 && notices[0].Contains("auto-next.mkv", StringComparison.Ordinal),
                "Enabling cloud.autoTransfer skips the modal dialog and emits a lightweight toast notice");

            // Even with auto-transfer enabled, an uncertain prior transfer MUST still prompt explicitly.
            route.Accept = false;
            var uncertainFile = new CloudFile(provider.Kind, Guid.NewGuid().ToString("N"), "selected", "fromListing", "uncertain.mkv", 500,
                ParentDirectoryId: "child");
            check(await Rejected(() => provider.PlayAsync(uncertainFile, "原画", token)),
                "Failed transfer during auto-transfer records an uncertain outcome");
            approved = false;
            var promptsBeforeUncertain = prompts;
            check(await Rejected(() => provider.PlayAsync(uncertainFile, "原画", token)) &&
                  prompts == promptsBeforeUncertain + 1 && uncertain,
                "Auto-transfer still requires explicit manual confirmation when the previous transfer outcome was uncertain");
        }
        finally
        {
            await database.SetSettingAsync(CloudShareActions.AutoTransferSettingKey, "false", token);
            provider.ShareActions.AutoTransferNotified = null;
        }
    }

    private sealed class CopyRoute : HttpMessageHandler
    {
        internal int Folders, Copies, Redirects;
        internal bool Accept, CorrectBody, LeakedCookie;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            if (request.Headers.TryGetValues("Cookie", out var cookies) && cookies.Any(value => value.Contains("media=rotated", StringComparison.Ordinal)))
                LeakedCookie = true;
            static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (path.EndsWith("/share/sharepage/token", StringComparison.Ordinal))
                return Ok("""{"code":0,"data":{"stoken":"fixture"}}""");
            if (path.EndsWith("/file/sort", StringComparison.Ordinal))
            {
                Folders++;
                return Ok("""{"code":0,"data":{"list":[{"file_name":"流光影院","dir":true,"fid":"folder"}]}}""");
            }
            if (path.EndsWith("/share/sharepage/save", StringComparison.Ordinal))
            {
                Copies++;
                var body = Json(await request.Content!.ReadAsStringAsync(token));
                CorrectBody = body.GetProperty("fid_list").EnumerateArray().Single().GetString() == "selected" &&
                    body.GetProperty("fid_token_list").EnumerateArray().Single().GetString() == "fromListing" &&
                    body.GetProperty("pdir_fid").GetString() == "child" && body.GetProperty("to_pdir_fid").GetString() == "folder";
                if (Accept) return Ok("""{"code":0,"data":{"save_as":{"save_as_top_fids":["saved"]}}}""");
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("/unexpected", UriKind.Relative);
                return redirect;
            }
            if (path.EndsWith("/file/download", StringComparison.Ordinal))
            {
                var response = Ok("""{"code":0,"status":200,"data":[{"fid":"saved","status":1,"download_url":"https://drive.quark.cn/test.mp4"}]}""");
                response.Headers.TryAddWithoutValidation("Set-Cookie", "media=rotated; Domain=.quark.cn; Path=/; Secure");
                return response;
            }
            Redirects++;
            throw new InvalidOperationException("Unexpected fixture request.");
        }
    }
}
