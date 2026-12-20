using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services;
using TV.Services.Library;
using TV.Services.Link;
using TV.Services.Persistence;
using TV.Services.Playback;

internal static class ProgressSyncRegressions
{
    internal static void Run(Action<bool,string> check)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var digest = new string('a',64);
        var site = new SyncItem(2,"a",now,digest,"进度 100%","主线","第一集",5000,15000);
        var auth = JsonSerializer.SerializeToElement(new { scopes = 6, syncDirection = 3, progressSync = true });
        var grant = LinkSyncGrant.Negotiate(LinkScope.All,SyncDirection.Both,auth);
        check(grant is { Progress:true, History:true, Send:true, Receive:true } &&
              grant.Scopes == (LinkScope.History | LinkScope.Favorites),
            "A progress grant requires matching history choices and explicit capability negotiation");
        check(!LinkSyncGrant.Negotiate(LinkScope.Favorites,SyncDirection.Both,auth).Progress &&
              !LinkSyncGrant.Negotiate(LinkScope.None,SyncDirection.Both,auth).Progress &&
              !LinkSyncGrant.Negotiate(LinkScope.All,SyncDirection.Both,
                  JsonSerializer.SerializeToElement(new { scopes=2,progressSync=true })).Progress &&
              !LinkSyncGrant.Negotiate(LinkScope.All,SyncDirection.Both,
                  JsonSerializer.SerializeToElement(new { scopes=2,syncDirection=3,progressSync="true" })).Progress,
            "Legacy, disabled and malformed peers do not gain progress access");
        static bool Rejects(LinkSyncGrant grant, JsonElement reply, bool requested=true, bool progress=true)
        {
            try { grant.CheckReply(reply,requested,progress); return false; }
            catch (InvalidDataException) { return true; }
        }
        JsonElement Frame(IEnumerable<SyncItem> entries, int direction=3, int mask=2, long? clock=null) =>
            JsonSerializer.SerializeToElement(new { rows=entries,scopes=mask,syncDirection=direction,
                progress=true,clock=clock ?? now,applied=0,deferred=0,remaining=0 },JsonSerializerOptions.Web);
        var ok = Frame([site]);
        check(!Rejects(grant,ok) && Rejects(grant,ok,progress:false) && Rejects(grant with { Progress=false },ok) &&
              Rejects(grant,Frame([site],clock:now-120000)) && Rejects(grant,Frame([site],clock:now+120000)) &&
              Rejects(grant,Frame([site],mask:6)) && Rejects(grant,Frame([site with { Scope=4 }])) &&
              Rejects(grant,Frame(Enumerable.Repeat(site,9))),
            "History-only replies reject broader scopes, stale clocks, excessive rows and mixed categories");
        var send = LinkSyncGrant.Negotiate(LinkScope.All,SyncDirection.ComputerToPhone,auth);
        var receive = LinkSyncGrant.Negotiate(LinkScope.All,SyncDirection.PhoneToComputer,auth);
        check(send.Progress && receive.Progress && Rejects(send,Frame([site],2)) &&
              !Rejects(send,Frame([],2),requested:false) && !Rejects(receive,Frame([site],1)) &&
              Rejects(receive,Frame([site],2)) && Rejects(receive,Frame([site],1),requested:false),
            "A one-way progress round cannot return rows in the opposite direction");
        var hidden = new[] { "LG_SITE%3Dhidden","lg_site = hidden","Cookie%253A value",
            "https%3A%2F%2Fexample.org","lgc-phone%3Ahandle",@"C:\Users\sample","Authorization = value" };
        check(LinkSyncPolicy.Valid(site,LinkScope.History,now) && hidden.All(text =>
                !LinkSyncPolicy.Valid(site with { Title=text },LinkScope.History,now)),
            "Credentials, encoded handles, media addresses and paths stay outside progress frames");
        var rows = Enumerable.Range(1,24).Select(i => site with { At=now-i,Id=i.ToString() })
            .Append(site).Append(site with { At=now-1000 }).Append(site with { Id="private",Title="token=hidden" })
            .Append(new SyncItem(4,"other",now,digest,"收藏")).ToList();
        var recent = LinkSyncPolicy.ProgressRows(rows,new Dictionary<string,long> { [rows[0].Identity]=now },now);
        check(recent.Count==8 && recent[0]==site && recent[1]==rows[1] && recent[^1]==rows[7],
            "Only the latest eight distinct unacknowledged watch records enter a progress frame");
        var sample = DateTimeOffset.FromUnixTimeMilliseconds(now);
        var before = sample.UtcTicks - 1;
        check(DatabaseService.NextHistoryRevision(sample,now+60_000,before)==now+60_001 &&
              DatabaseService.NextHistoryRevision(sample,now+60_001,before)==null &&
              DatabaseService.NextHistoryRevision(sample,now+1,sample.UtcTicks)==null &&
              DatabaseService.NextHistoryRevision(sample,now+1,null)==null &&
              DatabaseService.NextHistoryRevision(sample,now-1,null)==now &&
              LinkSyncPolicy.Valid(site with { At=now+60_000 },LinkScope.History,now) &&
              !LinkSyncPolicy.Valid(site with { At=now+60_001 },LinkScope.History,now),
            "A desktop edit can advance a known phone revision only within the permitted clock difference");
    }

    internal static async Task CheckStorageAsync(AppServices services,SourceSite site,Action<bool,string> check,CancellationToken token)
    {
        var db = services.Database;
        var hash = LinkIdentity.Digest(site);
        const string binding = "progress-regression";
        var item = new VodItem { SiteKey=site.Key,SiteName=site.Name,Id="sync-progress",Name="续播测试",LibrarySiteDigest=hash };
        var request = new PlaybackRequest
        {
            Kind=PlaybackKind.Vod,SiteKey=site.Key,VodId=item.Id,Title=item.Name,Item=item,
            Lines=[new PlaybackLine { Name="主线",Episodes=[
                new Episode { Name="第一集",Url="https://example.org/1" },
                new Episode { Name="第二集",Url="https://example.org/2" }] }]
        };
        var sync = new LinkSync(db,() => services.Config);
        sync.Bind(binding,LinkScope.All);
        var local = 0;
        var remote = 0;
        void Edited() => local++;
        db.ProgressChanged += Edited;
        sync.ProgressApplied += () => remote++;
        var seen = await db.GetSettingAsync("link.received.v1",token);
        try
        {
            var writer = new PlaybackHistoryWriter(db);
            writer.Queue(request,2100,15000,21);
            await writer.FlushAsync(token);
            var first = (await sync.ProgressSnapshotAsync(binding,token)).Single(row => row.Id == item.Id);
            var next = first with { Position=7900,At=first.At+10 };
            var frame = JsonSerializer.SerializeToElement(new { rows=new[] { next } },JsonSerializerOptions.Web);
            var result = await sync.MergeAsync(LinkScope.History,[first],frame,token,binding,progress:true);
            var current = await db.GetVodHistoryAsync(item,token);
            check(result.Applied==1 && current?.PositionMs==7900 &&
                  (await db.GetEpisodeProgressAsync(request,token))?.PositionMs==7900 &&
                  current.ReadRequest()?.Lines.SelectMany(line=>line.Episodes).All(ep=>ep.Url=="")==true,
                "A phone seek updates the desktop record and precise episode without persisting a stream URL");
            check(local==1 && remote==1 && request.StartPositionMs==0 &&
                  (await sync.ProgressSnapshotAsync(binding,token)).All(row=>row.Id!=item.Id) &&
                  (await sync.MergeAsync(LinkScope.History,[],frame,token,binding,progress:true)).Applied==0,
                "Remote seeks do not echo, change the running player or replay as new records");
            writer.Queue(request,2100,15000,21);
            await writer.FlushAsync(token);
            await db.SaveHistorySnapshotAsync(request,2500,15000,DateTimeOffset.FromUnixTimeMilliseconds(first.At),token);
            check(local==1 && (await db.GetVodHistoryAsync(item,token))?.PositionMs==7900,
                "A delayed write or unchanged exit flush cannot move a newer progress record backward");
            var later = next with { Episode="第二集",At=next.At+10,Position=4200 };
            var second = JsonSerializer.SerializeToElement(new { rows=new[] { later } },JsonSerializerOptions.Web);
            await sync.MergeAsync(LinkScope.History,[],second,token,binding,progress:true);
            var other = request.Copy();
            other.EpisodeIndex=1;
            check((await db.GetEpisodeProgressAsync(request,token))?.PositionMs==7900 &&
                  (await db.GetEpisodeProgressAsync(other,token))?.PositionMs==4200 &&
                  (await db.GetVodHistoryAsync(item,token))?.CreateResumeRequest() is { EpisodeIndex:1,StartPositionMs:4200 },
                "A second linked episode leaves the previous episode checkpoint intact");

            // Pause the initial library load after reading history. A full
            // reconciliation arrives before the slow local scan releases its gate.
            using var gate = new SemaphoreSlim(1,1);
            await gate.WaitAsync(token);
            var refresh = new LinkedLibraryRefresh();
            var stale = await db.GetVodHistoryAsync(item, token);
            var visible = stale?.PositionMs;
            var reads = 0;
            var otherChanges = 0;
            var favorites = false;
            Task? queued = null;
            Task combined = Task.CompletedTask;
            async Task ReadAsync(bool includeFavorites)
            {
                favorites |= includeFavorites;
                visible = (await db.GetVodHistoryAsync(item, token))?.PositionMs;
                reads++;
            }
            void Arrived() => queued = refresh.QueueAsync(gate, false, ReadAsync);
            sync.ProgressApplied += Arrived;
            sync.Applied += _ => otherChanges++;
            var rewind = later with { Position=0,At=later.At+10 };
            var complete = JsonSerializer.SerializeToElement(new { rows=new[] { rewind } },JsonSerializerOptions.Web);
            try
            {
                var full = await sync.MergeAsync(LinkScope.History,[],complete,token,binding);
                check(full.Applied==1 && remote==3 && otherChanges==0 && reads==0 && queued is { IsCompleted:false },
                    "A history-only full sync queues a narrow read behind an in-flight page load");
                combined = Task.WhenAll(refresh.QueueAsync(gate, true, ReadAsync),
                    refresh.QueueAsync(gate, false, ReadAsync));
                visible = stale?.PositionMs;
            }
            finally { gate.Release(); }
            await combined.WaitAsync(token);
            if (queued != null) await queued.WaitAsync(token);
            check(stale?.PositionMs==4200 && visible==0 && reads==1 && favorites && local==1 &&
                (await db.GetEpisodeProgressAsync(other,token))?.PositionMs==0 &&
                (await db.GetEpisodeProgressAsync(request,token))?.PositionMs==7900 &&
                (await sync.MergeAsync(LinkScope.History,[],complete,token,binding)).Applied==0 && remote==3,
                "A queued reread supersedes stale history, coalesces favorites and never echoes zero or a repeated reply");
            sync.ProgressApplied -= Arrived;

            var batches = new List<bool>();
            async Task DuringAsync(bool includeFavorites)
            {
                batches.Add(includeFavorites);
                if (batches.Count != 1) return;
                await refresh.QueueAsync(gate, true, DuringAsync);
                await refresh.QueueAsync(gate, false, DuringAsync);
            }
            await refresh.QueueAsync(gate, false, DuringAsync).WaitAsync(token);
            check(batches.SequenceEqual(new[] { false, true }) && gate.CurrentCount == 1,
                "A second wave received while refreshing rereads both lists once and releases the page gate");
            await CheckPhoneClockAsync(db,sync,request,hash,binding,check,token);
        }
        finally
        {
            db.ProgressChanged -= Edited;
            if (await db.GetVodHistoryAsync(item,token) is { } saved) await db.DeleteHistoryAsync(saved.Id,token);
            await db.SetSettingAsync("link.received.v1",seen ?? "{}",token);
        }
    }

    private static async Task CheckPhoneClockAsync(DatabaseService db,LinkSync sync,PlaybackRequest template,
        string digest,string binding,Action<bool,string> check,CancellationToken token)
    {
        PlaybackRequest Work(string id)
        {
            var play = template.Copy();
            play.Item = template.Item!.Copy();
            play.Item.Id = play.VodId = id;
            return play;
        }
        var a = Work("sync-ahead-a");
        var b = Work("sync-ahead-b");
        var phoneAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+40_000;
        JsonElement Phone(PlaybackRequest request,long at) => JsonSerializer.SerializeToElement(
            new { rows=new[] { new SyncItem(2,request.VodId,at,digest,request.Title,"主线","第一集",8100,15000) } },
            JsonSerializerOptions.Web);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var queue = new PlaybackHistoryWriter(async (entry,ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            await db.SaveHistorySnapshotAsync(entry.Request,entry.PositionMs,entry.DurationMs,entry.CapturedAt,ct);
            writes++;
        });
        try
        {
            // Both phone records have the same revision. Capture both desktop
            // edits after receiving A but before B arrives, then flush together.
            await db.SaveHistoryAsync(a,5000,15000,token);
            check((await sync.MergeAsync(LinkScope.History,[],Phone(a,phoneAt),token,binding,true)).Applied==1,
                "An ahead-of-clock phone edit updates a locally owned title");
            queue.Queue(a,1400,15000,1);
            await entered.Task.WaitAsync(token);
            queue.Queue(b,2200,15000,2);
            check((await sync.MergeAsync(LinkScope.History,[],Phone(b,phoneAt),token,binding)).Applied==1,
                "A full import may overtake another queued local sample");
            release.SetResult();
            await queue.FlushAsync(token);
            var local = await db.GetVodHistoryAsync(a.Item!,token);
            var remote = await db.GetVodHistoryAsync(b.Item!,token);
            check(writes==2 && local?.PositionMs==1400 && local.UpdatedAt.ToUnixTimeMilliseconds()==phoneAt+1 &&
                  remote?.PositionMs==8100 && remote.UpdatedAt.ToUnixTimeMilliseconds()==phoneAt,
                "Only the newer local rewind survives, isolated by record even when phone clocks agree");
            queue.Queue(b,2200,15000,2);
            await queue.FlushAsync(token);
            check(writes==2 && (await db.GetVodHistoryAsync(b.Item!,token))?.PositionMs==8100,
                "An unchanged exit checkpoint does not revive a superseded local sample");
            using (var reopened = new DatabaseService())
            {
                var writer = new PlaybackHistoryWriter(reopened);
                writer.Queue(b,1200,15000,1);
                await writer.FlushAsync(token);
                writer.Queue(b,0,15000,1);
                await writer.FlushAsync(token);
                writer.Queue(b,0,15000,1);
                await writer.FlushAsync(token);
            }
            var updated = await db.GetVodHistoryAsync(b.Item!,token);
            var progress = await sync.ProgressSnapshotAsync(binding,token);
            check(updated?.PositionMs==0 && updated.UpdatedAt.ToUnixTimeMilliseconds()==phoneAt+2 &&
                  (await db.GetEpisodeProgressAsync(b,token))?.PositionMs==0 &&
                  progress.Any(row => row.Id==b.VodId && row.At==phoneAt+2 && row.Position==0) &&
                  progress.Any(row => row.Id==a.VodId && row.At==phoneAt+1 && row.Position==1400),
                "Reopening the database preserves a new rewind to zero, repeated exit and the two independent revisions");
            check((await sync.MergeAsync(LinkScope.History,[],Phone(b,phoneAt),token,binding,true)).Applied==0 &&
                  (await sync.MergeAsync(LinkScope.History,[],Phone(b,phoneAt+120_000),token,binding,true)).Applied==0 &&
                  (await db.GetVodHistoryAsync(b.Item!,token))?.PositionMs==0,
                "Late or excessively future phone revisions cannot undo the new desktop checkpoint");
        }
        finally
        {
            release.TrySetResult();
            await queue.FlushAsync(token);
            foreach (var work in new[] { a,b })
                if (await db.GetVodHistoryAsync(work.Item!,token) is { } saved) await db.DeleteHistoryAsync(saved.Id,token);
        }
    }
}
