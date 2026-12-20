using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Link;
using TV.Services.Live;
using TV.Services.Persistence;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

internal static class UzVideoRegressions
{
    private const string Origin = "https://repo.example.invalid/list";
    private const string Final = "https://media.example.invalid/catalog/index";
    private const string Configuration = """
        {"spider":[{"n":"alternate","v":"./another.jar"},{"n":"default","v":"./default.jar;md5;000"},
                    {"name":"alternate","url":"./ignored.jar"}],
         "sites":[{"key":"standard","name":"CMS","api":"../cms","type":1,"spider":"alternate"},
                  {"key":"legacy","type":100,"name":"旧版视频","api":"./video.js","webSite":"https://video.example.invalid","version":"1.0","instance":"videoInstance"},
                  {"name":"视频","api":"./second.js","type":"101"},
                  {"key":"panel","type":200,"name":"推荐","api":"./panel.js"},
                  {"name":"停用","api":"skip.js","type":101,"deprecated":true}]}
        """;

    private static ConfigDocument Read(string raw)
    {
        var doc = SourceConfigService.Parse(raw);
        SourceConfigService.NormalizeLinks(doc, new Uri(Final));
        foreach (var site in doc.Sites) site.RepositoryUrl = Origin;
        return doc;
    }

    private static byte[] Compress(byte[] data)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, true)) gzip.Write(data);
        return stream.ToArray();
    }

    private sealed class Source : HttpMessageHandler
    {
        public List<Uri> Visits { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Visits.Add(uri);
            if (uri.AbsoluteUri == Origin)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Final) } });
            if (uri.AbsoluteUri == Final)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request, Content = new ByteArrayContent(Compress(Encoding.UTF8.GetBytes(Configuration)))
                });
            throw new InvalidOperationException("The desktop must not fetch a video extension or its dependencies.");
        }
    }

    internal static async Task RunAsync(string directory, DatabaseService database, Action<bool, string> check)
    {
        var doc = Read(Configuration);
        check(doc.Sites.Count == 3 && doc.UzExtensions?.Count == 3 && doc.EntryCount == 4 &&
            doc.Sites[0].Api == "https://media.example.invalid/cms" &&
            doc.Sites[0].EffectiveJar == "https://media.example.invalid/catalog/another.jar",
            "Keyed extensions join the phone catalog after CMS sites, keeping named components and role counts separate");
        var legacy = doc.Sites[1];
        var modern = doc.Sites[2];
        check(legacy.RequiresPhoneVideo && modern.RequiresPhoneVideo && !legacy.IsSupported &&
            legacy.Ext.GetProperty("instanceHash").GetString()?.Length == 64 && !modern.Ext.TryGetProperty("instanceHash", out _) &&
            !JsonSerializer.Serialize(doc, JsonUtil.Options).Contains("videoInstance", StringComparison.Ordinal),
            "A legacy instance name never becomes script text or a desktop adapter");
        const string digest = "ae7807d0ee8b347cf385cd282f2370f18e8630cc348f08298c694d669ef6db4b";
        check(legacy.Key == "uz-1b5ae924d5df29b1ac922185" && LinkIdentity.Digest(legacy) == digest,
            "Android and Windows share the LGC1 video descriptor vector, including resolved default JAR");
        foreach (var change in new[] { ("1.0", "1.1"), ("videoInstance","anotherInstance"),
            ("https://video.example.invalid","https://new.example.invalid"), ("./video.js","./new.js") })
            check(LinkIdentity.Digest(Read(Configuration.Replace(change.Item1, change.Item2, StringComparison.Ordinal)).Sites[1]) != digest,
                "Changing a video descriptor field invalidates the previously advertised identity");
        check(LinkIdentity.Digest(legacy, Origin + "/other") != digest,
            "An identical script in another repository cannot borrow this site's identity");

        const string ordinary = """{"type":101,"api":"./movie.js"}""";
        const string denied = """{"type":101,"api":"https://media.example.invalid/catalog/movie.js","verify_link":"fixture-secret"}""";
        foreach (var raw in new[] { "[" + denied + "," + ordinary + "]", "[" + ordinary + "," + denied + "]",
            "{\"environment\":{\"key\":\"fixture-secret\"},\"data\":{\"sites\":[" + ordinary + "]}}",
            "{\"access_token\":\"fixture-secret\",\"list\":[" + ordinary + "]}",
            "[{\"type\":101,\"api\":\"./movie.js?lg_site%3Dfixture-secret\"}]" })
        {
            var blocked = Read(raw);
            check(blocked.Sites.Count == 0 && !JsonSerializer.Serialize(blocked, JsonUtil.Options).Contains("fixture-secret"),
                "Parent restrictions, conflicting duplicate declarations and secret placeholders fail closed");
        }
        var custom = Read("""
            [{"type":100,"api":"https://example.org:8443/list.js","webSite":"https://example.org:8090","instance":"origin"},
             {"type":101,"api":"https://example.org:0/list.js"},
             {"type":101,"api":"https://private.lan:8443/list.js"},
             {"type":101,"api":"https://127.0.0.1:9443/list.js"},
             {"type":101,"api":"https://example.org/list.js?access_token=hidden"}]
            """);
        check(custom.Sites is [{ RequiresPhoneVideo:true }] && custom.UzVideoExclusions?.Values.Sum() == 4 &&
            LinkCatalog.PublicUrl("https://example.org:8090/movie.mp4").Length == 0,
            "Only phone descriptors can carry a custom public port, without permitting direct desktop I/O");
        var invalid = Read("""
            [{"type":100,"api":"legacy.js","webSite":"https://public.example.invalid","instance":"x();"},
             {"type":100,"api":"another.js","instance":"x"},
             {"type":101,"api":"https://localhost/file"},
             {"type":101,"api":"https://u:p@public.example.invalid/file"},
             {"type":101,"api":"https://public.example.invalid/new.js","webSite":"http://127.0.0.1"},
             {"type":101,"api":"https://public.example.invalid/file.js#part"}]
            """);
        check(invalid.Sites.Count == 0, "An invalid home, private URL or executable legacy reference cannot advertise a video site");
        check(Read("""{"sites":[{"type":3,"api":"uz.video","key":"raw","jar":"./raw.jar"}]}""").Sites.Count == 0,
            "The reserved phone route cannot be forged as a TVBox site");
        check(Read("[{\"type\":3,\"api\":\"csp_Normal\",\"key\":\"" + Read(ordinary).Sites.Single().Key +
            "\"}," + ordinary + "]").Sites is [{ Api: "csp_Normal" }],
            "A real declared site keeps priority over a colliding generated key");

        using var fixture = new Source();
        using var http = new SourceHttpClient(fixture);
        using var source = new SourceConfigService(http, database);
        try
        {
            await source.ImportAsync(Origin);
            using var reopened = new SourceConfigService(http, database);
            var restored = (await reopened.GetImportsAsync()).Single(r => r.Url == Origin).Document!.Sites[1];
            check(LinkIdentity.Digest(restored) == digest && fixture.Visits.Select(x => x.AbsoluteUri).SequenceEqual([Origin, Final]),
                "Import and reload retain the original repository identity, with only the manifest redirect fetched");
            using var runtime = new SpiderRuntime(database);
            using var providers = new NativeVodProviderRouter([]);
            using var router = new VodClientRouter(new CmsClient(http), new SpiderVodClient(runtime, http), providers);
            check(!router.CanBrowse(restored) && !router.CanSearch(restored) &&
                router.CatalogNotice(restored)?.Reason == "android-link-unavailable",
                "A disconnected phone-only site explains authorization without advertising search");
            var rejected = 0;
            try { await router.GetHomeAsync(restored); }
            catch (SiteUnavailableException) { rejected++; }
            try { await router.ResolvePlayAsync(restored, "", "https://media.example.invalid/direct.mp4"); }
            catch (SiteUnavailableException) { rejected++; }
            check(rejected == 2 && fixture.Visits.Count == 2,
                "Neither a desktop adapter nor a direct URL is substituted for an absent phone session");
        }
        finally { await source.RemoveImportAsync(Origin); }

        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(ordinary)).ToArray();
        check(Read(SourceConfigService.DecodeConfig(Compress(utf16))).Sites.Count == 1 &&
            Read(SourceConfigService.DecodeConfig(Encoding.ASCII.GetBytes("base64://" + Convert.ToBase64String(utf16)))).Sites.Count == 1 &&
            Read(SourceConfigService.DecodeConfig(Encoding.ASCII.GetBytes("data:application/json;base64," + Convert.ToBase64String(utf16)))).Sites.Count == 1,
            "UTF-16 declarations work in GZip and explicit data envelopes without script evaluation");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        check(SubscriptionText.Decode(Encoding.GetEncoding("big5").GetBytes("頻道"), "Big5") == "頻道" &&
            SubscriptionText.Decode(Encoding.GetEncoding("GB18030").GetBytes("频道"), "GBK") == "频道",
            "Explicit legacy Chinese text encodings are kept distinct");
        var tooLarge = false;
        try { SubscriptionText.Unpack(Compress(new byte[1024]), 100); }
        catch (InvalidDataException) { tooLarge = true; }
        check(tooLarge, "Compressed lists cannot exceed their post-inflation byte limit");
        var service = new LiveService(http);
        var nested = Read("""
            {"epg":"./default.xml","lives":[{"name":"频道组","group-title":"体育","channels":[
             {"name":"甲","urls":["./one","./two"],"epg":"./own.xml"},
             {"name":"乙","url":"./three"}]}]}
            """);
        var channels = await service.LoadAsync(nested.Lives);
        check(channels.Count == 3 && channels.All(row => row.Group == "体育") &&
            channels[0].EpgUrl == "https://media.example.invalid/catalog/own.xml" &&
            channels[2].EpgUrl == "https://media.example.invalid/catalog/default.xml",
            "A nested channel's guide never leaks to its siblings and the document fallback uses the final location");
        var arrays = Read("""{"lives":{"name":"甲","url":[{"url":"./one","label":"主线"},"./two"]}}""");
        var routes = await service.LoadAsync(arrays.Lives);
        check(routes.Count == 2 && routes[0].LineName == "主线" && routes[1].Url == "https://media.example.invalid/catalog/two",
            "A live source with an explicit route array remains one inline channel");
        check(Read("""[{"name":"相机","url":"rtsp://camera.example.invalid/main"}]""").Lives.Count == 1 &&
            Read("""[{"name":"仓库","url":"https://repo.example.invalid/child"}]""").Urls.Count == 1,
            "Native media protocols identify channel arrays without reclassifying generic repositories");
        var file = Path.Combine(directory, "channels.m3u.gz");
        await File.WriteAllBytesAsync(file, Compress(Encoding.UTF8.GetBytes(
            "#EXTM3U\n#EXTINF:-1,示例\nhttps://media.example.invalid/live.m3u8")));
        await source.ImportLocalAsync(file, "压缩频道测试");
        var local = (await source.GetImportsAsync()).Single(r => r.Name == "压缩频道测试");
        try
        {
            check((await service.LoadAsync(local.Document.Lives)) is [{ Name: "示例", Url: "https://media.example.invalid/live.m3u8" }],
                "A local compressed M3U reaches the live service through managed storage");
        }
        finally { await source.RemoveImportAsync(local.Url); }
    }
}
