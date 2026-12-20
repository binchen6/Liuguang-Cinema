using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TV.Models;

namespace TV.Services.Vod;

// Only accept a named CMS collection or a recognisable array of VOD rows.
// Shared by declared CMS, site discovery, local feeds and public fallbacks.
internal static class CmsPayload
{
    private sealed class TextField : JsonConverter<string>
    {
        public override bool HandleNull => true;
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? "";
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var number))
                return number.ToString(CultureInfo.InvariantCulture);
            reader.Skip();
            return "";
        }
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private static readonly JsonSerializerOptions Options = new(JsonUtil.Options) { Converters = { new TextField() } };

    private static JsonElement Field(JsonElement source, params ReadOnlySpan<string> names)
    {
        if (source.ValueKind != JsonValueKind.Object) return default;
        foreach (var name in names)
            if (source.TryGetProperty(name, out var property)) return property;
        foreach (var item in source.EnumerateObject())
            foreach (var name in names)
                if (name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) return item.Value;
        return default;
    }

    private static bool Failed(JsonElement envelope)
    {
        var status = Field(envelope, "status").ToString().Trim().ToLowerInvariant();
        var code = Field(envelope, "code").ToString().Trim().ToLowerInvariant();
        return Field(envelope, "success").ToString().Equals("false", StringComparison.OrdinalIgnoreCase) ||
            status is "failed" or "error" or "denied" || code is "error" or "fail" or "denied" ||
            int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number is < 0 or >= 400;
    }

    private static bool HasVodRows(JsonElement source) => source.ValueKind == JsonValueKind.Array &&
        source.EnumerateArray().Take(8).Any(x => Field(x, "vod_id").ValueKind is JsonValueKind.String or JsonValueKind.Number);

    internal static CmsResponse? ReadJson(string text) => ReadJson(text, out _);

    internal static CmsResponse? ReadJson(string text, out bool hasList)
    {
        hasList = false;
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
        });
        // Only decode named container fields. A title, command or URL must
        // never become a second document. Limit all extra parsing together.
        int remaining = 512 * 1024;
        JsonElement Expand(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String) return value;
            var content = value.GetString()!;
            if (content.Length < 2 || content.Length > remaining) return default;
            var raw = content.AsSpan().Trim();
            if (raw.Length < 2 || !((raw[0] == '[' && raw[^1] == ']') || (raw[0] == '{' && raw[^1] == '}'))) return default;
            remaining -= content.Length;
            try
            {
                using var inner = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 56 });
                return inner.RootElement.Clone();
            }
            catch (JsonException) { return default; }
        }

        var layers = new List<JsonElement>(5);
        var body = document.RootElement;
        JsonElement rows = default, categories = default, filters = default;
        for (var depth = 0; depth <= 4; depth++)
        {
            if (body.ValueKind == JsonValueKind.Array)
            {
                if (HasVodRows(body)) rows = body;
                break;
            }
            if (body.ValueKind != JsonValueKind.Object) break;
            if (Failed(body)) return null;
            layers.Add(body);
            var groups = Expand(Field(body, "class"));
            if (groups.ValueKind != JsonValueKind.Array)
            {
                var named = Expand(Field(body, "classes", "type_list"));
                if (named.ValueKind == JsonValueKind.Array && named.EnumerateArray().Take(8).Any(x =>
                        Field(x, "type_id").ValueKind is JsonValueKind.Number or JsonValueKind.String))
                    groups = named;
            }
            if (groups.ValueKind == JsonValueKind.Array && (categories.ValueKind == JsonValueKind.Undefined || groups.GetArrayLength() > 0))
                categories = groups;
            var choices = Expand(Field(body, "filters"));
            if (choices.ValueKind is JsonValueKind.Object or JsonValueKind.Array) filters = choices;
            // Keep explicit empty results authoritative. A named list may
            // contain a partial detail without an ID. Bare arrays may not.
            rows = Expand(Field(body, "list"));
            if (rows.ValueKind == JsonValueKind.Array) break;
            rows = Expand(Field(body, "videos", "vod_list", "search_list"));
            if (HasVodRows(rows)) break;
            rows = default;
            body = Expand(Field(body, "data", "result"));
        }
        hasList = rows.ValueKind == JsonValueKind.Array;
        if (!hasList && categories.ValueKind != JsonValueKind.Array) return null;
        int Number(params ReadOnlySpan<string> keys)
        {
            for (int i = layers.Count - 1; i >= 0; i--)
                if (int.TryParse(Field(layers[i], keys).ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
                    return n;
            return 0;
        }
        var result = new CmsResponse
        {
            List = hasList ? rows.Deserialize<List<VodItem>>(Options) ?? [] : [],
            Categories = categories.ValueKind == JsonValueKind.Array ? categories.Deserialize<List<VodCategory>>(Options) ?? [] : [],
            Filters = filters.ValueKind == JsonValueKind.Undefined ? default : filters.Clone(),
            Page = Number("page", "current_page", "currentPage", "pageIndex", "page_index"),
            PageCount = Number("pagecount", "page_count", "last_page", "total_page", "totalPage", "pages"),
            Total = Number("total", "total_count", "totalCount"),
            Limit = Number("limit", "pagesize", "page_size", "per_page")
        };
        result.Categories.RemoveAll(static x => x is null);
        result.List.RemoveAll(static x => x is null);
        CompletePaging(result);
        return result;
    }

    internal static bool FilterKey(string key) => key is "year" or "area" or "lang" or "class" or "by" or "letter";

    internal static JsonElement CategoryFilters(JsonElement source, string? category)
    {
        if (source.ValueKind == JsonValueKind.Array && category != null) return BindFilters(source, category);
        if (source.ValueKind != JsonValueKind.Object) return default;
        var result = new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach (var field in source.EnumerateObject().Take(256))
        {
            if (category != null && category != field.Name) continue;
            var scoped = BindFilters(field.Value, field.Name);
            if (scoped.ValueKind == JsonValueKind.Object) result[field.Name] = scoped.GetProperty(field.Name);
        }
        return result.Count > 0 ? JsonSerializer.SerializeToElement(result) : default;
    }

    // Only a category response can give a flat filter array its scope.
    // Do not infer it from a first result or from a previous selection.
    internal static JsonElement BindFilters(JsonElement groups, string category)
    {
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() > 32 ||
            string.IsNullOrWhiteSpace(category) || category.Length > 8192 || category.Any(char.IsControl)) return default;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var filters = new List<object>();
        var remaining = 1024;
        foreach (var group in groups.EnumerateArray())
        {
            var key = Field(group, "key").ToString().Trim();
            if (!FilterKey(key)) continue;
            var values = Field(group, "value");
            if (!keys.Add(key) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > remaining) return default;
            remaining -= values.GetArrayLength();
            var options = new List<object>();
            bool blank = false;
            foreach (var row in values.EnumerateArray())
            {
                var label = Field(row, "n");
                var id = Field(row, "v");
                if (label.ValueKind == JsonValueKind.Undefined && id.ValueKind == JsonValueKind.Undefined)
                {
                    label = Field(row, "name");
                    id = Field(row, "value");
                }
                if (label.ValueKind != JsonValueKind.String ||
                    id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.False or JsonValueKind.True))
                    return default;
                var n = label.GetString()!.Trim();
                var v = id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText();
                if (n.Length is < 1 or > 256 || n.Any(char.IsControl) || v.Length > 2048 || v.Any(char.IsControl)) return default;
                if (v.Length == 0)
                {
                    if (!blank) options.Insert(0,new { n, v });
                    blank = true;
                }
                else options.Add(new { n, v });
            }
            if (options.Count > 0 && !blank) options.Insert(0,new { n="未选择", v="" });
            var name = Field(group, "name") is { ValueKind: JsonValueKind.String } title ? title.GetString()!.Trim() : "";
            if (name.Length > 256 || name.Any(char.IsControl)) return default;
            filters.Add(new { key, name = name.Length == 0 ? key : name, value = options });
        }
        if (filters.Count == 0 && groups.GetArrayLength() != 0) return default;
        return JsonSerializer.SerializeToElement(new Dictionary<string,List<object>>(StringComparer.Ordinal) { [category] = filters });
    }

    internal static void CompletePaging(CmsResponse result)
    {
        if (result.PageCount <= 0 && result.Total > 0 && result.Limit > 0)
            result.PageCount = 1 + (result.Total - 1) / result.Limit;
    }

    // A single partial response may omit its ID. A mismatched ID or a
    // list with no match must never open another title's playback rows.
    internal static VodItem? MatchDetail(IEnumerable<VodItem> items, string id)
    {
        VodItem? first = null;
        int count = 0;
        foreach (var item in items)
        {
            if (item == null) continue;
            if (item.Id == id) return item;
            first ??= item;
            count++;
        }
        return count == 1 && string.IsNullOrWhiteSpace(first?.Id) ? first : null;
    }

    internal static Uri WithQuery(Uri endpoint, IEnumerable<(string Key, string Value)> parameters)
    {
        var query = parameters.ToArray();
        var builder = new UriBuilder(endpoint) { Fragment = "" };
        var keys = query.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => !keys.Contains(Uri.UnescapeDataString(pair.Split('=', 2)[0])));
        builder.Query = string.Join('&', kept.Concat(query.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));
        return builder.Uri;
    }
}
