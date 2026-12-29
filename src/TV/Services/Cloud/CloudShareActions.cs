using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Cloud;

// Deliberately no URLs, identifiers, passcodes, tokens or account data in the UI model.
internal sealed record CloudSharePrompt(CloudProviderKind Provider, IReadOnlyList<string> Labels,
    bool Transfer = false, bool PreviousUncertain = false);

// Playback recovery must not auto-switch lines or retry a declined or uncertain write.
internal sealed class CloudShareDecisionException(string message) : NotSupportedException(message);

internal sealed class CloudShareActions
{
    internal const string AutoTransferSettingKey = "cloud.autoTransfer";
    internal Func<CloudSharePrompt, CancellationToken, Task<int>>? Prompt { get; set; }
    internal Action<string>? AutoTransferNotified { get; set; }
    private readonly AsyncLocal<bool> _background = new();

    internal async Task<T> WithoutPromptAsync<T>(Func<Task<T>> read)
    {
        var previous = _background.Value;
        _background.Value = true;
        try { return await read().ConfigureAwait(false); }
        finally { _background.Value = previous; }
    }

    internal static void Validate(CloudShare share, CloudShareLink link)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (share.Provider != link.Provider || share.ShareId != link.ShareId || link.ShareId == "drive" ||
            share.Files.Concat(share.SubtitleFiles).Any(file =>
                file.Provider != link.Provider || file.ShareId != link.ShareId || file.Passcode != link.Passcode ||
                file.ShareFolderId != link.FolderId || !CloudShareLink.IsIdentifier(file.FileId) || !ids.Add(file.FileId)))
            throw new CloudShareDecisionException("网盘目录与分享不一致或存在重复文件标识，请重新打开分享。");
    }

    // A hint is only a selector within the official listing, never an address or a token.
    internal static CloudFile? HintedFile(CloudShare share, string url)
    {
        if (!CloudShareLink.TryParse(url, out var link)) throw new InvalidDataException("分享格式无效。");
        Validate(share, link);
        var uri = new Uri(url);
        var id = UniqueValue(uri, "fid", "fs_id", "file_id", "fileId");
        var shareId = link.Provider == CloudProviderKind.Baidu ? null : UniqueValue(uri, "share_id", "shareId", "pwd_id", "pwdId");
        if (shareId != null && shareId != link.ShareId)
            throw new CloudShareDecisionException("分享平台的目录编号与链接不一致，请重新打开分享。");
        var sizeText = UniqueValue(uri, "size", "file_size", "fileSize");
        var parent = UniqueValue(uri, "pdir_fid", "pdirFid", "parent_file_id", "parentFileId");
        if (id is null) return null;
        var file = share.Files.SingleOrDefault(candidate => candidate.FileId == id);
        if (file is null || parent is not null && parent != file.ParentDirectoryId || sizeText is not null &&
            (!long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0 || size > 0 && size != file.Size))
            throw new CloudShareDecisionException("指定的网盘文件已变化或不在当前分享中，请重新选择文件。");
        return file;
    }

    internal static string? UniqueValue(Uri uri, params string[] names)
    {
        string? value = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (!names.Contains(Uri.UnescapeDataString(parts[0]), StringComparer.OrdinalIgnoreCase)) continue;
            var next = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "";
            if (next.Length == 0 || value is not null && next != value)
                throw new CloudShareDecisionException("分享中指定的文件信息不一致，请重新选择文件。");
            value = next;
        }
        return value;
    }

    internal async Task<CloudFile> SelectAsync(CloudShare share, string url, CancellationToken token, string? emptyMessage = null)
    {
        token.ThrowIfCancellationRequested();
        var hint = HintedFile(share, url);
        if (hint is not null) return hint;
        if (share.Files.Count == 0) throw new InvalidDataException(emptyMessage ?? "网盘分享中没有可播放的媒体文件。");
        if (share.Files.Count == 1) return share.Files.Single();
        var files = share.Files.ToArray();
        var index = await AskAsync(new(share.Provider, files.Select(Label).ToArray()), token).ConfigureAwait(false);
        return files[index];
    }

    internal async Task<CopyPermit> ConfirmAsync(CloudFile file, DatabaseService? database, string settingKey, CancellationToken token)
    {
        if (_background.Value || database is null)
            throw new CloudShareDecisionException("当前文件需要转存，请回到网盘分享中确认。");
        var pending = "cloud.pending." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settingKey)));
        var uncertain = !string.IsNullOrEmpty(await database.GetSettingAsync(pending, token).ConfigureAwait(false));
        if (!uncertain && string.Equals(
            await database.GetSettingAsync(AutoTransferSettingKey, token).ConfigureAwait(false),
            "true", StringComparison.OrdinalIgnoreCase))
        {
            var providerName = CloudAccountInfo.DisplayName(file.Provider);
            var cleanName = CleanFileText(file.Name);
            var label = cleanName.Length > 0 ? $"「{cleanName}」" : "当前文件";
            AutoTransferNotified?.Invoke($"已自动允许转存{label}至{providerName}「流光影院」");
            return new CopyPermit(database, pending);
        }
        await AskAsync(new(file.Provider, [Label(file)], Transfer: true, PreviousUncertain: uncertain), token).ConfigureAwait(false);
        return new CopyPermit(database, pending);
    }

    private async Task<int> AskAsync(CloudSharePrompt prompt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_background.Value || Prompt is not { } show)
            throw new CloudShareDecisionException("请在播放器中选择网盘文件并确认操作。");
        var index = await show(prompt, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)prompt.Labels.Count)
            throw new CloudShareDecisionException(prompt.Transfer ? "未确认转存，已取消本次操作。" : "已取消选择网盘文件。");
        return index;
    }

    private static string CleanFileText(string text) => new string(text.Where(c => !char.IsControl(c) &&
        CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format).Take(512).ToArray()).Trim();

    private static string Label(CloudFile file)
    {
        var parent = CleanFileText(file.ParentName);
        var name = CleanFileText(file.Name);
        if (name.Length == 0) name = "未命名文件";
        return (parent.Length == 0 ? "" : parent + " / ") + name +
            (file.Size > 0 ? $"  ·  {FormatBytes(file.Size)}" : "");
    }

    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
        >= 1024L => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };

    internal sealed class CopyPermit(DatabaseService database, string pending)
    {
        private int _submitted;

        // A network timeout cannot establish whether a copy was performed. Persist the marker
        // BEFORE the POST. Clear it only AFTER committing the one verified saved-file mapping.
        internal async Task SubmitAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _submitted, 1) != 0)
                throw new CloudShareDecisionException("本次转存已提交，请在网盘中确认结果。");
            await database.SetSettingAsync(pending, "1", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        internal async Task<T> SubmitOnceAsync<T>(Func<Task<T>> sendAndVerify, CancellationToken token)
        {
            await SubmitAsync(token).ConfigureAwait(false);
            try
            {
                var result = await sendAndVerify().ConfigureAwait(false);
                await database.DeleteSettingAsync(pending, token).ConfigureAwait(false);
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (CloudAuthenticationException) { throw; }
            catch (Exception ex)
            {
                Diagnostics.Log($"网盘转存结果待确认 ({ex.GetType().Name})");
                throw Uncertain();
            }
        }
        internal static CloudShareDecisionException Uncertain() =>
            new("转存结果尚未确认，请先在网盘的“流光影院”目录中查看，再决定是否重新提交。");
    }
}
