using System.Globalization;
using System.Text;
using System.Text.Json;
using TV.Models;

namespace TV.Services.Cloud;

// A native catalog may name a file by metadata instead of a share URL. Only use the locator.
// Never reuse a component's cookies, share tokens, endpoint, file tokens or local drive IDs.
internal sealed class CloudEpisodeReference(CloudShareLink link, string fileId, long size, string parent)
{
    internal CloudProviderKind Provider => link.Provider;
    internal string FileId => fileId;
    internal string SelectionUrl => link.ToShareUrl() + (link.Passcode.Length > 0 ? "&" : "?") +
        "fid=" + fileId + (size > 0 ? "&size=" + size.ToString(CultureInfo.InvariantCulture) : "") +
        (parent.Length > 0 ? "&pdir_fid=" + parent : "");
    public override string ToString() => Provider.ToString();

    internal static CloudEpisodeReference? Parse(string value, string line)
    {
        if (value.Length is < 16 or > 8192 || line.Length > 256) return null;
        try
        {
            var text = value.Trim();
            var label = Line(line);
            if (label is CloudProviderKind.Quark or CloudProviderKind.UC &&
                Columns(text, label.Value) is { } columns) return columns;
            var at = text.IndexOf('@');
            CloudProviderKind? wrapper = null;
            if (at is > 0 and <= 7 && !text.StartsWith('{'))
            {
                wrapper = ProviderName(text[..at]);
                if (wrapper is null) return null;
                text = text[(at + 1)..];
            }
            if (text.StartsWith("ey", StringComparison.Ordinal))
            {
                var encoded = text.Replace('-', '+').Replace('_', '/');
                var decoded = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
                text = new UTF8Encoding(false, true).GetString(decoded);
            }
            if (!text.StartsWith('{') || !text.EndsWith('}')) return null;
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
            var row = doc.RootElement;
            if (!Unique(row)) return null;
            if (row.TryGetProperty("a", out _) && row.TryGetProperty("b", out var child))
                return Compact(row, child, SingleProvider(label, wrapper));
            var address = Read(row, "share_url", "shareUrl");
            CloudShareLink? direct = null;
            if (address.Length > 0 && !CloudShareLink.TryParse(address, out direct)) return null;
            var declared = Read(row, "provider", "panType");
            var explicitProvider = ProviderName(declared);
            if (declared.Length > 0 && explicitProvider is null) return null;
            CloudProviderKind? schema = row.TryGetProperty("surl", out _) && row.TryGetProperty("fs_id", out _) &&
                row.TryGetProperty("uk", out _) && row.TryGetProperty("share_id", out _) ? CloudProviderKind.Baidu :
                row.TryGetProperty("sId", out _) && row.TryGetProperty("drive_id", out _) &&
                row.TryGetProperty("parent_file_id", out _) && Hex(Read(row, "file_id"), 40) ? CloudProviderKind.Ali : null;
            var provider = SingleProvider(label, wrapper, direct?.Provider, explicitProvider, Line(Read(row, "flag")), schema);
            if (provider == null) return null;
            var file = Read(row, "file_id", "fileId", "fid", "fs_id", "fsId");
            var share = provider == CloudProviderKind.Baidu
                ? Read(row, "surl")
                : Read(row, "share_id", "shareId", "sId", "pwd_id", "pwdId");
            if (provider == CloudProviderKind.Baidu)
            {
                if (!Numeric(file)) return null;
                if (share.Length == 22) share = "1" + share;
                if (share.Length > 0 && direct == null && (share.Length != 23 || !share.StartsWith('1'))) return null;
            }
            if (share.Length == 0) share = direct?.ShareId ?? "";
            var folder = Read(row, "parent_file_id", "parentFileId", "pdir_fid", "pdirFid");
            var passcode = Read(row, "share_pwd", "sharePwd", "passcode", "pwd");
            if (passcode.Length > 64 || passcode.Length > 0 && !CloudShareLink.IsIdentifier(passcode)) return null;
            var size = Read(row, "file_size", "fileSize", "size");
            long bytes = 0;
            if (size.Length > 0 && !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out bytes)) return null;
            if (direct != null)
            {
                var source = new Uri(address);
                var hint = CloudShareActions.UniqueValue(source, "file_id", "fileId", "fid", "fs_id", "fsId");
                var declaredSize = CloudShareActions.UniqueValue(source, "size", "file_size", "fileSize");
                if (hint != null && hint != file) return null;
                if (declaredSize != null)
                {
                    if (!long.TryParse(declaredSize, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                        bytes > 0 && count != bytes) return null;
                    bytes = count;
                }
                if (direct.ShareId != share || direct.Passcode.Length > 0 && passcode.Length > 0 && direct.Passcode != passcode ||
                    direct.FolderId.Length > 0 && folder.Length > 0 && direct.FolderId != folder) return null;
                if (folder.Length == 0) folder = direct.FolderId;
                if (passcode.Length == 0) passcode = direct.Passcode;
            }
            if (!CloudShareLink.IsIdentifier(file) || file == "0" || !CloudShareLink.IsIdentifier(share) ||
                share == "drive" || folder == file || folder.Length > 0 && !CloudShareLink.IsIdentifier(folder)) return null;
            return new(new(provider.Value, share, provider == CloudProviderKind.Ali ? folder : "", passcode), file, bytes, folder);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or DecoderFallbackException or InvalidDataException or CloudShareDecisionException)
        {
            return null;
        }
    }

    private static CloudEpisodeReference? Columns(string text, CloudProviderKind provider)
    {
        if (text.Length < 81 || text.Any(char.IsControl)) return null;
        if (text.Length > 34 && text.Substring(32, 2) is "++" or "~~")
        {
            var separator = text.Substring(32, 2);
            if (text.Length < 130 || text.Substring(66, 2) != separator) return null;
            var end = text.IndexOf(separator, 68, StringComparison.Ordinal);
            if (end is not (80 or 81) || text.Length <= end + 48 || text.Substring(end + 46, 2) != separator ||
                !Hex(text[..32], 32) || !Hex(text[34..66], 32) || !Hex(text[68..end], end - 68) ||
                !text.Substring(end + 2, 44).All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '_' or '=' or '-')) return null;
            var last = text[(end + 48)..];
            if (last.Length > 512 || separator == "++" && last != "0" && !Hex(last, 32)) return null;
            return new(new(provider, text[68..end], "", ""), text[..32], 0, separator == "++" ? last : "");
        }
        var cells = text.Split('+', 5);
        if (cells.Length != 5 || cells[0].Length is not (12 or 13) || !Hex(cells[0], cells[0].Length) ||
            !Hex(cells[1], 32) || !Hex(cells[2], 32) || cells[3].Length is 0 or > 16 || cells[4].Length is < 16 or > 2048)
            return null;
        return new(new(provider, cells[0], "", ""), cells[1], 0, "");
    }

    private static CloudEpisodeReference? Compact(JsonElement row, JsonElement raw, CloudProviderKind? label)
    {
        if (label == null || ProviderName(Read(row, "a")) != label ||
            row.EnumerateObject().Any(p => p.Name is not ("a" or "b" or "c" or "d"))) return null;
        using var nested = raw.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(raw.GetString()!, new JsonDocumentOptions { MaxDepth = 4 }) : null;
        var child = nested?.RootElement ?? raw;
        if (!Unique(child)) return null;
        var file = Read(child, "a");
        if (label is CloudProviderKind.Quark or CloudProviderKind.UC)
        {
            var code = Read(child, "c");
            var token = Read(child, "b");
            if (child.EnumerateObject().Count() != 5 || !child.TryGetProperty("e", out _) ||
                !Hex(file, 32) || !Hex(token, 32) || token == file || code.Length is not (12 or 13) ||
                !Hex(code, code.Length) || Read(child, "d").Length == 0) return null;
            return new(new(label.Value, code, "", ""), file, 0, "");
        }
        if (label == CloudProviderKind.Baidu)
        {
            var code = Read(child, "e");
            var pwd = Read(child, "f");
            if (child.EnumerateObject().Count() != 7 || !child.TryGetProperty("g", out _) ||
                !child.TryGetProperty("f", out _) || Read(child, "b").Length == 0 || !Numeric(file) ||
                !Numeric(Read(child, "c")) || !Numeric(Read(child, "d")) || !CloudShareLink.IsIdentifier(code) ||
                code.Length != 22 && (code.Length != 23 || code[0] != '1') ||
                pwd.Length != 0 && (pwd.Length != 4 || !pwd.All(char.IsAsciiLetterOrDigit))) return null;
            return new(new(label.Value, code.Length == 22 ? "1" + code : code, "", pwd), file, 0, "");
        }
        return null;
    }

    private static bool Hex(string text, int length) => text.Length == length && text.All(char.IsAsciiHexDigit);
    private static bool Numeric(string text) => text.Length is > 0 and <= 24 && text[0] != '0' && text.All(char.IsAsciiDigit);
    private static bool Unique(JsonElement row) => row.ValueKind == JsonValueKind.Object &&
        !row.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(group => group.Count() > 1);

    private static string Read(JsonElement row, params string[] keys)
    {
        string? first = null;
        foreach (var key in keys)
        {
            if (!row.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null) continue;
            if (field.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw new InvalidDataException();
            var value = field.ToString().Trim();
            if (value.Length == 0) continue;
            if (first is not null && first != value) throw new InvalidDataException();
            first = value;
        }
        return first ?? "";
    }

    private static CloudProviderKind? ProviderName(string name) => name.ToLowerInvariant() switch
    {
        "ali" or "alipan" or "aliyundrive" or "阿里云盘" => CloudProviderKind.Ali,
        "quark" or "夸克网盘" => CloudProviderKind.Quark,
        "uc" or "uc网盘" => CloudProviderKind.UC,
        "baidu" or "百度网盘" => CloudProviderKind.Baidu,
        _ => null
    };

    private static CloudProviderKind? Line(string line)
    {
        var name = line.ToLowerInvariant();
        return SingleProvider(
            name.Contains("夸克") || name.Contains("夸父") || name.Contains("quark") ? CloudProviderKind.Quark : null,
            name.Contains("阿里") || name.Contains("alipan") || name.Contains("aliyundrive") ? CloudProviderKind.Ali : null,
            name.Contains("百度") || name.Contains("baidu") ? CloudProviderKind.Baidu : null,
            name.StartsWith("uc", StringComparison.Ordinal) || name.Contains("uc网盘") || name.Contains("优视") ||
                name.Contains("优汐") ? CloudProviderKind.UC : null);
    }

    private static CloudProviderKind? SingleProvider(params CloudProviderKind?[] providers)
    {
        var choices = providers.Where(p => p.HasValue).Distinct().ToArray();
        if (choices.Length > 1) throw new InvalidDataException();
        return choices.FirstOrDefault();
    }
}
