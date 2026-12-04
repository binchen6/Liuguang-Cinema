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
            foreach (var rule in extensions.GetProperty("sites").EnumerateArray().Where(r => r.TryGetProperty("api", out var api) && api.GetString() == "csp_HBAppQiCAT"))
            {
                var site = new TV.Models.SourceSite { Key = rule.GetProperty("key").GetString()!, Api = "csp_HBAppQiCAT", Type = 3 };
                typeof(TV.Models.SourceSite).GetProperty("RepositoryUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(site, "http://hb.小虎斑.site:25252/仅供测试/");
                if (!packs.TryFindRule(site, false, out _, out var selected) || selected.Kind != (supportsExtensions ? "alias" : "info"))
                    throw new InvalidDataException("Extension activation does not match client capabilities");
                extensionChecks++;
            }
        }
    }
    count++;
}
await File.WriteAllTextAsync(Path.Combine(args[1], "pack-import-result.json"), JsonSerializer.Serialize(new { count, installed = packs.InstalledPacks.Count, supportsExtensions, extensionChecks, assembly = typeof(RepoPackService).Assembly.GetName().Version?.ToString() }));
Console.WriteLine($"PASS imported {count} ZIP packs; {packs.InstalledPacks.Count} enabled; extension runtime={supportsExtensions}; activation checks={extensionChecks}");
