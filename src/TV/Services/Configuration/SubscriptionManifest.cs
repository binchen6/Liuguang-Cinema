using System.Text.Json;
using System.Text.Json.Nodes;
using TV.Models;

namespace TV.Services.Configuration;

/// <summary>Normalize data subscriptions only. UZ modules are descriptions, never executable TVBox sites.</summary>
internal static class SubscriptionManifest
{
    private static readonly string[] Collections = ["storeHouse", "storehouse", "warehouses", "仓库", "urls", "sources"];

    // Accept a bounded run of server diagnostics before a JSON document. Do not
    // extract URLs or objects from an HTML page, script, or login challenge.
    internal static string Payload(string value)
    {
        var text = value.AsSpan().TrimStart();
        if (!text.StartsWith("<br", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("<b>", StringComparison.OrdinalIgnoreCase))
            return value;
        var warning = false;
        var start = 0;
        for (var n = 0; n < 40 && start < Math.Min(8192, text.Length); n++)
        {
            var part = text[start..Math.Min(text.Length, 8192)];
            var index = part.IndexOf('\n');
            var line = (index < 0 ? part : part[..index]).Trim();
            if (line is ['{' or '[', ..])
            {
                var body = text[start..].Trim();
                return warning && body[^1] is '}' or ']' ? body.ToString() : value;
            }
            if (line.StartsWith("<b>Warning</b>:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("<b>Notice</b>:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("<b>Deprecated</b>:", StringComparison.OrdinalIgnoreCase)) warning = true;
            else if (!line.IsEmpty && !line.Equals("<br />", StringComparison.OrdinalIgnoreCase) &&
                     !line.Equals("<br>", StringComparison.OrdinalIgnoreCase)) return value;
            if (index < 0) break;
            start += index + 1;
        }
        return value;
    }

    internal static ConfigDocument Parse(string cleaned)
    {
        // Simple live-only objects can use their original converters without a second DOM.
        var text = cleaned.AsSpan().TrimStart();
        if (text.StartsWith("{") && !Collections.Any(k => cleaned.Contains("\"" + k + "\"",StringComparison.Ordinal)) &&
            !cleaned.Contains("\"data\"", StringComparison.Ordinal) && !cleaned.Contains("\"list\"", StringComparison.Ordinal) &&
            !cleaned.Contains("\"api\"",StringComparison.Ordinal) && !cleaned.Contains("\"spider\"",StringComparison.Ordinal) &&
            !cleaned.Contains("\"epg\"",StringComparison.Ordinal) && !cleaned.Contains("\"code\"",StringComparison.Ordinal) &&
            !cleaned.Contains("\"x-tvg-url\"",StringComparison.Ordinal) && !cleaned.Contains("\"url-tvg\"",StringComparison.Ordinal))
            return JsonSerializer.Deserialize<ConfigDocument>(cleaned,JsonUtil.Options) ?? throw new JsonException();
        var root = JsonNode.Parse(cleaned);
        if (root is not JsonObject && root is not JsonArray) throw new JsonException();
        var doc = root as JsonObject ?? new JsonObject();
        var restricted = UzVideoCatalog.Restricted(doc);
        var guide = First(doc, "epg", "x-tvg-url", "url-tvg");
        if (int.TryParse(Read(doc["code"]), out var code) && code < 0) throw new InvalidDataException("仓库拒绝了当前请求，请检查授权或地址。");
        if (doc["data"] is JsonObject nested && !HasEntries(doc) && string.IsNullOrEmpty(Read(doc["msg"])) &&
            !doc.ContainsKey("api"))
        {
            doc = nested;
            restricted |= UzVideoCatalog.Restricted(doc);
            if (int.TryParse(Read(doc["code"]), out code) && code < 0) throw new InvalidDataException("仓库拒绝了当前请求，请检查授权或地址。");
            if (First(doc, "epg", "x-tvg-url", "url-tvg") is { Length: > 0 } epg) guide = epg;
        }
        JsonArray? rows = root as JsonArray;
        if (!HasEntries(doc) && string.IsNullOrEmpty(Read(doc["msg"])))
        {
            rows ??= doc["data"] as JsonArray ?? doc["list"] as JsonArray;
            if (rows == null && doc.ContainsKey("type") && doc.ContainsKey("api")) rows = [doc.DeepClone()];
            if (rows != null) doc = [];
        }
        if (doc["sites"] is JsonArray sites && IsUz(sites)) rows = sites;
        var videos = new UzVideoCatalog();
        if (rows != null) NormalizeArray(doc,rows,videos,restricted);
        NormalizeSpiders(doc);
        if (Collections.Any(doc.ContainsKey))
        {
            var warehouses = new JsonArray();
            var urls = new JsonArray();
            foreach (var key in Collections)
            {
                if (doc[key] is not JsonArray entries) continue;
                var warehouse = key is not ("urls" or "sources");
                foreach (var entry in entries.Take(120))
                {
                    var obj = entry as JsonObject;
                    var address = obj is null ? Read(entry) : First(obj,"url","sourceUrl","地址");
                    if (!Address(address) && !address.StartsWith("file:",StringComparison.OrdinalIgnoreCase) && !address.StartsWith("clan:",StringComparison.OrdinalIgnoreCase)) continue;
                    var label = obj is null ? "" : First(obj,"name","sourceName","名称");
                    if (warehouse) warehouses.Add(new JsonObject { ["sourceName"] = label, ["sourceUrl"] = address });
                    else urls.Add(new JsonObject { ["name"] = label, ["url"] = address });
                }
                doc.Remove(key);
            }
            doc["storeHouse"] = warehouses;
            doc["urls"] = urls;
        }
        var result = doc.Deserialize<ConfigDocument>(JsonUtil.Options) ?? throw new JsonException();
        if (guide.Length > 0 && result.Lives != null)
            foreach (var live in result.Lives)
                if (string.IsNullOrWhiteSpace(live.Epg)) live.Epg = guide;
        result.PendingVideos = videos;
        return result;
    }

    // Resolve named components just as CatalogCodec does. Aliases never bypass adapter trust checks.
    private static void NormalizeSpiders(JsonObject doc)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doc["spider"] is JsonArray components)
        {
            foreach (var row in components.OfType<JsonObject>().Take(128))
            {
                var key = First(row, "n", "name");
                var address = First(row, "v", "url");
                if (key.Length is > 0 and <= 256 && address.Length is > 0 and <= 4096 && !address.Any(char.IsControl))
                    names.TryAdd(key, address);
            }
            doc["spider"] = names.GetValueOrDefault("default") ?? names.Values.FirstOrDefault() ?? "";
        }
        if (doc["sites"] is not JsonArray sites) return;
        foreach (var row in sites.OfType<JsonObject>())
        {
            var hint = First(row, "jar", "spider");
            if (hint.Length > 0) row["jar"] = names.GetValueOrDefault(hint, hint);
            if (!row.ContainsKey("type") && Read(row["api"]).StartsWith("csp_",StringComparison.Ordinal)) row["type"] = 3;
        }
    }

    private static bool HasEntries(JsonObject doc) =>
        doc.ContainsKey("sites") || doc.ContainsKey("lives") || Collections.Any(doc.ContainsKey);
    private static string First(JsonObject obj, params string[] keys) =>
        keys.Select(key => Read(obj[key])).FirstOrDefault(s => s.Length != 0) ?? "";
    private static string Read(JsonNode? value) => value is JsonValue v ? v.ToString().Trim() : "";
    private static int Type(JsonObject entry) => int.TryParse(Read(entry["type"]),out var type) ? type : -1;
    private static bool IsUz(JsonArray entries) => entries.OfType<JsonObject>().Any(entry =>
        entry.ContainsKey("api") && (Type(entry) is 100 or 101 or 200 or 300 or 400 ||
        !entry.ContainsKey("key") && (Type(entry) == 10 || entry.ContainsKey("codeID"))));
    private static bool Address(string address) => address.Length is > 0 and <= 4096 &&
        !address.Any(c => char.IsControl(c) || c == '\\') &&
        (!Uri.TryCreate(address,UriKind.Absolute,out var uri) ||
         uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 || address.StartsWith('/'));

    // Both subscriptions and channel lists use arrays of {name,url}. A generic
    // subscription must not fetch individual media URLs as child repositories.
    private static bool IsChannelList(JsonArray rows)
    {
        var found = false;
        foreach (var value in rows)
        {
            if (value is not JsonObject row || row.ContainsKey("api") || row.ContainsKey("sites") || row.ContainsKey("sourceUrl")) return false;
            var link = Read(row["url"]);
            if (row.ContainsKey("channels") || row.ContainsKey("playurl") || row.ContainsKey("play_url") ||
                row.ContainsKey("tvg-id") || row.ContainsKey("group-title") || row.ContainsKey("name") && row.ContainsKey("urls") ||
                Path.GetExtension(link.Split(['?', '#'],2)[0]).ToLowerInvariant() is ".m3u8" or ".flv" or ".ts" or ".mpd" or ".mp4" or ".aac" ||
                Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is not ("http" or "https") &&
                Playback.PlaybackResolver.IsRemoteMediaAddress(link))
                found = true;
        }
        return found;
    }

    private static void NormalizeArray(JsonObject doc, JsonArray rows, UzVideoCatalog videos, bool inherited)
    {
        if (IsChannelList(rows))
        {
            doc["lives"] = new JsonArray(new JsonObject { ["name"] = "直播", ["channels"] = rows.DeepClone() });
            return;
        }
        if (rows.Count > 4096) throw new InvalidDataException("订阅条目过多，请分批导入。");
        var uz = IsUz(rows);
        var sites = new JsonArray();
        var urls = doc["urls"] as JsonArray ?? new JsonArray();
        var lives = doc["lives"] as JsonArray ?? new JsonArray();
        var modules = new JsonArray();
        var seen = new HashSet<(int,string)>();
        foreach (var item in rows)
        {
            if (item is not JsonObject row || !row.ContainsKey("api"))
            {
                if (item is JsonObject || item?.GetValueKind() == JsonValueKind.String) urls.Add(item.DeepClone());
                continue;
            }
            var kind = Type(row);
            if (!uz || row.ContainsKey("key") && kind is not (100 or 101 or 200 or 300 or 400) || kind is >= 1 and <= 4)
            {
                sites.Add(row.DeepClone());
                continue;
            }
            var address = Read(row["api"]);
            if (kind is not (0 or 10 or 100 or 101 or 200 or 300 or 400) ||
                Read(row["deprecated"]).ToLowerInvariant() is "1" or "true" || !Address(address)) continue;
            var name = Read(row["name"]);
            name = name[..Math.Min(160,name.Length)];
            var version = UzVideoCatalog.Version(Read(row["version"]));
            if (kind is 100 or 101) videos.Add(row, kind, address, name, version, inherited);
            if (!seen.Add((kind,address))) continue;
            if (kind == 0)
            {
                var xml = address.Split('?',2)[0].EndsWith(".xml",StringComparison.OrdinalIgnoreCase) ||
                    address.Contains("at=xml",StringComparison.OrdinalIgnoreCase);
                sites.Add(new JsonObject { ["name"] = name, ["api"] = address, ["type"] = xml ? 0 : 1 });
            }
            else if (kind == 10)
                lives.Add(new JsonObject { ["name"] = name, ["url"] = address });
            else
            {
                modules.Add(new JsonObject { ["name"] = name, ["api"] = address, ["type"] = kind,
                    ["version"] = version });
            }
        }
        doc["sites"] = sites;
        if (lives.Count > 0 && lives.Parent is null) doc["lives"] = lives;
        if (urls.Count > 0 && urls.Parent is null) doc["urls"] = urls;
        if (modules.Count > 0) doc["uzExtensions"] = modules;
    }
}
