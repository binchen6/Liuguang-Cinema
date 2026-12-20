using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TV.Services.Link;

// The phone owns the field names, option values and action template. The
// desktop may only return positional identifiers and user-entered plain text.
internal static partial class LinkForm
{
    internal const int Limit = 2048;
    internal const string SensitiveNotice = "输入包含账号凭据，请删除后重试，或在手机填写。内容未发送。";

    [GeneratedRegex("""(?:cookie|sessdata|bduss|stoken|__puus|__pus|__kps|bili_jct|lg_site|token|authorization|password|passwd|api[-_]?key|client[-_]?secret|passcode|验证码|短信码|手机号(?:码)?|密码|口令|密钥|凭证|令牌)["']?\s*[:=：]\s*\S|(?:^|\s)bearer\s+\S""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();

    [GeneratedRegex("cookie|token|secret|password|passwd|authorization|api.?key|bduss|sessdata|__puus|__pus|__kps|bili_jct|passcode|验证码|短信码|手机号|口令|密码|凭证|令牌|密钥|提取码|授权码",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrivateField();

    [GeneratedRegex("%(?![a-fA-F0-9]{2})",RegexOptions.CultureInvariant)]
    private static partial Regex StrayPercent();

    internal static bool Sensitive(string text)
    {
        // Match Android's two decoding passes without altering the submitted
        // value. Ordinary URL parameters and punctuation remain valid.
        for (var pass = 0; ; pass++)
        {
            if (Assignment().IsMatch(text)) return true;
            if (pass == 2 || !text.Contains('%')) return false;
            text = Uri.UnescapeDataString(StrayPercent().Replace(text.Replace('+',' '),"%25"));
        }
    }

    internal static bool CanSend(IReadOnlyDictionary<string,string>? fields)
    {
        if (fields is not { Count: > 0 }) return true;
        if (fields.Count > 17 || !fields.TryGetValue("_confirmed",out var flag) || flag != "1") return false;
        for (var i = 0; i < fields.Count - 1; i++)
            if (!fields.TryGetValue("f" + i.ToString(CultureInfo.InvariantCulture),out var value) ||
                value.Length > Limit || value.Any(char.IsControl) || Sensitive(value)) return false;
        return true;
    }

    internal sealed record Field(string Id, string Label, string Value, string Tip, string[] Choices, int Selected);

    private static bool Read(JsonElement item,string key,int limit,out string value,bool optional = false)
    {
        value = "";
        if (!item.TryGetProperty(key,out var raw)) return optional;
        if (raw.ValueKind != JsonValueKind.String || raw.GetString() is not { } text || text.Length > limit ||
            !optional && string.IsNullOrWhiteSpace(text)) return false;
        value = text;
        return true;
    }

    // A missing default is supported. A truncated or ambiguous field is not
    // an editable empty string and must never be sent back as one.
    internal static bool TryRead(JsonElement view,out List<Field> result,out string privateLabel)
    {
        result = [];
        privateLabel = "";
        if (!view.TryGetProperty("fields",out var fields)) return true;
        if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() > 16) return false;
        foreach (var field in fields.EnumerateArray())
        {
            if (field.ValueKind != JsonValueKind.Object || !Read(field,"id",3,out var id) ||
                id != "f" + result.Count.ToString(CultureInfo.InvariantCulture) ||
                !Read(field,"name",256,out var name) || Sensitive(name) ||
                !Read(field,"tip",512,out var tip,true)) return false;
            if (field.TryGetProperty("private",out var flag) && flag.ValueKind != JsonValueKind.False ||
                PrivateField().IsMatch(name) || PrivateField().IsMatch(tip))
            {
                privateLabel = name;
                return false;
            }
            if (!Read(field,"value",Limit,out var value,true) || value.Any(char.IsControl) ||
                Sensitive(value) || Sensitive(tip)) return false;
            List<string> labels = [];
            var selected = -1;
            if (field.TryGetProperty("choices",out var choices))
            {
                if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 64) return false;
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind != JsonValueKind.Object || !Read(choice,"name",256,out var label) ||
                        Sensitive(label) || labels.Contains(label,StringComparer.Ordinal) ||
                        !Read(choice,"value",3,out var index) ||
                        index != "v" + labels.Count.ToString(CultureInfo.InvariantCulture)) return false;
                    if (index == value) selected = labels.Count;
                    labels.Add(label);
                }
                if (labels.Count > 0 && value.Length != 0 && selected < 0) return false;
            }
            result.Add(new(id,name,value,tip,labels.ToArray(),selected));
        }
        return true;
    }
}
