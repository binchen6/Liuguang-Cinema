using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TV.Services.Http;
using TV.Services.Packs;
using TV.Services.Persistence;

Environment.SetEnvironmentVariable("TV_DATA_ROOT", Path.Combine(args[1], "profile"));
Directory.CreateDirectory(args[1]);
using var database = new DatabaseService();
using var dns = new DnsResolverService(database);
using var http = new SourceHttpClient(dns);
using var packs = new RepoPackService(http, dns);
var count = 0;
var extensionChecks = 0;
var supportsExtensions = typeof(RepoPackDefinition).GetProperty("Extensions") is not null;
foreach (var zip in Directory.GetFiles(args[0], "*.zip").Order(StringComparer.Ordinal))
{
    var definition = await packs.ImportPackAsync(zip);
    if (definition.Sites.Count == 0) throw new InvalidDataException(zip + " contains no legacy-readable rules");
    if (definition.Sites.Any(r => r.Kind == "protocol")) throw new InvalidDataException("New protocol leaked into legacy rules");
    using (var archive = ZipFile.OpenRead(zip))
    using (var stream = archive.GetEntry("pack.json")!.Open())
    using (var document = JsonDocument.Parse(stream))
    {
        var root = document.RootElement;
        if (root.TryGetProperty("extensions", out var extensions))
        {
            foreach (var rule in extensions.GetProperty("sites").EnumerateArray().Where(r => r.TryGetProperty("api", out var api) &&
                         api.GetString() is "csp_HBAppQiCAT" or "csp_HBgetappCAT" or "csp_BiliAmns" or "csp_DoubanAmns" or "csp_WoggAmns"))
            {
                var site = new TV.Models.SourceSite { Key = rule.GetProperty("key").GetString()!, Api = rule.GetProperty("api").GetString()!, Type = 3 };
                var origin = root.GetProperty("matchRepositoryUrls")[0].GetString()!;
                typeof(TV.Models.SourceSite).GetProperty("RepositoryUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(site, origin);
                if (!packs.TryFindRule(site, false, out _, out var selected) || selected.Kind != (supportsExtensions ? "alias" : "info"))
                    throw new InvalidDataException("Extension activation does not match client capabilities");
                extensionChecks++;
            }
        }
    }
    count++;
}
var fantaitangAddressChecks = 0;
if (packs.TryGetInstalled("fantaitang", out var fantaitang))
{
    var first = fantaitang.Definition.Sites[0];
    foreach (var address in new[] { "http://www.饭太硬.cc/tv", "http://www.饭太硬.net/tv" })
    {
        var site = new TV.Models.SourceSite { Key = first.Key ?? "", Api = first.Api ?? "", Type = 3 };
        typeof(TV.Models.SourceSite).GetProperty("RepositoryUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(site, address);
        if (!packs.TryFindRule(site, false, out var selected, out _) || selected.Definition.Id != "fantaitang")
            throw new InvalidDataException("Fantaitang primary and backup addresses must select the existing pack identity");
        fantaitangAddressChecks++;
    }
}
await File.WriteAllTextAsync(Path.Combine(args[1], "pack-import-result.json"), JsonSerializer.Serialize(new { count, installed = packs.InstalledPacks.Count, supportsExtensions, extensionChecks, fantaitangAddressChecks, assembly = typeof(RepoPackService).Assembly.GetName().Version?.ToString() }));
Console.WriteLine($"PASS imported {count} ZIP packs; {packs.InstalledPacks.Count} enabled; extension runtime={supportsExtensions}; activation checks={extensionChecks}; Fantaitang addresses={fantaitangAddressChecks}");
