using System.Text.Json;
using System.Text.Json.Serialization;

namespace TV.Models;

public sealed record ImportedRepository(string Url, string Name, ConfigDocument Document, string? GroupUrl = null, string? BackupUrl = null)
{
    public string AdapterIdentity { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResolvedUrl { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsLinked { get; init; }
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源" + Document.UzSummary;
    [JsonIgnore]
    public string Origin => Uri.TryCreate(Url, UriKind.Absolute, out var address) && address.Scheme is "https" or "http"
        ? address.IdnHost : "本地仓库";
    [JsonIgnore]
    public string Description => $"{Origin}   ·   {Document.Sites.Count} 点播   ·   {Document.Lives.Count} 直播" + Document.UzSummary
        + (string.IsNullOrWhiteSpace(BackupUrl) ? "" : "   ·   已设备用地址");
}

/// <summary>
/// A selectable source repository (either the built-in default repo or an imported single/sub repository).
/// </summary>
public sealed record SourceRepository(
    string Id,
    string Name,
    string Url,
    bool IsBuiltIn,
    ConfigDocument Document,
    string? GroupUrl = null)
{
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源" + Document.UzSummary;
    public string MenuLabel => $"{Name}（{Document.Sites.Count} 站）";
    public override string ToString() => Name;
}

public sealed record UzModule(string Name, string Api, int Type, string Version);

public sealed class ConfigDocument
{
    [JsonPropertyName("uzExtensions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UzModule>? UzExtensions { get; set; }
    [JsonIgnore] internal Services.Configuration.UzVideoCatalog? PendingVideos { get; set; }
    // Aggregate admission diagnostics only. Unknown config fields cannot supply these values.
    [JsonIgnore] public IReadOnlyDictionary<string,int>? UzVideoExclusions { get; internal set; }
    [JsonIgnore] internal int EntryCount => Sites.Count(s => !s.RequiresPhoneVideo) + Lives.Count + (UzExtensions?.Count ?? 0);
    [JsonIgnore] internal string UzSummary => UzExtensions is { Count: > 0 }
        ? Sites.Count(s => s.RequiresPhoneVideo) is > 0 and var count
            ? $" · {UzExtensions.Count} 个 UZ 扩展，{count} 个视频入口需手机授权"
            : $" · {UzExtensions.Count} 个扩展需 UZ 运行环境" : string.Empty;
    [JsonPropertyName("urls")] public List<ConfigDepot> Urls { get; set; } = [];
    [JsonPropertyName("storeHouse")] public List<StoreHouseEntry> StoreHouse { get; set; } = [];
    [JsonPropertyName("sites")] public List<SourceSite> Sites { get; set; } = [];
    [JsonPropertyName("lives"), JsonConverter(typeof(LiveSourceListConverter))] public List<LiveSource> Lives { get; set; } = [];
    [JsonPropertyName("parses")] public List<ParseSource> Parses { get; set; } = [];
    [JsonPropertyName("flags")] public List<string> Flags { get; set; } = [];
    [JsonPropertyName("ads")] public List<string> Ads { get; set; } = [];
    [JsonPropertyName("rules"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Rules { get; set; }
    [JsonPropertyName("msg")] public string? Message { get; set; }
    [JsonPropertyName("spider")] public string? Spider { get; set; }
}

public sealed class ConfigDepot
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
}

public sealed class StoreHouseEntry
{
    [JsonPropertyName("sourceName")] public string SourceName { get; set; } = string.Empty;
    [JsonPropertyName("sourceUrl")] public string SourceUrl { get; set; } = string.Empty;
}

// Files and configured media libraries belong to the application. Keep
// same-named sites usable. Escaping the whole prefix family makes
// [local, ~repo~local, ~repo~~repo~local] distinct and reversible.
internal sealed class RepositorySiteKeyConverter : JsonConverter<string>
{
    internal const string Prefix = "~repo~";

    internal const string ServerPrefix = "mediaserver:";
    internal static bool ServerKey(string? key) => key?.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase) == true;
    internal static bool HostKey(string? key) => HostKey(key.AsSpan().Trim());
    private static bool HostKey(ReadOnlySpan<char> key) =>
        key.Equals("local", StringComparison.OrdinalIgnoreCase) || key.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool InReservedFamily(string key)
    {
        var tail = key.AsSpan();
        while (tail.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) tail = tail[Prefix.Length..];
        return HostKey(tail);
    }

    internal static bool IsEscaped(string key) => key.StartsWith(Prefix, StringComparison.Ordinal) && InReservedFamily(key);
    internal static string Original(string key) => IsEscaped(key) ? key[Prefix.Length..] : key;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString()?.Trim() ?? "";
        return InReservedFamily(raw) ? Prefix + raw : raw;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Original(value));
}

public sealed class SourceSite : System.ComponentModel.INotifyPropertyChanged
{
    [JsonIgnore] internal bool IsPersonalBilibili { get; init; }
    [JsonIgnore] internal bool RequiresPhoneVideo => Api == Services.Configuration.UzVideoCatalog.Api;
    private string _key = "";
    [JsonPropertyName("key"), JsonConverter(typeof(RepositorySiteKeyConverter))]
    public string Key
    {
        get => _key;
        set => _key = RepositorySiteKeyConverter.HostKey(value) ? RepositorySiteKeyConverter.Prefix + value.Trim() : value ?? "";
    }
    [JsonIgnore] internal string RepositoryKey => RepositorySiteKeyConverter.Original(Key);
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("api")] public string Api { get; set; } = string.Empty;
    [JsonPropertyName("desktopApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DesktopApi { get; set; }
    [JsonPropertyName("ext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Ext { get; set; }
    [JsonPropertyName("jar")] public string Jar { get; set; } = string.Empty;
    [JsonPropertyName("playUrl")] public string PlayUrl { get; set; } = string.Empty;
    [JsonPropertyName("click")] public string Click { get; set; } = string.Empty;
    [JsonPropertyName("searchable"), JsonConverter(typeof(FlexibleIntConverter))] public int Searchable { get; set; } = 1;
    [JsonPropertyName("changeable"), JsonConverter(typeof(FlexibleIntConverter))] public int Changeable { get; set; } = 1;
    [JsonPropertyName("quickSearch"), JsonConverter(typeof(FlexibleIntConverter))] public int QuickSearch { get; set; } = 1;
    [JsonPropertyName("filterable"), JsonConverter(typeof(FlexibleIntConverter))] public int Filterable { get; set; } = 1;
    [JsonPropertyName("timeout")] public int Timeout { get; set; } = 30;
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }

    /// <summary>
    /// Repository-level spider JAR fallback populated when loading a repository, used when site.Jar is empty.
    /// </summary>
    [JsonIgnore] public string RepositorySpider { get; set; } = string.Empty;
    [JsonIgnore] internal string RepositoryUrl { get; set; } = string.Empty;
    [JsonIgnore] internal string LocalLinkIdentity { get; set; } = string.Empty;
    [JsonIgnore] internal string? RepositoryGroupUrl { get; set; }
    [JsonIgnore] internal string RepositoryFingerprint { get; set; } = string.Empty;
    [JsonIgnore] internal IReadOnlyList<string> RepositorySignature { get; set; } = [];

    [JsonIgnore] public string EffectiveJar => !string.IsNullOrWhiteSpace(Jar) ? Jar.Trim() : RepositorySpider.Trim();

    [JsonIgnore] public bool IsSupported => !RequiresPhoneVideo && (Type is 0 or 1 or 4 || Tool != SourceTool.None
        || Services.Vod.Native.HttpSpiderProvider.Supports(this)
        || Services.Vod.Native.XbpqVodProvider.Supports(this)
        || Services.Vod.Native.HtmlVodProvider.Supports(this)
        || Services.Vod.Native.WoggNativeProvider.Supports(this)
        || Services.Vod.Native.PublicIndexProvider.Supports(this)
        || Services.Vod.Native.RenderedFeedProvider.Supports(this)
        || Services.Vod.Native.ShortDramaCatalogProvider.Supports(this)
        || Services.Vod.Native.HuaziCatalogProvider.Supports(this)
        || Services.Vod.Native.PublishedMacCmsProvider.Supports(this)
        || Services.Vod.Native.ModuAnimeProvider.Supports(this)
        || Services.Vod.Native.GiriVodProvider.Supports(this)
        || Services.Vod.Native.DjMusicProvider.Supports(this)
        || Services.Vod.Native.BilibiliVodProvider.Supports(this)
        || Services.Vod.Native.DiyVodProvider.Supports(this)
        || Services.Vod.Native.KanqiuVodProvider.Supports(this)
        || Services.Vod.Native.NativeVodProviderRouter.IsLiveRoom(this)
        || Services.Vod.Native.AcFunVodProvider.Supports(this)
        || Services.Vod.Native.LocalCmsCatalogProvider.Supports(this)
        || Services.Vod.Native.GuaziVodProvider.Supports(this)
        || Services.Vod.Native.ReboVodProvider.Supports(this)
        || Services.Vod.Native.DoubanVodProvider.Supports(this)
        || Services.Vod.Native.ChangZhangVodProvider.Supports(this)
        || Services.Vod.Native.LibvioVodProvider.Supports(this)
        || Services.Vod.Native.SeedhubVodProvider.Supports(this)
        || Services.Vod.Native.ShortDramaVodProvider.Supports(this)
        || Services.Vod.Native.UniversalProtocolVodProvider.Supports(this)
        || Services.Vod.Native.AndroidAppVodProvider.Supports(this)
        || Services.Vod.Native.AmnsVodProvider.Supports(this)
        || Services.Vod.Native.JianpianVodProvider.Supports(this)
        || Services.Vod.Native.TuXiaoBeiVodProvider.Supports(this)
        || Services.Vod.Native.App99VodProvider.Supports(this)
        || Services.Vod.Native.UniversalAutoHtmlVodProvider.Supports(this)
        || Services.Vod.Native.NativeVodProviderRouter.IsSearchOnly(this)
        || Services.Vod.Native.MyDriveVodProvider.Supports(this)
        || Services.Vod.Native.PushVodProvider.Supports(this)
        || Services.Spider.JsSpiderClient.Supports(this)
        || Services.Spider.PySpiderClient.Supports(this)
        || Type == 3 && Services.Spider.SpiderCatalog.IsAvailable(Api, Ext, EffectiveJar));

    [JsonIgnore] internal SourceTool Tool => ClassifyTool(this);

    internal static SourceTool ClassifyTool(SourceSite site)
    {
        if (site.Type != 3) return SourceTool.None;
        var api = site.Api.Trim().ToUpperInvariant();
        if (!api.StartsWith("CSP_", StringComparison.Ordinal)) return SourceTool.None;

        // Only a complete class name can redirect navigation to an application
        // tool. A movie provider may itself contain "Config", "Store" or "Local".
        var family = api[4..];
        if (family.EndsWith("GUARD", StringComparison.Ordinal)) family = family[..^5];
        else if (family.EndsWith("AMNS", StringComparison.Ordinal)) family = family[..^4];
        else if (family.EndsWith("CAT", StringComparison.Ordinal)) family = family[..^3];

        return family switch
        {
            "PUSH" or "PUSHAGENT" => SourceTool.Push,
            "CONFIG" or "CONFIGCENTER" or "SETTING" or "SETTINGS" or
                "FISHCONFIG" or "AACONFIG" or "PANCONFIG" => SourceTool.Settings,
            "MYDRIVE" or "MYCLOUD" or "MYPAN" or "MYALL" or "YUNDRIVE" or "CLOUDDRIVE" or
                "PANALI" or "PANQUARK" or "PANUC" or "PANBAIDU" or "PAN123" or "PANTIANYI" or
                "PANXUNLEI" or "PANGUANGYA" or "KKPAN" or "ALIPAN" => SourceTool.CloudDrive,
            "LOCAL" or "LOCALFILE" when site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                site.Ext.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(site.Ext.GetString()) => SourceTool.Files,
            "ALIST" or "WEBDAV" or "FISHDRIVE" or "EMBY" or "EMBYDIY" or "JELLYFIN" => SourceTool.Files,
            "MARKET" or "PANMARKET" or "STORE" or "WALLPAPER" or "WPBZM" => SourceTool.Market,
            _ => SourceTool.None
        };
    }

    // A declared JAR is not proof that the current desktop routing policy can open it.
    // The picker takes a fresh, non-persisted snapshot after each repository load.
    private CatalogAccess _pickerAccess;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    [JsonIgnore] internal CatalogAccess PickerAccess
    {
        get => _pickerAccess;
        set
        {
            if (_pickerAccess == value) return;
            _pickerAccess = value;
            PropertyChanged?.Invoke(this, new(nameof(DisplayName)));
        }
    }
    [JsonIgnore] internal bool PickerAvailable => PickerAccess == CatalogAccess.Unknown ? IsSupported : PickerAccess == CatalogAccess.Ready;
    [JsonIgnore] public string DisplayName => Tool switch
    {
        SourceTool.Settings => string.IsNullOrWhiteSpace(Name) ? "设置中心" : Name,
        SourceTool.CloudDrive => string.IsNullOrWhiteSpace(Name) ? "我的网盘" : Name,
        SourceTool.Files => string.IsNullOrWhiteSpace(Name) ? "文件浏览" : Name,
        SourceTool.Market => string.IsNullOrWhiteSpace(Name) ? "网盘市场" : Name,
        SourceTool.Push => string.IsNullOrWhiteSpace(Name) ? "推送接收" : Name,
        _ when PickerAccess == CatalogAccess.Pending => $"{Name}（待适配）",
        _ when PickerAccess == CatalogAccess.Information => $"{Name}（说明）",
        _ => PickerAvailable ? Name : $"{Name}（受限）"
    };

    public IReadOnlyDictionary<string, string> GetHeaders() => HeaderValueParser.Parse(Header);
}

internal enum CatalogAccess { Unknown, Ready, Pending, Information, Restricted }

internal enum SourceTool { None, Settings, CloudDrive, Files, Market, Push }

public sealed class LiveSource
{
    [JsonPropertyName("channels"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Channels { get; set; }
    [JsonPropertyName("inline"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Inline { get; set; }
    [JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Group { get; set; }
    [JsonIgnore] internal Uri? BaseUri { get; set; }
    [JsonIgnore] internal bool PublicOnly { get; set; }
    [JsonIgnore] internal bool HasChannels => Channels.ValueKind == JsonValueKind.Array && Channels.GetArrayLength() > 0 ||
        Channels.ValueKind == JsonValueKind.Object || !string.IsNullOrWhiteSpace(Inline);
    [JsonIgnore] internal string SelectionKey
    {
        get
        {
            if (!HasChannels) return Url;
            var contents = !string.IsNullOrWhiteSpace(Inline) ? Inline : Channels.GetRawText();
            var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(contents));
            return $"{BaseUri}\n{Name}\n{Convert.ToHexString(digest)}";
        }
    }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type"), JsonConverter(typeof(FlexibleIntConverter))] public int Type { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("ua")] public string UserAgent { get; set; } = string.Empty;
    [JsonPropertyName("epg")] public string Epg { get; set; } = string.Empty;
    [JsonPropertyName("logo")] public string Logo { get; set; } = string.Empty;
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }
    [JsonIgnore] public bool IsBuiltIn { get; set; } = true;

    public IReadOnlyDictionary<string, string> GetHeaders() => HeaderValueParser.Parse(Header);
}

public sealed class LiveSourceListConverter : JsonConverter<List<LiveSource>>
{
    public override List<LiveSource> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var result = new List<LiveSource>();
        void Add(JsonElement value, int depth)
        {
            if (depth > 8) throw new JsonException("直播配置嵌套过深。");
            if (result.Count >= 512) throw new JsonException("直播源过多，请分批导入。");
            if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Add(item, depth + 1);
            else if (value.ValueKind == JsonValueKind.String)
            {
                var link = value.GetString()?.Trim();
                if (!string.IsNullOrEmpty(link)) result.Add(new LiveSource { Name = "直播", Url = link });
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                static string Alias(JsonElement item, params string[] aliases)
                {
                    foreach (var alias in aliases)
                        if (item.TryGetProperty(alias, out var node) && node.ValueKind == JsonValueKind.String &&
                            node.GetString()?.Trim() is { Length: > 0 } text) return text;
                    return "";
                }
                var source = value.TryGetProperty("url", out var routes) && routes.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                    ? new LiveSource { Channels = value.Clone(), Name = Alias(value, "name", "title", "channel") }
                    : value.Deserialize<LiveSource>(options) ?? throw new JsonException("直播配置格式无效。");
                if (!source.HasChannels && (value.TryGetProperty("groups", out _) || value.TryGetProperty("list", out _) ||
                    value.TryGetProperty("children", out var children) && children.ValueKind is JsonValueKind.Array or JsonValueKind.Object ||
                    value.TryGetProperty("data", out var data) && data.ValueKind is JsonValueKind.Array or JsonValueKind.Object ||
                    value.TryGetProperty("urls", out _) || value.TryGetProperty("playurl", out _) || value.TryGetProperty("play_url", out _)))
                    source.Channels = value.Clone();
                if (string.IsNullOrWhiteSpace(source.Group) && Alias(value, "group-title", "category", "group_name") is { Length: > 0 } group)
                    source.Group = group;
                if (string.IsNullOrWhiteSpace(source.Epg)) source.Epg = Alias(value, "x-tvg-url", "url-tvg");
                if (string.IsNullOrWhiteSpace(source.Logo)) source.Logo = Alias(value, "tvg-logo", "icon");
                if (source.Header.ValueKind == JsonValueKind.Undefined && value.TryGetProperty("headers",out var headers))
                    source.Header = headers.Clone();
                if (string.IsNullOrWhiteSpace(source.Name)) source.Name = "直播";
                if (!string.IsNullOrWhiteSpace(source.Url) || source.HasChannels) result.Add(source);
            }
            else if (value.ValueKind != JsonValueKind.Null) throw new JsonException("直播配置格式无效。");
        }
        Add(document.RootElement, 0);
        return result;
    }
    public override void Write(Utf8JsonWriter writer, List<LiveSource> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var source in value) JsonSerializer.Serialize(writer, source, options);
        writer.WriteEndArray();
    }
}

public sealed class ParseSource
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("ext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Ext { get; set; }
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }
}

public static class HeaderValueParser
{
    public static IReadOnlyDictionary<string, string> Parse(JsonElement element) => Parse(element, 0);

    private static IReadOnlyDictionary<string, string> Parse(JsonElement element, int depth)
    {
        if (depth > 16) return new Dictionary<string, string>();
        try
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var text = element.GetString();
                if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 * 1024) return new Dictionary<string, string>();
                using var document = JsonDocument.Parse(text);
                return Parse(document.RootElement, depth + 1);
            }

            if (element.ValueKind != JsonValueKind.Object) return new Dictionary<string, string>();
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }
            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }
}
