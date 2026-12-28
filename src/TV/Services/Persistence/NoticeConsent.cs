using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TV.Services.Library;

namespace TV.Services.Persistence;

internal enum NoticeStep { Disclaimer, Agreement, Offline, Online }

// Keep the choice out of preferences, cloud synchronization and imports.
// Missing and corrupt state always return to the first unread document.
internal sealed record NoticeConsent(string? DisclaimerHash = null, string? AgreementHash = null, bool? Accepted = null)
{
    internal const string FileName = "notice-choice.dat";
    private static string FilePath => Path.Combine(AppPaths.Root, FileName);

    internal NoticeStep Next(string disclaimerHash, string agreementHash) =>
        DisclaimerHash != disclaimerHash ? NoticeStep.Disclaimer :
        AgreementHash != agreementHash || Accepted is null ? NoticeStep.Agreement :
        Accepted == true ? NoticeStep.Online : NoticeStep.Offline;

    internal NoticeStep Current => Next(LegalText.Disclaimer.Hash, LegalText.Agreement.Hash);

    internal NoticeConsent AcknowledgeDisclaimer() =>
        DisclaimerHash is { Length: 64 } && DisclaimerHash.All(char.IsAsciiHexDigit) &&
        AgreementHash == LegalText.Agreement.Hash && Accepted.HasValue
            ? this with { DisclaimerHash = LegalText.Disclaimer.Hash }
            : new NoticeConsent(LegalText.Disclaimer.Hash);

    private static bool? _cachedAllowsNetwork;

    internal static bool AllowsNetwork()
    {
        if (_cachedAllowsNetwork is { } cached) return cached;
        try
        {
            var allowed = Read().Current == NoticeStep.Online;
            _cachedAllowsNetwork = allowed;
            return allowed;
        }
        catch (Exception) { return false; }
    }

    internal static NoticeConsent Read()
    {
        try
        {
            if (!OfflineMedia.LocalPath(FilePath) || new FileInfo(FilePath).Length is <= 0 or > 16384) return new();
            var text = SecretStore.Unprotect(File.ReadAllText(FilePath));
            return string.IsNullOrEmpty(text) ? new() : JsonSerializer.Deserialize<NoticeConsent>(text) ?? new();
        }
        catch (Exception) { return new(); }
    }

    internal void Save()
    {
        _cachedAllowsNetwork = null;
        if (!OfflineMedia.LocalPath(FilePath, allowMissing: true)) throw new IOException("需要本机数据目录。");
        Directory.CreateDirectory(AppPaths.Root);
        var stage = Path.Combine(AppPaths.Root, $".notice-{Guid.NewGuid():N}.tmp");
        try
        {
            var payload = SecretStore.Protect(JsonSerializer.Serialize(this));
            using (var output = new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(Encoding.UTF8.GetBytes(payload));
                output.Flush(flushToDisk:true);
            }
            File.Move(stage,FilePath,overwrite:true);
            if (Read() != this) throw new IOException("未能核对阅读记录。");
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }
}

internal sealed record LegalText(string Title, string Contents, string Hash)
{
    private static readonly Lazy<LegalText> DisclaimerText = new(() => Read("Disclaimer","免责声明"));
    private static readonly Lazy<LegalText> AgreementText = new(() => Read("Agreement","用户协议"));
    internal static LegalText Disclaimer => DisclaimerText.Value;
    internal static LegalText Agreement => AgreementText.Value;

    internal static string Resource(string key)
    {
        using var stream = typeof(LegalText).Assembly.GetManifestResourceStream("TV.Legal." + key)
            ?? throw new FileNotFoundException("安装文件中缺少协议正文。");
        using var reader = new StreamReader(stream,new UTF8Encoding(false,true));
        var contents = reader.ReadToEnd().ReplaceLineEndings("\n");
        return string.IsNullOrWhiteSpace(contents) ? throw new InvalidDataException("协议正文为空。") : contents;
    }

    private static LegalText Read(string key,string title)
    {
        var contents = Resource(key);
        return new(title,contents,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents))));
    }
}
