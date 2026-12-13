namespace MuseLauncher.Core;

/// <summary>
/// CEO 平台入口的地址逻辑：默认地址、空值回退与 http/https 校验。
/// 纯逻辑无 UI 依赖，供全局设置卡与单测共用（与安卓 CeoPlatformHelper 保持同口径）。
/// </summary>
public static class CeoPlatformHelper
{
    /// <summary>CEO 平台默认地址（用户未配置 / 配置为空时使用）。</summary>
    public const string DefaultUrl = "http://192.168.124.251:39290";

    /// <summary>去空白；空值回退默认地址，非空原样返回（不改写用户填写的地址）。</summary>
    public static string Normalize(string? url)
    {
        var trimmed = (url ?? "").Trim();
        return trimmed.Length > 0 ? trimmed : DefaultUrl;
    }

    /// <summary>
    /// 是否可交给系统浏览器打开：必须以 http:// 或 https:// 开头（大小写不敏感），
    /// 且能解析为带主机名的绝对 URI。file:/javascript: 等其它 scheme 一律拒绝。
    /// </summary>
    public static bool IsValidHttpUrl(string? url)
    {
        var trimmed = (url ?? "").Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.Host.Length > 0;
    }
}
