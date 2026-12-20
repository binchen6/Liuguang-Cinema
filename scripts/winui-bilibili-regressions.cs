// This deterministic HTTP fixture is compiled only into instrumented QA builds.
// No network, real account or existing library data is used in these cases.
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TV.Controls;
using TV.Models;
using TV.Services.Http;
using TV.Services.Vod.Native;
using TV.ViewModels;
using TV.Views;

namespace TV.Services.Vod.Native
{
    // The instrumented build observes only the local decision on this synthetic site.
    // No credential or real account property is read or exported by this check.
    public sealed partial class BilibiliVodProvider
    {
        internal bool? FixturePageChoice(SourceSite site) =>
            WindowBilibiliFixture.IsEnabled && site.RepositoryUrl == "https://consent.example.invalid/fixture"
                ? Choice(site)?.Allow : throw new InvalidOperationException("unscoped permission check");
    }
}

namespace TV.ViewModels
{
    // Use an invalid personal-library request so both resolve attempts fail at
    // the local provenance check. No HTTP request, account or decoder is needed.
    public sealed partial class PlayerViewModel
    {
        internal async Task PrepareBilibiliRevokeFixtureAsync(SourceSite? page)
        {
            if (!WindowBilibiliFixture.IsEnabled || _request != null || _services.Player.CurrentRequest != null ||
                page != null && (page.RepositoryUrl != "https://consent.example.invalid/fixture" ||
                    _services.Bilibili.PageAccountChoice(page) != true))
                throw new InvalidOperationException("unscoped player permission check");
            var source = new PlaybackRequest
            {
                SiteKey = BilibiliVodProvider.LibraryKey, Kind = PlaybackKind.Vod, Url = "invalid-source",
                StartPositionMs = 67_000, TargetMaxBandwidthBps = 1_000_000, EpisodeIndex = 4
            };
            if (BilibiliVodProvider.ValidLibraryPlayback(source)) throw new InvalidOperationException("fixture would leave the local check");
            _request = source;
            var previous = _resolvedMedia = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "about:blank" };
            _lastConfirmedDurationMs = 120_000;
            _lastConfirmedPositionMs = 23_000;
            _seek.Reset(0, _lastConfirmedPositionMs, paused: true);
            WatchBilibiliPlayback(_services.BilibiliAccount.AccountRevision, page, startPaused: false);
            var intent = BilibiliReloadIntent(source, _bilibiliPlayback!);
            if (!intent.Paused || intent.Request is not { StartPositionMs: 23_000, EpisodeIndex: 4,
                    PreserveRequestedPosition: true, TargetMaxBandwidthBps: null, Url: "invalid-source" })
                throw new InvalidOperationException("the new account would lose pause, seek or episode selection");
            await ApplyQualityAsync(new QualityOption("测试", 720), refresh: true);
            if (BilibiliAccessChanged || !ReferenceEquals(previous, _resolvedMedia) || !ReferenceEquals(source, _request) ||
                !QualityMessage.Contains("无法核对 B 站播放来源", StringComparison.Ordinal))
                throw new InvalidOperationException("an ordinary failed quality switch lost the current stream");
            previous.HasFixedVideoTrack = true;
        }

        internal bool BilibiliRevokeFixtureStopped() => _resolvedMedia == null && _bilibiliPlayback == null &&
            _request is { StartPositionMs: 23_000, PreserveRequestedPosition: true, EpisodeIndex: 4, TargetMaxBandwidthBps: null } &&
            StatusMessage.Contains("无法核对 B 站播放来源", StringComparison.Ordinal);
    }
}

namespace TV
{

internal sealed class WindowBilibiliFixture : HttpMessageHandler
{
    internal static bool IsEnabled => Environment.GetEnvironmentVariable("TV_QA_SITE") == "DesktopLayout" &&
        Environment.GetEnvironmentVariable("TV_DATA_ROOT") is { Length: > 0 } root &&
        File.Exists(Path.Combine(root, "winui-qa.fixture"));
    internal static TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly string _candidate = Guid.NewGuid().ToString("N");
    private readonly string _csrf = Guid.NewGuid().ToString("N");
    internal static int Added, Reported;
    internal static bool RequireVerification;
    internal static bool BlockWrite;
    internal static int BlockedWrites;
    internal static bool UseCandidate;
    private int _poll;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (!IsEnabled || request.RequestUri is not { Scheme: "https", IsDefaultPort: true } url)
            throw new InvalidOperationException("unexpected account transport");
        var passport = url.IdnHost == "passport.bilibili.com";
        if (!passport && url.IdnHost != "api.bilibili.com") throw new InvalidOperationException("unexpected account host");
        var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join("", values) : "";
        if (request.Method == HttpMethod.Post)
        {
            if (passport || url.Query.Length != 0 || request.Content == null ||
                cookie != "SESSDATA=" + _session + "; bili_jct=" + _csrf)
                throw new InvalidOperationException("unexpected fixture write origin");
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content.ReadAsStringAsync(token));
            if (form.Count != 4 || form["csrf"] != _csrf) throw new InvalidOperationException("unexpected fixture form");
            if (BlockWrite && url.AbsolutePath == "/x/v3/fav/resource/deal" && form["add_media_ids"] == "12" &&
                form["type"] == "2" && form["rid"] == "100")
            {
                Interlocked.Increment(ref BlockedWrites);
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    RequestMessage = request,
                    Content = new StringContent("""{"code":-101,"data":{"v_voucher":"manual"}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.AbsolutePath == "/x/v3/fav/resource/deal" && form["add_media_ids"] == "12" &&
                form["type"] == "2" && form["rid"] == "100")
                Interlocked.Increment(ref Added);
            else if (url.AbsolutePath == "/x/v2/history/report" && form["aid"] == "100" &&
                form["cid"] == "201" && form["progress"] == "26")
                Interlocked.Increment(ref Reported);
            else throw new InvalidOperationException("unexpected fixture write target");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent("""{"code":0}""", Encoding.UTF8, "application/json")
            };
        }
        if (request.Method != HttpMethod.Get) throw new InvalidOperationException("unexpected fixture method");
        var expectedLogin = UseCandidate && url.AbsolutePath == "/x/web-interface/nav" ? _candidate : _session;
        if (cookie != (passport ? "" : "SESSDATA=" + expectedLogin)) throw new InvalidOperationException("wrong fixture session");
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var save = false;
        object data;
        switch (url.AbsolutePath)
        {
            case "/x/passport-login/web/qrcode/generate" when passport:
                data = new { qrcode_key = "fixture", url = "https://account.bilibili.com/fixture" };
                break;
            case "/x/passport-login/web/qrcode/poll" when passport && query["qrcode_key"] == "fixture":
                var status = Interlocked.Increment(ref _poll) switch { 1 => 86101, 2 => 86090, _ => 0 };
                data = new { code = status };
                save = status == 0;
                break;
            case "/x/web-interface/nav":
                if (RequireVerification)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request, Content = new StringContent("""{"code":-352}""", Encoding.UTF8, "application/json")
                    };
                data = new { isLogin = true, mid = 7, uname = "离线测试" };
                break;
            case "/x/v3/fav/folder/created/list-all" when query["up_mid"] == "7":
                data = new { list = new[]
                {
                    new { id = 12, title = "影像收藏", media_count = 3 },
                    new { id = 18, title = "一座城市的声音与色彩 · 试验收藏夹", media_count = 1 }
                } };
                break;
            case "/x/web-interface/history/cursor" when query["ps"] == "30":
                var start = query["max"] switch { null => 0, "30" => 30, "60" => 60, _ => throw new InvalidOperationException("cursor repeated") };
                data = new
                {
                    list = Enumerable.Range(start, 30).Select(i => new
                    {
                        title = "观看历史 " + (i + 1), view_at = 1700000000 - i, duration = 120, progress = 26,
                        history = new { business = "archive", oid = 100 + i, cid = 201 + i, part = "第 1 部分" }
                    }).ToArray(),
                    cursor = new { max = start + 30, view_at = 1700000000 - start - 30, business = "archive" },
                    has_more = start < 60
                };
                break;
            case "/x/v3/fav/resource/list" when query["order"] is "pubtime" or "mtime" && query["ps"] == "20":
                var second = query["media_id"] == "18";
                if (query["media_id"] is not ("12" or "18")) throw new InvalidOperationException("wrong folder");
                if (query["keyword"] == "过期请求")
                {
                    Waiting.TrySetResult();
                    // Deliberately complete a late response after cancellation.
                    await Resume.Task.WaitAsync(TimeSpan.FromSeconds(7), CancellationToken.None);
                    data = new { medias = new[] { Video(110, "过期结果") }, has_more = false };
                }
                else if (second)
                    data = new { medias = new[] { Video(102, "城市漫游") }, has_more = false };
                else if (query["pn"] == "1")
                    data = new { medias = new[] { Video(100, "森林的四季"), Video(120, "已失效视频") }, has_more = true };
                else
                    data = new { medias = new[] { Video(100, "森林的四季"), Video(101, "向海而行") }, has_more = false };
                break;
            case "/x/space/bangumi/follow/list" when query["vmid"] == "7" && query["ps"] == "30":
                var series = query["type"] == "2";
                if (query["follow_status"] != "3") throw new InvalidOperationException("wrong status");
                data = new
                {
                    list = Enumerable.Range(0, 9).Select(i => new
                    {
                        season_id = (series ? 400 : 300) + i,
                        title = (series ? "剧集" : "番剧") + "测试 " + (i + 1), follow_status = 3,
                        season_type_name = series ? "电视剧" : "番剧", new_ep = new { index_show = "全 12 集" }
                    }).ToArray(),
                    total = 9
                };
                break;
            default: throw new InvalidOperationException("unexpected account operation");
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }), Encoding.UTF8, "application/json")
        };
        if (save)
        {
            response.Headers.TryAddWithoutValidation("Set-Cookie", "SESSDATA=" + (UseCandidate ? _candidate : _session) +
                "; Domain=.bilibili.com; Path=/; Secure; HttpOnly");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "bili_jct=" + _csrf + "; Domain=.bilibili.com; Path=/; Secure");
        }
        return response;
    }

    private static object Video(long id, string title) => new
    {
        id, type = 2, title, duration = 1800, upper = new { name = "测试样本" }
    };
}

public sealed partial class MainWindow
{
    private async Task CheckBilibiliPageDialogAsync()
    {
        if (!WindowBilibiliFixture.IsEnabled || !ShellRoot.IsLoaded || ShellRoot.XamlRoot is not { } root)
            throw new InvalidOperationException("permission check requires an isolated window");
        var source = new SourceSite
        {
            Type = 1, Key = "choice", Name = "测试来源", Api = "https://consent.example.invalid/catalog",
            RepositoryUrl = "https://consent.example.invalid/fixture"
        };
        var provider = App.Services.Bilibili;
        static string Label(Button button) => button.Content switch
        {
            string text => text,
            TextBlock block => block.Text,
            _ => AutomationProperties.GetName(button)
        };
        Button[] Buttons() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
            .Where(p => p.IsOpen && p.Child != null)
            .SelectMany(p => LayoutElements(p.Child).Prepend(p.Child)).OfType<Button>()
            .Where(b => b is { IsLoaded: true, Visibility: Visibility.Visible, IsEnabled: true,
                IsHitTestVisible: true, ActualWidth: > 2, ActualHeight: > 2 }).ToArray();
        async Task Choose(string label, bool applied, bool? expected)
        {
            var active = true;
            var dialog = new SiteVerificationDialog(App.Services, provider.ChooseAccount(source), root);
            var show = dialog.ShowAsync(ShellRoot, () => active);
            try
            {
                var labels = new[] { "使用本机账号", "仅游客播放", "取消" };
                Button? target = null;
                for (var i = 0; i < 80 && !show.IsCompleted && !_closing; i++)
                {
                    await Task.Delay(60);
                    var buttons = Buttons();
                    if (!labels.All(text => buttons.Any(button => Label(button) == text))) continue;
                    target = buttons.First(button => Label(button) == label);
                    break;
                }
                if (target == null) throw new InvalidOperationException("missing Bilibili permission button " + label);
                await Task.Delay(120);
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(target) ?? new ButtonAutomationPeer(target);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                if (await show.WaitAsync(TimeSpan.FromSeconds(5)) != applied || dialog.Verified != applied ||
                    provider.FixturePageChoice(source) != expected)
                    throw new InvalidOperationException("Bilibili permission decision " + label);
            }
            finally
            {
                active = false;
                if (!show.IsCompleted) await show.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        await Choose("取消", false, null);
        await Choose("仅游客播放", true, false);
        await Choose("使用本机账号", true, true);
        using var player = new PlayerViewModel(App.Services, DispatcherQueue);
        await player.PrepareBilibiliRevokeFixtureAsync(source);
        await Choose("取消", false, true);
        await Choose("仅游客播放", true, false);
        await player.RefreshBilibiliQualityAsync();
        if (!player.BilibiliRevokeFixtureStopped())
            throw new InvalidOperationException("guest mode retained the account stream after failed resolution");
    }

    private sealed class OfficialPageFixture : HttpMessageHandler
    {
        internal bool SignedIn;
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join("", values) : "";
            if (!WindowBilibiliFixture.IsEnabled || request.Method != HttpMethod.Get ||
                request.RequestUri?.AbsoluteUri != "https://api.bilibili.com/pgc/view/web/season?ep_id=9" ||
                request.Headers.Contains("X-Imported") || cookie.Contains("imported", StringComparison.Ordinal) ||
                (SignedIn ? !cookie.StartsWith("SESSDATA=", StringComparison.Ordinal) : cookie.Length != 0))
                throw new InvalidOperationException("untrusted Bilibili web page request");
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("""{"code":-352}""", Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task CheckBilibiliPageGrantAsync(BilibiliAccountService account)
    {
        using var transport = new OfficialPageFixture();
        using var http = new SourceHttpClient(transport);
        var provider = new BilibiliVodProvider(http, App.Services.Cloud, account);
        var page = BilibiliPage.Parse("https://www.bilibili.com/bangumi/play/ep9?redirect=unknown&SESSDATA=imported")!;
        SourceSite Source(string repository) => new()
        {
            Key = "news", Name = "示例", Api = "https://catalog.example.invalid/json", Type = 1,
            RepositoryUrl = "https://catalog.example.invalid/" + repository,
            Header = JsonSerializer.SerializeToElement(new Dictionary<string, string>
                { ["Cookie"] = "SESSDATA=imported", ["X-Imported"] = "blocked" })
        };
        async Task<SiteVerificationRequiredException> Attempt(SourceSite source)
        {
            try { await provider.ResolveOfficialPageAsync(source, page, new QualityOption("自动", 0), false, null, false, default); }
            catch (SiteVerificationRequiredException challenge) when (challenge.SiteKey == source.Key) { return challenge; }
            throw new InvalidOperationException("a blocked API did not require manual verification");
        }
        var first = Source("first");
        var other = Source("other");
        if ((await Attempt(first)).BilibiliPermission is not { } permission || transport.Requests != 0 ||
            !provider.Decide(permission, false) || (await Attempt(first)).Kind != SiteVerificationKind.BrowserChallenge ||
            transport.Requests != 1)
            throw new InvalidOperationException("Bilibili page guest choice");
        transport.SignedIn = true;
        if (!provider.Decide(provider.ChooseAccount(first).BilibiliPermission!, true) ||
            (await Attempt(first)).Kind != SiteVerificationKind.BrowserChallenge || transport.Requests != 2 ||
            (await Attempt(other)).BilibiliPermission == null || transport.Requests != 2)
            throw new InvalidOperationException("Bilibili consent shared with a different repository");
        first.Api += "/changed";
        if (provider.Decide(permission, true) || (await Attempt(first)).BilibiliPermission == null || transport.Requests != 2)
            throw new InvalidOperationException("Bilibili consent survived a changed site");
    }

    private async Task CheckBilibiliSyncChallengeAsync(BilibiliAccountService account, VodItem fixture,
        Func<Func<bool>, string, Task> expect)
    {
        var vm = ViewModel.Bilibili;
        if (!WindowBilibiliFixture.IsEnabled || ContentFrame.Content is not BilibiliLibraryPage page ||
            page.XamlRoot is not { } root) throw new InvalidOperationException("expected the isolated Bilibili page");
        var tools = LayoutElements(page).OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "哔哩哔哩媒体库同步和隐私");
        IEnumerable<DependencyObject> Popup() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
            .Where(p => p.IsOpen && p.Child != null).SelectMany(p => LayoutElements(p.Child).Prepend(p.Child));
        static void Click(Button button)
        {
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }

        // The account GET is blocked. Verify the real panel offers a manual
        // action and privacy controls, then cancel without opening a live browser.
        var before = account.SyncOptions();
        WindowBilibiliFixture.RequireVerification = true;
        try
        {
            Click(tools);
            await expect(() => Popup().OfType<Button>().Any(b => b is { Content: "完成安全验证", IsLoaded: true,
                IsEnabled: true, Visibility: Visibility.Visible, ActualHeight: > 0 }), "manual sync action");
            if (!Popup().OfType<CheckBox>().Any(c => c is { Content: "B 站隐私模式", IsEnabled: true }) ||
                !Popup().OfType<CheckBox>().Any(c => c is { Content: "将新播放进度写回 B 站", IsEnabled: false }))
                throw new InvalidOperationException("a blocked grant must keep privacy available and write opt-in disabled");
            var cancel = Popup().OfType<Button>().First(b => b.Content is "取消" or TextBlock { Text: "取消" } ||
                AutomationProperties.GetName(b) == "取消");
            Click(cancel);
            await expect(() => tools.IsEnabled, "return after blocked sync cancel");
            if (account.SyncOptions() != before) throw new InvalidOperationException("sync cancel changed the account");
        }
        finally { WindowBilibiliFixture.RequireVerification = false; }

        var user = await account.IdentifyAsync(default) ?? throw new InvalidOperationException("missing fixture account");
        await account.ConfigureSyncAsync(before, user, false, 12, true, default);
        await Task.Yield();
        await expect(() => vm.SignedIn && !vm.Busy, "sync grant reload");
        var revision = account.AccountRevision;
        var item = fixture.Copy();
        item.BilibiliDetailRevision = revision;
        WindowBilibiliFixture.BlockWrite = true;
        try
        {
            if (await account.AddFavoriteAsync(item) == null || account.SyncVerification is not { } pending ||
                !BilibiliVodProvider.OfficialChallenge(pending)) throw new InvalidOperationException("a blocked POST looked successful");
            await expect(() => ReferenceEquals(vm.VerificationRequest, pending) && LayoutElements(page).OfType<Button>()
                .Any(b => b is { Content: "完成安全验证", Visibility: Visibility.Visible, IsEnabled: true, ActualHeight: > 0 }),
                "manual action after a blocked write");
            await account.AddFavoriteAsync(item);
            await vm.RetryVerifiedAsync(pending, revision - 1);
            WindowBilibiliFixture.RequireVerification = true;
            await vm.RetryVerifiedAsync(pending, revision);
            if (!ReferenceEquals(account.SyncVerification, pending) || WindowBilibiliFixture.BlockedWrites != 1)
                throw new InvalidOperationException("a pending write was retried or an invalid confirmation cleared it");
            WindowBilibiliFixture.RequireVerification = false;
            await vm.RetryVerifiedAsync(pending, revision);
            if (vm.HasPendingVerification || WindowBilibiliFixture.BlockedWrites != 1 ||
                WindowBilibiliFixture.Added != 1 || WindowBilibiliFixture.Reported != 1)
                throw new InvalidOperationException("verification must only check the account, never replay a write");
            await account.AddFavoriteAsync(item);
            if (account.SyncVerification == null || WindowBilibiliFixture.BlockedWrites != 2)
                throw new InvalidOperationException("new explicit writes did not resume after verification");
        }
        finally
        {
            WindowBilibiliFixture.RequireVerification = false;
            WindowBilibiliFixture.BlockWrite = false;
        }
    }

    private async Task CheckBilibiliLibraryAsync(Func<string, int, Task> capture)
    {
        var account = App.Services.BilibiliAccount;
        if (!WindowBilibiliFixture.IsEnabled || await account.HasStoredSessionAsync(default))
            throw new InvalidOperationException("expected isolated Bilibili test profile");
        CheckLoginPanelOwners();
        var vm = ViewModel.Bilibili;
        static async Task Expect(Func<bool> predicate, string stage)
        {
            for (var i = 0; i != 100; i++)
            {
                if (predicate()) return;
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Bilibili fixture " + stage);
        }

        try
        {
            var qr = await account.CreateQrAsync(default);
            foreach (var expected in new[] { BilibiliLoginState.WaitingForScan, BilibiliLoginState.WaitingForConfirmation })
                if ((await account.PollAsync(qr, default)).State != expected)
                    throw new InvalidOperationException("Bilibili scan states");
            WindowBilibiliFixture.RequireVerification = true;
            try
            {
                try { await account.PollAsync(qr, default); }
                catch (SiteVerificationRequiredException ex) when (BilibiliVodProvider.OfficialChallenge(ex)) { }
                if (!qr.CanResume || await account.HasStoredSessionAsync(default))
                    throw new InvalidOperationException("an unverified QR response must not become a login");
            }
            finally { WindowBilibiliFixture.RequireVerification = false; }
            if ((await account.ResumeLoginAsync(qr, default)).State != BilibiliLoginState.SignedIn || qr.CanResume)
                throw new InvalidOperationException("only a fresh successful account check consumes the QR candidate");
            await CheckBilibiliPageGrantAsync(account);
            await CheckBilibiliPageDialogAsync();

            await Expect(() => vm.SignedIn && !vm.Busy && vm.Folders.Count == 2 && vm.Videos.Count == 2, "login, paging and duplicates");
            if (vm.Videos[1].Item.Id != "101" || vm.Folders[0].Id != 12 || vm.HasMore)
                throw new InvalidOperationException("Bilibili selected folder");
            await capture("fixture-favorites", 320);

            var staleRejected = false;
            try { await account.PollAsync(qr, default); }
            catch (BilibiliSessionExpiredException) { staleRejected = true; }
            if (!staleRejected) throw new InvalidOperationException("old login code survived an identity change");
            staleRejected = false;
            try { await account.SignOutAsync(qr.Revision, default); }
            catch (BilibiliSessionExpiredException) { staleRejected = true; }
            if (!staleRejected || !account.HasLogin) throw new InvalidOperationException("stale account window logged out a new identity");
            WindowBilibiliFixture.RequireVerification = true;
            try
            {
                await vm.ActivateAsync(0, force: true);
                if (vm.PendingVerification is not { } pending || !BilibiliVodProvider.OfficialChallenge(pending) ||
                    !vm.HasPendingVerification || vm.Videos.Count != 0)
                    throw new InvalidOperationException("private collection must surface an official challenge");
                await vm.RetryVerifiedAsync(pending, account.AccountRevision - 1);
                if (!ReferenceEquals(vm.PendingVerification, pending)) throw new InvalidOperationException("stale identity retry");
                if (Content is not FrameworkElement owner || !owner.IsLoaded) throw new InvalidOperationException("missing dialog owner");
                using (var login = new BilibiliLoginDialog(account, owner.XamlRoot))
                {
                    var show = login.ShowForOwnerAsync(owner, () => true);
                    try
                    {
                        await Expect(() => login.IsLoaded && login.FindName("VerifyButton") is Button { Visibility: Visibility.Visible },
                            "account dialog must offer manual verification");
                    }
                    finally
                    {
                        login.Hide();
                        await show.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    if (login.LoginConfirmed || login.AccountChanged)
                        throw new InvalidOperationException("dismissing the dialog must not approve a challenge");
                }
                var before = await account.GetPlaybackCookieAsync(default);
                var candidate = await account.CreateQrAsync(default);
                WindowBilibiliFixture.UseCandidate = true;
                try
                {
                    try { await account.PollAsync(candidate, default); }
                    catch (SiteVerificationRequiredException ex) when (BilibiliVodProvider.OfficialChallenge(ex)) { }
                    if (!candidate.CanResume || before == null || before != await account.GetPlaybackCookieAsync(default))
                        throw new InvalidOperationException("a second pending account must not replace the existing login");
                    candidate.Discard();
                    if ((await account.ResumeLoginAsync(candidate, default)).State != BilibiliLoginState.Expired)
                        throw new InvalidOperationException("discarded login unexpectedly resumed");
                }
                finally { WindowBilibiliFixture.UseCandidate = false; }
            }
            finally { WindowBilibiliFixture.RequireVerification = false; }
            await vm.ActivateAsync(0, force: true);
            await Expect(() => vm.SignedIn && !vm.Busy && vm.Videos.Count == 2 && !vm.HasPendingVerification,
                "fresh private collection read");

            vm.Query = "过期请求";
            var previous = vm.SearchCommand.ExecuteAsync(null);
            await WindowBilibiliFixture.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            vm.SelectedFolder = vm.Folders[1];
            WindowBilibiliFixture.Resume.TrySetResult();
            await previous;
            await Expect(() => !vm.Busy && vm.Videos.Count == 1 && vm.Videos[0].Item.Id == "102" && vm.Query == "", "stale response");

            ((BilibiliLibraryPage)ContentFrame.Content).SelectSection(1);
            await Expect(() => !vm.Busy && vm.Videos.Count == 9 && vm.Videos[0].Item.Id == "ss300", "anime");
            await capture("fixture-following", 320);
            vm.Query = "测试 3";
            await vm.SearchCommand.ExecuteAsync(null);
            if (vm.Videos.Count != 1 || vm.Videos[0].Item.Id != "ss302")
                throw new InvalidOperationException("Bilibili filter results");
            ((BilibiliLibraryPage)ContentFrame.Content).SelectSection(2);
            await Expect(() => !vm.Busy && vm.Videos.Count == 9 && vm.Videos[0].Item.Id == "ss400", "drama");
            await NavigateAsync("settings", false);
            var settings = (SettingsPage)ContentFrame.Content;
            ((ListView)settings.FindName("SettingsSections")).SelectedIndex = 3;
            await Expect(() => ((TextBlock)settings.FindName("BiliStatus")).Text == "离线测试", "shared account");
            await capture("fixture-accounts", 320);
            OpenBilibiliLibrary(0);
            await Expect(() => !vm.Busy && vm.SignedIn && vm.Videos.Count == 1 && vm.Videos[0].Item.Id == "102", "return to folder");
            OpenBilibiliLibrary(4);
            await Expect(() => !vm.Busy && vm.Videos.Count >= 30, "initial account history");
            var page = (BilibiliLibraryPage)ContentFrame.Content;
            var grid = (GridView)page.FindName("BiliGrid");
            var scroller = VisualTreeHelpers.FindDescendant<ScrollViewer>(grid) ?? throw new InvalidOperationException("missing history scroll");
            var top = VisualTreeHelpers.FindDescendant<FeedTopButton>(page) ?? throw new InvalidOperationException("missing feed navigation");
            await Expect(() => top.Target == grid && scroller.ScrollableHeight > 0, "history scroll binding");
            for (var pass = 0; pass < 4 && vm.Videos.Count < 90; pass++)
            {
                var count = vm.Videos.Count;
                scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
                await Expect(() => !vm.Busy && vm.Videos.Count > count, "history viewport prefetch");
                await Task.Delay(100);
            }
            if (vm.Videos.Count != 90 || vm.HasMore) throw new InvalidOperationException("Bilibili history paging");
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            await Expect(() => top.Visibility == Visibility.Visible && top.IsHitTestVisible, "floating navigation visible");
            await capture("fixture-history-end", 250);
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(top);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
            await Expect(() => scroller.VerticalOffset < 1 && !top.IsHitTestVisible, "floating navigation returned to top");

            await NavigateAsync("library", false);
            var library = ViewModel.Library;
            library.SelectedTab = 0;
            await Expect(() => library.History.Any(row => row.AccountRevision != null && row.PositionMs == 26000), "history overlay");
            var official = library.History.First(row => row.AccountRevision != null);
            if (await library.DeleteHistoryEntriesAsync([official])) throw new InvalidOperationException("account history deleted");
            library.SelectedTab = 1;
            await Expect(() => library.Favorites.Any(row => row.AccountRevision != null), "favorite overlay");
            var identity = await account.IdentifyAsync(default) ?? throw new InvalidOperationException("fixture identity");
            var defaults = account.SyncOptions();
            if (defaults.Progress || defaults.Folder != 0 || !defaults.CanWrite || defaults.Private ||
                WindowBilibiliFixture.Added != 0 || WindowBilibiliFixture.Reported != 0)
                throw new InvalidOperationException("Bilibili read-only defaults");
            await account.ConfigureSyncAsync(defaults, identity, false, 12, true, default);
            var item = new VodItem { SiteKey = BilibiliVodProvider.LibraryKey, Id = "100", PlayFrom = "B站",
                PlayUrl = "第一段$100+201", BilibiliDetailRevision = account.AccountRevision };
            var sample = new PlaybackRequest { Item = item, SiteKey = item.SiteKey, VodId = item.Id, Url = "100+201" };
            if (await account.AddFavoriteAsync(item) != null) throw new InvalidOperationException("favorite fixture write");
            account.ObservePlayback(sample, 26020, 120000, false);
            account.ObservePlayback(sample, 26020, 120000, true);
            await Expect(() => WindowBilibiliFixture.Added == 1 && WindowBilibiliFixture.Reported == 1, "opt-in forms and progress coalescing");
            using (var player = new PlayerViewModel(App.Services, DispatcherQueue))
            {
                await player.PrepareBilibiliRevokeFixtureAsync(null);
                await account.ConfigureSyncAsync(account.SyncOptions(), null, true, 0, false, default);
                await Expect(player.BilibiliRevokeFixtureStopped, "a privacy change outside the player must discard the previous stream");
            }
            await Expect(() => library.Favorites.All(row => row.AccountRevision == null), "private mode removes overlays");
            await account.AddFavoriteAsync(item);
            account.ObservePlayback(sample, 26020, 120000, true);
            if (account.SyncOptions() is not { Private: true, Progress: false, Folder: 0 } ||
                WindowBilibiliFixture.Added != 1 || WindowBilibiliFixture.Reported != 1)
                throw new InvalidOperationException("Bilibili revocation");
            await account.ConfigureSyncAsync(account.SyncOptions(), null, false, 0, false, default);
            OpenBilibiliLibrary(0);
            await Expect(() => vm.SignedIn && !vm.Busy, "Bilibili library after privacy mode");
            await CheckBilibiliSyncChallengeAsync(account, item, Expect);
        }
        finally
        {
            WindowBilibiliFixture.Resume.TrySetResult();
            await account.SignOutAsync(default);
        }
        await Expect(() => vm.NeedsLogin && !vm.Busy && !vm.SignedIn && vm.Folders.Count == 0 && vm.Videos.Count == 0, "logout");
        if (await account.HasStoredSessionAsync(default) || account.SyncVerification != null || vm.HasPendingVerification)
            throw new InvalidOperationException("fixture cleanup");
    }

    private static void CheckLoginPanelOwners()
    {
        var coordinator = App.Services.CloudLogin;
        var previous = new CloudLoginPanel();
        var current = new CloudLoginPanel();
        static void NoLogin(object? sender, CloudProviderKind provider) =>
            throw new InvalidOperationException("unexpected QR completion in owner check");
        try
        {
            if (!previous.TryBind(coordinator, CloudProviderKind.Baidu, NoLogin) ||
                current.TryBind(coordinator, CloudProviderKind.Ali, NoLogin) ||
                !previous.IsCurrent || coordinator.Provider != CloudProviderKind.Baidu)
                throw new InvalidOperationException("concurrent cloud login owner was not rejected");
            previous.Release();
            if (!current.TryBind(coordinator, CloudProviderKind.Baidu, NoLogin))
                throw new InvalidOperationException("closed login did not release its owner");
            previous.Release();
            coordinator.Release(previous);
            if (previous.IsCurrent || !current.IsCurrent || coordinator.IsActive || coordinator.QrImage != null)
                throw new InvalidOperationException("a late close affected the new login");
        }
        finally
        {
            previous.Release();
            current.Release();
        }
        if (coordinator.Owns(current) || coordinator.IsActive || coordinator.QrImage != null)
            throw new InvalidOperationException("the last owner retained QR data");
    }
}
}
