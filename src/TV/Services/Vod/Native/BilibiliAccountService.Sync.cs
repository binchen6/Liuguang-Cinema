using System.Globalization;
using System.Net;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Vod.Native;

internal readonly record struct BilibiliSyncOptions(int Revision, bool Private, bool CanWrite, long Folder, bool Progress);
internal readonly record struct BilibiliPart(long Aid, long Cid);

public sealed partial class BilibiliAccountService
{
    // Keep the existing DPAPI-protected, non-exportable slot. A previous release's bare
    // SESSDATA remains valid for reading, but never implies consent or a write token.
    private sealed record SessionGrant(string Session, string Csrf, long Mid, long Folder, bool Progress)
    {
        public override string ToString() => "Bilibili";
    }

    private const string PrivateKey = "ui.bilibili.private";
    private static readonly SessionGrant NoGrant = new("", "", 0, 0, false);
    private CancellationTokenSource _writeSession = new();
    private bool _closed;
    private (BilibiliPart Part, long Seconds, long At)? _lastReport;
    private (BilibiliPart Part, long Seconds)? _finalReport;
    private bool _reporting;
    private BilibiliSyncOptions? _cachedOptions;
    private string? _syncProblem;
    private SiteVerificationRequiredException? _syncVerification;

    internal bool PrivateMode => database.TryGetCachedSetting(PrivateKey) == "1";
    internal string? SyncProblem => Volatile.Read(ref _syncProblem);
    internal SiteVerificationRequiredException? SyncVerification => Volatile.Read(ref _syncVerification);
    internal event EventHandler? SyncVerificationChanged;

    // Only an explicit browser check followed by a fresh read of the same
    // account can resume future writes. Do not queue or replay a previous POST.
    internal bool ConfirmSyncVerification(SiteVerificationRequiredException challenge, BilibiliIdentity user)
    {
        lock (_historyLock)
        {
            if (_closed || !ReferenceEquals(_syncVerification, challenge) || user.Revision != AccountRevision ||
                PrivateMode || user.Mid <= 0 || ReadGrant(database.TryGetCachedSetting(CredentialKey)).Mid != user.Mid) return false;
            _syncVerification = null;
            _syncProblem = "已重新确认账号，未补发之前的收藏或进度。";
        }
        SyncVerificationChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static string ProtectSession(SessionGrant grant) => SecretStore.Protect(JsonSerializer.Serialize(grant));
    internal static bool ValidCsrf(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);

    private static SessionGrant ReadGrant(string? encrypted)
    {
        var plain = SecretStore.Unprotect(encrypted);
        if (IsSessionValue(plain)) return new(plain, "", 0, 0, false);
        if (!plain.StartsWith('{')) return NoGrant;
        try
        {
            var grant = JsonSerializer.Deserialize<SessionGrant>(plain);
            return grant is { Session.Length: > 0 } && IsSessionValue(grant.Session) ? grant : NoGrant;
        }
        catch (JsonException) { return NoGrant; }
    }

    internal BilibiliSyncOptions SyncOptions()
    {
        lock (_historyLock)
        {
            if (_cachedOptions is { } options) return options;
            var grant = ReadGrant(database.TryGetCachedSetting(CredentialKey));
            var ready = ValidCsrf(grant.Csrf);
            var enabled = ready && !PrivateMode && grant.Mid > 0;
            var settings = new BilibiliSyncOptions(AccountRevision, PrivateMode, ready,
                enabled ? grant.Folder : 0, enabled && grant.Progress);
            _cachedOptions = settings;
            return settings;
        }
    }

    internal async Task ConfigureSyncAsync(BilibiliSyncOptions expected, BilibiliIdentity? identity, bool privacy,
        long folder, bool report, CancellationToken token)
    {
        if (privacy) { folder = 0; report = false; }
        var write = report || folder > 0;
        if (write && (identity is null || identity.Mid <= 0 || identity.Revision != expected.Revision || !expected.CanWrite))
            throw new InvalidOperationException("请先重新扫码登录，再授权写回。");
        await EnterSessionAsync(token).ConfigureAwait(false);
        try
        {
            var encrypted = await database.GetSettingAsync(CredentialKey, token).ConfigureAwait(false);
            EnsureCurrent(expected.Revision, token);
            var grant = ReadGrant(encrypted);
            if (write && (!ValidCsrf(grant.Csrf) || grant.Mid > 0 && grant.Mid != identity!.Mid))
                throw new BilibiliSessionExpiredException();
            if (grant.Session.Length > 0)
                encrypted = ProtectSession(grant with { Mid = write ? identity!.Mid : 0, Folder = Math.Max(0, folder), Progress = report });
            await database.SetSettingPairAsync((CredentialKey, encrypted ?? ""), (PrivateKey, privacy ? "1" : "0"), token)
                .ConfigureAwait(false);
            InvalidateSession();
        }
        finally { LeaveSession(); }
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void InvalidateSession()
    {
        CancellationTokenSource old;
        lock (_historyLock)
        {
            Interlocked.Increment(ref _accountRevision);
            _recent.Clear();
            _lastReport = null;
            _finalReport = null;
            _cachedOptions = null;
            _syncProblem = null;
            _syncVerification = null;
            _reporting = false;
            if (_closed) return;
            old = _writeSession;
            _writeSession = new();
        }
        old.Cancel();
        old.Dispose();
    }

    internal static BilibiliPart? VerifiedPart(VodItem? item, int revision, string? selected = null)
    {
        if (item is not { SiteKey: BilibiliVodProvider.LibraryKey, FromLinkedDevice: false, LinkedSiteDigest: null,
            LibrarySiteDigest: null, PlayFrom: "B站" } || item.BilibiliDetailRevision != revision ||
            item.Id.StartsWith("ss", StringComparison.Ordinal) || item.Id.StartsWith("ep", StringComparison.Ordinal))
            return null;
        foreach (var entry in item.PlayUrl.Split('#'))
        {
            var separator = entry.LastIndexOf('$');
            if (separator < 0) continue;
            var address = entry[(separator + 1)..];
            if (selected != null && address != selected) continue;
            var parts = address.Split('+');
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var aid) && aid > 0 &&
                long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var cid) && cid > 0)
                return new(aid, cid);
        }
        return null;
    }

    internal async Task<string?> AddFavoriteAsync(VodItem detail)
    {
        var options = SyncOptions();
        if (options.Folder <= 0 || VerifiedPart(detail, options.Revision) is not { } part) return null;
        return await SendWriteAsync(options, part, null).ConfigureAwait(false);
    }

    // Called only from confirmed decoder ticks, never from a history load, seek request or sync import.
    internal void ObservePlayback(PlaybackRequest request, long positionMs, long durationMs, bool paused)
    {
        if (request.Kind != PlaybackKind.Vod || request.IsIncomingCast || request.LinkedSiteDigest != null ||
            request.SiteKey != BilibiliVodProvider.LibraryKey || request.Item?.Id != request.VodId ||
            positionMs < 1000 || positionMs > durationMs || durationMs > 604800000) return;
        var options = SyncOptions();
        if (!options.Progress || request.Item.BilibiliDetailRevision != options.Revision) return;
        var seconds = positionMs / 1000;
        lock (_historyLock)
        {
            if (_closed || _syncVerification != null || _reporting && !paused || AccountRevision != options.Revision) return;
            var now = Environment.TickCount64;
            if (_lastReport is { } prior && !paused && now - prior.At < 15000) return;
            if (VerifiedPart(request.Item, options.Revision, request.Url) is not { } part) return;
            if (_lastReport is { } latest && latest.Part == part && latest.Seconds == seconds) return;
            if (_reporting) { _finalReport = (part, seconds); return; }
            _lastReport = (part, seconds, now);
            _reporting = true;
            _ = Task.Run(() => ReportAsync(options, part, seconds));
        }
    }

    private async Task ReportAsync(BilibiliSyncOptions options, BilibiliPart part, long seconds)
    {
        while (true)
        {
            await SendWriteAsync(options, part, seconds).ConfigureAwait(false);
            lock (_historyLock)
            {
                if (_closed || AccountRevision != options.Revision) return;
                if (_finalReport is not { } pending) { _reporting = false; return; }
                _finalReport = null;
                (part, seconds) = pending;
                _lastReport = (part, seconds, Environment.TickCount64);
            }
        }
    }

    internal static (string Path, Dictionary<string, string> Form) WriteForm(BilibiliPart part, long folder, long? seconds)
    {
        if (part.Aid <= 0 || part.Cid <= 0 || seconds is <= 0 or > 604800 || seconds is null && folder <= 0)
            throw new InvalidDataException("B 站写回参数无效。");
        var aid = part.Aid.ToString(CultureInfo.InvariantCulture);
        return seconds is { } position
            ? ("/x/v2/history/report", new Dictionary<string, string>
            {
                ["aid"] = aid, ["cid"] = part.Cid.ToString(CultureInfo.InvariantCulture),
                ["progress"] = position.ToString(CultureInfo.InvariantCulture)
            })
            : ("/x/v3/fav/resource/deal", new Dictionary<string, string>
            {
                ["rid"] = aid, ["type"] = "2", ["add_media_ids"] = folder.ToString(CultureInfo.InvariantCulture)
            });
    }

    private async Task<string?> SendWriteAsync(BilibiliSyncOptions options, BilibiliPart part, long? seconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationTokenSource operation;
        lock (_historyLock)
        {
            if (_closed || AccountRevision != options.Revision || PrivateMode) return null;
            if (_syncVerification != null) return _syncProblem;
            operation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _writeSession.Token);
        }
        using (operation)
        try
        {
            var token = operation.Token;
            var encrypted = await database.GetSettingAsync(CredentialKey, token).ConfigureAwait(false);
            var grant = ReadGrant(encrypted);
            if (!ValidCsrf(grant.Csrf) || grant.Mid <= 0 || (seconds != null ? !grant.Progress :
                grant.Folder <= 0 || grant.Folder != options.Folder)) return null;
            var (path, form) = WriteForm(part, grant.Folder, seconds);
            form["csrf"] = grant.Csrf;
            var headers = await HeadersAsync(Api + path, "SESSDATA=" + grant.Session + "; bili_jct=" + grant.Csrf, token)
                .ConfigureAwait(false);
            EnsureCurrent(options.Revision, token);
            if (SyncVerification != null) return SyncProblem;
            var raw = await _http.SendRawAsync(HttpMethod.Post, Api + path, headers, form, token).ConfigureAwait(false);
            EnsureCurrent(options.Revision, token);
            var result = ReadAccountReply(raw);
            if (result.StatusCode != HttpStatusCode.OK || Code(result.Json) != 0) throw new InvalidDataException();
            lock (_historyLock) if (options.Revision == AccountRevision && _syncVerification == null) _syncProblem = null;
            return null;
        }
        catch (SiteVerificationRequiredException challenge) when (BilibiliVodProvider.OfficialChallenge(challenge))
        {
            const string message = "B 站写回未确认，已暂停发送。请在哔哩哔哩页完成安全验证。";
            lock (_historyLock)
            {
                if (_closed || AccountRevision != options.Revision || PrivateMode) return null;
                _finalReport = null;
                _syncProblem = message;
                _syncVerification ??= challenge;
            }
            SyncVerificationChanged?.Invoke(this, EventArgs.Empty);
            return message;
        }
        catch (Exception error)
        {
            lock (_historyLock)
            {
                if (_closed || AccountRevision != options.Revision) return null;
                if (_syncVerification != null) return _syncProblem;
                Diagnostics.Log("B 站写回失败 " + error.GetType().Name);
                return _syncProblem = seconds.HasValue ? "未确认 B 站进度写回，请检查账号和同步设置。" :
                    "已保存在本机，未确认 B 站收藏写回。请检查账号及收藏夹。";
            }
        }
    }
}
