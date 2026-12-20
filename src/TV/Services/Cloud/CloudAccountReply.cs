using System.Net;
using System.Text.Json;
using TV.Models;

namespace TV.Services.Cloud;

// Public shares, account login and file permissions have distinct remedies.
// Never attach a server's free-form message (possibly a private path) to a UI error.
internal static class CloudAccountReply
{
    private static string Read(JsonElement row, string name)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.Null => "",
            JsonValueKind.String => value.GetString()!.Trim().ToLowerInvariant(),
            JsonValueKind.False or JsonValueKind.True or JsonValueKind.Number => value.GetRawText(),
            _ => "!"
        };
    }

    internal static void Check(CloudProviderKind provider, CloudHttpResult result, bool account = true)
    {
        var name = CloudAccountInfo.DisplayName(provider);
        var row = result.Json;
        var baidu = provider == CloudProviderKind.Baidu;
        var code = Read(row, baidu ? "errno" : "code");
        var status = Read(row, "status");
        if (result.StatusCode == HttpStatusCode.TooManyRequests || code == "429" || status == "429")
            throw new CloudShareDecisionException($"{name}请求过于频繁，请稍后再试。");
        var expired = result.StatusCode == HttpStatusCode.Unauthorized || status == "401" || code == "401" ||
            baidu && code is "-6" or "31045" || Read(row, "needLogin") is "true" or "1" ||
            Read(row, "need_login") is "true" or "1";
        if (account && expired)
            throw new CloudAuthenticationException(provider, $"{name}登录已失效，请重新登录。");
        if (expired || result.StatusCode == HttpStatusCode.Forbidden || status == "403" || code == "403" ||
            baidu && code == "-7" || Read(row, "needAuth") is "true" or "1" || Read(row, "need_auth") is "true" or "1" ||
            Read(row, "needPay") is "true" or "1" || Read(row, "need_pay") is "true" or "1")
            throw new CloudShareDecisionException(account ? $"{name}未授权本次操作，请检查账号和文件权限。" :
                $"{name}分享未授权访问，请检查分享状态和提取码。");
    }

    internal static bool Accepted(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object &&
        Read(row, "code") is "" or "0" or "200" or "ok" or "success" &&
        Read(row, "status") is "" or "0" or "200" or "ok" or "success" &&
        Read(row, "success") is "" or "1" or "true" &&
        Read(row, "error") is "" or "0" or "false" &&
        Read(row, "error_code") is "" or "0" && Read(row, "errorCode") is "" or "0" &&
        Read(row, "errno") is "" or "0" &&
        !row.EnumerateObject().GroupBy(field => field.Name, StringComparer.Ordinal).Any(group => group.Count() > 1);

    internal static void CheckDirectory(CloudProviderKind provider, CloudHttpResult result, bool account = true)
    {
        Check(provider, result, account);
        if (result.StatusCode != HttpStatusCode.OK || !Accepted(result.Json) ||
            !result.Json.TryGetProperty("data", out var body) || body.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("网盘未返回可核对的目录响应。");
        Check(provider, result with { Json = body }, account);
        if (!Accepted(body) || !body.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("网盘未返回可核对的文件列表。");
    }
}
