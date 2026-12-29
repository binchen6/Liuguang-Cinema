using System.Collections.Concurrent;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Vod;

public sealed class PlayUrlResolver
{
    private readonly SourceHttpClient _http;
    private readonly ConcurrentDictionary<string, long> _parserCooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    public PlayUrlResolver(SourceHttpClient http) => _http = http;

    public async Task<string> ResolveAsync(string url, IReadOnlyList<ParseSource> parses, IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        if (IsDirectMedia(url) || parses.Count == 0) return url;
        var now = Environment.TickCount64;
        var ordered = parses.Where(item => item.Type is 0 or 1 && !string.IsNullOrWhiteSpace(item.Url))
            .OrderBy(item => _parserCooldownUntil.TryGetValue(item.Url, out var until) && until > now ? 1 : 0)
            .Take(4).ToList();
        using var remaining = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = ordered.Select((parse, index) => ResolveAttemptAsync(parse.Url, url, headers, index, remaining.Token)).ToList();
        try
        {
            while (attempts.Count > 0)
            {
                var completed = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(completed);
                cancellationToken.ThrowIfCancellationRequested();
                if (await completed.ConfigureAwait(false) is { } resolved) return resolved;
            }
            return url;
        }
        finally
        {
            await remaining.CancelAsync();
            await ((Task)Task.WhenAll(attempts)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<string?> ResolveAttemptAsync(string parserAddress, string url, IReadOnlyDictionary<string, string>? headers,
        int index, CancellationToken token)
    {
        try
        {
            if (index > 0) await Task.Delay(TimeSpan.FromMilliseconds(index * 350), token).ConfigureAwait(false);
            if (!TryBuildParserRequest(parserAddress, url, out var parser)) return null;
            var scoped = headers is not null && Uri.TryCreate(url, UriKind.Absolute, out var original)
                ? MediaRequestHeaders.ForTarget(headers, original, parser) : null;
            var response = await _http.GetBytesAsync(parser.AbsoluteUri, scoped, 512 * 1024,
                token, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(6)).ConfigureAwait(false);
            using var document = JsonDocument.Parse(response.Content);
            if (!TryFindUrl(document.RootElement, out var resolved))
            {
                MarkParserFailure(parserAddress);
                return null;
            }
            _parserCooldownUntil.TryRemove(parserAddress, out _);
            if (MagnetPlayback.TryParse(resolved, out _)) return resolved;
            return Uri.TryCreate(resolved, UriKind.Absolute, out var address) && IsSafePublicParserTarget(address)
                ? address.AbsoluteUri : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException)
        {
            MarkParserFailure(parserAddress);
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
    }

    private void MarkParserFailure(string parserAddress)
    {
        if (_parserCooldownUntil.Count > 128) _parserCooldownUntil.Clear();
        _parserCooldownUntil[parserAddress] = Environment.TickCount64 + 60_000;
    }

    internal static bool IsSafePublicParserTarget(Uri uri) =>
        SourceHttpClient.IsPublicHttpAddress(uri) && !DnsResolverService.IsLocalOrLanHost(uri.IdnHost);

    internal static bool TryBuildParserRequest(string parser, string mediaAddress, out Uri uri)
    {
        uri = null!;
        var input = Uri.EscapeDataString(mediaAddress);
        if (parser.Contains("{url}", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(parser.Replace("{url}", input, StringComparison.OrdinalIgnoreCase), UriKind.Absolute, out uri!) &&
                IsSafePublicParserTarget(uri);
        if (!Uri.TryCreate(parser, UriKind.Absolute, out var endpoint) || !IsSafePublicParserTarget(endpoint)) return false;
        var fields = endpoint.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(field => !field.Split('=', 2)[0].Equals("url", StringComparison.OrdinalIgnoreCase));
        uri = new UriBuilder(endpoint) { Query = string.Join('&', fields.Append("url=" + input)), Fragment = "" }.Uri;
        return true;
    }

    private static bool IsDirectMedia(string url) => IsDirectMediaUrl(url);

    public static bool IsDirectMediaUrl(string url)
    {
        if (MagnetPlayback.IsMagnet(url)) return MagnetPlayback.TryParse(url, out _);
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".flv", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".f4v", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".wmv", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".3gp", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mpg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mpeg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
            || TV.Models.AudioMedia.IsAudio(url)
            || url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryFindUrl(JsonElement element, out string url)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "url", "playurl", "play_url", "magnet" })
            {
                if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    url = value.GetString() ?? string.Empty;
                    if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || MagnetPlayback.TryParse(url, out _)) return true;
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("header") || property.NameEquals("headers")) continue;
                if (TryFindUrl(property.Value, out url)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) if (TryFindUrl(item, out url)) return true;
        }
        url = string.Empty;
        return false;
    }
}
