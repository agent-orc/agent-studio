using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Operator;

/// <summary>Message encryption for Web Push (RFC 8291) with one <c>aes128gcm</c> record (RFC 8188).</summary>
internal static class WebPushEncryption
{
    internal const int PublicKeyBytes = 65;
    internal const int AuthBytes = 16;
    private const int SaltBytes = 16;
    private const int TagBytes = 16;
    private const int RecordSize = 4096;

    internal static byte[] Encrypt(byte[] message, string p256dh, string auth)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(message, p256dh, auth, key, RandomNumberGenerator.GetBytes(SaltBytes));
    }

    internal static byte[] Encrypt(byte[] message, string p256dh, string auth, ECDiffieHellman key, byte[] salt)
    {
        var phonePublic = Base64Url.DecodeFromChars(p256dh);
        using var phone = ECDiffieHellman.Create(PublicKey(phonePublic));
        var ownPublic = Point(key.ExportParameters(includePrivateParameters: false));
        var shared = key.DeriveRawSecretAgreement(phone.PublicKey);
        var input = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Base64Url.DecodeFromChars(auth),
            [.. "WebPush: info\0"u8, .. phonePublic, .. ownPublic]);
        var contentKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        // 0x02 marks the last record; the message needs only one.
        byte[] record = [.. message, 2];
        if (record.Length + TagBytes > RecordSize) throw new ArgumentException("The push message is too long.", nameof(message));
        var result = new byte[SaltBytes + 4 + 1 + PublicKeyBytes + record.Length + TagBytes];
        salt.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(SaltBytes), RecordSize);
        result[SaltBytes + 4] = PublicKeyBytes;
        ownPublic.CopyTo(result, SaltBytes + 5);
        var cipher = result.AsSpan(SaltBytes + 5 + PublicKeyBytes);
        using var aes = new AesGcm(contentKey, TagBytes);
        aes.Encrypt(nonce, record, cipher[..record.Length], cipher[record.Length..]);
        return result;
    }

    /// <summary>True for a P-256 point and a 16-byte secret, which every later message to the phone needs.</summary>
    internal static bool AcceptsKeys(string? p256dh, string? auth)
    {
        if (!Base64Url.IsValid(p256dh, out var pointLength) || pointLength != PublicKeyBytes
            || !Base64Url.IsValid(auth, out var secretLength) || secretLength != AuthBytes) return false;
        try
        {
            using var phone = ECDiffieHellman.Create(PublicKey(Base64Url.DecodeFromChars(p256dh)));
            return true;
        }
        catch (CryptographicException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "WebPushEncryption: the phone key is not a P-256 point");
            return false;
        }
    }

    /// <summary>The uncompressed form of a public key: 0x04, X, Y.</summary>
    internal static byte[] Point(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

    private static ECParameters PublicKey(byte[] point)
    {
        if (point.Length != PublicKeyBytes || point[0] != 4) throw new CryptographicException("Not an uncompressed P-256 point.");
        return new() { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = point[1..33], Y = point[33..] } };
    }
}
