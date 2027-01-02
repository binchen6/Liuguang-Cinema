using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.Services.Vod;

namespace TV.Services.Link;

/// <summary>Canonical representation shared with Android. No URLs or account material on the wire.</summary>
internal static class LinkIdentity
{
    public static bool Eligible(SiteUnavailableException? notice) => notice?.Reason is
        "android-native-library" or "arm-so-protected" or "encrypted-native-ext" or "remote-dex-loader"
        or "native-crypto-unverified" or "desktop-adapter-unavailable" or "pack-unadaptable" or "pack-info-only"
        or "amns-tsty-signature" or "amns-hxq-signature" or "amns-hema-session" or "android-link-unavailable";

    private sealed record DigestCacheEntry(
        SourceTool Tool,
        string Key,
        string Api,
        string RepositoryUrl,
        string LocalLinkIdentity,
        string RepositoryKey,
        int Type,
        string EffectiveJar,
        string? PlayUrl,
        string? ExtRaw,
        string? HeaderRaw,
        string Digest);

    private static readonly ConditionalWeakTable<SourceSite, DigestCacheEntry> Digests = new();

    public static string Digest(SourceSite site)
    {
        var extRaw = site.Ext.ValueKind == JsonValueKind.Undefined ? null : site.Ext.GetRawText();
        var headerRaw = site.Header.ValueKind == JsonValueKind.Undefined ? null : site.Header.GetRawText();
        var jar = site.EffectiveJar;
        if (Digests.TryGetValue(site, out var cached) &&
            cached.Tool == site.Tool &&
            cached.Type == site.Type &&
            string.Equals(cached.Key, site.Key, StringComparison.Ordinal) &&
            string.Equals(cached.Api, site.Api, StringComparison.Ordinal) &&
            string.Equals(cached.RepositoryUrl, site.RepositoryUrl, StringComparison.Ordinal) &&
            string.Equals(cached.LocalLinkIdentity, site.LocalLinkIdentity, StringComparison.Ordinal) &&
            string.Equals(cached.RepositoryKey, site.RepositoryKey, StringComparison.Ordinal) &&
            string.Equals(cached.EffectiveJar, jar, StringComparison.Ordinal) &&
            string.Equals(cached.PlayUrl, site.PlayUrl, StringComparison.Ordinal) &&
            string.Equals(cached.ExtRaw, extRaw, StringComparison.Ordinal) &&
            string.Equals(cached.HeaderRaw, headerRaw, StringComparison.Ordinal))
            return cached.Digest;

        var computed = ComputeDigest(site);
        Digests.AddOrUpdate(site, new DigestCacheEntry(
            site.Tool, site.Key, site.Api, site.RepositoryUrl, site.LocalLinkIdentity,
            site.RepositoryKey, site.Type, jar, site.PlayUrl, extRaw, headerRaw, computed));
        return computed;
    }

    private static string ComputeDigest(SourceSite site)
    {
        // A settings, drive or marketplace component can provide its own directory.
        // This digest alone grants no access. The phone must announce the exact match.
        if (site.Tool == SourceTool.Push || site.Key.Length == 0 || site.Api.Length == 0) return "";
        var source = site.RepositoryUrl.Trim();
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            if (site.LocalLinkIdentity.Length == 0) return "";
            source = site.LocalLinkIdentity;
        }
        return Digest(site, source);
    }

    internal static string Digest(SourceSite site, string source)
    {
        if (Vod.Native.BilibiliVodProvider.ReservedKey(site.Key)) return "";
        var text = new StringBuilder("LGC1");
        void Field(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        void Append(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    text.Append('{');
                    foreach (var pair in item.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        Field(pair.Name);
                        Append(pair.Value);
                    }
                    text.Append('}');
                    break;
                case JsonValueKind.Array:
                    text.Append('[');
                    foreach (var entry in item.EnumerateArray()) Append(entry);
                    text.Append(']');
                    break;
                case JsonValueKind.String: text.Append('s'); Field(item.GetString() ?? ""); break;
                case JsonValueKind.True: text.Append('t'); break;
                case JsonValueKind.False: text.Append('f'); break;
                case JsonValueKind.Number: text.Append('n'); Field(item.GetRawText()); break;
                default: text.Append('-'); break;
            }
        }

        Field(source);
        Field(site.RepositoryKey.Trim());
        Field(site.Type.ToString(CultureInfo.InvariantCulture));
        Field(site.Api.Trim());
        Field(site.EffectiveJar);
        Field(site.PlayUrl?.Trim() ?? "");
        Append(site.Ext);
        Append(site.Header);
        return Hash(text.ToString());
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
