using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.TaskServer.Contracts;

public static class HostedAppIdentityProtocol
{
    public const string IssuePath = "/api/runner/workload-identity/app";
    public const string ResolvePath = "/api/workload-identity/app/secrets/resolve";
    public const string TokenVariable = "IDENTITY_TOKEN_FILE";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public static (DateTimeOffset Issued, DateTimeOffset Expires) ReadLifetime(JsonElement claims)
    {
        var issued = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("iat").GetInt64());
        var expires = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());
        if (expires <= issued || expires - issued > Lifetime)
            throw new FormatException("Invalid hosted app identity lifetime.");
        return (issued, expires);
    }

    public static JsonDocument ReadClaims(string token)
    {
        var segments = token.Split('.');
        return segments.Length == 3 && token.Length <= 8192
            ? JsonDocument.Parse(Base64Url.DecodeFromChars(segments[1]))
            : throw new FormatException("Invalid hosted app identity format.");
    }
}

public sealed record HostedAppIdentityRequest(string Project, string Environment, string Artifact, string PublicKey);

/// <summary>Delivers an identity to the holder of a fresh host key without returning the bearer value in an API response.</summary>
public sealed record HostedAppIdentityEnvelope(byte[] WrappedKey, byte[] Nonce, byte[] Ciphertext, byte[] Tag)
{
    public static HostedAppIdentityEnvelope Seal(RSA recipient, string token)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes(token);
        try
        {
            using var cipher = new AesGcm(key, 16);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            cipher.Encrypt(nonce, plaintext, ciphertext, tag);
            return new(recipient.Encrypt(key, RSAEncryptionPadding.OaepSHA256), nonce, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string Open(RSA recipient)
    {
        if (WrappedKey is not { Length: 256 } || Nonce is not { Length: 12 }
            || Ciphertext is not { Length: > 0 and <= 8192 } || Tag is not { Length: 16 })
            throw new CryptographicException("Invalid hosted app identity envelope.");

        var key = recipient.Decrypt(WrappedKey, RSAEncryptionPadding.OaepSHA256);
        var plaintext = new byte[Ciphertext.Length];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(Nonce, Ciphertext, Tag, plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
