using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services;
using TV.Services.Link;
using TV.Services.Playback;
using TV.ViewModels;

internal static class AudioExtensionVideoRegressions
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        foreach (var ext in new[] { "mp3", "m4a", "flac", "wav", "aac", "ogg", "opus", "wma", "ape", "mka", "amr", "alac", "dsf", "dff" })
            check(Mp3VideoOverride.AudioExtensions.Contains(ext), "Audio extension set contains ." + ext);
        check(Mp3VideoOverride.ExtensionOf("https://cdn.example/a/b.MP3?token=1#frag") == "mp3" &&
              Mp3VideoOverride.ExtensionOf("folder.mp3/file") == string.Empty,
            "Extension parser ignores query/fragment and folder dots");

        var ep1 = RemoteSeries("repo:1", "show-100", "测试剧集", 0, "第01集.mp3", "第02集.mp3");
        var ep2 = ep1.Copy();
        ep2.EpisodeIndex = 1;
        check(Mp3VideoOverride.SeriesKey(ep1) == Mp3VideoOverride.SeriesKey(ep2) &&
              Mp3VideoOverride.IsMusicExtensionCandidate(ep1) && Mp3VideoOverride.IsMusicExtensionCandidate(ep2),
            "Series key and candidate flag stay stable across disguised episodes");

        var cloud1 = SingleFile("server:quark", "/series/s01/01.mp3", "https://cdn.example/a.mp3?token=1");
        var cloud2 = SingleFile("server:quark", "/series/s01/02.mp3", "https://cdn.example/b.mp3?token=2");
        var cloudOther = SingleFile("server:quark", "/series/s02/01.mp3", "https://cdn.example/c.mp3");
        check(Mp3VideoOverride.SeriesKey(cloud1) == Mp3VideoOverride.SeriesKey(cloud2) &&
              Mp3VideoOverride.SeriesKey(cloud1) != Mp3VideoOverride.SeriesKey(cloudOther),
            "Single-episode cloud series key groups by parent folder");

        var localDirA = SingleFile("local", @"C:\series\a\01.mp3", new Uri(@"C:\series\a\01.mp3").AbsoluteUri);
        var localDirB = localDirA.Copy();
        localDirB.Url = new Uri(@"C:\series\a\02.mp3").AbsoluteUri;
        localDirB.VodId = @"C:\series\a\02.mp3";
        check(Mp3VideoOverride.SeriesKey(localDirA) == Mp3VideoOverride.SeriesKey(localDirB),
            "Local series key groups episodes in the same folder");

        check(!Mp3VideoOverride.IsMusicExtensionCandidate(SingleFile("site", "v1", "https://cdn.example/01.mp4")) &&
              !Mp3VideoOverride.IsMusicExtensionCandidate(new PlaybackRequest { Kind = PlaybackKind.Live, Url = "https://cdn.example/live.mp3" }) &&
              !Mp3VideoOverride.IsMusicExtensionCandidate(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/disc.mp3", IsDiscImage = true }),
            "Live, disc image and video-extension items are not audio-extension candidates");

        var musicAlbum = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = "repo:m", VodId = "alb-1", Url = "https://cdn.example/1.flac", IsMusic = true,
            Item = new VodItem { Id = "alb-1", Name = "精选专辑", TypeName = "流行音乐" },
            Lines = [new PlaybackLine { Name = "无损", Episodes = [new Episode { Name = "01.flac", Url = "https://cdn.example/1.flac" }] }]
        };
        var concert = SingleFile("local", "mv-1", new Uri(@"C:\mv\concert.mp3").AbsoluteUri);
        concert.Title = "某歌手演唱会.mp3";
        concert.Item = new VodItem { Id = "mv-1", Name = "某歌手演唱会.mp3", Remarks = "音乐" };
        concert.IsMusic = true;
        var bareLocalMusic = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = "local", VodId = @"C:\mv\sample.mp3", Url = new Uri(@"C:\mv\sample.mp3").AbsoluteUri,
            IsMusic = true, Item = new VodItem { Id = @"C:\mv\sample.mp3", Name = "sample.mp3", Remarks = "音乐" },
            Lines = [new PlaybackLine { Name = "原画", Episodes = [new Episode { Name = "sample.mp3", Url = new Uri(@"C:\mv\sample.mp3").AbsoluteUri }] }]
        };
        var siblingVideo = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = "server:uc", VodId = "d-2", IsMusic = true,
            Url = "https://cdn.example/b.m4a", EpisodeIndex = 1,
            Lines = [new PlaybackLine { Name = "原画", Episodes =
                [new Episode { Name = "a.mp4", Url = "https://cdn.example/a.mp4" }, new Episode { Name = "b.m4a", Url = "https://cdn.example/b.m4a" }] }]
        };
        var hexSite = new string('a', 64);
        var hexVideo = SingleFile(hexSite, "vid-9", "https://cdn.example/01.opus");
        check(Mp3VideoOverride.Classify(musicAlbum) == Mp3VideoOverride.SeriesKind.Music &&
              Mp3VideoOverride.Classify(concert) != Mp3VideoOverride.SeriesKind.Music &&
              Mp3VideoOverride.Classify(bareLocalMusic) == Mp3VideoOverride.SeriesKind.Uncertain &&
              Mp3VideoOverride.Classify(ep1) == Mp3VideoOverride.SeriesKind.NonMusicSeries &&
              Mp3VideoOverride.Classify(siblingVideo) == Mp3VideoOverride.SeriesKind.NonMusicSeries &&
              Mp3VideoOverride.Classify(hexVideo) == Mp3VideoOverride.SeriesKind.NonMusicSeries,
            "Series classification separates music albums from episode/cue/sibling/hex-site video series");

        check(!LinkSyncPolicy.IsPreference(Mp3VideoOverride.StorageKey) &&
              LinkedChoices.Key(Mp3VideoOverride.StorageKey) is null && Mp3VideoOverride.StorageKey == "local.mp3AsMp4.v1",
            "local.mp3AsMp4.v1 is a non-preference local setting outside Link sync");

        var database = new TV.Services.Persistence.DatabaseService();
        var linkChanged = false;
        database.LinkChanged += () => linkChanged = true;
        await database.DeleteSettingAsync(Mp3VideoOverride.StorageKey, token);

        await Mp3VideoOverride.SetEnabledAsync(database, ep1, true, token);
        var storedRaw = await database.GetSettingAsync(Mp3VideoOverride.StorageKey, token);
        var storedEntries = JsonSerializer.Deserialize<List<string>>(storedRaw!) ?? [];
        var ep2Auto = ep2.Copy();
        ep2Auto.IsMusic = true;
        await Mp3VideoOverride.ApplyAsync(database, ep2Auto, token);
        check(storedEntries.Contains(Mp3VideoOverride.SeriesKey(ep1)) && !linkChanged &&
              ep2Auto.AudioExtensionVideo && !ep2Auto.IsMusic && !ep2Auto.HasFixedVideoTrack,
            "Video override persists under local key, skips LinkChanged and applies to sibling episode");

        var linkedPrefs = await database.LinkedPreferencesAsync(token);
        check(linkedPrefs.Count == 0, "Override writes create no syncable preference records");

        await Mp3VideoOverride.SetEnabledAsync(database, ep1, false, token);
        var forceAudioRequest = ep2.Copy();
        await Mp3VideoOverride.ApplyAsync(database, forceAudioRequest, token);
        using (var reloaded = new TV.Services.Persistence.DatabaseService())
        {
            check(await Mp3VideoOverride.GetModeAsync(reloaded, ep1, token) == Mp3VideoOverride.AudioMode &&
                  forceAudioRequest is { AudioExtensionVideo: false, IsMusic: true },
                "Audio override is stored as audio:<series> and survives a fresh DatabaseService reload");
        }

        var autoNonMusic = ep1.Copy();
        await Mp3VideoOverride.ApplyAsync(database, autoNonMusic, token);
        Mp3VideoOverride.MarkConfirmedAudio(autoNonMusic);
        var afterConfirm = autoNonMusic.Copy();
        await Mp3VideoOverride.ApplyAsync(database, afterConfirm, token);
        var manualVideoAfterConfirm = autoNonMusic.Copy();
        Mp3VideoOverride.Apply(manualVideoAfterConfirm, Mp3VideoOverride.VideoMode, confirmedAudio: true);
        check(Mp3VideoOverride.IsConfirmedAudio(autoNonMusic) &&
              !afterConfirm.AudioExtensionVideo && afterConfirm.IsMusic &&
              manualVideoAfterConfirm.AudioExtensionVideo && !manualVideoAfterConfirm.IsMusic,
            "Confirmed audio episode falls back on later auto loads without overriding explicit video mode");

        var copyProbe = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/x.mp3", AudioExtensionVideo = true }.Copy();
        var reloadVideo = PlayerViewModel.BuildAudioExtensionVideoReload(ep2, enabled: true, positionMs: 42_500, durationMs: 600_000);
        var reloadAudio = PlayerViewModel.BuildAudioExtensionVideoReload(reloadVideo, enabled: false, positionMs: 42_500, durationMs: 600_000);
        check(copyProbe.AudioExtensionVideo, "PlaybackRequest.Copy preserves AudioExtensionVideo");
        check(reloadVideo.AudioExtensionVideo && !reloadVideo.IsMusic && reloadVideo.StartPositionMs == 42_500 &&
              reloadVideo.PreserveRequestedPosition && reloadVideo.Url == ep2.Url &&
              !reloadAudio.AudioExtensionVideo && reloadAudio.IsMusic && reloadAudio.StartPositionMs == 42_500 &&
              reloadAudio.PreserveRequestedPosition,
            "In-series video/audio switch reload request preserves exact position and URL while flipping mode");

        check(!PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/live.m3u8" }, false) &&
              !PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "http://127.0.0.1:12345/proxy/1" }, true) &&
              PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/movie.mp4" }, false) &&
              PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = new Uri(@"C:\series\第01集.mp3").AbsoluteUri, IsMusic = true, AudioExtensionVideo = true }, true) &&
              !PlayerService.ShouldProbeTracklessVideo(new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/real.mp3", IsMusic = true, AudioExtensionVideo = false }, false),
            "Track pre-probe runs for audio-extension video candidates (including local IsLoopback URIs) and skips music/HLS");

        await database.DeleteSettingAsync(Mp3VideoOverride.StorageKey, token);

        var profileRoot = Environment.GetEnvironmentVariable("TV_DATA_ROOT")!;
        var fixtureDir = Path.Combine(profileRoot, "audio-extension-video");
        Directory.CreateDirectory(fixtureDir);
        var localEp1Path = Path.Combine(fixtureDir, "第01集 1080p.mp3");
        var localEp2Path = Path.Combine(fixtureDir, "第02集 1080p.mp3");
        await File.WriteAllBytesAsync(localEp1Path, [0x66, 0x74, 0x79, 0x70], token);
        await File.WriteAllBytesAsync(localEp2Path, [0x66, 0x74, 0x79, 0x70], token);
        var localUrl1 = new Uri(localEp1Path).AbsoluteUri;
        var localUrl2 = new Uri(localEp2Path).AbsoluteUri;

        using var services = new AppServices(playerOnly: true);
        var resolver = new PlaybackResolver(services);
        var localSource = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = "local", VodId = localEp1Path, Url = localUrl1, Title = "第01集 1080p",
            IsMusic = true, SelectedLocalFiles = new HashSet<string> { localUrl1, localUrl2 },
            Lines = [new PlaybackLine { Name = "同目录文件", Episodes =
                [new Episode { Name = "第01集 1080p", Url = localUrl1 }, new Episode { Name = "第02集 1080p", Url = localUrl2 }] }]
        };
        var localResolved = await resolver.ResolveAsync(localSource, new QualityOption("自动", 0), null, token, forDownload: true);
        check(localResolved.AudioExtensionVideo && !localResolved.IsMusic && !localResolved.HasFixedVideoTrack,
            "Resolver opens local audio-suffix NonMusicSeries as video attempt instead of forcing IsMusic");

        await Mp3VideoOverride.SetEnabledAsync(services.Database, localSource, false, token);
        var localAudioResolved = await resolver.ResolveAsync(localSource, new QualityOption("自动", 0), null, token, forDownload: true);
        check(!localAudioResolved.AudioExtensionVideo && localAudioResolved.IsMusic,
            "Resolver respects saved per-series audio override for local candidate");

        using var audioServer = new AudioContentTypeServer();
        var remoteCandidate = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = "remote-site", VodId = "show-9", Url = audioServer.BaseUrl + "stream",
            Title = "第01集.mp3", IsMusic = false,
            Lines = [new PlaybackLine { Name = "高清", Episodes = [new Episode { Name = "第01集.mp3", Url = audioServer.BaseUrl + "stream" }] }]
        };
        var remoteResolved = await resolver.ResolveAsync(remoteCandidate, new QualityOption("自动", 0), token);
        check(remoteResolved.AudioExtensionVideo && !remoteResolved.IsMusic,
            "Resolver does not force IsMusic from audio/mpeg Content-Type for video-series candidate");

        var remoteMusic = remoteCandidate.Copy();
        remoteMusic.Title = "精选流行音乐.flac";
        remoteMusic.Item = new VodItem { Id = "show-9", Name = "精选流行音乐.flac", TypeName = "流行音乐" };
        remoteMusic.Lines[0].Episodes[0].Name = "精选流行音乐.flac";
        var remoteMusicResolved = await resolver.ResolveAsync(remoteMusic, new QualityOption("自动", 0), token);
        check(!remoteMusicResolved.AudioExtensionVideo && remoteMusicResolved.IsMusic,
            "Music-classified audio extension still plays as music immediately");

        await Mp3VideoOverride.SetEnabledAsync(services.Database, localSource, false, token);
        await TestNativePlaybackAsync(check, fixtureDir, token);
        await TestAdaptiveManifestDemuxerAsync(check, services, resolver, fixtureDir, token);
    }

    private static async Task TestAdaptiveManifestDemuxerAsync(Action<bool, string> check, AppServices services,
        PlaybackResolver resolver, string fixtureDir, CancellationToken token)
    {
        var singleFile = new PlaybackRequest { Kind = PlaybackKind.Vod, Url = "https://cdn.example/ep01.mp3", AudioExtensionVideo = true };
        var hlsAdaptive = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Url = "http://127.0.0.1:9000/media/abc.m3u8", AudioExtensionVideo = true,
            IsMusic = false, UseAvformatDemuxer = true, UsesNativeAdaptiveBitrate = true
        };
        var hlsSingleVariant = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Url = "https://cdn.example/media/abc.m3u8", AudioExtensionVideo = true, UseAvformatDemuxer = true
        };
        var dashManifest = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Url = "https://cdn.example/media/abc.mpd", AudioExtensionVideo = true, UseAvformatDemuxer = true
        };
        var adaptiveFlagOnly = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Url = "http://127.0.0.1:9000/media/adaptive.mp4", AudioExtensionVideo = true,
            UseAvformatDemuxer = true, UsesNativeAdaptiveBitrate = true
        };
        var nonCandidateAdaptive = adaptiveFlagOnly.Copy();
        nonCandidateAdaptive.AudioExtensionVideo = false;
        PlaybackResolver.NormalizeAudioExtensionDemuxer(nonCandidateAdaptive);

        PlaybackResolver.NormalizeAudioExtensionDemuxer(hlsAdaptive, "application/vnd.apple.mpegurl");
        PlaybackResolver.NormalizeAudioExtensionDemuxer(hlsSingleVariant);
        PlaybackResolver.NormalizeAudioExtensionDemuxer(dashManifest, DashManifest.ContentType);
        PlaybackResolver.NormalizeAudioExtensionDemuxer(adaptiveFlagOnly);

        check(PlayerService.ShouldUseAudioExtensionAvformat(singleFile) && !PlayerService.IsAdaptivePlaylistStream(singleFile),
            "Single-file disguised .mp3 uses candidate avformat demuxer");
        check(!PlayerService.ShouldUseAudioExtensionAvformat(hlsAdaptive) && !hlsAdaptive.UseAvformatDemuxer &&
              !PlayerService.ShouldUseAudioExtensionAvformat(hlsSingleVariant) && !hlsSingleVariant.UseAvformatDemuxer &&
              !PlayerService.ShouldUseAudioExtensionAvformat(dashManifest) && !dashManifest.UseAvformatDemuxer &&
              !PlayerService.ShouldUseAudioExtensionAvformat(adaptiveFlagOnly) && !adaptiveFlagOnly.UseAvformatDemuxer &&
              !PlayerService.ShouldProbeTracklessVideo(hlsAdaptive, true) &&
              !PlayerService.ShouldProbeTracklessVideo(hlsSingleVariant, false) &&
              !PlayerService.ShouldProbeTracklessVideo(dashManifest, false) &&
              !PlayerService.ShouldProbeTracklessVideo(adaptiveFlagOnly, false) &&
              !PlayerService.ShouldUseAudioExtensionAvformat(singleFile, "application/vnd.apple.mpegurl") &&
              !PlayerService.ShouldUseAudioExtensionAvformat(singleFile, DashManifest.ContentType),
            "HLS/DASH playlists, Content-Types and UsesNativeAdaptiveBitrate disable candidate avformat and track pre-probe");
        check(nonCandidateAdaptive.UseAvformatDemuxer, "Non-candidate UseAvformatDemuxer behavior is unchanged by candidate normalization");

        var ffmpeg = Environment.GetEnvironmentVariable("TV_FFMPEG")!;
        var tsPath = Path.Combine(fixtureDir, "hls-seg.ts");
        await RunFfmpeg(ffmpeg, "-y -f lavfi -i testsrc2=size=320x180:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 8 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -f mpegts \"" + tsPath + "\"", token);
        var tsBytes = await File.ReadAllBytesAsync(tsPath, token);
        const string mediaPlaylist = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:8\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:8.0,\nseg.ts\n#EXT-X-ENDLIST\n";
        const string masterPlaylist = "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=320x180,CODECS=\"avc1.64001f,mp4a.40.2\"\nlow/index.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=1500000,RESOLUTION=640x360,CODECS=\"avc1.64001f,mp4a.40.2\"\nhigh/index.m3u8\n";
        const string audioMaster = "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS=\"mp4a.40.2\"\na.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=192000,CODECS=\"mp4a.40.2\"\nb.m3u8\n";
        var mpd = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"static\" mediaPresentationDuration=\"PT8S\" minBufferTime=\"PT2S\">" +
            "<Period><AdaptationSet contentType=\"video\" mimeType=\"video/mp4\">" +
            "<Representation id=\"v360\" bandwidth=\"800000\" width=\"640\" height=\"360\" codecs=\"avc1.64001f\" />" +
            "<Representation id=\"v720\" bandwidth=\"2400000\" width=\"1280\" height=\"720\" codecs=\"avc1.64001f\" />" +
            "</AdaptationSet></Period></MPD>";
        var mpegUrl = "application/vnd.apple.mpegurl";
        var routes = new Dictionary<string, (string Type, byte[] Data)>
        {
            ["/master.m3u8"] = (mpegUrl, Encoding.UTF8.GetBytes(masterPlaylist)),
            ["/low/index.m3u8"] = (mpegUrl, Encoding.UTF8.GetBytes(mediaPlaylist)),
            ["/high/index.m3u8"] = (mpegUrl, Encoding.UTF8.GetBytes(mediaPlaylist)),
            ["/low/seg.ts"] = ("video/mp2t", tsBytes),
            ["/high/seg.ts"] = ("video/mp2t", tsBytes),
            ["/audio-master.m3u8"] = (mpegUrl, Encoding.UTF8.GetBytes(audioMaster)),
            ["/manifest.mpd"] = (DashManifest.ContentType, Encoding.UTF8.GetBytes(mpd))
        };
        using var server = new RouteHttpServer(routes);

        static PlaybackRequest CandidateSource(string url, string episodeName, string id) => new()
        {
            Kind = PlaybackKind.Vod, SiteKey = "remote-manifest", VodId = id, Url = url, Title = episodeName,
            IsMusic = false, UseAvformatDemuxer = true,
            Lines = [new PlaybackLine { Name = "线路", Episodes = [new Episode { Name = episodeName, Url = url }] }]
        };

        var masterSource = CandidateSource(server.BaseUrl + "master.m3u8", "第01集.mp3", "hls-master");
        var hlsAuto = await resolver.ResolveAsync(masterSource, new QualityOption("自动", 0), token);
        check(hlsAuto.AudioExtensionVideo && !hlsAuto.IsMusic && hlsAuto.UsesNativeAdaptiveBitrate &&
              !hlsAuto.UseAvformatDemuxer && HlsManifest.IsPlaylist(hlsAuto.Url, null) &&
              !PlayerService.ShouldUseAudioExtensionAvformat(hlsAuto) && !PlayerService.ShouldProbeTracklessVideo(hlsAuto, true),
            "HLS multi-variant auto candidate keeps native adaptive bitrate, .m3u8 URL and clears forced avformat/pre-probe");

        var hlsSpecific = await resolver.ResolveAsync(masterSource, new QualityOption("360p", 360), token);
        check(hlsSpecific.AudioExtensionVideo && !hlsSpecific.IsMusic && !hlsSpecific.UsesNativeAdaptiveBitrate &&
              !hlsSpecific.UseAvformatDemuxer && HlsManifest.IsPlaylist(hlsSpecific.Url, null) &&
              !PlayerService.ShouldUseAudioExtensionAvformat(hlsSpecific) && !PlayerService.ShouldProbeTracklessVideo(hlsSpecific, false),
            "HLS specific-variant playlist candidate keeps native HLS playlist URL without forced avformat/pre-probe");

        var audioHls = await resolver.ResolveAsync(
            CandidateSource(server.BaseUrl + "audio-master.m3u8", "第02集.mp3", "hls-audio"), new QualityOption("自动", 0), token);
        check(!audioHls.AudioExtensionVideo && audioHls.IsMusic,
            "Genuinely audio-only HLS manifest still resolves to pure audio");

        var dashSource = CandidateSource(server.BaseUrl + "manifest.mpd", "第03集.mp3", "dash-mpd");
        var dashAuto = await resolver.ResolveAsync(dashSource, new QualityOption("自动", 0), token);
        check(dashAuto.AudioExtensionVideo && !dashAuto.IsMusic && !dashAuto.UseAvformatDemuxer &&
              DashManifest.IsPlaylist(dashAuto.Url, DashManifest.ContentType) &&
              !PlayerService.ShouldUseAudioExtensionAvformat(dashAuto) && !PlayerService.ShouldProbeTracklessVideo(dashAuto, true),
            "DASH auto candidate keeps manifest stream without forced avformat/pre-probe");

        var dashSpecific = await resolver.ResolveAsync(dashSource, new QualityOption("360p", 360), token);
        check(dashSpecific.AudioExtensionVideo && !dashSpecific.IsMusic && !dashSpecific.UseAvformatDemuxer &&
              DashManifest.IsPlaylist(dashSpecific.Url, null) &&
              !PlayerService.ShouldUseAudioExtensionAvformat(dashSpecific) && !PlayerService.ShouldProbeTracklessVideo(dashSpecific, false),
            "DASH specific-variant proxied .mpd candidate clears forced avformat/pre-probe");

        var meter = new PlaybackStabilityRegressions.PcmMeter();
        using var player = meter.CreatePlayer(true);
        player.HardwareDecoding = false;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);
        using var hlsPlayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        hlsPlayCts.CancelAfter(TimeSpan.FromSeconds(25));
        var hlsToken = hlsPlayCts.Token;
        var hlsRequest = hlsSpecific.Copy();
        hlsRequest.ForceSoftwareDecoding = true;
        hlsRequest.AudioExtensionVideo = true;
        hlsRequest.IsMusic = false;
        PlayerSnapshot snap = new(VLCState.NothingSpecial, false, 0, 0, false, 0, [], [], -1, -1, null, 1);
        try
        {
            await PlayWithTimeoutAsync(player, hlsRequest, hlsToken);
            while (true)
            {
                snap = await player.ReadSnapshotAsync(hlsToken);
                if (snap.State == VLCState.Playing && snap.AudioTrack >= 0 && snap.VideoFormat is { Height: > 0 }) break;
                if (snap.State == VLCState.Error) throw new InvalidOperationException("Candidate HLS playback entered Error state.");
                await Task.Delay(80, hlsToken);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Candidate HLS playback timed out: state={snap.State}, time={snap.TimeMs}, url={hlsRequest.Url}");
        }
        check(snap is { AudioOnly: false, AudioTrack: >= 0, VideoFormat.Height: > 0 },
            $"Candidate HLS variant playlist plays natively through VLC HLS demuxer without forced avformat (height={snap.VideoFormat?.Height})");
        await player.StopAsync(TimeSpan.FromSeconds(5));
    }

    private static PlaybackRequest RemoteSeries(string site, string id, string name, int episodeIndex, params string[] names)
    {
        var episodes = names.Select((n, i) => new Episode { Name = n, Url = $"https://cdn.example/{i + 1}.mp3" }).ToList();
        return new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, SiteKey = site, VodId = id, Title = name, Url = episodes[episodeIndex].Url,
            EpisodeIndex = episodeIndex,
            Item = new VodItem { Id = id, Name = name, SiteKey = site },
            Lines = [new PlaybackLine { Name = "线路", Episodes = episodes }]
        };
    }

    private static PlaybackRequest SingleFile(string site, string id, string url) => new()
    {
        Kind = PlaybackKind.Vod, SiteKey = site, VodId = id, Url = url,
        Title = id, IsMusic = true,
        Item = new VodItem { Id = id, Name = id, SiteKey = site },
        Lines = [new PlaybackLine { Name = "原画", Episodes = [new Episode { Name = id, Url = url }] }]
    };

    private static async Task TestNativePlaybackAsync(Action<bool, string> check, string fixtureDir, CancellationToken token)
    {
        var ffmpeg = Environment.GetEnvironmentVariable("TV_FFMPEG");
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
            ffmpeg = Directory.GetFiles(Path.Combine(Directory.GetCurrentDirectory(), ".tools", "ffmpeg-qa", "imageio_ffmpeg", "binaries"), "ffmpeg*.exe").FirstOrDefault();
        check(ffmpeg is not null && File.Exists(ffmpeg), "ffmpeg fixture generator is available via Use-Workspace");

        var sourceMp4 = Path.Combine(fixtureDir, "fixture-video.mp4");
        var sourceAudio = Path.Combine(fixtureDir, "fixture-audio.m4a");
        await RunFfmpeg(ffmpeg!, "-y -f lavfi -i testsrc2=size=320x180:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 6 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -movflags +faststart \"" + sourceMp4 + "\"", token);
        await RunFfmpeg(ffmpeg!, "-y -f lavfi -i sine=frequency=440:sample_rate=48000 -t 6 -vn -c:a aac \"" + sourceAudio + "\"", token);
        var disguisedMp3 = Path.Combine(fixtureDir, "S01E01.1080p.mp3");
        var pureAudioMp3 = Path.Combine(fixtureDir, "纯音乐试听.mp3");
        File.Copy(sourceMp4, disguisedMp3, overwrite: true);
        File.Copy(sourceAudio, pureAudioMp3, overwrite: true);

        using (var prepCts = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            prepCts.CancelAfter(TimeSpan.FromSeconds(10));
            using var prepared = await PlaybackInputPreparation.PrepareAsync(new PlaybackRequest
            {
                Kind = PlaybackKind.Vod, Url = new Uri(disguisedMp3).AbsoluteUri, IsMusic = true, AudioExtensionVideo = true
            }, prepCts.Token);
            check(true, "PlaybackInputPreparation pre-probe for disguised candidate completes without event-thread dispose deadlock");
        }

        var meter = new PlaybackStabilityRegressions.PcmMeter();
        using var player = meter.CreatePlayer(true);
        player.HardwareDecoding = false;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);

        using var nativeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        nativeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        var nativeToken = nativeTimeout.Token;
        PlayerSnapshot snap = new(VLCState.NothingSpecial, false, 0, 0, false, 0, [], [], -1, -1, null, 1);
        try
        {
            await PlayWithTimeoutAsync(player, new PlaybackRequest
            {
                Kind = PlaybackKind.Vod, Title = "S01E01", Url = new Uri(disguisedMp3).AbsoluteUri,
                IsMusic = true, AudioExtensionVideo = true, StartPositionMs = 1200, KnownDurationMs = 6000,
                ForceSoftwareDecoding = true
            }, nativeToken);
            while (true)
            {
                snap = await player.ReadSnapshotAsync(nativeToken);
                if (snap.State == VLCState.Playing && snap.AudioTrack >= 0 && snap.VideoFormat is { Height: > 0 } && !snap.PositionPending)
                    break;
                if (snap.State == VLCState.Error) throw new InvalidOperationException("Disguised .mp3 video playback entered Error state.");
                await Task.Delay(80, nativeToken);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Disguised .mp3 video timed out: state={snap.State}, time={snap.TimeMs}, audioTrack={snap.AudioTrack}, video={snap.VideoFormat}, height={player.CurrentVideoHeight}");
        }
        check(!snap.AudioOnly && player.CurrentVideoHeight > 0 && snap.TimeMs >= 1000,
            $"Disguised .mp3 plays real video track with audio (height={player.CurrentVideoHeight}, time={snap.TimeMs}ms) and does not add :no-video");

        await PlayWithTimeoutAsync(player, new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = "纯音频", Url = new Uri(pureAudioMp3).AbsoluteUri,
            IsMusic = false, AudioExtensionVideo = true, ForceSoftwareDecoding = true
        }, nativeToken);
        try
        {
            while (true)
            {
                snap = await player.ReadSnapshotAsync(nativeToken);
                if (snap.AudioOnly && snap.State == VLCState.Playing) break;
                if (snap.State == VLCState.Error) throw new InvalidOperationException("Audio-only fallback playback entered Error state.");
                await Task.Delay(80, nativeToken);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Audio-only fallback timed out: state={snap.State}, time={snap.TimeMs}, audioTrack={snap.AudioTrack}, video={snap.VideoFormat}");
        }
        var audioTimeBefore = snap.TimeMs;
        await Task.Delay(450, token);
        snap = await player.ReadSnapshotAsync(token);
        check(snap.AudioOnly && snap.AudioTrack >= 0 && snap.TimeMs > audioTimeBefore,
            "Candidate with real audio-only tracks (no video track) falls back to continuous pure-audio playback");

        await player.StopAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task PlayWithTimeoutAsync(PlayerService player, PlaybackRequest request, CancellationToken token)
    {
        var playTask = player.PlayAsync(request, token);
        var completed = await Task.WhenAny(playTask, Task.Delay(TimeSpan.FromSeconds(12), CancellationToken.None));
        if (!ReferenceEquals(completed, playTask))
            throw new InvalidOperationException("PlayerService.PlayAsync did not finish within 12s for " + request.Title);
        await playTask;
    }

    private static async Task RunFfmpeg(string ffmpeg, string arguments, CancellationToken token)
    {
        using var process = Process.Start(new ProcessStartInfo(ffmpeg, "-hide_banner -loglevel error " + arguments)
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
        })!;
        var stderr = await process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0) throw new InvalidOperationException("ffmpeg fixture failed: " + stderr);
    }

    private sealed class RouteHttpServer : IDisposable
    {
        private readonly Dictionary<string, (string Type, byte[] Data)> _routes;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        internal string BaseUrl { get; }

        internal RouteHttpServer(Dictionary<string, (string Type, byte[] Data)> routes)
        {
            _routes = routes;
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => RespondAsync(client));
            }
        }

        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            try
            {
                using var stream = client.GetStream();
                var buffer = new byte[4096];
                var header = new StringBuilder();
                while (header.Length < 16384)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, 2048), _cts.Token);
                    if (read <= 0) return;
                    header.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    if (header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                }
                var text = header.ToString();
                var firstLine = text.Split("\r\n")[0];
                var parts = firstLine.Split(' ');
                if (parts.Length < 2) return;
                var path = parts[1].Split('?')[0];
                if (!_routes.TryGetValue(path, out var route))
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _cts.Token);
                    return;
                }
                var start = 0L;
                var end = route.Data.Length - 1L;
                var partial = false;
                foreach (var line in text.Split("\r\n"))
                {
                    if (!line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                    var spec = line[13..].Split('-', 2);
                    if (long.TryParse(spec[0], out var from) && from >= 0 && from <= route.Data.Length - 1L)
                    {
                        start = from;
                        end = route.Data.Length - 1L;
                        if (spec.Length == 2 && long.TryParse(spec[1], out var to)) end = Math.Min(end, to);
                        if (end >= start) partial = true;
                        else end = route.Data.Length - 1L;
                    }
                }
                var count = (int)(end - start + 1);
                var isHead = parts[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase);
                var status = partial ? "206 Partial Content" : "200 OK";
                var headers = $"HTTP/1.1 {status}\r\nContent-Type: {route.Type}\r\nContent-Length: {count}\r\nAccept-Ranges: bytes\r\n" +
                    (partial ? $"Content-Range: bytes {start}-{end}/{route.Data.Length}\r\n" : string.Empty) +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), _cts.Token);
                if (!isHead && count > 0) await stream.WriteAsync(route.Data.AsMemory((int)start, count), _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
            catch { }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private sealed class AudioContentTypeServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        internal string BaseUrl { get; }

        internal AudioContentTypeServer()
        {
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _loop = ServeAsync();
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    try
                    {
                        using var stream = client.GetStream();
                        var buffer = new byte[4096];
                        var header = new StringBuilder();
                        while (header.Length < 8192)
                        {
                            var read = await stream.ReadAsync(buffer.AsMemory(0, 2048), _cts.Token);
                            if (read <= 0) return;
                            header.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            if (header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                        }
                        var body = Encoding.ASCII.GetBytes(new string('x', 256));
                        var isHead = header.ToString().StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase);
                        var response = $"HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _cts.Token);
                        if (!isHead) await stream.WriteAsync(body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                    catch { }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
