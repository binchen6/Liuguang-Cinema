using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Cloud;

public sealed class AliCloudProvider : ICloudDriveProvider, IDisposable
{
    private const string VirtualDrivePrefix = "__drive__:";
    private const int MaxMarkers = 512;

    private sealed record DriveAccountContext(
        string AccessToken,
        string DefaultDriveId,
        string ResourceDriveId,
        string BackupDriveId,
        string UserId,
        bool IsOpenApi,
        AliDeviceSession? DeviceSession,
        DateTimeOffset AccessExpiresAt)
    {
        public override string ToString() => nameof(DriveAccountContext);
    }

    private readonly CloudHttpClient _http;
    private readonly CloudShareTokenCache _tokens = new();
    private readonly Func<CancellationToken, Task<string>>? _credential;
    private readonly DatabaseService? _database;
    internal CloudShareActions ShareActions { get; set; } = new();
    private readonly ConcurrentDictionary<string, (string Value, long Sequence)> _markers = new(StringComparer.Ordinal);
    private readonly object _markerSync = new();
    private long _markerSequence;
    private readonly ConcurrentDictionary<string, (string DriveId, string FileId)> _savedIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private DriveAccountContext? _account;
    private AliOAuthToken? _firstGrant;
    private readonly SemaphoreSlim _accountLock = new(1, 1);

    private static readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Referer"] = "https://www.alipan.com/",
        ["Origin"] = "https://www.alipan.com"
    };

    private static readonly string[] ShareInfoEndpoints =
    [
        "https://api.alipan.com/adrive/v3/share_link/get_share_by_anonymous",
        "https://api.aliyundrive.com/adrive/v3/share_link/get_share_by_anonymous"
    ];

    private static readonly string[] ShareTokenEndpoints =
    [
        "https://api.alipan.com/v2/share_link/get_share_token",
        "https://api.aliyundrive.com/v2/share_link/get_share_token"
    ];

    private static readonly string[] ShareListEndpoints =
    [
        "https://api.alipan.com/adrive/v2/file/list_by_share",
        "https://api.aliyundrive.com/adrive/v2/file/list_by_share",
        "https://api.alipan.com/adrive/v3/file/list"
    ];

    private static readonly string[] BatchEndpoints =
    [
        "https://api.alipan.com/adrive/v4/batch",
        "https://api.alipan.com/v3/batch",
        "https://api.aliyundrive.com/v3/batch"
    ];

    private static readonly string[] CreateFolderEndpoints =
    [
        "https://api.alipan.com/adrive/v2/file/createWithFolders",
        "https://api.alipan.com/adrive/v2/file/create_with_proof",
        "https://api.aliyundrive.com/adrive/v2/file/createWithFolders"
    ];

    private static readonly string[] SharePreviewEndpoints =
    [
        "https://api.alipan.com/v2/file/get_share_link_video_preview_play_info",
        "https://api.aliyundrive.com/v2/file/get_share_link_video_preview_play_info"
    ];

    private static readonly string[] LegacyShareDownloadEndpoints =
    [
        "https://api.alipan.com/v2/file/get_share_link_download_url",
        "https://api.aliyundrive.com/v2/file/get_share_link_download_url"
    ];

    private static readonly string[] DirectCopyEndpoints =
    [
        "https://api.alipan.com/adrive/v2/file/copy",
        "https://api.alipan.com/v2/file/copy"
    ];

    private static readonly string[] OpenApiDownloadEndpoints = ["https://openapi.alipan.com/adrive/v1.0/openFile/getDownloadUrl"];
    private static readonly string[] WebDownloadEndpoints = ["https://api.alipan.com/v2/file/get_download_url", "https://api.aliyundrive.com/v2/file/get_download_url"];
    private static readonly string[] OpenApiListEndpoints = ["https://openapi.alipan.com/adrive/v1.0/openFile/list"];
    private static readonly string[] OpenApiSearchEndpoints = ["https://openapi.alipan.com/adrive/v1.0/openFile/search"];
    private static readonly string[] OpenApiCreateEndpoints = ["https://openapi.alipan.com/adrive/v1.0/openFile/create"];
    private static readonly string[] WebListEndpoints = ["https://api.alipan.com/adrive/v3/file/list", "https://api.aliyundrive.com/adrive/v3/file/list"];
    private static readonly string[] WebSearchEndpoints = ["https://api.alipan.com/adrive/v3/file/search", "https://api.aliyundrive.com/adrive/v3/file/search"];
    private static readonly string[] OpenApiUserEndpoints = ["https://openapi.alipan.com/adrive/v1.0/user/getDriveInfo", "https://openapi.aliyundrive.com/adrive/v1.0/user/getDriveInfo"];
    private static readonly string[] WebUserEndpoints = ["https://api.alipan.com/v2/user/get", "https://api.aliyundrive.com/v2/user/get", "https://user.alipan.com/v2/user/get", "https://user.aliyundrive.com/v2/user/get"];

    public AliCloudProvider(CloudHttpClient http, Func<CancellationToken, Task<string>>? credential = null, DatabaseService? database = null)
    {
        _http = http;
        _credential = credential;
        _database = database;
    }

    public CloudProviderKind Kind => CloudProviderKind.Ali;
    public bool CanHandle(string url) => CloudShareLink.TryParse(url, out var link) && link.Provider == Kind;

    internal void ClearSavedIds() => _savedIds.Clear();

    private long _accountEpoch;

    public void InvalidateAccountCache() => ResetAccount(null);

    private void ResetAccount(AliOAuthToken? grant)
    {
        lock (_markerSync)
        {
            Interlocked.Increment(ref _accountEpoch);
            Volatile.Write(ref _account, null);
            Volatile.Write(ref _firstGrant, grant);
            _markers.Clear();
        }
        _tokens.Clear();
        _savedIds.Clear();
    }

    internal async Task SaveCredentialAsync(string credential, AliOAuthToken? grant, CancellationToken token)
    {
        await _accountLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_database is null) throw new InvalidOperationException("账号存储未初始化。");
            if (grant is not null && grant.RefreshToken != credential) throw AliReply.Invalid();
            await _database.SetSettingAsync("cloud.aliToken", SecretStore.Protect(credential), token).ConfigureAwait(false);
            ResetAccount(grant);
        }
        finally { _accountLock.Release(); }
    }

    internal async Task<bool> VerifyCredentialAsync(string refresh, CancellationToken token)
    {
        await _accountLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_credential is not null && await _credential(token).ConfigureAwait(false) != refresh)
                throw new CloudShareDecisionException("网盘账号已变更，请重新验证。");
            var epoch = Volatile.Read(ref _accountEpoch);
            if (FirstGrant(refresh) is { } activeGrant)
            {
                var profile = await ReadDriveInfoAsync(activeGrant, token).ConfigureAwait(false);
                CheckDirectoryEpoch(epoch, token);
                return First(profile.DefaultDrive, profile.ResourceDrive, profile.BackupDrive).Length != 0;
            }
            var oauth = await AliOAuth.RefreshAsync(_http, refresh, token).ConfigureAwait(false);
            if (oauth is null) return false;
            if (Volatile.Read(ref _account) is { } current)
            {
                var info = await ReadDriveInfoAsync(oauth, token).ConfigureAwait(false);
                CheckContinuity(current, info.UserId, info.DefaultDrive, info.ResourceDrive, info.BackupDrive);
                oauth = oauth with { PreviousOwner = First(info.UserId, current.UserId) };
            }
            CheckDirectoryEpoch(epoch,token);
            if (_database is not null && oauth.RefreshToken.Length > 0 && oauth.RefreshToken != refresh)
                await _database.SetSettingAsync("cloud.aliToken", SecretStore.Protect(oauth.RefreshToken), CancellationToken.None).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch,token);
            ResetAccount(oauth);
            return true;
        }
        finally { _accountLock.Release(); }
    }

    public async Task<CloudShare> GetShareAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!CloudShareLink.TryParse(url, out var link) || link.Provider != Kind)
            throw new ArgumentException("阿里分享链接格式无效。", nameof(url));
        var shareId = link.ShareId;
        var infoTask = PostWithFallbackAsync(ShareInfoEndpoints, new { share_id = shareId }, Headers, cancellationToken);
        var tokenTask = GetShareTokenAsync(shareId, link.Passcode, cancellationToken);

        JsonElement[] details;
        try
        {
            var info = await infoTask.ConfigureAwait(false);
            EnsureSuccess(info, "阿里分享不存在或已失效", account: false);
            details = AliReply.Share(info.Json, shareId);
        }
        catch
        {
            _ = tokenTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }

        string token;
        try
        {
            token = await tokenTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            string.IsNullOrWhiteSpace(link.Passcode) &&
            details.Any(row => String(row, "has_pwd") == "true" || String(row, "hasPwd") == "true"))
        {
            throw new InvalidOperationException("阿里分享需要提取码。", ex);
        }

        var files = new List<CloudFile>();
        var subtitles = new List<CloudFile>();
        var initialParent = string.IsNullOrEmpty(link.FolderId) ? "root" : link.FolderId;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        await ListFilesAsync(link, initialParent, token, string.Empty, files, subtitles, visited, 0, cancellationToken).ConfigureAwait(false);

        // Fallback: if listing "root" returned nothing, try any folder IDs advertised in anonymous share metadata.
        if (string.IsNullOrEmpty(link.FolderId) && files.Count == 0 && subtitles.Count == 0 &&
            AliReply.One(details, "file_infos", "fileInfos") is { ValueKind: JsonValueKind.Array } infos)
        {
            foreach (var entry in infos.EnumerateArray())
            {
                var entryType = First(String(entry, "type"), String(entry, "file_type"), String(entry, "fileType"));
                var entryId = AliReply.Value([entry], "file_id", "fileId");
                if (entryType == "folder" && CloudShareLink.IsIdentifier(entryId) && !visited.Contains(entryId))
                    await ListFilesAsync(link, entryId, token, First(String(entry, "file_name"), String(entry, "fileName")),
                        files, subtitles, visited, 1, cancellationToken).ConfigureAwait(false);
            }
        }

        if (files.Count == 0 && subtitles.Count == 0)
            throw new InvalidDataException("阿里分享中没有可播放的媒体文件。");

        return new CloudShare
        {
            Provider = Kind,
            ShareId = shareId,
            SourceUrl = url,
            Name = First(AliReply.Text(details, "share_name", "shareName"), AliReply.Text(details, "display_name", "displayName"),
                AliReply.Text(details, "share_title", "shareTitle")),
            Picture = AliReply.Text(details, "avatar"),
            Files = files.OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            SubtitleFiles = subtitles
        };
    }

    private Task<string> GetShareTokenAsync(string shareId, string passcode, CancellationToken cancellationToken) =>
        _tokens.GetAsync(shareId, passcode, async () =>
        {
            var result = await PostWithFallbackAsync(
                ShareTokenEndpoints,
                new { share_id = shareId, share_pwd = passcode },
                Headers,
                CancellationToken.None).ConfigureAwait(false);
            EnsureSuccess(result, "阿里分享令牌获取失败", account: false);
            var token = AliReply.Text(AliReply.Share(result.Json, shareId), "share_token", "shareToken");
            if (token.Length is 0 or > 8192 || token.Any(c => c is < '!' or > '~'))
                throw new InvalidDataException("阿里分享令牌为空或分享已失效。");
            return token;
        }, cancellationToken);

    private async Task ListFilesAsync(CloudShareLink link, string parent, string token, string parentName, List<CloudFile> files,
        List<CloudFile> subtitles, HashSet<string> visited, int depth, CancellationToken cancellationToken)
    {
        if (depth > 8 || files.Count >= 500) return;
        if (!visited.Add(parent)) throw AliReply.Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? marker = null;
        do
        {
            var body = new Dictionary<string, object?>
            {
                ["limit"] = 200,
                ["share_id"] = link.ShareId,
                ["parent_file_id"] = parent,
                ["order_by"] = "name",
                ["order_direction"] = "ASC",
                ["url_expire_sec"] = 14400
            };
            if (marker is not null) body["marker"] = marker;
            var headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase) { ["x-share-token"] = token };
            var result = await PostWithFallbackAsync(ShareListEndpoints, body, headers, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "阿里文件列表读取失败", account: false);
            var layers = AliReply.Share(result.Json, link.ShareId);
            var items = AliReply.One(layers, "items");
            if (items.ValueKind != JsonValueKind.Array) throw AliReply.Invalid();
            var folders = new List<(string Id, string Name)>();
            foreach (var item in items.EnumerateArray())
            {
                var type = First(String(item, "type"), String(item, "file_type"), String(item, "fileType"));
                var id = AliReply.Value([item], "file_id", "fileId");
                var name = AliReply.Text([item], "name", "file_name", "fileName");
                if (AliReply.Value([item], "share_id", "shareId") is { Length: > 0 } supplied && supplied != link.ShareId ||
                    parent != "root" && AliReply.Value([item], "parent_file_id", "parentFileId") is { Length: > 0 } folderId && folderId != parent)
                    throw AliReply.Invalid();
                if (!CloudShareLink.IsIdentifier(id)) continue;
                if (type == "folder") folders.Add((id, name));
                else if (type == "file" && CloudSubtitleFiles.IsSubtitle(name))
                {
                    if (subtitles.Count < 1000)
                        subtitles.Add(new CloudFile(Kind, link.ShareId, id, string.Empty, name, Long(item, "size"), parentName, link.Passcode, link.FolderId, parent));
                }
                else if (type == "file" && IsMedia(String(item, "category"), String(item, "mime_type"), name))
                    files.Add(new CloudFile(Kind, link.ShareId, id, string.Empty, name, Long(item, "size"), parentName, link.Passcode, link.FolderId, parent));
                if (files.Count >= 500) break;
            }
            foreach (var folder in folders)
                await ListFilesAsync(link, folder.Id, token, folder.Name, files, subtitles, visited, depth + 1, cancellationToken).ConfigureAwait(false);
            marker = AliReply.Next(layers);
            if (marker.Length != 0 && (!seen.Add(marker) || seen.Count >= 50)) throw AliReply.Invalid();
        } while (!string.IsNullOrWhiteSpace(marker) && files.Count < 500);
    }

    public async Task<CloudPlayResult> PlayAsync(CloudFile file, string quality, CancellationToken cancellationToken = default)
    {
        if (file.ShareId == "drive")
        {
            if (!quality.Contains("原画", StringComparison.OrdinalIgnoreCase) && quality != "自动")
                throw new NotSupportedException("阿里云盘当前线路仅提供原画。");
            return await PlayPersonalFileAsync(file.FileToken, file.FileId, file.Name, quality == "自动", cancellationToken).ConfigureAwait(false);
        }

        var epoch = Volatile.Read(ref _accountEpoch);
        var shareToken = await GetShareTokenAsync(file.ShareId, file.Passcode, cancellationToken).ConfigureAwait(false);
        var contentType = Services.Playback.HlsManifest.RecognizeResponse("https://media.invalid/" + Uri.EscapeDataString(file.Name), null);

        // Authenticated playback path (required since Alipan retired anonymous get_share_link_download_url with HTTP 410):
        // Save the shared item to the user's drive folder "流光影院" and resolve its original download URL,
        // falling back to authenticated share video preview transcoding if copy fails (e.g. drive full).
        if (_credential is not null)
        {
            var ctx = await GetAccountContextAsync(cancellationToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch, cancellationToken);
            var located = false;
            try
            {
                var saved = await SaveShareFileAsync(ctx, file, shareToken, epoch, cancellationToken).ConfigureAwait(false);
                CheckDirectoryEpoch(epoch, cancellationToken);
                located = true;
                try
                {
                    return await PlayPersonalFileAsync(saved.DriveId, saved.FileId, file.Name, quality == "自动", cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (IsMissingFileError(ex.Message))
                {
                    await InvalidateMissingFileAsync(ctx, file, saved, cancellationToken).ConfigureAwait(false);
                    throw new CloudShareDecisionException("转存文件已失效，请重新打开分享并确认是否再次转存。");
                }
            }
            catch (CloudAuthenticationException) { throw; }
            catch (CloudShareDecisionException) { throw; }
            catch (InvalidDataException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception copyEx) when (!located && quality == "自动" && !CloudSubtitleFiles.IsSubtitle(file.Name))
            {
                Diagnostics.Log($"阿里分享转存原画失败，尝试分享转码预览: {copyEx.GetType().Name}");
                var previewUrl = await TryGetSharePreviewUrlAsync(file, shareToken, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(previewUrl))
                    return new CloudPlayResult(previewUrl, Headers, FileExtension: CloudSubtitleFiles.Extension(file.Name))
                        { Notice = "阿里云盘原画不可用，当前播放分享预览。" };
                throw;
            }
        }

        // Legacy anonymous share download fallback (for test fixtures / environments without account credentials).
        var headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase) { ["x-share-token"] = shareToken };
        var result = await PostWithFallbackAsync(
            LegacyShareDownloadEndpoints,
            new { file_id = file.FileId, share_id = file.ShareId, expire_sec = 600 },
            headers,
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "阿里分享原画播放失败", account: false);
        var url = CloudPlayerReply.Download(Kind, file.FileId, result.Json);
        if (url.Length == 0) throw new InvalidDataException("阿里未返回下载地址，可能需要在设置中登录。");
        return new CloudPlayResult(url, Headers, contentType, CloudSubtitleFiles.Extension(file.Name));
    }

    private async Task<CloudPlayResult> PlayPersonalFileAsync(string driveHint, string fileId, string fileName,
        bool allowPreview, CancellationToken cancellationToken)
    {
        if (!CloudShareLink.IsIdentifier(fileId) || fileId == "root") throw AliReply.Invalid();
        var epoch = Volatile.Read(ref _accountEpoch);
        var drive = driveHint;
        void VerifySpace(DriveAccountContext ctx, CancellationToken ct)
        {
            CheckDirectoryEpoch(epoch, ct);
            var spaces = AuthorizedDrives(ctx);
            if (drive.Length == 0 && spaces.Length == 1) drive = spaces[0].Id;
            if (!spaces.Any(space => space.Id == drive)) throw AliReply.Invalid();
        }
        var response = await ExecuteDriveRequestAsync(async (ctx, ct) =>
        {
            VerifySpace(ctx, ct);
            var body = ctx.IsOpenApi
                ? (object)new { drive_id = drive, file_id = fileId }
                : new { drive_id = drive, file_id = fileId, expire_sec = 14400 };
            var endpoints = ctx.IsOpenApi ? OpenApiDownloadEndpoints : WebDownloadEndpoints;
            return await PostWithFallbackAsync(endpoints, body, AccountHeaders(ctx), ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "阿里个人文件原画播放失败");
        var address = CloudPlayerReply.AliDownload(response.Json, fileId, drive);
        if (address.Length > 0)
        {
            var mediaType = Services.Playback.HlsManifest.RecognizeResponse("https://media.invalid/" + Uri.EscapeDataString(fileName), null);
            return new CloudPlayResult(address, Headers, mediaType, CloudSubtitleFiles.Extension(fileName))
                { ResolvedQuality = new QualityOption("原画", -1) { IsOriginal = true } };
        }
        if (!allowPreview || CloudSubtitleFiles.IsSubtitle(fileName))
            throw new InvalidDataException("阿里云盘未提供该文件的原画地址。");
        var audio = AudioMedia.IsAudio(fileName);
        var preview = await ExecuteDriveRequestAsync(async (ctx, ct) =>
        {
            VerifySpace(ctx, ct);
            var endpoint = ctx.IsOpenApi
                ? "https://openapi.alipan.com/adrive/v1.0/openFile/" + (audio ? "getAudioPlayInfo" : "getVideoPreviewPlayInfo")
                : "https://api.alipan.com/v2/file/" + (audio ? "get_audio_play_info" : "get_video_preview_play_info");
            var body = new { drive_id = drive, file_id = fileId, category = "live_transcoding", get_subtitle_info = true };
            return await _http.PostJsonAsync(endpoint, body, AccountHeaders(ctx), ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(preview, "阿里云盘未提供当前文件的预览");
        var url = CloudPlayerReply.AliPreview(preview.Json, fileId, drive, audio);
        if (url.Length == 0) throw new InvalidDataException("阿里云盘未提供可用的预览地址。");
        return new CloudPlayResult(url, Headers, Services.Playback.HlsManifest.RecognizeResponse(url, null))
            { Notice = "阿里云盘未提供原画，当前播放官方预览。", ResolvedQuality = new QualityOption("官方预览", 0) };
    }

    private static string SavedKey(DriveAccountContext ctx, CloudFile file) =>
        $"{First(ctx.UserId, ctx.ResourceDriveId, ctx.DefaultDriveId)}/{file.ShareId}/{file.FileId}";

    private async Task InvalidateMissingFileAsync(DriveAccountContext ctx, CloudFile file,
        (string DriveId, string FileId) saved, CancellationToken token)
    {
        var key = SavedKey(ctx, file);
        await _saveLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _savedIds.TryRemove(new(key, saved));
            var settingKey = $"cloud.saved.Ali.{key}";
            if (_database is not null && await _database.GetSettingAsync(settingKey, token).ConfigureAwait(false) == $"{saved.DriveId}:{saved.FileId}")
                await _database.DeleteSettingAsync(settingKey, token).ConfigureAwait(false);
        }
        finally { _saveLock.Release(); }
    }

    private async Task<(string DriveId, string FileId)> SaveShareFileAsync(
        DriveAccountContext ctx, CloudFile file, string shareToken, long epoch, CancellationToken cancellationToken)
    {
        (string DriveId, string FileId) Checked((string DriveId, string FileId) pair)
        {
            CheckDirectoryEpoch(epoch, cancellationToken);
            if (!CloudShareLink.IsIdentifier(pair.FileId) || pair.FileId is "root" or "0" ||
                !AuthorizedDrives(ctx).Any(space => space.Id == pair.DriveId))
                throw new CloudShareDecisionException("此前转存的文件不在当前授权空间内，请先在网盘中核实。");
            return pair;
        }
        var targetDrive = ctx.ResourceDriveId.Length > 0 ? ctx.ResourceDriveId : ctx.DefaultDriveId;
        var cacheKey = SavedKey(ctx, file);
        var settingKey = $"cloud.saved.Ali.{cacheKey}";
        if (_savedIds.TryGetValue(cacheKey, out var existing)) return Checked(existing);
        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckDirectoryEpoch(epoch, cancellationToken);
            if (_savedIds.TryGetValue(cacheKey, out var cached)) return Checked(cached);
            if (_database is not null)
            {
                var stored = await _database.GetSettingAsync(settingKey, cancellationToken).ConfigureAwait(false);
                if (TryParseSavedPair(stored, out var pair))
                    return _savedIds[cacheKey] = Checked(pair);
            }
            CheckDirectoryEpoch(epoch, cancellationToken);
            var permit = await ShareActions.ConfirmAsync(file, _database, settingKey, cancellationToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch, cancellationToken);
            var saveDirId = await EnsureSaveDirAsync(targetDrive, epoch, cancellationToken).ConfigureAwait(false);
            var active = await GetAccountContextAsync(cancellationToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch, cancellationToken);
            if (SavedKey(active, file) != cacheKey || First(active.ResourceDriveId, active.DefaultDriveId) != targetDrive)
                throw new CloudShareDecisionException("网盘账号已变更，请重新选择文件。");
            return await permit.SubmitOnceAsync(async () =>
            {
                CheckDirectoryEpoch(epoch, cancellationToken);
                var headers = AccountHeaders(active);
                headers["x-share-token"] = shareToken;
                var batchBody = new
                {
                    requests = new[]
                    {
                        new
                        {
                            id = "0",
                            method = "POST",
                            url = "/file/copy",
                            headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                            body = new
                            {
                                file_id = file.FileId,
                                share_id = file.ShareId,
                                auto_rename = true,
                                to_parent_file_id = saveDirId,
                                to_drive_id = targetDrive
                            }
                        }
                    },
                    resource = "file"
                };
                var res = await PostMutationAsync(BatchEndpoints, batchBody, headers, cancellationToken).ConfigureAwait(false);
                CheckDirectoryEpoch(epoch, cancellationToken);
                if (UnsupportedMutationRoute(res))
                {
                    var directBody = new
                    {
                        file_id = file.FileId,
                        share_id = file.ShareId,
                        auto_rename = true,
                        to_parent_file_id = saveDirId,
                        to_drive_id = targetDrive
                    };
                    res = await PostMutationAsync(
                        DirectCopyEndpoints,
                        directBody,
                        headers,
                        cancellationToken).ConfigureAwait(false);
                    CheckDirectoryEpoch(epoch, cancellationToken);
                }
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw new CloudAuthenticationException(Kind, "阿里云盘登录已失效，请重新扫码。");
                EnsureSuccess(res, "阿里分享转存失败");
                var copiedFileId = ExtractCopiedFileId(res.Json, targetDrive, saveDirId);
                if (_database is not null)
                    await _database.SetSettingAsync(settingKey, $"{targetDrive}:{copiedFileId}", cancellationToken).ConfigureAwait(false);
                return _savedIds[cacheKey] = Checked((targetDrive, copiedFileId));
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _saveLock.Release(); }
    }

    // A cached directory id can survive a rename or a move. Prove the target
    // is still the single folder with this name before each new transfer.
    internal async Task<string?> FindSaveFolderAsync(string driveId, CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _accountEpoch);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var marker = "";
        string? match = null;
        for (var page = 0; page < 25 && markers.Add(marker); page++)
        {
            var result = await ReadDriveAsync(false, driveId, "root", marker, "/", false, epoch, cancellationToken)
                .ConfigureAwait(false);
            foreach (var file in result.Entries)
            {
                if (!ids.Add(file.Id)) throw AliReply.Invalid();
                if (file.Name != "流光影院") continue;
                if (!file.IsFolder || match is not null)
                    throw new InvalidDataException("阿里云盘中有重名的“流光影院”项目，请先核对目标目录。");
                match = file.Id;
            }
            if (result.Next.Length == 0) return match;
            marker = result.Next;
        }
        throw new InvalidDataException("未能完整核对阿里云盘的目标目录，已停止转存。");
    }

    private async Task<string> EnsureSaveDirAsync(string driveId, long epoch, CancellationToken cancellationToken)
    {
        CheckDirectoryEpoch(epoch, cancellationToken);
        var existing = await FindSaveFolderAsync(driveId, cancellationToken).ConfigureAwait(false);
        CheckDirectoryEpoch(epoch, cancellationToken);
        if (existing is not null) return existing;

        var createResult = await ExecuteDriveRequestAsync(async (ctx, ct) =>
        {
            CheckDirectoryEpoch(epoch, ct);
            if (First(ctx.ResourceDriveId, ctx.DefaultDriveId) != driveId) throw AliReply.Invalid();
            var body = new
            {
                drive_id = driveId,
                parent_file_id = "root",
                name = "流光影院",
                type = "folder",
                check_name_mode = "refuse"
            };
            var endpoints = ctx.IsOpenApi ? OpenApiCreateEndpoints : CreateFolderEndpoints;
            return await PostMutationAsync(endpoints, body, AccountHeaders(ctx), ct).ConfigureAwait(false);
        }, cancellationToken, retryAuthentication: false).ConfigureAwait(false);
        EnsureSuccess(createResult, "创建阿里播放目录失败");
        var layers = AliReply.Layers(createResult.Json, created: true);
        AliReply.Location(layers, driveId, "root");
        var createdId = AliReply.Value(layers, "file_id", "fileId");
        if (!CloudShareLink.IsIdentifier(createdId) || createdId is "root" or "0" ||
            AliReply.Text(layers, "type", "file_type", "fileType") is not ("" or "folder") ||
            AliReply.Text(layers, "name", "file_name", "fileName") is not ("" or "流光影院"))
            throw AliReply.Invalid();
        return createdId;
    }
    private async Task<string?> TryGetSharePreviewUrlAsync(CloudFile file, string shareToken, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ExecuteDriveRequestAsync(async (ctx, ct) =>
            {
                var headers = AccountHeaders(ctx);
                headers["x-share-token"] = shareToken;
                var body = new
                {
                    share_id = file.ShareId,
                    file_id = file.FileId,
                    category = "live_transcoding",
                    template_id = ""
                };
                return await PostWithFallbackAsync(SharePreviewEndpoints, body, headers, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.OK || response.Json.ValueKind != JsonValueKind.Object)
                return null;
            return CloudPlayerReply.Transcodes(Kind, file.FileId, response.Json)
                .OrderByDescending(row => row.Format.Height).ThenByDescending(row => row.Bitrate)
                .Select(row => row.Url).FirstOrDefault();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Diagnostics.Log($"阿里分享预览流获取失败: {ex.GetType().Name}");
            return null;
        }
    }

    private readonly record struct DriveScope(string Id, string Name);
    private readonly record struct DriveCursor(string Key, string Marker, long Sequence);
    private sealed record DrivePage(List<CloudDriveItem> Entries, string Next);

    private static DriveScope[] AuthorizedDrives(DriveAccountContext account) =>
        new DriveScope[] {
            new(account.ResourceDriveId, "资源库"),
            new(account.BackupDriveId, "备份盘"),
            new(account.DefaultDriveId, "默认盘")
        }.Where(drive => !string.IsNullOrWhiteSpace(drive.Id)).DistinctBy(drive => drive.Id, StringComparer.Ordinal).ToArray();

    public async Task<CloudDriveListing> ListFolderAsync(string folderId, string path, int page, CancellationToken cancellationToken = default)
    {
        var epoch = Volatile.Read(ref _accountEpoch);
        var ctx = await GetAccountContextAsync(cancellationToken).ConfigureAwait(false);
        var drives = AuthorizedDrives(ctx);
        if (drives.Length > 1 && (folderId.Length == 0 || string.Equals(folderId, "root", StringComparison.OrdinalIgnoreCase)))
        {
            CheckDirectoryEpoch(epoch, cancellationToken);
            return new CloudDriveListing(drives.Select(drive =>
                new CloudDriveItem(Kind, EncodeVirtualFolder(drive.Id, "root"), "root", drive.Name, "/" + drive.Name,
                    0, true, null, drive.Id)).ToArray(), false);
        }

        if (drives.Length > 1 && !folderId.StartsWith(VirtualDrivePrefix, StringComparison.Ordinal)) throw AliReply.Invalid();
        var (id, parent) = DecodeFolder(folderId, ctx.DefaultDriveId);
        if (!drives.Any(drive => drive.Id == id))
            throw new InvalidDataException("当前账号没有这个网盘空间，请重新打开目录。");
        return await ReadPagesAsync(false, [new DriveScope(id, path)], parent, Math.Max(1, page),
            drives.Length > 1, epoch, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CloudDriveListing> SearchFolderAsync(string keyword, int page, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return new CloudDriveListing([], false);
        var epoch = Volatile.Read(ref _accountEpoch);
        var ctx = await GetAccountContextAsync(cancellationToken).ConfigureAwait(false);
        var drives = AuthorizedDrives(ctx);
        return await ReadPagesAsync(true, drives, keyword.Trim(), Math.Max(1, page),
            drives.Length > 1, epoch, cancellationToken).ConfigureAwait(false);
    }

    private void CheckDirectoryEpoch(long epoch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (epoch != Volatile.Read(ref _accountEpoch))
            throw new CloudAuthenticationException(Kind, "阿里云盘登录状态已变更，请重试。");
    }

    // Remember a completed drive explicitly. Missing state means the page was
    // evicted or invalidated and must never restart that drive at its root.
    private async Task<CloudDriveListing> ReadPagesAsync(bool search, DriveScope[] drives, string input, int page,
        bool multiple, long epoch, CancellationToken cancellationToken)
    {
        var cursors = new DriveCursor[drives.Length];
        lock (_markerSync)
        {
            CheckDirectoryEpoch(epoch, cancellationToken);
            for (var i = 0; i < drives.Length; i++)
            {
                var key = (search ? "search/" : "list/") + drives[i].Id + "/" + input;
                if (page == 1)
                {
                    ClearMarkers(key);
                    RecordMarker(key, 1, string.Empty);
                }
                if (!_markers.TryGetValue($"{key}/{page}", out var stored))
                    throw new InvalidDataException("目录分页已改变，请刷新后按顺序浏览。");
                cursors[i] = new DriveCursor(key, stored.Value, stored.Sequence);
            }
        }

        var pending = drives.Select((drive, index) =>
        {
            var marker = cursors[index].Marker;
            if (page > 1 && marker.Length == 0) return Task.FromResult(new DrivePage([], ""));
            var path = search ? multiple ? "/" + drive.Name : "/" : drive.Name;
            return ReadDriveAsync(search, drive.Id, input, marker, path, multiple, epoch, cancellationToken);
        });
        var pages = await Task.WhenAll(pending).ConfigureAwait(false);
        var more = pages.Any(part => part.Next.Length > 0);
        lock (_markerSync)
        {
            CheckDirectoryEpoch(epoch, cancellationToken);
            // Commit every active space together, after the entire page succeeds.
            for (var i = 0; i < cursors.Length; i++)
            {
                var cursor = cursors[i];
                if (!_markers.TryGetValue($"{cursor.Key}/{page}", out var current) || current.Sequence != cursor.Sequence)
                    throw new InvalidDataException("目录分页已改变，请刷新后按顺序浏览。");
                var next = pages[i].Next;
                if (next.Length > 0 && SeenMarker(cursor.Key, page, next))
                    throw new InvalidDataException("网盘返回了重复的分页标记，请刷新目录。");
            }
            for (var i = 0; i < cursors.Length; i++)
            {
                var key = cursors[i].Key;
                ClearLaterMarkers(key, page);
                if (more) RecordMarker(key, checked(page + 1), pages[i].Next);
            }
        }
        return new CloudDriveListing(pages.SelectMany(part => part.Entries).ToArray(), more);
    }

    private async Task<DrivePage> ReadDriveAsync(bool search, string driveId, string input, string marker, string path,
        bool encodeSubfolders, long epoch, CancellationToken cancellationToken)
    {
        // A transient empty batch with an advancing cursor need not lose the
        // rest of a search. A broken cursor cannot keep an empty feed spinning.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            seen.Add(marker);
            var result = await ExecuteDriveRequestAsync(async (ctx, ct) =>
            {
                CheckDirectoryEpoch(epoch, ct);
                if (!AuthorizedDrives(ctx).Any(drive => drive.Id == driveId))
                    throw new InvalidDataException("当前账号的网盘空间已变更，请重新打开目录。");
                var body = BuildDriveBody(ctx.IsOpenApi, search, driveId, input, marker);
                var endpoints = (ctx.IsOpenApi, search) switch
                {
                    (true, false) => OpenApiListEndpoints,
                    (true, true) => OpenApiSearchEndpoints,
                    (false, false) => WebListEndpoints,
                    (false, true) => WebSearchEndpoints
                };
                return await PostWithFallbackAsync(endpoints, body, AccountHeaders(ctx), ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch, cancellationToken);
            EnsureSuccess(result, "阿里个人云盘读取失败");
            var layers = AliReply.Layers(result.Json);
            AliReply.Location(layers,driveId,search ? null : input);
            var list = AliReply.One(layers,"items");
            if (list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("阿里云盘未返回有效的文件目录。");
            var entries = new List<CloudDriveItem>();
            foreach (var item in list.EnumerateArray())
            {
                AliReply.Location([item],driveId,search ? null : input);
                var id = AliReply.Value([item],"file_id","fileId");
                var name = AliReply.Text([item],"name","file_name","fileName");
                if (!CloudShareLink.IsIdentifier(id) || id == "root" || string.IsNullOrWhiteSpace(name)) throw AliReply.Invalid();
                var parent = AliReply.Value([item],"parent_file_id","parentFileId");
                var itemPath = JoinPath(path, name);
                var type = AliReply.Text([item], "type");
                var alternate = AliReply.Text([item], "file_type", "fileType");
                if (type == "file" && alternate == "folder" || type == "folder" && alternate == "file") throw AliReply.Invalid();
                var isFolder = type == "folder" || alternate == "folder";
                var entryId = isFolder && encodeSubfolders ? EncodeVirtualFolder(driveId, id) : id;
                DateTimeOffset? modified = DateTimeOffset.TryParse(First(String(item,"updated_at"),String(item,"updatedAt")), out var updated) ? updated : null;
                entries.Add(new CloudDriveItem(Kind, entryId, parent, name, itemPath, Long(item, "size"),
                    isFolder, modified, driveId));
            }
            var next = AliReply.Next(layers);
            if (seen.Contains(next) && next.Length != 0)
                throw new InvalidDataException("网盘返回了无效的分页标记，请刷新目录。");
            if (entries.Count > 0 || next.Length == 0) return new DrivePage(entries, next);
            marker = next;
        }
        throw new InvalidDataException("网盘连续返回空页，请稍后刷新目录。");
    }

    private bool SeenMarker(string key, int page, string next)
    {
        var prefix = key + "/";
        return _markers.Any(pair => pair.Value.Value == next && pair.Key.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(pair.Key.AsSpan(prefix.Length), out var index) && index <= page);
    }

    private void RecordMarker(string key, int page, string marker)
    {
        lock (_markerSync)
        {
            _markers[$"{key}/{page}"] = (marker, Interlocked.Increment(ref _markerSequence));
            if (_markers.Count <= MaxMarkers) return;
            foreach (var stale in _markers.OrderBy(pair => pair.Value.Sequence).Take(_markers.Count - MaxMarkers).ToArray())
                _markers.TryRemove(stale.Key, out _);
        }
    }

    private void ClearMarkers(string key) => ClearLaterMarkers(key, 0);

    private void ClearLaterMarkers(string key, int page)
    {
        var prefix = key + "/";
        lock (_markerSync)
        {
            foreach (var markerKey in _markers.Keys)
            {
                if (markerKey.Length > prefix.Length &&
                    markerKey.StartsWith(prefix, StringComparison.Ordinal) &&
                    int.TryParse(markerKey.AsSpan(prefix.Length), out var index) && index > page)
                    _markers.TryRemove(markerKey, out _);
            }
        }
    }

    private static Dictionary<string, object?> BuildDriveBody(bool openApi, bool isSearch, string driveId, string parentOrQuery, string? marker)
    {
        var body = new Dictionary<string, object?>
        {
            ["drive_id"] = driveId,
            ["limit"] = 100
        };
        if (isSearch)
        {
            body["query"] = FormatSearchQuery(parentOrQuery);
            body["order_by"] = openApi ? "name ASC" : "updated_at DESC";
        }
        else
        {
            body["parent_file_id"] = parentOrQuery;
            body["order_by"] = "name";
            body["order_direction"] = "ASC";
            if (!openApi)
            {
                body["all"] = false;
                body["url_expire_sec"] = 14400;
                body["fields"] = "*";
            }
        }
        if (!string.IsNullOrEmpty(marker)) body["marker"] = marker;
        return body;
    }

    private static string FormatSearchQuery(string keyword)
    {
        var trimmed = keyword.Trim();
        if (trimmed.Contains(" match ", StringComparison.OrdinalIgnoreCase)) return trimmed;
        var escaped = trimmed.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"name match \"{escaped}\"";
    }

    private async Task<CloudHttpResult> ExecuteDriveRequestAsync(
        Func<DriveAccountContext, CancellationToken, Task<CloudHttpResult>> send,
        CancellationToken cancellationToken, bool retryAuthentication = true)
    {
        var epoch = Volatile.Read(ref _accountEpoch);
        var ctx = await GetAccountContextAsync(cancellationToken).ConfigureAwait(false);
        CheckDirectoryEpoch(epoch,cancellationToken);
        var result = await send(ctx, cancellationToken).ConfigureAwait(false);
        CheckDirectoryEpoch(epoch,cancellationToken);
        if (result.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (!retryAuthentication)
                throw new CloudAuthenticationException(Kind, "阿里云盘登录已失效，请重新扫码。");
            ctx = await GetAccountContextAsync(cancellationToken, failedAccessToken: ctx.AccessToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch,cancellationToken);
            result = await send(ctx, cancellationToken).ConfigureAwait(false);
            CheckDirectoryEpoch(epoch,cancellationToken);
            if (result.StatusCode == HttpStatusCode.Unauthorized)
                throw new CloudAuthenticationException(Kind, "阿里云盘登录已失效，请重新扫码。");
        }
        return result;
    }

    internal static bool UnsupportedMutationRoute(CloudHttpResult result) =>
        (int)result.StatusCode is 404 or 405 &&
        (result.Json.ValueKind == JsonValueKind.Undefined || result.Json.ValueKind == JsonValueKind.Object &&
            !result.Json.EnumerateObject().Any());

    private async Task<CloudHttpResult> PostMutationAsync(string[] endpoints, object body, Dictionary<string, string> headers, CancellationToken token)
    {
        // Only an explicitly unsupported route permits another endpoint. Never replay a timeout,
        // a business refusal, an authentication error or a response with unknown commit state.
        for (var index = 0; ; index++)
        {
            var result = await _http.PostJsonAsync(endpoints[index], body, headers, token).ConfigureAwait(false);
            if (index == endpoints.Length - 1 || !UnsupportedMutationRoute(result))
                return result;
        }
    }

    private async Task<CloudHttpResult> PostWithFallbackAsync(string[] endpoints, object body, Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        CloudHttpResult? lastResult = null;
        foreach (var endpoint in endpoints)
        {
            try
            {
                var result = await _http.PostJsonAsync(endpoint, body, headers, cancellationToken).ConfigureAwait(false);
                if (result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Unauthorized or
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return result;
                if (IsDefinitiveBusinessError(result))
                    return result;
                lastResult = result;
                Diagnostics.Log($"阿里网盘接口 {new Uri(endpoint).Host}{new Uri(endpoint).AbsolutePath}: HTTP {(int)result.StatusCode}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = ex;
                Diagnostics.Log($"阿里网盘接口 {new Uri(endpoint).Host}{new Uri(endpoint).AbsolutePath}: {ex.GetType().Name}");
            }
        }
        if (lastResult is not null) return lastResult;
        throw lastException ?? new InvalidOperationException("阿里云盘接口请求失败。");
    }

    private static bool IsDefinitiveBusinessError(CloudHttpResult result)
    {
        if (result.StatusCode != HttpStatusCode.BadRequest && result.StatusCode != HttpStatusCode.Forbidden)
            return false;
        var code = String(result.Json, "code");
        return code.StartsWith("ShareLink", StringComparison.OrdinalIgnoreCase) ||
               code.StartsWith("InvalidParameter", StringComparison.OrdinalIgnoreCase) ||
               code.Equals("NotFound.File", StringComparison.OrdinalIgnoreCase) ||
               code.Equals("NotFound.ShareLink", StringComparison.OrdinalIgnoreCase);
    }

    internal static int CacheSeconds(int expiresIn)
    {
        var lifetime = Math.Clamp(expiresIn > 0 ? expiresIn : 1800, 1, 86_400);
        return lifetime - Math.Min(45, lifetime / 5);
    }

    private AliOAuthToken? FirstGrant(string refresh)
    {
        var candidate = Volatile.Read(ref _firstGrant);
        return candidate is not null && candidate.RefreshToken == refresh && candidate.UsableUntil > DateTimeOffset.UtcNow ? candidate : null;
    }

    private static void CheckContinuity(DriveAccountContext? previous, string owner, string primary, string resource, string backup)
    {
        if (previous is null) return;
        if (owner.Length > 0 && previous.UserId.Length > 0
            ? owner != previous.UserId
            : !AuthorizedDrives(previous).Any(drive => drive.Id == primary || drive.Id == resource || drive.Id == backup))
            throw new CloudAuthenticationException(CloudProviderKind.Ali,"阿里云盘续期后的账号归属不一致，请重新登录。");
    }

    private async Task<DriveAccountContext> GetAccountContextAsync(CancellationToken cancellationToken, string? failedAccessToken = null)
    {
        await _accountLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cached = Volatile.Read(ref _account);
            if (cached is not null && cached.AccessToken.Length > 0 && cached.DefaultDriveId.Length > 0 &&
                !string.Equals(cached.AccessToken, failedAccessToken, StringComparison.Ordinal) &&
                cached.AccessExpiresAt > DateTimeOffset.UtcNow)
                return cached;
            var epoch = Volatile.Read(ref _accountEpoch);
            if (_credential is null) throw new CloudAuthenticationException(Kind, "阿里云盘需要扫码登录。");
            var refresh = await _credential(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(refresh)) throw new CloudAuthenticationException(Kind, "阿里云盘需要扫码登录。");
            // Retain the QR grant's space declarations only for the same live token.
            // A later exchange must prove its own roles instead of inheriting old ones.
            var grant = FirstGrant(refresh);
            var token = grant is not null && grant.AccessToken != failedAccessToken ? grant :
                await AliOAuth.RefreshAsync(_http, refresh, cancellationToken).ConfigureAwait(false);
            if (token is null) throw new CloudAuthenticationException(Kind, "阿里云盘登录已失效，请重新扫码。");
            CheckDirectoryEpoch(epoch,cancellationToken);

            var (defaultDrive, resourceDrive, backupDrive, userId) = await ReadDriveInfoAsync(token, cancellationToken).ConfigureAwait(false);
            var primaryDrive = First(defaultDrive, resourceDrive, backupDrive);
            if (primaryDrive.Length == 0)
                throw new InvalidDataException("阿里未返回默认网盘 ID，请重新验证登录。");
            CheckContinuity(cached,userId,primaryDrive,resourceDrive,backupDrive);
            CheckDirectoryEpoch(epoch,cancellationToken);
            if (!token.IsOpenApi && userId.Length != 0 && (resourceDrive.Length == 0 || backupDrive.Length == 0))
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var reply = await _http.PostJsonAsync("https://api.alipan.com/v2/drive/list_my_drives",
                        new { }, BearerHeaders(token.AccessToken), limit.Token).ConfigureAwait(false);
                    if (reply.StatusCode == HttpStatusCode.OK)
                        (resourceDrive, backupDrive) = PersonalDrives(reply.Json, userId, resourceDrive, backupDrive);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or OperationCanceledException)
                {
                    // Supplemental roles cannot remove the confirmed drive. Missing
                    // qualified references still fail the selected-space check.
                    Diagnostics.Log($"阿里个人空间查询未完成（{ex.GetType().Name}）");
                }
                CheckDirectoryEpoch(epoch,cancellationToken);
            }
            if (_database is not null && token.RefreshToken.Length > 0 && token.RefreshToken != refresh)
            {
                if (await _credential(cancellationToken).ConfigureAwait(false) != refresh)
                    throw new CloudAuthenticationException(Kind,"阿里云盘账号已变更，请重新选择。");
                CheckDirectoryEpoch(epoch,cancellationToken);
                await _database.SetSettingAsync("cloud.aliToken", SecretStore.Protect(token.RefreshToken), CancellationToken.None).ConfigureAwait(false);
            }

            AliDeviceSession? session = null;
            if (!token.IsOpenApi && userId.Length > 0)
                session = await TryCreateDeviceSessionAsync(token.AccessToken, userId, token.DeviceId, cancellationToken).ConfigureAwait(false);

            var owner = First(userId, token.PreviousOwner, cached?.UserId ?? "");
            var next = new DriveAccountContext(token.AccessToken, primaryDrive, resourceDrive, backupDrive, owner,
                token.IsOpenApi, session, token.UsableUntil);
            lock (_markerSync)
            {
                CheckDirectoryEpoch(epoch,cancellationToken);
                Volatile.Write(ref _firstGrant, null);
                Volatile.Write(ref _account, next);
            }
            return next;
        }
        finally { _accountLock.Release(); }
    }

    internal static (string Resource, string Backup) PersonalDrives(
        JsonElement reply, string owner, string resource, string backup)
    {
        var layers = AliReply.Layers(reply);
        var items = AliReply.One(layers, "items");
        if (items.ValueKind != JsonValueKind.Array || owner.Length == 0) throw AliReply.Invalid();
        if (items.GetArrayLength() > 100 || AliReply.Next(layers).Length != 0) return (resource, backup);
        foreach (var row in items.EnumerateArray())
        {
            if (AliReply.Text([row], "owner_type", "ownerType") != "user" || AliReply.Value([row], "owner") != owner ||
                AliReply.Text([row], "drive_type", "driveType") != "normal") continue;
            var role = AliReply.Text([row], "category");
            if (role is not ("resource" or "backup") ||
                AliReply.Text([row], "status") is not ("" or "enabled" or "normal" or "active")) continue;
            var id = AliReply.Value([row], "drive_id", "driveId");
            if (!CloudShareLink.IsIdentifier(id)) throw AliReply.Invalid();
            var known = role == "resource" ? resource : backup;
            if (known.Length != 0 && known != id) throw AliReply.Invalid();
            if (role == "resource") resource = id;
            else backup = id;
        }
        if (resource.Length != 0 && resource == backup) throw AliReply.Invalid();
        return (resource, backup);
    }

    internal static (string DefaultDrive, string ResourceDrive, string BackupDrive, string UserId) DriveInfo(
        AliOAuthToken token, JsonElement document)
    {
        static CloudAuthenticationException Conflict() =>
            new(CloudProviderKind.Ali, "阿里云盘的账号或空间信息不一致，请重新验证登录。");
        static string Merge(string previous, string value, bool drive = true)
        {
            if (value.Length == 0) return previous;
            if (drive && !CloudShareLink.IsIdentifier(value) || !drive &&
                (value.Length > 256 || value.Any(char.IsControl) || value != value.Trim()) ||
                previous.Length > 0 && previous != value) throw Conflict();
            return value;
        }

        var primary = Merge("", token.DefaultDriveId);
        var resource = Merge("", token.ResourceDriveId);
        var backup = Merge("", token.BackupDriveId);
        var owner = Merge("", token.UserId, false);
        void Read(JsonElement row, bool outer)
        {
            if (row.ValueKind != JsonValueKind.Object) throw Conflict();
            foreach (var entry in row.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Null) continue;
                if (outer && entry.NameEquals("data")) { Read(entry.Value, false); continue; }
                var key = entry.Name;
                if (key is not ("default_drive_id" or "defaultDriveId" or "resource_drive_id" or "resourceDriveId"
                    or "backup_drive_id" or "backupDriveId" or "user_id" or "userId" or "success" or "code")) continue;
                if (key == "success")
                {
                    if (entry.Value.ToString().ToLowerInvariant() is not ("1" or "true")) throw Conflict();
                    continue;
                }
                if (entry.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) throw Conflict();
                var value = entry.Value.ToString();
                switch (key)
                {
                    case "code":
                        if (value.ToLowerInvariant() is not ("" or "0" or "200" or "ok" or "success")) throw Conflict();
                        break;
                    case "default_drive_id" or "defaultDriveId": primary = Merge(primary, value); break;
                    case "resource_drive_id" or "resourceDriveId": resource = Merge(resource, value); break;
                    case "backup_drive_id" or "backupDriveId": backup = Merge(backup, value); break;
                    case "user_id" or "userId": owner = Merge(owner, value, false); break;
                }
            }
        }
        if (document.ValueKind != JsonValueKind.Undefined)
        {
            try { _ = AliReply.Identity(document); }
            catch (InvalidDataException) { throw Conflict(); }
            Read(document, true);
        }
        if (token.PreviousOwner.Length > 0 && owner.Length > 0 && token.PreviousOwner != owner) throw Conflict();
        return (primary, resource, backup, owner);
    }

    private async Task<(string DefaultDrive, string ResourceDrive, string BackupDrive, string UserId)> ReadDriveInfoAsync(
        AliOAuthToken token, CancellationToken cancellationToken)
    {

        var endpoints = token.IsOpenApi ? OpenApiUserEndpoints : WebUserEndpoints;

        var headers = BearerHeaders(token.AccessToken);
        foreach (var endpoint in endpoints)
        {
            try
            {
                var user = await _http.PostJsonAsync(endpoint, new { }, headers, cancellationToken).ConfigureAwait(false);
                CloudAccountReply.Check(Kind, user);
                if (user.StatusCode == HttpStatusCode.OK)
                {
                    if (user.Json.ValueKind != JsonValueKind.Object)
                        throw new CloudAuthenticationException(Kind,"阿里云盘返回的账号信息无效。");
                    var info = DriveInfo(token, user.Json);
                    if (First(info.DefaultDrive, info.ResourceDrive, info.BackupDrive).Length > 0) return info;
                }
                Diagnostics.Log($"阿里账号信息接口 {new Uri(endpoint).Host}: HTTP {(int)user.StatusCode}");
            }
            catch (CloudAuthenticationException) { throw; }
            catch (CloudShareDecisionException) { throw; }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Diagnostics.Log($"阿里账号信息接口 {new Uri(endpoint).Host}: {ex.GetType().Name}");
            }
        }
        return DriveInfo(token, default);
    }

    private async Task<AliDeviceSession?> TryCreateDeviceSessionAsync(string accessToken, string userId, string? existingDeviceId, CancellationToken cancellationToken)
    {
        try
        {
            var session = AliDeviceSession.Create(userId, existingDeviceId);
            var headers = BearerHeaders(accessToken);
            headers["x-device-id"] = session.DeviceId;
            headers["x-signature"] = session.SignatureHex;
            headers["x-canary"] = "client=web,app=adrive,version=v6.8.12";
            var payload = new { deviceName = "Edge浏览器", modelName = "Windows网页版", pubKey = session.PublicKeyHex };
            var response = await _http.PostJsonAsync("https://api.alipan.com/users/v1/users/device/create_session",
                payload, headers, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
                return session;
            Diagnostics.Log($"阿里设备会话初始化返回 HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Diagnostics.Log($"阿里设备会话初始化跳过: {ex.GetType().Name}");
        }
        return null;
    }

    internal static string ExtractCopiedFileId(JsonElement root, string driveId, string folderId)
    {
        var layers = AliReply.Layers(root, created: true);
        var responses = AliReply.One(layers, "responses");
        if (responses.ValueKind != JsonValueKind.Undefined)
        {
            if (responses.ValueKind != JsonValueKind.Array || responses.GetArrayLength() != 1 ||
                AliReply.Value(layers, "file_id", "fileId").Length != 0) throw AliReply.Invalid();
            var row = responses[0];
            var status = AliReply.Value([row], "status");
            if (status is "401" or "403")
                throw new CloudAuthenticationException(CloudProviderKind.Ali, "阿里云盘未授权转存，请核对账号和权限。");
            if (status is not ("200" or "201") || AliReply.Value([row], "id") is not ("" or "0"))
                throw AliReply.Invalid();
            var item = AliReply.Layers(row, created: true);
            var body = AliReply.Layers(AliReply.One(item, "body"), created: true);
            layers = [.. layers, .. item, .. body];
        }
        AliReply.Location(layers, driveId, folderId);
        var id = AliReply.Value(layers, "file_id", "fileId");
        if (!CloudShareLink.IsIdentifier(id) || id is "0" or "root" ||
            AliReply.Value(layers, "to_drive_id", "toDriveId") is { Length: > 0 } target && target != driveId ||
            AliReply.Value(layers, "to_parent_file_id", "toParentFileId") is { Length: > 0 } parent && parent != folderId)
            throw AliReply.Invalid();
        return id;
    }
    private static bool TryParseSavedPair(string? stored, out (string DriveId, string FileId) pair)
    {
        pair = default;
        if (string.IsNullOrWhiteSpace(stored)) return false;
        var sep = stored.IndexOf(':');
        if (sep <= 0 || sep >= stored.Length - 1) return false;
        pair = (stored[..sep], stored[(sep + 1)..]);
        return true;
    }

    private static bool IsMissingFileError(string message) =>
        message.Contains("404", StringComparison.Ordinal) ||
        message.Contains("NotFound", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("不存在", StringComparison.Ordinal);

    private static string EncodeVirtualFolder(string driveId, string folderId) =>
        VirtualDrivePrefix + driveId + ":" + folderId;

    private static (string DriveId, string FolderId) DecodeFolder(string folderId, string fallbackDriveId)
    {
        if (folderId.StartsWith(VirtualDrivePrefix, StringComparison.Ordinal))
        {
            var rest = folderId[VirtualDrivePrefix.Length..];
            var split = rest.IndexOf(':');
            if (split > 0 && split < rest.Length - 1)
            {
                var drive = rest[..split];
                var parent = rest[(split + 1)..];
                if (CloudShareLink.IsIdentifier(drive) && CloudShareLink.IsIdentifier(parent)) return (drive,parent);
            }
            throw AliReply.Invalid();
        }
        if (folderId.Length != 0 && !CloudShareLink.IsIdentifier(folderId)) throw AliReply.Invalid();
        return (fallbackDriveId, folderId.Length == 0 ? "root" : folderId);
    }

    private static Dictionary<string, string> BearerHeaders(string access) => new(Headers, StringComparer.OrdinalIgnoreCase)
    {
        ["Authorization"] = "Bearer " + access
    };

    private static Dictionary<string, string> AccountHeaders(DriveAccountContext ctx)
    {
        var headers = BearerHeaders(ctx.AccessToken);
        if (!ctx.IsOpenApi)
            headers["x-canary"] = "client=web,app=adrive,version=v6.8.12";
        if (ctx.DeviceSession is { } session)
        {
            headers["x-device-id"] = session.DeviceId;
            headers["x-signature"] = session.SignatureHex;
        }
        return headers;
    }

    private static string JoinPath(string parent, string name) => (parent.Length == 0 ? "/" : parent).TrimEnd('/') + "/" + name;

    private static void EnsureSuccess(CloudHttpResult result, string fallback, bool account = true)
    {
        var code = String(result.Json, "code");
        if (result.StatusCode == HttpStatusCode.TooManyRequests)
            throw new CloudShareDecisionException("阿里云盘请求过于频繁，请稍后再试。");
        var expired = result.StatusCode == HttpStatusCode.Unauthorized ||
            code.ToLowerInvariant() is "401" or "unauthorized" or "accesstokeninvalid" or "accesstokenexpired";
        if (expired && account)
            throw new CloudAuthenticationException(CloudProviderKind.Ali, "阿里云盘登录已失效，请重新登录。");
        if (expired || result.StatusCode == HttpStatusCode.Forbidden ||
            code.ToLowerInvariant() is "403" or "forbidden" or "accessdenied")
            throw new CloudShareDecisionException(account ? "阿里云盘未授权这次操作，请核对当前账号的访问权限。" :
                "阿里分享未授权访问，请核对分享状态和提取码。");
        if (code.Equals("ShareLink.Cancelled", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("ShareLink.Forbidden", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("ShareLink.NotFound", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("NotFound.ShareLink", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("ShareLinkExpired", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"阿里分享已失效（{code}）");
        if (code.Equals("InvalidParameter.SharePwd", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("ShareLink.InvalidPassword", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("ShareLinkTokenInvalid", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"阿里分享提取码错误或已失效（{code}）");
        if ((int)result.StatusCode is < 200 or >= 300)
            throw new InvalidOperationException($"{fallback}（HTTP {(int)result.StatusCode}）");
        if (result.Json.ValueKind != JsonValueKind.Object) return;
        if (code.ToLowerInvariant() is not ("" or "0" or "200" or "ok" or "success") &&
            !(result.StatusCode == HttpStatusCode.Created && code == "201"))
            throw new InvalidOperationException(code.Contains("NotFound",StringComparison.OrdinalIgnoreCase)
                ? $"{fallback}，文件不存在。" : fallback);
    }

    private static bool IsMedia(string category, string mimeType, string name) =>
        category is "video" or "audio" ||
        mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
        mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(name).ToLowerInvariant() is
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".flv" or ".ts" or ".m2ts" or
            ".webm" or ".rmvb" or ".wmv" or ".mpg" or ".mpeg" or ".m4v" or ".iso" or ".3gp" or
            ".mp3" or ".m4a" or ".flac" or ".wav" or ".aac";

    public void Dispose()
    {
        _saveLock.Dispose();
        _accountLock.Dispose();
    }

    private static string String(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText().Trim('"') : string.Empty;
    private static long Long(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;
    private static string First(params string[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
}
