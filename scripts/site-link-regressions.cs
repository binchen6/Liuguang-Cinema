using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Http;
using TV.Services.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services;
using TV.Services.Casting;
using TV.Services.Link;
using HostType = Windows.Networking.HostNameType;
using TransportProtection = Windows.Networking.Sockets.SocketProtectionLevel;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Vod;

internal static class SiteLinkRegressions
{
    private static readonly CastInterface Loop = new(IPAddress.Loopback, 0, 8, "Cinema regression");
    private static readonly SourceSite Site = new()
    {
        RepositoryUrl = "https://example.org/box.json", Key = "link-fixture", Name = "目录验收",
        Type = 3, Api = "csp_NiuLai", Jar = "https://example.org/example.jar",
        Ext = JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[] {
            Environment.GetEnvironmentVariable("CINEMA_LINK_DEVICE") == "1" ? (byte)2 : (byte)1
        }.Concat(new byte[64]).ToArray()))
    };
    private static readonly string Hash = LinkIdentity.Digest(Site);

    private static string Field(string invite, string name) => new Uri(invite).Query[1..].Split('&')
        .Single(pair => pair.StartsWith(name + "=", StringComparison.Ordinal)).Split('=')[1];

    private static void CheckEpisodeOrder(Action<bool,string> check)
    {
        static PlaybackLine Line(params string[] names)=>new() { Name="云盘",
            Episodes=names.Select((name,i)=>new Episode { Name=name, Url=$"https://example.org/{i}?temporary=1" }).ToList() };
        var line=Line("第二季第十集","2026","S01E10","花絮 E04","S02E3","第2集 国语","第2集 粤语","剧名_01.1080p.mkv","2160p","番外 01");
        var natural=new EpisodeOrder(line,"");
        check(Enumerable.Range(0,10).Select(natural.Original).SequenceEqual([7,5,6,2,4,0,1,3,8,9]) &&
            new EpisodeOrder(line,null).Rows==line.Episodes && natural.Neighbor(7,1)==5 && natural.Neighbor(2,-1)==6 &&
            natural.Neighbor(7,-1)==-1 && natural.Neighbor(9,1)==-1,"Android and Windows use identical natural order without mutating catalog indices");
        check(EpisodeCollection.Filter(natural.Rows,"002",true).Select(ep=>line.Episodes.IndexOf(ep)).SequenceEqual([6,5]) &&
            EpisodeCollection.Filter(natural.Rows,"4",false).Count==0 && EpisodeCollection.Filter(natural.Rows,"10",false).Count==2,
            "Numeric episode search separates part 1 from 10 and extras");
        var old=Line("第 9 集","第 4 集","第 2 集","番外","预告");
        var code=new EpisodeOrder(old,null).Encode([3,0,3,1,77,-1]);
        var fresh=Line("预告","新剧.S01E09.1080p.mkv","第2集","第1集","番外");
        var ordered=new EpisodeOrder(fresh,code);
        check(Enumerable.Range(0,5).Select(ordered.Original).SequenceEqual([4,1,3,2,0]) &&
            !code.Contains("temporary") && ordered.Neighbor(4,1)==1 && ordered.Neighbor(1,1)==3,
            "Manual order survives refreshed addresses, renamed labels, additions and removals");
        var first=EpisodeOrderTarget.Create(Hash,Site.Key,"42",[old,fresh],old)!;
        var second=EpisodeOrderTarget.Create(Hash,Site.Key,"42",[old,fresh],fresh)!;
        var json=first.Update(null,code);
        check(first.LineKey!=second.LineKey && first.Work==second.Work && second.Project(json).Pinned.Count==0 &&
            first.Project(json).Pinned.Count==3 && first.Update(json,"")=="{}" && first.Update(json,null)==null,
            "Repeated line names have independent pins and explicit reset");
        var request=new PlaybackRequest { SiteKey=Site.Key, Title="三体【4K】", Item=new VodItem { Name="三体【4K】",Year="2023" } };
        check(EpisodeTiming.SharedKey(request)=="timing.show."+EpisodeNames.Digest("三体\u0000"+"2023"),
            "Shared show timing keys use normalized title and release year");
        var prefs=new EpisodeTiming(90125) { TailMs=120000,PreserveOutroBonus=true,OutroBonusMs=20000,SkipIntroEnabled=false };
        var restored=EpisodeTiming.Decode(prefs.Encode());
        check(restored==prefs && restored.ResolveOutroStartMs(600000)==480000 &&
            restored.ResolveOutroStartMs(1200000)==1080000 && restored.ResolveOutroStartMs(60000)==0 &&
            !EpisodeTiming.ShouldResetCompletedEpisodeStart(588000,600000,prefs,true) &&
            EpisodeTiming.ShouldResetCompletedEpisodeStart(599100,600000,prefs,true),
            "Tail-relative skips and post-credits resume agree on variable length episodes");
    }

    internal static async Task CheckPreferencesAsync(Action<bool,string> check)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token=timeout.Token;
        var example=File.ReadAllLines(Path.Combine("scripts","fixtures","preferences-v2.txt"))
            .Select(line=>line.Split('=',2)).ToDictionary(p=>p[0],p=>p[1],StringComparer.Ordinal);
        CheckEpisodeOrder(check);
        check(example.Keys.ToHashSet().SetEquals(LinkedChoices.Settings.Keys),"All preference keys have Android compatibility examples");
        using (var old=new DatabaseService())
        {
            await old.SetSettingAsync("playback.danmaku",JsonSerializer.Serialize(new DanmakuPreferences(
                Enabled:true,Opacity:.8361,Source:"aggregate",TimeOffsetSeconds:1.025,BlockedWords:"旧词")),token);
            await old.SetSettingAsync("playback.danmaku.disabledSources","renren,iqiyi",token);
            await old.SetSettingAsync(TypePreferences.StorageKey,JsonSerializer.Serialize(new TypePreferences { Scale=102.45, Body="Local Typeface" }),token);
            await old.SetSettingAsync("vod.bilibili.session","local-only",token);
            await old.SetSettingAsync("source.allowExternalExecutables","false",token);
        }
        var stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+50;
        var work="order."+new string('a',64);
        var series="timing.show."+new string('b',64);
        var order=JsonSerializer.Serialize(new Dictionary<string,string> { [new string('c',64)]=new string('d',64) });
        var rows=example.Select(pair=>new SyncItem(8,pair.Key,stamp,Value:pair.Value)).ToList();
        rows.Add(new(8,work,stamp,Value:order));
        rows.Add(new(8,series,stamp,Value:example["timing.global"]));
        foreach (var row in rows)
        {
            check(LinkSyncPolicy.Valid(row,LinkScope.Preferences,stamp) &&
                LinkSyncPolicy.Valid(row with { Value="~" },LinkScope.Preferences,stamp) &&
                !LinkSyncPolicy.Valid(row with { Site=Hash },LinkScope.All,stamp) &&
                !LinkSyncPolicy.Valid(row,LinkScope.History,stamp),"Preference round-trip "+row.Id.Split('.')[0]);
        }
        using (var migrated=new DatabaseService())
        {
            await migrated.InitializeAsync(token);
            var style=DanmakuSettings.Read(migrated);
            check(style is { Enabled:true, Opacity:.8361, Source:"aggregate", TimeOffsetSeconds:1.025, BlockedWords:"旧词" } &&
                migrated.TryGetCachedSetting("dm.provider.renren")=="false" && migrated.TryGetCachedSetting("dm.provider.tencent")=="true",
                "Historic style and source switches migrate without rounding");
            var result=await migrated.ApplyLinkedAsync(rows,new Dictionary<string,SourceSite>(),token);
            check(result.Count==rows.Count && result.Preferences,"Every valid Android choice reaches Windows in one transaction");
            var saved=await migrated.LinkedPreferencesAsync(token);
            check(saved.Count==rows.Count && rows.All(row=>saved.Contains(row)),"Wire records preserve keys, units, precision and timestamps");
        }
        using (var db=new DatabaseService())
        {
            await db.InitializeAsync(token);
            var saved=await db.LinkedPreferencesAsync(token);
            check(saved.Count==rows.Count && rows.All(row=>saved.Contains(row)),"A reopened SQLite database retains every canonical field");
            var style=DanmakuSettings.Read(db);
            check(style is { Size:24.37,Opacity:.671238,DisplayArea:.395,TimeOffsetSeconds:-1.234,Color:4,CustomColor:0xffffff },
                "Slider units remain fractional and timing uses milliseconds");
            var type=JsonSerializer.Deserialize<TypePreferences>(db.TryGetCachedSetting(TypePreferences.StorageKey)!);
            check(type is { Scale:110.74, Body:"Local Typeface" } &&
                db.TryGetCachedSetting("vod.bilibili.session")=="local-only" &&
                db.TryGetCachedSetting("source.allowExternalExecutables")=="false",
                "Device fonts, account and trust grants stay local");
            await db.SetSettingAsync("dm.source","origin",token);
            await DanmakuSettings.SaveAsync(db,style,style with { Opacity=.43712 },token);
            check(DanmakuSettings.Read(db) is { Source:"origin",Opacity:.43712 } &&
                (await db.ApplyLinkedAsync(rows,new Dictionary<string,SourceSite>(),token)).Count==0,
                "Concurrent edits merge by field and delayed replies cannot roll back a newer gesture");
            await db.DeleteSettingAsync(work,token);
            check((await db.LinkedPreferencesAsync(token)).Any(row=>row.Id==work && row.Value=="~" && row.At>stamp),
                "Explicit restore to catalog order travels across restarts");
            var current=DanmakuSettings.Read(db);
            await DanmakuSettings.SaveAsync(db,current,current with { BlockedPatterns="foo(?=bar)" },token);
            check((await db.LinkedPreferencesAsync(token)).All(r=>r.Id!="dm.rules") &&
                (await db.ApplyLinkedAsync(rows,new Dictionary<string,SourceSite>(),token)).Count==0,
                "Local-only desktop regex neither leaks nor replays the last portable rules");
        }
        using (var db=new DatabaseService())
        {
            var fresh=await db.LinkedPreferencesAsync(token);
            check(fresh.Any(r=>r.Id==work && r.Value=="~") && fresh.Any(r=>r.Id==series && r.Value==example["timing.global"]) &&
                db.TryGetCachedSetting(work)==null,"Work clocks are independent and deleted order cannot be resurrected by an older peer");
            var local=DanmakuSettings.Read(db);
            check(local.BlockedPatterns=="foo(?=bar)" && fresh.All(r=>r.Id!="dm.rules"),
                "Local regex and revision survive reopening without being sent to a phone");
            await DanmakuSettings.SaveAsync(db,local,local with { BlockedPatterns="foo.*bar" },token);
            check((await db.LinkedPreferencesAsync(token)).Any(row=>row.Id=="dm.rules" && row.At>stamp && row.Value.Contains("foo.*bar")),
                "A later portable rule becomes eligible for sync again");
        }
        foreach (var (id,bad) in new (string,string)[] {
            ("link.peer","true"),("private","false"),("bili.session","~"),("ua","foo"),("dm.opacity","1e0"),
            ("dm.coverage","1.1"),("dm.advanceMs","-15001"),("dm.provider.other","true"),
            ("dm.order","bilibili,aggregate,aggregate"),("theme.dark","classicLight"),("theme.light","system"),
            ("dm.rules",example["dm.rules"].Replace("样例","cookie=test")),("dm.rules",new string('{',4000)+new string('}',4000)),
            (series,example["timing.global"].Replace("94.5","100")),(series,example["timing.global"].Replace("65123","-1")),
            (work,order.Replace(new string('d',64),"private://path")),("order.bad","~") })
            check(!LinkSyncPolicy.Valid(new SyncItem(8,id,stamp,Value:bad),LinkScope.All,stamp),"Reject invalid shared field "+id.Split('.')[0]);
    }

    private static void CheckSyncDirections(AppServices services, Action<bool,string> check)
    {
        var choices = new[] { SyncDirection.PhoneToComputer, SyncDirection.ComputerToPhone, SyncDirection.Both };
        var desktop = LinkScope.Preferences | LinkScope.History;
        foreach (var own in choices)
        foreach (var peer in choices)
        {
            var auth = JsonSerializer.SerializeToElement(new { scopes = 6, syncDirection = (int)peer });
            var grant = LinkSyncGrant.Negotiate(desktop, own, auth);
            var expected = own & peer;
            check(grant.Direction == expected && grant.Scopes == (expected == 0 ? LinkScope.None : LinkScope.History) &&
                grant.Send == expected.HasFlag(SyncDirection.ComputerToPhone) &&
                grant.Receive == expected.HasFlag(SyncDirection.PhoneToComputer),
                $"Desktop respects both category and direction grants ({own}, {peer})");
        }
        var legacy = JsonSerializer.SerializeToElement(new { scopes = 15 });
        check(choices.Take(2).All(mode => !LinkSyncGrant.Negotiate(desktop,mode,legacy).Enabled) &&
            LinkSyncGrant.Negotiate(desktop,SyncDirection.Both,legacy) == new LinkSyncGrant(desktop,SyncDirection.Both,true),
            "Legacy phones cannot silently turn one-way sync into a two-way exchange");
        foreach (var invalid in new object[] { 0, -1, 4, 7, "3", true })
            check(!LinkSyncGrant.Negotiate(desktop,SyncDirection.Both,
                JsonSerializer.SerializeToElement(new { scopes = 15, syncDirection = invalid })).Enabled,
                "Unsupported or malformed direction grants do not expand access");
        var send = new LinkSyncGrant(LinkScope.History,SyncDirection.ComputerToPhone,false);
        var receive = new LinkSyncGrant(LinkScope.History,SyncDirection.PhoneToComputer,false);
        var receipt = new { scopes = 2, syncDirection = 2, applied = 1, deferred = 0, rows = Array.Empty<object>() };
        send.CheckReply(JsonSerializer.SerializeToElement(receipt),false);
        bool Rejected(LinkSyncGrant grant, object message)
        {
            try { grant.CheckReply(JsonSerializer.SerializeToElement(message),grant.Receive); return false; }
            catch (InvalidDataException) { return true; }
        }
        check(Rejected(send,receipt with { rows = [new { scope = 2 }] }) &&
            Rejected(send,receipt with { syncDirection = 3 }) && Rejected(send,receipt with { scopes = 4 }) &&
            Rejected(receive,receipt with { syncDirection = 1 }) && Rejected(send,new { scopes = 2, rows = new int[0] }),
            "Reject unrequested rows, reverse writes, changed scopes and downgraded acknowledgments");
        var link = services.SiteLink;
        var previous = (link.Scopes,link.Direction);
        try
        {
            link.SetScopes(desktop);
            link.SetDirection(SyncDirection.ComputerToPhone);
            using var stored = JsonDocument.Parse(SecretStore.Unprotect(File.ReadAllText(Path.Combine(AppPaths.Root,"site-link.bin"))));
            using var restored = new SiteLink(services.Database, () => services.Config);
            check(restored.Scopes == desktop && restored.Direction == SyncDirection.ComputerToPhone &&
                stored.RootElement.GetProperty("Scopes").GetInt32() == 0,
                "Reopening restores one-way categories while a downgraded app reads no grant");
            link.SetDirection(SyncDirection.Both);
            check(link.Scopes == desktop && link.Direction == SyncDirection.Both,
                "Explicitly switching back to both directions preserves selected categories");
        }
        finally
        {
            link.SetScopes(previous.Scopes);
            link.SetDirection(previous.Direction);
        }
    }

    private static async Task CheckSyncAsync(AppServices services, Action<bool,string> check, CancellationToken token)
    {
        ProgressSyncRegressions.Run(check);
        CheckSyncDirections(services,check);
        var catalogStamp = new object();
        var live = new PlaybackRequest
        {
            SiteKey = Site.Key, LinkedSiteDigest = Hash, LineIndex = 1, EpisodeIndex = 1,
            Item = new VodItem { LinkedSiteDigest = Hash, FromLinkedDevice = true, LinkedCatalogSession = catalogStamp },
            Url = LinkEpisode.PhoneMarker + Hash + ":" + new string('c',32),
            Lines = [
                new PlaybackLine { Name = "第一条", Episodes = [new Episode { Name = "第1集" }] },
                new PlaybackLine { Name = "第二条", Episodes = [new Episode { Name = "第1集" },new Episode { Name = "第2集" }] }
            ]
        };
        check(!LinkSync.NeedsResume(live,catalogStamp) && LinkSync.NeedsResume(live,new object()) &&
            LinkSync.NeedsResume(live,null), "Only a stale or persisted phone handle requires a fresh detail lookup");
        live.Item!.Id = live.VodId = "work";
        live.Item.SiteKey = live.SiteKey;
        live.Lines[1].Episodes[1].Url = live.Url;
        check(LinkSync.CanRenew(live,catalogStamp) && !LinkSync.CanRenew(live,new object()) &&
            !LinkSync.CanRenew(live,null),"An evicted episode is renewed only in the original authenticated session");
        live.Item.Id = live.VodId = LinkCatalog.Entry + "11773355aabbccdd11773355aabbccdd";
        check(!LinkSync.CanRenew(live,catalogStamp),"A session-only file alias cannot become a provider ID on renewal");
        live.Item.Id = live.VodId = "work";
        live.EpisodeIndex = 0;
        check(!LinkSync.CanRenew(live,catalogStamp),"A different selected episode cannot reuse an expired handle");
        live.EpisodeIndex = 1;
        var direct = live.Copy();
        direct.Url = "https://media.example.org/backup/2.mp4";
        check(!LinkSync.NeedsResume(direct,null),"Independent media keeps the selected episode across disconnect");
        direct.Url = "";
        check(LinkSync.NeedsResume(direct,catalogStamp) && LinkSync.ResumeEpisode(direct,direct.Lines) == (1,1) &&
            LinkSync.ResumeEpisode(direct,[direct.Lines[1],direct.Lines[0]]) == (0,1) &&
            LinkSync.ResumeEpisode(direct,[direct.Lines[1],direct.Lines[1]]) == null &&
            LinkSync.ResumeEpisode(direct,[direct.Lines[0]]) == null,
            "Linked resume follows the selected line and episode after reordering and rejects ambiguity or missing episodes");
        check(LinkSession.Unavailable("请在手机上完成确认").Cause == "请在手机上完成确认",
            "Linked search preserves the actionable phone error");
        var db = services.Database;
        foreach (var forbidden in new[] { "file:///test", "https://intranet/", "https://user:pass@example.org/box",
                         "https://example.org/box?key=abc", "http://10.0.0.1/file", "https://127.0.0.1:9443/secret" })
            check(!LinkSyncPolicy.PublicRepository(forbidden), "Private, local and credential-bearing subscriptions cannot be synchronized");
        var sample = Enumerable.Range(1,80).Select(i => new SyncItem(1,$"https://example.org/repo{i}.json",1,Title:$"订阅{i}"))
            .Concat(Enumerable.Range(1,700).Select(i => new SyncItem(2,$"work:{i}=part+1",1,Hash,$"作品{i}"))).ToArray();
        check(sample.All(row => LinkSyncPolicy.Valid(row,LinkScope.All,2)), "Opaque IDs retain safe separators without carrying URLs");
        var cursor = "";
        var visited = new HashSet<string>();
        for (var round = 0; round < 2; round++)
        {
            var (batch, remaining) = LinkSyncPolicy.Batch(sample.Reverse(),cursor);
            check(batch.Count == Math.Min(LinkSyncPolicy.Limit,sample.Length - visited.Count) && !batch.Any(row => visited.Contains(row.Identity)),
                "The last sync frame never wraps into an already acknowledged page");
            check(batch.Count <= LinkSyncPolicy.Limit && JsonSerializer.SerializeToUtf8Bytes(new { rows = batch },JsonSerializerOptions.Web).Length < LinkWire.MaxBytes,
                "Synchronization obeys both row and byte frame bounds");
            foreach (var item in batch) visited.Add(item.Identity);
            check(remaining == sample.Length - visited.Count,"The remaining count declines to zero at the page boundary");
            cursor = batch[^1].Identity;
        }
        check(visited.Count == sample.Length,"Every subscription and record is eventually visited, not only the first batch");
        var failed = LinkSyncPolicy.Rotate(sample.Where(row => row.Scope == 1),"",3);
        var next = LinkSyncPolicy.Rotate(sample.Where(row => row.Scope == 1),failed[^1].Identity,3);
        check(!next.Intersect(failed).Any(),"Three failed imports do not starve later repositories");
        var heavy = Enumerable.Range(1,480).Select(i => new SyncItem(2,new string('字',500) + i,1,Hash,new string('片',160),new string('线',64),new string('集',96))).ToArray();
        var (page, left) = LinkSyncPolicy.Batch(heavy,"");
        var tail = LinkSyncPolicy.Batch(heavy,page[^1].Identity);
        check(page.Count is > 0 and < 480 && tail.Rows.Count + tail.Remaining == left && !page.Intersect(tail.Rows).Any(),
            "Escaped Unicode payloads are bounded before writing a frame and resume at the first unsent entry");
        check(LinkSyncPolicy.Batch(sample, new string('f',64)) is { Rows.Count: 0, Remaining: 0 }, "An obsolete cursor ends the sweep");
        check(LinkSyncPolicy.Batch([sample[0] with { At = 2 },sample[0]],"").Rows.Single().At == 2,
            "Multiple revisions of one identity consume one slot and send the newest version");
        foreach (var unsafeId in new[] { "https://example.org/work", "file:///private", "../private", "token=secret", ".",
            "lgc-phone:previous", "lgc-action:previous", "lgc-id:previous", "SESSDATA=fixture", "BDUSS=fixture" })
            check(!LinkSyncPolicy.PortableId(unsafeId),"Unsafe record identities remain local");
        var bookmark = new SyncItem(4,"work:42",1,Hash,"作品");
        check(LinkSyncPolicy.Valid(bookmark,LinkScope.Favorites,2) &&
            !LinkSyncPolicy.Valid(bookmark with { Episode = "第1集" },LinkScope.All,2) &&
            !LinkSyncPolicy.Valid(bookmark with { Position = 12 },LinkScope.All,2) &&
            !LinkSyncPolicy.Valid(bookmark with { Value = "private" },LinkScope.All,2) &&
            !LinkSyncPolicy.Valid(bookmark with { Title = "Cookie: fixture" },LinkScope.All,2) &&
            !LinkSyncPolicy.Valid(sample[0] with { Site = Hash },LinkScope.All,2),
            "Each selected category accepts only its own fields and no credential or session labels");
        var legacyFavorite = JsonSerializer.SerializeToElement(new { rows = new[] {
            bookmark with { Line = "1", Episode = "2", Position = 100, Duration = 200 } } },JsonSerializerOptions.Web);
        check(LinkSyncPolicy.Decode(legacyFavorite,LinkScope.Favorites,2).Single() == bookmark,
            "Legacy favorites retain the card without transferring a viewing history into the library");
        var repo = new ImportedRepository(Site.RepositoryUrl,"目录验收",new ConfigDocument { Sites = [Site] })
            { ResolvedUrl = "https://mirror.example.org/final.json" };
        await db.SetSettingAsync("source.imports", JsonSerializer.Serialize(new[] {repo},JsonUtil.Options),token);
        await services.Config.InvalidateImportsCacheAsync(token);
        check(LinkIdentity.Digest(services.Config.FindSite(Site.Key)!) == Hash, "Redirected subscriptions retain the same Android identity after reload");
        await CheckSyncLegacyLibraryAsync(services,check,token);
        await ProgressSyncRegressions.CheckStorageAsync(services,Site,check,token);
        var relative = new SourceSite { RepositoryUrl = Site.RepositoryUrl, Key = "relative", Type = 3, Api = "csp_NiuLai",
            Jar = "./component.jar", Ext = JsonSerializer.SerializeToElement("./rules.json") };
        TV.Services.Configuration.SourceConfigService.NormalizeLinks(new ConfigDocument { Sites = [relative] },
            new Uri("https://mirror.example.org/folder/final.json"));
        check(relative.Jar == "https://mirror.example.org/folder/component.jar" &&
            relative.Ext.GetString() == "https://mirror.example.org/folder/rules.json" && relative.RepositoryUrl == Site.RepositoryUrl,
            "Relative resources resolve against the redirect destination without changing subscription identity");
        var prefs = new TypePreferences { Scale = 113.42, Body = "Local Typeface", Caption = "My Subtitle Font" };
        await db.SetSettingAsync(TypePreferences.StorageKey,JsonSerializer.Serialize(prefs),token);
        var stamp = await db.GetSettingAsync(LinkSyncPolicy.ClockKey(TypePreferences.StorageKey),token);
        await db.SetSettingAsync(TypePreferences.StorageKey,JsonSerializer.Serialize(prefs with { Body = "Local Font" }),token);
        check(stamp == await db.GetSettingAsync(LinkSyncPolicy.ClockKey(TypePreferences.StorageKey),token) &&
            LinkSyncPolicy.Preference("scale","1.251",true) == null && LinkSyncPolicy.Preference("scale","1e0",true) == null,
            "Local font changes do not publish a scale revision and invalid scales are rejected");
        await db.SetSettingAsync("ui.theme","3",token);
        await db.SetSettingAsync("playback.resume","true",token);
        await db.SetSettingAsync("ui.animations","false",token);
        var id = DatabaseService.GetVodId(Site.Key, "pc-17");
        var vod = new VodItem { Id = "pc-17", Name = "电脑进度", SiteKey = Site.Key, SiteName = Site.Name };
        var play = new PlaybackRequest { SiteKey = Site.Key, VodId = vod.Id, Title = vod.Name, Item = vod,
            Url = "https://media.example.org/test?private=fixture", Headers = new() { ["Authorization"] = "test-only" },
            Lines = [new PlaybackLine { Name = "main", Episodes = [new Episode { Name = "第1集" }] }] };
        await db.SaveHistoryAsync(play, 24120, 100000, token);
        await db.SetFavoriteAsync(id,vod.Name,"","Vod",Site.Name,JsonSerializer.Serialize(vod,JsonUtil.Options),true,token);
        var sync = new LinkSync(db, () => services.Config);
        var sent = await sync.SnapshotAsync(LinkScope.All, token);
        var json = JsonSerializer.Serialize(sent, JsonSerializerOptions.Web);
        check(!json.Contains("private") && !json.Contains("Authorization") && !json.Contains("test-only") &&
            sent.Count(r => r.Id == "pc-17") == 2, "Playback URL and headers stay local for history and favorites");
        check(sent.Any(r => r.Scope == 1 && r.Id == Site.RepositoryUrl) && sent.Any(r => r.Id == "motion" && r.Value == "true") &&
            sent.Any(r => r.Id == "theme" && r.Value == "summerLight"), "Portable repositories and preference units use the Android contract");
        check(sent.Any(r => r.Id == "scale" && r.Value == "1.1342") && !json.Contains("Local Font") &&
            !json.Contains("My Subtitle Font"), "Only the scale crosses the connection");
        var pc = sent.Single(r => r.Id == "pc-17" && r.Scope == 2);
        var time = pc.At;
        var reply = JsonSerializer.SerializeToElement(new { rows = new[] {
            pc with { Position = 500, At = time - 1 }, pc with { Id = "android-1", Position = 9100 },
            pc with { Id = "android-1", At = time - 2, Position = 1000 },
            pc with { Id = "https://example.org/video?secret", Position = 100000 },
            pc with { Id = "negative", Position = -5 }, pc with { Id = "future", At = time + 86400000 },
            new SyncItem(8,"source.allowExternalExecutables",time,Value:"true"),
            new SyncItem(8,"scale",time+5,Value:"1.0843"),
            new SyncItem(8,"theme",time+5,Value:"classicLight") } }, JsonSerializerOptions.Web);
        check(LinkSyncPolicy.Decode(reply,LinkScope.History,time).Count == 2, "Rejects invalid identities, future clocks, duplicates and denied categories");
        var (applied,_) = await sync.MergeAsync(LinkScope.History, sent, reply, token);
        var fresh = await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"android-1"), token);
        check(applied == 1 && fresh?.PositionMs == 9100 && fresh.ReadRequest() is { LinkedSiteDigest: not null, Url: "" } &&
            (await db.GetHistoryEntryAsync(id, token))?.PositionMs == 24120, "Newest episode wins and imported records contain no stream address");
        check((await db.GetSettingAsync("ui.theme", token)) == "3", "History grant cannot update preferences");
        var second = await sync.MergeAsync(LinkScope.History,sent,reply,token);
        check(second.Applied == 0, "Replay of an acknowledged snapshot is idempotent");
        await db.DeleteHistoryAsync(fresh!.Id,token);
        check((await sync.MergeAsync(LinkScope.History,sent,reply,token)).Applied == 0 &&
            await db.GetHistoryEntryAsync(fresh.Id,token) == null, "Removed history is not resurrected by the other device");
        await Task.Delay(15,token);
        await db.SetSettingAsync("ui.theme","4",token);
        await sync.MergeAsync(LinkScope.Preferences,sent,reply,token);
        var adjusted = JsonSerializer.Deserialize<TypePreferences>((await db.GetSettingAsync(TypePreferences.StorageKey,token))!);
        check(adjusted is { Scale: 108.43, Body: "Local Font", Caption: "My Subtitle Font" },
            "A phone scale update preserves the desktop font selections");
        check((await db.GetSettingAsync("ui.theme", token)) == "4", "An in-flight reply cannot overwrite a later local preference");
        check((await sync.MergeAsync(LinkScope.History,sent,reply,token,"second-device")).Applied == 1 &&
            (await db.GetHistoryEntryAsync(fresh.Id,token))?.PositionMs == 9100, "New device starts with independent sync acknowledgements");
        await db.DeleteHistoryAsync(fresh.Id,token);
        await CheckSyncCapacityAsync(services, repo, check, token);
    }

    private static async Task CheckSyncLegacyLibraryAsync(AppServices services,Action<bool,string> check,CancellationToken token)
    {
        var db = services.Database;
        var work = "legacy-library-" + Guid.NewGuid().ToString("N");
        var id = DatabaseService.GetVodId(Site.Key,work);
        var item = new VodItem { SiteKey = Site.Key, SiteName = Site.Name, Id = work, Name = "旧版历史" };
        var play = new PlaybackRequest { SiteKey = Site.Key, VodId = work, Title = item.Name, Item = item,
            Lines = [new PlaybackLine { Name = "主线", Episodes = [
                new Episode { Name = "第1集" },new Episode { Name = "第2集" }] }] };
        try
        {
            var old = JsonSerializer.Serialize(item,JsonUtil.Options);
            check(!old.Contains("LibrarySiteDigest",StringComparison.Ordinal) && LinkSync.CanOpenSaved(services,Site.Key,null),
                "Single-source legacy records remain readable without a new library property");
            await db.SaveHistoryAsync(play,1100,10000,token);
            await db.SetFavoriteAsync(id,item.Name,"","Vod",item.SiteName,old,true,token);
            LinkSync.BindLibraryItem(services,LinkSync.BoundSite(services,Site.Key,Hash),item);
            check((await db.GetVodHistoryAsync(item,token))?.Id == id && await db.IsVodFavoriteAsync(item,token) &&
                (await db.GetEpisodeProgressAsync(play,token))?.PositionMs == 1100,
                "A verified unambiguous site can recover legacy history, episode progress and favorite in place");
            await db.SaveHistoryAsync(play,1200,10000,token);
            await db.SetVodFavoriteAsync(item,true,token);
            var saved = (await db.GetHistoryEntryAsync(id,token))?.ReadRequest();
            var favorite = (await db.GetFavoritesAsync(DatabaseService.LinkQueryLimit,token)).Single(row => row.Id == id);
            check(saved?.Item?.LibrarySiteDigest == Hash && saved.LinkedSiteDigest == null && !saved.Item.FromLinkedDevice &&
                JsonSerializer.Deserialize<VodItem>(favorite.DataJson,JsonUtil.Options)?.LibrarySiteDigest == Hash &&
                await db.GetHistoryEntryAsync(DatabaseService.PendingHistoryId(play),token) == null,
                "An ordinary desktop write upgrades the original row without manufacturing phone authorization or a second key");
        }
        finally
        {
            await db.DeleteHistoryAsync(id,CancellationToken.None);
            await db.SetFavoriteAsync(id,"","","Vod","","",false,CancellationToken.None);
        }
    }

    private static async Task CheckSyncLibraryAsync(AppServices services,string otherDigest,Action<bool,string> check,
        CancellationToken token)
    {
        var db = services.Database;
        var key = "linked-library-" + Guid.NewGuid().ToString("N");
        var backup = Path.Combine(AppPaths.Root,key + ".json");
        PlaybackRequest Create(string digest)
        {
            var site = LinkSync.BoundSite(services,Site.Key,digest)!;
            var item = new VodItem { SiteKey = site.Key, SiteName = site.Name, Id = key, Name = site.Name };
            LinkSync.BindLibraryItem(services,site,item);
            return new PlaybackRequest
            {
                SiteKey = site.Key, VodId = key, Item = item, Title = item.Name, EpisodeIndex = 1,
                Lines = [new PlaybackLine { Name = "主线", Episodes = [
                    new Episode { Name = "第1集" }, new Episode { Name = "第2集" } ] }]
            };
        }
        var a = Create(Hash);
        var b = Create(otherDigest);
        var firstId = DatabaseService.GetRequestId(a);
        var secondId = DatabaseService.PendingHistoryId(b);
        try
        {
            check(a.Item!.LinkedSiteDigest == null && !a.Item.FromLinkedDevice &&
                a.Item.LibrarySiteDigest == Hash && b.Item!.LibrarySiteDigest == otherDigest &&
                DatabaseService.PendingHistoryId(a) != secondId,
                "Local library provenance isolates queued saves without granting linked playback");
            var itemJson = JsonSerializer.Serialize(a.Item,JsonUtil.Options);
            var decoded = JsonSerializer.Deserialize<VodItem>(itemJson,JsonUtil.Options);
            check(decoded?.Copy().LibrarySiteDigest == Hash && !decoded.AmbiguousLibraryKey &&
                !itemJson.Contains("AmbiguousLibraryKey",StringComparison.Ordinal) &&
                LinkSync.CanOpenSaved(services,Site.Key,Hash) && !LinkSync.CanOpenSaved(services,Site.Key,null),
                "The exact library digest survives serialization and copy but ambiguity is re-evaluated on each open");
            var raw = new VodItem { Id = key, SiteKey = Site.Key, FromLinkedDevice = true, LinkedSiteDigest = Hash,
                LibrarySiteDigest = otherDigest, LinkedCatalogSession = new object(), LinkedAction = true };
            check(VodClientRouter.DesktopCard(raw) is { FromLinkedDevice: false, LinkedSiteDigest: null,
                    LibrarySiteDigest: null, LinkedCatalogSession: null, LinkedAction: false },
                "Desktop media JSON cannot claim a linked session, source digest or action");
            await db.SaveHistoryAsync(a,1000,10000,token);
            await db.SetVodFavoriteAsync(a.Item!,true,token);
            check(await db.GetVodHistoryAsync(b.Item!,token) == null && !await db.IsVodFavoriteAsync(b.Item!,token),
                "Another repository with an identical site key and work ID inherits neither progress nor the favorite");
            await db.SaveHistoryAsync(b,2000,10000,token);
            await db.SetVodFavoriteAsync(b.Item!,true,token);
            check((await db.GetVodHistoryAsync(a.Item!,token))?.Id == firstId &&
                (await db.GetVodHistoryAsync(b.Item!,token))?.Id == secondId &&
                (await db.GetEpisodeProgressAsync(a,token))?.PositionMs == 1000 &&
                (await db.GetEpisodeProgressAsync(b,token))?.PositionMs == 2000 &&
                await db.IsVodFavoriteAsync(a.Item!,token) && await db.IsVodFavoriteAsync(b.Item!,token),
                "Local viewing and episode checkpoints are independent across colliding repository keys");
            var unknown = a.Copy();
            unknown.Item = new VodItem { SiteKey = Site.Key, Id = key, AmbiguousLibraryKey = true };
            var conflicts = new List<long>();
            var writer = new PlaybackHistoryWriter(db) { OnConflict = conflicts.Add };
            writer.Queue(unknown,4000,10000,7);
            await writer.FlushAsync(token);
            writer.Queue(unknown,5000,10000,7);
            await writer.FlushAsync(token);
            check(conflicts.SequenceEqual(new long[] { 7 }) && (await db.GetVodHistoryAsync(a.Item!,token))?.PositionMs == 1000 &&
                (await db.GetVodHistoryAsync(b.Item!,token))?.PositionMs == 2000,
                "An unresolved desktop write preserves both owners and reports the conflict only once during playback");
            var summary = await db.ExportUserDataBackupAsync(backup,token);
            check(summary.HistoryCount > 200 && summary.FavoritesCount > 720,
                "A backup includes rows beyond the default library display window");
            await db.SetVodFavoriteAsync(a.Item!,false,token);
            await db.DeleteHistoryAsync(firstId,token);
            await db.SaveHistoryAsync(b,3000,10000,token);
            check(await db.GetHistoryEntryAsync(firstId,token) == null &&
                (await db.GetEpisodeProgressAsync(b,token))?.PositionMs == 3000 &&
                !await db.IsVodFavoriteAsync(a.Item!,token) && await db.IsVodFavoriteAsync(b.Item!,token),
                "Deleting a legacy key does not reassign its sibling or drop the other favorite");
            await db.ImportUserDataBackupAsync(backup,token);
            check((await db.GetEpisodeProgressAsync(a,token))?.PositionMs == 1000 &&
                (await db.GetEpisodeProgressAsync(b,token))?.PositionMs == 3000 &&
                await db.IsVodFavoriteAsync(a.Item!,token) && await db.IsVodFavoriteAsync(b.Item!,token),
                "Restoring both owners keeps a newer checkpoint and reattaches each favorite to its own repository");
        }
        finally
        {
            if (File.Exists(backup)) File.Delete(backup);
            await db.DeleteHistoryAsync([firstId,secondId],CancellationToken.None);
            foreach (var id in new[] { firstId,secondId })
                await db.SetFavoriteAsync(id,"","","Vod","","",false,CancellationToken.None);
        }
    }

    private static async Task CheckSyncCapacityAsync(AppServices services, ImportedRepository original,
        Action<bool,string> check, CancellationToken token)
    {
        var db = services.Database;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 10_000;
        var histories = Enumerable.Range(1,300).Select(i =>
            new SyncItem(2,$"bulk-history-{i}",now,Hash,$"历史{i}","main","第1集",1000,100000)).ToList();
        var favorites = Enumerable.Range(1,720).Select(i =>
            new SyncItem(4,$"bulk-favorite-{i}",now,Hash,$"收藏{i}")).ToList();
        var sites = new Dictionary<string,SourceSite> { [Hash] = Site };
        var sync = new LinkSync(db, () => services.Config);
        try
        {
            var reply = JsonSerializer.SerializeToElement(new { rows = histories },JsonSerializerOptions.Web);
            check((await sync.MergeAsync(LinkScope.History,[],reply,token,"capacity")).Applied == 300 &&
                (await db.GetHistoryAsync(token)).Count == 200 &&
                (await db.GetHistoryAsync(DatabaseService.LinkQueryLimit,token)).Count(r => r.ReadRequest()?.VodId.StartsWith("bulk-history-",StringComparison.Ordinal) == true) == 300,
                "All 300 incoming histories remain readable through the bounded link query while the UI stays at 200");
            var localEntry = await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"pc-17"),token);
            await db.SaveHistoryAsync(localEntry!.ReadRequest()!,24120,100000,token);
            check((await db.GetHistoryAsync(DatabaseService.LinkQueryLimit,token)).Count(r =>
                    r.ReadRequest()?.VodId.StartsWith("bulk-history-",StringComparison.Ordinal) == true) == 300,
                "A local playback update keeps the complete synchronized phone history");
            var overflow = histories[0] with { Id = "older-overflow", At = now-100 };
            var rejectedHistory = await db.ApplyLinkedAsync([overflow],sites,token);
            check(rejectedHistory is { Count: 0, Deferred: 1 } && rejectedHistory.Accepted.Count == 0 &&
                await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,overflow.Id),token) == null,
                "A record outside the phone's history window is deferred, never acknowledged as saved");
            check((await db.ApplyLinkedAsync(favorites,sites,token)).Count == 720 &&
                (await db.GetFavoritesAsync(token)).Count == 200,
                "The library can retain 720 favorites without changing the default UI query");
            var visited = new HashSet<string>();
            for (var round = 0; round < 3; round++)
            {
                var batch = await sync.SnapshotAsync(LinkScope.Favorites,token);
                if (round == 0) check(batch.SequenceEqual(await sync.SnapshotAsync(LinkScope.Favorites,token)),
                    "An interrupted snapshot is retried without acknowledging its cursor");
                if (round == 1) check(sync.PendingBatch == 0 && batch.Count < 480,
                    "The 720-favorite sweep settles with a partial second frame");
                if (round == 2) check(sync.PendingBatch > 0 && batch.Count == 480,
                    "The next periodic sweep restarts after acknowledging the partial frame");
                var bytes = batch.Sum(row => JsonSerializer.SerializeToUtf8Bytes(row,JsonSerializerOptions.Web).Length + 1);
                check(batch.Count <= 480 && bytes <= 512 * 1024 &&
                    JsonSerializer.SerializeToUtf8Bytes(new { rows = batch },JsonSerializerOptions.Web).Length < LinkWire.MaxBytes,
                    "Real database snapshots obey the 480-row, 512-KiB rows and 2-MiB frame budgets");
                foreach (var row in batch.Where(row => row.Id.StartsWith("bulk-favorite-",StringComparison.Ordinal))) visited.Add(row.Id);
                sync.Delivered(batch);
            }
            check(visited.Count == 720,"All 720 favorites beyond the former SQL LIMIT 200 rotate onto the wire");
            sync.Bind("new-peer",LinkScope.Favorites);
            var reset = await sync.SnapshotAsync(LinkScope.Favorites,token);
            check(reset.Count == 480 && sync.PendingBatch > 0,"A new binding gets the first page despite an unfinished previous sweep");
            sync.Delivered(reset);
            sync.Bind("new-peer",LinkScope.All);
            check((await sync.SnapshotAsync(LinkScope.Favorites,token)).SequenceEqual(reset),
                "A new scope starts with its own first page");
            sync.Delivered(reset);
            sync.Bind("new-peer",LinkScope.All,SyncDirection.PhoneToComputer);
            check(sync.PendingBatch == 0 && sync.Excluded == 0, "Receive-only sync does not inherit outbound pagination");
            sync.Bind("new-peer",LinkScope.All,SyncDirection.ComputerToPhone);
            check((await sync.SnapshotAsync(LinkScope.Favorites,token)).SequenceEqual(reset),
                "Changing direction resets both cursors without changing the peer or scope");

            await db.DeleteSettingAsync("link.received.v1",token);
            sync = new LinkSync(db, () => services.Config);
            var first = await sync.SnapshotAsync(LinkScope.History | LinkScope.Favorites,token);
            var keys = first.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
            var outside = histories.First(row => !keys.Contains(row.Key));
            var older = outside with { At = outside.At - 1, Position = 500 };
            var stale = JsonSerializer.SerializeToElement(new { rows = new[] { older } },JsonSerializerOptions.Web);
            check((await sync.MergeAsync(LinkScope.History | LinkScope.Favorites,first,stale,token,"capacity")).Applied == 0 &&
                (await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,outside.Id),token))?.PositionMs == 1000,
                "An older local history outside the sent batch is compared against the complete local snapshot");
            var seen = JsonSerializer.Deserialize<Dictionary<string,long>>((await db.GetSettingAsync("link.received.v1",token))!)!;
            check(!seen.ContainsKey(older.Identity),"An unsent stale reply is not falsely acknowledged after a database rejection");
            var writeRace = await db.ApplyLinkedAsync([older],sites,token);
            check(writeRace.Count == 0 && writeRace.Accepted.Count == 0,
                "The write-lock recheck does not acknowledge a reply rejected by a newer local database revision");
            await db.DeleteHistoryAsync(DatabaseService.GetVodId(Site.Key,outside.Id),token);
            check((await sync.MergeAsync(LinkScope.History,[],stale,token,"capacity")).Applied == 1,
                "A revision never sent or accepted remains eligible after local removal instead of being falsely deduplicated");

            // The full release suite also seeds unrelated, unshareable rows.
            // Count only the *increase* caused by making this one key ambiguous.
            await sync.SnapshotAsync(LinkScope.History | LinkScope.Favorites,token);
            var excludedBeforeAmbiguity = sync.Excluded;
            var peers = Enumerable.Range(1,6).Select(i => new SourceSite
            {
                RepositoryUrl = $"https://example.org/peer{i}.json", Key = Site.Key, Name = $"同键仓{i}",
                Type = Site.Type, Api = Site.Api, Jar = Site.Jar, Ext = Site.Ext
            }).ToArray();
            var imports = new[] { original }.Concat(peers.Select(site =>
                new ImportedRepository(site.RepositoryUrl,site.Name,new ConfigDocument { Sites = [site] }))).ToArray();
            await db.SetSettingAsync("source.imports",JsonSerializer.Serialize(imports,JsonUtil.Options),token);
            await services.Config.InvalidateImportsCacheAsync(token);
            var otherHash = LinkIdentity.Digest(peers[0]);
            check(otherHash != Hash,"Same site keys in different repositories have distinct real digests");
            var other = LinkSync.BoundSite(services,Site.Key,otherHash);
            check(other?.RepositoryUrl == peers[0].RepositoryUrl &&
                LinkSync.SiteFor(services,new VodItem { SiteKey = Site.Key, LinkedSiteDigest = otherHash }) == other &&
                LinkSync.BoundSite(services,Site.Key,new string('a',64)) == null,
                "A matching digest can reopen an inactive repository without falling back to another site with the same key");
            var a = new SyncItem(2,"cross-shared",now,Hash,"原仓历史","main","第1集",2000,100000);
            var b = a with { Site = otherHash, Id = "cross-other", Title = "另一仓历史" };
            var explicitRows = new[] { a, b, a with { Scope = 4 }, b with { Scope = 4 } };
            var incoming = JsonSerializer.SerializeToElement(new { rows = explicitRows },JsonSerializerOptions.Web);
            check((await sync.MergeAsync(LinkScope.History | LinkScope.Favorites,[],incoming,token,"capacity")).Applied == 4,
                "Explicit digests receive both histories and favorites even when seven repositories share the same key");
            var snapshot = await sync.SnapshotAsync(LinkScope.History | LinkScope.Favorites,token);
            check(sync.Excluded == excludedBeforeAmbiguity + 2 && !snapshot.Any(row => row.Id == "pc-17"),
                "Unbound legacy history and favorite with a shared key are visibly excluded instead of assigned to the active repository");
            var cross = (await db.GetFavoritesAsync(DatabaseService.LinkQueryLimit,token)).Single(row => row.Id == DatabaseService.GetVodId(Site.Key,a.Id));
            var saved = JsonSerializer.Deserialize<VodItem>(cross.DataJson,JsonUtil.Options)!;
            check(saved.LinkedSiteDigest == Hash && saved.Copy().LinkedSiteDigest == Hash,
                "Verified favorite provenance persists in JSON and survives VodItem.Copy without carrying URLs or credentials");
            var found = new Dictionary<string,string>();
            for (var round = 0; round < 3; round++)
            {
                var batch = await sync.SnapshotAsync(LinkScope.History | LinkScope.Favorites,token);
                check(sync.Excluded == excludedBeforeAmbiguity + 2 && !batch.Any(row => row.Id == "pc-17"),
                    "Ambiguous legacy IDs stay out of each rotating history and favorite batch");
                foreach (var row in batch.Where(row => row.Id.StartsWith("cross-",StringComparison.Ordinal))) found[row.Key] = row.Site;
                sync.Delivered(batch);
            }
            check(explicitRows.All(row => found.GetValueOrDefault(row.Key) == row.Site),
                "Bound records are exported under their exact original digest despite duplicate keys and a different active repository");
            var later = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
            var collision = new[] {
                a with { Site = otherHash, At = now + 100, Position = 9000 },
                a with { Scope = 4, Site = otherHash, At = now + 100 },
                a with { Id = "pc-17", At = later, Position = 9000 },
                a with { Scope = 4, Id = "pc-17", At = later } };
            var blocked = JsonSerializer.SerializeToElement(new { rows = collision },JsonSerializerOptions.Web);
            var rejected = await sync.MergeAsync(LinkScope.History | LinkScope.Favorites,[],blocked,token,"capacity");
            var existing = await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,a.Id),token);
            check(rejected.Applied == 0 && rejected.Deferred == 4 && existing?.PositionMs == 2000 &&
                existing.ReadRequest()?.LinkedSiteDigest == Hash &&
                JsonSerializer.Deserialize<VodItem>((await db.GetFavoritesAsync(DatabaseService.LinkQueryLimit,token))
                    .Single(row => row.Id == cross.Id).DataJson,JsonUtil.Options)?.LinkedSiteDigest == Hash &&
                (await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"pc-17"),token))?.PositionMs == 24120,
                "Legacy key/id primary-key collisions cannot overwrite a different digest or unknown shared-key provenance");
            seen = JsonSerializer.Deserialize<Dictionary<string,long>>((await db.GetSettingAsync("link.received.v1",token))!)!;
            check(collision.All(row => !seen.ContainsKey(row.Identity)) &&
                (await sync.MergeAsync(LinkScope.History | LinkScope.Favorites,[],blocked,token,"capacity")).Deferred == 4,
                "Rejected cross-repository collisions are not remembered as successful synchronization");
            await db.DeleteHistoryAsync(DatabaseService.GetVodId(Site.Key,a.Id),token);
            await db.SetFavoriteAsync(DatabaseService.GetVodId(Site.Key,a.Id),"","","Vod","","",false,token);
            var retry = JsonSerializer.SerializeToElement(new { rows = collision.Take(2) },JsonSerializerOptions.Web);
            check((await sync.MergeAsync(LinkScope.History | LinkScope.Favorites,[],retry,token,"capacity")).Applied == 2 &&
                (await db.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,a.Id),token))?.ReadRequest()?.LinkedSiteDigest == otherHash,
                "A deferred digest can be imported after the conflicting legacy ID is explicitly removed");
            await CheckSyncLibraryAsync(services,otherHash,check,token);
        }
        finally
        {
            var ids = histories.Select(row => DatabaseService.GetVodId(Site.Key,row.Id))
                .Concat(new[] { "cross-shared", "cross-other", "older-overflow" }.Select(id => DatabaseService.GetVodId(Site.Key,id)));
            foreach (var batch in ids.Chunk(200)) await db.DeleteHistoryAsync(batch,token);
            foreach (var row in favorites.Concat(new[] { new SyncItem(4,"cross-shared",now), new SyncItem(4,"cross-other",now) }))
                await db.SetFavoriteAsync(DatabaseService.GetVodId(Site.Key,row.Id),"","","Vod","","",false,token);
            await db.SetSettingAsync("source.imports",JsonSerializer.Serialize(new[] { original },JsonUtil.Options),token);
            await services.Config.InvalidateImportsCacheAsync(token);
            await db.DeleteSettingAsync("link.received.v1",token);
        }
    }

    private static async Task CheckBrowseCardsAsync(SiteLink link, VodClientRouter router, SslStream tls,
        Action<bool,string> check, CancellationToken token)
    {
        const string handle = "11773355aabbccdd11773355aabbccdd";
        const string card = "11223344556677889900aabbccddeeff";
        const string node = "99aa55112233445599aa551122334455";
        var rows = new object[]
        {
            new { vod_id = LinkCatalog.Title + handle, vod_name = "片单", vod_tag = "title", vod_play_url = "bad" },
            new { vod_id = LinkCatalog.Folder + card, vod_name = "目录", vod_tag = "folder", lgc_node = node },
            new { vod_id = "unsafe-folder", vod_name = "目录", vod_tag = "folder" },
            new { vod_id = LinkCatalog.Entry + node, vod_name = "错误标识", lgc_card = card }
        };
        var envelope = JsonSerializer.SerializeToElement(new { list = rows });
        try { LinkCatalog.Parse(envelope,Site,"home",""); throw new InvalidOperationException("Unnegotiated cards accepted"); }
        catch (SiteUnavailableException) { }
        var pending = router.GetHomeAsync(Site,token);
        var query = await LinkWire.ReadAsync(tls,token);
        async Task Reply(JsonElement frame, object payload) => await LinkWire.WriteAsync(tls,
            new { kind="result", id=frame.GetProperty("id").GetInt64(), hash=Hash, data=payload },token);
        await Reply(query,envelope);
        var home = await pending;
        check(home.List.Count == 2 && home.List[0].LinkedTitle && home.List[0].PlayUrl == "" &&
            home.List[1].LinkedFolder && !home.List[1].LinkedAction,
            "Only negotiated metadata and read-only folders survive without creating a playable episode");
        var folder = home.List[1];
        var pages = new LinkedFolderPages(folder);
        var read = link.ReadAsync(Site,"folder",card,1,null,token,folder);
        var frame = await LinkWire.ReadAsync(tls,token);
        check(frame.String("op") == "folder" && frame.String("value") == card &&
            !frame.TryGetProperty("card",out _) && !frame.GetRawText().Contains("目录"),
            "Folder browsing uses the session handle alone and never dispatches a write action");
        await Reply(frame,new { page=1,pagecount=3,list=new[] {
            new { vod_id=LinkCatalog.Entry+handle,vod_name="作品",lgc_card=handle,lgc_node=node } } });
        var row = pages.Append(await read,1).Single();
        try { pages.Append(await read,2); throw new InvalidOperationException("A reply from the previous page was reused"); }
        catch (SiteUnavailableException) { }
        check(pages.Next == 2 && row.LinkedTemporary && row.LinkedCard == handle &&
            !LinkSyncPolicy.Valid(new SyncItem((int)LinkScope.History,row.Id,1,Hash,"作品"),LinkScope.History,2),
            "Private folder entry aliases cannot become portable history");
        var more = link.ReadAsync(Site,"folder",card,2,null,token,folder);
        var next = await LinkWire.ReadAsync(tls,token);
        await Reply(next,new { page=2,pagecount=3,list=new[] {
            new { vod_id=LinkCatalog.Entry+card,vod_name="作品",lgc_card=card,lgc_node=node } } });
        check(next.GetProperty("page").GetInt32() == 2 && pages.Append(await more,2).Count == 0 &&
            pages.Next == 0 && pages.Rows.Count == 1,"A repeated folder page with renewed handles terminates automatic paging");
        var clicked = router.GetCardDetailAsync(Site,row,token);
        var detail = await LinkWire.ReadAsync(tls,token);
        check(detail.String("op") == "detail" && detail.String("card") == handle && detail.String("value") == row.Id,
            "A file selection sends only the matching phone-issued card evidence");
        await Reply(detail,new { list=new[] { new { vod_id=row.Id,vod_name=row.Name,lgc_card=handle,
            vod_play_from="A",vod_play_url="正片$lgc-phone:" + node } } });
        var item = await clicked;
        check(item.PlayUrl.Contains(LinkEpisode.PhoneMarker + Hash + ":" + node) &&
            item.LinkedCard == handle && !VodClientRouter.DesktopCard(item).LinkedTemporary &&
            VodClientRouter.DesktopCard(item).LinkedCard == null, "Folder media retains episode identity without granting desktop authority");
        var request = router.GetCardDetailAsync(Site,row,token);
        var challenge = await LinkWire.ReadAsync(tls,token);
        var notice = new { detailNotice=new { vod_tag="action",vod_name="扫码",vod_id="lgc-action:" + card } };
        await Reply(challenge,notice);
        var result = await request;
        check(result.LinkedAction && result.Id != row.Id && result.PlayUrl == "" &&
            ReferenceEquals(result.LinkedCatalogSession,row.LinkedCatalogSession),
            "A detail challenge is a manual menu instead of a mismatched movie or automatic submission");
        try { LinkCatalog.Parse(JsonSerializer.SerializeToElement(notice),Site,"detail",row.Id,true,false,true,handle);
            throw new InvalidOperationException("Unapproved detail action accepted"); }
        catch (SiteUnavailableException) { }
        var stale = folder.Copy();
        stale.LinkedCatalogSession = new object();
        try { await link.ReadAsync(Site,"folder",card,1,null,token,stale); throw new InvalidOperationException("Stale folder accepted"); }
        catch (SiteUnavailableException) { }
        var changed = new LinkedFolderPages(stale);
        try { changed.Append(await read,1); throw new InvalidOperationException("Foreign folder page accepted"); }
        catch (SiteUnavailableException) { }
        check(changed.Rows.Count == 0 && changed.Next == 1, "A stale folder cannot fetch or publish a different session's response");
    }

    private static async Task<SslStream> OpenAsync(string pin, string proofKey, string key, CancellationToken token, bool playback = false)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, LinkWire.Port, token);
        var tls = new SslStream(client.GetStream(), false,
            (_, cert, _, _) => cert != null && cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "cinema" }, token);
            var hello = await LinkWire.ReadAsync(tls, token);
            if (!hello.GetProperty("browseCards").GetBoolean() || !hello.GetProperty("playback").GetBoolean() || !hello.GetProperty("interaction").GetBoolean() ||
                !hello.GetProperty("splitAudio").GetBoolean()) throw new InvalidDataException("Missing media or interaction negotiation");
            await LinkWire.WriteAsync(tls, new
            {
                kind = "auth", version = 1, name = "Android QA", key,
                proof = LinkWire.Proof(proofKey, hello.String("nonce")),
                sites = new[] { new { hash = Hash, search = true, playback, interaction = playback, browseCards = playback } }
            }, token);
            if ((await LinkWire.ReadAsync(tls, token)).String("kind") != "ready") throw new IOException();
            return tls;
        }
        catch { tls.Dispose(); client.Dispose(); throw; }
    }

    private static async Task ExpectRejectedAsync(string pin, string proof, CancellationToken token)
    {
        try { using var unexpected = await OpenAsync(pin, proof, LinkWire.RandomKey(), token); }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { return; }
        throw new InvalidOperationException("Unexpected link authentication");
    }

    private static async Task WaitForSweepAsync(SiteLink link, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(22));
        while (true)
        {
            var state = link.SyncStatus;
            if (state.Contains("已同步") && !state.Contains("分批")) return;
            await Task.Delay(30,limit.Token);
        }
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(30, token);
    }

    private static Task SendAsync(SslStream tls, JsonElement frame, string id, CancellationToken token) =>
        LinkWire.WriteAsync(tls, new
        {
            kind = "result", id = frame.GetProperty("id").GetInt64(), hash = Hash,
            data = new { page = 1, pagecount = 2, @class = new[] { new { type_id = "1", type_name = "电影" } },
                list = new[] { new { vod_id = id, vod_name = "目录验收", vod_play_from = "主线$$$备用",
                    vod_play_url = id == "search" ? "第一集$https://media.example.org/one.mp4#第二集$https://media.example.org/two.mp4$$$第一集$https://media.example.org/other.mp4" :
                        "第一集$https://media.example.org/one.mp4#恶意$http://127.0.0.1/p.mp4#本机$file:///private$$$第一集$https://media.example.org/two.m3u8",
                    vod_pic = "http://192.168.0.1/private", SiteKey = "forged" } } }
        }, token);

    private static async Task<LinkRangeMedia?> VerifyLinkedPlaybackAsync(AppServices services, PlaybackRequest resume,
        Action<bool,string> check, CancellationToken token, Func<long, long, Task>? saveProgress = null, bool expectProxy = false)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(TimeSpan.FromSeconds(80));
        var request = await services.Playback.ResolveAsync(resume, new QualityOption("自动", 0), guard.Token);
        if (expectProxy)
            check(request.PhoneMedia is { Active: true } && request.Url == resume.Url &&
                request.Headers.Count == 0 && request.PreviewUrl == null && request.Subtitles.Count == 0,
                "A paired phone supplies a private media input without exporting its proxy address or credentials");
        var pcm = new PlaybackStabilityRegressions.PcmMeter();
        using var player = pcm.CreatePlayer(true);
        player.HardwareDecoding = false;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);
        await player.PlayAsync(request, guard.Token);
        while (true)
        {
            var current = await player.ReadSnapshotAsync(guard.Token);
            if (current.State == LibVLCSharp.Shared.VLCState.Error)
                throw new IOException("Native playback of the synchronized selection failed.");
            if (!current.PositionPending && current.TimeMs >= 44412 && current.State == LibVLCSharp.Shared.VLCState.Playing &&
                current.AudioTrack >= 0 && current.VideoFormat != null && pcm.Frames >= 48000 && pcm.HasSignal)
            {
                using var observed = player.MediaPlayer.Media!;
                var stats = observed.Statistics;
                Console.WriteLine($"Linked Android media: t={current.TimeMs} video={stats.DecodedVideo} audio={stats.DecodedAudio} pcm={pcm.Frames}");
                check(stats.DecodedVideo > 20 && stats.DecodedAudio > 20 && current.TimeMs < 57000,
                    "Android-selected stream resumes near the saved time with decoded video and audible PCM");
                if (saveProgress != null) await saveProgress(current.TimeMs, current.LengthMs);
                var lastVideo = stats.DecodedVideo;
                var lastPcm = pcm.Frames;
                if (expectProxy)
                {
                    player.Seek(12400);
                    while (true)
                    {
                        var rewound = await player.ReadSnapshotAsync(guard.Token);
                        if (rewound.State == LibVLCSharp.Shared.VLCState.Error)
                            throw new IOException("Reverse phone media seek failed.");
                        if (!rewound.PositionPending && rewound.TimeMs is >= 13200 and < 18500 &&
                            rewound.State == LibVLCSharp.Shared.VLCState.Playing &&
                            observed.Statistics.DecodedVideo > lastVideo + 10 && pcm.Frames > lastPcm + 24000)
                        {
                            Console.WriteLine($"Linked Android reverse seek: t={rewound.TimeMs} video={observed.Statistics.DecodedVideo} pcm={pcm.Frames}");
                            check(true, "Reverse seek reads fresh video and PCM from the phone");
                            break;
                        }
                        await Task.Delay(80, guard.Token);
                    }
                    lastVideo = observed.Statistics.DecodedVideo;
                    lastPcm = pcm.Frames;
                    player.Seek(45200);
                }
                var lastTime = current.TimeMs;
                var length = current.LengthMs;
                while (true)
                {
                    await Task.Delay(100, guard.Token);
                    var sample = await player.ReadSnapshotAsync(guard.Token);
                    if (sample.State == LibVLCSharp.Shared.VLCState.Error) throw new IOException("Linked playback interrupted.");
                    if (sample.State == LibVLCSharp.Shared.VLCState.Ended) break;
                    lastTime = Math.Max(lastTime, sample.TimeMs);
                }
                var final = observed.Statistics;
                Console.WriteLine($"Linked Android end: t={lastTime}/{length} video={final.DecodedVideo} audio={final.DecodedAudio} pcm={pcm.Frames}");
                check(length > 50000 && lastTime > length - 2500 && final.DecodedVideo > lastVideo + 90 && pcm.Frames > lastPcm + 200000,
                    "Android-selected media reaches its natural end with ongoing video and audio");
                await player.StopAsync();
                return request.PhoneMedia;
            }
            await Task.Delay(100, guard.Token);
        }
    }

    private sealed class EpisodeFixture(string body, string? redirect = null) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public HttpRequestMessage? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Count++;
            Request = request;
            var response = new HttpResponseMessage(redirect == null ? HttpStatusCode.OK : HttpStatusCode.Found)
            {
                RequestMessage = request, Content = new StringContent(body)
            };
            if (redirect != null) response.Headers.Location = new Uri(redirect);
            return Task.FromResult(response);
        }
    }

    private sealed class SlowEpisodeFixture : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite,token);
            throw new InvalidOperationException();
        }
    }

    private sealed class StalledMediaStream : MemoryStream
    {
        internal readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> memory,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            var frame = JsonElement.Parse(memory.Span[4..]);
            if (frame.String("kind") == "query" && frame.String("op") == "range") Asked.TrySetResult();
            if (frame.String("kind") == "cancel") Cancelled.TrySetResult();
            return ValueTask.CompletedTask; // Deliberately withhold the reply.
        }
    }

    private static async Task CheckStalledMediaAsync(Action<bool,string> check, CancellationToken token)
    {
        var marker = LinkEpisode.PhoneMarker + Hash + ":" + new string('a',32);
        var first = new byte[LinkRangeMedia.Opening];
        "ftyp"u8.CopyTo(first.AsSpan(4));
        var opening = JsonSerializer.SerializeToElement(new { mediaRange = new string('f',32),
            size = 1024*1024, offset = 0, bytes = first });
        foreach (var action in new[] { "seek","stop","close","disconnect" })
        {
            using var wire = new StalledMediaStream();
            using var session = new LinkSession(wire,token,LinkMedium.Usb) { Ready = true };
            session.SetSites(JsonSerializer.SerializeToElement(new { sites = new[] {
                new { hash=Hash,search=false,playback=true,mediaRange=true } } }));
            var source = LinkRangeMedia.Create(session,Site,Hash,marker,opening);
            var req = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = Site.Key, Url = marker,
                PhoneMedia = source, Item = new VodItem { FromLinkedDevice = true, SiteKey = Site.Key,
                    LinkedSiteDigest = Hash, LinkedCatalogSession = session.CatalogStamp } };
            using var input = source.CreateInput(req);
            if (!input.Open(out _) || !input.Seek(LinkRangeMedia.Opening)) throw new IOException("Cannot start media read");
            var target = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            var read = Task.Run(() => input.Read(target,32));
            try
            {
                await wire.Asked.Task.WaitAsync(TimeSpan.FromSeconds(3),token);
                var started = Environment.TickCount64;
                var changed = Task.Run(() =>
                {
                    if (action == "seek") return input.Seek(0);
                    if (action == "stop") input.CancelPending();
                    if (action == "close") input.Close();
                    if (action == "disconnect") session.Dispose();
                    return true;
                });
                if (!await changed.WaitAsync(TimeSpan.FromSeconds(2),token)) throw new IOException("Seek refused");
                var status = await read.WaitAsync(TimeSpan.FromSeconds(2),token);
                if (action != "disconnect") await wire.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2),token);
                var elapsed = Environment.TickCount64 - started;
                check(status == -1 && elapsed < 2000, $"A stalled phone read is released by {action} in {elapsed} ms");
                if (action == "seek")
                    check(input.Read(target,32) == 32 && System.Runtime.InteropServices.Marshal.ReadByte(target,4) == 'f',
                        "A cancelled read cannot invalidate the target of a newer seek");
            }
            finally
            {
                input.CancelPending();
                await read;
                System.Runtime.InteropServices.Marshal.FreeHGlobal(target);
            }
        }
    }

    private static void CheckRangeMedia(Action<bool,string> check,CancellationToken token)
    {
        var handle = new string('f',32);
        var marker = LinkEpisode.PhoneMarker + Hash + ":" + new string('a',32);
        var mp4 = new byte[32];
        "ftyp"u8.CopyTo(mp4.AsSpan(4));
        JsonElement Sites(bool playback,bool mediaRange) => JsonSerializer.SerializeToElement(new {
            sites = new[] { new { hash = Hash, search = false, playback, mediaRange } }
        });
        using var session = new LinkSession(new MemoryStream(),token,LinkMedium.Usb) { Ready = true };
        using var radio = new LinkSession(new MemoryStream(),token,LinkMedium.Bluetooth) { Ready = true };
        radio.SetSites(Sites(true,true));
        session.SetSites(Sites(true,false));
        check(!radio.SupportsRange(Hash) && !session.SupportsRange(Hash),"No range transfer by Bluetooth or without explicit permission");
        session.SetSites(Sites(false,true));
        check(!session.SupportsRange(Hash),"Media transfer also requires the episode permission");
        session.SetSites(Sites(true,true));
        check(session.SupportsRange(Hash) && !session.SupportsRange(new string('b',64)),
            "Range addresses are scoped to one granted component");
        static bool Valid(string offset,string length) => LinkRangeMedia.ValidWindow(new Dictionary<string,string>
            { ["offset"] = offset, ["length"] = length });
        check(Valid("0","393216") && !Valid("0","393217") && !Valid("1","0") &&
            !Valid("-1","1") && !Valid("01","1") && !Valid("1","+4") && !Valid("8796093022208","1") &&
            !Valid("9223372036854775807","1") && !LinkRangeMedia.ValidWindow(null) &&
            !LinkRangeMedia.ValidWindow(new Dictionary<string,string> { ["offset"]="0",["length"]="1",["uri"]="x" }),
            "Non-canonical offsets, oversized reads and smuggled arguments are denied");
        var opening = JsonSerializer.SerializeToElement(new { mediaRange = handle, offset = 0, size = 32L, bytes = mp4 });
        foreach (var item in new object[] {
            new { mediaRange = handle, size = 32, bytes = mp4 },
            new { mediaRange = handle, offset = 1, size = 32, bytes = mp4 },
            new { mediaRange = handle, offset = 0, size = 33, bytes = mp4 },
            new { mediaRange = handle, offset = 0, size = LinkRangeMedia.Limit + 1, bytes = mp4 },
            new { mediaRange = handle, offset = 0, size = 32, bytes = new byte[32] },
            new { mediaRange = handle, offset = 0, size = 32, bytes = new string('%',44) },
            new { mediaRange = handle, offset = 0, size = 32, bytes = mp4, url = "file:///unused" },
            new { mediaRange = "id", offset = 0, size = 32, bytes = mp4 }
        })
        {
            try
            {
                LinkRangeMedia.Create(session, Site, Hash, marker, JsonSerializer.SerializeToElement(item));
                throw new InvalidOperationException("Invalid media opening accepted");
            }
            catch (Exception ex) when (ex is SiteUnavailableException or InvalidDataException)
            { check(true, "Invalid phone byte envelope refused before native playback"); }
        }
        var source = LinkRangeMedia.Create(session,Site,Hash,marker,opening);
        var request = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = Site.Key, Url = marker,
            PhoneMedia = source, Item = new VodItem { FromLinkedDevice = true, SiteKey = Site.Key, LinkedSiteDigest = Hash,
                LinkedCatalogSession = session.CatalogStamp } };
        check(!JsonSerializer.Serialize(request).Contains(handle,StringComparison.Ordinal),
            "Saving history cannot export the private media handle");
        using var input = source.CreateInput(request);
        check(input.Open(out var size) && size == 32 && input.Seek(32) && input.Read(0,1) == 0 &&
            !input.Seek(33) && input.Seek(0) && input.Read(0,1) == -1,
            "Range input bounds and null buffers stay inside the native callback");
        var changed = request.Copy();
        changed.Url = marker[..^1] + "b";
        try { source.CreateInput(changed); throw new InvalidOperationException("Episode mismatch allowed"); }
        catch (SiteUnavailableException) { check(true, "A different episode cannot reuse a phone input"); }
        request.LinkedSiteDigest = Hash;
        request.Item.LinkedSiteDigest = new string('e',64);
        try { source.CreateInput(request); throw new InvalidOperationException("Digest mismatch allowed"); }
        catch (SiteUnavailableException) { check(true, "A request hash cannot mask a conflicting source"); }
        request.Item.LinkedSiteDigest = Hash;
        request.Item.LinkedCatalogSession = null;
        try { source.CreateInput(request); throw new InvalidOperationException("Null stamp allowed"); }
        catch (SiteUnavailableException) { check(true, "A restored row cannot reopen private bytes before resolving its detail"); }
        request.Item.LinkedCatalogSession = radio.CatalogStamp;
        try { source.CreateInput(request); throw new InvalidOperationException("Session mismatch allowed"); }
        catch (SiteUnavailableException) { check(true, "A different connection cannot reuse a phone input"); }
        input.CancelPending();
        check(!input.Seek(0) && input.Read(0,1) == -1 && !input.Open(out _),
            "Stop cancels a pending input and cannot reopen cached bytes");
        session.SetSites(Sites(true,false));
        check(!source.Active,"Revocation stops the underlying media");
    }

    private static async Task CheckEpisodesAsync(Action<bool,string> check, SourceSite sample, CancellationToken token)
    {
        CheckRangeMedia(check,token);
        await CheckStalledMediaAsync(check,token);
        var t4 = new SourceSite { RepositoryUrl = Site.RepositoryUrl, Key = "t4", Type = 4,
            Api = "https://catalog.example.org/api?source=box&play=old&flag=x&extend=old",
            Header = sample.Header, Ext = JsonSerializer.SerializeToElement("desktop") };
        var numeric = LinkCatalog.Parse(JsonSerializer.SerializeToElement(
            new { page = "2", pagecount = "003", total = "50", limit = 20 }),t4,"category","1");
        check(numeric.Page == 2 && numeric.PageCount == 3 && numeric.Total == 50 && numeric.Limit == 20,
            "String and number pagination keep the next Android catalog page available");
        var malformed = LinkCatalog.Parse(JsonSerializer.SerializeToElement(
            new { page = " 2", pagecount = "2147483648", total = true, limit = 0.5 }),t4,"search","");
        check(malformed.Page == 0 && malformed.PageCount == 0 && malformed.Total == 0 && malformed.Limit == 0,
            "Invalid pagination cannot manufacture a next page");
        var endpoint = LinkEpisode.Endpoint(t4,"精选 & A","p2=a.b");
        check(endpoint?.Query == "?source=box&play=p2%3Da.b&flag=%E7%B2%BE%E9%80%89%20%26%20A&extend=desktop",
            "Desktop T4 query keeps local parameters and escapes episode, line and extension");
        foreach (var id in new[] { "", ".", "..", "=x", "http://example.org", "../file", "a?secret", "b&flag=z", "test\r\n", new string('x',513) })
            check(LinkEpisode.Endpoint(t4,"A",id) == null, "Directory identifier is not a URL or request template");
        foreach (var prefix in new[] { "https://{url}.example.org/", "file:///a/", "//private/", "https://localhost/", "https://127.0.0.1/play?id=" })
        {
            t4.PlayUrl = prefix;
            check(LinkEpisode.Endpoint(t4,"A","item") == null, "Local prefix must have a fixed public origin");
        }
        t4.PlayUrl = "json:/play?id={url}";
        check(LinkEpisode.Endpoint(t4,"A","item")?.AbsoluteUri == "https://catalog.example.org/play?id=item",
            "Relative direct JSON prefix stays on the locally configured origin");
        var data = JsonSerializer.SerializeToElement(new { list = new[] { new { vod_id = "1", vod_name = "剧集",
            vod_play_from = "蓝光", vod_play_url = "第一集$lgc-id:one#第二集$lgc-id:two#第三集$lgc-id:../private" } } });
        var detail = LinkCatalog.Parse(data, t4, "detail", "1").List.Single();
        var episodes = PlaybackParsing.ParseLines(detail).Single().Episodes;
        var address = episodes[1].Url;
        check(episodes.Count == 2 && address == LinkEpisode.Marker + LinkIdentity.Digest(t4) + ":two" &&
            LinkCatalog.Parse(data, t4, "search", "").List.Single().PlayUrl == "" &&
            LinkCatalog.Parse(data, Site, "detail", "1").List.Single().PlayUrl == "",
            "Only recognized local playback routes accept scoped IDs and partial lists are not cached");
        var handle = new string('a',32);
        var phoneData = JsonSerializer.SerializeToElement(new { list = new[] { new { vod_id = "1", vod_name = "原生剧集",
            vod_play_from = "蓝光", vod_play_url = "第一集$lgc-phone:" + handle + "#第二集$lgc-phone:../private" } } });
        var phoneDetail = LinkCatalog.Parse(phoneData,Site,"detail","1",phonePlayback:true).List.Single();
        check(phoneDetail.PlayUrl == "第一集$lgc-phone:" + Hash + ":" + handle &&
            LinkCatalog.Parse(phoneData,Site,"detail","1").List.Single().PlayUrl == "" &&
            LinkEpisode.ValidHandle(handle) && !LinkEpisode.ValidHandle(new string('g',32)),
            "Native episode handles require negotiated capability, exact site digest and bounded token");
        const string ok = """{"parse":0,"data":{"url":"/media/movie.mp4","headers":{"Cookie":"never","User-Agent":"Fixture","Referer":"https://example.org/user?private=1"}}}""";
        var fixture = new EpisodeFixture(ok);
        using var http = new SourceHttpClient(fixture);
        var media = await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,token);
        check(media.Url == "https://catalog.example.org/media/movie.mp4" && media.Headers.Count == 2 &&
            media.Headers["Referer"] == "https://example.org/" && media.Headers["User-Agent"] == "Fixture" &&
            fixture.Request?.RequestUri?.Query == "?id=two" && !fixture.Request.Headers.Contains("Cookie") &&
            !fixture.Request.Headers.Contains("Authorization"), "No desktop login state or arbitrary provider headers during playback");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,stop.Token); throw new IOException("Cancellation lost"); }
        catch (OperationCanceledException) { check(fixture.Count == 1,"Cancellation prevents an episode lookup"); }
        foreach (var body in new[] { """{"parse":1,"url":"https://example.org/ok.mp4"}""", """{"jx":1,"data":{"url":"https://example.org/ok.mp4"}}""",
            "http://10.0.0.1/file.mp4", "https://example.org/page.html", "file:///secret.mp4", "//example.org/ok.mp4" })
        {
            using var bad = new SourceHttpClient(new EpisodeFixture(body));
            try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,bad,token); throw new IOException("Unsafe media accepted"); }
            catch (SiteUnavailableException ex) { check(ex.Reason == "link-media","Unsupported playback result stays unavailable"); }
        }
        var bounce = new EpisodeFixture("", "https://other.example.org/redirect");
        using var redirect = new SourceHttpClient(bounce);
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,redirect,token); throw new IOException("Untrusted redirect accepted"); }
        catch (HttpRequestException) { check(bounce.Count == 1,"A parser cannot redirect away from the desktop endpoint"); }
        var slow = new SlowEpisodeFixture();
        using var waiting = new SourceHttpClient(slow);
        using var session = new LinkSession(new MemoryStream(),token) { Ready = true };
        session.SetSites(JsonSerializer.SerializeToElement(new { sites = new[] { new { hash = LinkIdentity.Digest(t4), search = true } } }));
        var pending = LinkEpisode.ResolveCurrentAsync(session,t4,"蓝光",address,waiting,token);
        await slow.Started.Task.WaitAsync(token);
        session.Dispose();
        try { await pending; throw new IOException("Lookup survived disconnection"); }
        catch (SiteUnavailableException ex) { check(ex.Reason == "android-link-unavailable","A disconnect cancels a pending ID lookup"); }
        check((await LinkEpisode.ResolveCurrentAsync(session,t4,"蓝光","https://media.example.org/one.mp4",null,token)).Url.EndsWith("one.mp4"),
            "Already selected independent public media never needs the phone's transport");
        t4.PlayUrl = "https://new.example.org/?id=";
        try { await LinkEpisode.ResolveAsync(t4,"蓝光",address,http,token); throw new IOException("Old configuration reused"); }
        catch (SiteUnavailableException) { check(fixture.Count == 1,"Changing a repository invalidates stale episode identifiers"); }
    }

    // A scripted smart socket exercises parsing, no-rebind ownership and cleanup without
    // starting SDK tools or selecting any device in ordinary release tests.
    private sealed class AdbFixture
    {
        internal string Route = "";
        internal string LastTarget = "host-12 tcp:41767 tcp:41767\n";
        internal int Added, Removed;
        internal bool Deny;
        internal string DenyReason = "unauthorized";
        internal Task<Stream> Open(CancellationToken token) => Task.FromResult<Stream>(new Request(this));

        private sealed class Request(AdbFixture fixture) : MemoryStream
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> memory,CancellationToken token=default)
            {
                token.ThrowIfCancellationRequested();
                var command=System.Text.Encoding.ASCII.GetString(memory.Span);
                if (command[..4]!= (command.Length-4).ToString("x4")) throw new InvalidDataException("ADB request length");
                string reply;
                if (fixture.Deny) reply="FAIL" + fixture.DenyReason.Length.ToString("x4") + fixture.DenyReason;
                else switch (command[4..])
                {
                    case "reverse:list-forward":
                        var list="host-12 tcp:41799 tcp:45670\n"+fixture.Route;
                        reply="OKAY"+list.Length.ToString("x4")+list;
                        break;
                    case string forward when forward.StartsWith("reverse:forward:norebind:tcp:41767;tcp:", StringComparison.Ordinal):
                        if (!int.TryParse(forward.Split(':')[^1], out var port) || port is < 1 or > 65535)
                            throw new InvalidOperationException("Invalid test listener");
                        if (fixture.Route!="") throw new InvalidOperationException("Must never replace an existing mapping");
                        fixture.Added++;
                        fixture.Route=fixture.LastTarget=$"host-12 tcp:41767 tcp:{port}\n";
                        reply="OKAYOKAY000541767";
                        break;
                    case "reverse:killforward:tcp:41767":
                        if (fixture.Route!=fixture.LastTarget) throw new InvalidOperationException("Unexpected USB removal");
                        fixture.Removed++;
                        fixture.Route="";
                        reply="OKAYOKAY";
                        break;
                    default: throw new InvalidOperationException("Unexpected ADB command");
                }
                base.Write(System.Text.Encoding.ASCII.GetBytes(reply));
                Position=0;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task CheckBridgeAsync(Action<bool,string> check,CancellationToken token)
    {
        foreach (var reported in new[] { TransportProtection.BluetoothEncryptionWithAuthentication, TransportProtection.PlainSocket })
        {
            check(BluetoothLink.AllowsPeer(true, HostType.Bluetooth, reported, true, true) &&
                !BluetoothLink.AllowsPeer(false, HostType.Bluetooth, reported, true, true) &&
                !BluetoothLink.AllowsPeer(true, HostType.Bluetooth, reported, false, true) &&
                !BluetoothLink.AllowsPeer(true, HostType.Bluetooth, reported, true, false) &&
                !BluetoothLink.AllowsPeer(true, HostType.Ipv4, reported, true, true),
                "RFCOMM requires an encrypted listener, an active OS bond and a Bluetooth address for " + reported);
        }
        check(!BluetoothLink.AllowsPeer(true, HostType.Bluetooth, TransportProtection.BluetoothEncryptionAllowNullAuthentication, true, true) &&
            !BluetoothLink.AllowsPeer(true, HostType.Bluetooth, TransportProtection.Unspecified, true, true),
            "Null authentication and unspecified Bluetooth protection are rejected");
        var fixture=new AdbFixture { Deny=true };
        var pipe=new UsbBridge(fixture.Open);
        try { await pipe.EnsureAsync(token); throw new Exception("Expected denial"); }
        catch (UsbBridge.NotReady denied) { check(denied.Message.Contains("授权"),"Unauthorized USB has a specific recovery prompt"); }
        fixture.DenyReason="more than one device/emulator"; fixture.Added=0; fixture.Removed=0;
        try { await pipe.EnsureAsync(token); throw new Exception("Expected multi-device rejection"); }
        catch (UsbBridge.NotReady multiple) { check(multiple.Message.Contains("一台"),"Multiple USB devices have a clear single-device prompt"); }
        fixture.DenyReason="unauthorized";
        fixture.Deny=false;
        fixture.Route="host-12 tcp:41767 tcp:45810\n";
        try { await pipe.EnsureAsync(token); throw new Exception("Expected conflict"); }
        catch (UsbBridge.NotReady) { }
        await pipe.RemoveAsync(token);
        check(fixture.Removed==0 && fixture.Added==0,"Preserve another application's USB reverse mapping");
        fixture.Route="host-12 tcp:41767 tcp:41767\n";
        await pipe.EnsureAsync(token);
        await pipe.RemoveAsync(token);
        check(fixture.Removed==0,"An existing identical mapping is not owned by this process");
        fixture.Route="";
        await pipe.EnsureAsync(token);
        await pipe.EnsureAsync(token);
        await pipe.RemoveAsync(token);
        check(fixture.Added==1 && fixture.Removed==1,"One mapping for repeated checks, scoped USB cleanup");
        await pipe.EnsureAsync(token);
        fixture.Route="host-12 tcp:41767 tcp:45678\n";
        try { await pipe.RemoveAsync(token); } catch (UsbBridge.NotReady) { }
        check(fixture.Removed==1 && fixture.Route.Contains("45678"),"Changed USB mapping survives shutdown");
    }

    // Only built by the regression harness. Production always sends host:transport-usb.
    private static async Task<Stream> EmulatorAsync(string serial,CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(serial,@"\Aemulator-[0-9]{4,5}\z"))
            throw new InvalidOperationException("The cable test requires an isolated emulator");
        var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback,5037,token);
            var stream=new NetworkStream(socket,true);
            var request="host:transport:"+serial;
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request.Length.ToString("x4")+request),token);
            var status=new byte[4];
            await stream.ReadExactlyAsync(status,token);
            if (System.Text.Encoding.ASCII.GetString(status)!="OKAY") throw new InvalidDataException("Emulator offline");
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task<string> CheckUsbPhoneEntryAsync(SiteLink link, VodItem card, string path,
        Action<bool,string> check, CancellationToken token)
    {
        var session = link.CurrentSession ?? throw new InvalidDataException("USB session unavailable");
        var stamp = card.LinkedCatalogSession ?? throw new InvalidDataException("Missing USB card session");
        check(session.Usb && !session.Bluetooth && session.SupportsPhoneEntry(Hash) &&
            ReferenceEquals(stamp,session.CatalogStamp) && card.LinkedSiteDigest == Hash,
            "Physical USB negotiated native handoff on the explicitly authorized phone site");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        var confirmed = new Dictionary<string,string> { ["_confirmed"]="1" };
        var pending = Path.Combine(path,"phone-entry-pending.tmp");
        var cleared = Path.Combine(path,"phone-entry-cleared.tmp");
        if (File.Exists(pending) || File.Exists(cleared)) throw new InvalidDataException("Old USB handoff markers");

        async Task<string> OpenAsync()
        {
            var view = (await link.InteractAsync(Site,card.Id,null,stamp,limit.Token)).GetProperty("interaction");
            var handle = view.String("phoneEntry");
            check(view.GetProperty("phone").GetBoolean() && handle.StartsWith("lgc-action:",StringComparison.Ordinal) &&
                LinkEpisode.ValidHandle(handle[11..]) && handle != card.Id &&
                !view.GetRawText().Contains("qa-usb-native-entry",StringComparison.Ordinal) &&
                !view.TryGetProperty("marker",out _) && view.String("submit").Length == 0 &&
                view.GetProperty("fields").GetArrayLength() == 0 && view.GetProperty("options").GetArrayLength() == 0,
                "USB native card offers only a phone-owned handle without component arguments");
            return handle;
        }
        async Task RejectReplayAsync(string handle)
        {
            try
            {
                await link.InteractAsync(Site,handle,confirmed,stamp,limit.Token,phoneEntry:true);
                throw new InvalidDataException("Replayed a USB phone entry");
            }
            catch (SiteUnavailableException ex)
            {
                check(ReferenceEquals(session,link.CurrentSession) && ex.Message.Contains("过期"),
                    "The attached phone rejected the consumed handoff handle");
            }
        }
        var first = await OpenAsync();
        var receipt = (await link.InteractAsync(Site,first,confirmed,stamp,limit.Token,phoneEntry:true)).GetProperty("interaction");
        check(receipt.GetProperty("terminal").GetBoolean() && receipt.String("message").Contains("已拒绝") &&
            !receipt.TryGetProperty("phoneEntry",out _) && !receipt.TryGetProperty("submit",out _) &&
            !receipt.GetRawText().Contains("qa-usb-native-entry",StringComparison.Ordinal),
            "Physical phone explicitly declines a USB handoff without running the component");
        await RejectReplayAsync(first);
        var second = await OpenAsync();
        check(first != second,"Reopening the phone card issues a fresh handoff handle");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var request = link.InteractAsync(Site,second,confirmed,stamp,waiting.Token,phoneEntry:true);
        // The runner relays only that the real phone queue contains this notice.
        // Cancel through the actual TLS session, never by clearing the phone queue here.
        await WaitAsync(() => request.IsCompleted || File.Exists(pending),limit.Token);
        if (request.IsCompleted || File.Exists(cleared))
            throw new InvalidDataException("USB request was not waiting for local review");
        waiting.Cancel();
        try
        {
            await request;
            throw new InvalidDataException("USB handoff completed despite cancellation");
        }
        catch (OperationCanceledException) when (!limit.IsCancellationRequested) { }
        await WaitAsync(() => File.Exists(cleared),limit.Token);
        check(ReferenceEquals(session,link.CurrentSession) && session.SupportsPhoneEntry(Hash),
            "USB cancellation cleared the pending phone entry without dropping the connection");
        await RejectReplayAsync(second);
        var unused = await OpenAsync();
        check(unused != first && unused != second,"Fresh USB handoff available after cancellation");
        return unused;
    }

    private static void CheckPhoneErrorMessages(Action<bool,string> check)
    {
        const string legacy = "手机暂时无法读取这个站点，请在手机上检查仓库和目录权限。";
        var dirCodes = new[] { "dir-pipe-empty","dir-process","dir-init-interrupted","dir-transport","dir-starting","dir-update",
            "dir-verification","dir-provider-dependency","dir-archive","dir-native","dir-native-abi","dir-native-conflict",
            "dir-native-version","dir-native-missing","dir-native-dependency","dir-native-jni","dir-native-namespace","dir-native-format",
            "dir-storage","dir-permission","dir-missing","dir-dependency","dir-contract","dir-network","dir-init","dir-parameter","dir-query" };
        var gapCodes = new[] { "missing-search","empty-search","missing-player","proxy-only","empty-player","guarded-player" };
        var genericCodes = new[] { "site-read-failed","read-failed","not-shared","untrusted","changed" };
        var mapped = dirCodes.Concat(gapCodes).Concat(genericCodes).Concat(new[] { "unsupported" })
            .Select(code => LinkSession.ErrorMessage(code)).ToList();
        check(dirCodes.Length == 27 && mapped.Distinct(StringComparer.Ordinal).Count() == mapped.Count &&
            mapped.All(text => text.Length >= 12 && text != legacy && !text.Contains("手机暂时无法读取这个站点")),
            "Each directory fault, gap and generic read failure has distinct non-misleading desktop guidance");
        check(LinkSession.ErrorMessage("unsupported").Contains("不支持电脑端的这项操作") &&
            LinkSession.ErrorMessage("not-shared").Contains("尚未允许共享本站") &&
            LinkSession.ErrorMessage("untrusted").Contains("目录组件尚未核对授权") &&
            LinkSession.ErrorMessage("site-read-failed").Contains("打开本站查看具体提示") &&
            LinkSession.ErrorMessage("read-failed").Contains("目录组件版本") &&
            LinkSession.ErrorMessage("dir-storage").Contains("文件访问权限") &&
            LinkSession.ErrorMessage("dir-native-abi").Contains("架构不一致") &&
            LinkSession.ErrorMessage("proxy-only").Contains("内置代理"),
            "Specific phone codes map to actionable Chinese explanations");
        var secretCode = "token=secret /storage/秘密";
        var fallback = LinkSession.ErrorMessage(secretCode);
        check(!fallback.Contains("token=secret") && !fallback.Contains("storage") &&
            LinkSession.ErrorMessage("expired","action") != LinkSession.ErrorMessage("expired","home") &&
            LinkSession.ErrorMessage("media","play",bluetooth:true) != LinkSession.ErrorMessage("media","play",false,false) &&
            LinkSession.ErrorMessage("media","play",false,false) != LinkSession.ErrorMessage("media","play",false,true),
            "Unknown or malicious codes never echo wire text and context variants remain intact");
    }

    public static async Task RunAsync(Action<bool,string> check)
    {
        var peerDirectory = Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_DIR");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(peerDirectory == null ? 55 : 270));
        var token = timeout.Token;
        using var services = new AppServices();
        var link = services.SiteLink;
        var router = services.Vod;
        var device = peerDirectory != null && Environment.GetEnvironmentVariable("CINEMA_LINK_DEVICE") == "1";
        var physical = device && Environment.GetEnvironmentVariable("CINEMA_LINK_PHYSICAL") == "1";
        // Signal cancellation through the isolated test directory so the child
        // process can dispose the listener, profiles and temporary ADB mapping.
        using var interrupted = device ? new System.Threading.Timer(_ =>
        {
            if (!File.Exists(Path.Combine(peerDirectory!, "phone-aborted.tmp"))) return;
            try { timeout.Cancel(); } catch (ObjectDisposedException) { }
        },null,200,200) : null;
        var radioMode = physical ? Environment.GetEnvironmentVariable("CINEMA_LINK_RADIO") : null;
        var radioOnly = radioMode == "only";
        var recovery = radioMode == "fallback";
        var serial=device ? Environment.GetEnvironmentVariable("CINEMA_LINK_CABLE") : null;
        var lanPeer = physical ? Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_LAN") : null;
        CastInterface? physicalLan = null;
        if (!string.IsNullOrEmpty(lanPeer))
        {
            if (radioOnly || recovery || serial != null || !IPAddress.TryParse(lanPeer, out var phone))
                throw new InvalidOperationException("Expected one private LAN route");
            var choices = CastInterface.ReadAvailable().Where(n => !n.UsbTether && !n.Address.Equals(phone) && n.Contains(phone)).ToArray();
            if (choices.Length != 1) throw new InvalidOperationException("Expected exactly one matching private network");
            physicalLan = choices[0];
        }
        if (physical && ((radioOnly || physicalLan != null) ? serial != null : serial != "usb"))
            throw new InvalidOperationException("Missing or mixed physical transport selection.");
        var emulatedCable=!string.IsNullOrWhiteSpace(serial);
        var verifyProxy = device && !physical && Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_PROXY") == "1";
        LinkRangeMedia? relayed = null;
        PlaybackRequest? relayedEpisode = null;
        var largeLibrary = device && Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_PAGES") == "1";
        await CheckBridgeAsync(check,token);
        link.TestIsolatedCable=true;
        var mock=new AdbFixture();
        link.TestUsbTransport=mock.Open;
        await CheckSyncAsync(services,check,token);
        if (largeLibrary)
        {
            var local = Enumerable.Range(1,580).Select(i => new SyncItem(4,$"desktop-{i}",1,Hash,$"电脑批量{i}")).ToList();
            var inserted = await services.Database.ApplyLinkedAsync(local,new Dictionary<string,SourceSite> { [Hash] = Site },token);
            check(inserted.Count == local.Count,"An isolated desktop profile seeded 580 distinct favorites");
        }
        var testChoices=device && Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_PREFERENCES")=="1";
        var contract=testChoices ? File.ReadAllLines(Path.Combine("scripts","fixtures","preferences-v2.txt"))
            .Select(line=>line.Split('=',2)).Where(pair=>pair[0] is not ("theme" or "scale" or "motion" or "resume" or "next"))
            .OrderBy(pair=>pair[0],StringComparer.Ordinal).ToArray() : [];
        var series="timing.show."+new string('d',64);
        var work="order."+new string('a',64);
        if (testChoices)
        {
            var at=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var desktopChoices=contract.Where((_,i)=>i%2==0).Select(p=>new SyncItem(8,p[0],at,Value:p[1])).ToList();
            desktopChoices.Add(new SyncItem(8,series,at,Value:contract.Single(p=>p[0]=="timing.global")[1]));
            await services.Database.ApplyLinkedAsync(desktopChoices,new Dictionary<string,SourceSite>(),token);
        }
        if (device) link.SetScopes(LinkScope.All);
        else if (peerDirectory != null) link.SetScopes(LinkScope.History);
        check(!link.Enabled && !link.Connected && !router.CanSearch(Site), "Link is opt-in and desktop limits remain intact");
        CheckPhoneErrorMessages(check);
        check(!LinkIdentity.Eligible(new SiteUnavailableException("", "external-code-disabled")) &&
            !LinkIdentity.Eligible(new SiteUnavailableException("", "missing-site-api")), "A disabled local runtime and a missing API never enable local external code");
        check(LinkCatalog.PublicUrl("http://localhost/a.mp4") == "" && LinkCatalog.PublicUrl("http://10.0.0.8/a.mp4") == "" &&
            LinkCatalog.PublicUrl("file:///tmp/x.mp4") == "" && LinkCatalog.PublicUrl("http://u:p@example.org/video.mp4") == "" &&
            LinkCatalog.PublicUrl("http://[::1]/hls.m3u8") == "", "Device media excludes local resources and credentials");
        var privateSite = new SourceSite { Header = JsonSerializer.SerializeToElement(new Dictionary<string,string> {
            ["Cookie"] = "private=fixture", ["Authorization"] = "test", ["Referer"] = "https://example.org/show/?private=fixture",
            ["User-Agent"] = "Cinema test", ["X-Private"] = "test" }) };
        var publicHeaders = LinkCatalog.MediaHeaders(privateSite, true);
        await CheckEpisodesAsync(check, privateSite, token);
        check(publicHeaders.Count == 2 && publicHeaders["User-Agent"] == "Cinema test" && publicHeaders["Referer"] == "https://example.org/" &&
            LinkCatalog.MediaHeaders(privateSite, false).Count == 5, "Android catalog limits playback headers without changing desktop sources");
        check(!link.Bluetooth && !link.BluetoothReady, "No Bluetooth listener before explicit opt-in");
        if (Environment.GetEnvironmentVariable("CINEMA_VERIFY_RFCOMM") == "1")
        {
            try
            {
                link.Configure(true, null, bluetooth: true);
                await WaitAsync(() => link.BluetoothReady || !link.BluetoothStatus.StartsWith("正在"), token);
                check(link.BluetoothReady && link.BluetoothOnly && link.Address == "", "Start authenticated RFCOMM-only listener: " + link.BluetoothStatus);
                var radioCode = link.NewPairing();
                check(Field(radioCode, "host") == "" && Field(radioCode,"bt") == "1", "Bluetooth enrollment has no network dependency");
                link.Configure(true,null,bluetooth:true,usb:true);
                await WaitAsync(()=>link.CableReady,token);
                var mixed = link.NewPairing();
                check(link.BluetoothReady && !link.BluetoothOnly && Field(mixed,"bt") == "1" && Field(mixed,"cable") == "1" && Field(mixed,"host")=="" &&
                    Field(mixed,"pin") == Field(radioCode,"pin"), "USB plus Bluetooth share one pinned identity");
            }
            finally
            {
                link.Configure(false, null);
            }
            check(!link.BluetoothReady && !link.PairingValid, "Disabling stops RFCOMM and revokes pending enrollment");
        }
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady,token);
        var cable = link.NewPairing();
        check(Field(cable,"cable")=="1" && Field(cable,"host")=="" && !cable.Contains("bt=") && link.Address=="" &&
            link.SavedNetwork == Loop.Name, "Dedicated USB enrollment contains no network adapter or radio and preserves the saved LAN adapter");
        link.Configure(true,Loop);
        await link.CableStopped.WaitAsync(token);
        check(mock.Route=="" && mock.Added>0 && mock.Removed==mock.Added,"Switching to LAN releases the USB mapping");
        check(link.Address==Loop.Address.ToString() && link.SavedNetwork==Loop.Name,"LAN adapter is restored after USB");
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady,token);
        link.Configure(true,Loop);
        link.Configure(true, Loop, usb:true);
        await WaitAsync(()=>link.CableReady && mock.Route==mock.LastTarget,token);
        check(mock.Added==mock.Removed+1,"Rapid USB/LAN switching waits for old mapping cleanup before installing a new one");
        link.Configure(true,Loop);
        await link.CableStopped.WaitAsync(token);
        check(mock.Route=="" && mock.Removed==mock.Added,"Rapid channel switch leaves no stale USB mapping");
        var old = link.NewPairing();
        check(!old.Contains("cable=") && Field(cable, "pin") == Field(old, "pin") && Field(cable, "code") != Field(old, "code"),
            "Network transition changes enrollment code and retains the certificate");
        if (emulatedCable)
        {
            link.TestUsbTransport = string.Equals(serial, "usb", StringComparison.OrdinalIgnoreCase)
                ? null
                : ct => EmulatorAsync(serial!, ct);
            link.Configure(true,null,bluetooth:recovery,usb:true);
            await WaitAsync(()=>link.CableReady && (!recovery || link.BluetoothReady),token);
        }
        if (physicalLan != null) link.Configure(true,physicalLan);
        if (radioOnly)
        {
            link.Configure(true,null,bluetooth:true);
            await WaitAsync(() => link.BluetoothOnly && link.BluetoothReady,token);
        }
        var invite = link.NewPairing();
        check(invite.Length > 0 && invite != old && link.PairingValid, "Single pending QR with fresh key (" + link.Status + ")");
        var pin = Field(invite, "pin");
        var code = Field(invite, "code");
        var key = LinkWire.RandomKey();
        try
        {
            if (peerDirectory != null)
            {
                var path = Path.GetFullPath(peerDirectory);
                var root = Path.GetFullPath("artifacts") + Path.DirectorySeparatorChar;
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(path))
                    throw new InvalidOperationException("Site-link fixture must stay under artifacts");
                var handoff = Path.Combine(path, "invite.tmp");
                try
                {
                    await File.WriteAllTextAsync(handoff, invite.Replace("host=127.0.0.1", "host=10.0.2.2"), token);
                    await WaitAsync(() => link.Connected && (!physical || link.CurrentSession?.SupportsInteraction(Hash) == true) &&
                        (!verifyProxy || link.CurrentSession?.SupportsRange(Hash) == true), token);
                    if (physicalLan != null) check(link.CurrentSession is { Bluetooth:false, Usb:false } &&
                        !link.CableReady && !link.Bluetooth && link.Address == physicalLan.Address.ToString() &&
                        Field(invite,"host") == link.Address, "Physical Wi-Fi on one private LAN with no USB or Bluetooth listener");
                    if (radioOnly) check(link.CurrentSession is { Bluetooth:true, Usb:false } && link.BluetoothOnly &&
                        link.Address == "" && !link.CableReady && Field(invite,"host") == "" && !invite.Contains("cable="),
                        "Physical RFCOMM with no network or USB listener");
                    if (emulatedCable) check(link.CurrentSession?.Usb==true && link.Address=="" && link.Bluetooth == recovery,
                        "ADB USB-only channel carries the authenticated Android session");
                    check(router.CanSearch(Site), "Android and Windows agree on site identity");
                    var remoteHome = await router.GetHomeAsync(Site, token);
                    check(remoteHome.Categories.Single().Id == "cinema", "Android home reaches the desktop router");
                    var verifyUsbEntry = physical && emulatedCable && !recovery;
                    string? unusedUsbEntry = null;
                    var menu = remoteHome.List.SingleOrDefault(entry => entry.LinkedAction &&
                        (!verifyUsbEntry || entry.Name == "仓库设置"));
                    if (physical)
                    {
                        check(menu?.LinkedCatalogSession != null, "Phone component menu reaches desktop after explicit consent");
                        var view = (await link.InteractAsync(Site,menu!.Id,null,menu.LinkedCatalogSession!,token)).GetProperty("interaction");
                        var field = view.GetProperty("fields")[0];
                        check(field.String("id") == "f0" && field.GetProperty("choices")[1].String("value") == "v1" &&
                            !view.GetRawText().Contains("double") && !view.GetRawText().Contains("commit"),
                            "Real phone form keeps provider keys and values local");
                        var action = view.String("submit");
                        var values = new Dictionary<string,string> { ["f0"]="v1", ["_confirmed"]="1" };
                        var response = await link.InteractAsync(Site,action,values,menu.LinkedCatalogSession!,token);
                        check(response.GetProperty("interaction").String("message") == "已保存",
                            "Authorized phone component returns a submission receipt");
                        try
                        {
                            await link.InteractAsync(Site,action,values,menu.LinkedCatalogSession!,token);
                            throw new InvalidDataException("Replayed component write");
                        }
                        catch (SiteUnavailableException ex) { check(ex.Message.Contains("过期"),"Already committed form cannot be repeated"); }
                        if (verifyUsbEntry)
                        {
                            check(remoteHome.List.Count(entry => entry.LinkedAction) == 2,
                                "The USB guest publishes its ordinary menu and one controlled handoff card");
                            var native = remoteHome.List.Single(entry => entry.LinkedAction && entry.Name == "受控手机接力");
                            unusedUsbEntry = await CheckUsbPhoneEntryAsync(link,native,path,check,token);
                        }
                    }
                    var category = await router.GetCategoryAsync(Site, "cinema", 2, new Dictionary<string,string> { ["year"] = "2026" }, token);
                    check(category.List.Single().Id == "cinema-2026-2", "Desktop pagination and filters reach Android");
                    var search = await router.SearchAsync(Site, "星光", 1, token);
                    check(search.List.Single().Name == "星光", "Chinese query and result survive TLS framing");
                    if (!device)
                    {
                        foreach (var (keyword, hint) in new[] { ("验证流程", "站点解析深度联动"), ("本机验证", "打开原站点"),
                            ("过期流程", "重新登录"), ("权限流程", "内容权限") })
                        {
                            try
                            {
                                await router.SearchAsync(Site, keyword, 1, token);
                                check(false,"A typed phone challenge must not become an empty page");
                            }
                            catch (SiteUnavailableException ex)
                            {
                                check(ex.Cause.Contains(hint, StringComparison.Ordinal) &&
                                    !ex.Message.Contains("fixture-private", StringComparison.Ordinal),
                                    "Typed phone failure prompts a local action without echoing provider text: " + keyword);
                            }
                        }
                    }
                    var movie = await router.GetDetailAsync(Site, search.List.Single().Id, token);
                    var playable = PlaybackParsing.ParseLines(movie);
                    check(playable.Count == 2 && playable.All(line => line.Episodes.Count == 2),
                        "Android detail offers two lines with matching episodes");
                    var resolved = await router.ResolvePlayAsync(Site, playable[1].Name, playable[1].Episodes[1].Url, cancellationToken: token);
                    check(resolved.Url == (device ? "https://media.w3.org/2010/05/sintel/trailer.mp4" : "https://media.example.org/backup/2.mp4"),
                        "C# resolves the selected episode on the alternate line");
                    if (device)
                    {
                        if (largeLibrary)
                        {
                            await WaitForSweepAsync(link,token);
                            var library = await services.Database.GetFavoritesAsync(DatabaseService.LinkQueryLimit,token);
                            var mobile = library.Count(row => row.Title.StartsWith("安卓批量",StringComparison.Ordinal));
                            var desktop = library.Count(row => row.Title.StartsWith("电脑批量",StringComparison.Ordinal));
                            check(mobile == 1020 && desktop == 580,
                                $"Android and desktop drain 1600 distinct favorites before periodic sync (mobile={mobile}, desktop={desktop})");
                        }
                        else await WaitAsync(() => link.SyncStatus.Contains("已同步"), token);
                        var entry = await services.Database.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key, "42"), token);
                        check(entry?.PositionMs == 41412 && entry.ReadRequest()?.LinkedSiteDigest == Hash, "Android progress entered the Windows library");
                        var resume = entry!.CreateResumeRequest()!;
                        await LinkSync.ResolveResumeAsync(services,resume,token);
                        var resumed = await router.ResolvePlayAsync(Site,resume.Lines[resume.LineIndex].Name,resume.Url,cancellationToken:token);
                        check(resume.StartPositionMs == 41412 && resumed.Url == resolved.Url && resume.LineIndex == 1 &&
                            resume.EpisodeIndex == 1, "Windows resolves the synchronized episode again and preserves the exact position");
                        check(await services.Database.IsFavoriteAsync(entry.Id,token) &&
                            await services.Database.GetSettingAsync("playback.autoNext",token) == "false",
                            "Android favorite and auto-next choice merge into Windows");
                        if (testChoices)
                        {
                            var saved=(await services.Database.LinkedPreferencesAsync(token)).ToDictionary(r=>r.Id,r=>r.Value);
                            foreach (var pair in contract)
                                check(saved.GetValueOrDefault(pair[0])==pair[1],"Paired setting "+pair[0]);
                            check(saved.GetValueOrDefault(work)==JsonSerializer.Serialize(new Dictionary<string,string>
                                { [new string('b',64)]=new string('c',64) }) && saved.ContainsKey(series),
                                $"Android and Windows synchronize {LinkedChoices.Settings.Count} choices, a work-specific timing and an ordered line");
                        }
                        async Task ConfirmProgressAsync(long position, long length)
                        {
                            check(link.ProgressEnabled, "Physical pair negotiated automatic history progress");
                            var started = Environment.TickCount64;
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(14));
                            var writer = new PlaybackHistoryWriter(services.Database);
                            writer.Queue(resume, position, length, 1);
                            await writer.FlushAsync(deadline.Token);
                            // Phone responds with a backward seek only after receipt. Neither
                            // host requests a library sync or opens another connection here.
                            while ((await services.Database.GetHistoryEntryAsync(entry.Id, deadline.Token))?.PositionMs != 13640)
                                await Task.Delay(50, deadline.Token);
                            link.RequestProgress(); // Opening history can refresh without editing playback.
                            check((await services.Database.GetEpisodeProgressAsync(resume, token))?.PositionMs == 13640 &&
                                resume.StartPositionMs == 41412,
                                $"Physical live checkpoint and phone seek agree before the next sweep in {Environment.TickCount64 - started} ms");
                        }
                        if (verifyProxy)
                        {
                            var proxyRequest = resume.Copy();
                            proxyRequest.LineIndex = proxyRequest.EpisodeIndex = 0;
                            proxyRequest.Url = proxyRequest.Lines[0].Episodes[0].Url;
                            check(proxyRequest.Url.StartsWith(LinkEpisode.PhoneMarker,StringComparison.Ordinal),
                                "The component proxy episode is only a scoped handle");
                            relayed = await VerifyLinkedPlaybackAsync(services,proxyRequest,check,token,expectProxy:true);
                            relayedEpisode = proxyRequest;
                        }
                        if (Environment.GetEnvironmentVariable("CINEMA_LINK_TEST_MEDIA") == "1")
                            await VerifyLinkedPlaybackAsync(services, resume, check, token, physical ? ConfirmProgressAsync : null);
                        else if (physical) await ConfirmProgressAsync(45071, 100000);
                    }
                    else
                    {
                        await WaitForSweepAsync(link,token);
                        var row = await services.Database.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"42"),token);
                        check(link.CurrentSession?.SyncGrant == new LinkSyncGrant(LinkScope.History,SyncDirection.PhoneToComputer,false,true) &&
                            row?.PositionMs == 41412, "One-way Android history reaches the desktop over the authenticated JVM channel");
                    }
                    link.Configure(false,null);
                    if (verifyProxy)
                    {
                        check(relayed is { Active:false }, "Disconnect invalidates pending and future phone media reads");
                        try { await relayed!.ReadAsync(0,token); throw new IOException("Stale phone media read accepted"); }
                        catch (SiteUnavailableException) { check(true, "A revoked media input cannot fetch more bytes"); }
                    }
                    if (emulatedCable) await link.CableStopped.WaitAsync(token);
                    if (physical)
                    {
                        var paused = await services.Database.GetHistoryEntryAsync(DatabaseService.GetVodId(Site.Key,"42"), token);
                        check(!link.Connected && paused?.PositionMs == 13640, "Physical disconnect retained the phone seek");
                        await services.Database.SaveHistoryAsync(paused!.ReadRequest()!,19980,100000,token);
                    }
                    if (recovery || radioOnly)
                    {
                        link.Configure(true,null,bluetooth:true);
                        await WaitAsync(()=>link.CurrentSession?.Bluetooth == true,token);
                        check(link.BluetoothOnly && !link.CableReady && (await router.GetHomeAsync(Site,token)).List.Count>0,
                            "Physical Bluetooth reconnected and carried a fresh catalog request");
                        if (recovery) link.Configure(false,null);
                    }
                    if (emulatedCable) link.Configure(true,null,usb:true);
                    else if (!radioOnly) link.Configure(true,physicalLan ?? Loop);
                    await WaitAsync(()=>link.Connected,token);
                    if (emulatedCable) check(link.CurrentSession?.Usb==true,"USB reconnect retains the binding and route");
                    var after = await router.GetHomeAsync(Site,token);
                    check(after.List.Count > 0, "Android reconnects with the saved binding and reads again");
                    if (verifyProxy)
                    {
                        var resumedProxy = relayedEpisode!.Copy();
                        check(!relayed!.Active && relayed.CanReconnect(resumedProxy,link.CurrentSession),
                            "Only the same authenticated phone may re-resolve the former relay selection");
                        await LinkSync.ResolveResumeAsync(services,resumedProxy,token,reconnect:relayed);
                        var reopened = await services.Playback.ResolveAsync(resumedProxy,new QualityOption("自动",0),token);
                        check(reopened.PhoneMedia is { Active:true } && reopened.Url != relayedEpisode.Url &&
                            reopened.StartPositionMs == 41412 && reopened.LineIndex == 0 && reopened.EpisodeIndex == 0 &&
                            !relayed.Active && !relayed.CanReconnect(resumedProxy,link.CurrentSession),
                            "Recovery uses fresh detail, episode and media handles at the saved position");
                    }
                    if (physical)
                    {
                        try
                        {
                            await link.InteractAsync(Site,menu!.Id,null,menu.LinkedCatalogSession!,token);
                            throw new InvalidDataException("Stale menu survived a new physical connection");
                        }
                        catch (SiteUnavailableException) { }
                        var freshMenu = after.List.Single(entry => entry.LinkedAction && (!verifyUsbEntry || entry.Name == "仓库设置"));
                        if (unusedUsbEntry != null)
                        {
                            check(link.CurrentSession?.SupportsPhoneEntry(Hash) == true &&
                                !ReferenceEquals(freshMenu.LinkedCatalogSession,menu!.LinkedCatalogSession),
                                "Rejoined USB session negotiated a distinct handoff scope");
                            using var replay = CancellationTokenSource.CreateLinkedTokenSource(token);
                            replay.CancelAfter(TimeSpan.FromSeconds(10));
                            try
                            {
                                await link.InteractAsync(Site,unusedUsbEntry,new Dictionary<string,string> { ["_confirmed"]="1" },
                                    freshMenu.LinkedCatalogSession!,replay.Token,phoneEntry:true);
                                throw new InvalidDataException("Old unclaimed USB handoff survived reconnect");
                            }
                            catch (SiteUnavailableException ex)
                            {
                                check(ex.Message.Contains("过期"),"Fresh USB session refuses an unclaimed old phone entry");
                            }
                        }
                        var savedForm = await link.InteractAsync(Site,freshMenu.Id,null,freshMenu.LinkedCatalogSession!,token);
                        check(savedForm.GetProperty("interaction").GetProperty("fields")[0].String("value") == "v1",
                            "Reconnected phone preserves the component setting and refuses the stale menu");
                    }
                    if (device)
                    {
                        // Reading the directory can finish before the new session has
                        // acknowledged its first sync. Do not revoke a channel mid-sweep.
                        await WaitForSweepAsync(link,token);
                        using var verified = CancellationTokenSource.CreateLinkedTokenSource(token);
                        verified.CancelAfter(TimeSpan.FromSeconds(25));
                        await WaitAsync(() => File.Exists(Path.Combine(path, "phone-verified.tmp")),verified.Token);
                        check(link.Connected,"Android reconnect also finishes all pending synchronization pages before revocation");
                    }
                    else
                    {
                        await WaitForSweepAsync(link,token);
                        check(link.CurrentSession?.SyncGrant == new LinkSyncGrant(LinkScope.History,SyncDirection.ComputerToPhone,false,true),
                            "Reconnection negotiates the other direction without inheriting the first grant");
                    }
                }
                finally { File.Delete(handoff); }
                return;
            }
            await ExpectRejectedAsync(pin, Field(old, "code"), token);
            await ExpectRejectedAsync(LinkWire.RandomKey(), code, token);
            check(!link.Paired && !link.Connected, "Stale QR and wrong certificate do not enroll a device");
            using var tls = await OpenAsync(pin, code, key, token, playback:true);
            await WaitAsync(() => link.Connected, token);
            check(link.Paired && !link.PairingValid && router.CanBrowse(Site) && router.CanSearch(Site) &&
                router.DescribeCatalog(Site) == "AndroidLink", "Successful pairing changes only a matching restricted route");
            await ExpectRejectedAsync(pin, code, token);
            check(link.Connected && link.NewPairing() == "", "Consumed code cannot evict an authenticated phone");
            var before = Site.RepositoryUrl;
            Site.RepositoryUrl += "?revision=2";
            check(!link.Supports(Site) && !router.CanSearch(Site), "Repository revision change blocks search before sending");
            Site.RepositoryUrl = before;
            var ext = Site.Ext;
            Site.Ext = JsonSerializer.SerializeToElement("new");
            check(!link.Supports(Site), "Same key with new extension cannot inherit authorization");
            Site.Ext = ext;
            var home = router.GetHomeAsync(Site, token);
            var homeFrame = await LinkWire.ReadAsync(tls, token);
            check(homeFrame.String("op") == "home" && !homeFrame.GetRawText().Contains(Site.RepositoryUrl),
                "Link sends a hash and operation instead of repository or credentials");
            await SendAsync(tls, homeFrame, "42", token);
            var page = await home;
            check(page.FromLinkedDevice && page.List.Single().Copy().FromLinkedDevice && page.List.Single().SiteKey == Site.Key && page.List.Single().Picture == "" &&
                page.List.Single().PlayUrl == "" && page.Categories.Count == 1, "Remote cards cannot supply local art, site identity or implicit playback");
            var sessionStamp = page.List.Single().LinkedCatalogSession;
            check(sessionStamp != null && ReferenceEquals(sessionStamp,link.CurrentSession?.CatalogStamp),
                "Every remote home item carries this session for menu and episode isolation");
            await CheckBrowseCardsAsync(link,router,tls,check,token);
            const string actionHandle = "lgc-action:ddccbbaa01234567ddccbbaa01234567";
            var menuReply = link.ReadAsync(Site,"home","",1,null,token);
            var menuFrame = await LinkWire.ReadAsync(tls,token);
            await LinkWire.WriteAsync(tls,new { kind="result", id=menuFrame.GetProperty("id").GetInt64(), hash=Hash,
                data=new { list=new[] { new { vod_id=actionHandle,vod_tag="action",vod_name="菜单" },
                    new { vod_id="lgc-action:invalid",vod_tag="action",vod_name="无效" } } } },token);
            var card = (await menuReply).List.Single();
            check(card.LinkedAction && card.Id == actionHandle && card.LinkedSiteDigest == Hash &&
                ReferenceEquals(card.LinkedCatalogSession,sessionStamp), "Authorized action cards require an opaque session handle");
            {
                static JsonElement Form(params object[] fields) => JsonSerializer.SerializeToElement(new { fields });
                static object Select(string second) => new { id = "f0",name = "設定",value = "v1",
                    choices = new[] { new { name = "通常",value = "v0" },new { name = "倍速",value = second } } };
                var plain = "https://example.invalid/代理?模式=標準&字幕=中文%2B日本語#位置 50% !?" + new string('ش',1900);
                check(LinkForm.TryRead(Form(Select("v1"),new { id = "f1", name = "Διαδρομή", value = plain }),
                    out var parsedForm,out _) && parsedForm[0].Selected == 1 && parsedForm[1].Value == plain &&
                    LinkForm.CanSend(new Dictionary<string,string> { ["f0"]="v1",["f1"]=plain,["_confirmed"]="1" }),
                    "Legacy fields preserve complete URLs, punctuation and international labels");
                check(!LinkForm.TryRead(Form(Select("provider-value")),out _,out _) &&
                    !LinkForm.TryRead(Form(Select("v0")),out _,out _) &&
                    !LinkForm.TryRead(Form(new { id = "f0",name = "选项",choices = new object[] { null! } }),out _,out _) &&
                    !LinkForm.TryRead(Form(new { id = "f0",name = "选项",choices = Enumerable.Range(0,65)
                        .Select(n => new { name = "选项"+n,value = "v"+n }) }),out _,out _),
                    "An invalid choice map never becomes literal input, a shorter list or a different option");
                check(!LinkForm.TryRead(Form(Enumerable.Range(0,17).Select(n => (object)new { id = "f"+n,name = "字段"+n }).ToArray()),out _,out _) &&
                    !LinkForm.TryRead(Form(new { id = "f0",name = "备注",value = new string('x',2049) }),out _,out _) &&
                    !LinkForm.TryRead(Form(new { id = "f0",name = "密码" }),out _,out _) &&
                    !LinkForm.CanSend(new Dictionary<string,string> { ["f1"]="ok",["_confirmed"]="1" }),
                    "Incomplete, oversized or private forms require phone entry");
                foreach (var unsafeInput in new[] { "Cookie: test=fixture", "Authorization: Bearer fixture", "SESSDATA%253Dfixture",
                    "https://example.invalid/?access_token=fixture", "{\"password\":\"fixture\"}",
                    "50% 进度 %2542%2544%2555%2553%2553%253Dfixture", "9%%5F%5Fkps=fixture", "验证码：fixture" })
                {
                    try
                    {
                        await link.InteractAsync(Site,card.Id,new Dictionary<string,string> { ["f0"]=unsafeInput,["_confirmed"]="1" },
                            sessionStamp!,token);
                        throw new InvalidOperationException("Private input sent to peer");
                    }
                    catch (SiteUnavailableException ex) when (ex.Message.Contains("内容未发送",StringComparison.Ordinal)) { }
                }
            }
            var submit = link.InteractAsync(Site,card.Id,new Dictionary<string,string> { ["f0"]="v1",["_confirmed"]="1" },
                sessionStamp!,token);
            var command = await LinkWire.ReadAsync(tls,token);
            check(command.String("op") == "action" && command.String("value") == actionHandle[11..] &&
                command.GetProperty("filters").String("f0") == "v1" && !command.GetRawText().Contains(Site.RepositoryUrl),
                "Form submission keeps provider keys and commands on the phone");
            await LinkWire.WriteAsync(tls,new { kind="result", id=command.GetProperty("id").GetInt64(), hash=Hash,
                data=new { interaction=new { title="状态",message="已更新",terminal=true } } },token);
            check((await submit).GetProperty("interaction").GetProperty("terminal").GetBoolean(),
                "A terminal receipt returns to the initiating dialog only");
            try { await link.InteractAsync(Site,card.Id,null,new object(),token); throw new InvalidOperationException("Old action accepted"); }
            catch (SiteUnavailableException) { }
            var first = router.SearchAsync(Site, "甲", 1, token);
            var second = router.GetCategoryAsync(Site, "1", 2, new Dictionary<string,string> { ["year"] = "2026" }, token);
            var a = await LinkWire.ReadAsync(tls, token);
            var b = await LinkWire.ReadAsync(tls, token);
            check(a.String("op") == "search" && b.String("op") == "category" &&
                b.GetProperty("filters").String("year") == "2026", "Explicit search, filters and paging share the same session");
            await SendAsync(tls, b, "category", token);
            await SendAsync(tls, a, "search", token);
            check((await first).List.Single().Id == "search" && (await second).List.Single().Id == "category",
                "Interleaved frames return to the correct request");
            var reusable = (await first).List.Single().Copy();
            check(router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)) &&
                !router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)+1),
                "Complete linked search episodes are reusable within this revision and connection");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var obsolete = router.SearchAsync(Site, "取消", 1, cancel.Token);
            var dropped = await LinkWire.ReadAsync(tls, token);
            cancel.Cancel();
            try { await obsolete; throw new InvalidOperationException("Canceled link request succeeded"); }
            catch (OperationCanceledException) { }
            check((await LinkWire.ReadAsync(tls, token)).String("kind") == "cancel", "Caller cancellation reaches Android");
            await SendAsync(tls, dropped, "old", token);
            var detail = router.GetDetailAsync(Site, "42", token);
            var d = await LinkWire.ReadAsync(tls, token);
            await SendAsync(tls, d, "42", token);
            var lines = PlaybackParsing.ParseLines(await detail);
            check(lines.Count == 2 && lines.All(line => line.Episodes.Count == 1) &&
                (await router.ResolvePlayAsync(Site, lines[0].Name, lines[0].Episodes[0].Url, cancellationToken: token)).Url ==
                "https://media.example.org/one.mp4", "Two direct lines enter desktop C# playback without device proxy or file addresses");
            var handle = new string('b',32);
            var phonePlay = router.ResolvePlayAsync(Site,"主线",LinkEpisode.PhoneMarker + Hash + ":" + handle,cancellationToken:token);
            var phoneFrame = await LinkWire.ReadAsync(tls,token);
            check(phoneFrame.String("op") == "play" && phoneFrame.String("value") == handle &&
                !phoneFrame.GetRawText().Contains(Site.RepositoryUrl),"Phone-first playback sends only the session episode handle");
            await LinkWire.WriteAsync(tls,new { kind="result", id=phoneFrame.GetProperty("id").GetInt64(), hash=Hash,
                data=new { url="https://media.example.org/phone.mp4",headers=new Dictionary<string,string>
                    { ["Cookie"]="never",["Authorization"]="never",["User-Agent"]="Phone",["Referer"]="https://example.org/private?token=never" } } },token);
            var resolvedPhone = await phonePlay;
            check(resolvedPhone.Url == "https://media.example.org/phone.mp4" && resolvedPhone.Headers.Count == 2 &&
                resolvedPhone.Headers["Referer"] == "https://example.org/","Phone resolution preserves direct media and strips credential headers");
            foreach (var playbackError in new[] { "episode-expired","expired","timeout","permission","bili-verification","bili-local","bili-expired","bili-denied" })
            {
                var attempt = router.ResolvePlayAsync(Site,"主线",LinkEpisode.PhoneMarker + Hash + ":" + handle,cancellationToken:token);
                var question = await LinkWire.ReadAsync(tls,token);
                await LinkWire.WriteAsync(tls,new { kind="result", id=question.GetProperty("id").GetInt64(), hash=Hash, error=playbackError },token);
                try
                {
                    await attempt;
                    check(false,"A phone error cannot yield a playback address");
                }
                catch (SiteUnavailableException failure)
                {
                    check((failure.Reason == "link-episode-expired") == (playbackError == "episode-expired"),
                        "Only pre-resolution eviction can renew the phone episode: " + playbackError);
                }
            }
            var split = LinkEpisode.ReadPhoneMedia(JsonSerializer.SerializeToElement(new {
                url="https://example.org/video.m4s",audio="https://example.org/sound.m4s" }),Site);
            check(split.AudioTracks?.Single().AbsoluteUri == "https://example.org/sound.m4s",
                "Validated split audio is delivered to the C# media path");
            foreach (var bad in new[] { "https://example.org/a.m4s?BDUSS=private",
                "https://example.org/a.m4s?lg_site%253Dprivate", "https://user@example.org/a.m4s",
                "http://127.0.0.1/a.m4s", "file:///a.mp4", "https://example.org/hidden.html" })
            {
                try
                {
                    LinkEpisode.ReadPhoneMedia(JsonSerializer.SerializeToElement(new { url="https://example.org/v.m4s",audio=bad }),Site);
                    throw new InvalidOperationException("Invalid accompanying audio reached playback");
                }
                catch (SiteUnavailableException) { }
            }
            var wireErrors = new Dictionary<string,string>
            {
                ["dir-network"] = LinkSession.ErrorMessage("dir-network"),
                ["dir-permission"] = LinkSession.ErrorMessage("dir-permission"),
                ["dir-storage"] = LinkSession.ErrorMessage("dir-storage"),
                ["missing-search"] = LinkSession.ErrorMessage("missing-search"),
                ["empty-search"] = LinkSession.ErrorMessage("empty-search"),
                ["site-read-failed"] = LinkSession.ErrorMessage("site-read-failed"),
                ["read-failed"] = LinkSession.ErrorMessage("read-failed"),
                ["not-shared"] = LinkSession.ErrorMessage("not-shared"),
                ["untrusted"] = LinkSession.ErrorMessage("untrusted"),
                ["changed"] = LinkSession.ErrorMessage("changed"),
                ["unsupported"] = LinkSession.ErrorMessage("unsupported")
            };
            foreach (var pair in wireErrors)
            {
                var attempt = router.GetHomeAsync(Site, token);
                var question = await LinkWire.ReadAsync(tls, token);
                check(question.String("op") == "home", "Error mapping query uses the linked home operation");
                await LinkWire.WriteAsync(tls, new { kind = "result", id = question.GetProperty("id").GetInt64(),
                    hash = Hash, error = pair.Key }, token);
                try { await attempt; check(false, "Phone error code must fail home read: " + pair.Key); }
                catch (SiteUnavailableException failure)
                {
                    check(failure.Message == pair.Value && failure.Cause == pair.Value &&
                        failure.Reason == "android-link-unavailable" && !failure.Message.Contains(pair.Key),
                        "Phone wire error surfaces accurate desktop guidance without raw code: " + pair.Key);
                }
            }
            var unfinished = router.GetHomeAsync(Site, token);
            _ = await LinkWire.ReadAsync(tls, token);
            link.Configure(false, null);
            try { await unfinished; throw new InvalidOperationException("Old session succeeded"); }
            catch (SiteUnavailableException) { }
            check(!link.Connected && link.Paired && !router.CanSearch(Site), "Opt-out stops pending work and removes search eligibility");
            check(!File.ReadAllText(Path.Combine(AppPaths.Root, "site-link.bin")).Contains(key), "Binding secret is not stored in plain text");
            link.Configure(true, Loop);
            using var rejoin = await OpenAsync(pin, key, "", token);
            await WaitAsync(() => link.Connected, token);
            check(link.Supports(Site), "Challenge authentication reconnects without scanning again");
            check(!router.HasSearchPlayback(Site,reusable,router.CatalogRevision(Site)), "Reconnection invalidates old search media");
            try { await link.InteractAsync(Site,card.Id,null,sessionStamp!,token); throw new InvalidOperationException("Menu survived re-pair"); }
            catch (SiteUnavailableException) { }
            link.Forget();
            await ExpectRejectedAsync(pin, key, token);
            check(!link.Paired && !link.Connected, "Forgetting rotates identity and rejects the former device");
        }
        finally
        {
            if (link.Paired) link.Forget();
            link.Configure(false, null);
            await services.Database.DeleteHistoryAsync(new[] { DatabaseService.GetVodId(Site.Key, "pc-17"), DatabaseService.GetVodId(Site.Key, "42") },token);
            foreach (var id in new[] { "pc-17", "42" })
                await services.Database.SetFavoriteAsync(DatabaseService.GetVodId(Site.Key,id),"","","Vod","","",false,token);
            foreach (var setting in new[] { "source.imports","link.received.v1","ui.theme","ui.animations","playback.resume","playback.autoNext",TypePreferences.StorageKey })
            {
                await services.Database.DeleteSettingAsync(setting,token);
                await services.Database.DeleteSettingAsync(LinkSyncPolicy.ClockKey(setting),token);
            }
        }
    }
}
