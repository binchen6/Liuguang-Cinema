using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Playback;

internal static class Mp3VideoOverride
{
    internal const string StorageKey = "local.mp3AsMp4.v1";
    internal const string VideoMode = "video";
    internal const string AudioMode = "audio";
    private const string AudioPrefix = "audio:";
    private const int MaxKeys = 256;
    private const int MaxConfirmedAudio = 128;

    private static readonly string[] AudioExtensionValues =
    [
        "mp3", "m4a", "flac", "wav", "aac", "ogg", "opus", "wma", "ape", "mka", "amr", "alac", "dsf", "dff"
    ];
    internal static readonly IReadOnlySet<string> AudioExtensions = new HashSet<string>(AudioExtensionValues, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "ts", "flv", "mov", "webm", "m3u8", "avi", "rmvb", "wmv", "m4v", "mpg", "mpeg", "f4v"
    };
    private static readonly Regex VideoVisualPattern = new(@"(?:MV|演唱会|concert|\blive\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex MusicPattern = new(
        @"音乐(?!剧|电影)|歌曲|专辑|唱片|单曲|有声书|有声小说|听书|电台|广播|相声|评书|播客|纯音乐|伴奏|无损音乐|hifi|hi-res|album|podcast|audiobook|soundtrack|\bost\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex VideoSeriesPattern = new(
        @"第\s*\d+\s*[集话期回季]|S\d{1,2}E\d{1,3}|(?:^|[^a-z])(?:EP?|SP)\d{1,3}|1080[pi]|2160[pi]|720[pi]|4K|HDR|DV|HEVC|H\.?26[45]|x26[45]|BluRay|BDRip|WEB-?DL|WEBRip|HDTV|国语|粤语|中字|双语|全\s*\d+\s*集|更至",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex HexSitePattern = new("^[0-9a-f]{64}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly SemaphoreSlim StoreLock = new(1, 1);
    private static readonly object ConfirmedGate = new();
    private static readonly List<string> ConfirmedAudio = [];

    internal enum SeriesKind
    {
        Music,
        NonMusicSeries,
        Uncertain
    }

    internal static string ExtensionOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var clean = value.Trim();
        var cut = clean.IndexOfAny(['?', '#']);
        if (cut >= 0) clean = clean[..cut].Trim();
        var slash = Math.Max(clean.LastIndexOf('/'), clean.LastIndexOf('\\'));
        var dot = clean.LastIndexOf('.');
        return dot <= slash || dot < 0 || dot == clean.Length - 1
            ? string.Empty
            : clean[(dot + 1)..].ToLowerInvariant();
    }

    private static Episode? CurrentEpisode(PlaybackRequest request) =>
        request.Lines.ElementAtOrDefault(request.LineIndex)?.Episodes.ElementAtOrDefault(request.EpisodeIndex);

    private static string EpisodeName(PlaybackRequest request) => CurrentEpisode(request)?.Name ?? string.Empty;
    private static string EpisodeUrl(PlaybackRequest request) => CurrentEpisode(request)?.Url ?? string.Empty;

    internal static bool IsMusicExtensionFile(PlaybackRequest request)
    {
        return AudioExtensions.Contains(ExtensionOf(EpisodeName(request))) ||
            AudioExtensions.Contains(ExtensionOf(request.Item?.Name)) ||
            AudioExtensions.Contains(ExtensionOf(EpisodeUrl(request))) ||
            AudioExtensions.Contains(ExtensionOf(request.Url)) ||
            AudioExtensions.Contains(ExtensionOf(request.Title));
    }

    internal static bool IsMusicExtensionCandidate(PlaybackRequest request)
    {
        if (request.Kind != PlaybackKind.Vod || request.IsDiscImage || request.IsIncomingCast ||
            request.Magnet is not null || MagnetPlayback.IsMagnet(request.Url)) return false;
        return request.AudioExtensionVideo || IsMusicExtensionFile(request);
    }

    internal static string SeriesKey(PlaybackRequest request)
    {
        var totalEpisodes = request.Lines.Sum(line => line.Episodes.Count);
        var currentUrl = EpisodeUrl(request) is { Length: > 0 } epUrl ? epUrl : request.Url;
        string identity;
        if (string.Equals(request.SiteKey, "local", StringComparison.OrdinalIgnoreCase))
        {
            var folder = DirectoryFromPath(currentUrl) ?? DirectoryFromPath(request.Url) ?? request.VodId;
            identity = "dir:" + folder;
        }
        else if (RepositorySiteKeyConverter.ServerKey(request.SiteKey) ||
            request.SiteKey.StartsWith("server:", StringComparison.OrdinalIgnoreCase))
        {
            var path = StripToPath(currentUrl) ?? StripToPath(request.VodId) ?? StripToPath(request.Item?.Id);
            var slash = path is null ? -1 : Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            identity = totalEpisodes <= 1 && slash > 0 ? "dir:" + path![..slash] :
                request.Item?.Id is { Length: > 0 } serverItemId ? serverItemId : request.VodId;
        }
        else
        {
            identity = request.Item?.Id is { Length: > 0 } itemId ? itemId :
                request.VodId.Length > 0 ? request.VodId : request.Title;
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.SiteKey + "\n" + identity)));
    }

    private static string? DirectoryFromPath(string? value)
    {
        var path = StripToPath(value);
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            return string.IsNullOrWhiteSpace(dir) ? null : dir.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? StripToPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        if (Uri.TryCreate(clean, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile) return uri.LocalPath;
            if (uri.Scheme is "http" or "https" or "magnet") return null;
        }
        var cut = clean.IndexOfAny(['?', '#']);
        return cut >= 0 ? clean[..cut] : clean;
    }

    internal static SeriesKind Classify(PlaybackRequest request)
    {
        if (request.Kind != PlaybackKind.Vod || request.IsDiscImage) return SeriesKind.Music;
        var line = request.Lines.ElementAtOrDefault(request.LineIndex);
        var lineName = line?.Name ?? string.Empty;
        var totalEpisodes = request.Lines.Sum(item => item.Episodes.Count);
        var isLocalLike = string.Equals(request.SiteKey, "local", StringComparison.OrdinalIgnoreCase) ||
            RepositorySiteKeyConverter.ServerKey(request.SiteKey) ||
            request.SiteKey.StartsWith("server:", StringComparison.OrdinalIgnoreCase);
        var remark = request.Item?.Remarks ?? string.Empty;
        if (isLocalLike && totalEpisodes <= 1 && remark.Trim() == "音乐") remark = string.Empty;
        var filmName = request.Item?.Name is { Length: > 0 } itemName ? itemName : request.Title;
        var musicFields = new[] { request.Item?.TypeName ?? string.Empty, filmName, lineName, remark };
        var visualMusic = musicFields.Any(field => field.Length > 0 && VideoVisualPattern.IsMatch(field));
        if (!visualMusic && musicFields.Any(field => field.Length > 0 && MusicPattern.IsMatch(field)))
            return SeriesKind.Music;
        if (!request.IsMusic && !IsMusicExtensionFile(request)) return SeriesKind.NonMusicSeries;

        var hasSiblingVideo = request.Lines.Any(item => item.Episodes.Count > 1 &&
            item.Episodes.Any(ep => VideoExtensions.Contains(ExtensionOf(ep.Name)) ||
                VideoExtensions.Contains(ExtensionOf(ep.Url))));
        var videoCue = VideoSeriesPattern.IsMatch(filmName) || VideoSeriesPattern.IsMatch(EpisodeName(request)) ||
            VideoSeriesPattern.IsMatch(request.VodId) || VideoSeriesPattern.IsMatch(request.Item?.Remarks ?? string.Empty);
        if (hasSiblingVideo || videoCue || HexSitePattern.IsMatch(request.SiteKey))
            return SeriesKind.NonMusicSeries;
        return SeriesKind.Uncertain;
    }

    internal static string? ReadMode(IReadOnlyCollection<string> entries, string seriesKey) =>
        entries.Contains(seriesKey, StringComparer.Ordinal) ? VideoMode :
        entries.Contains(AudioPrefix + seriesKey, StringComparer.Ordinal) ? AudioMode : null;

    private static async Task<List<string>> ReadEntriesAsync(DatabaseService database, CancellationToken token)
    {
        var raw = await database.GetSettingAsync(StorageKey, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) is { } items
                ? items.Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.Ordinal).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static async Task<string?> GetModeAsync(DatabaseService database, PlaybackRequest request,
        CancellationToken token = default) =>
        ReadMode(await ReadEntriesAsync(database, token).ConfigureAwait(false), SeriesKey(request));

    internal static async Task SetEnabledAsync(DatabaseService database, PlaybackRequest request, bool enabled,
        CancellationToken token = default)
    {
        if (!IsMusicExtensionCandidate(request)) return;
        var key = SeriesKey(request);
        var mode = enabled ? VideoMode : Classify(request) == SeriesKind.NonMusicSeries ? AudioMode : null;
        await StoreLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var entries = await ReadEntriesAsync(database, token).ConfigureAwait(false);
            entries.RemoveAll(entry => string.Equals(entry, key, StringComparison.Ordinal) ||
                string.Equals(entry, AudioPrefix + key, StringComparison.Ordinal));
            if (mode == VideoMode) entries.Add(key);
            else if (mode == AudioMode) entries.Add(AudioPrefix + key);
            while (entries.Count > MaxKeys) entries.RemoveAt(0);
            await database.SetSettingAsync(StorageKey, JsonSerializer.Serialize(entries), token).ConfigureAwait(false);
        }
        finally { StoreLock.Release(); }

        if (enabled)
            lock (ConfirmedGate) ConfirmedAudio.Remove(EpisodeIdentity(request));
    }

    internal static async Task ApplyAsync(DatabaseService database, PlaybackRequest request,
        CancellationToken token = default)
    {
        request.AudioExtensionVideo = false;
        if (!IsMusicExtensionCandidate(request)) return;
        var mode = await GetModeAsync(database, request, token).ConfigureAwait(false);
        Apply(request, mode, IsConfirmedAudio(request));
    }

    internal static void Apply(PlaybackRequest request, string? mode, bool confirmedAudio)
    {
        if (!IsMusicExtensionCandidate(request)) return;
        if (mode == VideoMode || (mode != AudioMode && !confirmedAudio && Classify(request) == SeriesKind.NonMusicSeries))
        {
            request.AudioExtensionVideo = true;
            request.IsMusic = false;
            request.HasFixedVideoTrack = false;
            return;
        }
        request.AudioExtensionVideo = false;
        request.IsMusic = true;
    }

    private static string EpisodeIdentity(PlaybackRequest request) =>
        EpisodeUrl(request) is { Length: > 0 } url ? url : request.Url;

    internal static void MarkConfirmedAudio(PlaybackRequest request)
    {
        var identity = EpisodeIdentity(request);
        if (string.IsNullOrWhiteSpace(identity)) return;
        lock (ConfirmedGate)
        {
            ConfirmedAudio.Remove(identity);
            while (ConfirmedAudio.Count >= MaxConfirmedAudio) ConfirmedAudio.RemoveAt(0);
            ConfirmedAudio.Add(identity);
        }
    }

    internal static bool IsConfirmedAudio(PlaybackRequest request)
    {
        lock (ConfirmedGate) return ConfirmedAudio.Contains(EpisodeIdentity(request), StringComparer.Ordinal);
    }
}
