using System.Text.Json;
using TV.Models;

namespace TV.Services.Cloud;

public sealed record AliOAuthToken(
    string AccessToken,
    string RefreshToken,
    int ExpiresIn,
    bool IsOpenApi,
    string DefaultDriveId = "",
    string ResourceDriveId = "",
    string BackupDriveId = "",
    string UserId = "",
    string DeviceId = "")
{
    public override string ToString() => nameof(AliOAuthToken);

    internal DateTimeOffset IssuedAt { get; init; } = DateTimeOffset.UtcNow;
    internal DateTimeOffset UsableUntil => IssuedAt.AddSeconds(AliCloudProvider.CacheSeconds(ExpiresIn));
    internal string PreviousOwner { get; init; } = "";

    internal AliOAuthToken WithScope(JsonElement payload)
    {
        var (primary, resource, backup, owner) = AliCloudProvider.DriveInfo(this, payload);
        return this with { DefaultDriveId = primary, ResourceDriveId = resource, BackupDriveId = backup, UserId = owner };
    }
}

public static class AliOAuth
{
    private static readonly Dictionary<string, string> TokenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Referer"] = "https://www.alipan.com/",
        ["Origin"] = "https://www.alipan.com"
    };

    private static readonly (string Url, bool OpenApi)[] Endpoints =
    [
        ("https://auth.alipan.com/v2/account/token", false),
        ("https://auth.aliyundrive.com/v2/account/token", false),
        ("https://openapi.alipan.com/oauth/access_token", true),
        ("https://api.aliyundrive.com/oauth/access_token", false)
    ];

    public static async Task<AliOAuthToken?> RefreshAsync(CloudHttpClient http, string refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) return null;
        foreach (var (url, openApi) in Endpoints)
        {
            try
            {
                var issued = DateTimeOffset.UtcNow;
                var result = await http.PostJsonAsync(url,
                    new { grant_type = "refresh_token", refresh_token = refreshToken }, TokenHeaders, cancellationToken).ConfigureAwait(false);
                CloudAccountReply.Check(CloudProviderKind.Ali, result);
                if (result.StatusCode != System.Net.HttpStatusCode.OK)
                {
                    Diagnostics.Log($"阿里官方 Token 接口 {new Uri(url).Host}: HTTP {(int)result.StatusCode}");
                    continue;
                }
                return Read(result.Json, refreshToken, openApi) with { IssuedAt = issued };
            }
            catch (CloudAuthenticationException) { throw; }
            catch (CloudShareDecisionException) { throw; }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Diagnostics.Log($"阿里官方 Token 接口 {new Uri(url).Host}: {ex.GetType().Name}");
            }
        }
        return null;
    }

    private static CloudAuthenticationException Refused() =>
        new(CloudProviderKind.Ali, "阿里云盘未签发可核对的授权信息，请重新登录。");

    internal static string Credential(string value) =>
        value.Length is > 0 and <= 8192 && value.All(c => c is >= '!' and <= '~') ? value : throw Refused();

    internal static AliOAuthToken Read(JsonElement payload, string refresh, bool openApi)
    {
        try
        {
            var layers = AliReply.Identity(payload);
            var access = Credential(AliReply.Text(layers,"access_token","accessToken"));
            var rotated = AliReply.Text(layers,"refresh_token","refreshToken");
            var expires = AliReply.Value(layers,"expires_in","expiresIn");
            var seconds = 1800;
            if (expires.Length != 0 && (!int.TryParse(expires, out seconds) || seconds <= 0)) throw Refused();
            var device = AliReply.Text(layers,"device_id","deviceId");
            if (device.Length > 256 || device.Any(char.IsControl)) throw Refused();
            var token = new AliOAuthToken(access, Credential(rotated.Length != 0 ? rotated : refresh), seconds, openApi, DeviceId: device);
            return token.WithScope(payload);
        }
        catch (InvalidDataException) { throw Refused(); }
    }
}
