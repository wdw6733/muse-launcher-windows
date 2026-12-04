using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 把用户粘贴的 Cookie 文本解析为 <see cref="CredentialCookie"/> 列表，支持三种格式：
/// Header String（k=v; k=v，Cookie-Editor 的 Header String 导出）、JSON 对象、JSON 数组
/// （Cookie-Editor / EditThisCookie 的条目数组）。输出满足 CredentialArchive 的校验规则：
/// 域名只保留 muse.ai 范围（JSON 条目里非 muse.ai 域名的 Cookie 会被跳过），
/// hatch_sess 强制 Secure + HttpOnly。所有异常信息都是固定文案，绝不包含 Cookie 值。
/// </summary>
public static class CookieHeaderParser
{
    public const string AuthCookieName = CookieProbe.AuthCookieName;
    private const int MaximumInputChars = 256 * 1024;
    private const int MaximumCookies = 1000;
    private const int MaximumNameChars = 256;
    private const int MaximumValueChars = 16_384;
    private const string DefaultDomain = ".muse.ai";
    private const string DefaultPath = "/";

    public static List<CredentialCookie> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("CK 内容为空，请粘贴 Cookie-Editor 导出的 Cookie 文本");
        var input = text.Trim().TrimStart('\uFEFF').Trim();
        if (input.Length > MaximumInputChars)
            throw new FormatException("CK 内容过长");
        // 从 DevTools 复制时常带 "Cookie:" 前缀，去掉后再判断格式。
        if (input.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            input = input["cookie:".Length..].TrimStart();

        var raw = input.StartsWith('[') ? ParseJsonArray(input)
            : input.StartsWith('{') ? ParseJsonObject(input)
            : ParseHeaderString(input);
        return Finalize(raw);
    }

    private static List<CredentialCookie> ParseHeaderString(string input)
    {
        var cookies = new List<CredentialCookie>();
        foreach (var segment in input.Split(';'))
        {
            var part = segment.Trim();
            if (part.Length == 0) continue;
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;
            var name = part[..equals].Trim();
            var value = part[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1];
            if (TryBuild(name, value, DefaultDomain, DefaultPath,
                    isSecure: false, isHttpOnly: false, sameSite: "Lax",
                    expiresUnixSeconds: null, out var cookie))
                cookies.Add(cookie!);
        }
        return cookies;
    }

    private static List<CredentialCookie> ParseJsonObject(string input)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(input); }
        catch (JsonException) { throw new FormatException("无法识别 CK 格式：JSON 对象解析失败"); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("无法识别 CK 格式：JSON 顶层必须是对象");
            var cookies = new List<CredentialCookie>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!TryScalarValue(property.Value, out var value)) continue;
                if (TryBuild(property.Name, value, DefaultDomain, DefaultPath,
                        isSecure: false, isHttpOnly: false, sameSite: "Lax",
                        expiresUnixSeconds: null, out var cookie))
                    cookies.Add(cookie!);
            }
            return cookies;
        }
    }

    private static List<CredentialCookie> ParseJsonArray(string input)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(input); }
        catch (JsonException) { throw new FormatException("无法识别 CK 格式：JSON 数组解析失败"); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new FormatException("无法识别 CK 格式：JSON 顶层必须是数组");
            var cookies = new List<CredentialCookie>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                    fields[property.Name] = property.Value;

                if (!fields.TryGetValue("name", out var nameElement) || !TryScalarValue(nameElement, out var name))
                    continue;
                if (!fields.TryGetValue("value", out var valueElement) || !TryScalarValue(valueElement, out var value))
                    continue;

                var domain = DefaultDomain;
                if (fields.TryGetValue("domain", out var domainElement) && TryScalarValue(domainElement, out var domainText)
                    && domainText.Trim().Length > 0)
                {
                    // 非 muse.ai 域名的 Cookie 与登录无关，且无法通过归档校验，直接跳过。
                    if (!IsMuseDomain(domainText.Trim())) continue;
                    domain = domainText.Trim();
                }
                var path = DefaultPath;
                if (fields.TryGetValue("path", out var pathElement) && TryScalarValue(pathElement, out var pathText)
                    && pathText.StartsWith('/') && !pathText.Contains(';'))
                    path = pathText;

                double? expires = null;
                if (!GetBoolean(fields, "session")
                    && (TryGetDouble(fields, "expirationDate", out var expiry) || TryGetDouble(fields, "expires", out expiry))
                    && double.IsFinite(expiry) && expiry > 0
                    && expiry < 253_402_300_800d)
                    expires = expiry;

                if (TryBuild(name, value, domain, path,
                        isSecure: GetBoolean(fields, "secure"),
                        isHttpOnly: GetBoolean(fields, "httpOnly"),
                        sameSite: NormalizeSameSite(fields),
                        expiresUnixSeconds: expires, out var cookie))
                    cookies.Add(cookie!);
            }
            return cookies;
        }
    }

    private static List<CredentialCookie> Finalize(List<CredentialCookie> raw)
    {
        // 同名同域同路径以后出现的值为准（Header String 里重复粘贴时常见）。
        var order = new List<CredentialCookie>();
        var positions = new Dictionary<(string Domain, string Path, string Name), int>();
        foreach (var cookie in raw)
        {
            var key = (cookie.Domain.ToLowerInvariant(), cookie.Path, cookie.Name);
            if (positions.TryGetValue(key, out var index)) order[index] = cookie;
            else
            {
                positions[key] = order.Count;
                order.Add(cookie);
            }
        }
        if (order.Count == 0)
            throw new FormatException("没有解析到任何 Cookie，请确认粘贴内容完整");
        if (order.Count > MaximumCookies)
            throw new FormatException("Cookie 数量超出限制");
        var auth = order.FirstOrDefault(cookie =>
            string.Equals(cookie.Name, AuthCookieName, StringComparison.Ordinal));
        if (auth == null)
            throw new FormatException("未找到 hatch_sess，请确认粘贴的是 muse.ai 的完整 Cookie（推荐 Cookie-Editor 的 Header String 导出）");
        // 登录会话 Cookie 必须按站点实际属性写入，避免被浏览器降级处理。
        auth.IsSecure = true;
        auth.IsHttpOnly = true;
        return order;
    }

    private static bool TryBuild(string name, string value, string domain, string path,
        bool isSecure, bool isHttpOnly, string sameSite, double? expiresUnixSeconds,
        out CredentialCookie? cookie)
    {
        cookie = null;
        if (name.Length is 0 or > MaximumNameChars || value.Length > MaximumValueChars) return false;
        if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))) return false;
        if (value.Any(char.IsControl)) return false;
        cookie = new CredentialCookie
        {
            Name = name,
            Value = value,
            Domain = domain,
            Path = path,
            IsSecure = isSecure,
            IsHttpOnly = isHttpOnly,
            IsSession = expiresUnixSeconds is null,
            SameSite = sameSite,
            ExpiresUnixSeconds = expiresUnixSeconds,
        };
        return true;
    }

    private static bool TryScalarValue(JsonElement element, out string value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = element.GetString()!;
                return true;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                value = element.GetRawText();
                return true;
            default:
                value = "";
                return false;
        }
    }

    private static bool GetBoolean(IReadOnlyDictionary<string, JsonElement> fields, string key)
        => fields.TryGetValue(key, out var element) && element.ValueKind == JsonValueKind.True;

    private static bool TryGetDouble(IReadOnlyDictionary<string, JsonElement> fields, string key, out double value)
    {
        value = 0;
        return fields.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value);
    }

    private static string NormalizeSameSite(IReadOnlyDictionary<string, JsonElement> fields)
    {
        if (!fields.TryGetValue("sameSite", out var element) || !TryScalarValue(element, out var text))
            return "Lax";
        return text.Trim().ToLowerInvariant() switch
        {
            "strict" => "Strict",
            "none" or "no_restriction" => "None",
            _ => "Lax",
        };
    }

    private static bool IsMuseDomain(string domain)
    {
        var value = domain.StartsWith('.') ? domain[1..] : domain;
        return value.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase);
    }
}
