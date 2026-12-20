using System.Text.Json;

namespace TV.Services.Cloud;

/// <summary>Personal drive, share and transfer-destination directory pages.
/// The provider may lower that limit or publish pagination on the outer envelope.</summary>
internal static class CloudDirectoryPaging
{
    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    internal static bool HasMore(JsonElement root, int page, int count, int limit = 100, int? checkedRows = null)
    {
        static CloudShareDecisionException Incomplete() => new("播放目录未能完整核对，请在网盘中确认。");
        var data = Field(root, "data");
        JsonElement[] sources = [data, root, Field(data, "metadata"), Field(root, "metadata")];
        bool? reported = null;
        foreach (var source in sources)
        {
            foreach (var name in MoreKeys)
            {
                var flag = Field(source, name);
                if (flag.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
                var value = flag.ToString().Trim();
                bool? more = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
                    value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false : null;
                if (checkedRows is not null && (more is null || reported is not null && more != reported)) throw Incomplete();
                reported ??= more;
            }
        }

        long Number(string[] fields, long maximum = long.MaxValue)
        {
            foreach (var source in sources)
                foreach (var key in fields)
                {
                    var value = Field(source, key);
                    if ((value.ValueKind is JsonValueKind.String or JsonValueKind.Number) &&
                        long.TryParse(value.ToString(), out var number) && number > 0 && number <= maximum) return number;
                }
            return 0;
        }

        var size = Number(SizeKeys, limit);
        if (size == 0 || size < count) size = limit;
        var total = Number(TotalKeys);
        var observed = checkedRows ?? ((page - 1L) * size + count);
        if (checkedRows is not null && (count > limit || total > 0 &&
            (total < observed || reported is not null && reported != (total > observed)))) throw Incomplete();
        var continuation = reported ?? (total > 0 ? total > observed : count >= size);
        if (!continuation) return false;
        if (count <= 0 || page >= 10_000)
        {
            if (checkedRows is not null) throw Incomplete();
            return false;
        }
        return true;
    }

    private static readonly string[] MoreKeys = ["has_more", "hasMore", "_has_more"];
    private static readonly string[] SizeKeys = ["_size", "page_size", "pageSize"];
    private static readonly string[] TotalKeys = ["_total", "total", "total_count", "totalCount"];
}
