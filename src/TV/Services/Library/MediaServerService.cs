using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Library;

/// <summary>
/// Unified self-hosted media library service supporting Emby, Jellyfin, WebDAV, and NAS (SMB/UNC/mapped shares).
/// Credentials are DPAPI-encrypted via SecretStore; HTTP/WebDAV/Emby/Jellyfin streams route cleanly through
/// CloudMediaProxy with bounded range caching and strict origin credential isolation.
/// </summary>
public sealed class MediaServerService : IDisposable
{
    public const string ConfigSettingKey = "mediaserver.configs";
    private const string DeviceIdSettingKey = "mediaserver.deviceId";
    private const int DefaultPageSize = 60;
    private const int MaxNasScanEntries = 8000;
    private const int MaxWebDavScanEntries = 5000;

    private readonly DatabaseService _database;
    private readonly CloudDriveService? _cloud;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private string? _deviceId;
    private List<MediaServerConfig>? _cachedConfigs;

    public event EventHandler? ServersChanged;

    public MediaServerService(DatabaseService database, DnsResolverService? dns = null,
        CloudDriveService? cloud = null, HttpMessageHandler? customHandler = null)
    {
        _database = database;
        _cloud = cloud;
        if (customHandler is not null)
        {
            _http = new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(25) };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false,
                UseCookies = false
            };
            if (dns is not null) handler.ConnectCallback = dns.ConnectAsync;
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        }
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LiuguangCinema/2.1.3");
    }

    public async Task<IReadOnlyList<MediaServerConfig>> GetServersAsync(CancellationToken cancellationToken = default)
    {
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = await ReadConfigsLockedAsync(cancellationToken).ConfigureAwait(false);
            return list.Select(c => c.Copy()).ToArray();
        }
        finally { _configGate.Release(); }
    }

    public async Task<MediaServerConfig?> FindServerAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var list = await GetServersAsync(cancellationToken).ConfigureAwait(false);
        var matches = list.Where(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // An editable label or default folder does not change the credential
    // owner. An origin, service path, account or authentication mode does.
    private static bool SamePrincipal(MediaServerConfig saved, MediaServerConfig next) =>
        string.Equals(saved.Id, next.Id, StringComparison.OrdinalIgnoreCase) &&
        saved.Kind == next.Kind && saved.Username == next.Username && saved.UseApiKey == next.UseApiKey &&
        string.Equals(saved.Address, next.Address, saved.Kind == MediaServerKind.Nas ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        (string.IsNullOrEmpty(saved.UserId) || string.IsNullOrEmpty(next.UserId) || saved.UserId == next.UserId);

    internal static bool CanReuseLogin(MediaServerConfig saved, MediaServerConfig draft)
    {
        try { return SamePrincipal(saved, NormalizeConfig(draft, null, null)); }
        catch (InvalidDataException) { return false; }
    }

    private static bool ServerSource(PlaybackRequest source) =>
        source is { Kind: PlaybackKind.Vod, IsIncomingCast: false, LinkedSiteDigest: null, Headers.Count: 0 } &&
        RepositorySiteKeyConverter.ServerKey(source.SiteKey);

    private static bool WithinNasRoot(MediaServerConfig server, string path) =>
        server.Kind == MediaServerKind.Nas && !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) &&
        !path.AsSpan(2).Contains(':') && LocalMediaService.IsLocalLaunchMedia(path) &&
        NasShareConnector.IsPathWithinRoot(path, CombineNasPath(server.Address, server.RootPath));

    internal async Task<bool> IsAllowedNasPathAsync(PlaybackRequest source, CancellationToken cancellationToken = default)
    {
        if (!ServerSource(source) || source.Item != null || !Uri.TryCreate(source.Url, UriKind.Absolute, out var file) ||
            !file.IsFile || file.Query.Length != 0 || file.Fragment.Length != 0) return false;
        var server = await FindServerAsync(source.SiteKey[RepositorySiteKeyConverter.ServerPrefix.Length..], cancellationToken).ConfigureAwait(false);
        if (server == null || !WithinNasRoot(server, file.LocalPath)) return false;
        if (source.SelectedLocalFiles is { } selected) return selected.Contains(source.Url);
        // Older NAS playlists retained the first file as the series id after
        // changing episodes. Only its own selected sibling can be resumed.
        if (!source.RecoverMissingSource || !WithinNasRoot(server, source.VodId)) return false;
        return string.Equals(source.VodId, file.LocalPath, StringComparison.OrdinalIgnoreCase) ||
            source.Lines is [{ Name: "同目录文件" } line] && source.LineIndex == 0 &&
            line.Episodes.ElementAtOrDefault(source.EpisodeIndex)?.Url == source.Url &&
            string.Equals(Path.GetDirectoryName(source.VodId), Path.GetDirectoryName(file.LocalPath), StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckItem(MediaServerConfig config, MediaServerItem item)
    {
        if (string.IsNullOrEmpty(config.Id) || item.ServerId != config.Id || item.ServerKind != config.Kind || item.IsFolder)
            throw new InvalidDataException("所选媒体与当前影视库不匹配，请重新打开。");
    }

    private async Task ConfirmOwnerAsync(MediaServerConfig config, PlaybackRequest pending, CancellationToken token)
    {
        try
        {
            var latest = await FindServerAsync(config.Id, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (latest == null || !config.SameConnection(latest))
                throw new InvalidDataException("影视库或账号已更改，请从媒体库重新打开。");
        }
        catch
        {
            ReleasePendingPlayback(pending);
            throw;
        }
    }

    public Task<MediaServerConfig> SaveServerAsync(MediaServerConfig input, string? plainSecret = null,
        string? plainAccessToken = null, CancellationToken cancellationToken = default) =>
        SaveDraftAsync(input, plainSecret, plainAccessToken, null, cancellationToken);

    internal async Task<MediaServerConfig> SaveDraftAsync(MediaServerConfig input, string? plainSecret,
        string? plainAccessToken, MediaServerConfig? editing, CancellationToken cancellationToken)
    {
        var normalized = NormalizeConfig(input, plainSecret, plainAccessToken);
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = (await ReadConfigsLockedAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var existingIdx = list.FindIndex(c => string.Equals(c.Id, normalized.Id, StringComparison.OrdinalIgnoreCase));
            if (editing != null && (existingIdx < 0 || !list[existingIdx].SameConnection(editing) || list[existingIdx].Name != editing.Name))
                throw new InvalidDataException("影视库已移除或在其他窗口更改，请重新打开后再保存。");
            if (existingIdx >= 0)
            {
                var prev = list[existingIdx];
                var same = SamePrincipal(prev, normalized);
                if (!same)
                {
                    // Old histories and issued episode URIs keep their old
                    // owner. They may never address this replacement account.
                    normalized.Id = Guid.NewGuid().ToString("N");
                    if (plainSecret is null && !string.IsNullOrEmpty(prev.ProtectedSecret))
                        throw new InvalidDataException("服务器或账号已更改，请重新填写凭据。");
                    if (plainAccessToken is null) normalized.UserId = "";
                }
                if (plainSecret is null) normalized.ProtectedSecret = same ? prev.ProtectedSecret : "";
                if (plainAccessToken is null) normalized.ProtectedToken = same && plainSecret is null ? prev.ProtectedToken : "";
                if (same && string.IsNullOrEmpty(normalized.UserId)) normalized.UserId = prev.UserId;
                normalized.CreatedAt = prev.CreatedAt;
                list[existingIdx] = normalized;
            }
            else
            {
                list.Add(normalized);
            }
            await WriteConfigsLockedAsync(list, cancellationToken).ConfigureAwait(false);
        }
        finally { _configGate.Release(); }
        ServersChanged?.Invoke(this, EventArgs.Empty);
        return normalized.Copy();
    }

    public async Task RemoveServerAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = (await ReadConfigsLockedAsync(cancellationToken).ConfigureAwait(false)).ToList();
            if (list.RemoveAll(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                await WriteConfigsLockedAsync(list, cancellationToken).ConfigureAwait(false);
        }
        finally { _configGate.Release(); }
        ServersChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Removes all configured Emby/Jellyfin/WebDAV/NAS servers and their DPAPI-encrypted credentials.
    /// </summary>
    public async Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _database.DeleteSettingsByPrefixAsync("mediaserver.", cancellationToken).ConfigureAwait(false);
            _cachedConfigs = [];
        }
        finally { _configGate.Release(); }
        ServersChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<MediaServerTestResult> TestConnectionAsync(MediaServerConfig draft, string? plainSecret = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var config = NormalizeConfig(draft, plainSecret, null);
            if (plainSecret is null && !string.IsNullOrEmpty(config.ProtectedSecret) &&
                (await FindServerAsync(config.Id, cancellationToken).ConfigureAwait(false) is not { } owner ||
                 !SamePrincipal(owner, config) || owner.ProtectedSecret != config.ProtectedSecret))
                return new MediaServerTestResult(false, "服务器或账号已更改，请重新填写凭据。");
            var secret = ResolveSecret(config, plainSecret);
            var result = config.Kind switch
            {
                MediaServerKind.Emby or MediaServerKind.Jellyfin =>
                    await TestEmbyJellyfinAsync(config, secret, cancellationToken).ConfigureAwait(false),
                MediaServerKind.WebDav =>
                    await TestWebDavAsync(config, secret, cancellationToken).ConfigureAwait(false),
                MediaServerKind.Nas =>
                    await TestNasAsync(config, secret, cancellationToken).ConfigureAwait(false),
                _ => new MediaServerTestResult(false, "不支持的媒体库协议。")
            };
            sw.Stop();
            return result with { LatencyMs = (int)sw.ElapsedMilliseconds };
        }
        catch (MediaServerAuthException ex)
        {
            return new MediaServerTestResult(false, ex.Message, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            return new MediaServerTestResult(false, ex.Message, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return new MediaServerTestResult(false, $"连接服务器失败：{DescribeHttpError(ex)}", LatencyMs: (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new MediaServerTestResult(false, ex.Message, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<IReadOnlyList<MediaServerView>> GetViewsAsync(MediaServerConfig config, CancellationToken cancellationToken = default)
    {
        if (config.Kind is not (MediaServerKind.Emby or MediaServerKind.Jellyfin)) return [];
        var (token, userId) = await EnsureEmbySessionAsync(config, forceReauth: false, cancellationToken).ConfigureAwait(false);
        var url = $"{TrimTrailingSlash(config.Address)}/Users/{Uri.EscapeDataString(userId)}/Views";
        var (json, _) = await SendEmbyJsonAsync(config, HttpMethod.Get, url, token, null, cancellationToken).ConfigureAwait(false);
        using (json)
        {
            var views = new List<MediaServerView>();
            if (json.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var id = ReadString(item, "Id");
                    var name = ReadString(item, "Name");
                    var collectionType = ReadString(item, "CollectionType");
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        views.Add(new MediaServerView(id, name, collectionType));
                }
            }
            return views;
        }
    }

    public Task<MediaServerPage> BrowseAsync(
        MediaServerConfig config,
        string? pathOrParentId = null,
        string? searchQuery = null,
        int startIndex = 0,
        int limit = DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 10, 200);
        startIndex = Math.Max(0, startIndex);
        return config.Kind switch
        {
            MediaServerKind.Emby or MediaServerKind.Jellyfin =>
                BrowseEmbyJellyfinAsync(config, pathOrParentId, searchQuery, startIndex, limit, cancellationToken),
            MediaServerKind.WebDav =>
                BrowseWebDavAsync(config, pathOrParentId, searchQuery, startIndex, limit, cancellationToken),
            MediaServerKind.Nas =>
                BrowseNasAsync(config, pathOrParentId, searchQuery, startIndex, limit, cancellationToken),
            _ => Task.FromResult(new MediaServerPage([], 0, false, string.Empty, null, "不支持的媒体库类型。"))
        };
    }

    public async Task<VodItem> BuildSeriesVodItemAsync(MediaServerConfig config, MediaServerItem series,
        CancellationToken cancellationToken = default)
    {
        CheckItem(config, series);
        if (config.Kind is not (MediaServerKind.Emby or MediaServerKind.Jellyfin))
            throw new InvalidOperationException("仅 Emby / Jellyfin 剧集支持分季详情解析。");
        var (token, userId) = await EnsureEmbySessionAsync(config, forceReauth: false, cancellationToken).ConfigureAwait(false);
        var baseUrl = TrimTrailingSlash(config.Address);
        var url = $"{baseUrl}/Shows/{Uri.EscapeDataString(series.Id)}/Episodes?UserId={Uri.EscapeDataString(userId)}&Fields=Overview,MediaSources,RunTimeTicks&EnableUserData=true";
        var (json, _) = await SendEmbyJsonAsync(config, HttpMethod.Get, url, token, null, cancellationToken).ConfigureAwait(false);
        using var _jsonDoc = json;

        var seasons = new SortedDictionary<int, List<(int EpNum, string Name, string Url)>>();
        if (json.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var ep in items.EnumerateArray())
            {
                var epId = ReadString(ep, "Id");
                if (string.IsNullOrEmpty(epId)) continue;
                var seasonNum = ReadInt(ep, "ParentIndexNumber") ?? 1;
                var epNum = ReadInt(ep, "IndexNumber") ?? 0;
                var epName = ReadString(ep, "Name");
                var sourceId = ExtractFirstMediaSourceId(ep);
                var label = epNum > 0
                    ? (string.IsNullOrWhiteSpace(epName) ? $"第{epNum}集" : $"第{epNum}集 {epName}")
                    : (string.IsNullOrWhiteSpace(epName) ? "正片" : epName);
                // Sanitize TVBox PlayUrl delimiters '$' and '#' so PlaybackParsing splits reliably!
                label = label.Replace('$', ' ').Replace('#', ' ').Trim();
                var playUri = BuildMediaServerItemUri(config.Id, epId, sourceId, isAudio: false);
                if (!seasons.TryGetValue(seasonNum, out var list))
                {
                    list = [];
                    seasons[seasonNum] = list;
                }
                list.Add((epNum, label, playUri));
            }
        }

        var playFrom = new List<string>();
        var playUrl = new List<string>();
        foreach (var (seasonNum, eps) in seasons)
        {
            playFrom.Add(seasonNum <= 0 ? "特别篇" : $"第 {seasonNum} 季");
            playUrl.Add(string.Join('#', eps.OrderBy(e => e.EpNum).Select(e => $"{e.Name}${e.Url}")));
        }

        return new VodItem
        {
            Id = series.Id,
            SiteKey = $"mediaserver:{config.Id}",
            SiteName = config.DisplayName,
            Name = series.Title,
            Picture = StripApiKeyFromUrl(series.Picture),
            Year = series.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            Remarks = playUrl.Count > 0 ? $"共 {seasons.Values.Sum(l => l.Count)} 集" : series.CardSubtitle,
            Content = series.Overview,
            PlayFrom = string.Join("$$$", playFrom),
            PlayUrl = string.Join("$$$", playUrl)
        };
    }

    public async Task<PlaybackRequest> CreatePlaybackRequestAsync(MediaServerConfig config, MediaServerItem item,
        CancellationToken cancellationToken = default)
    {
        CheckItem(config, item);
        return config.Kind switch
        {
            MediaServerKind.Emby or MediaServerKind.Jellyfin =>
                await CreateEmbyPlaybackRequestAsync(config, item.Id, item.Title, item.Subtitle, item.Picture,
                    item.MediaSourceId, item.IsMusic, cancellationToken).ConfigureAwait(false),
            MediaServerKind.WebDav =>
                await CreateWebDavPlaybackRequestAsync(config, item, cancellationToken).ConfigureAwait(false),
            MediaServerKind.Nas =>
                await CreateNasPlaybackRequestAsync(config, item, cancellationToken).ConfigureAwait(false),
            _ => throw new NotSupportedException("不支持的自建媒体库协议。")
        };
    }

    public async Task<PlaybackRequest> ResolveMediaServerUriAsync(PlaybackRequest source, CancellationToken cancellationToken = default)
    {
        if (!ServerSource(source) ||
            !TryParseMediaServerItemUri(source.Url, out var serverId, out var itemId, out var mediaSourceId, out var isAudio) ||
            !string.Equals(source.SiteKey, RepositorySiteKeyConverter.ServerPrefix + serverId, StringComparison.OrdinalIgnoreCase) ||
            source.Item is not { FromLinkedDevice: false, LinkedSiteDigest: null, LibrarySiteDigest: null, Id.Length: > 0 } item ||
            item.SiteKey != source.SiteKey || item.Id != source.VodId ||
            source.Lines.ElementAtOrDefault(source.LineIndex)?.Episodes.ElementAtOrDefault(source.EpisodeIndex)?.Url != source.Url ||
            !PlaybackParsing.ParseLines(item).Any(line => line.Episodes.Any(episode => episode.Url == source.Url)))
            throw new InvalidDataException("自建影视库播放标识无效。");
        var config = await FindServerAsync(serverId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("关联的自建影视库已移除，请重新添加。");
        if (config.Kind is not (MediaServerKind.Emby or MediaServerKind.Jellyfin) ||
            source.Url != BuildMediaServerItemUri(config.Id, itemId, mediaSourceId, isAudio))
            throw new InvalidDataException("该分集与当前影视库不匹配。");
        var resolved = await CreateEmbyPlaybackRequestAsync(config, itemId, source.Title, source.Subtitle,
            source.Picture ?? string.Empty, mediaSourceId, isAudio, cancellationToken).ConfigureAwait(false);
        await ConfirmOwnerAsync(config, resolved, cancellationToken).ConfigureAwait(false);
        resolved.Lines = source.Lines;
        resolved.LineIndex = source.LineIndex;
        resolved.EpisodeIndex = source.EpisodeIndex;
        resolved.Item = source.Item;
        resolved.VodId = string.IsNullOrWhiteSpace(source.VodId) ? resolved.VodId : source.VodId;
        resolved.StartPositionMs = source.StartPositionMs;
        return resolved;
    }

    // Loopback aliases are scoped to one playback. A direct library file has
    // no episode URI, so on explicit resume rebuild it from the original item.
    internal async Task<PlaybackRequest> ResolveSavedFileAsync(PlaybackRequest source, CancellationToken token)
    {
        if (!ServerSource(source) || !source.RecoverMissingSource || source.Item != null || source.Lines.Count != 0 ||
            string.IsNullOrWhiteSpace(source.VodId))
            throw new InvalidDataException("无法核对影视库播放记录，请重新选择文件。");
        var config = await FindServerAsync(source.SiteKey[RepositorySiteKeyConverter.ServerPrefix.Length..], token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("原影视库或账号已更改，请重新选择文件。");
        PlaybackRequest resolved;
        if (config.Kind == MediaServerKind.WebDav)
        {
            var root = BuildWebDavUri(config.Address, config.RootPath);
            if (!Uri.TryCreate(source.VodId, UriKind.Absolute, out var file) || !MediaRequestHeaders.IsHttpAddress(file) ||
                !MediaRequestHeaders.SameOrigin(root, file) || !root.IsBaseOf(file))
                throw new InvalidDataException("文件不在原 WebDAV 目录中。");
            var folder = BuildWebDavUri(config.Address, "").MakeRelativeUri(new Uri(file, ".")).OriginalString;
            var listing = await BrowseWebDavAsync(config, folder, null, 0, MaxWebDavScanEntries, token).ConfigureAwait(false);
            var matches = listing.Items.Where(entry => !entry.IsFolder && entry.PathOrUrl == source.VodId).Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("未能在原 WebDAV 目录中确认唯一文件，请重新选择。");
            resolved = await CreateWebDavPlaybackRequestAsync(config, matches[0], token).ConfigureAwait(false);
        }
        else if (config.Kind is MediaServerKind.Emby or MediaServerKind.Jellyfin && ValidItemId(source.VodId))
        {
            resolved = await CreateEmbyPlaybackRequestAsync(config, source.VodId, source.Title, source.Subtitle,
                source.Picture ?? "", null, source.IsMusic, token, verifyId: true).ConfigureAwait(false);
        }
        else throw new InvalidDataException("播放记录与当前影视库不匹配。");
        await ConfirmOwnerAsync(config, resolved, token).ConfigureAwait(false);
        resolved.StartPositionMs = source.StartPositionMs;
        resolved.KnownDurationMs = source.KnownDurationMs;
        resolved.PreserveRequestedPosition = source.PreserveRequestedPosition;
        return resolved;
    }

    private static bool ValidItemId(string value) =>
        !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") && !value.Any(char.IsControl);

    public static bool IsMediaServerUri(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.StartsWith("mediaserver://", StringComparison.OrdinalIgnoreCase);

    internal static string BuildMediaServerItemUri(string serverId, string itemId, string? mediaSourceId, bool isAudio)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(mediaSourceId))
            query.Add("source=" + Uri.EscapeDataString(mediaSourceId));
        if (isAudio) query.Add("audio=1");
        var suffix = query.Count > 0 ? "?" + string.Join('&', query) : string.Empty;
        return $"mediaserver://{Uri.EscapeDataString(serverId)}/item/{Uri.EscapeDataString(itemId)}{suffix}";
    }

    internal static bool TryParseMediaServerItemUri(string? url, out string serverId, out string itemId,
        out string? mediaSourceId, out bool isAudio)
    {
        serverId = string.Empty;
        itemId = string.Empty;
        mediaSourceId = null;
        isAudio = false;
        if (!IsMediaServerUri(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        serverId = Uri.UnescapeDataString(uri.Host);
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("item", StringComparison.OrdinalIgnoreCase)) return false;
        itemId = Uri.UnescapeDataString(parts[1]);
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = Uri.UnescapeDataString(kv[0]);
                var val = Uri.UnescapeDataString(kv[1]);
                if (key.Equals("source", StringComparison.OrdinalIgnoreCase)) mediaSourceId = val;
                else if (key.Equals("audio", StringComparison.OrdinalIgnoreCase)) isAudio = val == "1";
            }
        }
        return !string.IsNullOrWhiteSpace(serverId) && ValidItemId(itemId);
    }

    // -------------------------------------------------------------------------
    // Emby & Jellyfin Implementation
    // -------------------------------------------------------------------------

    private async Task<MediaServerTestResult> TestEmbyJellyfinAsync(MediaServerConfig config, string secret, CancellationToken token)
    {
        var baseUrl = TrimTrailingSlash(config.Address);
        string? serverName = null;
        string? serverVersion = null;
        try
        {
            using var pubResp = await _http.GetAsync($"{baseUrl}/System/Info/Public", token).ConfigureAwait(false);
            if (pubResp.IsSuccessStatusCode)
            {
                using var pubDoc = JsonDocument.Parse(await pubResp.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                serverName = ReadString(pubDoc.RootElement, "ServerName");
                serverVersion = ReadString(pubDoc.RootElement, "Version");
            }
        }
        catch (HttpRequestException) { throw; }
        catch (Exception ex) when (ex is JsonException or IOException) { }

        if (config.UseApiKey)
        {
            if (string.IsNullOrWhiteSpace(secret))
                return new MediaServerTestResult(false, "请填写 API Key。");
            var deviceId = await GetDeviceIdAsync(token).ConfigureAwait(false);
            using var resp = await SendFollowingRedirectsAsync(
                new Uri($"{baseUrl}/Users"),
                target =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, target);
                    ApplyEmbyAuthHeaders(req, config.Kind, deviceId, secret);
                    return req;
                },
                token).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new MediaServerAuthException(config.Id, "API Key 无效或权限不足，请检查后重试。");
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            string? userId = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in doc.RootElement.EnumerateArray())
                {
                    var name = ReadString(u, "Name");
                    var id = ReadString(u, "Id");
                    if (string.IsNullOrEmpty(id)) continue;
                    if (string.IsNullOrWhiteSpace(config.Username)
                        ? string.IsNullOrEmpty(config.UserId) || id == config.UserId
                        : name.Equals(config.Username.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        userId = id;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(userId))
                return new MediaServerTestResult(false, "API Key 已连通，但未找到匹配的用户，请核对账号。");
            var info = string.IsNullOrWhiteSpace(serverName) ? config.KindLabel : $"{serverName} ({serverVersion})";
            return new MediaServerTestResult(true, $"连接成功：{info}", serverName, serverVersion, userId, secret);
        }

        if (string.IsNullOrWhiteSpace(config.Username))
            return new MediaServerTestResult(false, "请填写用户名，或改用 API Key 认证。");

        var (accessToken, uid) = await AuthenticateEmbyByNameAsync(config, config.Username.Trim(), secret, token).ConfigureAwait(false);
        var label = string.IsNullOrWhiteSpace(serverName) ? config.KindLabel : $"{serverName} ({serverVersion})";
        return new MediaServerTestResult(true, $"登录并连接成功：{label}", serverName, serverVersion, uid, accessToken);
    }

    private async Task<(string AccessToken, string UserId)> AuthenticateEmbyByNameAsync(
        MediaServerConfig config, string username, string password, CancellationToken token)
    {
        var baseUrl = TrimTrailingSlash(config.Address);
        var deviceId = await GetDeviceIdAsync(token).ConfigureAwait(false);
        var body = JsonSerializer.Serialize(new { Username = username, Pw = password });
        using var resp = await SendFollowingRedirectsAsync(
            new Uri($"{baseUrl}/Users/AuthenticateByName"),
            target =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, target);
                ApplyEmbyAuthHeaders(req, config.Kind, deviceId, accessToken: null);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return req;
            },
            token).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MediaServerAuthException(config.Id, "用户名或密码错误，认证失败。");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        var accessToken = ReadString(doc.RootElement, "AccessToken");
        var userId = doc.RootElement.TryGetProperty("User", out var u) ? ReadString(u, "Id") : string.Empty;
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(userId))
            throw new InvalidDataException("服务器未返回有效的登录令牌或用户标识。");
        return (accessToken, userId);
    }

    private async Task<(string Token, string UserId)> EnsureEmbySessionAsync(MediaServerConfig config, bool forceReauth, CancellationToken token)
    {
        if (config.UseApiKey)
        {
            var apiKey = SecretStore.Unprotect(config.ProtectedSecret);
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new MediaServerAuthException(config.Id, "API Key 已失效或未配置，请编辑服务器重新填写。");
            if (!forceReauth && !string.IsNullOrWhiteSpace(config.UserId))
                return (apiKey, config.UserId);
            var test = await TestEmbyJellyfinAsync(config, apiKey, token).ConfigureAwait(false);
            if (!test.Ok || string.IsNullOrWhiteSpace(test.UserId))
                throw new MediaServerAuthException(config.Id, test.Message);
            return await PersistSessionTokenAsync(config, test.UserId, apiKey, token).ConfigureAwait(false);
        }

        if (!forceReauth)
        {
            var existingToken = SecretStore.Unprotect(config.ProtectedToken);
            if (!string.IsNullOrWhiteSpace(existingToken) && !string.IsNullOrWhiteSpace(config.UserId))
                return (existingToken, config.UserId);
        }

        var password = SecretStore.Unprotect(config.ProtectedSecret);
        if (string.IsNullOrWhiteSpace(config.Username))
            throw new MediaServerAuthException(config.Id, "登录已过期，请编辑媒体库重新登录。");
        var (freshToken, userId) = await AuthenticateEmbyByNameAsync(config, config.Username.Trim(), password, token).ConfigureAwait(false);
        return await PersistSessionTokenAsync(config, userId, freshToken, token).ConfigureAwait(false);
    }

    private async Task<(JsonDocument Document, string AccessToken)> SendEmbyJsonAsync(MediaServerConfig config, HttpMethod method, string url,
        string accessToken, HttpContent? content, CancellationToken token, bool allowRetryOn401 = true)
    {
        var deviceId = await GetDeviceIdAsync(token).ConfigureAwait(false);
        var bodyBytes = content is not null ? await content.ReadAsByteArrayAsync(token).ConfigureAwait(false) : null;
        var mediaType = content?.Headers.ContentType?.MediaType;
        using var resp = await SendFollowingRedirectsAsync(
            new Uri(url),
            target =>
            {
                var req = new HttpRequestMessage(method, target);
                if (bodyBytes is not null)
                {
                    req.Content = new ByteArrayContent(bodyBytes);
                    if (!string.IsNullOrEmpty(mediaType)) req.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
                }
                ApplyEmbyAuthHeaders(req, config.Kind, deviceId, accessToken);
                return req;
            },
            token).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (allowRetryOn401 && !config.UseApiKey && !string.IsNullOrWhiteSpace(config.Username))
            {
                var (freshToken, freshUserId) = await EnsureEmbySessionAsync(config, forceReauth: true, token).ConfigureAwait(false);
                var retryUrl = url;
                const string usersMarker = "/Users/";
                var userStart = url.IndexOf(usersMarker, StringComparison.OrdinalIgnoreCase);
                if (userStart >= 0)
                {
                    var idStart = userStart + usersMarker.Length;
                    var idEnd = url.IndexOf('/', idStart);
                    if (idEnd > idStart) retryUrl = url[..idStart] + Uri.EscapeDataString(freshUserId) + url[idEnd..];
                }
                using var retryContent = bodyBytes is null ? null : new ByteArrayContent(bodyBytes);
                if (retryContent is not null && !string.IsNullOrWhiteSpace(mediaType)) retryContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
                return await SendEmbyJsonAsync(config, method, retryUrl, freshToken, retryContent, token, allowRetryOn401: false).ConfigureAwait(false);
            }
            throw new MediaServerAuthException(config.Id, $"{config.DisplayName} 认证已过期（{(int)resp.StatusCode}），请重新登录或更新 API Key。");
        }
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        return (JsonDocument.Parse(text), accessToken);
    }

    private async Task<MediaServerPage> BrowseEmbyJellyfinAsync(
        MediaServerConfig config, string? parentId, string? searchQuery, int startIndex, int limit, CancellationToken token)
    {
        var (accessToken, userId) = await EnsureEmbySessionAsync(config, forceReauth: false, token).ConfigureAwait(false);
        var baseUrl = TrimTrailingSlash(config.Address);
        var qs = new List<string>
        {
            "Recursive=true",
            "IncludeItemTypes=Movie,Series,Video,Audio",
            "Fields=Overview,ProductionYear,CommunityRating,MediaSources,RunTimeTicks,Path,ImageTags",
            "SortBy=DateCreated,SortName",
            "SortOrder=Descending",
            $"StartIndex={startIndex.ToString(CultureInfo.InvariantCulture)}",
            $"Limit={limit.ToString(CultureInfo.InvariantCulture)}"
        };
        if (!string.IsNullOrWhiteSpace(parentId))
            qs.Add("ParentId=" + Uri.EscapeDataString(parentId));
        if (!string.IsNullOrWhiteSpace(searchQuery))
            qs.Add("SearchTerm=" + Uri.EscapeDataString(searchQuery.Trim()));

        var url = $"{baseUrl}/Users/{Uri.EscapeDataString(userId)}/Items?{string.Join('&', qs)}";
        var (doc, effectiveToken) = await SendEmbyJsonAsync(config, HttpMethod.Get, url, accessToken, null, token).ConfigureAwait(false);
        accessToken = effectiveToken;
        using var _docScope = doc;

        var total = ReadInt(doc.RootElement, "TotalRecordCount") ?? 0;
        var list = new List<MediaServerItem>();
        if (doc.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = ReadString(item, "Id");
                var title = ReadString(item, "Name");
                var type = ReadString(item, "Type");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title)) continue;
                var isSeries = type.Equals("Series", StringComparison.OrdinalIgnoreCase);
                var isFolder = type.Equals("Folder", StringComparison.OrdinalIgnoreCase) || type.Equals("CollectionFolder", StringComparison.OrdinalIgnoreCase);
                var isAudio = type.Equals("Audio", StringComparison.OrdinalIgnoreCase);
                var year = ReadInt(item, "ProductionYear");
                var rating = ReadDouble(item, "CommunityRating");
                var overview = ReadString(item, "Overview");
                var runtimeTicks = ReadLong(item, "RunTimeTicks") ?? 0;
                var sourceId = ExtractFirstMediaSourceId(item);
                var hasPrimary = item.TryGetProperty("ImageTags", out var imgTags) && imgTags.ValueKind == JsonValueKind.Object && imgTags.TryGetProperty("Primary", out _);
                var picture = hasPrimary ? BuildMediaServerPosterUri(config.Id, id) : string.Empty;

                list.Add(new MediaServerItem
                {
                    ServerId = config.Id,
                    ServerKind = config.Kind,
                    Id = id,
                    Title = title,
                    Overview = overview,
                    Picture = picture,
                    IsFolder = isFolder,
                    IsSeries = isSeries,
                    IsMusic = isAudio,
                    Year = year,
                    Rating = rating,
                    DurationMs = runtimeTicks > 0 ? runtimeTicks / 10_000 : 0,
                    MediaSourceId = sourceId,
                    PathOrUrl = BuildMediaServerItemUri(config.Id, id, sourceId, isAudio)
                });
            }
        }
        return new MediaServerPage(list, total, startIndex + list.Count < total, parentId ?? string.Empty, null);
    }

    private async Task<PlaybackRequest> CreateEmbyPlaybackRequestAsync(
        MediaServerConfig config, string itemId, string title, string subtitle, string picture,
        string? mediaSourceId, bool isAudio, CancellationToken token, bool verifyId = false)
    {
        var (accessToken, userId) = await EnsureEmbySessionAsync(config, forceReauth: false, token).ConfigureAwait(false);
        var baseUrl = TrimTrailingSlash(config.Address);
        var subtitles = new List<(string Address, string Extension)>();
        string? fileExt = null;

        // Fetch full item metadata to get exact MediaSourceId + external subtitles (SRT/ASS/VTT).
        try
        {
            var detailUrl = $"{baseUrl}/Users/{Uri.EscapeDataString(userId)}/Items/{Uri.EscapeDataString(itemId)}";
            var (doc, effectiveToken) = await SendEmbyJsonAsync(config, HttpMethod.Get, detailUrl, accessToken, null, token).ConfigureAwait(false);
            accessToken = effectiveToken;
            using var _ = doc;
            if (verifyId && ReadString(doc.RootElement, "Id") != itemId)
                throw new InvalidDataException("影视库中的文件标识已变化，请重新选择。");
            if (string.IsNullOrWhiteSpace(title)) title = ReadString(doc.RootElement, "Name");
            if (doc.RootElement.TryGetProperty("MediaSources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
            {
                var src = sources[0];
                mediaSourceId ??= ReadString(src, "Id");
                var container = ReadString(src, "Container");
                if (!string.IsNullOrWhiteSpace(container))
                    fileExt = "." + container.Split(',')[0].Trim().TrimStart('.');
                if (src.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in streams.EnumerateArray())
                    {
                        if (!ReadString(s, "Type").Equals("Subtitle", StringComparison.OrdinalIgnoreCase)) continue;
                        if (s.TryGetProperty("IsExternal", out var extProp) && extProp.ValueKind == JsonValueKind.True)
                        {
                            var idx = ReadInt(s, "Index");
                            var codec = ReadString(s, "Codec");
                            var subExt = codec.ToLowerInvariant() switch
                            {
                                "ass" or "ssa" => "ass",
                                "vtt" or "webvtt" => "vtt",
                                _ => "srt"
                            };
                            if (idx.HasValue && !string.IsNullOrEmpty(mediaSourceId))
                            {
                                var subUrl = $"{baseUrl}/Videos/{Uri.EscapeDataString(itemId)}/{Uri.EscapeDataString(mediaSourceId)}/Subtitles/{idx.Value.ToString(CultureInfo.InvariantCulture)}/Stream.{subExt}";
                                subtitles.Add((subUrl, "." + subExt));
                            }
                        }
                    }
                }
            }
        }
        catch (MediaServerAuthException) { throw; }
        catch (Exception ex) when (!verifyId && !token.IsCancellationRequested)
        { Diagnostics.Log($"Emby/Jellyfin 媒体元数据读取降级: {ex.GetType().Name}"); }

        var streamPath = isAudio
            ? $"{baseUrl}/Audio/{Uri.EscapeDataString(itemId)}/stream?static=true"
            : $"{baseUrl}/Videos/{Uri.EscapeDataString(itemId)}/stream?static=true";
        if (!string.IsNullOrWhiteSpace(mediaSourceId))
            streamPath += "&MediaSourceId=" + Uri.EscapeDataString(mediaSourceId);

        var headers = BuildEmbyStreamHeaders(config.Kind, accessToken);
        var request = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod,
            SiteKey = $"mediaserver:{config.Id}",
            VodId = itemId,
            Title = title,
            Subtitle = string.IsNullOrWhiteSpace(subtitle) ? config.DisplayName : subtitle,
            Picture = StripApiKeyFromUrl(picture),
            IsMusic = isAudio,
            HasFixedVideoTrack = !isAudio
        };
        try
        {
            token.ThrowIfCancellationRequested();
            request.Url = ProxyProtectedUrl(streamPath, headers, fileExt ?? (isAudio ? ".flac" : ".mkv"), useBoundedRanges: true);
            foreach (var (address, extension) in subtitles)
            {
                token.ThrowIfCancellationRequested();
                var proxied = ProxyProtectedUrl(address, headers, extension);
                if (Uri.TryCreate(proxied, UriKind.Absolute, out var subtitleUri)) request.Subtitles.Add(subtitleUri);
            }
            token.ThrowIfCancellationRequested();
            return request;
        }
        catch
        {
            ReleasePendingPlayback(request);
            throw;
        }
    }

    internal static string BuildMediaServerPosterUri(string serverId, string itemId) =>
        $"tv-mediaserver://poster/{Uri.EscapeDataString(serverId)}/{Uri.EscapeDataString(itemId)}";

    internal static bool TryParseMediaServerPosterUri(string? raw, out string serverId, out string itemId)
    {
        serverId = string.Empty;
        itemId = string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("tv-mediaserver", StringComparison.OrdinalIgnoreCase) ||
            !uri.IdnHost.Equals("poster", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            return false;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        serverId = Uri.UnescapeDataString(parts[0]);
        itemId = Uri.UnescapeDataString(parts[1]);
        return !string.IsNullOrWhiteSpace(serverId) && !string.IsNullOrWhiteSpace(itemId);
    }

    public async Task<byte[]?> FetchPosterAsync(string serverId, string itemId, CancellationToken token)
    {
        var config = await FindServerAsync(serverId, token).ConfigureAwait(false);
        if (config is null || config.Kind is not (MediaServerKind.Emby or MediaServerKind.Jellyfin)) return null;
        var baseUrl = TrimTrailingSlash(config.Address);
        if (!Uri.TryCreate($"{baseUrl}/Items/{Uri.EscapeDataString(itemId)}/Images/Primary?maxWidth=480&quality=88",
            UriKind.Absolute, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri))
            return null;

        const int maxPosterBytes = 8 * 1024 * 1024;
        var (accessToken, _) = await EnsureEmbySessionAsync(config, forceReauth: false, token).ConfigureAwait(false);
        var deviceId = await GetDeviceIdAsync(token).ConfigureAwait(false);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var tokenForAttempt = accessToken;
            using var resp = await SendFollowingRedirectsAsync(uri, target =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, target);
                ApplyEmbyAuthHeaders(req, config.Kind, deviceId, tokenForAttempt);
                req.Headers.TryAddWithoutValidation("Accept", "image/webp,image/jpeg,image/png,image/*;q=0.8");
                return req;
            }, token).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && attempt == 0 && !config.UseApiKey)
            {
                (accessToken, _) = await EnsureEmbySessionAsync(config, forceReauth: true, token).ConfigureAwait(false);
                continue;
            }
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength > maxPosterBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var memory = new MemoryStream(resp.Content.Headers.ContentLength is > 0 and <= maxPosterBytes
                ? (int)resp.Content.Headers.ContentLength.Value : 48 * 1024);
            var buffer = new byte[32 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > maxPosterBytes) return null;
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
        return null;
    }

    internal static string StripApiKeyFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
            return url ?? string.Empty;
        var kept = new List<string>();
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = pair.Split('=', 2)[0];
            if (key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("token", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(pair);
        }
        var builder = new UriBuilder(uri) { Query = string.Join('&', kept) };
        if (builder.Uri.IsDefaultPort) builder.Port = -1;
        return builder.Uri.AbsoluteUri;
    }

    private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(Uri origin, Func<Uri, HttpRequestMessage> createRequest, CancellationToken token)
    {
        var current = origin;
        for (var hop = 0; hop <= 5; hop++)
        {
            using var req = createRequest(current);
            if (!MediaRequestHeaders.SameOriginOrHttpsUpgrade(origin, current))
            {
                req.Headers.Authorization = null;
                req.Headers.Remove("X-Emby-Token");
                req.Headers.Remove("X-Emby-Authorization");
            }
            var resp = await _http.SendAsync(req, token).ConfigureAwait(false);
            if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } loc && hop < 5)
            {
                if (Uri.TryCreate(current, loc, out var next) && next.Scheme is "http" or "https" &&
                    !(current.Scheme == "https" && next.Scheme == "http"))
                {
                    if (req.Method.Method == "PROPFIND" && next.UserInfo.Length != 0)
                    {
                        resp.Dispose();
                        throw new HttpRequestException("WebDAV 重定向不能包含登录信息。");
                    }
                    if (!MediaRequestHeaders.SameOriginOrHttpsUpgrade(origin, next) && req.Content is not null)
                    {
                        resp.Dispose();
                        throw new HttpRequestException("拒绝将含请求体的认证请求重定向到其他源。");
                    }
                    resp.Dispose();
                    current = next;
                    continue;
                }
            }
            return resp;
        }
        throw new HttpRequestException("服务器重定向次数过多。");
    }

    private static Dictionary<string, string> BuildEmbyStreamHeaders(MediaServerKind kind, string accessToken) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["X-Emby-Token"] = accessToken,
        ["Authorization"] = kind == MediaServerKind.Jellyfin
            ? $"MediaBrowser Token=\"{accessToken}\""
            : $"MediaBrowser Client=\"LiuguangCinema\", Device=\"Windows\", Version=\"2.1.2\", Token=\"{accessToken}\""
    };

    private static void ApplyEmbyAuthHeaders(HttpRequestMessage req, MediaServerKind kind, string deviceId, string? accessToken)
    {
        var headerVal = $"MediaBrowser Client=\"LiuguangCinema\", Device=\"Windows\", DeviceId=\"{deviceId}\", Version=\"2.1.2\"";
        if (!string.IsNullOrEmpty(accessToken))
        {
            headerVal += $", Token=\"{accessToken}\"";
            req.Headers.TryAddWithoutValidation("X-Emby-Token", accessToken);
        }
        req.Headers.TryAddWithoutValidation(kind == MediaServerKind.Jellyfin ? "Authorization" : "X-Emby-Authorization", headerVal);
        if (kind == MediaServerKind.Emby)
            req.Headers.TryAddWithoutValidation("Authorization", headerVal);
    }

    // -------------------------------------------------------------------------
    // WebDAV Implementation (RFC 4918)
    // -------------------------------------------------------------------------

    private async Task<MediaServerTestResult> TestWebDavAsync(MediaServerConfig config, string password, CancellationToken token)
    {
        var targetUri = BuildWebDavUri(config.Address, config.RootPath);
        using var resp = await SendWebDavPropfindAsync(targetUri, config.Username, password, depth: "0", token).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var isDigest = resp.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase));
            var hint = isDigest
                ? "WebDAV 认证失败（服务器要求 Digest 认证，请确认是否开启 Basic 认证或检查密码）。"
                : "WebDAV 用户名或密码错误（401/403），请核对凭据。";
            throw new MediaServerAuthException(config.Id, hint);
        }
        if ((int)resp.StatusCode is 207 or >= 200 and < 300)
            return new MediaServerTestResult(true, $"WebDAV 连接成功：{targetUri.Host}{(targetUri.IsDefaultPort ? "" : ":" + targetUri.Port)}");

        // Some WebDAV servers reject Depth: 0 on virtual roots — retry Depth: 1.
        if (resp.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
        {
            using var fallback = await SendWebDavPropfindAsync(targetUri, config.Username, password, depth: "1", token).ConfigureAwait(false);
            if ((int)fallback.StatusCode is 207 or >= 200 and < 300)
                return new MediaServerTestResult(true, $"WebDAV 连接成功：{targetUri.Host}");
        }
        return new MediaServerTestResult(false, $"WebDAV 返回 HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})，请确认路径为有效的 WebDAV 入口。");
    }

    private async Task<MediaServerPage> BrowseWebDavAsync(
        MediaServerConfig config, string? relativePath, string? searchQuery, int startIndex, int limit, CancellationToken token)
    {
        var password = SecretStore.Unprotect(config.ProtectedSecret);
        var effectiveRel = string.IsNullOrWhiteSpace(relativePath) ? NormalizeRelativeWebDavPath(config.RootPath) : NormalizeRelativeWebDavPath(relativePath);
        var dirUri = BuildWebDavUri(config.Address, effectiveRel);

        using var resp = await SendWebDavPropfindAsync(dirUri, config.Username, password, depth: "1", token).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MediaServerAuthException(config.Id, $"{config.DisplayName} WebDAV 认证失效，请重新检查账号密码。");
        if ((int)resp.StatusCode != 207 && !resp.IsSuccessStatusCode)
            throw new IOException($"读取 WebDAV 目录失败（HTTP {(int)resp.StatusCode}）。");

        var xmlText = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var entries = ParseWebDavMultistatus(config, dirUri, xmlText);

        var filtered = entries.Where(item =>
            string.IsNullOrWhiteSpace(searchQuery) ||
            item.Title.Contains(searchQuery.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        var total = filtered.Count;
        var pageItems = filtered.Skip(startIndex).Take(limit).ToArray();
        var rootRel = NormalizeRelativeWebDavPath(config.RootPath);
        string? parentPath = null;
        if (!string.Equals(effectiveRel, rootRel, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(effectiveRel))
        {
            var lastSlash = effectiveRel.LastIndexOf('/');
            parentPath = lastSlash > 0 ? effectiveRel[..lastSlash] : rootRel;
        }

        return new MediaServerPage(pageItems, total, startIndex + pageItems.Length < total, effectiveRel, parentPath);
    }

    private Task<HttpResponseMessage> SendWebDavPropfindAsync(Uri targetUri, string username, string password, string depth, CancellationToken token)
    {
        const string propfindBody = """
            <?xml version="1.0" encoding="utf-8"?>
            <D:propfind xmlns:D="DAV:">
              <D:prop>
                <D:displayname/>
                <D:resourcetype/>
                <D:getcontentlength/>
                <D:getcontenttype/>
                <D:getlastmodified/>
              </D:prop>
            </D:propfind>
            """;
        return SendFollowingRedirectsAsync(targetUri, target =>
        {
            var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), target);
            req.Headers.TryAddWithoutValidation("Depth", depth);
            if (!string.IsNullOrWhiteSpace(username))
            {
                var raw = Encoding.UTF8.GetBytes($"{username.Trim()}:{password}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(raw));
            }
            req.Content = new StringContent(propfindBody, Encoding.UTF8, "application/xml");
            return req;
        }, token);
    }

    internal static List<MediaServerItem> ParseWebDavMultistatus(MediaServerConfig config, Uri directoryUri, string xml)
    {
        using var textReader = new StringReader(xml);
        using var xmlReader = XmlReader.Create(textReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        var doc = XDocument.Load(xmlReader);
        var dirNormPath = NormalizeDecodedPath(directoryUri.AbsolutePath);
        var baseRootPath = Uri.TryCreate(config.Address, UriKind.Absolute, out var baseUri)
            ? NormalizeDecodedPath(baseUri.AbsolutePath) : "/";

        var folders = new List<MediaServerItem>();
        var files = new List<MediaServerItem>();
        var subtitleMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // First pass: collect entries + same-directory subtitle files for automatic attachment.
        var rawItems = new List<(Uri FullUri, string DecodedPath, string Name, bool IsDir, long Size)>();
        foreach (var response in doc.Descendants().Where(e => e.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase)))
        {
            var href = response.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            if (string.IsNullOrEmpty(href)) continue;
            if (!Uri.TryCreate(directoryUri, href, out var fullUri) || fullUri.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(fullUri.UserInfo) || !MediaRequestHeaders.SameOrigin(directoryUri, fullUri)) continue;
            var decodedPath = NormalizeDecodedPath(fullUri.AbsolutePath);
            if (string.Equals(decodedPath, dirNormPath, StringComparison.OrdinalIgnoreCase)) continue; // Skip self directory

            var prop = response.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("prop", StringComparison.OrdinalIgnoreCase));
            var isCollection = prop?.Descendants().Any(e => e.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase)) == true
                || href.EndsWith('/');
            var displayName = prop?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("displayname", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            var leafName = ExtractLeafName(decodedPath);
            var name = !string.IsNullOrWhiteSpace(displayName) && !displayName.Contains('/') ? displayName : leafName;
            if (string.IsNullOrWhiteSpace(name)) continue;

            long size = 0;
            var lenText = prop?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("getcontentlength", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            _ = long.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out size);

            if (!isCollection)
            {
                var ext = Path.GetExtension(name);
                if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".ssa", StringComparison.OrdinalIgnoreCase) || ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = Path.GetFileNameWithoutExtension(name);
                    if (!subtitleMap.TryGetValue(stem, out var list)) { list = []; subtitleMap[stem] = list; }
                    list.Add(fullUri.AbsoluteUri);
                    continue;
                }
                if (!LocalMediaService.IsSupportedMedia(name)) continue;
            }
            rawItems.Add((fullUri, decodedPath, name, isCollection, size));
            if (rawItems.Count >= MaxWebDavScanEntries) break;
        }

        foreach (var (fullUri, decodedPath, name, isDir, size) in rawItems)
        {
            if (isDir)
            {
                var relPath = decodedPath.StartsWith(baseRootPath, StringComparison.OrdinalIgnoreCase)
                    ? decodedPath[baseRootPath.Length..].Trim('/')
                    : decodedPath.Trim('/');
                folders.Add(new MediaServerItem
                {
                    ServerId = config.Id,
                    ServerKind = MediaServerKind.WebDav,
                    Id = relPath,
                    Title = name,
                    Subtitle = "文件夹",
                    IsFolder = true,
                    PathOrUrl = relPath
                });
            }
            else
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                var isMusic = AudioMedia.IsAudio(name);
                var ext = Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
                var meta = size > 0 ? $"{MediaServerItem.FormatSize(size)} · {ext}" : ext;
                subtitleMap.TryGetValue(stem, out var subs);
                files.Add(new MediaServerItem
                {
                    ServerId = config.Id,
                    ServerKind = MediaServerKind.WebDav,
                    Id = fullUri.AbsoluteUri,
                    Title = stem,
                    Subtitle = meta,
                    IsFolder = false,
                    IsMusic = isMusic,
                    SizeBytes = size,
                    PathOrUrl = fullUri.AbsoluteUri,
                    SubtitleUrls = subs is not null ? subs.ToArray() : []
                });
            }
        }

        folders.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        files.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        folders.AddRange(files);
        return folders;
    }

    private async Task<PlaybackRequest> CreateWebDavPlaybackRequestAsync(MediaServerConfig config, MediaServerItem item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.ServerId != config.Id || item.ServerKind != MediaServerKind.WebDav ||
            !Uri.TryCreate(config.Address, UriKind.Absolute, out var origin) || !MediaRequestHeaders.IsHttpAddress(origin) ||
            !Uri.TryCreate(item.PathOrUrl, UriKind.Absolute, out var media) ||
            !MediaRequestHeaders.IsHttpAddress(media) || !MediaRequestHeaders.SameOrigin(origin, media))
            throw new InvalidDataException("WebDAV 文件与当前服务器不匹配。");
        var password = SecretStore.Unprotect(config.ProtectedSecret);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(config.Username))
        {
            var raw = Encoding.UTF8.GetBytes($"{config.Username.Trim()}:{password}");
            headers["Authorization"] = "Basic " + Convert.ToBase64String(raw);
        }
        var ext = Path.GetExtension(Uri.UnescapeDataString(media.AbsolutePath));
        var proxiedUrl = _cloud is null ? item.PathOrUrl : await _cloud.ProxyWebDavAsync(
            new CloudPlayResult(item.PathOrUrl, headers, FileExtension: string.IsNullOrEmpty(ext) ? null : ext), token).ConfigureAwait(false);
        var request = new PlaybackRequest
        {
            Kind = PlaybackKind.Vod,
            SiteKey = $"mediaserver:{config.Id}",
            VodId = item.PathOrUrl,
            Title = item.Title,
            Subtitle = $"{config.DisplayName} · {item.Subtitle}",
            Url = proxiedUrl,
            IsMusic = item.IsMusic,
            IsDiscImage = IsoMediaReader.IsIsoPath(item.PathOrUrl),
            HasFixedVideoTrack = !item.IsMusic
        };
        try
        {
            foreach (var subUrl in item.SubtitleUrls)
            {
                token.ThrowIfCancellationRequested();
                if (!Uri.TryCreate(subUrl, UriKind.Absolute, out var su) || !MediaRequestHeaders.IsHttpAddress(su) ||
                    !MediaRequestHeaders.SameOrigin(origin, su)) continue;
                var subExt = Path.GetExtension(Uri.UnescapeDataString(su.AbsolutePath));
                var proxiedSub = ProxyProtectedUrl(subUrl, headers, subExt);
                if (Uri.TryCreate(proxiedSub, UriKind.Absolute, out var subUri)) request.Subtitles.Add(subUri);
            }
            token.ThrowIfCancellationRequested();
            return request;
        }
        catch
        {
            ReleasePendingPlayback(request);
            throw;
        }
    }

    // After handoff the player owns these local aliases and its ordinary
    // playback teardown releases them. Before then a cancelled opener owns them.
    internal void ReleasePendingPlayback(PlaybackRequest request)
    {
        if (_cloud == null) return;
        _cloud.ReleaseMedia(request.Url);
        foreach (var subtitle in request.Subtitles)
            if (subtitle.IsAbsoluteUri) _cloud.ReleaseMedia(subtitle.AbsoluteUri);
    }

    internal static Uri BuildWebDavUri(string baseAddress, string? relativePath)
    {
        if (!Uri.TryCreate(baseAddress.Trim(), UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("WebDAV 地址必须以 http:// 或 https:// 开头。");
        if (baseUri.UserInfo.Length > 0)
            throw new InvalidDataException("请从 WebDAV 地址中移除登录信息，改用用户名和密码栏。");

        var basePath = NormalizeDecodedPath(baseUri.AbsolutePath);
        var rel = NormalizeRelativeWebDavPath(relativePath);
        var combined = string.IsNullOrEmpty(rel)
            ? basePath
            : basePath.TrimEnd('/') + "/" + rel;
        var encodedSegments = combined.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var encodedPath = "/" + string.Join('/', encodedSegments);
        if (!encodedPath.EndsWith('/')) encodedPath += "/";

        var builder = new UriBuilder(baseUri) { Path = encodedPath, Query = string.Empty, Fragment = string.Empty };
        return builder.Uri;
    }

    private static string NormalizeRelativeWebDavPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(segments.Length);
        foreach (var raw in segments)
        {
            var segment = raw.Trim();
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..") { if (safe.Count > 0) safe.RemoveAt(safe.Count - 1); continue; }
            if (segment.Any(ch => ch < 0x20 || ch == 0x7F)) continue;
            safe.Add(segment);
        }
        return string.Join('/', safe);
    }

    private static string NormalizeDecodedPath(string rawPath)
    {
        var unescaped = Uri.UnescapeDataString(rawPath ?? "/");
        if (!unescaped.StartsWith('/')) unescaped = "/" + unescaped;
        return unescaped.Length > 1 ? unescaped.TrimEnd('/') : "/";
    }

    private static string ExtractLeafName(string decodedPath)
    {
        var trimmed = decodedPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    // -------------------------------------------------------------------------
    // NAS (SMB / UNC / Mapped Drive) Implementation
    // -------------------------------------------------------------------------

    private static async Task<MediaServerTestResult> TestNasAsync(MediaServerConfig config, string password, CancellationToken token)
    {
        var target = CombineNasPath(config.Address, config.RootPath);
        await NasShareConnector.EnsureConnectedAsync(config.Id, target, config.Username, password, token).ConfigureAwait(false);
        var sampleCount = await Task.Run(() =>
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, ReturnSpecialDirectories = false };
            return Directory.EnumerateFileSystemEntries(target, "*", options).Take(100).Count();
        }, token).ConfigureAwait(false);
        return new MediaServerTestResult(true, $"NAS 共享连通正常（当前目录可见 {sampleCount}{(sampleCount >= 100 ? "+" : "")} 项）");
    }

    private static async Task<MediaServerPage> BrowseNasAsync(
        MediaServerConfig config, string? currentFolder, string? searchQuery, int startIndex, int limit, CancellationToken token)
    {
        var password = SecretStore.Unprotect(config.ProtectedSecret);
        var rootPath = CombineNasPath(config.Address, config.RootPath);
        var targetPath = string.IsNullOrWhiteSpace(currentFolder) ? rootPath : NasShareConnector.NormalizePath(currentFolder);
        if (!NasShareConnector.IsPathWithinRoot(targetPath, rootPath))
            targetPath = rootPath;

        await NasShareConnector.EnsureConnectedAsync(config.Id, targetPath, config.Username, password, token).ConfigureAwait(false);

        var (items, total) = await Task.Run(() =>
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
            };
            var query = searchQuery?.Trim();
            var folders = new List<MediaServerItem>();
            var files = new List<MediaServerItem>();

            foreach (var dir in Directory.EnumerateDirectories(targetPath, "*", options).Take(MaxNasScanEntries))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!string.IsNullOrEmpty(query) && !name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                folders.Add(new MediaServerItem
                {
                    ServerId = config.Id,
                    ServerKind = MediaServerKind.Nas,
                    Id = dir,
                    Title = name,
                    Subtitle = "文件夹",
                    IsFolder = true,
                    PathOrUrl = dir
                });
            }

            foreach (var file in Directory.EnumerateFiles(targetPath, "*", options).Where(LocalMediaService.IsSupportedMedia).Take(MaxNasScanEntries))
            {
                var title = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(query) && !title.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                long size = 0;
                try { size = new FileInfo(file).Length; } catch { }
                var ext = Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
                files.Add(new MediaServerItem
                {
                    ServerId = config.Id,
                    ServerKind = MediaServerKind.Nas,
                    Id = file,
                    Title = title,
                    Subtitle = size > 0 ? $"{MediaServerItem.FormatSize(size)} · {ext}" : ext,
                    IsFolder = false,
                    IsMusic = AudioMedia.IsAudio(file),
                    SizeBytes = size,
                    PathOrUrl = file
                });
            }

            folders.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            files.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            folders.AddRange(files);
            var totalCount = folders.Count;
            var slice = folders.Skip(startIndex).Take(limit).ToArray();
            return (slice, totalCount);
        }, token).ConfigureAwait(false);

        string? parentPath = null;
        if (!targetPath.Equals(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parent) && NasShareConnector.IsPathWithinRoot(parent, rootPath))
                parentPath = parent;
        }
        return new MediaServerPage(items, total, startIndex + items.Length < total, targetPath, parentPath);
    }

    private static async Task<PlaybackRequest> CreateNasPlaybackRequestAsync(MediaServerConfig config, MediaServerItem item, CancellationToken token)
    {
        var password = SecretStore.Unprotect(config.ProtectedSecret);
        var filePath = NasShareConnector.NormalizePath(item.PathOrUrl);
        if (!WithinNasRoot(config, filePath)) throw new InvalidDataException("文件不在当前 NAS 的已选目录内。");
        var dir = Path.GetDirectoryName(filePath) ?? config.Address;
        await NasShareConnector.EnsureConnectedAsync(config.Id, dir, config.Username, password, token).ConfigureAwait(false);
        var request = LocalMediaService.CreateRequest(filePath);
        request.SiteKey = $"mediaserver:{config.Id}";
        request.Subtitle = $"{config.DisplayName} · {request.Subtitle}";
        return request;
    }

    internal static string CombineNasPath(string address, string? rootSubpath)
    {
        var basePath = NasShareConnector.NormalizePath(address);
        if (string.IsNullOrWhiteSpace(rootSubpath)) return basePath;
        var sub = rootSubpath.Trim().Replace('/', '\\').Trim('\\');
        if (string.IsNullOrEmpty(sub)) return basePath;
        if (Path.IsPathRooted(sub) || sub.Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(seg => seg == ".."))
            throw new InvalidDataException("NAS 子路径不允许包含越界或绝对路径段。");
        var combined = NasShareConnector.NormalizePath(Path.Combine(basePath, sub));
        if (!NasShareConnector.IsPathWithinRoot(combined, basePath))
            throw new InvalidDataException("NAS 子路径不允许越界访问共享根目录之外的路径。");
        return combined;
    }

    // -------------------------------------------------------------------------
    // Helpers & Persistence
    // -------------------------------------------------------------------------

    private string ProxyProtectedUrl(string url, IReadOnlyDictionary<string, string> headers, string? fileExtension = null, bool useBoundedRanges = false)
    {
        if (_cloud is null) return url;
        return _cloud.ProxyMedia(new CloudPlayResult(url, headers, FileExtension: fileExtension)
        {
            UseBoundedRanges = useBoundedRanges
        });
    }

    private static MediaServerConfig NormalizeConfig(MediaServerConfig input, string? plainSecret, string? plainAccessToken)
    {
        var copy = input.Copy();
        if (string.IsNullOrWhiteSpace(copy.Id)) copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = copy.Name.Trim();
        copy.Username = copy.Username.Trim();
        copy.RootPath = copy.RootPath.Trim();

        if (copy.Kind == MediaServerKind.Nas)
        {
            copy.Address = NasShareConnector.NormalizePath(copy.Address);
            if (string.IsNullOrWhiteSpace(copy.Address))
                throw new InvalidDataException("请填写有效的 NAS 共享路径（例如 \\\\192.168.1.10\\Movies 或 Z:\\Movies）。");
        }
        else
        {
            var rawUrl = copy.Address.Trim();
            if (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                rawUrl = "http://" + rawUrl;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host))
                throw new InvalidDataException("请输入有效的服务器地址（例如 http://192.168.1.10:8096）。");
            if (copy.Kind == MediaServerKind.WebDav && uri.UserInfo.Length > 0)
                throw new InvalidDataException("请从 WebDAV 地址中移除登录信息，改用用户名和密码栏。");
            copy.Address = uri.AbsoluteUri.TrimEnd('/');
        }

        if (plainSecret is not null)
            copy.ProtectedSecret = string.IsNullOrEmpty(plainSecret) ? string.Empty : SecretStore.Protect(plainSecret);
        if (plainAccessToken is not null)
            copy.ProtectedToken = string.IsNullOrEmpty(plainAccessToken) ? string.Empty : SecretStore.Protect(plainAccessToken);
        return copy;
    }

    private static string ResolveSecret(MediaServerConfig config, string? plainSecret) =>
        plainSecret is not null ? plainSecret : SecretStore.Unprotect(config.ProtectedSecret);

    private async Task<(string Token, string UserId)> PersistSessionTokenAsync(
        MediaServerConfig config, string userId, string accessToken, CancellationToken token)
    {
        await _configGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var list = (await ReadConfigsLockedAsync(token).ConfigureAwait(false)).ToList();
            var index = list.FindIndex(c => string.Equals(c.Id, config.Id, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || !SamePrincipal(list[index], config) || list[index].ProtectedSecret != config.ProtectedSecret ||
                !string.IsNullOrEmpty(list[index].UserId) && list[index].UserId != userId)
                throw new MediaServerAuthException(config.Id, "影视库账号已更改，请重新打开。");
            var latest = list[index];
            if (latest.ProtectedToken != config.ProtectedToken && !string.IsNullOrEmpty(latest.ProtectedToken))
            {
                // A concurrent refresh won. Never replace it with an older reply.
                accessToken = SecretStore.Unprotect(latest.ProtectedToken);
            }
            else
            {
                latest = list[index] = latest.Copy();
                latest.UserId = userId;
                latest.ProtectedToken = SecretStore.Protect(accessToken);
                await WriteConfigsLockedAsync(list, token).ConfigureAwait(false);
            }
            config.UserId = userId;
            config.ProtectedToken = latest.ProtectedToken;
            return (accessToken, userId);
        }
        finally { _configGate.Release(); }
    }

    private async Task<List<MediaServerConfig>> ReadConfigsLockedAsync(CancellationToken token)
    {
        if (_cachedConfigs is not null) return _cachedConfigs;
        var json = await _database.GetSettingAsync(ConfigSettingKey, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            _cachedConfigs = [];
            return _cachedConfigs;
        }
        try
        {
            _cachedConfigs = JsonSerializer.Deserialize<List<MediaServerConfig>>(json, JsonUtil.Options) ?? [];
        }
        catch (JsonException)
        {
            _cachedConfigs = [];
        }
        return _cachedConfigs;
    }

    private async Task WriteConfigsLockedAsync(List<MediaServerConfig> configs, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(configs, JsonUtil.Options);
        await _database.SetSettingAsync(ConfigSettingKey, json, token).ConfigureAwait(false);
        _cachedConfigs = configs;
    }

    private async Task<string> GetDeviceIdAsync(CancellationToken token)
    {
        if (!string.IsNullOrEmpty(_deviceId)) return _deviceId;
        var saved = await _database.GetSettingAsync(DeviceIdSettingKey, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            _deviceId = saved;
            return saved;
        }
        var created = "lg-" + Guid.NewGuid().ToString("N")[..16];
        await _database.SetSettingAsync(DeviceIdSettingKey, created, token).ConfigureAwait(false);
        _deviceId = created;
        return created;
    }

    private static string TrimTrailingSlash(string url) => url.TrimEnd('/');

    private static string DescribeHttpError(HttpRequestException ex)
    {
        if (ex.StatusCode is { } code) return $"HTTP {(int)code}";
        if (ex.InnerException is System.Net.Sockets.SocketException sock) return $"网络不可达（{sock.SocketErrorCode}）";
        return ex.Message;
    }

    private static string ReadString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty : string.Empty;

    private static int? ReadInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i : null;

    private static long? ReadLong(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)
            ? l : null;

    private static double? ReadDouble(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : null;

    private static string? ExtractFirstMediaSourceId(JsonElement item)
    {
        if (item.TryGetProperty("MediaSources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
        {
            var id = ReadString(sources[0], "Id");
            if (!string.IsNullOrEmpty(id)) return id;
        }
        return null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _configGate.Dispose();
    }
}
