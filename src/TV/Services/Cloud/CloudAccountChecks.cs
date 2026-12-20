using TV.Models;

namespace TV.Services.Cloud;

// Settings-page presentation only. A local credential lookup cannot establish or revoke
// a successful official verification. Never use these rows as a grant to open a file.
internal sealed class CloudAccountChecks
{
    private readonly Dictionary<CloudProviderKind, (int Revision, CloudAccountInfo Row)> _rows = [];

    internal CloudAccountInfo Begin(CloudProviderKind provider, int revision)
    {
        var pending = new CloudAccountInfo(provider, CloudAccountState.Checking, "正在验证…");
        _rows[provider] = (revision, pending);
        return pending;
    }

    internal bool Complete(CloudAccountInfo pending, CloudAccountInfo result, int revision)
    {
        if (result.Provider != pending.Provider || !_rows.TryGetValue(pending.Provider, out var active) ||
            active.Revision != revision || !ReferenceEquals(active.Row, pending)) return false;
        _rows[pending.Provider] = (revision, result);
        return true;
    }

    internal CloudAccountInfo Display(CloudAccountInfo saved, int revision)
    {
        if (!_rows.TryGetValue(saved.Provider, out var check)) return saved;
        if (saved.State == CloudAccountState.Saved && check.Revision == revision) return check.Row;
        _rows.Remove(saved.Provider);
        return saved;
    }

    internal void ClearCompleted()
    {
        foreach (var (provider, check) in _rows.ToArray())
            if (check.Row.State != CloudAccountState.Checking) _rows.Remove(provider);
    }
}
