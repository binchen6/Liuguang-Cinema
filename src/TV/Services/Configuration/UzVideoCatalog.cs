using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Link;

namespace TV.Services.Configuration;

/// <summary>Match the phone's reviewed descriptor. No script request or desktop adapter is involved.</summary>
internal sealed partial class UzVideoCatalog
{
    internal const string Api = "uz.video";
    private sealed record Entry(int Type, string Address, string Name, string Home, string Version, string InstanceHash, bool Blocked);
    private readonly List<Entry> _entries = [];

    [GeneratedRegex(@"^[A-Za-z_$][A-Za-z0-9_$]{0,95}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    internal static bool Restricted(JsonObject row)
    {
        foreach (var pair in row)
        {
            var key = pair.Key.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
            if (key is not ("codeid" or "sid" or "verifylink" or "saltapp2backend" or "saltbackend2app" or
                "encrypted" or "env" or "environment" or "cookie" or "setcookie" or "token" or "accesstoken" or
                "refreshtoken" or "authorization" or "password" or "apikey")) continue;
            if (pair.Value is null || pair.Value is JsonValue value && value.ToString().Trim() is "") continue;
            if (key == "encrypted" && pair.Value.ToString().Trim().ToLowerInvariant() is "false" or "0") continue;
            if (key is "env" or "environment" && (pair.Value is JsonObject { Count: 0 } or JsonArray { Count: 0 } ||
                pair.Value is JsonValue text && text.ToString().Trim() is "[]" or "{}")) continue;
            return true;
        }
        return false;
    }

    internal static string Version(string raw) => raw.Length is > 0 and <= 48 &&
        raw.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? raw : "";

    internal void Add(JsonObject row, int type, string address, string name, string version, bool inherited)
    {
        static string Field(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";
        var home = Field(row["webSite"]);
        if (home.Length == 0) home = Field(row["website"]);
        var instance = Field(row["instance"]);
        var hash = type == 100 && Identifier().IsMatch(instance) && instance is not ("this" or "constructor" or
            "__proto__" or "prototype" or "eval" or "arguments" or "globalThis" or "window" or "document" or
            "self" or "undefined" or "null" or "true" or "false" or "super") ? LinkIdentity.Hash(instance) : "";
        _entries.Add(new(type, address, name, home, version, hash, inherited || Restricted(row)));
    }

    // Keep the first declaration, but a restricted duplicate always wins, including aliases of a relative URL.
    internal void Attach(ConfigDocument document, Uri parent)
    {
        var omissions = new Dictionary<string,int>(StringComparer.Ordinal);
        void Omit(string cause) => omissions[cause] = omissions.GetValueOrDefault(cause) + 1;
        var candidates = new List<(Entry Row, string Script)>();
        var seen = new HashSet<(int, string)>();
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in _entries)
        {
            if (!Uri.TryCreate(parent, row.Address, out var uri) || uri.Scheme is not ("http" or "https"))
            { Omit("address"); continue; }
            var script = uri.GetLeftPart(UriPartial.Query);
            if (row.Blocked) blocked.Add(script);
            if (!seen.Add((row.Type, uri.AbsoluteUri))) { Omit("duplicate"); continue; }
            if (uri.Fragment.Length != 0 || row.Address.Contains('#') || !PublicScript(script)) { Omit("script"); continue; }
            if (!ValidHome(row.Home) || row.Type == 100 && row.Home.Length == 0)
            {
                Omit(row.Home.Length == 0 ? "missing-home" : row.Home.Contains('?') ? "home-query" :
                    row.Home.Contains('#') ? "home-fragment" :
                    LinkCatalog.PublicDescriptor(row.Home).Length == 0 ? "home-address" : "home-content");
                continue;
            }
            if (row.Type == 100 && row.InstanceHash.Length == 0) { Omit("instance"); continue; }
            candidates.Add((row, script));
        }

        var keys = document.Sites.Select(site => site.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (row, script) in candidates)
        {
            if (document.Sites.Count >= 2048) { Omit("limit"); continue; }
            if (blocked.Contains(script)) { Omit("restricted"); continue; }
            var key = "uz-" + LinkIdentity.Hash((row.Type == 100 ? "100\n" : "101\n") + script)[..24];
            if (!keys.Add(key)) { Omit("collision"); continue; }
            var ext = new JsonObject { ["script"] = script, ["uzType"] = row.Type, ["webSite"] = row.Home, ["version"] = row.Version };
            if (row.Type == 100) ext["instanceHash"] = row.InstanceHash;
            document.Sites.Add(new SourceSite
            {
                Key = key, Api = Api, Type = 3, Name = row.Name.Length == 0 ? new Uri(script).Host : row.Name,
                Ext = JsonSerializer.SerializeToElement(ext), RepositorySpider = document.Spider ?? ""
            });
        }
        document.UzVideoExclusions = omissions.Count == 0 ? null : omissions.AsReadOnly();
    }

    internal static bool PublicScript(string script)
    {
        if (script.Length is 0 or > 4096 || LinkCatalog.PublicDescriptor(script).Length == 0 || script.Contains('#')) return false;
        var path = new Uri(script).PathAndQuery;
        if (!LinkSyncPolicy.Text(path, 4096)) return false;
        for (var round = 0; round < 3; round++)
        {
            foreach (var part in path.Split(['?', '&', ';', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = part.IndexOf('=');
                if (equals <= 0) continue;
                var key = part[..equals].Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
                if (key is "key" or "auth" or "sid" or "codeid" or "verifylink" or "saltapp2backend" or "saltbackend2app" or
                    "secret" or "signature" or "sign" or "lgsite" or "session" or "csrf" or "password" or "token") return false;
            }
            if (!path.Contains('%')) break;
            path = Uri.UnescapeDataString(path);
        }
        return true;
    }

    private static bool ValidHome(string home) => home.Length == 0 || home.Length <= 2048 &&
        !home.Contains('?') && PublicScript(home);
}
