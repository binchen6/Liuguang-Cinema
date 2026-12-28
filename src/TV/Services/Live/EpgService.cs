using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Live;

internal sealed record EpgProgram(string ChannelId, string Title, string Description, DateTimeOffset Start, DateTimeOffset End);

public sealed class EpgService : IDisposable
{
    private sealed record Cache(DateTimeOffset LoadedAt, Dictionary<string, EpgProgram[]> ProgramsByChannel, Dictionary<string, List<string>> NameToChannelIds);
    private readonly SourceHttpClient _http;
    private readonly Dictionary<string, Cache> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<Cache>>> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private int _disposed;

    public EpgService(SourceHttpClient http)
    {
        _http = http;
        _lifetimeToken = _lifetime.Token;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lifetime.Cancel();
        }
        // Keep _lifetime and _lock alive so in-flight HTTP/cache readers unwind cleanly without ObjectDisposedException.
    }

    public async Task<string?> GetCurrentProgramAsync(LiveChannel channel, CancellationToken cancellationToken = default)
    {
        var schedule = await GetScheduleAsync(channel, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var current = schedule.FirstOrDefault(program => program.Start <= now && program.End > now);
        return current is null ? null :
            $"{current.Title}  {current.Start.ToLocalTime():HH:mm}–{current.End.ToLocalTime():HH:mm}" +
            (string.IsNullOrWhiteSpace(current.Description) ? string.Empty : $"\n{current.Description}");
    }

    internal async Task<EpgProgram[]> GetScheduleAsync(LiveChannel channel, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(channel.EpgUrl)) return [];
        var name = string.IsNullOrWhiteSpace(channel.EpgName) ? channel.Name : channel.EpgName;
        var url = channel.EpgUrl.Replace("{name}", Uri.EscapeDataString(name), StringComparison.OrdinalIgnoreCase);
        if (channel.PublicOnly && (!Uri.TryCreate(url,UriKind.Absolute,out var guide) || !LiveService.PublicWeb(guide))) return [];
        var cacheKey = channel.PublicOnly ? "public\n" + url : url;
        Cache? cache = null;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(cacheKey, out var cached) && cached.LoadedAt >= DateTimeOffset.UtcNow.AddMinutes(-10)) cache = cached;
        }
        finally { _lock.Release(); }
        if (cache is null)
        {
            cache = await SharedRequests.ReadAsync(_pending, cacheKey, () => LoadCacheAsync(url,cacheKey,channel.PublicOnly), cancellationToken).ConfigureAwait(false);
        }
        var now = DateTimeOffset.UtcNow;
        var earliest = now.AddDays(-(channel.Archive?.Days ?? 1));
        var candidateIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawId in new[] { channel.EpgId, name, channel.Name })
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            if (seenIds.Add(rawId)) candidateIds.Add(rawId);
            if (cache.NameToChannelIds.TryGetValue(rawId, out var mappedIds))
            {
                foreach (var mapped in mappedIds)
                    if (seenIds.Add(mapped)) candidateIds.Add(mapped);
            }
            var norm = NormalizeChannelKey(rawId);
            if (norm.Length > 0 && cache.NameToChannelIds.TryGetValue("~" + norm, out var normIds))
            {
                foreach (var mapped in normIds)
                    if (seenIds.Add(mapped)) candidateIds.Add(mapped);
            }
            var stripped = StripQualitySuffix(norm);
            if (stripped.Length > 0 && stripped != norm && cache.NameToChannelIds.TryGetValue("~" + stripped, out var strippedIds))
            {
                foreach (var mapped in strippedIds)
                    if (seenIds.Add(mapped)) candidateIds.Add(mapped);
            }
        }
        foreach (var id in candidateIds)
        {
            var schedule = cache.ProgramsByChannel.TryGetValue(id, out var programs)
                ? programs.Where(program => program.End > earliest && program.Start < now.AddDays(2)).ToArray()
                : [];
            if (schedule.Length > 0) return schedule;
        }
        return [];
    }

    private async Task<Cache> LoadCacheAsync(string url, string cacheKey, bool publicOnly)
    {
        using var route = publicOnly ? new SourceHttpClient(null,null,false,publicOnly:true) : null;
        var payload = await (route ?? _http).GetBytesAsync(url, maxBytes: 32 * 1024 * 1024, cancellationToken: _lifetimeToken, scopeRedirectHeaders: true).ConfigureAwait(false);
        var loadedAt = DateTimeOffset.UtcNow;
        var (programs, nameMap) = Parse(payload.Content, loadedAt);
        var cache = new Cache(loadedAt, programs.GroupBy(program => program.ChannelId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(program => program.Start).ToArray(), StringComparer.OrdinalIgnoreCase), nameMap);
        await _lock.WaitAsync(_lifetimeToken).ConfigureAwait(false);
        try
        {
            if (_cache.Count >= 8 && !_cache.ContainsKey(cacheKey))
                _cache.Remove(_cache.MinBy(pair => pair.Value.LoadedAt).Key);
            _cache[cacheKey] = cache;
        }
        finally { _lock.Release(); }
        return cache;
    }

    internal static (List<EpgProgram> Programs, Dictionary<string, List<string>> NameToChannelIds) Parse(byte[] xml, DateTimeOffset loadedAt)
    {
        using var data = new MemoryStream(xml, writable: false);
        using Stream stream = xml is [0x1f, 0x8b, ..] ? new GZipStream(data, CompressionMode.Decompress) : data;
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 128 * 1024 * 1024
        });
        var result = new List<EpgProgram>();
        var nameMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var first = loadedAt.AddDays(-14);
        var last = loadedAt.AddDays(2).AddMinutes(10);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.Name == "channel")
            {
                var channelId = reader.GetAttribute("id")?.Trim() ?? string.Empty;
                if (channelId.Length == 0) continue;
                using var subtree = reader.ReadSubtree();
                subtree.MoveToContent();
                var element = XElement.Load(subtree);
                foreach (var display in element.Elements("display-name"))
                {
                    var label = display.Value.Trim();
                    if (label.Length == 0) continue;
                    void Register(string key)
                    {
                        if (key.Length == 0) return;
                        if (!nameMap.TryGetValue(key, out var ids))
                        {
                            ids = [];
                            nameMap[key] = ids;
                        }
                        if (!ids.Contains(channelId, StringComparer.OrdinalIgnoreCase)) ids.Add(channelId);
                    }
                    Register(label);
                    var norm = NormalizeChannelKey(label);
                    if (norm.Length > 0)
                    {
                        Register("~" + norm);
                        var stripped = StripQualitySuffix(norm);
                        if (stripped != norm) Register("~" + stripped);
                    }
                }
                continue;
            }
            if (reader.Name != "programme") continue;
            var channel = reader.GetAttribute("channel") ?? string.Empty;
            var start = ParseTime(reader.GetAttribute("start"));
            var end = ParseTime(reader.GetAttribute("stop"));
            if (channel.Length == 0 || start == default || end <= start || end <= first || start > last) continue;
            using var progSubtree = reader.ReadSubtree();
            progSubtree.MoveToContent();
            var progElement = XElement.Load(progSubtree);
            result.Add(new EpgProgram(channel, progElement.Element("title")?.Value.Trim() ?? string.Empty,
                progElement.Element("desc")?.Value.Trim() ?? string.Empty, start, end));
        }
        return (result, nameMap);
    }

    internal static string NormalizeChannelKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw.ToLowerInvariant())
            if (char.IsLetterOrDigit(ch) || ch is >= '\u4e00' and <= '\u9fff') sb.Append(ch);
        return sb.ToString();
    }

    private static string StripQualitySuffix(string key) =>
        System.Text.RegularExpressions.Regex.Replace(key, "(?:4k|8k|uhd|fhd|hd|sd|超清|高清|标清|综合|卫视高清)$", "") is { Length: > 0 } s ? s : key;

    private static DateTimeOffset ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return default;
        var text = value.Trim();
        if (text.EndsWith("UTC", StringComparison.OrdinalIgnoreCase)) text = text[..^3].TrimEnd() + " +00:00";
        else if (text.EndsWith('Z')) text = text[..^1].TrimEnd() + " +00:00";
        if (text.Length >= 17 && text[^5] is '+' or '-' && text.AsSpan(text.Length - 4).IndexOfAnyExceptInRange('0', '9') < 0)
            text = text.Insert(text.Length - 2, ":");
        return DateTimeOffset.TryParseExact(text, ["yyyyMMddHHmmss zzz", "yyyyMMddHHmmsszzz", "yyyyMMddHHmm zzz", "yyyyMMddHHmmzzz", "yyyyMMddHHmmss", "yyyyMMddHHmm"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result : default;
    }
}
