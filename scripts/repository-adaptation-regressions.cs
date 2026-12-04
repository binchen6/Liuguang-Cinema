using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Configuration;
using TV.Services.Http;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

internal static class RepositoryAdaptationRegressions
{
    internal static async Task RunAsync(string directory, Action<bool, string> check)
    {
        check(TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), true, new Version(2, 1, 8)) &&
            !TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), false, new Version(2, 1, 8)) &&
            !TV.Services.Updates.AppUpdateService.ShouldOfferRelease(new Version(2, 1, 8), true, new Version(2, 1, 7)),
            "Beta can upgrade to the same numeric final version without reinstall or downgrade loops");
        using var handler = new AppFixture();
        using var http = new SourceHttpClient(handler);
        var database = new DatabaseService();
        using var config = new SourceConfigService(http, database);
        var zip = Path.Combine(directory, "local-repository.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "nested/config.json", """{"spider":"./jar/1.png;md5;abc","sites":[{"key":"local","name":"本地","type":3,"api":"./scripts/test.js","ext":"./ext/data.json"}],"lives":[{"name":"本地直播","url":"./live/list.m3u"}]}""");
            Write(archive, "nested/jar/1.png", "inert jar fixture");
            Write(archive, "nested/scripts/test.js", "var rule={title:'fixture'};");
            Write(archive, "nested/ext/data.json", "{\"fixture\":true}");
            Write(archive, "nested/live/list.m3u", "#EXTM3U\n#EXTINF:-1,fixture\nhttps://example.invalid/live.m3u8");
        }
        await config.ImportLocalAsync(zip, "本地测试");
        var site = config.Current!.Sites.Single();
        check(new Uri(site.Api).IsFile && File.Exists(new Uri(site.Api).LocalPath) && site.RepositorySpider.Contains(";md5;abc"), "Local ZIP imports nested config, relative JS, JAR checksum suffix and resources");
        check((await http.GetStringAsync(site.Ext.GetString()!)).Contains("fixture"), "Native HTTP pipeline reads imported local resources");
        var active = config.ActiveRepositoryId;
        await config.LoadAsync(force: true);
        check(config.ActiveRepositoryId == active && config.Current.Sites.Single().RepositoryFingerprint.Length == 64, "Local repositories refresh without network and retain identity and fingerprint");
        using (var reopened = new SourceConfigService(http, database))
        {
            var repositories = await reopened.GetRepositoriesAsync();
            check(repositories.Any(r => r.Id == active), "Imported local repository survives service restart");
        }
        var evil = Path.Combine(directory, "local-traversal.zip");
        using (var archive = ZipFile.Open(evil, ZipArchiveMode.Create)) Write(archive, "../escape.json", "{}");
        check(await ThrowsAsync<InvalidDataException>(() => config.ImportLocalAsync(evil)) && config.ActiveRepositoryId == active,
            "Rejected local ZIP traversal preserves the previous active repository");
        check(await ThrowsAsync<InvalidDataException>(() => http.GetStringAsync(new Uri(Path.Combine(directory, "outside.json")).AbsoluteUri)),
            "Local resource pipeline rejects files outside imported roots");
        var outside = Path.Combine(directory, "outside.json");
        await File.WriteAllTextAsync(outside, "{}");
        check(await ThrowsAsync<ArgumentException>(() => config.ImportAsync(new Uri(outside).AbsoluteUri)), "Online import cannot grant local file access");
        var nestedLive = SourceConfigService.Parse("""{"lives":[[],[{"name":"inline","channels":[{"name":"demo","url":"https://example.invalid/live.m3u8"}]}]]}""");
        check((await new TV.Services.Live.LiveService(http).LoadAsync(nestedLive.Lives)).Single().Name == "demo", "Nested TVBox live configuration preserves inline channels");
        var appended = new byte[] { 0xFF, 0xD8, 0x00, 0xFF, 0xD9 }.Concat(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sites\":[]}")))).ToArray();
        check(SourceConfigService.DecodeConfig(appended).Contains("sites"), "JPEG EOI-appended Base64 configuration decodes natively");
        check(UniversalAutoHtmlVodProvider.Supports(new SourceSite { Type = 3, Api = "csp_Duopan", Ext = JsonSerializer.SerializeToElement(new { site_urls = new[] { "https://example.invalid/" } }) }),
            "Generic address discovery recognizes Android site_urls arrays");
        var firstFingerprint = RepoPackService.ComputeRepositoryFingerprint(config.Current);
        check(RepoPackService.MatchManifestEntries(new RepoPackManifest { Packs = [new() { Id = "a", RepositoryFingerprints = [firstFingerprint] }, new() { Id = "b", RepositoryFingerprints = [firstFingerprint] }] }, config.ActiveUrl, config.Current).Count == 2,
            "Local repository fingerprints match every applicable package");
        await config.ImportAsync("https://original.example.invalid/repository", "测试镜像仓库");
        var warehouseIdentity = config.Current!.Sites[0].RepositoryFingerprint;
        var warehouseSignature = RepoPackService.ComputeRepositorySignature(config.Current);
        await config.SetBackupUrlAsync(config.ActiveUrl, "https://brand-new-mirror.example.invalid/repository");
        handler.PrimaryUnavailable = true;
        await config.LoadAsync(force: true);
        check(config.Current!.Sites.Count == 4 && config.Current.Sites.All(s => s.RepositoryFingerprint == warehouseIdentity) && config.LastRefreshNotice is not null,
            "A changing backup URL and updated site list retain the original warehouse adaptation identity");
        using (var restartedMirror = new SourceConfigService(http, database))
        {
            var warehouses = await restartedMirror.GetRepositoriesAsync();
            check(warehouses.Single(r => r.Name == "测试镜像仓库").Document.Sites[0].RepositoryFingerprint == warehouseIdentity,
                "Warehouse adaptation identity persists across restart after backup refresh");
        }
        check(RepoPackService.MatchManifestEntries(new RepoPackManifest { Packs = [new() { Id = "warehouse", RepositorySignature = warehouseSignature.ToList() }] },
            "https://another-new-domain.example.invalid/anything", config.Current).Count == 1,
            "Content signatures recognize the same warehouse at a previously unknown URL despite small catalog changes");
        check(!RepoPackService.MatchesRepositorySignature(warehouseSignature.ToArray(), new[] { "unrelated\tcsp_AppQi", "other\tcsp_AppGet", "third\tcsp_Douban" }),
            "Shared generic protocols alone do not identify an unrelated warehouse");
        var fallback = new RepoPackSiteRule { Key = "test", Api = "csp_AppQi", Kind = "info", Message = "旧版" };
        var extended = new RepoPackSiteRule { Key = "test", Api = "csp_AppQi", Kind = "alias", AliasApi = "csp_AppQi", Requires = ["android-app-v1"] };
        var definition = new RepoPackDefinition { Sites = [fallback], Extensions = new() { Sites = [extended] } };
        check(RepoPackService.EffectiveRules(definition).Single() == extended, "Supported extension replaces exactly its legacy fallback");
        extended.Requires = ["future-unsupported-capability"];
        check(RepoPackService.EffectiveRules(definition).Single() == fallback, "Unknown extension capability keeps its legacy fallback");
        extended.Requires = ["android-app-v1"]; definition.Extensions.SchemaVersion = 999;
        check(RepoPackService.EffectiveRules(definition).Single() == fallback, "Unknown extension schema keeps legacy rules");
        using var legacyJson = JsonDocument.Parse(JsonSerializer.Serialize(definition));
        check(legacyJson.RootElement.GetProperty("sites")[0].GetProperty("kind").GetString() == "info", "Serialized package keeps a legacy-readable sites array");

        var provider = new AndroidAppVodProvider(http);
        foreach (var api in new[] { "csp_AppGet", "csp_AppQi" })
        {
            var app = new SourceSite { Key = "test", Name = "测试", Type = 3, Api = api,
                Ext = JsonSerializer.SerializeToElement(new { url = "https://app.example.invalid", dataKey = AppFixture.Key, dataIv = AppFixture.Key, init = "initV122" }) };
            check(provider.CanHandle(app), api + " recognizes object ext crypto parameters");
            var home = await provider.GetHomeAsync(app);
            check(home.Categories.Count == 1 && home.List.Single().Id == "v1", api + " decrypts category and recommendation data");
            check((await provider.SearchAsync(app, "汉字 & ?", 2)).List.Single().Name == "测试片", api + " sends JSON search and decrypts results");
            var detail = await provider.GetDetailAsync(app, "v1");
            check(detail.PlayFrom == "主线" && detail.PlayUrl.Contains("lgapp:"), api + " preserves encrypted-protocol episodes and line names");
            var episode = detail.PlayUrl.Split('$', 2)[1];
            check((await provider.ResolvePlayAsync(app, "主线", episode, CancellationToken.None)).Url == "https://media.example.invalid/test.m3u8", api + " resolves a returned episode to playable media");
        }
        check(await ThrowsAsync<InvalidDataException>(() => Task.FromResult(AndroidAppVodProvider.Decrypt("invalid", AppFixture.Key, AppFixture.Key))), "AES decoder rejects malformed ciphertext");
        var jsonText = "{\"list\":[{\"vod_id\":\"v1\"}]}";
        check(RepoPackProtocolProvider.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(jsonText)), "base64", "", "", "") == jsonText,
            "Declarative protocol decodes Base64 JSON");
        check(RepoPackProtocolProvider.Decode("{\"outer\":{\"list\":[]}}", "json-path", "", "", "outer") == "{\"list\":[]}",
            "Declarative JSON path unwraps nested responses");
        using var dns = new DnsResolverService(database);
        using var cloud = new CloudDriveService(database, dns);
        var bili = new BilibiliVodProvider(http, cloud);
        var js = new JsSpiderClient(http);
        using var packs = new RepoPackService(http, dns, Path.Combine(directory, "extension-packs"));
        var protocolZip = Path.Combine(directory, "protocol-pack.zip");
        using (var archive = ZipFile.Open(protocolZip, ZipArchiveMode.Create)) Write(archive, "pack.json", """
            {"id":"protocol-test","name":"声明式测试","version":"1.0.0","sites":[{"key":"protocol","api":"csp_ProtocolFixture","kind":"info","message":"升级客户端以启用协议"}],
             "extensions":{"schemaVersion":1,"sites":[{"key":"protocol","api":"csp_ProtocolFixture","kind":"protocol","requires":["http-json-v1"],"protocol":{"requests":{"home":{"url":"https://app.example.invalid/recipe","mapping":{"list":"payload.list","class":"payload.class"}}},"decode":[{"kind":"json-path","path":"data"},{"kind":"aes-cbc","key":"{ext.key}","iv":"{ext.key}"}]}}]}}
            """);
        await packs.ImportPackAsync(protocolZip);
        var packedProvider = new RepoPackVodProvider(packs, NativeVodProviderRouter.CreateDefault(http, cloud, bili), bili, js, new CmsClient(http), http);
        var protocolHome = await packedProvider.GetHomeAsync(new SourceSite { Key = "protocol", Api = "csp_ProtocolFixture", Type = 3, Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key }) });
        check(protocolHome.List.Single().Id == "recipe", "Imported declarative pack performs real HTTP, AES, mapping and media-model dispatch");
        var duplicateSite = new SourceSite { Key = "original-key", Api = "csp_Overlap", Type = 3, RepositoryUrl = "https://warehouse-a.example.invalid/", Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://same-site.example.invalid/" }) };
        var duplicateIdentity = RepoPackService.ComputeSiteIdentity(duplicateSite);
        async Task InstallDuplicate(string id, string kind, string verification, bool shared, int priority)
        {
            var fallbackRule = new RepoPackSiteRule { Key = shared ? "different-display-key" : duplicateSite.Key, Api = duplicateSite.Api, Kind = "info", Message = "fallback" };
            var duplicate = new RepoPackDefinition { Id = id, Name = id, Version = "1.0.0", RestrictToRepository = true, MatchHosts = [shared ? "warehouse-b.example.invalid" : "warehouse-a.example.invalid"], Sites = [fallbackRule] };
            if (kind != "info") duplicate.Extensions = new() { Sites = [new RepoPackSiteRule
            {
                Key = fallbackRule.Key, Api = duplicateSite.Api, Kind = "protocol", Verification = verification, Priority = priority,
                Requires = ["http-json-v1", "rule-reuse-v1"], ReuseIdentities = [duplicateIdentity], Features = ["home", "search", "detail", "play"],
                Protocol = JsonSerializer.SerializeToElement(new { requests = new { home = new { url = "https://app.example.invalid/recipe", mapping = new Dictionary<string, string> { ["list"] = "payload.list", ["class"] = "payload.class" } } },
                    decode = new[] { new { kind = "json-path", path = "data", key = "", iv = "" }, new { kind = "aes-cbc", path = "", key = "{ext.key}", iv = "{ext.key}" } } })
            }] };
            var path = Path.Combine(directory, id + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create)) Write(archive, "pack.json", JsonSerializer.Serialize(duplicate));
            await packs.ImportPackAsync(path);
        }
        await InstallDuplicate("duplicate-a", "info", "unverified", false, 0);
        await InstallDuplicate("duplicate-b", "protocol", "catalog", true, 0);
        await InstallDuplicate("duplicate-c", "protocol", "unverified", true, 1000);
        check(packs.TryFindRule(duplicateSite, false, out var bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-b",
            "Duplicate adaptation reuses the better verified implementation across warehouse packs before import order or priority");
        check((await packedProvider.GetHomeAsync(duplicateSite)).List.Single().Id == "recipe", "Cross-pack reuse executes the selected pack with the current site's configuration");
        duplicateSite.Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://different-site.example.invalid/" });
        check(packs.TryFindRule(duplicateSite, false, out bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-a", "Different ext parameters cannot reuse an unrelated site's adapter");
        duplicateSite.Ext = JsonSerializer.SerializeToElement(new { key = AppFixture.Key, url = "https://same-site.example.invalid/" });
        await packs.RemovePackAsync("duplicate-b");
        check(packs.TryFindRule(duplicateSite, false, out bestDuplicate, out _) && bestDuplicate.Definition.Id == "duplicate-c", "Removing the preferred pack restores the next usable duplicate without an info card taking precedence");
        var references = Environment.GetEnvironmentVariable("TV_REPO_REFERENCE_ROOT");
        if (!string.IsNullOrEmpty(references))
        {
            var inventory = new List<object>();
            var native = NativeVodProviderRouter.CreateDefault(http, cloud, bili);
            foreach (var folder in Directory.GetDirectories(references))
            {
                var file = Path.Combine(folder, "本地包.zip"); if (!File.Exists(file)) continue;
                await config.ImportLocalAsync(file, Path.GetFileName(folder));
                var doc = config.Current!;
                check(doc.Sites.Count > 0 && doc.Sites.All(s => s.RepositoryFingerprint.Length == 64) && File.Exists(new Uri(doc.Spider!.Split(';')[0]).LocalPath),
                    "Reference local package imports with its JAR and fingerprint: " + Path.GetFileName(folder));
                var auto = await packs.AutoInstallForRepositoryAsync(config.ActiveUrl, doc);
                var slug = Path.GetFileName(folder) switch { "肥猫" => "feimao", "摸鱼" => "moyu", "潇洒" => "xiaosa", "小虎斑" => "xiaohuban", _ => "unknown" };
                check(auto.Matched && packs.TryGetInstalled(slug + "-desktop", out _), "Bundled catalog matches local repository and installs its verified offline adaptation: " + Path.GetFileName(folder));
                foreach (var s in doc.Sites)
                    inventory.Add(new { repository = Path.GetFileName(folder), s.Key, s.Api, native = native.TryGet(s, out var p) ? p.GetType().Name : null,
                        genericHtml = UniversalAutoHtmlVodProvider.Supports(s), js = JsSpiderClient.Supports(s), python = PySpiderClient.Supports(s), fingerprint = s.RepositoryFingerprint });
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "repository-inventory.json"), JsonSerializer.Serialize(inventory, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static void Write(ZipArchive archive, string name, string text) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write(text); }
    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); return false; } catch (T) { return true; } }
    private sealed class AppFixture : HttpMessageHandler
    {
        internal bool PrimaryUnavailable { get; set; }
        internal const string Key = "0123456789abcdef";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/repository")
            {
                if (request.RequestUri.Host == "original.example.invalid" && PrimaryUnavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var sites = new List<object> { new { key = "mirror-a", type = 3, api = "csp_TestA" }, new { key = "mirror-b", type = 3, api = "csp_TestB" }, new { key = "mirror-c", type = 3, api = "csp_TestC" } };
                if (request.RequestUri.Host != "original.example.invalid") sites.Add(new { key = "mirror-d", type = 3, api = "csp_TestD" });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { sites }), Encoding.UTF8, "application/json") };
            }
            if (request.Content is not null)
            {
                var text = await request.Content.ReadAsStringAsync(token);
                if (path.Contains("vodDetail") && !text.Contains("vod_id=v1", StringComparison.Ordinal)) throw new InvalidDataException("Expected a form-encoded vod_id");
                if (request.Content.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded") throw new InvalidDataException("Expected form content type");
                if (path.Contains("vodParse"))
                {
                    var fields = text.Split('&').Select(part => part.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
                    if (fields["parse_api"] != "fixture-parser" || AndroidAppVodProvider.Decrypt(fields["url"], Key, Key) != "opaque-id" ||
                        AndroidAppVodProvider.Decrypt(request.Headers.GetValues("app-api-verify-sign").Single(), Key, Key) != request.Headers.GetValues("app-api-verify-time").Single())
                        throw new InvalidDataException("Expected AES URL and timestamp signature");
                }
            }
            var plain = path.Contains("recipe") ? """{"payload":{"class":[],"list":[{"vod_id":"recipe","vod_name":"Recipe"}]}}""" :
                path.Contains("vodParse") ? JsonSerializer.Serialize(new { json = "{\"url\":\"https://media.example.invalid/test.m3u8\"}" }) :
                path.Contains("vodDetail") ? """{"vod":{"vod_id":"v1","vod_name":"测试片"},"vod_play_list":[{"player_info":{"show":"主线","parse":"fixture-parser"},"urls":[{"name":"第一集","url":"opaque-id"}]}]}""" :
                """{"type_list":[{"type_id":"1","type_name":"电影"}],"recommend_list":[{"vod_id":"v1","vod_name":"测试片"}],"search_list":[{"vod_id":"v1","vod_name":"测试片"}]}""";
            using var aes = Aes.Create(); aes.Key = Encoding.UTF8.GetBytes(Key); aes.IV = aes.Key;
            var cipher = Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(plain), aes.IV));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { data = cipher }), Encoding.UTF8, "application/json") };
        }
    }
}
