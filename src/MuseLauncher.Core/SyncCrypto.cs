using System.Security.Cryptography;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>
/// MLSYNC1 同步文件加密（与安卓端同一协议，双端互通）：
/// 字节 = ASCII "MLSYNC1" || salt(16B) || nonce(12B) || AES-256-GCM 密文 || tag(16B)。
/// 密钥 = PBKDF2-HMAC-SHA256(口令 UTF-8, salt, 200000 次, 32B)。
/// </summary>
public static class SyncCrypto
{
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("MLSYNC1");
    public const int SaltBytes = 16;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int KeyBytes = 32;
    public const int Iterations = 200000;
    private const int HeaderBytes = 7 + SaltBytes + NonceBytes; // magic + salt + nonce
    public const int OverheadBytes = HeaderBytes + TagBytes;

    public static byte[] DeriveKey(string passphrase, byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        ArgumentNullException.ThrowIfNull(salt);
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
    }

    public static byte[] Encrypt(string passphrase, byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = DeriveKey(passphrase, salt);
        try
        {
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Encrypt(nonce, plaintext, cipher, tag);
            var output = new byte[HeaderBytes + cipher.Length + TagBytes];
            Magic.CopyTo(output, 0);
            salt.CopyTo(output, Magic.Length);
            nonce.CopyTo(output, Magic.Length + SaltBytes);
            cipher.CopyTo(output, HeaderBytes);
            tag.CopyTo(output, HeaderBytes + cipher.Length);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>解密 MLSYNC1 字节。格式不对或口令错误（tag 校验失败）抛 CryptographicException/InvalidDataException。</summary>
    public static byte[] Decrypt(string passphrase, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < OverheadBytes || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("同步文件格式无效（MLSYNC1 头不匹配）");
        var salt = data.AsSpan(Magic.Length, SaltBytes).ToArray();
        var nonce = data.AsSpan(Magic.Length + SaltBytes, NonceBytes).ToArray();
        var cipherLength = data.Length - OverheadBytes;
        var cipher = data.AsSpan(HeaderBytes, cipherLength).ToArray();
        var tag = data.AsSpan(HeaderBytes + cipherLength, TagBytes).ToArray();
        var key = DeriveKey(passphrase, salt);
        try
        {
            var plain = new byte[cipherLength];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
