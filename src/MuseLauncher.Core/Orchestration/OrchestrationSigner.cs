using System.Security.Cryptography;
using System.Text;

namespace MuseLauncher.Core.Orchestration;

/// <summary>
/// 任务信封签名/HMAC 校验。密钥与令牌都放在编排目录下，只给本机 PMO 客户端读取：
/// - pmo.key：32 字节随机密钥（base64），HMAC-SHA256 签名任务信封
/// - pmo.token：RPC Bearer 令牌（base64url），防止本机其他进程随意派单
/// 校验用固定时间比较，签名串格式 "hmac-sha256:{hex}"。
/// </summary>
public static class OrchestrationSigner
{
    public const string Scheme = "hmac-sha256:";
    public const int KeyBytes = 32;

    public static string Sign(TaskEnvelope envelope, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 16) throw new ArgumentException("key too short", nameof(key));
        var canonical = TaskEnvelopeCodec.Canonical(envelope);
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical));
        return Scheme + Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static bool Verify(TaskEnvelope envelope, byte[]? key, out string error)
    {
        error = "";
        if (key == null || key.Length < 16) { error = "key-unavailable"; return false; }
        var actual = envelope.Signature ?? "";
        if (actual.Length == 0) { error = "missing-signature"; return false; }
        if (!actual.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            error = "bad-scheme";
            return false;
        }
        var expected = Sign(envelope, key);
        var a = Encoding.ASCII.GetBytes(actual.ToLowerInvariant());
        var b = Encoding.ASCII.GetBytes(expected);
        if (!CryptographicOperations.FixedTimeEquals(a, b))
        {
            error = "signature-mismatch";
            return false;
        }
        return true;
    }

    /// <summary>生成（或读取）本机密钥；文件缺失时创建。目录不存在会先建。</summary>
    public static byte[] LoadOrCreateKey(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path).Trim();
                var existing = Convert.FromBase64String(text);
                if (existing.Length >= KeyBytes) return existing;
            }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
            {
                // 损坏的密钥文件：备份后重建，PMO 侧需要同步更新。
                try { File.Move(path, path + ".broken", overwrite: true); } catch { }
            }
        }
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var fresh = RandomNumberGenerator.GetBytes(KeyBytes);
        File.WriteAllText(path, Convert.ToBase64String(fresh));
        TryRestrict(path);
        return fresh;
    }

    /// <summary>生成（或读取）RPC Bearer 令牌。</summary>
    public static string LoadOrCreateToken(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path).Trim();
                if (text.Length >= 16) return text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        File.WriteAllText(path, fresh);
        TryRestrict(path);
        return fresh;
    }

    /// <summary>尽力把密钥文件收紧到仅当前用户可读（非 Windows 上也按 POSIX 权限处理）。</summary>
    private static void TryRestrict(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    public static bool TokenEquals(string? provided, string? expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected)) return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}