using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Metadata;

public sealed partial class TmdbService : IDisposable
{
    public const string SettingEnabled = "tmdb.enabled";
    public const string SettingApiKey = "tmdb.apiKey";
    public const string SettingApiBase = "tmdb.apiBase";
    public const string SettingImageBase = "tmdb.imageBase";
    public const string DefaultApiBase = "https://api.themoviedb.org/3";
    public const string DefaultImageBase = "https://image.tmdb.org/t/p/";

    private static readonly TimeSpan PositiveTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromHours(6);
    private const int MaxMemoryEntries = 192;
    private static readonly HashSet<string> ImageSizes = new(StringComparer.Ordinal)
    {
        "w185", "w300", "w342", "w500", "w780", "w1280", "original"
    };

    private readonly SourceHttpClient _http;
    private readonly DatabaseService _database;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _detailTimeout;
    private readonly SemaphoreSlim _requestGate = new(4, 4);
    private readonly ConcurrentDictionary<string, Task<TmdbMetadata?>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (TmdbMetadata? Value, DateTimeOffset Expires)> _memory = new(StringComparer.Ordinal);
    private readonly object _keyCacheLock = new();
    private string? _protectedKeyCache;
    private string _plainKeyCache = string.Empty;
    private bool _disposed;

    public TmdbService(SourceHttpClient http, DatabaseService database) : this(http, database, null, null) { }

    internal TmdbService(SourceHttpClient http, DatabaseService database, TimeSpan? requestTimeout, TimeSpan? detailTimeout)
    {
        _http = http;
        _database = database;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(12);
        _detailTimeout = detailTimeout ?? TimeSpan.FromSeconds(24);
    }

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var enabled = string.Equals(await _database.GetSettingAsync(SettingEnabled, cancellationToken).ConfigureAwait(false),
            "true", StringComparison.OrdinalIgnoreCase);
        return enabled && (await GetApiKeyAsync(cancellationToken).ConfigureAwait(false)).Length > 0;
    }

    public async Task<string> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _database.GetSettingAsync(SettingApiKey, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        lock (_keyCacheLock)
        {
            if (_protectedKeyCache == stored) return _plainKeyCache;
            var plain = SecretStore.Unprotect(stored);
            _protectedKeyCache = stored;
            _plainKeyCache = plain;
            return plain;
        }
    }

    public async Task SaveApiKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        var trimmed = apiKey.Trim();
        var protectedValue = SecretStore.Protect(trimmed);
        await _database.SetSettingAsync(SettingApiKey, protectedValue, cancellationToken).ConfigureAwait(false);
        lock (_keyCacheLock)
        {
            _protectedKeyCache = protectedValue;
            _plainKeyCache = trimmed;
        }
        ClearMemoryCache();
    }

    public Task ClearApiKeyAsync(CancellationToken cancellationToken = default) =>
        SaveApiKeyAsync(string.Empty, cancellationToken);

    public async Task<string> GetApiBaseAsync(CancellationToken cancellationToken = default) =>
        SanitizeBase(await _database.GetSettingAsync(SettingApiBase, cancellationToken).ConfigureAwait(false), DefaultApiBase);

    public async Task<string> GetImageBaseAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _database.GetSettingAsync(SettingImageBase, cancellationToken).ConfigureAwait(false);
        return TryNormalizeBase(raw, out var normalized) ? normalized : SanitizeBase(DefaultImageBase, DefaultImageBase);
    }

    public static bool TryNormalizeBase(string? raw, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 256) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!SourceHttpClient.IsPublicHttpAddress(uri) || uri.IsLoopback) return false;
        if (uri.HostNameType == UriHostNameType.Dns && DnsResolverService.IsLocalOrLanHost(uri.IdnHost)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Contains("..", StringComparison.Ordinal)) return false;
        normalized = uri.GetLeftPart(UriPartial.Authority) + path;
        return true;
    }

    public static string SanitizeBase(string? raw, string fallback) =>
        TryNormalizeBase(raw, out var normalized) ? normalized : TryNormalizeBase(fallback, out var fallbackNormalized)
            ? fallbackNormalized : fallback.TrimEnd('/');

    public static string ImageUrl(string? imageBase, string? relativePath, string size = "w500")
    {
        var path = relativePath?.Trim() ?? string.Empty;
        if (!path.StartsWith('/') || path.Length is < 5 or > 128 ||
            path.Contains("..", StringComparison.Ordinal) || path.Contains('?') || path.Contains('#')) return string.Empty;
        var safeSize = ImageSizes.Contains(size) ? size : "w500";
        var cleanBase = SanitizeBase(imageBase, DefaultImageBase);
        return $"{cleanBase}/{safeSize}{path}";
    }

    public void ClearMemoryCache()
    {
        _memory.Clear();
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string? apiKeyOverride = null, string? apiBaseOverride = null, CancellationToken cancellationToken = default)
    {
        var apiKey = apiKeyOverride?.Trim() ?? string.Empty;
        if (apiKey.Length == 0) apiKey = await GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey.Length == 0) return (false, "请先填写 TMDB API Key 或 Read Access Token");
        var baseUrl = apiBaseOverride is null
            ? await GetApiBaseAsync(cancellationToken).ConfigureAwait(false)
            : SanitizeBase(apiBaseOverride, DefaultApiBase);
        using var doc = await GetJsonDocumentAsync(baseUrl, apiKey, "/configuration", null, cancellationToken).ConfigureAwait(false);
        var ok = doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("images", out _);
        return ok ? (true, "TMDB 连接成功") : (false, "无法连接 TMDB，请检查密钥、网络或镜像地址");
    }

    public async Task<TmdbMetadata?> GetDetailAsync(VodItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Name)) return null;
        var enabledSetting = await _database.GetSettingAsync(SettingEnabled, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(enabledSetting, "true", StringComparison.OrdinalIgnoreCase)) return null;
        var apiKey = await GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey.Length == 0) return null;
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = ParseTitle(item.Name, item.Year);
        if (parsed.Title.Length == 0) return null;
        var preferTv = parsed.Season.HasValue || IsTvLike(item);
        var apiBase = await GetApiBaseAsync(cancellationToken).ConfigureAwait(false);
        var key = BuildCacheKey($"{apiBase}|{parsed.Title}|{parsed.Year}|{(preferTv ? 1 : 0)}");
        var (hit, cached) = await ReadCacheAsync(key, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (hit) return cached;

        if (_disposed) return null;
        try
        {
            return await _pending.GetOrAdd(key, _ => FetchDetailCoreAsync(key, parsed, preferTv, apiKey, apiBase))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"TMDB 详情增强不可用: {ex.GetType().Name}");
            return null;
        }
    }

    private async Task<TmdbMetadata?> FetchDetailCoreAsync(
        string cacheKey, TmdbParsedTitle parsed, bool preferTv, string apiKey, string apiBase)
    {
        try
        {
            using var budget = new CancellationTokenSource(_detailTimeout);
            var token = budget.Token;
            using (var searchDoc = await GetJsonDocumentAsync(apiBase, apiKey, "/search/multi",
                       new Dictionary<string, string> { ["query"] = parsed.Title, ["include_adult"] = "false" }, token).ConfigureAwait(false))
            {
                if (searchDoc is null || searchDoc.RootElement.ValueKind != JsonValueKind.Object ||
                    !searchDoc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                    return null;

                TmdbMetadata? bestSummary = null;
                var bestScore = 0;
                foreach (var row in results.EnumerateArray().Take(10))
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    var mediaType = ReadString(row, "media_type");
                    if (mediaType is not ("movie" or "tv")) continue;
                    var id = ReadInt64(row, "id");
                    if (id <= 0) continue;
                    var title = FirstNonBlank(ReadString(row, "title"), ReadString(row, "name"));
                    var origTitle = FirstNonBlank(ReadString(row, "original_title"), ReadString(row, "original_name"));
                    var date = FirstNonBlank(ReadString(row, "release_date"), ReadString(row, "first_air_date"));
                    var year = date.Length >= 4 && date[..4].All(char.IsAsciiDigit) ? date[..4] : string.Empty;
                    var score = MatchConfidence(parsed.Title, parsed.Year, title, origTitle, year, preferTv, mediaType == "tv");
                    if (score < 80 || score <= bestScore) continue;
                    bestScore = score;
                    bestSummary = new TmdbMetadata
                    {
                        TmdbId = id,
                        MediaType = mediaType,
                        Title = title,
                        OriginalTitle = origTitle,
                        Rating = FormatRating(ReadDouble(row, "vote_average")),
                        Overview = ReadString(row, "overview"),
                        Year = year
                    };
                }

                if (bestSummary is null)
                {
                    await WriteCacheAsync(cacheKey, null, CancellationToken.None).ConfigureAwait(false);
                    return null;
                }

                using var detailDoc = await GetJsonDocumentAsync(apiBase, apiKey,
                    $"/{bestSummary.MediaType}/{bestSummary.TmdbId.ToString(CultureInfo.InvariantCulture)}",
                    new Dictionary<string, string> { ["append_to_response"] = "credits" }, token).ConfigureAwait(false);
                if (detailDoc is null || detailDoc.RootElement.ValueKind != JsonValueKind.Object) return null;
                var root = detailDoc.RootElement;

                var genres = new List<string>();
                if (root.TryGetProperty("genres", out var genreArray) && genreArray.ValueKind == JsonValueKind.Array)
                    foreach (var genre in genreArray.EnumerateArray())
                    {
                        var name = ReadString(genre, "name").Trim();
                        if (name.Length > 0 && !genres.Contains(name, StringComparer.Ordinal)) genres.Add(name);
                        if (genres.Count >= 8) break;
                    }

                var cast = new List<TmdbCastMember>();
                if (root.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object &&
                    credits.TryGetProperty("cast", out var castArray) && castArray.ValueKind == JsonValueKind.Array)
                    foreach (var member in castArray.EnumerateArray().Take(18))
                    {
                        var name = ReadString(member, "name").Trim();
                        if (name.Length == 0) continue;
                        cast.Add(new TmdbCastMember { Name = name, Character = ReadString(member, "character").Trim() });
                    }

                var detailRating = FormatRating(ReadDouble(root, "vote_average"));
                if (detailRating.Length > 0) bestSummary.Rating = detailRating;
                bestSummary.Genres = genres;
                bestSummary.Cast = cast;
                var detailOverview = ReadString(root, "overview");
                if (!string.IsNullOrWhiteSpace(detailOverview)) bestSummary.Overview = detailOverview.Trim();
                bestSummary.Tagline = ReadString(root, "tagline").Trim();
                bestSummary.Runtime = ReadInt32(root, "runtime");
                if (bestSummary.Runtime <= 0 && root.TryGetProperty("episode_run_time", out var runTimes) &&
                    runTimes.ValueKind == JsonValueKind.Array && runTimes.GetArrayLength() > 0)
                    bestSummary.Runtime = runTimes[0].ValueKind == JsonValueKind.Number && runTimes[0].TryGetInt32(out var rt) ? rt : 0;

                await WriteCacheAsync(cacheKey, bestSummary, CancellationToken.None).ConfigureAwait(false);
                return bestSummary;
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or InvalidDataException or InvalidOperationException)
        {
            Diagnostics.Log($"TMDB 详情增强请求失败: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            _pending.TryRemove(cacheKey, out _);
        }
    }

    private async Task<JsonDocument?> GetJsonDocumentAsync(
        string apiBase, string apiKey, string path,
        IReadOnlyDictionary<string, string>? parameters, CancellationToken cancellationToken)
    {
        if (apiKey.Length == 0) return null;
        var isBearer = apiKey.Length > 48 || apiKey.Contains('.');
        var builder = new StringBuilder(apiBase).Append(path).Append("?language=zh-CN");
        if (!isBearer) builder.Append("&api_key=").Append(Uri.EscapeDataString(apiKey));
        if (parameters is not null)
            foreach (var (key, value) in parameters)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                builder.Append('&').Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
            }
        var url = builder.ToString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var requestUri) || !requestUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.Ordinal))
            return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Accept"] = "application/json" };
        if (isBearer) headers["Authorization"] = "Bearer " + apiKey;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpExchangeResult exchange;
            await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                exchange = await _http.GetExchangeAsync(url, headers, maxBytes: 2 * 1024 * 1024,
                    cancellationToken: cancellationToken, scopeRedirectHeaders: true, requestTimeout: _requestTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
            {
                return null;
            }
            finally
            {
                _requestGate.Release();
            }

            if (!MediaRequestHeaders.SameOrigin(requestUri, exchange.Payload.FinalUri)) return null;

            if (exchange.StatusCode == (HttpStatusCode)429 && attempt == 1)
            {
                var waitSeconds = 2;
                if (exchange.ResponseHeaders is not null &&
                    exchange.ResponseHeaders.TryGetValue("retry-after", out var retryRaw) &&
                    double.TryParse(retryRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSeconds))
                    waitSeconds = (int)Math.Clamp(parsedSeconds, 1, 5);
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if ((int)exchange.StatusCode < 200 || (int)exchange.StatusCode >= 300) return null;
            try
            {
                return JsonDocument.Parse(exchange.Payload.Content);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return null;
    }

    private async Task<(bool Hit, TmdbMetadata? Value)> ReadCacheAsync(string key, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (_memory.TryGetValue(key, out var memory))
        {
            if (memory.Expires > now) return (true, memory.Value);
            _memory.TryRemove(key, out _);
        }
        var entry = await _database.GetMetadataAsync(key, token).ConfigureAwait(false);
        if (entry is null || entry.ExpiresAt <= now) return (false, null);
        var value = string.IsNullOrWhiteSpace(entry.Json) ? null : Deserialize(entry.Json);
        if (value is null && !string.IsNullOrWhiteSpace(entry.Json)) return (false, null);
        CacheInMemory(key, value, entry.ExpiresAt);
        return (true, value);
    }

    private async Task WriteCacheAsync(string key, TmdbMetadata? value, CancellationToken token)
    {
        var expiry = DateTimeOffset.UtcNow.Add(value is null ? NegativeTtl : PositiveTtl);
        CacheInMemory(key, value, expiry);
        try
        {
            var json = value is null ? string.Empty : JsonSerializer.Serialize(value, JsonUtil.Options);
            await _database.SaveMetadataAsync(key, json, expiry, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"TMDB 缓存写入失败: {ex.GetType().Name}");
        }
    }

    private void CacheInMemory(string key, TmdbMetadata? value, DateTimeOffset expires)
    {
        if (_memory.Count >= MaxMemoryEntries) _memory.Clear();
        _memory[key] = (value, expires);
    }

    private static TmdbMetadata? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<TmdbMetadata>(json, JsonUtil.Options); }
        catch (JsonException) { return null; }
    }

    public static string DisplayRating(VodItem? source, TmdbMetadata? tmdb)
    {
        if (!string.IsNullOrWhiteSpace(source?.Rating)) return source.Rating!;
        return tmdb?.Rating ?? string.Empty;
    }

    public static string DisplayOverview(VodItem? source, TmdbMetadata? tmdb)
    {
        if (!string.IsNullOrWhiteSpace(source?.Description)) return source.Description;
        return tmdb?.Overview ?? string.Empty;
    }

    public static string GenresText(TmdbMetadata? tmdb, int max = 4)
    {
        if (tmdb is null || tmdb.Genres.Count == 0) return string.Empty;
        return string.Join(" / ", tmdb.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Take(Math.Max(1, max)));
    }

    public static string CastNamesText(TmdbMetadata? tmdb, int max = 12)
    {
        if (tmdb is null || tmdb.Cast.Count == 0) return string.Empty;
        return string.Join("、", tmdb.Cast.Select(c => c.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Take(Math.Max(1, max)));
    }

    public static string CastRolesText(TmdbMetadata? tmdb, int max = 18)
    {
        if (tmdb is null || tmdb.Cast.Count == 0) return string.Empty;
        return string.Join("\n", tmdb.Cast.Where(c => !string.IsNullOrWhiteSpace(c.Name)).Take(Math.Max(1, max))
            .Select(c => string.IsNullOrWhiteSpace(c.Character) ? c.Name : $"{c.Name}  饰  {c.Character}"));
    }

    internal sealed record TmdbParsedTitle(string Title, int? Season, string Year);

    internal static TmdbParsedTitle ParseTitle(string rawTitle, string? rawYear = "")
    {
        var working = rawTitle.Trim();
        int? season = null;
        var seasonMatch = SeasonCnRegex().Match(working);
        if (!seasonMatch.Success) seasonMatch = SeasonEnRegex().Match(working);
        if (seasonMatch.Success)
        {
            season = ChineseOrArabicInt(seasonMatch.Groups[1].Value);
            working = working.Remove(seasonMatch.Index, seasonMatch.Length);
        }
        var yearMatch = YearRegex().Match(rawYear ?? string.Empty);
        if (!yearMatch.Success) yearMatch = YearRegex().Match(working);
        var year = yearMatch.Success ? yearMatch.Value : string.Empty;
        working = NoiseRegex().Replace(working, " ");
        working = TrailingSeparatorsRegex().Replace(working, string.Empty);
        working = WhitespaceRegex().Replace(working, " ").Trim();
        return new TmdbParsedTitle(working.Length == 0 ? rawTitle.Trim() : working, season, year);
    }

    private static int ChineseDigit(char value) => value switch
    {
        '一' => 1, '二' => 2, '三' => 3, '四' => 4, '五' => 5,
        '六' => 6, '七' => 7, '八' => 8, '九' => 9, _ => 0
    };

    private static int? ChineseOrArabicInt(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number is >= 1 and <= 50 ? number : null;
        if (raw == "十") return 10;
        if (raw.Length == 1) return ChineseDigit(raw[0]) is { } single and > 0 ? single : null;
        if (raw.Length == 2 && raw[0] == '十')
        {
            var ones = ChineseDigit(raw[1]);
            return ones > 0 ? 10 + ones : null;
        }
        if (raw.Length == 2 && raw[1] == '十')
        {
            var tens = ChineseDigit(raw[0]);
            return tens > 0 ? tens * 10 : null;
        }
        if (raw.Length == 3 && raw[1] == '十')
        {
            var tens = ChineseDigit(raw[0]);
            var ones = ChineseDigit(raw[2]);
            var combined = tens * 10 + ones;
            return tens > 0 && ones > 0 && combined is >= 1 and <= 50 ? combined : null;
        }
        return null;
    }

    internal static int MatchConfidence(string query, string queryYear, string candidateTitle, string originalTitle,
        string candidateYear, bool preferTv, bool isTv)
    {
        var q = NormalizeForMatch(query);
        if (q.Length == 0) return 0;
        var c1 = NormalizeForMatch(candidateTitle);
        var c2 = NormalizeForMatch(originalTitle);
        var score = q == c1 || q == c2 ? 90
            : c1.StartsWith(q, StringComparison.Ordinal) || q.StartsWith(c1, StringComparison.Ordinal) ||
              (c2.Length > 0 && (c2.StartsWith(q, StringComparison.Ordinal) || q.StartsWith(c2, StringComparison.Ordinal))) ? 72
            : c1.Contains(q, StringComparison.Ordinal) || q.Contains(c1, StringComparison.Ordinal) ? 55 : 0;
        if (queryYear.Length > 0 && candidateYear.Length > 0 &&
            int.TryParse(queryYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var qy) &&
            int.TryParse(candidateYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cy))
            score += Math.Abs(qy - cy) switch { 0 => 20, 1 => 8, _ => -25 };
        if (preferTv == isTv) score += 5;
        return Math.Max(0, score);
    }

    private static bool IsTvLike(VodItem item) =>
        item.TypeName.Contains('剧', StringComparison.Ordinal) ||
        item.TypeName.Contains("电视", StringComparison.OrdinalIgnoreCase) ||
        item.TypeName.Contains("综艺", StringComparison.Ordinal) ||
        item.TypeName.Contains("动漫", StringComparison.Ordinal);

    private static string NormalizeForMatch(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch) || ch is ':' or '：' or '·' or '-' or '_' or '.' or ',' or '!' or '?' or '！' or '？' or '，' or '。') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string FirstNonBlank(string first, string second) => first.Length > 0 ? first : second;

    private static string FormatRating(double value) =>
        value > 0 ? value.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;

    private static string BuildCacheKey(string raw) =>
        "tmdb:detail:v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..24];

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    private static long ReadInt64(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var result) ? result : 0;

    private static int ReadInt32(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result) ? result : 0;

    private static double ReadDouble(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var result) ? result : 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _requestGate.Dispose();
    }

    [GeneratedRegex(@"(?:第\s*([0-9一二三四五六七八九十]+)\s*季)", RegexOptions.CultureInvariant)]
    private static partial Regex SeasonCnRegex();

    [GeneratedRegex(@"\bS(?:eason)?\s*0?([1-9][0-9]?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonEnRegex();

    [GeneratedRegex(@"(19|20)\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?:\[[^\]]*\]|【[^】]*】|\((?:19|20)\d{2}\)|\b(?:4K|2160p|1080p|720p|HDR|DV|HEVC|H\.?26[45]|HD|BD|TC|TS|CAM|BluRay|WEB-?DL|WEBRip|Remux|AAC|AC3|DTS)\b|更新至\s*\d+\s*集|全\s*\d+\s*集|已完结|完结|国语|粤语|中字|双语|简体|繁体|高清|超清|蓝光|未删减|修复版|导演剪辑版)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseRegex();

    [GeneratedRegex(@"[·•:：/\\|]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSeparatorsRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
