using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Cloud;

// Decode only the operation's explicitly returned media fields. A directory, error, login
// prompt or a response belonging to another file is never an alternate media source.
internal static class CloudPlayerReply
{
    internal sealed record Variant(string Url, VideoFormat Format, long Bitrate);

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string Text(JsonElement row, string key) => Field(row, key) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString()?.Trim() ?? "",
        { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } value => value.GetRawText(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => "",
        _ => "!"
    };

    private static JsonElement Single(JsonElement rows) => rows.ValueKind == JsonValueKind.Array
        ? rows.GetArrayLength() == 1 ? rows[0] : default : rows;

    private static bool Matches(JsonElement row, string file)
    {
        if (row.ValueKind != JsonValueKind.Object || file.Length == 0) return false;
        foreach (var key in new[] { "fid", "fs_id", "file_id", "fileId" })
            if (row.TryGetProperty(key, out _) && Text(row, key) != file) return false;
        return true;
    }

    private static bool Success(JsonElement row, string file, bool finished = false, bool selectedDownload = false)
    {
        if (!Matches(row, file)) return false;
        if (row.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(group => group.Count() > 1)) return false;
        if (Text(row, "errno") is not ("" or "0") || Text(row, "errorCode") is not ("" or "0") ||
            Text(row, "success").ToLowerInvariant() is not ("" or "true" or "1") ||
            Text(row, "code").ToLowerInvariant() is not ("" or "0" or "200" or "ok" or "success")) return false;
        var status = Text(row, "status").ToLowerInvariant();
        if (finished ? status is not ("finished" or "success") :
            status is not ("" or "0" or "200" or "ok" or "success") && !(selectedDownload && status == "1"))
            return false;
        foreach (var key in new[] { "error", "error_code", "needLogin", "needAuth", "needPay", "need_login", "need_auth", "need_pay", "parse", "jx" })
            if (Text(row, key).ToLowerInvariant() is not ("" or "0" or "false")) return false;
        if (Text(row, "type").ToLowerInvariant() is "msg" or "qr" or "qrcode" or "login" or "action") return false;
        foreach (var key in new[] { "message", "msg", "error_msg" })
        {
            var message = Text(row, key);
            if (message.Contains("登录", StringComparison.Ordinal) || message.Contains("扫码", StringComparison.Ordinal) ||
                message.Contains("付费", StringComparison.Ordinal) || message.Contains("无权限", StringComparison.Ordinal) ||
                UcPlaybackRestriction.HasRestrictionMarker(message)) return false;
        }
        return true;
    }

    private static string Address(string text, bool upgradeBaidu = false)
    {
        if (text.Length is 0 or > 8192 || text.Any(char.IsControl) || text.Contains('#') || text.Contains('\\') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !SourceHttpClient.IsPublicHttpAddress(uri) ||
            uri.HostNameType == UriHostNameType.Dns && DnsResolverService.IsLocalOrLanHost(uri.IdnHost)) return "";
        if (upgradeBaidu && uri.Scheme == "http" && uri.IsDefaultPort)
            uri = new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
        return uri.Scheme == "https" ? uri.AbsoluteUri : "";
    }

    internal static string Download(CloudProviderKind provider, string file, JsonElement root, bool official = true)
    {
        if (!Success(root, file)) return "";
        switch (provider)
        {
            case CloudProviderKind.Baidu:
                var list = Field(root, "list");
                if (Text(root, "errno") != "0" || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 1 ||
                    !Success(list[0], file) || !official && Text(list[0], "fs_id") != file) return "";
                return Address(Text(list[0], "dlink"), upgradeBaidu: official);
            case CloudProviderKind.Quark:
            case CloudProviderKind.UC:
                var data = Single(Field(root, "data"));
                if (!official && !root.TryGetProperty("data", out _)) data = root;
                if (official && data.ValueKind == JsonValueKind.String) return Address(data.GetString() ?? "");
                // Quark and UC use status=1 on the download file itself. It is never a
                // top-level success status, a general transcode status or a login result.
                var selected = Text(data, "status") == "1" && Text(root, "status") == "200" &&
                    Text(root, "code") == "0" && Text(data, "fid") == file;
                if (!Success(data, file, selectedDownload: selected) || !official && Text(data, "fid") != file) return "";
                var address = Address(Text(data, "download_url"));
                return selected && (address.Length == 0 || !CloudMediaCredentials.CanSendCookie(provider, new Uri(address))) ? "" : address;
            case CloudProviderKind.Ali when official:
                try { return AliDownload(root, file, null); }
                catch (InvalidDataException) { return ""; }
            default:
                return "";
        }
    }

    private static JsonElement[] AliEnvelope(JsonElement root, string file, string? drive)
    {
        var layers = AliReply.Layers(root);
        var details = AliReply.One(layers, "file_info", "fileInfo");
        JsonElement[] rows = details.ValueKind == JsonValueKind.Undefined ? layers : [.. layers, details];
        if (rows.Any(row => !Success(row, file))) throw AliReply.Invalid();
        AliReply.Location(rows, drive ?? AliReply.Value(rows, "drive_id", "driveId"), file: file);
        return layers;
    }

    private static string AliAddress(string text)
    {
        if (text.Any(char.IsWhiteSpace) || Address(text) is not { Length: > 0 } address)
            throw AliReply.Invalid();
        return address;
    }

    // Only a successful, explicitly empty original can qualify for a preview.
    // An invalid address, a rejected operation or an unrelated file must stop here.
    internal static string AliDownload(JsonElement root, string file, string? drive)
    {
        var layers = AliEnvelope(root, file, drive);
        var text = AliReply.Text(layers, "url", "download_url", "downloadUrl");
        if (text.Length != 0) return AliAddress(text);
        if (layers.Any(row => row.TryGetProperty("url", out _) || row.TryGetProperty("download_url", out _) ||
            row.TryGetProperty("downloadUrl", out _) || Text(row, "success").ToLowerInvariant() is "true" or "1" ||
            Text(row, "code").ToLowerInvariant() is "0" or "200" or "ok" or "success")) return "";
        throw AliReply.Invalid();
    }

    internal static string AliPreview(JsonElement root, string file, string drive, bool audio)
    {
        var layers = AliEnvelope(root, file, drive);
        var info = audio ? AliReply.One(layers, "audio_play_info", "audioPlayInfo")
            : AliReply.One(layers, "video_preview_play_info", "videoPreviewPlayInfo");
        if (!Success(info, file)) throw AliReply.Invalid();
        AliReply.Location([info], drive, file: file);
        var rows = audio ? AliReply.One([info], "template_list", "templateList")
            : AliReply.One([info], "live_transcoding_task_list", "liveTranscodingTaskList");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64) throw AliReply.Invalid();
        string best = "";
        var bestRank = -1;
        foreach (var row in rows.EnumerateArray())
        {
            AliReply.Location([row], drive, file: file);
            var finished = Text(row, "status").Equals("finished", StringComparison.OrdinalIgnoreCase);
            if (!Success(row, file, finished)) continue;
            var url = AliReply.Text([row], "url", "download_url", "downloadUrl");
            if (url.Length == 0) continue;
            var rank = AliReply.Text([row], "template_id", "templateId").ToUpperInvariant() switch
            {
                "QHD" => 5, "FHD" => 4, "HD" => 3, "SD" => 2, "LD" => 1, _ => 0
            };
            if (rank <= bestRank) continue;
            best = AliAddress(url);
            bestRank = rank;
        }
        return best;
    }

    internal static Variant[] Transcodes(CloudProviderKind provider, string file, JsonElement root, bool official = true)
    {
        if (!Success(root, file) || provider is not (CloudProviderKind.Ali or CloudProviderKind.Quark or CloudProviderKind.UC)) return [];
        var ali = provider == CloudProviderKind.Ali;
        var data = ali ? Field(root, "video_preview_play_info") : Single(Field(root, "data"));
        if (!official && !ali && !root.TryGetProperty("data", out _)) data = root;
        if (!Success(data, file)) return [];
        var list = Field(data, ali ? "live_transcoding_task_list" : "video_list");
        if (list.ValueKind != JsonValueKind.Array) return [];
        var results = new List<Variant>();
        foreach (var row in list.EnumerateArray().Take(32))
        {
            var info = ali ? row : Field(row, "video_info");
            if (!Success(row, file, finished: ali, selectedDownload: !ali) || !ali && !Success(info, file, selectedDownload: true)) continue;
            var url = Address(Text(info, "url"));
            if (url.Length == 0) continue;
            if (!int.TryParse(Text(info, "height"), out var height) || height <= 0)
                _ = int.TryParse(Text(row, "height"), out height);
            if (height <= 0)
            {
                var label = Text(row, ali ? "template_id" : "resolution");
                if (label.Length == 0) label = Text(info, "resolution");
                height = label.ToLowerInvariant() switch
                {
                    "4k" or "uhd" => 2160, "2k" or "qhd" => 1440, "super" or "fhd" => 1080,
                    "high" or "hd" => 720, "normal" or "sd" => 480, "low" or "ld" => 360,
                    _ when int.TryParse(label.TrimEnd('p', 'P'), out var n) => n,
                    _ => 0
                };
            }
            var fps = VideoFormat.ReadFrameRate(Text(info, "frame_rate"));
            if (fps == 0) fps = VideoFormat.ReadFrameRate(Text(info, "fps"));
            if (fps == 0) fps = VideoFormat.ReadFrameRate(Text(row, "frame_rate"));
            if (fps == 0) fps = VideoFormat.ReadFrameRate(Text(row, "fps"));
            if (!long.TryParse(Text(info, "bit_rate"), out var bitrate)) _ = long.TryParse(Text(info, "bitrate"), out bitrate);
            results.Add(new(url, new VideoFormat(height is > 0 and <= 16384 ? height : 0, fps), Math.Max(0, bitrate)));
        }
        return [.. results];
    }

    // A component can return an already playable public envelope. No host credentials or
    // component-provided headers are attached. Normal T4 player responses are left alone.
    internal static SpiderPlayResult? SiteMedia(JsonElement response, CloudProviderKind provider, string file,
        QualityOption quality, bool download)
    {
        if (!Success(response, file) || Text(response, "url") is not ("" or "null") ||
            response.TryGetProperty("magnet", out _) || response.TryGetProperty("audioQualities", out _)) return null;
        var original = Download(provider, file, response, official: false);
        var rows = Transcodes(provider, file, response, official: false);
        if (original.Length == 0 && rows.Length == 0) return null;
        var choices = VideoFormat.ToOptions(rows.Select(row => row.Format), markHighestOriginal: false).ToList();
        var originalOption = new QualityOption("原画", -1) { IsOriginal = true };
        if (original.Length > 0) choices.Insert(0, originalOption);
        if (original.Length > 0 && (quality.RequestsOriginal || !quality.IsSpecific || download))
            return new SpiderPlayResult(original, new Dictionary<string, string>(), 0, 0, ReplaceHeaders: true)
                { ProviderQualities = choices, ResolvedQuality = originalOption, UseHttpProxy = true };
        if (download || quality.RequestsOriginal)
            throw new NotSupportedException("当前站点仅返回转码版本，没有原画地址。");
        var selected = rows.Where(row => row.Format.Matches(quality)).OrderByDescending(row => row.Format.Height)
            .ThenByDescending(row => row.Format.FrameRate).ThenByDescending(row => row.Bitrate).FirstOrDefault()
            ?? throw new NotSupportedException("当前站点未返回所选画质。");
        return new SpiderPlayResult(selected.Url, new Dictionary<string, string>(), 0, 0, ReplaceHeaders: true)
        {
            UseHttpProxy = true,
            ProviderQualities = choices,
            ResolvedQuality = choices.FirstOrDefault(option => !option.IsOriginal && selected.Format.Matches(option))
        };
    }
}
