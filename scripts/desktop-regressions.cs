using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TV.Models;
using System.Threading;
using System.Threading.Tasks;
using TV.Services.Library;
using TV.Services.Http;
using TV.Services.Metadata;
using TV.Services.Vod;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Vod.Native;

internal static class DesktopRegressions
{
    internal static void Run(Action<bool, string> check)
    {
        CheckBilibiliFeeds(check);
        check(new uint[] { 0x88890010, 0x800706CC, 0x80070490, 0x88890004 }
              .All(error => AudioEndpoint.ClassifyError(unchecked((int)error)) == AudioEndpoint.Readiness.Unavailable) &&
              AudioEndpoint.ClassifyError(unchecked((int)0x88890008)) == AudioEndpoint.Readiness.Unknown,
            "Only missing/blocked endpoints trigger video-only fallback, not a warm-up format mismatch");
        check(Enum.GetValues<AudioEndpoint.Readiness>().All(state => !AudioEndpoint.RequiresFallback(state, 1) &&
              AudioEndpoint.RequiresFallback(state, 0) == (state is AudioEndpoint.Readiness.Timeout or AudioEndpoint.Readiness.Unavailable)),
            "DirectSound still attempts playback on an unavailable WASAPI probe");
        var handoff = new AudioEndpoint.Handoff();
        handoff.Attach(7);
        handoff.Observe(6,4000,true,1);
        handoff.Observe(7,0,true,1);
        handoff.Observe(7,4000,false,1);
        handoff.Observe(7,4000,true,-1);
        check(!handoff.Released,"No cross-session, unstarted, paused or missing-track release of the shared audio device");
        handoff.Observe(7,200,true,1);
        handoff.Release();
        check(handoff.Released,"First active audio clock releases the warm-up without waiting for the full deadline");
        var pending = new TaskCompletionSource<AudioEndpoint.Readiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new AudioEndpoint.DelayedOutput(5, 5000, pending.Task);
        check(!delayed.TryTake(5, 5001), "No speculative restart while the original endpoint probe is pending");
        pending.SetResult(AudioEndpoint.Readiness.Ready);
        check(!delayed.TryTake(6, 6000) && delayed.TryTake(5, 6100) && !delayed.TryTake(5, 6150),
            "Late audio activation is consumed exactly once in its own media session");
        check(!new AudioEndpoint.DelayedOutput(5, 10, pending.Task).TryTake(5, 20011) &&
              !new AudioEndpoint.DelayedOutput(5, 10, Task.FromResult(AudioEndpoint.Readiness.Unavailable)).TryTake(5, 15) &&
              !new AudioEndpoint.DelayedOutput(5, 10, Task.FromCanceled<AudioEndpoint.Readiness>(new CancellationToken(true))).TryTake(5, 15),
            "No automatic restart on expired, disconnected or cancelled audio devices");
        var warming = new TaskCompletionSource<AudioEndpoint.Readiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        check(AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromMilliseconds(15), CancellationToken.None)
                  .GetAwaiter().GetResult() == AudioEndpoint.Readiness.Timeout && !warming.Task.IsCompleted,
            "An unresponsive endpoint cannot hold media startup; a waiter does not destroy the shared probe");
        var canceled = false;
        try { AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromSeconds(2), new CancellationToken(true)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { canceled = true; }
        warming.SetResult(AudioEndpoint.Readiness.Ready);
        check(canceled && AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromSeconds(2), CancellationToken.None)
                  .GetAwaiter().GetResult() == AudioEndpoint.Readiness.Ready,
            "Episode changes cancel their own waiter while a recovered endpoint remains reusable");
        check(!PageWindow.NeedsPage(500, 2400, 1400) && PageWindow.NeedsPage(500, 2400, 1475),
            "Begin fetching as the last 85% of a viewport approaches");
        check(PageWindow.NeedsPage(820, 289, 0) && PageWindow.NeedsPage(150, 390, 0) &&
            !PageWindow.NeedsPage(3200, 4301, 0), "Fill a short first page with bounded prefetch distance");
        check(!PageWindow.NeedsPage(0, 500, 0) && !PageWindow.NeedsPage(500, 0, 0) &&
            !PageWindow.NeedsPage(400, 400, -5) && !PageWindow.NeedsPage(540, double.NaN, 0),
            "Hidden and invalid viewports cannot start a page request");
        check(PageWindow.NewRows(new[] { 1, 2 }, new[] { 2, 3, 4, 3, 7, 2 }, id => id).SequenceEqual(new[] { 3, 4, 7 }),
            "Deduplicate overlapping pages without reordering subsequent episodes");

        var gallery = Enumerable.Range(0, 9).Select(_ => new object()).ToArray();
        var shelf = new System.Collections.ObjectModel.ObservableCollection<object>(gallery.Skip(3));
        var mutations = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        shelf.CollectionChanged += (_, args) => mutations.Add(args.Action);
        PageWindow.Reconcile(shelf, gallery, 3);
        check(mutations.Count == 0 && shelf.SequenceEqual(gallery.Skip(3)), "Do not reset the poster shelf when its contents have not changed");
        var next = gallery.ToArray();
        next[6] = new object();
        PageWindow.Reconcile(shelf, next, 3);
        check(mutations.SequenceEqual([System.Collections.Specialized.NotifyCollectionChangedAction.Replace]) && shelf.SequenceEqual(next.Skip(3)),
            "Replace one poster without evicting its neighbors or resetting the scroll viewer");
        PageWindow.Reconcile(shelf, next);
        check(shelf.SequenceEqual(next), "Restoring the hero posters to the grid preserves their order");
        PageWindow.Reconcile(shelf, next[..4], 3);
        check(shelf.Count == 1 && ReferenceEquals(shelf[0], next[3]), "Remove stale rows when refreshing a shorter shelf");
        PageWindow.Reconcile(shelf, Array.Empty<object>(), 3);
        check(shelf.Count == 0, "Clear the entire gallery on an empty replacement source");

        foreach (var dpi in new[] { 1, 1.25, 1.5, 1.75, 2.0, 2.25 })
        {
            var values = from width in new[] { 320.8, 540, 853.35, 1094, 1198, 1574.1, 1911.9, 2498, 3808 }
                         from wide in new[] { false, true }
                         from density in new[] { 0, 1, 2 }
                         select (width, layout: CoverLayout.Measure(width, wide, density, dpi));
            check(values.All(x => x.layout.Columns is >= 1 and <= 14 && x.layout.CellHeight > 100 &&
                x.layout.Columns * x.layout.CellWidth <= x.width - 7.99 &&
                Math.Abs(x.layout.CellWidth * dpi - Math.Round(x.layout.CellWidth * dpi)) < .0001), $"Snap poster rows to device pixels at {dpi * 100}%");
        }
        check(CoverLayout.Measure(1218, false, 0, 1.5).Columns == 5 &&
            CoverLayout.Measure(1218, false, 1).Columns > CoverLayout.Measure(1218, false, 2).Columns,
            "Larger portrait covers and separate compact and spacious density choices");
        check(CoverLayout.Measure(double.NaN, false, -1, 0) is { Columns: 1, CellWidth: 1 },
            "Ignore invalid sizes during layout handoff");

        var fonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Segoe UI", "等线" };
        var names = new TypePreferences { Scale = 106.751, Body = "等线", Card = "Segoe UI", Display = "Missing type", Danmaku = "file:///font" };
        var restored = JsonSerializer.Deserialize<TypePreferences>(JsonSerializer.Serialize(names))!.Validated(fonts);
        check(restored.Scale == 106.75 && restored.Body == "等线" && restored.Card == "Segoe UI" &&
            restored.Display == TypePreferences.Inherit && restored.Danmaku == TypePreferences.Inherit,
            "Persist decimal type scale and resolve only available font families");
        check(TypePreferences.NormalizeScale(-200) == 90 && TypePreferences.NormalizeScale(175) == 125 &&
            TypePreferences.NormalizeScale(double.PositiveInfinity) == 100 && TypePreferences.NormalizeScale(double.NaN) == 100,
            "Bound numeric font input and discard non-finite values");
        check(!TypePreferences.IsFontName(@"D:\untrusted.ttf") && !TypePreferences.IsFontName("remote#Font") &&
            !TypePreferences.IsFontName("one,two") && !TypePreferences.IsFontName("name\n") &&
            (names with { Body = "absent", UseSystem = true }).Validated(fonts) is { UseSystem: true, Body: TypePreferences.BuiltIn },
            "Never interpret restored font preferences as paths, URIs or fallback lists");

        var line = new PlaybackLine { Name = "线路 A", Episodes = Enumerable.Range(1, 151).Select(i => new Episode { Name = $"EP{i:D3}", Url = $"episode:{i}" }).ToList() };
        var result = EpisodeCollection.Visible(line, " ep01 ", true);
        check(result.Count == 10 && ReferenceEquals(result[0], line.Episodes[18]) && ReferenceEquals(result[^1], line.Episodes[9]),
            "Episode filter composes with reverse order and retains the original objects");
        check(EpisodeCollection.Visible(line, "", true)[0].Name == "EP151" && line.Episodes[0].Name == "EP001" &&
            EpisodeCollection.Visible(line, "missing", true).Count == 0 && EpisodeCollection.Visible(null, null, false).Count == 0,
            "Presentation order cannot change playback order or invent an episode");
        var collection = new EpisodeCollection();
        int resets = 0;
        collection.CollectionChanged += (_, _) => resets++;
        collection.Replace(result);
        collection.Replace(result);
        collection.Replace(EpisodeCollection.Visible(line, null, false));
        check(resets == 2, "Replace a long playlist once and skip redundant list resets");
        var previous = new PlaybackLine { Name = "A", Episodes = [new() { Name = "EP01" }, new() { Name = "第1集" }] };
        var expanded = new PlaybackLine { Name = "A", Episodes = [new() { Name = "序章" }, new() { Name = "第1集" }, new() { Name = "E1" }] };
        check(ReferenceEquals(WatchedEpisode.Match(previous, previous.Episodes[1], expanded), expanded.Episodes[2]),
            "Keep the second equal-name episode when a cloud listing grows");
        expanded.Episodes.RemoveAt(2);
        check(WatchedEpisode.Match(previous, previous.Episodes[1], expanded) == null &&
            WatchedEpisode.Match(previous, new Episode { Name = "EP01" }, expanded) == null,
            "Never jump to an earlier duplicate or a stale episode");
        expanded.Name = "B";
        check(WatchedEpisode.Match(previous, previous.Episodes[0], expanded) == null, "Do not transfer the selected episode into another line");

        static HistoryEntry LocalHistory(string path)
        {
            var request = new PlaybackRequest
            {
                Kind = PlaybackKind.Vod, SiteKey = "local", VodId = path,
                Url = Uri.TryCreate(path, UriKind.Absolute, out var file) ? file.AbsoluteUri : path
            };
            return new HistoryEntry { Id = DatabaseService.GetRequestId(request), RequestJson = JsonSerializer.Serialize(request, JsonUtil.Options),
                PositionMs = 90500, DurationMs = 3751000 };
        }
        var localEntry = LocalHistory(@"C:\影片\样片.mp4");
        check(localEntry.ProgressLabel == "01:30 / 1:02:31" && localEntry.LocalMediaPath == @"C:\影片\样片.mp4",
            "Local history shows elapsed and total time instead of repeating the filename");
        localEntry.PositionMs = localEntry.DurationMs;
        check(localEntry.ProgressLabel.Length == 0 &&
            new[] { @"\\server\share\video.mp4", @"\\?\C:\video.mp4", @"C:\clip.mp4:sidecar", "file:///c:/video.mp4", "C:clip.mp4" }
                .All(p => LocalHistory(p).LocalMediaPath is null),
            "History art never follows remote paths, device paths, alternate streams or relative paths");
        check(localEntry.CreateResumeRequest() is { HasLocalAccess: true } && localEntry.ReadRequest() is { HasLocalAccess: false },
            "Only explicitly restoring a consistent library row can recover local file access from a legacy record");
        localEntry.RequestJson = LocalHistory(@"C:\影片\其它文件.mp4").RequestJson;
        check(localEntry.LocalMediaPath == null && localEntry.CreateResumeRequest() == null,
            "A history key pointing at another file cannot fetch artwork or restore playback");
        localEntry.RequestJson = string.Empty;
        check(localEntry.LocalMediaPath == null, "A history key alone cannot grant file access");

        var episodeRequest = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "fixtures", Lines = [previous, expanded], EpisodeIndex = 1 };
        check(WatchedEpisode.EquivalentEpisode(episodeRequest, expanded) == -1,
            "A missing duplicate must not auto-switch to the same numeric index");
        expanded.Episodes.Add(new Episode { Name = "第一集" });
        check(WatchedEpisode.EquivalentEpisode(episodeRequest, expanded) == 2,
            "Auto-switch carries a duplicate occurrence across naming formats");
        var feature = new PlaybackLine { Name = "原画", Episodes = [new Episode { Name = "正片" }] };
        var alternate = new PlaybackLine { Name = "高清", Episodes = [new Episode { Name = "1080P 国语" }] };
        var film = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "样片", Lines = [feature, alternate] };
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == 0,
            "Feature quality labels identify the same movie and retain progress on manual line switch");
        alternate.Name = "预告片";
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == -1, "Never auto-select a trailer as the film");
        alternate.Name = "高清";
        feature.Episodes[0].Name = "S01E02";
        alternate.Episodes[0].Name = "S02E02";
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == -1, "Two single-entry lines cannot bypass season matching");
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(film, [alternate]) == null,
            "Source recovery cannot carry progress across seasons");
        var wrong = new PlaybackLine { Name = previous.Name, Episodes =
            [new Episode { Name = "第8集" }, new Episode { Name = "第9集" }] };
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(episodeRequest, [wrong]) == null,
            "Known sources never reuse a numeric offset when episode labels disagree");
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(episodeRequest, [wrong, expanded]) == (1, 2),
            "Recovery checks every line for the same occurrence even when the former line name exists");

        static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
        var folders = BilibiliAccountService.ParseFolders(Parse("""
            {"list":[{"id":4200000000,"title":" 默认 ","media_count":5},{"id":1,"title":"追番"},
                     {"id":1,"title":"重复"},{"id":0,"title":"无效"}]}
            """));
        check(folders is [{ Id: 4200000000, Name: "默认", Count: 5 }, { Id: 1 }], "Keep 64-bit favorites folder IDs, names and order");
        var profile = new BilibiliIdentity(5678901234, "匿名", 1);
        var recent = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 1, " A & B ", 1, 3);
        var views = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 2, "", 2, 0);
        var fallback = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 1, "", -1, 0);
        check(recent.Contains("media_id=4200000000&pn=1") && recent.EndsWith("&order=pubtime&keyword=A%20%26%20B") &&
            views.EndsWith("&order=view") && fallback.EndsWith("&order=mtime"), "Favorite order and escaped search stay inside the current folder");
        var watching = BilibiliAccountService.LibraryPath(profile, 2, 0, 4, "本地查询", 1, 2);
        var all = BilibiliAccountService.LibraryPath(profile, 1, 0, 1, "", 0, 0);
        check(watching.EndsWith("?vmid=5678901234&type=2&pn=4&ps=30&follow_status=2") &&
            all.EndsWith("?vmid=5678901234&type=1&pn=1&ps=30"), "Separate follow types, local keyword privacy and status filters");
        var mixed = Parse("""{"total":61,"list":[{"season_id":3,"title":"在看","follow_status":2},{"season_id":4,"title":"看过","follow_status":3}]}""");
        check(BilibiliVodProvider.ParseLibraryPage(mixed, 1, 1, 2) is { HasMore: true, Unavailable: 0, Items: [{ Id: "ss3" }] } &&
            BilibiliVodProvider.ParseLibraryPage(mixed, 2, 1, 1) is { HasMore: true, Unavailable: 0, Items.Count: 0 },
            "Skip mixed follow statuses without counting them as expired or losing the next page");
        var favorites = BilibiliVodProvider.ParseLibraryPage(Parse("""
            {"has_more":true,"medias":[
                {"id":5,"type":2,"bvid":"BV1xx411c7mD","title":"<em>视频</em>","duration":3701,"upper":{"name":"作者"},"cover":"//i0.hdslb.com/example.jpg"},
                {"id":5,"type":2,"bvid":"BV1xx411c7mD","title":"重复视频"},
                {"id":5,"type":12,"title":"文章"},{"id":6,"type":2,"attr":9,"title":"已删除"},
                {"id":7,"type":2,"attr":1,"title":"不可看"},{"id":8,"type":2,"title":"已失效视频"},
                {"id":9,"type":2,"title":"旧版","cover":"https://i0.hdslb.com.invalid/bad"}]}
            """), 0, 1);
        check(favorites is { HasMore: true, Unavailable: 4 } &&
            favorites.Items is [{ Id: "BV1xx411c7mD", Name: "视频", Director: "作者", Remarks: "1:01:41", Picture: "https://i0.hdslb.com/example.jpg" },
                { Id: "9", Picture: "" }], "Discard non-video and expired favorites, retain authors, durations and trusted covers");
        var followPage = Parse("""
            {"total":31,"list":[{"season_id":123,"title":"剧集","new_ep":{"index_show":"更新至第12集"}},{"title":"无编号"}]}
            """);
        check(BilibiliVodProvider.ParseLibraryPage(followPage, 1, 1) is { HasMore: true, Unavailable: 1, Items: [{ Id: "ss123", TypeName: "番剧", Remarks: "更新至第12集" }] } &&
            BilibiliVodProvider.ParseLibraryPage(followPage, 2, 2) is { HasMore: false, Items: [{ TypeName: "电视剧" }] } &&
            !BilibiliVodProvider.ParseLibraryPage(Parse("""{"has_more":true,"medias":null}"""), 0, 1).HasMore, "Bilibili follow types, empty lists and end of paging");
        var seasonData = Parse("""
            {"title":"示例","season_id":123,"publish":{"pub_time":"2026-03-04"},"episodes":[
                {"id":12,"aid":345,"cid":678,"title":"1","long_title":"开篇"},
                {"id":12,"aid":345,"cid":678,"title":"1"},{"id":13,"aid":345,"cid":0,"title":"2"}]}
            """);
        var season = BilibiliVodProvider.ParseSeason("ss123", seasonData);
        check(season is { Year: "2026", SiteKey: BilibiliVodProvider.LibraryKey } &&
            season.PlayUrl.EndsWith("$345+678+ep12", StringComparison.Ordinal) && !season.PlayUrl.Contains('#'),
            "Native episode carries aid, cid and ep_id once per valid episode");
        var mixedSeason = BilibiliVodProvider.ParseSeason("ss15", Parse("""
            {"title":"剧集","season_id":15,"episodes":[
              {"id":1,"aid":4,"cid":7,"title":"1","section_type":0},
              {"id":2,"aid":5,"cid":8,"title":"2","badge":"预告","section_type":1},
              {"id":3,"aid":5,"cid":9,"title":"2","badge":"会员","section_type":0},
              {"id":4,"aid":5,"cid":10,"title":"3","show_title":"第3集预告","section_type":1},
              {"id":5,"aid":5,"cid":11,"title":"特别篇","long_title":"最后的预告","section_type":0}]}
            """));
        check(mixedSeason.PlayUrl == "第1集$4+7+ep1#第2集 会员$5+9+ep3#特别篇 最后的预告$5+11+ep5",
            "Keep genuine and subscriber episodes in order while removing interleaved previews");
        var wrongSeason = false;
        try { BilibiliVodProvider.ParseSeason("ss124", seasonData); } catch (InvalidDataException) { wrongSeason = true; }
        check(wrongSeason, "Do not present episodes from an unrelated Bilibili season");
        var restricted = 0;
        try { BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_preview":true}""")); } catch (InvalidOperationException) { restricted++; }
        try { BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_drm":1}""")); } catch (NotSupportedException) { restricted++; }
        BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_preview":0,"is_drm":false}"""));
        check(!NativeVodProviderRouter.AllowsAutomaticTitleSearch(BilibiliVodProvider.LibraryKey, null) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("", BilibiliVodProvider.NewLibrarySite()) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("firstaid", new SourceSite { Type = 3, Api = "csp_FirstAidCAT" }) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("local", null) &&
            NativeVodProviderRouter.AllowsAutomaticTitleSearch("cms", new SourceSite { Type = 1, Key = "cms" }),
            "Personal library, local files and non-movie entries avoid automatic movie metadata and cross-site queries");
        check(restricted == 2 && BilibiliVodProvider.NewLibrarySite() is { Searchable: 0, QuickSearch: 0 },
            "Never treat DRM or preview as full playback, never add the private site to public search");

        var repo = new ImportedRepository("https://example.invalid/private/path?credential=test", "QA", new ConfigDocument(),
            BackupUrl: "https://backup.invalid/private");
        check(repo.Description.StartsWith("example.invalid", StringComparison.Ordinal) &&
            !repo.Description.Contains("private") && !repo.Description.Contains("credential") &&
            (repo with { Url = "file:///private/config.json" }).Origin == "本地仓库", "Do not display private paths or query parameters on repository cards");
        foreach (var (name, marker) in new[] { ("Agreement", "用户协议"), ("Disclaimer", "免责声明"), ("License", "MIT License") })
        {
            using var stream = typeof(VodItem).Assembly.GetManifestResourceStream("TV.Legal." + name)
                ?? throw new InvalidDataException("Missing embedded notice: " + name);
            using var reader = new StreamReader(stream);
            check(reader.ReadToEnd().Contains(marker, StringComparison.Ordinal), "Offline about dialog resource " + name);
        }
        var disclaimer = LegalText.Disclaimer.Hash;
        var agreement = LegalText.Agreement.Hash;
        var acknowledged = new NoticeConsent(disclaimer);
        var declined = new NoticeConsent(disclaimer,agreement,false);
        var approved = declined with { Accepted = true };
        check(disclaimer.Length == 64 && agreement.Length == 64 && disclaimer != agreement &&
            new NoticeConsent().Current == NoticeStep.Disclaimer && acknowledged.Current == NoticeStep.Agreement,
            "Fresh and interrupted profiles read the two embedded documents in order");
        check(declined.Current == NoticeStep.Offline && approved.Current == NoticeStep.Online &&
            (declined with { Accepted = null }).Current == NoticeStep.Agreement,
            "An explicit decision is required and declining persists offline");
        check(approved.Next("new",agreement) == NoticeStep.Disclaimer && approved.Next(disclaimer,"new") == NoticeStep.Agreement &&
            declined.Next(disclaimer,"new") == NoticeStep.Agreement && approved.Next("new","new") == NoticeStep.Disclaimer,
            "Each changed document independently requires review before online services");
        var previousDocumentHash = new string('0',64);
        check((approved with { DisclaimerHash = previousDocumentHash }).AcknowledgeDisclaimer() == approved &&
            (declined with { DisclaimerHash = previousDocumentHash }).AcknowledgeDisclaimer() == declined &&
            (approved with { DisclaimerHash = null }).AcknowledgeDisclaimer() == acknowledged &&
            (approved with { DisclaimerHash = new string('x',64) }).AcknowledgeDisclaimer() == acknowledged &&
            (approved with { DisclaimerHash = previousDocumentHash, AgreementHash = previousDocumentHash }).AcknowledgeDisclaimer() == acknowledged,
            "Only a well-formed decision for the unchanged agreement survives a disclaimer update");
        check(OfflineMedia.Arguments([@"\\example.invalid\share\film.mp4","file://example.invalid/share/film.mp4",
                "https://example.invalid/film.mp4",@"C:\film:other.mp4",@"\\?\C:\film.mp4"]).Count == 0,
            "Offline activation does not probe URLs, shares, alternate streams or device paths");
        check(OfflineMedia.MediaType("#EXTM3U\nhttps://example.invalid/audio.ts"u8,"test.mp4") == null &&
            OfflineMedia.MediaType("....ftypisom"u8,"list.m3u8") == null &&
            OfflineMedia.MediaType("....ftypisom"u8,"sample.mp4") == "video/mp4" &&
            OfflineMedia.MediaType("RIFF....AVI "u8,"sample.avi") == "video/avi",
            "Offline playback accepts media signatures and rejects renamed playlists");
    }

    private static void CheckBilibiliOwner(Action<bool, string> check)
    {
        const string key = BilibiliVodProvider.LibraryKey;
        var item = new VodItem { SiteKey = key, SiteName = "哔哩哔哩", Id = "BV1xx411c7mD@991",
            PlayFrom = "B站", PlayUrl = "上集$991+4230000000#下集$991+23" };
        var play = new PlaybackRequest
        {
            SiteKey = key, Kind = PlaybackKind.Vod, VodId = item.Id, Item = item, Url = "991+23",
            Lines = [new PlaybackLine { Name = "B站", Episodes = [new Episode { Name = "下集", Url = "991+23" }] }]
        };
        var legacy = JsonSerializer.Deserialize<PlaybackRequest>(JsonSerializer.Serialize(play))!;
        check(BilibiliVodProvider.ValidLibraryItem(item) && BilibiliVodProvider.ValidLibraryPlayback(legacy),
            "A local legacy BV and AID record reopens only with a matching CID");
        check(VodClientRouter.DesktopCard(item).SiteKey.Length == 0 && item.SiteKey == key &&
            BilibiliVodProvider.ReservedKey(" APP:personal:BILIBILI ") &&
            !BilibiliVodProvider.ReservedKey("app:personal:bilibili-copy"),
            "An external card cannot assign the host's reserved identity or block similarly named sites");
        play.LinkedSiteDigest = new string('a', 64);
        check(!BilibiliVodProvider.ValidLibraryPlayback(play), "Paired requests cannot resume as an account library video");
        play.LinkedSiteDigest = null;
        item.LibrarySiteDigest = new string('b', 64);
        check(!BilibiliVodProvider.ValidLibraryItem(item) && !BilibiliVodProvider.ValidLibraryPlayback(play),
            "Library digest ownership cannot cross into the account-only key");
        item.LibrarySiteDigest = null;
        item.SiteName = "其他仓库";
        check(!BilibiliVodProvider.ValidLibraryItem(item), "An old repository alias without a digest remains distinct");
        item.SiteName = "哔哩哔哩";
        play.Headers["Cookie"] = "fixture";
        check(!BilibiliVodProvider.ValidLibraryPlayback(play), "Saved credentials cannot be replayed through the host identity");
        play.Headers.Clear();
        play.Url = "991+24";
        check(!BilibiliVodProvider.ValidLibraryPlayback(play), "The original Bilibili line must contain the saved identifier");
        play.Url = play.Lines[0].Episodes[0].Url = "https://media.example.invalid/item";
        item.PlayUrl = "下集$" + play.Url;
        check(!BilibiliVodProvider.ValidLibraryPlayback(play), "An external media URL is never a personal video locator");
        play.VodId = item.Id = "ss987";
        play.Url = play.Lines[0].Episodes[0].Url = "991+23+ep456";
        item.PlayUrl = "下集$" + play.Url;
        check(BilibiliVodProvider.ValidLibraryPlayback(play), "A personal series retains its separate episode ID");
    }

    private static void CheckBilibiliFeeds(Action<bool, string> check)
    {
        CheckBilibiliOwner(check);
        static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
        check(PageWindow.ShowTop(600, 3600, 390) && PageWindow.ShowTop(500, 570, 69) &&
              !PageWindow.ShowTop(600, 3600, 0) && !PageWindow.ShowTop(600, 580, 30) &&
              !PageWindow.ShowTop(600, double.NaN, 500) && !PageWindow.ShowTop(0, 350, 80),
            "Floating feed navigation appears only with a usable viewport and a meaningful offset");
        var search = new CmsResponse { Page = 1, PageCount = 2, List = [new VodItem { Id = "1" }] };
        check(SearchAttempts.HasNext(search, 1, 1) && !SearchAttempts.HasNext(search, 2, 1) &&
              !SearchAttempts.HasNext(search, 1, 0), "Only matching page metadata and newly accepted search rows permit prefetch");
        search.Page = search.PageCount = 0;
        search.Total = 42;
        check(!SearchAttempts.HasNext(search, 1, 1), "A total without a page size never starts an unbounded search loop");
        search.Limit = 20;
        check(SearchAttempts.HasNext(search, 2, 1) && !SearchAttempts.HasNext(search, 3, 1),
            "Explicit page size and total support a short last search page");
        search.List.Clear();
        check(!SearchAttempts.HasNext(search, 1, 1), "Empty search replies stop prefetch despite stale totals");
        check(BilibiliVodProvider.NewLibrarySite().IsPersonalBilibili &&
              !JsonSerializer.Deserialize<SourceSite>("""{"IsPersonalBilibili":true}""")!.IsPersonalBilibili,
            "A repository cannot declare itself to be the account library");
        check(BilibiliVodProvider.DirectVideo(" BV1xx411c7mD ") == "BV1xx411c7mD" &&
              BilibiliVodProvider.DirectVideo("https://www.bilibili.com/video/BV1xx411c7mD/?p=1") == "BV1xx411c7mD" &&
              BilibiliVodProvider.DirectVideo("https://m.bilibili.com/bangumi/play/ss125") == "ss125" &&
              BilibiliVodProvider.DirectVideo("av12345678901") == "12345678901" &&
              BilibiliVodProvider.DirectVideo("https://www.bilibili.com.example.invalid/video/av1") == "" &&
              BilibiliVodProvider.DirectVideo("https://example.invalid@www.bilibili.com/video/av1") == "",
            "Public discovery accepts canonical video and season addresses without following foreign links");
        var detailParts = Parse("""
            {"aid":4111111111,"pages":[{"page":2,"cid":4999999999},{"page":1,"cid":42}]}
            """);
        const string address = "https://www.bilibili.com/video/BV1xx411c7mD/";
        check(BilibiliVodProvider.RequestedPart(detailParts, address + "?p=1") == "4111111111+42" &&
              BilibiliVodProvider.RequestedPart(detailParts, address + "?cid=4999999999&p=2") == "4111111111+4999999999" &&
              BilibiliVodProvider.RequestedPart(detailParts, address) == null &&
              BilibiliVodProvider.DirectVideo("https://www.bilibili.com/bangumi/play/ep314") == "ep314",
            "Direct Bilibili part numbers use provider page and CID instead of array order, including episode URLs");
        var badMatches = 0;
        foreach (var suffix in new[] { "?p=2&cid=42", "?p=0", "?cid=11", "?p=1&p=2", "?p=-2" })
        {
            try { BilibiliVodProvider.RequestedPart(detailParts, address + suffix); }
            catch (InvalidDataException) { badMatches++; }
        }
        check(badMatches == 5, "Unmatched or conflicting Bilibili links cannot default to the first playable part");
        static SiteVerificationRequiredException Challenge(string uri) => new(BilibiliVodProvider.LibraryKey,
            "哔哩哔哩", new Uri(uri), SiteVerificationKind.BrowserChallenge, "请在官方页面验证");
        check(BilibiliVodProvider.OfficialChallenge(Challenge("https://search.bilibili.com/")) &&
              !BilibiliVodProvider.OfficialChallenge(Challenge("http://search.bilibili.com/")) &&
              !BilibiliVodProvider.OfficialChallenge(Challenge("https://search.bilibili.com.example.invalid/")) &&
              !BilibiliVodProvider.OfficialChallenge(Challenge("https://search.bilibili.com/?next=external")) &&
              !BilibiliVodProvider.OfficialChallenge(Challenge("https://user@search.bilibili.com/")),
            "The dedicated verification action accepts only the exact official HTTPS search origin without parameters");
        const string verification = "buvid3=example; SESSDATA=fixture; bili_jct=fixture; DedeUserID=123; unknown=private";
        check(SiteSessionStore.VerificationHeader(new Uri("https://api.bilibili.com/"), verification) == "buvid3=example" &&
              SiteSessionStore.VerificationHeader(new Uri("https://search.bilibili.com/"), verification) == "buvid3=example" &&
              SiteSessionStore.VerificationHeader(new Uri("http://api.bilibili.com/"), verification) == "" &&
              SiteSessionStore.VerificationHeader(new Uri("https://example.invalid/"), verification) == verification,
            "Challenge sessions do not retain a Bilibili account, CSRF value or unrelated browser cookies");
        check(BilibiliVodProvider.DiscoverySearch(2, "", 1, 4) == ("番剧推荐", "click", "4") &&
              BilibiliVodProvider.DiscoverySearch(3, " 试播 ", 2, 2) == ("试播", "pubdate", "2") &&
              BilibiliVodProvider.DiscoverySearch(0, " ", 42, -1) == ("", "totalrank", "0"),
            "Bilibili topic selection, submitted query precedence and sort or duration bounds");
        var publicList = Parse("""
            {"list":[{"title":"样片","bvid":"BV1xx411c7mD","aid":991,"pic":"//i0.hdslb.com/a.jpg"},
                {"title":"无编号"},{"title":"下一条","aid":123,"pic":"https://other.invalid/p.jpg"}]}
            """);
        var popular = BilibiliVodProvider.ParseDiscovery(publicList, false);
        check(popular is { HasMore: true, Unavailable: 1, Items: [{ Id: "BV1xx411c7mD", Picture: "https://i0.hdslb.com/a.jpg" },
              { Id: "123", Picture: "" }] } && !BilibiliVodProvider.ParseDiscovery(publicList, true).HasMore &&
              !BilibiliVodProvider.ParseDiscovery(Parse("""{"list":[{"aid":2,"title":"末页"}],"no_more":true}"""), false).HasMore,
            "Bilibili discovery keeps favorite-compatible IDs, safe covers and finite rankings");
        var source = Parse("""
            {
              "cursor":{"max":9000000021,"view_at":1700000000,"business":"pgc"},
              "list":[
                {"title":"普通视频","view_at":1700000100,"progress":26,"duration":120,
                 "history":{"business":"archive","oid":991,"bvid":"BV1xx411c7mD","cid":4230000000,"part":"第 3 部分"}},
                {"title":"旧进度","view_at":1699999000,"progress":23,"duration":120,
                 "history":{"business":"archive","oid":991,"bvid":"BV1xx411c7mD","cid":1}},
                {"title":"剧集","view_at":1700000060,"progress":-1,"duration":1500,
                 "history":{"business":"pgc","oid":789,"cid":245,"epid":122}},
                {"title":"剧集 2","view_at":1700000040,"progress":60,"duration":1300,"season_id":15,
                 "history":{"business":"pgc","oid":768,"cid":246,"epid":123}},
                {"title":"非视频","view_at":1700000030,"history":{"business":"live","oid":10}},
                {"title":"缺分 P","view_at":1700000020,"history":{"business":"archive","oid":4}},
                {"title":"异常时间","view_at":2700000020,"history":{"business":"archive","oid":4,"cid":3}}
              ]
            }
            """);
        var now = DateTimeOffset.FromUnixTimeSeconds(1700000200);
        var page = BilibiliAccountService.ParseHistory(source, null, now);
        check(page is { Rows.Count: 3, Unavailable: 3, Next.Max: 9000000021 } &&
              page.Rows[0] is { Item.Id: "BV1xx411c7mD", PositionMs: 26000, DurationMs: 120000 } &&
              page.Rows[1] is { Item.Id: "ep122", PositionMs: 1500000 } && page.Rows[2].Item.Id == "ss15",
            "History keeps the newest part, distinguishes completed playback and never treats an archive ID as a season");
        check(page.Rows[0].Matches("991+4230000000") && !page.Rows[0].Matches("992+4230000000") &&
              !page.Rows[0].Matches("991+1") && page.Rows[1].Matches("789+245+ep122") &&
              !page.Rows[1].Matches("789+245+ep121") && !page.Rows[1].Matches("789+245"),
            "Remote resume requires the right part or both season episode and content ID");
        check(BilibiliAccountService.HistoryPath(page.Next).EndsWith("&max=9000000021&view_at=1700000000&business=pgc", StringComparison.Ordinal) &&
              BilibiliAccountService.ParseHistory(source, page.Next, now).Next == null &&
              BilibiliAccountService.ParseHistory(source, new(1, 1200000000, "archive"), now).Next == null,
            "A repeated or advancing history cursor never reopens the previous page");
        var rejected = false;
        try { BilibiliAccountService.HistoryPath(new(1, 1234, "archive&url=bad")); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "Cursor fields stay confined to the known account endpoint");
        var remote = page.Rows[0].ForLibrary(7);
        var local = new HistoryEntry { Id = remote.Id, UpdatedAt = now, PositionMs = 30000 };
        var other = new HistoryEntry { Id = "other", UpdatedAt = now, Title = remote.Title };
        check(BilibiliLibraryMerge.History([local, other], [remote], 7).SequenceEqual([local, other]) &&
              !BilibiliLibraryMerge.History([], [remote], 8).Any(),
            "Library merge favors newer local progress, keeps same titles distinct and invalidates old accounts");
        local.UpdatedAt = now.AddHours(-1);
        check(BilibiliLibraryMerge.History([local], [remote], 7).Single() == remote &&
              local.PositionMs == 30000 && remote.RequestJson == "" && !JsonSerializer.Serialize(remote).Contains("AccountRevision", StringComparison.Ordinal),
            "A fresher account row is an in-memory view and does not overwrite the persistent local row");
        var favorites = BilibiliVodProvider.ParseLibraryPage(Parse("""
            {"medias":[{"type":2,"id":991,"bvid":"BV1xx411c7mD","title":"普通视频","fav_time":1700000100}],"has_more":false}
            """), 0, 1);
        var star = BilibiliLibraryMerge.FromPage(favorites, new(5, "收藏夹", 1), 7).Single();
        var existing = new FavoriteEntry { Id = star.Id };
        var pagesInFolder = new HashSet<string>(StringComparer.Ordinal);
        var repeated = favorites with { HasMore = true };
        check(BilibiliLibraryMerge.ContinueFolder(repeated, pagesInFolder) &&
              !BilibiliLibraryMerge.ContinueFolder(repeated, pagesInFolder) &&
              BilibiliLibraryMerge.ContinueFolder(repeated, new(StringComparer.Ordinal)) &&
              !BilibiliLibraryMerge.ContinueFolder(favorites, new(StringComparer.Ordinal)),
            "Duplicate detection stops a looping folder but not the first overlapping page of another favorite folder");
        check(star.Id == remote.Id && star.AddedAt == remote.UpdatedAt && star.DataJson.Length == 0 &&
              BilibiliLibraryMerge.Favorites([existing], [star], 7).Single() == existing &&
              !BilibiliLibraryMerge.Favorites([], [star], 8).Any(),
            "Official favorites deduplicate by original site and work without deleting a local copy");
        var detail = new VodItem { Id = "BV1xx411c7mD", BilibiliDetailRevision = 9, SiteKey = BilibiliVodProvider.LibraryKey,
            PlayFrom = "B站", PlayUrl = "上集$991+4230000000#下集$991+23" };
        var part = new BilibiliPart(991, 23);
        check(BilibiliAccountService.VerifiedPart(detail, 9, "991+23") == part &&
              BilibiliAccountService.VerifiedPart(detail, 8) == null &&
              BilibiliAccountService.VerifiedPart(detail, 9, "991+6") == null &&
              BilibiliAccountService.VerifiedPart(JsonSerializer.Deserialize<VodItem>(JsonSerializer.Serialize(detail)), 9) == null,
            "Only a live detail for the selected account and exact requested part authorizes a potential write");
        detail.FromLinkedDevice = true;
        check(BilibiliAccountService.VerifiedPart(detail, 9) == null, "Paired device inputs cannot write to a platform account");
        detail.FromLinkedDevice = false;
        detail.Id = "ss13";
        check(BilibiliAccountService.VerifiedPart(detail, 9) == null, "Ordinary upload grants cannot write season history");
        var add = BilibiliAccountService.WriteForm(part, 4000000002, null);
        var report = BilibiliAccountService.WriteForm(part, 0, 47);
        check(add.Path == "/x/v3/fav/resource/deal" && add.Form.Count == 3 && add.Form["type"] == "2" &&
              add.Form["rid"] == "991" && add.Form["add_media_ids"] == "4000000002" &&
              report.Path == "/x/v2/history/report" && report.Form.Count == 3 &&
              report.Form["aid"] == "991" && report.Form["cid"] == "23" && report.Form["progress"] == "47",
            "Positive-only favorite and history forms have no delete, alternate target or simulated heartbeat fields");
        check(!BilibiliAccountService.ValidCsrf("") && !BilibiliAccountService.ValidCsrf(new string('x', 32)) &&
              BilibiliAccountService.ValidCsrf(new string('e', 32)), "Legacy or malformed login fields cannot authorize writing");
        var clock = new BilibiliProgressClock();
        check(clock.Observe(83000, 1000, false, false) == null && clock.Observe(83000, 1100, true, false) == null &&
              clock.Observe(83000, 1200, false, false) == null && clock.Observe(83300, 1500, false, false) == 83300 &&
              clock.Observe(98000, 1600, true, false) == 83300 && clock.Observe(98000, 1700, true, false) == null,
            "First resumed position is not playback and pausing drains only the last progressing decoder sample once");
        check(clock.Observe(1000, 2000, false, false) == null && clock.Observe(1200, 2200, false, false) == 1200 &&
              clock.Observe(88000, 2300, false, true) == null && clock.Finish() == null &&
              clock.Observe(90000, 2400, false, false) == null && clock.Observe(127000, 2500, false, false) == null &&
              clock.Observe(127200, 2700, false, false) == 127200 && clock.Finish() == 127200 && clock.Finish() == null,
            "Seeking, discontinuities and switching episodes cannot manufacture progress or replay a drained timestamp");

        RunTmdbRegressions(check).GetAwaiter().GetResult();
    }

    private static async Task RunTmdbRegressions(Action<bool, string> check)
    {
        check(TmdbService.TryNormalizeBase("https://mirror.example.com/tmdb/3/?x=1#frag", out var cleanBase) &&
              cleanBase == "https://mirror.example.com/tmdb/3" &&
              TmdbService.SanitizeBase("http://api.themoviedb.org/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://127.0.0.1/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://192.168.1.8/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://localhost:8443/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://nas/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://user:pass@mirror.example.com/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase &&
              TmdbService.SanitizeBase("https://tmdb.local/3", TmdbService.DefaultApiBase) == TmdbService.DefaultApiBase,
            "TMDB base URLs normalize to public HTTPS without query/fragment and reject LAN, loopback and userinfo");
        check(TmdbService.ImageUrl(TmdbService.DefaultImageBase, "/abc.jpg", "w185") == "https://image.tmdb.org/t/p/w185/abc.jpg" &&
              TmdbService.ImageUrl(TmdbService.DefaultImageBase, "/abc.jpg", "bad") == "https://image.tmdb.org/t/p/w500/abc.jpg" &&
              TmdbService.ImageUrl(TmdbService.DefaultImageBase, "/../secret", "w500").Length == 0 &&
              TmdbService.ImageUrl(TmdbService.DefaultImageBase, "abc.jpg", "w500").Length == 0,
            "TMDB image URLs whitelist size buckets and reject traversal or absolute URLs");

        var parsedCn = TmdbService.ParseTitle("三体 第二季 4K 1080p 国语中字 (2023)", "2023");
        var parsedEn = TmdbService.ParseTitle("Dune S03");
        var parsedLongCn = TmdbService.ParseTitle("某剧 第二十五季");
        check(parsedCn.Title == "三体" && parsedCn.Season == 2 && parsedCn.Year == "2023" &&
              parsedEn.Season == 3 && parsedLongCn.Season == 25 &&
              TmdbService.MatchConfidence("三体", "2023", "三体", "Three-Body", "2023", true, true) >= 80 &&
              TmdbService.MatchConfidence("三体", "2006", "三体", "Three-Body", "2026", false, false) < 80,
            "TMDB title parser strips season/quality/year noise and confidence scoring rejects year mismatches");

        check(DatabaseService.IsSensitiveCredentialKey(TmdbService.SettingApiKey) &&
              DatabaseService.IsUserDataSetting(TmdbService.SettingApiKey),
            "TMDB API key setting is treated as a sensitive credential and retained across custom resets");

        var db = new DatabaseService();
        await db.InitializeAsync();
        var fixture = new TmdbFixture();
        using var http = new SourceHttpClient(fixture);
        using var tmdb = new TmdbService(http, db, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));

        const string v3Key = "0123456789abcdef0123456789abcdef";
        await tmdb.SaveApiKeyAsync(v3Key);
        var storedKey = await db.GetSettingAsync(TmdbService.SettingApiKey);
        check(!string.IsNullOrWhiteSpace(storedKey) && storedKey != v3Key && !storedKey.Contains(v3Key, StringComparison.Ordinal) &&
              SecretStore.Unprotect(storedKey) == v3Key && !await tmdb.IsEnabledAsync(),
            "TMDB API key is stored only as a DPAPI ciphertext and stays disabled until the local toggle is on");

        var item = new VodItem
        {
            Id = "vod-42", SiteKey = "siteA", Name = "流光示例 第一季", Year = "2024", TypeName = "电视剧",
            SiteRating = "9.1", Content = "站点原简介", Director = "原导演", Actor = "原主演",
            PlayFrom = "线路A", PlayUrl = "第1集$https://media.example.invalid/1.m3u8#第2集$https://media.example.invalid/2.m3u8"
        };
        check(await tmdb.GetDetailAsync(item) is null && fixture.TotalRequests == 0,
            "Disabled TMDB switch performs zero network requests");

        await db.SetSettingAsync(TmdbService.SettingEnabled, "true");
        var detail = await tmdb.GetDetailAsync(item);
        check(detail is not null && detail.TmdbId == 123 && detail.MediaType == "tv" &&
              detail.Genres.SequenceEqual(new[] { "科幻", "剧情" }) && detail.Overview == "TMDB 完整简介" &&
              detail.Rating == "8.6" && detail.Cast.Count == 2 && detail.Runtime == 45 &&
              fixture.Requests.All(r => !r.Path.EndsWith("/search/multi", StringComparison.Ordinal) || r.Query.GetValueOrDefault("api_key") == v3Key) &&
              fixture.Requests.All(r => r.Auth is null),
            "TMDB v3 key uses query auth and fetches matched genres, rating, overview and cast");

        var requestsAfterFirst = fixture.TotalRequests;
        check(await tmdb.GetDetailAsync(item) is { TmdbId: 123 } && fixture.TotalRequests == requestsAfterFirst,
            "Repeated TMDB detail requests hit memory cache without network traffic");

        tmdb.ClearMemoryCache();
        check(await tmdb.GetDetailAsync(item) is { TmdbId: 123 } && fixture.TotalRequests == requestsAfterFirst,
            "TMDB detail survives memory eviction through the database metadata cache");

        var missItem = new VodItem { Name = "无匹配样片XYZ", Year = "2024" };
        var firstMiss = await tmdb.GetDetailAsync(missItem);
        var searchesAfterMiss = fixture.Requests.Count(r => r.Path.EndsWith("/search/multi", StringComparison.Ordinal));
        tmdb.ClearMemoryCache();
        var secondMiss = await tmdb.GetDetailAsync(missItem);
        var searchesAfterSecondMiss = fixture.Requests.Count(r => r.Path.EndsWith("/search/multi", StringComparison.Ordinal));
        check(firstMiss is null && secondMiss is null && searchesAfterMiss == searchesAfterSecondMiss,
            "Unmatched TMDB searches use negative caching instead of refetching on every detail open");

        var beforeDedupe = fixture.Requests.Count(r => r.Path.EndsWith("/search/multi", StringComparison.Ordinal));
        fixture.DelayMs = 60;
        var parallel = await Task.WhenAll(
            tmdb.GetDetailAsync(new VodItem { Name = "并发合并样片", Year = "2024" }),
            tmdb.GetDetailAsync(new VodItem { Name = "并发合并样片", Year = "2024" }),
            tmdb.GetDetailAsync(new VodItem { Name = "并发合并样片", Year = "2024" }));
        fixture.DelayMs = 0;
        var afterDedupe = fixture.Requests.Count(r => r.Path.EndsWith("/search/multi", StringComparison.Ordinal));
        check(parallel.All(r => r is not null && r.TmdbId == 123) && afterDedupe == beforeDedupe + 1,
            "Concurrent TMDB lookups for the same title coalesce into one upstream search");

        var v4Token = new string('a', 24) + "." + new string('b', 36) + ".signature-part";
        await tmdb.SaveApiKeyAsync(v4Token);
        fixture.Clear();
        var (ok, message) = await tmdb.TestConnectionAsync();
        check(ok && message.Contains("成功", StringComparison.Ordinal) &&
              fixture.Requests.Length > 0 && fixture.Requests.All(r => r.Auth == "Bearer " + v4Token && !r.Query.ContainsKey("api_key")),
            "TMDB Read Access Token is sent as an Authorization Bearer header and never in the query string");

        check((await tmdb.TestConnectionAsync(v3Key, "https://mirror-two.example.com/3")) is { Ok: true } &&
              fixture.Requests.Any(r => r.Url.Host == "mirror-two.example.com"),
            "TMDB connection test honors an explicit sanitized candidate base URL");

        await tmdb.SaveApiKeyAsync(v3Key);
        await db.SetSettingAsync(TmdbService.SettingApiBase, "https://tmdb-timeout.example.com/3");
        fixture.HangNextSearches = 1;
        using (var shortTimeoutSvc = new TmdbService(http, db, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2)))
        {
            var timeoutItem = new VodItem { Name = "超时重试剧", Year = "2024", TypeName = "电视剧" };
            var timedOut = await shortTimeoutSvc.GetDetailAsync(timeoutItem);
            var cancelledHangs = fixture.HangCancellations;
            var retried = await shortTimeoutSvc.GetDetailAsync(timeoutItem);
            check(timedOut is null && cancelledHangs > 0 && retried is not null && retried.TmdbId == 123,
                "TMDB request timeout cancels HTTP and returns null without writing a negative cache entry");
        }

        fixture.HangSearches = true;
        using (var cancelSvc = new TmdbService(http, db, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3)))
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            var timer = Stopwatch.StartNew();
            var callerCancelled = false;
            try { await cancelSvc.GetDetailAsync(new VodItem { Name = "取消测试剧", Year = "2024" }, cts.Token); }
            catch (OperationCanceledException) { callerCancelled = true; }
            fixture.HangSearches = false;
            check(callerCancelled && timer.Elapsed < TimeSpan.FromSeconds(1.5),
                "Cancelling a TMDB detail session cancels the caller immediately instead of waiting on the shared request");
        }
        fixture.HangSearches = false;
        await db.SetSettingAsync(TmdbService.SettingApiBase, TmdbService.DefaultApiBase);

        var sparse = item.Copy();
        sparse.SiteRating = string.Empty;
        sparse.Content = string.Empty;
        sparse.Blurb = string.Empty;
        var tmdbDetail = detail!;
        var ratingBefore = tmdbDetail.Rating;
        var overviewBefore = tmdbDetail.Overview;
        check(TmdbService.DisplayRating(item, tmdbDetail) == "9.1" && TmdbService.DisplayOverview(item, tmdbDetail) == "站点原简介" &&
              TmdbService.DisplayRating(sparse, tmdbDetail) == "8.6" && TmdbService.DisplayOverview(sparse, tmdbDetail) == "TMDB 完整简介" &&
              tmdbDetail.Rating == ratingBefore && tmdbDetail.Overview == overviewBefore &&
              sparse.Id == item.Id && sparse.Name == item.Name && sparse.Year == item.Year && sparse.Area == item.Area &&
              sparse.Director == item.Director && sparse.Actor == item.Actor && sparse.PlayUrl == item.PlayUrl &&
              sparse.PlayFrom == item.PlayFrom && sparse.SiteKey == item.SiteKey && sparse.TypeName == item.TypeName &&
              item.SiteRating == "9.1" && item.Content == "站点原简介" &&
              TmdbService.GenresText(tmdbDetail) == "科幻 / 剧情" &&
              TmdbService.CastRolesText(tmdbDetail).Contains("演员甲  饰  角色A", StringComparison.Ordinal),
            "TMDB overlay only fills blank display fields without mutating work identity, episodes, site fields or source data");

        await db.SetSettingAsync(TmdbService.SettingEnabled, "false");
        fixture.Clear();
        check(await tmdb.GetDetailAsync(item) is null && fixture.Requests.Length == 0,
            "Turning off the local TMDB switch immediately stops enrichment even when cached data exists");
        await tmdb.ClearApiKeyAsync();

        var tvSrc = Path.Combine(Directory.GetCurrentDirectory(), "src", "TV");
        if (Directory.Exists(tvSrc))
        {
            var settingsXaml = await File.ReadAllTextAsync(Path.Combine(tvSrc, "Views", "SettingsPage.xaml"));
            var detailXaml = await File.ReadAllTextAsync(Path.Combine(tvSrc, "Views", "DetailPage.xaml"));
            check(settingsXaml.Contains("IsOn=\"{Binding TmdbEnabled", StringComparison.Ordinal) &&
                  settingsXaml.Contains("SaveTmdbKeyCommand", StringComparison.Ordinal) &&
                  settingsXaml.Contains("VerifyTmdbKeyCommand", StringComparison.Ordinal) &&
                  detailXaml.Contains("Text=\"{Binding DetailRating}\"", StringComparison.Ordinal) &&
                  detailXaml.Contains("Text=\"{Binding DetailOverview}\"", StringComparison.Ordinal),
                "Settings and detail XAML expose the TMDB toggle, encrypted key controls and overlay bindings");
        }
    }

    private sealed record TmdbRequestRecord(Uri Url, Dictionary<string, string?> Query, string? Auth, string Path);

    private sealed class TmdbFixture : HttpMessageHandler
    {
        private readonly ConcurrentQueue<TmdbRequestRecord> _requests = new();
        private int _totalRequests;
        private int _hangNextSearches;
        private int _hangCancellations;
        private int _delayMs;

        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public int HangNextSearches { set => Volatile.Write(ref _hangNextSearches, value); }
        public bool HangSearches { get; set; }
        public int HangCancellations => Volatile.Read(ref _hangCancellations);
        public int DelayMs { get => Volatile.Read(ref _delayMs); set => Volatile.Write(ref _delayMs, value); }
        public TmdbRequestRecord[] Requests => _requests.ToArray();
        public void Clear() => _requests.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _totalRequests);
            var uri = request.RequestUri!;
            var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                query[Uri.UnescapeDataString(pair[0])] = pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
            }
            var path = uri.AbsolutePath;
            _requests.Enqueue(new TmdbRequestRecord(uri, query, request.Headers.Authorization?.ToString(), path));

            if (path.EndsWith("/search/multi", StringComparison.Ordinal) &&
                (HangSearches || Interlocked.CompareExchange(ref _hangNextSearches, 0, 1) == 1))
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _hangCancellations);
                    throw;
                }
            }

            var delay = DelayMs;
            if (delay > 0) await Task.Delay(delay, cancellationToken);

            string body;
            var status = HttpStatusCode.OK;
            if (path.EndsWith("/configuration", StringComparison.Ordinal)) body = "{\"images\":{}}";
            else if (path.EndsWith("/search/multi", StringComparison.Ordinal))
            {
                var q = query.GetValueOrDefault("query") ?? string.Empty;
                body = q.Contains("无匹配样片", StringComparison.Ordinal)
                    ? "{\"results\":[]}"
                    : "{\"results\":[{\"id\":124,\"media_type\":\"movie\",\"name\":\"" + JsonEscape(q + "外传") + "\",\"release_date\":\"1990-01-01\"}," +
                      "{\"id\":123,\"media_type\":\"tv\",\"name\":\"" + JsonEscape(q) + "\",\"original_name\":\"Light Sample\"," +
                      "\"first_air_date\":\"2024-01-01\",\"overview\":\"搜索简介\",\"vote_average\":7.5}]}";
            }
            else if (path.EndsWith("/tv/123", StringComparison.Ordinal))
            {
                body = "{\"genres\":[{\"name\":\"科幻\"},{\"name\":\"剧情\"}],\"overview\":\"TMDB 完整简介\",\"vote_average\":8.64," +
                       "\"tagline\":\"标签语\",\"runtime\":45,\"credits\":{\"cast\":[" +
                       "{\"name\":\"演员甲\",\"character\":\"角色A\"},{\"name\":\"演员乙\",\"character\":\"角色B\"}]}}";
            }
            else { status = HttpStatusCode.NotFound; body = "{}"; }

            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        private static string JsonEscape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
