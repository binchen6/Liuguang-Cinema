using System.Text.Json;

namespace TV.Services.Cloud;

// A provider reply may wrap its object in data and use either casing.
// Never choose one alias at the expense of a contradictory identity.
internal static class AliReply
{
    internal static InvalidDataException Invalid() => new("阿里云盘响应不完整或文件归属不一致，请刷新目录。");

    internal static JsonElement[] Identity(JsonElement root) => ReadLayers(root, false, true);
    internal static JsonElement[] Layers(JsonElement root, bool created = false) => ReadLayers(root, created, false);

    private static JsonElement[] ReadLayers(JsonElement root, bool created, bool identity)
    {
        if (root.ValueKind != JsonValueKind.Object) throw Invalid();
        var nested = One([root], "data");
        JsonElement[] layers = nested.ValueKind == JsonValueKind.Undefined ? [root] : [root, nested];
        foreach (var row in layers)
        {
            if (row.ValueKind != JsonValueKind.Object ||
                row.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1))
                throw Invalid();
            foreach (var property in row.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Null) continue;
                var ok = property.Name switch
                {
                    // PDS reports account state on grants, refresh tokens and profiles.
                    // Never interpret it as a successful file or share response.
                    "status" when identity && property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() == "enabled" => true,
                    "code" or "status" => property.Value.ToString().ToLowerInvariant() is "" or "0" or "200" or "ok" or "success" ||
                        created && property.Value.ToString() == "201",
                    "success" => property.Value.ToString().ToLowerInvariant() is "true" or "1",
                    "error" or "errorCode" or "error_code" or "errno" or "needLogin" or "need_login" or
                    "needAuth" or "need_auth" or "needPay" or "need_pay" =>
                        property.Value.ToString().ToLowerInvariant() is "" or "false" or "0",
                    _ => true
                };
                if (!ok) throw Invalid();
            }
        }
        return layers;
    }

    internal static JsonElement One(JsonElement[] layers, params string[] keys)
    {
        JsonElement result = default;
        foreach (var layer in layers)
        {
            if (layer.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var property in layer.EnumerateObject())
            {
                if (!keys.Contains(property.Name, StringComparer.Ordinal) || property.Value.ValueKind == JsonValueKind.Null) continue;
                if (result.ValueKind != JsonValueKind.Undefined) throw Invalid();
                result = property.Value;
            }
        }
        return result;
    }

    internal static string Value(JsonElement[] layers, params string[] keys) => Read(layers, false, keys);
    internal static string Text(JsonElement[] layers, params string[] keys) => Read(layers, true, keys);

    internal static JsonElement[] Share(JsonElement root, string shareId)
    {
        var layers = Layers(root);
        if (Value(layers, "share_id", "shareId") is { Length: > 0 } supplied && supplied != shareId) throw Invalid();
        return layers;
    }

    private static string Read(JsonElement[] layers, bool textOnly, string[] keys)
    {
        string? result = null;
        foreach (var layer in layers)
        {
            if (layer.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (var property in layer.EnumerateObject())
            {
                if (!keys.Contains(property.Name, StringComparer.Ordinal) || property.Value.ValueKind == JsonValueKind.Null) continue;
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString()!,
                    JsonValueKind.Number when !textOnly => property.Value.GetRawText(),
                    _ => throw Invalid()
                };
                if (result is not null && result != value) throw Invalid();
                result = value;
            }
        }
        return result ?? "";
    }

    internal static void Location(JsonElement[] layers, string drive, string? parent = null, string? file = null)
    {
        var found = Value(layers, "drive_id", "driveId");
        if (found.Length != 0 && found != drive ||
            parent is not null && Value(layers, "parent_file_id", "parentFileId") is { Length: > 0 } folder && folder != parent ||
            file is not null && Value(layers, "file_id", "fileId") is { Length: > 0 } id && id != file)
            throw Invalid();
    }

    internal static string Next(JsonElement[] layers)
    {
        var next = Text(layers, "next_marker", "nextMarker");
        if (next.Length > 4096 || next.Any(char.IsControl) || next.Length > 0 && string.IsNullOrWhiteSpace(next)) throw Invalid();
        foreach (var row in layers)
            foreach (var key in new[] { "has_more", "hasMore" })
            {
                if (!row.TryGetProperty(key, out var more) || more.ValueKind == JsonValueKind.Null) continue;
                if (more.ToString().ToLowerInvariant() switch
                {
                    "1" or "true" => next.Length == 0,
                    "0" or "false" => next.Length != 0,
                    _ => true
                }) throw Invalid();
            }
        return next;
    }
}
