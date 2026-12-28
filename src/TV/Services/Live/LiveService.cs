using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Configuration;
using TV.Services.Http;

namespace TV.Services.Live;

public sealed partial class LiveService
{
    private readonly SourceHttpClient _http;

    public LiveService(SourceHttpClient http) => _http = http;

    public async Task<List<LiveChannel>> LoadAsync(IReadOnlyList<LiveSource> sources, CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        foreach (var item in sources.Where(item => !string.IsNullOrWhiteSpace(item.Url) || item.HasChannels))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var source = ResolveLegacy(item);
                var headers = source.PublicOnly ? new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) :
                    source.GetHeaders().ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                if (!source.PublicOnly && source.UserAgent is { Length: > 0 and <= 512 } agent &&
                    agent.All(c => c is >= ' ' and <= '~')) headers["User-Agent"] = agent;
                var channels = source.HasChannels
                    ? Parse(string.IsNullOrWhiteSpace(source.Inline) ? source.Channels.GetRawText() : source.Inline,
                        source,headers,source.BaseUri,cancellationToken)
                    : await LoadSourceAsync(source, headers, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (channels.Count > 0) return channels;
                errors.Add($"{item.Name} 未解析到频道");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                errors.Add($"{item.Name} 加载超时");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{item.Name} " + (ex is InvalidDataException ? ex.Message : "无法读取直播列表，请检查网络和文件格式"));
            }
        }
        throw new InvalidOperationException("直播源加载失败。" + (errors.Count > 0 ? "\n" + string.Join("\n", errors) : string.Empty));
    }

    private async Task<List<LiveChannel>> LoadSourceAsync(LiveSource source, Dictionary<string, string> headers, CancellationToken token)
    {
        if (!Uri.TryCreate(source.Url,UriKind.Absolute,out var configured) ||
            !(MediaRequestHeaders.IsHttpAddress(configured) ||
              source.BaseUri?.IsFile != false && LocalRepositoryStorage.IsManagedFile(configured)) ||
            source.PublicOnly && !PublicWeb(configured)) throw new InvalidDataException("直播列表地址无效或不可访问。");
        using var isolated = source.PublicOnly ? new SourceHttpClient(null,null,false,publicOnly:true) : null;
        var http = isolated ?? _http;
        if (GetPublicGitHubOrigin(configured) is { } raw)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var direct = await http.GetBytesAsync(raw.AbsoluteUri, MediaRequestHeaders.ForTarget(headers, configured, raw),
                    cancellationToken: deadline.Token, scopeRedirectHeaders: true).ConfigureAwait(false);
                var channels = Parse(SubscriptionText.Playlist(direct.Content,direct.CharacterSet),source,
                    MediaRequestHeaders.ForTarget(headers,configured,raw),direct.FinalUri,token);
                if (channels.Count > 0) return channels;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException)
            {
                Diagnostics.Log($"直播列表原址不可用 ({source.Name}): {ex.GetType().Name}");
            }
        }

        var payload = await http.GetBytesAsync(source.Url, headers, cancellationToken: token, scopeRedirectHeaders: true).ConfigureAwait(false);
        return Parse(SubscriptionText.Playlist(payload.Content,payload.CharacterSet),source,
            MediaRequestHeaders.ForTarget(headers,configured,payload.FinalUri),payload.FinalUri,token);
    }

    private static Uri? GetPublicGitHubOrigin(Uri configured)
    {
        if (configured.Scheme != "https" || !configured.IsDefaultPort || configured.IdnHost != "ghproxy.net" ||
            configured.UserInfo.Length > 0 || configured.Query.Length > 0 ||
            !configured.AbsolutePath.StartsWith("/https://raw.githubusercontent.com/", StringComparison.Ordinal))
            return null;

        return Uri.TryCreate(configured.AbsolutePath[1..], UriKind.Absolute, out var origin) &&
            origin.Scheme == "https" && origin.IdnHost == "raw.githubusercontent.com" && origin.IsDefaultPort
            ? origin : null;
    }

    internal static bool PublicWeb(Uri uri) =>
        SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.Host);

    private static LiveSource ResolveLegacy(LiveSource source)
    {
        // TVBox may wrap a list URL in an inert proxy directive. Never connect to that proxy.
        var wrapper = source.Url ?? "";
        if (wrapper.Length == 0 && source.Channels.ValueKind == JsonValueKind.Array &&
            source.Channels.GetArrayLength() == 1 && source.Channels[0].ValueKind == JsonValueKind.Object &&
            source.Channels[0].TryGetProperty("urls",out var urls) && urls.ValueKind == JsonValueKind.Array &&
            urls.GetArrayLength() == 1 && urls[0].ValueKind == JsonValueKind.String)
            wrapper = urls[0].GetString() ?? "";
        const string prefix = "proxy://do=live&";
        if (!wrapper.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) return source;
        if (wrapper.Length > 16384) throw new InvalidDataException("直播列表地址过长。");
        var parts = wrapper[prefix.Length..].Split('&');
        var targets = parts.Where(part => part.StartsWith("ext=",StringComparison.OrdinalIgnoreCase)).ToArray();
        if (targets.Length != 1) throw new InvalidDataException("直播列表地址不明确。");
        var link = targets[0][4..];
        if (link.Contains('?') && Uri.TryCreate(link,UriKind.Absolute,out var plain) && MediaRequestHeaders.IsHttpAddress(plain))
            link = string.Join('&',parts.Skip(Array.IndexOf(parts,targets[0])))[4..];
        if (!Uri.TryCreate(link,UriKind.Absolute,out var uri))
        {
            link = Uri.UnescapeDataString(link);
            if (!Uri.TryCreate(link,UriKind.Absolute,out uri))
            {
                var encoded = link.Replace('-','+').Replace('_','/');
                var bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4,'='));
                link = new System.Text.UTF8Encoding(false,true).GetString(bytes);
                Uri.TryCreate(link,UriKind.Absolute,out uri);
            }
        }
        if (uri == null || !PublicWeb(uri) || link.Contains('\\') || link.Any(char.IsControl))
            throw new InvalidDataException("仅可读取公开的直播列表。");
        return new LiveSource { Name = source.Name, Url = uri.AbsoluteUri, BaseUri = source.BaseUri,
            Logo = source.Logo, Epg = source.Epg, PublicOnly = true };
    }

    internal static bool IsPlaylist(byte[] bytes, LiveSource source, string? characterSet = null)
    {
        try
        {
            var origin = source.BaseUri ?? (Uri.TryCreate(source.Url,UriKind.Absolute,out var address) ? address : null);
            return Parse(SubscriptionText.Playlist(bytes,characterSet),source,new Dictionary<string,string>(),origin).Count > 0;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or RegexMatchTimeoutException)
        { return false; }
    }

    private static List<LiveChannel> Parse(string text, LiveSource source, IReadOnlyDictionary<string,string> headers,
        Uri? origin, CancellationToken token = default)
    {
        var input = text.Trim().TrimStart('\uFEFF').TrimStart();
        if (input.StartsWith('<') || input.StartsWith("//",StringComparison.Ordinal) || input.StartsWith("/*",StringComparison.Ordinal))
            return [];
        var playlist = new Playlist(source,headers,origin,token);
        if (input.StartsWith('{') || input.StartsWith('[') && !SectionHeader().IsMatch(input))
        {
            using var document = JsonDocument.Parse(input,new JsonDocumentOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 24 });
            if (source.Group?.Trim() is { Length: > 0 } group) playlist.ReadJson(document.RootElement,group);
            else playlist.ReadJson(document.RootElement);
        }
        else playlist.ReadLines(input);
        return playlist.Channels;
    }

    private sealed class Playlist(LiveSource source, IReadOnlyDictionary<string,string> headers, Uri? origin, CancellationToken token)
    {
        private const string DefaultGroup = "默认分组";
        private readonly Dictionary<(string Group,string Name),HashSet<string>> _seen = [];
        private int _routes;
        private string _epg = string.Empty;
        private Dictionary<string,string> _defaults = new(StringComparer.OrdinalIgnoreCase);
        internal List<LiveChannel> Channels { get; } = [];

        private Uri? Resolve(string? value)
        {
            var path = value?.Trim();
            if (string.IsNullOrEmpty(path) || path.Length > 8192 || path.Contains('\\') || path.Any(char.IsControl)) return null;
            Uri? uri;
            if (origin is null) Uri.TryCreate(path,UriKind.Absolute,out uri);
            else Uri.TryCreate(origin,path,out uri);
            if (uri is null || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || source.PublicOnly && !PublicWeb(uri)) return null;
            return uri;
        }

        private string Web(string? path) => Resolve(path) is { Scheme: "http" or "https" } uri ? uri.AbsoluteUri : string.Empty;

        private string Guide(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            foreach (var path in value.Split(',',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (Web(path) is { Length: > 0 } url) return url.Replace("%7Bname%7D","{name}",StringComparison.OrdinalIgnoreCase);
            return string.Empty;
        }

        private void Add(string name, string group, string value, Dictionary<string,string> info, string label = "", string guide = "")
        {
            name = name.Trim();
            if (name.Length is 0 or > 160 || name.Any(char.IsControl) || value.Length > 65536) return;
            group = string.IsNullOrWhiteSpace(group) ? DefaultGroup : group.Trim();
            if (group.Length > 100) group = group[..100];
            foreach (var part in Separator().Split(value))
            {
                token.ThrowIfCancellationRequested();
                if (++_routes > 80000) throw new InvalidDataException("直播线路过多，请分批导入。");
                var path = part.Trim();
                var display = label.Trim();
                var dollar = path.LastIndexOf('$');
                if (dollar > 0 && !path.Contains('?') && !path.Contains('#') && RouteLabel().IsMatch(path[(dollar+1)..]))
                {
                    if (display.Length == 0) display = path[(dollar+1)..].Trim();
                    path = path[..dollar];
                }
                var inlineHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var pipe = path.IndexOf('|');
                if (pipe > 0)
                {
                    var headerSpec = path[(pipe + 1)..];
                    path = path[..pipe].Trim();
                    foreach (var kv in headerSpec.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var eq = kv.IndexOf('=');
                        if (eq <= 0) continue;
                        var hk = kv[..eq].Trim().ToLowerInvariant();
                        var hv = kv[(eq + 1)..].Trim();
                        if (hv.Length is 0 or > 512 || hv.Any(c => c < 32 || c > 126)) continue;
                        if (hk == "user-agent") inlineHeaders["User-Agent"] = hv;
                        else if ((hk is "referer" or "referrer") && Web(hv).Length > 0) inlineHeaders["Referer"] = hv;
                        else if (hk == "origin" && Web(hv).Length > 0) inlineHeaders["Origin"] = hv;
                    }
                }
                if (Resolve(path) is not { } link || !Playback.PlaybackResolver.IsRemoteMediaAddress(link.AbsoluteUri)) continue;
                if (!_seen.TryGetValue((group,name),out var urls))
                {
                    if (_seen.Count >= 20000) throw new InvalidDataException("直播频道过多，请分批导入。");
                    _seen.Add((group,name),urls = new HashSet<string>(StringComparer.Ordinal));
                }
                if (urls.Count >= 32 || !urls.Add(link.AbsoluteUri)) continue;
                // A redirect or a route on another host must not inherit the list's authentication.
                var scoped = origin is null || origin.IsFile
                    ? headers.Where(h => h.Key.Equals("User-Agent",StringComparison.OrdinalIgnoreCase) ||
                                         h.Key.Equals("Accept",StringComparison.OrdinalIgnoreCase))
                    : MediaRequestHeaders.ForTarget(headers,origin,link);
                var mergedHeaders = scoped.ToDictionary(pair => pair.Key,pair => pair.Value,StringComparer.OrdinalIgnoreCase);
                if (info.TryGetValue("http-user-agent", out var optUa) && optUa.Length > 0) mergedHeaders["User-Agent"] = optUa;
                if (info.TryGetValue("http-referrer", out var optRef) && optRef.Length > 0) mergedHeaders["Referer"] = optRef;
                if (info.TryGetValue("http-origin", out var optOrig) && optOrig.Length > 0) mergedHeaders["Origin"] = optOrig;
                foreach (var ih in inlineHeaders) mergedHeaders.TryAdd(ih.Key, ih.Value);
                var logo = Web(info.GetValueOrDefault("tvg-logo"));
                Channels.Add(new LiveChannel
                {
                    Name = name, Group = group, Url = link.AbsoluteUri,
                    LineName = display.Length <= 48 && !display.Any(char.IsControl) ? display : "",
                    SourceName = source.Name, PublicOnly = source.PublicOnly,
                    Logo = logo.Length > 0 ? logo : Web(source.Logo),
                    EpgId = info.GetValueOrDefault("tvg-id",""), EpgName = info.GetValueOrDefault("tvg-name",name),
                    EpgUrl = guide.Length > 0 ? guide : string.IsNullOrWhiteSpace(source.Epg) ? _epg : Guide(source.Epg),
                    Archive = LiveArchive.FromAttributes(info,_defaults,origin ?? link),
                    Headers = mergedHeaders
                });
            }
        }

        internal void ReadLines(string text)
        {
            using var reader = new StringReader(text);
            var group = source.Group?.Trim() is { Length: > 0 } label ? label : DefaultGroup;
            var scope = "";
            string? pending = null;
            Dictionary<string,string> info = [];
            while (reader.ReadLine() is { } raw)
            {
                token.ThrowIfCancellationRequested();
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.Length > 65536) throw new InvalidDataException("频道列表中有过长的行，请核对文件格式。");
                if (line.StartsWith("#EXT-X-TARGETDURATION:",StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("#EXT-X-STREAM-INF:",StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("#EXT-X-MEDIA-SEQUENCE:",StringComparison.OrdinalIgnoreCase) ||
                    (line.Equals("#EXT-X-ENDLIST",StringComparison.OrdinalIgnoreCase) && Channels.Count == 0))
                    throw new InvalidDataException("这是 HLS 视频流，请用网络串流打开。");
                if (line.StartsWith("#EXTM3U",StringComparison.OrdinalIgnoreCase))
                {
                    _defaults = Attributes(line);
                    _epg = Guide(_defaults.GetValueOrDefault("x-tvg-url") ?? _defaults.GetValueOrDefault("url-tvg"));
                }
                else if (line.StartsWith("#EXTINF:",StringComparison.OrdinalIgnoreCase))
                {
                    var comma = TitleSeparator(line);
                    info = Attributes(comma >= 0 ? line[..comma] : line);
                    var name = comma >= 0 ? line[(comma+1)..].Trim() : "";
                    pending = name.Length > 0 ? name : info.GetValueOrDefault("tvg-name","");
                }
                else if (line.StartsWith("#EXTVLCOPT:http-user-agent=",StringComparison.OrdinalIgnoreCase))
                {
                    var ua = line["#EXTVLCOPT:http-user-agent=".Length..].Trim();
                    if (ua.Length is > 0 and <= 512 && ua.All(c => c >= 32 && c <= 126)) info["http-user-agent"] = ua;
                }
                else if (line.StartsWith("#EXTVLCOPT:http-referrer=",StringComparison.OrdinalIgnoreCase))
                {
                    var rf = line["#EXTVLCOPT:http-referrer=".Length..].Trim();
                    if (Web(rf).Length > 0) info["http-referrer"] = rf;
                }
                else if (line.StartsWith("#EXTVLCOPT:http-origin=",StringComparison.OrdinalIgnoreCase))
                {
                    var og = line["#EXTVLCOPT:http-origin=".Length..].Trim();
                    if (Web(og).Length > 0) info["http-origin"] = og;
                }
                else if (line.StartsWith("#EXTGRP:",StringComparison.OrdinalIgnoreCase))
                    scope = line["#EXTGRP:".Length..].Trim();
                else if (line.Equals("#genre#",StringComparison.OrdinalIgnoreCase)) group = DefaultGroup;
                else if (line.StartsWith('#')) continue;
                else if (pending != null)
                {
                    var category = info.GetValueOrDefault("group-title");
                    Add(pending,!string.IsNullOrWhiteSpace(category) ? category : scope.Length > 0 ? scope : group,line,info);
                    scope = "";
                    info = [];
                    pending = null;
                }
                else
                {
                    var comma = line.IndexOfAny([',','，','\t']);
                    if (comma <= 0)
                    {
                        if (line.Length <= 100 && !line.Contains("://",StringComparison.Ordinal))
                            group = line.StartsWith('[') && line.EndsWith(']') ? line[1..^1].Trim() : line.TrimEnd('#');
                        continue;
                    }
                    var name = line[..comma].Trim();
                    var value = line[(comma+1)..].Trim();
                    if (value.StartsWith("#genre#",StringComparison.OrdinalIgnoreCase)) group = name;
                    else if (!name.Contains("://",StringComparison.Ordinal) && !name.Contains('"') && TxtAddress().IsMatch(value))
                        Add(name,group,value,info);
                }
            }
        }

        internal void ReadJson(JsonElement node, string group = DefaultGroup, int depth = 0, bool subscription = false, string guide = "")
        {
            token.ThrowIfCancellationRequested();
            if (depth > 10) throw new InvalidDataException("直播清单嵌套过深。");
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray()) ReadJson(child,group,depth + 1,subscription,guide);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;
            if (int.TryParse(Field(node,"code"),out var status) && status < 0) return;
            var name = Field(node,"name","title","channel");
            var category = Field(node,"group","group-title","category","group_name");
            if (category.Length != 0) group = category;
            if (Guide(Field(node,"epg","x-tvg-url","url-tvg")) is { Length: > 0 } schedule) guide = schedule;
            var branch = false;
            foreach (var key in new[] { "channels","groups","list","data","children","lives" })
            {
                if (!node.TryGetProperty(key,out var child) || child.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) continue;
                branch = true;
                ReadJson(child,category.Length == 0 && name.Length != 0 ? name : group,depth + 1,key == "lives",guide);
            }
            if (branch || name.Length == 0 || subscription && !node.TryGetProperty("urls",out _)) return;
            var info = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
                ["tvg-id"] = Field(node,"tvg-id","epg_id","tvgId"),
                ["tvg-name"] = Field(node,"tvg-name","epg_name","tvgName"),
                ["tvg-logo"] = Field(node,"tvg-logo","logo","icon"),
                ["catchup-source"] = Field(node,"catchup-source","catchupSource"),
                ["catchup"] = Field(node,"catchup"), ["catchup-days"] = Field(node,"catchup-days")
            };
            if (!node.TryGetProperty("urls",out var urls) && !node.TryGetProperty("url",out urls) &&
                !node.TryGetProperty("playurl",out urls) && !node.TryGetProperty("play_url",out urls)) return;
            if (urls.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in urls.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) Add(name,group,item.GetString()!,info,guide:guide);
                    else if (item.ValueKind == JsonValueKind.Object)
                        Add(name,group,Field(item,"url","playurl","play_url"),info,Field(item,"name","title","label"),guide);
                }
            }
            else if (urls.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in urls.EnumerateObject())
                    if (pair.Value.ValueKind == JsonValueKind.String) Add(name,group,pair.Value.GetString()!,info,pair.Name,guide);
            }
            else if (urls.ValueKind == JsonValueKind.String) Add(name,group,urls.GetString()!,info,guide:guide);
        }
    }

    private static string Field(JsonElement item, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!item.TryGetProperty(key,out var value)) continue;
            if (value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text) return text;
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }
        return string.Empty;
    }

    private static int TitleSeparator(string text)
    {
        var quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            if (quote != '\0') { if (text[i] == quote) quote = '\0'; }
            else if (text[i] is '"' or '\'') quote = text[i];
            else if (text[i] == ',') return i;
        }
        return -1;
    }

    private static Dictionary<string,string> Attributes(string line)
    {
        var attributes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in M3uAttribute().Matches(line))
            attributes.TryAdd(match.Groups[1].Value,match.Groups[2].Success ? match.Groups[2].Value :
                match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value);
        return attributes;
    }

    [GeneratedRegex("""(?<!\S)([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"']+))""", RegexOptions.CultureInvariant, 200)]
    private static partial Regex M3uAttribute();
    [GeneratedRegex("""^\[[^"\[\]{}\r\n]{1,100}]\s*(?:\r?\n|$)""", RegexOptions.CultureInvariant, 200)]
    private static partial Regex SectionHeader();
    [GeneratedRegex(@"^[\p{L}\p{N} _+·().（）-]{1,48}$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex RouteLabel();
    [GeneratedRegex(@"#\s*(?=[a-z][a-z0-9+.-]*://|/|\.\.?/|[^\s:#?,]+\.(?:m3u8?|flv|ts|mpd|mp4|aac)(?:[?#$]|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Separator();
    [GeneratedRegex(@"^(?:[a-z][a-z0-9+.-]*://|/|\.\.?/|[^\s:#?,]+\.(?:m3u8?|flv|ts|mpd|mp4|aac)(?:[?#$]|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex TxtAddress();
}
