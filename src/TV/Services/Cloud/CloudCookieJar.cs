namespace TV.Services.Cloud;

/// <summary>
/// 账号接口和单次媒体签发分别使用独立实例。下载接口的 Set-Cookie 只合并到对应媒体快照。
/// </summary>
public sealed class CloudCookieJar
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public void MergeHeader(string? cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return;
        lock (_gate)
            foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) MergePair(part);
    }

    public void Absorb(IReadOnlyList<string> setCookieHeaders)
    {
        lock (_gate)
            foreach (var header in setCookieHeaders)
            {
                var end = header.IndexOf(';');
                MergePair(end < 0 ? header : header[..end]);
            }
    }

    public void Clear()
    {
        lock (_gate) _values.Clear();
    }

    public string ToHeader()
    {
        lock (_gate) return string.Join("; ", _values.Select(pair => pair.Key + "=" + pair.Value));
    }

    private void MergePair(string pair)
    {
        var index = pair.IndexOf('=');
        if (index <= 0) return;
        var name = pair[..index].Trim();
        if (name.Length == 0) return;
        _values[name] = pair[(index + 1)..].Trim();
    }
}
