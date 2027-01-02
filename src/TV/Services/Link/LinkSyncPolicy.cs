using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Services.Http;
using System.Globalization;
using System.Text.Json.Nodes;
using TV.Models;

namespace TV.Services.Link;

[Flags]
internal enum LinkScope { None = 0, Repositories = 1, History = 2, Favorites = 4, Preferences = 8, All = 15 }

// The two bits always refer to the same endpoints, regardless of who sends a frame.
[Flags]
internal enum SyncDirection { None = 0, PhoneToComputer = 1, ComputerToPhone = 2, Both = 3 }

internal readonly record struct LinkSyncGrant(LinkScope Scopes, SyncDirection Direction, bool Legacy, bool Progress = false)
{
    internal bool Enabled => Scopes != LinkScope.None && Direction != SyncDirection.None;
    internal bool History => Enabled && Scopes.HasFlag(LinkScope.History);
    internal bool Send => Enabled && (Direction & SyncDirection.ComputerToPhone) != 0;
    internal bool Receive => Enabled && (Direction & SyncDirection.PhoneToComputer) != 0;

    internal static string Label(SyncDirection direction) => direction switch
    {
        SyncDirection.PhoneToComputer => "手机 → 电脑",
        SyncDirection.ComputerToPhone => "电脑 → 手机",
        SyncDirection.Both => "双向同步",
        _ => "同步已暂停"
    };

    internal static LinkSyncGrant Negotiate(LinkScope scopes, SyncDirection local, JsonElement auth)
    {
        var legacy = !auth.TryGetProperty("syncDirection", out var field);
        // The old protocol implicitly transfers in both directions. Never offer it a
        // one-way selection, even if that peer happens to honor skipReplyRows.
        var remote = legacy ? (local == SyncDirection.Both ? SyncDirection.Both : SyncDirection.None)
            : ReadDirection(field);
        var agreed = Enum.IsDefined(local) ? local & remote : SyncDirection.None;
        var mask = agreed != SyncDirection.None && auth.TryGetProperty("scopes", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var bits) && bits >= 0
            ? scopes & (LinkScope)bits & LinkScope.All : LinkScope.None;
        var progress = !legacy && mask.HasFlag(LinkScope.History) &&
            auth.TryGetProperty("progressSync", out var fieldProgress) && fieldProgress.ValueKind == JsonValueKind.True;
        return new(mask, agreed, legacy, progress);
    }

    private static SyncDirection ReadDirection(JsonElement field) =>
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var value) && value is >= 1 and <= 3
            ? (SyncDirection)value : SyncDirection.None;

    internal void CheckReply(JsonElement frame, bool requested, bool progress = false)
    {
        var hasDirection = frame.TryGetProperty("syncDirection", out var field);
        var hasProgress = frame.TryGetProperty("progress", out var marker);
        if (!Enabled || hasProgress != progress ||
            progress && (!Progress || !History || Legacy || marker.ValueKind != JsonValueKind.True) ||
            frame.GetProperty("scopes").GetInt32() != (int)(progress ? LinkScope.History : Scopes) ||
            (hasDirection ? Legacy || ReadDirection(field) != Direction : !Legacy))
            throw new InvalidDataException("同步范围或方向已变化。");
        if (progress)
        {
            var clock = frame.GetProperty("clock").GetInt64();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var rows = frame.GetProperty("rows");
            if (clock < now - LinkSyncPolicy.ClockWindowMs || clock > now + LinkSyncPolicy.ClockWindowMs ||
                rows.GetArrayLength() > LinkSyncPolicy.ProgressLimit ||
                rows.EnumerateArray().Any(row => row.GetProperty("scope").GetInt32() != (int)LinkScope.History) ||
                frame.TryGetProperty("remaining", out var rest) && rest.GetInt32() != 0)
                throw new InvalidDataException("播放进度已过期或超出同步范围。");
        }
        if ((!requested || !Receive) && (frame.GetProperty("rows").GetArrayLength() != 0 ||
            frame.TryGetProperty("remaining", out var pending) && pending.GetInt32() != 0 ||
            frame.TryGetProperty("excluded", out var excluded) && excluded.GetInt32() != 0))
            throw new InvalidDataException("收到未授权方向的同步数据。");
        if (!Send && (frame.GetProperty("applied").GetInt32() != 0 || frame.GetProperty("deferred").GetInt32() != 0))
            throw new InvalidDataException("手机报告了未授权方向的写入。");
    }
}

// Explicit fields only. Never send a whole settings table, cookie jar, playback request or executable configuration.
internal sealed record SyncItem(int Scope, string Id, long At, string Site = "", string Title = "", string Line = "",
    string Episode = "", long Position = 0, long Duration = 0, string Value = "")
{
    internal string Key => $"{Scope}|{Site}|{Id}";
    internal string Identity => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)));
}

internal static class LinkSyncPolicy
{
    internal const int Limit = 480;
    internal const int ProgressLimit = 8;
    internal const long ClockWindowMs = 60_000;
    internal const long DurationLimit = 60L * 24 * 60 * 60 * 1000;
    internal static readonly Dictionary<string,string> Preferences = LinkedChoices.Settings;
    // Session handles and account material are never portable, even when an
    // adapter returns them in the work ID, title or episode label.
    private static readonly string[] PrivateMarkers = ["token=", "password=", "apikey=", "cookie=", "cookie:",
        "local-shelf:", "lgc-title:", "lgc-folder:", "lgc-entry:",
        "authorization:", "authorization=", "sessdata=", "bduss=", "lg_site=", "lgc-action:", "lgc-phone:", "lgc-id:",
        "bili_jct=", "stoken=", "__puus=", "__pus=", "__kps=", "passwd=", "api_key=", "api-key=",
        "client_secret=", "client-secret=", "://", ":\\", "\\\\"];
    private static readonly string[] Themes = ["classicDark", "classicLight", "system", "summerLight", "summerNight"];
    internal static string ClockKey(string setting) => "link.at." + setting;
    internal static bool IsPreference(string key) => LinkedChoices.Key(key) != null;
    internal static bool Changed(string setting, string? previous, string current)
    {
        if (!IsPreference(setting) || previous == current) return false;
        if (setting != TypePreferences.StorageKey) return true;
        return Preference("scale", previous ?? "{}", false) != Preference("scale", current, false);
    }
    internal static string? Preference(string key, string value, bool fromPhone, string? local = null)
    {
        if (LinkedChoices.Setting(key)==null) return null;
        if (value==LinkedChoices.Reset) return value;
        if (key == "scale")
        {
            // The wire format is a ratio with four fractional digits at most (0.01 %).
            // Do not transmit fonts, local paths or platform-specific typography options.
            var source = fromPhone ? local ?? "{}" : value;
            if (source.Length > 4096) return null;
            try
            {
                if (JsonNode.Parse(source) is not JsonObject prefs) return null;
                if (!fromPhone)
                {
                    var percent = prefs["Scale"] == null ? 100d :
                        prefs["Scale"] is JsonValue node && node.TryGetValue<double>(out var n) ? n : double.NaN;
                    if (!double.IsFinite(percent) || percent is < TypePreferences.MinScale or > TypePreferences.MaxScale) return null;
                    return (TypePreferences.NormalizeScale(percent) / 100d).ToString("0.####", CultureInfo.InvariantCulture);
                }
                if (value.Length is < 1 or > 6 || value[0] is not ('0' or '1') ||
                    value.Length > 1 && (value[1] != '.' || value.Length == 2) ||
                    !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var ratio) ||
                    ratio is < 0.9m or > 1.25m) return null;
                prefs["Scale"] = (double)(ratio * 100m);
                return prefs.ToJsonString();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
        }
        if (key == "theme")
        {
            if (fromPhone) return Array.IndexOf(Themes, value) is var i && i >= 0 ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return value.Length == 1 && value[0] is >= '0' and <= '4' ? Themes[value[0] - '0'] : null;
        }
        if (!LinkedChoices.Valid(key,value)) return null;
        return key == "motion" ? (value == "true" ? "false" : "true") : value;
    }

    internal static bool PublicRepository(string url) =>
        url.Length is > 8 and <= 512 && !url.Any(c => c is '?' or '#' or '@' or '\\' || char.IsControl(c)) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        SourceHttpClient.IsPublicHttpAddress(uri) && uri.Host.Contains('.') && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost) &&
        !uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
        uri.Segments.All(x => x.TrimEnd('/').Length <= 100 && !x.Contains("token", StringComparison.OrdinalIgnoreCase) &&
            !x.Contains("password", StringComparison.OrdinalIgnoreCase) && !x.Contains("apikey", StringComparison.OrdinalIgnoreCase));

    internal static bool Text(string value, int limit) => value.Length <= limit && !value.Any(char.IsControl) &&
        !value.Contains("://", StringComparison.Ordinal) && PortableContent(value);

    private static bool PortableContent(string value)
    {
        if (value.Contains('%')) value = Uri.UnescapeDataString(value.Replace("%25", "%", StringComparison.Ordinal));
        if (value.Any(char.IsControl) || value.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase) ||
            value.Contains(" Bearer ",StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Any(char.IsWhiteSpace)) value = string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        return PrivateMarkers.All(marker => !value.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool PortableId(string id) => id.Length is > 0 and <= 512 && id is not ("." or "..") &&
        id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '~' or ':' or '=' or '+') &&
        PortableContent(id);

    // Rotate by identity, not position: failures or recent edits cannot starve later entries.
    internal static List<SyncItem> Rotate(IEnumerable<SyncItem> rows, string after, int limit)
    {
        var sorted = rows.OrderBy(row => row.Identity, StringComparer.Ordinal).ToArray();
        return sorted.Where(row => string.CompareOrdinal(row.Identity, after) > 0)
            .Concat(sorted.Where(row => string.CompareOrdinal(row.Identity, after) <= 0)).Take(limit).ToList();
    }

    internal static IEnumerable<SyncItem> Newest(IEnumerable<SyncItem> rows) =>
        rows.GroupBy(row => row.Key, StringComparer.Ordinal).Select(group => group.MaxBy(row => row.At)!);

    internal static List<SyncItem> ProgressRows(IEnumerable<SyncItem> rows, IReadOnlyDictionary<string,long> seen, long now) =>
        Newest(rows.Where(row => Valid(row, LinkScope.History, now)))
            .Where(row => row.At > seen.GetValueOrDefault(row.Identity))
            .OrderByDescending(row => row.At).Take(ProgressLimit).ToList();

    // Acknowledged pages stop at the end of the sweep. Only repository imports
    // should rotate through failures and wrap back to the head of the list.
    internal static (List<SyncItem> Rows, int Remaining) Batch(IEnumerable<SyncItem> rows, string after)
    {
        var pending = Newest(rows).Select(row => (Row: row, Id: row.Identity))
            .Where(pair => string.CompareOrdinal(pair.Id, after) > 0)
            .OrderBy(pair => pair.Id, StringComparer.Ordinal).ToArray();
        var result = new List<SyncItem>();
        var bytes = 0;
        foreach (var (row, _) in pending)
        {
            if (result.Count == Limit) break;
            var size = JsonSerializer.SerializeToUtf8Bytes(row, JsonSerializerOptions.Web).Length + 1;
            if (bytes + size > 512 * 1024) break;
            bytes += size;
            result.Add(row);
        }
        if (result.Count == 0 && pending.Length != 0) throw new InvalidDataException("同步单条记录超出容量。");
        return (result, pending.Length - result.Count);
    }

    internal static bool Valid(SyncItem row, LinkScope scopes, long now)
    {
        if (row.At <= 0 || row.At > now + ClockWindowMs || (row.Scope & (int)scopes) == 0) return false;
        if (row.Scope == (int)LinkScope.Preferences) return row.Site.Length==0 && row.Title.Length==0 &&
            row.Episode.Length==0 && row.Line.Length==0 && row.Position==0 && row.Duration==0 &&
            Preference(row.Id, row.Value, true) != null;
        if (row.Value.Length != 0 || string.IsNullOrWhiteSpace(row.Title) || !Text(row.Title, 160)) return false;
        if (row.Scope != (int)LinkScope.History &&
            (row.Line.Length != 0 || row.Episode.Length != 0 || row.Position != 0 || row.Duration != 0)) return false;
        if (row.Scope == (int)LinkScope.Repositories) return row.Site.Length == 0 && PublicRepository(row.Id);
        return row.Scope is (int)LinkScope.History or (int)LinkScope.Favorites &&
            LinkWire.IsKey(row.Site) && PortableId(row.Id) &&
            Text(row.Line,64) && Text(row.Episode,96) && row.Position is >= 0 and <= DurationLimit &&
            row.Duration is >= 0 and <= DurationLimit && (row.Duration == 0 || row.Position <= row.Duration);
    }

    internal static List<SyncItem> Decode(JsonElement message, LinkScope scopes, long now)
    {
        var items = message.GetProperty("rows");
        if (items.GetArrayLength() > Limit) throw new InvalidDataException("同步记录过多。");
        static long Number(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var n) ? n : 0;
        var result = new Dictionary<string, SyncItem>(StringComparer.Ordinal);
        foreach (var obj in items.EnumerateArray())
        {
            if (obj.ValueKind != JsonValueKind.Object) continue;
            var row = new SyncItem(checked((int)Number(obj, "scope")), obj.String("id"), Number(obj, "at"), obj.String("site"),
                obj.String("title"), obj.String("line"), obj.String("episode"), Number(obj,"position"), Number(obj,"duration"), obj.String("value"));
            // Older peers reused a history object for favorites. Keep the card,
            // discarding any playback details before validation and merge.
            if (row.Scope == (int)LinkScope.Favorites) row = row with { Line = "", Episode = "", Position = 0, Duration = 0 };
            if (!Valid(row, scopes, now)) continue;
            if (!result.TryGetValue(row.Key, out var previous) || row.At > previous.At) result[row.Key] = row;
        }
        return [.. result.Values];
    }
}
