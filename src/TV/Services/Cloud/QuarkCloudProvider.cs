using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TV.Services.Persistence;
using TV.Models;

namespace TV.Services.Cloud;

public sealed class QuarkCloudProvider : ICloudDriveProvider, IDisposable
{
    private readonly CloudHttpClient _http;
    internal CloudShareActions ShareActions { get; set; } = new();
    private readonly Func<CancellationToken, Task<string>> _credential;
    private readonly DatabaseService _database;
    private readonly string _api;
    private readonly string _home;
    private readonly CloudShareTokenCache _tokens = new();
    private readonly ConcurrentDictionary<string, string> _savedIds = new();
    internal void ClearSavedIds() => _savedIds.Clear();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private CookieContainer _jar = new(256, 128, 16_384);
    private readonly Uri _sharedOrigin;
    private readonly SemaphoreSlim _jarLock = new(1, 1);
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private long _persistEpoch;
    private string? _seed;
    private string _persisted = string.Empty;

    public QuarkCloudProvider(CloudHttpClient http, CloudProviderKind kind, Func<CancellationToken, Task<string>> credential, DatabaseService database)
    {
        _http = http;
        Kind = kind;
        _credential = credential;
        _database = database;
        _api = kind == CloudProviderKind.UC ? "https://pc-api.uc.cn/1/clouddrive/" : "https://drive-pc.quark.cn/1/clouddrive/";
        _home = kind == CloudProviderKind.UC ? "https://drive.uc.cn/" : "https://pan.quark.cn/";
        _sharedOrigin = new Uri(_home);
    }

    public void Dispose()
    {
        _saveLock.Dispose();
        _jarLock.Dispose();
        _persistLock.Dispose();
    }

    public CloudProviderKind Kind { get; }

    private string ClientQuery => Kind == CloudProviderKind.UC ? "pr=UCBrowser&fr=pc" : "pr=ucpro&fr=pc";
    public bool CanHandle(string url) => CloudShareLink.TryParse(url, out var link) && link.Provider == Kind;

    internal async Task SaveCredentialAsync(string credential, CancellationToken cancellationToken)
    {
        // Cookie rotation persists outside _jarLock. Serialize it with an explicit replacement.
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _jarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _database.SetSettingAsync(CredentialKey, SecretStore.Protect(credential), cancellationToken).ConfigureAwait(false);
                ResetCookieSession(credential);
                _savedIds.Clear();
                _tokens.Clear();
            }
            finally { _jarLock.Release(); }
        }
        finally { _persistLock.Release(); }
    }

    public async Task<CloudShare> GetShareAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!CloudShareLink.TryParse(url, out var link) || link.Provider != Kind)
            throw new ArgumentException("网盘分享链接格式无效。", nameof(url));
        var token = await GetShareTokenAsync(link.ShareId, link.Passcode, cancellationToken).ConfigureAwait(false);
        var files = new List<CloudFile>();
        var subtitles = new List<CloudFile>();
        await ListFilesAsync(link, "0", token, string.Empty, files, subtitles, 0, cancellationToken).ConfigureAwait(false);
        if (files.Count == 0) throw new InvalidDataException($"{Kind} 分享中没有可播放的媒体文件。");
        return new CloudShare
        {
            Provider = Kind,
            ShareId = link.ShareId,
            SourceUrl = url,
            Name = $"{Kind} 分享",
            Files = files.OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            SubtitleFiles = subtitles
        };
    }

    private Task<string> GetShareTokenAsync(string shareId, string passcode, CancellationToken cancellationToken) =>
        _tokens.GetAsync(shareId, passcode, async () =>
        {
            var result = await SendAsync(HttpMethod.Post, _api + "share/sharepage/token?" + ClientQuery, new { pwd_id = shareId, passcode }, string.Empty, CancellationToken.None).ConfigureAwait(false);
            EnsureSuccess(result, "分享令牌获取失败", account: false);
            var token = NestedString(result.Json, "data", "stoken");
            if (token.Length == 0) throw new InvalidDataException("分享不存在、已失效或需要提取码。");
            return token;
        }, cancellationToken);

    private async Task ListFilesAsync(CloudShareLink link, string folderId, string token, string parentName, List<CloudFile> files,
        List<CloudFile> subtitles, int depth, CancellationToken cancellationToken)
    {
        if (depth > 8 || files.Count >= 500) return;
        var page = 1;
        while (page <= 50 && files.Count < 500)
        {
            var url = _api + "share/sharepage/detail?" + ClientQuery + "&pwd_id=" + link.ShareId + "&stoken=" + Uri.EscapeDataString(token) + "&pdir_fid=" + Uri.EscapeDataString(folderId) + "&force=0&_page=" + page + "&_size=200&_sort=file_type:asc,file_name:asc";
            var result = await SendAsync(HttpMethod.Get, url, null, string.Empty, cancellationToken).ConfigureAwait(false);
            CloudAccountReply.CheckDirectory(Kind, result, account: false);
            var data = Property(result.Json, "data");
            var list = Property(data, "list");
            if (list.ValueKind != JsonValueKind.Array) break;
            var folders = new List<(string Id, string Name)>();
            foreach (var item in list.EnumerateArray())
            {
                var id = String(item, "fid");
                var name = String(item, "file_name");
                if (!CloudShareLink.IsIdentifier(id)) continue;
                if (Bool(item, "dir")) folders.Add((id, name));
                else if (CloudSubtitleFiles.IsSubtitle(name))
                {
                    if (subtitles.Count < 1000)
                        subtitles.Add(new CloudFile(Kind, link.ShareId, id, String(item, "share_fid_token"), name, Long(item, "size"), parentName, link.Passcode, ParentDirectoryId: folderId));
                }
                else if (IsMedia(item, name) && files.Count < 500)
                    files.Add(new CloudFile(Kind, link.ShareId, id, String(item, "share_fid_token"), name, Long(item, "size"), parentName, link.Passcode, ParentDirectoryId: folderId));
            }
            foreach (var folder in folders) await ListFilesAsync(link, folder.Id, token, folder.Name, files, subtitles, depth + 1, cancellationToken).ConfigureAwait(false);
            if (!CloudDirectoryPaging.HasMore(result.Json, page, list.GetArrayLength(), 200)) break;
            page++;
        }
    }

    public Task<CloudPlayResult> PlayAsync(CloudFile file, string quality, CancellationToken cancellationToken = default)
    {
        var height = quality.Contains("原画", StringComparison.OrdinalIgnoreCase) ? -1 :
            quality.EndsWith('p') && int.TryParse(quality.AsSpan(0, quality.Length - 1), out var resolution) ? resolution : 0;
        return PlayAsync(file, new QualityOption(quality, height), includeOriginalAlternatives: false, allowTranscodeFallback: false, cancellationToken);
    }

    public Task<CloudPlayResult> PlayAsync(CloudFile file, QualityOption quality, CancellationToken cancellationToken = default) =>
        PlayAsync(file, quality, includeOriginalAlternatives: true, allowTranscodeFallback: true, cancellationToken);

    private async Task<CloudPlayResult> PlayAsync(
        CloudFile file,
        QualityOption quality,
        bool includeOriginalAlternatives,
        bool allowTranscodeFallback,
        CancellationToken cancellationToken)
    {
        var cookie = await ReadSessionSeedAsync(cancellationToken).ConfigureAwait(false);
        var driveName = CloudAccountInfo.DisplayName(Kind);
        if (string.IsNullOrWhiteSpace(cookie)) throw new CloudAuthenticationException(Kind, $"{driveName}转码与原画需要扫码登录；公开分享浏览无需登录。");
        var savedId = file.ShareId == "drive"
            ? file.FileId
            : await SaveFileAsync(file, cookie, cancellationToken).ConfigureAwait(false);

        if (quality.RequestsOriginal)
            return await PlayOriginalAsync(file, savedId, cookie, includeOriginalAlternatives, allowTranscodeFallback, cancellationToken).ConfigureAwait(false);

        try
        {
            return await PlayTranscodedAsync(file, savedId, quality, cookie, cancellationToken).ConfigureAwait(false);
        }
        catch (UcTranscodeUnavailableException) when (allowTranscodeFallback && !quality.IsSpecific)
        {
            var media = await PlayOriginalAsync(file, savedId, cookie, includeOriginalAlternatives: false,
                allowTranscodeFallback: false, cancellationToken).ConfigureAwait(false);
            return media with
            {
                ResolvedQuality = new QualityOption("原画", -1) { IsOriginal = true },
                Notice = "UC 网盘暂无可用转码，已使用原画播放。"
            };
        }
    }

    private async Task<CloudPlayResult> PlayOriginalAsync(
        CloudFile file,
        string savedId,
        string cookie,
        bool includeOriginalAlternatives,
        bool allowTranscodeFallback,
        CancellationToken cancellationToken)
    {
        var driveName = CloudAccountInfo.DisplayName(Kind);
        string? rejectedUrl = null;
        try
        {
            DownloadLinkResult download;
            try
            {
                download = await GetDownloadUrlAsync(savedId, cookie, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (file.ShareId != "drive" && IsMissingFileError(ex.Message))
            {
                await InvalidateMissingFileAsync(file, cookie, savedId, cancellationToken).ConfigureAwait(false);
                throw new CloudShareDecisionException("转存文件已失效，请重新打开分享并确认是否再次转存。");
            }

            if (download.Url.Length == 0)
            {
                if (Kind == CloudProviderKind.UC && !CloudSubtitleFiles.IsSubtitle(file.Name))
                    throw new UcPlaybackRestrictionException(UcPlaybackRestriction.OriginalMessage);
                throw new InvalidDataException($"{driveName}未返回播放地址，请更换清晰度或重试。");
            }

            var downloadHeaders = MediaHeaders(download.Url, download.RequestCookie);
            if (Kind == CloudProviderKind.UC && !CloudSubtitleFiles.IsSubtitle(file.Name))
            {
                var probe = await _http.ProbeMediaAsync(download.Url, downloadHeaders, cancellationToken).ConfigureAwait(false);
                if (UcPlaybackRestriction.IsRestricted(probe, file.Name, file.Size))
                {
                    rejectedUrl = download.Url;
                    throw new UcPlaybackRestrictionException(UcPlaybackRestriction.OriginalMessage);
                }
            }

            var alternatives = includeOriginalAlternatives
                ? await ReadOptionalTranscodesAsync(savedId, cookie, cancellationToken).ConfigureAwait(false)
                : [];
            var contentType = Services.Playback.HlsManifest.RecognizeResponse("https://media.invalid/" + Uri.EscapeDataString(file.Name), null);
            return new CloudPlayResult(download.Url, downloadHeaders, contentType, CloudSubtitleFiles.Extension(file.Name))
            {
                AvailableQualities = includeOriginalAlternatives ? TranscodingOptions(alternatives) : null
            };
        }
        catch (UcPlaybackRestrictionException) when (allowTranscodeFallback)
        {
            try
            {
                var fallback = await PlayTranscodedAsync(file, savedId, new QualityOption("自动", 0), cookie, cancellationToken).ConfigureAwait(false);
                if (fallback.Url != rejectedUrl)
                    return fallback with { Notice = $"UC 网盘原画受限，已切换至 {fallback.ResolvedQuality?.Name ?? "可用转码"} 播放。" };
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not (CloudAuthenticationException or CloudShareDecisionException) &&
                ex is InvalidDataException or InvalidOperationException or HttpRequestException or NotSupportedException or OperationCanceledException)
            {
                Diagnostics.Log($"UC 原画受限后回退转码失败: {ex.GetType().Name}");
            }
            throw new UcPlaybackRestrictionException(UcPlaybackRestriction.PlaybackMessage);
        }
    }

    private async Task<CloudPlayResult> PlayTranscodedAsync(
        CloudFile file,
        string savedId,
        QualityOption quality,
        string cookie,
        CancellationToken cancellationToken)
    {
        TranscodeFetchResult fetched;
        try
        {
            fetched = await ReadTranscodesAsync(savedId, cookie, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (file.ShareId != "drive" && IsMissingFileError(ex.Message))
        {
            await InvalidateMissingFileAsync(file, cookie, savedId, cancellationToken).ConfigureAwait(false);
            throw new CloudShareDecisionException("转存文件已失效，请重新打开分享并确认是否再次转存。");
        }

        var variants = fetched.Variants;
        if (variants.Length == 0)
        {
            if (Kind == CloudProviderKind.UC) throw new UcTranscodeUnavailableException();
            throw new InvalidDataException($"{CloudAccountInfo.DisplayName(Kind)}未返回播放地址，请更换清晰度或重试。");
        }
        var candidates = variants.Where(item => item.Format.Matches(quality)).OrderByDescending(item => item.Format.Height)
            .ThenByDescending(item => item.Format.FrameRate);
        var options = TranscodingOptions(variants);
        var restricted = false;
        var unavailable = false;
        foreach (var transcoded in candidates.DistinctBy(item => item.Url))
        {
            var headers = MediaHeaders(transcoded.Url, fetched.RequestCookie);
            string? probedContentType = null;
            if (Kind == CloudProviderKind.UC)
            {
                var probe = await _http.ProbeMediaAsync(transcoded.Url, headers, cancellationToken).ConfigureAwait(false);
                if (UcPlaybackRestriction.IsRestricted(probe, file.Name))
                {
                    restricted = true;
                    continue;
                }
                if (probe.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    unavailable = true;
                    continue;
                }
                probedContentType = probe.ContentType;
            }
            var contentType = Services.Playback.HlsManifest.RecognizeResponse(transcoded.Url, probedContentType);
            return new CloudPlayResult(transcoded.Url, headers, contentType, CloudSubtitleFiles.Extension(file.Name))
            {
                AvailableVideoHeights = variants.Where(item => item.Format.Height > 0).Select(item => item.Format.Height).ToHashSet(),
                AvailableQualities = options,
                ResolvedQuality = options.FirstOrDefault(option => !option.RequestsOriginal && transcoded.Format.Matches(option))
            };
        }
        if (restricted) throw new UcPlaybackRestrictionException(UcPlaybackRestriction.PlaybackMessage);
        if (unavailable) throw new UcTranscodeUnavailableException();
        throw new NotSupportedException($"网盘未提供 {quality.Name}。");
    }

    private async Task InvalidateMissingFileAsync(CloudFile file, string cookie, string id, CancellationToken token)
    {
        var key = $"{AccountKey(cookie)}/{file.ShareId}/{file.FileId}";
        await _saveLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _savedIds.TryRemove(new(key, id));
            foreach (var suffix in new[] { key, $"{LegacyAccountKey(cookie)}/{file.ShareId}/{file.FileId}" })
            {
                var settingKey = $"cloud.saved.{Kind}.{suffix}";
                if (await _database.GetSettingAsync(settingKey, token).ConfigureAwait(false) == id)
                    await _database.DeleteSettingAsync(settingKey, token).ConfigureAwait(false);
            }
        }
        finally { _saveLock.Release(); }
    }

    private async Task<string> SaveFileAsync(CloudFile file, string cookie, CancellationToken cancellationToken)
    {
        var account = AccountKey(cookie);
        var key = $"{account}/{file.ShareId}/{file.FileId}";
        var settingKey = $"cloud.saved.{Kind}.{key}";
        if (_savedIds.TryGetValue(key, out var existing)) return existing;
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_savedIds.TryGetValue(key, out var cached)) return cached;
            var stored = await _database.GetSettingAsync(settingKey, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(stored))
            {
                // Older versions keyed saved copies by the complete cookie.
                var legacy = await _database.GetSettingAsync($"cloud.saved.{Kind}.{LegacyAccountKey(cookie)}/{file.ShareId}/{file.FileId}", cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(legacy) && CloudShareLink.IsIdentifier(legacy))
                {
                    stored = legacy;
                    await _database.SetSettingAsync(settingKey, legacy, cancellationToken).ConfigureAwait(false);
                }
            }
            if (!string.IsNullOrWhiteSpace(stored) && CloudShareLink.IsIdentifier(stored)) return _savedIds[key] = stored;
            var token = await GetShareTokenAsync(file.ShareId, file.Passcode, cancellationToken).ConfigureAwait(false);
            var permit = await ShareActions.ConfirmAsync(file, _database, settingKey, cancellationToken).ConfigureAwait(false);
            var dir = await EnsureSaveDirAsync(cookie, cancellationToken).ConfigureAwait(false);
            var body = new
            {
                fid_list = new[] { file.FileId },
                fid_token_list = new[] { file.FileToken },
                to_pdir_fid = dir,
                pwd_id = file.ShareId,
                stoken = token,
                pdir_fid = CloudShareLink.IsIdentifier(file.ParentDirectoryId) ? file.ParentDirectoryId : "0",
                scene = "link"
            };
            return await permit.SubmitOnceAsync(async () =>
            {
                var saved = await SendAsync(HttpMethod.Post, _api + "share/sharepage/save?" + ClientQuery, body, cookie, cancellationToken).ConfigureAwait(false);
                EnsureSuccess(saved, "转存失败");
                var taskId = NestedString(saved.Json, "data", "task_id");
                var id = SavedFileId(saved.Json);
                for (var attempt = 0; id.Length == 0 && attempt < 20 && taskId.Length > 0; attempt++)
                {
                    if (attempt > 0) await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    var task = await SendAsync(HttpMethod.Get, _api + "task?" + ClientQuery + "&task_id=" + Uri.EscapeDataString(taskId) + "&retry_index=" + attempt, null, cookie, cancellationToken).ConfigureAwait(false);
                    EnsureSuccess(task, "转存状态读取失败");
                    id = SavedFileId(task.Json);
                }
                if (id.Length == 0) throw CloudShareActions.CopyPermit.Uncertain();
                await _database.SetSettingAsync(settingKey, id, cancellationToken).ConfigureAwait(false);
                return _savedIds[key] = id;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _saveLock.Release(); }
    }

    internal static string SavedFileId(JsonElement root)
    {
        var ids = Property(Property(Property(root, "data"), "save_as"), "save_as_top_fids");
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0) return string.Empty;
        if (ids.GetArrayLength() != 1 || ids[0].ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            throw CloudShareActions.CopyPermit.Uncertain();
        var id = ids[0].ToString();
        return id != "0" && CloudShareLink.IsIdentifier(id) ? id : throw CloudShareActions.CopyPermit.Uncertain();
    }

    internal async Task<string?> FindSaveFolderAsync(string cookie, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? found = null;
        for (var page = 1; page <= 25; page++)
        {
            var root = await SendAsync(HttpMethod.Get, _api + "file/sort?" + ClientQuery +
                $"&pdir_fid=0&_page={page}&_size=200&_sort=file_type:asc,updated_at:desc", null, cookie, cancellationToken).ConfigureAwait(false);
            CloudAccountReply.CheckDirectory(Kind, root);
            var list = Property(Property(root.Json, "data"), "list");
            foreach (var item in list.EnumerateArray())
            {
                var id = String(item, "fid");
                var name = String(item, "file_name");
                if (!CloudShareLink.IsIdentifier(id) || id == "0" || !seen.Add(id) ||
                    string.IsNullOrWhiteSpace(name) || String(item, "pdir_fid") is not ("" or "0"))
                    throw new CloudShareDecisionException("网盘目录信息不完整，请先核对转存目录。");
                if (name != "流光影院") continue;
                if (!Bool(item, "dir") || found is not null)
                    throw new CloudShareDecisionException("网盘中有重名的“流光影院”项目，请先核对转存目录。");
                found = id;
            }
            if (!CloudDirectoryPaging.HasMore(root.Json, page, list.GetArrayLength(), 200, seen.Count)) return found;
        }
        throw new CloudShareDecisionException("网盘根目录未完整返回，已停止转存。");
    }

    private async Task<string> EnsureSaveDirAsync(string cookie, CancellationToken cancellationToken)
    {
        var existing = await FindSaveFolderAsync(cookie, cancellationToken).ConfigureAwait(false);
        if (existing is not null) return existing;
        var created = await SendAsync(HttpMethod.Post, _api + "file?" + ClientQuery, new { pdir_fid = "0", file_name = "流光影院", dir_path = "", dir_init_lock = false }, cookie, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(created, "创建播放目录失败");
        var body = Property(created.Json, "data");
        var id = String(body, "fid");
        if (!CloudShareLink.IsIdentifier(id) || id == "0" || String(body, "pdir_fid") is not ("" or "0") ||
            String(body, "file_name") is not ("" or "流光影院") || body.TryGetProperty("dir", out _) && !Bool(body, "dir"))
            throw new CloudShareDecisionException("网盘未能确认播放目录，请先在网盘中核实。");
        return id;
    }

    private async Task<TranscodedVideo[]> ReadOptionalTranscodesAsync(string fileId, string cookie, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1600));
        try { return (await ReadTranscodesAsync(fileId, cookie, budget.Token).ConfigureAwait(false)).Variants; }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            return [];
        }
    }

    private async Task<TranscodeFetchResult> ReadTranscodesAsync(string fileId, string cookie, CancellationToken cancellationToken)
    {
        const string resolutions = "normal,low,high,super,2k,4k";
        var projectUrl = Kind == CloudProviderKind.Quark
            ? "https://drive.quark.cn/1/clouddrive/file/v2/play/project?pr=ucpro&fr=pc"
            : _api + "file/v2/play/project?pr=UCBrowser&fr=pc";
        var (result, requestCookie) = await SendAuthenticatedAsync(
            HttpMethod.Post,
            projectUrl,
            new { fid = fileId, resolutions, supports = "fmp4_av,m3u8,dolby_vision" },
            cookie,
            cancellationToken).ConfigureAwait(false);

        var parsed = ParseTranscodes(fileId, result.Json);
        if (Kind == CloudProviderKind.UC && HasUcRestriction(result))
            throw new UcPlaybackRestrictionException(UcPlaybackRestriction.PlaybackMessage);
        CloudAccountReply.Check(Kind, result);
        if ((int)result.StatusCode is 400 or 404 or 405 or >= 500 ||
            String(result.Json, "message").Contains("plf_invalid", StringComparison.OrdinalIgnoreCase) ||
            parsed.Length == 0)
        {
            (result, requestCookie) = await SendAuthenticatedAsync(
                HttpMethod.Post,
                _api + "file/v2/play?" + ClientQuery,
                new { fid = fileId, resolutions, supports = "fmp4" },
                cookie,
                cancellationToken).ConfigureAwait(false);
            if (Kind == CloudProviderKind.UC && HasUcRestriction(result))
                throw new UcPlaybackRestrictionException(UcPlaybackRestriction.PlaybackMessage);
            EnsureSuccess(result, "转码播放失败");
            parsed = ParseTranscodes(fileId, result.Json);
        }
        else
        {
            EnsureSuccess(result, "转码播放失败");
        }

        return new TranscodeFetchResult(parsed, requestCookie);
    }

    private TranscodedVideo[] ParseTranscodes(string fileId, JsonElement root) =>
        CloudPlayerReply.Transcodes(Kind, fileId, root).OrderByDescending(row => row.Bitrate)
            .Select(row => new TranscodedVideo(row.Url, row.Format)).ToArray();
    private static IReadOnlyList<QualityOption> TranscodingOptions(TranscodedVideo[] variants) =>
        [new QualityOption("原画", -1) { IsOriginal = true }, .. VideoFormat.ToOptions(variants.Select(item => item.Format), markHighestOriginal: false)];

    private sealed record TranscodedVideo(string Url, VideoFormat Format);
    private sealed record TranscodeFetchResult(TranscodedVideo[] Variants, string RequestCookie);
    private sealed record DownloadLinkResult(string Url, string RequestCookie);
    private sealed class UcTranscodeUnavailableException() : InvalidOperationException("UC 网盘暂无可用转码，请尝试原画或其他线路。");

    private async Task<DownloadLinkResult> GetDownloadUrlAsync(string fileId, string cookie, CancellationToken cancellationToken)
    {
        var downloadApi = Kind == CloudProviderKind.Quark ? "https://drive.quark.cn/1/clouddrive/" : _api;
        var query = ClientQuery;
        var body = new { fids = new[] { fileId } };
        var issuer = downloadApi + "file/download?" + query;
        var (result, requestCookie) = await SendAuthenticatedAsync(HttpMethod.Post, issuer, body, cookie, cancellationToken).ConfigureAwait(false);
        if (Kind == CloudProviderKind.Quark && (int)result.StatusCode is 404 or 405 or >= 500)
        {
            issuer = _api + "file/download?" + query;
            (result, requestCookie) = await SendAuthenticatedAsync(HttpMethod.Post, issuer, body, cookie, cancellationToken).ConfigureAwait(false);
        }
        if (Kind == CloudProviderKind.Quark && (int)result.StatusCode is 400 or >= 500)
        {
            issuer = _api + "file/download?" + query + "&uc_param_str=";
            (result, requestCookie) = await SendAuthenticatedAsync(HttpMethod.Post, issuer, new { fids = fileId }, cookie, cancellationToken).ConfigureAwait(false);
        }
        if (Kind == CloudProviderKind.UC && HasUcRestriction(result))
            throw new UcPlaybackRestrictionException(UcPlaybackRestriction.OriginalMessage);
        EnsureSuccess(result, "原画地址获取失败");
        var resolved = CloudPlayerReply.Download(Kind, fileId, result.Json);
        var mediaCookie = resolved.Length > 0
            ? CloudMediaCredentials.DownloadCookie(Kind, new Uri(issuer), new Uri(resolved), requestCookie, result.Cookies)
            : string.Empty;
        return new DownloadLinkResult(resolved, mediaCookie);
    }

    private static bool HasUcRestriction(CloudHttpResult result) =>
        result.StatusCode != HttpStatusCode.Unauthorized &&
        (result.StatusCode == HttpStatusCode.Forbidden ||
         UcPlaybackRestriction.HasRestrictionMarker(String(result.Json, "code")) ||
         UcPlaybackRestriction.HasRestrictionMarker(String(result.Json, "message")) ||
         UcPlaybackRestriction.HasRestrictionMarker(String(result.Json, "msg")));

    private Dictionary<string, string> MediaHeaders(string url, string cookie) =>
        HeadersForCookie(CloudMediaCredentials.CanSendCookie(Kind, new Uri(url)) ? cookie : string.Empty);

    private Dictionary<string, string> HeadersForCookie(string cookieHeader)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = Kind == CloudProviderKind.UC ? CloudHttpClient.DefaultUserAgent :
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) quark-cloud-drive/2.5.20 Chrome/100.0.4896.160 Electron/18.3.5.4-b478491100 Safari/537.36 Channel/pckk_other_ch",
            ["Referer"] = _home,
            ["Origin"] = _home.TrimEnd('/')
        };
        if (!string.IsNullOrWhiteSpace(cookieHeader)) headers["Cookie"] = cookieHeader;
        return headers;
    }

    private string CredentialKey => Kind == CloudProviderKind.Quark ? "cloud.quarkCookie" : "cloud.ucCookie";

    public async Task<bool> VerifyCookieAsync(CancellationToken cancellationToken = default)
    {
        var cookie = await ReadSessionSeedAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cookie)) return false;
        var result = await SendAsync(HttpMethod.Get, _api + "file/sort?" + ClientQuery + "&pdir_fid=0&_page=1&_size=1",
            null, cookie, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.CheckDirectory(Kind, result);
        return true;
    }

    public async Task<CloudDriveListing> ListFolderAsync(string folderId, string path, int page, CancellationToken cancellationToken = default)
    {
        var cookie = await ReadSessionSeedAsync(cancellationToken).ConfigureAwait(false);
        if (cookie.Length == 0) throw new CloudAuthenticationException(Kind, $"{CloudAccountInfo.DisplayName(Kind)}需要扫码登录。");
        page = Math.Max(1, page);
        var result = await SendAsync(HttpMethod.Get, _api + "file/sort?" + ClientQuery + "&pdir_fid=" + Uri.EscapeDataString(folderId) +
            "&_page=" + page + "&_size=100&_sort=file_type:asc,file_name:asc", null, cookie, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.CheckDirectory(Kind, result);
        return ReadDriveListing(result, folderId, path, page);
    }

    public async Task<CloudDriveListing> SearchFolderAsync(string keyword, int page, CancellationToken cancellationToken = default)
    {
        var cookie = await ReadSessionSeedAsync(cancellationToken).ConfigureAwait(false);
        if (cookie.Length == 0) throw new CloudAuthenticationException(Kind, $"{CloudAccountInfo.DisplayName(Kind)}需要扫码登录。");
        if (string.IsNullOrWhiteSpace(keyword)) return new CloudDriveListing([], false);
        page = Math.Max(1, page);
        var result = await SendAsync(HttpMethod.Get, _api + "file/search?" + ClientQuery + "&q=" + Uri.EscapeDataString(keyword.Trim()) +
            "&_page=" + page + "&_size=100&_sort=file_type:asc,updated_at:desc", null, cookie, cancellationToken).ConfigureAwait(false);
        CloudAccountReply.CheckDirectory(Kind, result);
        return ReadDriveListing(result, "0", "/", page);
    }

    private CloudDriveListing ReadDriveListing(CloudHttpResult result, string parentId, string path, int page)
    {
        var data = Property(result.Json, "data");
        var list = Property(data, "list");
        if (list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("网盘未返回有效的文件目录。");
        var items = new List<CloudDriveItem>();
        foreach (var item in list.EnumerateArray())
        {
            var id = String(item, "fid");
            var name = String(item, "file_name");
            if (id.Length == 0 || name.Length == 0) continue;
            var parent = String(item, "pdir_fid") is { Length: > 0 } value ? value : parentId;
            var itemPath = String(item, "file_path") is { Length: > 0 } savedPath ? savedPath : JoinPath(path, name);
            var updated = Long(item, "updated_at");
            DateTimeOffset? modified = updated > 0 ? updated > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(updated) : DateTimeOffset.FromUnixTimeSeconds(updated) : null;
            items.Add(new CloudDriveItem(Kind, id, parent, name, itemPath, Long(item, "size"), Bool(item, "dir"), modified));
        }
        return new CloudDriveListing(items, CloudDirectoryPaging.HasMore(result.Json, page, list.GetArrayLength()));
    }

    private static string JoinPath(string parent, string name) => (parent.Length == 0 ? "/" : parent).TrimEnd('/') + "/" + name;

    private static string AccountKey(string cookie) => StableToken(cookie) is { Length: > 0 } stable ? Hash(stable) : LegacyAccountKey(cookie);

    private static string LegacyAccountKey(string cookie) => Hash(cookie);

    /// <summary>会话 Cookie 每次调用都会轮换，只有 __uid 这类长期值能稳定标识账号。</summary>
    private static string StableToken(string cookie)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.StartsWith("__uid=", StringComparison.Ordinal) && part.Length > 6) return part[6..];
        return string.Empty;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..12];

    private async Task<string> ReadSessionSeedAsync(CancellationToken cancellationToken)
    {
        await _jarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_seed is null) ResetCookieSession(await _credential(cancellationToken).ConfigureAwait(false));
            return _seed!;
        }
        finally { _jarLock.Release(); }
    }

    private void ResetCookieSession(string cookie)
    {
        var domain = Kind == CloudProviderKind.UC ? ".uc.cn" : ".quark.cn";
        var session = new CookieContainer(256, 128, 16_384);
        foreach (var entry in cookie.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = entry.Split('=', 2);
            if (pair.Length != 2 || pair[0].Length == 0 || pair[1].Length == 0) continue;
            try { session.Add(_sharedOrigin, new Cookie(pair[0], pair[1], "/", domain) { Secure = true }); }
            catch (CookieException) { /* Ignore invalid attributes in a legacy header. */ }
        }
        _jar = session;
        _seed = cookie;
        _persisted = session.GetCookieHeader(_sharedOrigin);
        Interlocked.Increment(ref _persistEpoch);
    }

    private async Task<CloudHttpResult> SendAsync(HttpMethod method, string url, object? json, string cookie, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cookie))
            return await _http.SendAsync(method, url, json, HeadersForCookie(string.Empty), cancellationToken: cancellationToken).ConfigureAwait(false);
        return (await SendAuthenticatedAsync(method, url, json, cookie, cancellationToken).ConfigureAwait(false)).Result;
    }

    private async Task<(CloudHttpResult Result, string RequestCookie)> SendAuthenticatedAsync(
        HttpMethod method, string url, object? json, string seed, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(url);
        string requestCookie, shared;
        long requestEpoch;
        await _jarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.Equals(_seed, seed, StringComparison.Ordinal))
                throw new InvalidOperationException("网盘账号已变更，请重新发起操作。");
            requestCookie = _jar.GetCookieHeader(endpoint);
            shared = _jar.GetCookieHeader(_sharedOrigin);
            if (requestCookie.Length == 0)
                throw new CloudAuthenticationException(Kind, $"{CloudAccountInfo.DisplayName(Kind)}登录已失效，请重新登录。");
            requestEpoch = Volatile.Read(ref _persistEpoch);
        }
        finally { _jarLock.Release(); }

        // Release _jarLock across the HTTP round-trip so concurrent folder/playback requests never stall for 25s.
        var result = await _http.SendAsync(method, url, json, HeadersForCookie(requestCookie), cancellationToken: cancellationToken).ConfigureAwait(false);

        string merged;
        string? toPersist = null;
        await _jarLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.Equals(_seed, seed, StringComparison.Ordinal) || requestEpoch != Volatile.Read(ref _persistEpoch))
                throw new CloudShareDecisionException("网盘账号已变更，请重新发起操作。");
            if (endpoint.AbsolutePath == "/1/clouddrive/file/download")
                return (result, shared); // Signed-media rotation is scoped by GetDownloadUrlAsync.
            if ((int)result.StatusCode is >= 200 and < 300 && result.Cookies.Count > 0 &&
                CloudAccountReply.Accepted(result.Json) && _jar.GetCookieHeader(endpoint) == requestCookie)
            {
                CloudAccountReply.Check(Kind, result);
                if (endpoint.AbsolutePath is "/1/clouddrive/file/sort" or "/1/clouddrive/file/search")
                    CloudAccountReply.CheckDirectory(Kind, result);
                foreach (var value in result.Cookies)
                {
                    try { _jar.SetCookies(endpoint, value); }
                    catch (CookieException) { /* A malformed response cookie grants no access. */ }
                }
            }
            // The web home never issues a response here. Only provider-wide
            // root cookies can match it; API-only updates stay in this jar.
            merged = _jar.GetCookieHeader(_sharedOrigin);
            if (!string.Equals(merged, _persisted, StringComparison.Ordinal))
            {
                _persisted = merged;
                toPersist = merged;
            }
        }
        finally { _jarLock.Release(); }

        if (toPersist is not null)
        {
            await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (string.Equals(_seed, seed, StringComparison.Ordinal) && Volatile.Read(ref _persistEpoch) == requestEpoch &&
                    string.Equals(_persisted, toPersist, StringComparison.Ordinal))
                    await _database.SetSettingAsync(CredentialKey, SecretStore.Protect(toPersist), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Diagnostics.Log($"{Kind} 会话 Cookie 保存失败：{ex.GetType().Name}");
            }
            finally { _persistLock.Release(); }
        }
        // Ordinary account API rotation applies to later account calls.
        return (result, shared);
    }

    private static bool IsMissingFileError(string message) =>
        message.Contains("404", StringComparison.Ordinal) ||
        message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("不存在", StringComparison.Ordinal) ||
        message.Contains("file_not_found", StringComparison.OrdinalIgnoreCase);

    private void EnsureSuccess(CloudHttpResult result, string fallback, bool account = true)
    {
        CloudAccountReply.Check(Kind, result, account);
        var code = String(result.Json, "code");
        var message = First(String(result.Json, "message"), String(result.Json, "msg"), code);
        if ((int)result.StatusCode is < 200 or >= 300) throw new InvalidOperationException($"{fallback}（HTTP {(int)result.StatusCode}）。");
        if (!CloudAccountReply.Accepted(result.Json))
            throw new InvalidOperationException(IsMissingFileError(message) ? $"{fallback}，文件不存在。" : fallback);
    }

    private static bool IsMedia(JsonElement item, string name) =>
        String(item, "obj_category") is "video" or "audio" ||
        Path.GetExtension(name).ToLowerInvariant() is
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".flv" or ".ts" or ".m2ts" or
            ".webm" or ".rmvb" or ".wmv" or ".mpg" or ".mpeg" or ".m4v" or ".iso" or ".3gp" or
            ".mp3" or ".m4a" or ".flac" or ".wav" or ".aac";

    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string String(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? string.Empty : Property(element, name).ValueKind is JsonValueKind.Number ? Property(element, name).GetRawText() : string.Empty;
    private static string NestedString(JsonElement element, params string[] path)
    {
        var value = path.Aggregate(element, Property);
        return value.ValueKind switch { JsonValueKind.String => value.GetString() ?? string.Empty, JsonValueKind.Number => value.GetRawText(), _ => string.Empty };
    }
    private static long Long(JsonElement element, string name)
    {
        var value = Property(element, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number) ? number : 0;
    }
    private static bool Bool(JsonElement element, string name) => Property(element, name).ValueKind == JsonValueKind.True;
    private static string First(params string[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
}
