using TV.Services.Http;

namespace TV.Services.Spider;

/// <summary>The Android host's fixed-port HLS wrapper, rather than a spider-owned proxy.</summary>
internal static class AndroidHostMedia
{
    internal static bool TryGetHlsTarget(string address, out Uri target)
    {
        target = null!;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var wrapper) || wrapper.Scheme != "http" ||
            wrapper.Port != 9997 || wrapper.Host is not ("127.0.0.1" or "localhost") ||
            wrapper.AbsolutePath != "/m3u8" || wrapper.UserInfo.Length != 0 || wrapper.Fragment.Length != 0)
            return false;
        var fields = wrapper.Query.TrimStart('?').Split('&');
        if (fields.Length != 1) return false;
        var pair = fields[0].Split('=', 2);
        if (pair.Length != 2 || pair[0] != "url") return false;
        try
        {
            var value = Uri.UnescapeDataString(pair[1].Replace("+", " "));
            if (!Uri.TryCreate(value, UriKind.Absolute, out var media) || media.Scheme is not ("http" or "https") ||
                media.UserInfo.Length != 0 || media.IsLoopback || DnsResolverService.IsLocalOrLanHost(media.Host)) return false;
            target = media;
            return true;
        }
        catch (UriFormatException) { return false; }
    }
}
