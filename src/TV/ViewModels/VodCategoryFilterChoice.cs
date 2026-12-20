using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using TV.Models;

namespace TV.ViewModels;

public sealed record VodFilterValue(
    [property: JsonPropertyName("n"), JsonConverter(typeof(FlexibleStringConverter))] string Name,
    [property: JsonPropertyName("v"), JsonConverter(typeof(FlexibleStringConverter))] string Value);

internal sealed record VodFilterDefinition(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")] List<VodFilterValue> Values);

public sealed class VodCategoryFilterChoice : ObservableObject
{
    private VodFilterValue _selected;
    private readonly Action _changed;

    internal VodCategoryFilterChoice(string key, string name, IReadOnlyList<VodFilterValue> values, Action changed,
        string? selected = null, bool preferBlank = false)
    {
        Key = key;
        Name = name;
        Values = values;
        Default = preferBlank ? values.FirstOrDefault(option => option.Value.Length == 0) ?? values[0] : values[0];
        _selected = values.FirstOrDefault(option => option.Value == selected) ?? Default;
        _changed = changed;
    }

    public string Key { get; }
    public string Name { get; }
    public IReadOnlyList<VodFilterValue> Values { get; }
    internal VodFilterValue Default { get; }
    public VodFilterValue Selected
    {
        get => _selected;
        set
        {
            if (value is not null && Values.Contains(value) && SetProperty(ref _selected, value)) _changed();
        }
    }
}

// Category responses can add or revoke filters after home has been cached.
// Never mutate the home response or share a selection between category views.
internal sealed class VodCategoryFilterSet
{
    private SourceSite? _site;
    private object? _session;
    private int _revision;
    private JsonElement _home;
    private readonly Dictionary<string,List<VodFilterDefinition>> _categories = new(StringComparer.Ordinal);
    private object _selection = new();

    internal void Reset(SourceSite? site = null, object? session = null, int revision = 0, JsonElement home = default)
    {
        _site = site;
        _session = session;
        _revision = revision;
        _home = home.ValueKind == JsonValueKind.Object ? home.Clone() : default;
        _categories.Clear();
        _selection = new();
    }

    internal bool Current(SourceSite site, object? session, int revision) =>
        ReferenceEquals(_site,site) && ReferenceEquals(_session,session) && _revision == revision;

    private List<VodFilterDefinition>? Read(JsonElement data, string category)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(category,out var groups) ||
            groups.ValueKind != JsonValueKind.Array || _session != null && groups.GetArrayLength() > 32) return null;
        try
        {
            var result = new List<VodFilterDefinition>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in groups.Deserialize<List<VodFilterDefinition>>(JsonUtil.Options) ?? [])
            {
                if (field == null || string.IsNullOrWhiteSpace(field.Key) || field.Values == null ||
                    !keys.Add(field.Key) || field.Key.Any(char.IsControl) || field.Name?.Any(char.IsControl) == true)
                {
                    if (_session != null) return null;
                    continue;
                }
                if (_session != null && field.Key.Length > 128) return null;
                var choices = new List<VodFilterValue>();
                var values = new HashSet<string>(StringComparer.Ordinal);
                foreach (var choice in field.Values)
                {
                    if (choice?.Value == null || string.IsNullOrWhiteSpace(choice.Name) || choice.Name.Any(char.IsControl) ||
                        choice.Value.Any(char.IsControl) || _session != null && choice.Value.Length > 2048)
                    {
                        if (_session != null) return null;
                        continue;
                    }
                    if (values.Add(choice.Value)) choices.Add(choice);
                }
                if (choices.Count == 0) continue;
                // Absence of a parameter and the server's literal "all" are
                // different. Never send a first option the user did not pick.
                if (_session != null && !values.Contains("")) choices.Insert(0,new VodFilterValue("未选择",""));
                result.Add(new(field.Key,string.IsNullOrWhiteSpace(field.Name) ? field.Key : field.Name,choices));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    private List<VodFilterDefinition> For(string category)
    {
        if (!_categories.TryGetValue(category,out var fields))
            _categories[category] = fields = Read(_home,category) ?? [];
        return fields;
    }

    internal bool Merge(SourceSite site, object? session, int revision, string category, JsonElement incoming)
    {
        if (string.IsNullOrWhiteSpace(category) || !Current(site,session,revision) ||
            Read(incoming,category) is not { } next) return false;
        var before = For(category);
        if (before.Count == next.Count && before.Zip(next).All(pair =>
                pair.First.Key == pair.Second.Key && pair.First.Name == pair.Second.Name &&
                pair.First.Values.SequenceEqual(pair.Second.Values))) return false;
        _categories[category] = next;
        return true;
    }

    internal IReadOnlyList<VodCategoryFilterChoice> Open(string? category, Action changed,
        IReadOnlyDictionary<string,string>? previous = null)
    {
        var stamp = _selection = new object();
        if (category == null) return [];
        void Notify() { if (ReferenceEquals(_selection,stamp)) changed(); }
        return For(category).Select(field => new VodCategoryFilterChoice(field.Key,field.Name,field.Values,
            Notify,previous?.GetValueOrDefault(field.Key),preferBlank: _session != null)).ToArray();
    }

    internal static Dictionary<string,string> Selected(IEnumerable<VodCategoryFilterChoice> choices) =>
        choices.Where(choice => !string.IsNullOrEmpty(choice.Selected.Value))
            .ToDictionary(choice => choice.Key,choice => choice.Selected.Value,StringComparer.Ordinal);

    internal static bool Matches(IReadOnlyDictionary<string,string>? sent, IEnumerable<VodCategoryFilterChoice> choices)
    {
        var next = Selected(choices);
        return (sent?.Count ?? 0) == next.Count &&
            (sent == null || sent.All(pair => next.GetValueOrDefault(pair.Key) == pair.Value));
    }
}
