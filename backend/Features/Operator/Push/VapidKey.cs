using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Secrets;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>The key pair a push service recognizes this installation by (VAPID, RFC 8292).</summary>
internal sealed class VapidKey(byte[] privateKey)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);
    /// <summary>
    /// The contact a push service requires. It names the product, so no message tells the push
    /// service the address of the installation or of a person.
    /// </summary>
    private const string Contact = "https://github.com/agent-orc/agent-studio";

    internal string PublicKey { get; } = ReadPublicKey(privateKey);

    internal string Authorization(Uri endpoint, DateTimeOffset now)
    {
        var header = Part(new { typ = "JWT", alg = "ES256" });
        var claims = Part(new
        {
            aud = endpoint.GetLeftPart(UriPartial.Authority), exp = (now + TokenLifetime).ToUnixTimeSeconds(), sub = Contact,
        });
        using var key = Import(privateKey);
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256);
        return $"vapid t={header}.{claims}.{Base64Url.EncodeToString(signature)}, k={PublicKey}";
    }

    internal static byte[] CreatePrivateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKey();
    }

    private static string ReadPublicKey(byte[] privateKey)
    {
        using var key = Import(privateKey);
        return Base64Url.EncodeToString(WebPushEncryption.Point(key.ExportParameters(includePrivateParameters: false)));
    }

    private static ECDsa Import(byte[] privateKey)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(privateKey, out _);
        return key;
    }

    private static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
}

/// <summary>
/// The one key pair of the installation. The private key lies in the secret store at workspace level
/// and no workload can read it. It is read once per start.
/// </summary>
internal sealed class VapidKeyStore(ISecretProvider secrets)
{
    private const string Purpose = "operator-push";
    private static readonly SecretReference Reference = new(SecretScope.Workspace, SecretAccessPolicy.PushSigningKeyName);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VapidKey? _key;

    /// <summary>The key pair, created for the first person who asks for the public key.</summary>
    internal async Task<VapidKey> GetOrCreateAsync(string userId, CancellationToken ct)
        => (await LoadAsync(userId, ct))!;

    /// <summary>The key pair, or null while none exists.</summary>
    internal Task<VapidKey?> FindAsync(CancellationToken ct) => LoadAsync(null, ct);

    private async Task<VapidKey?> LoadAsync(string? createFor, CancellationToken ct)
    {
        if (_key is { } loaded) return loaded;
        await _gate.WaitAsync(ct);
        try
        {
            if (_key is { } other) return other;
            var stored = await ReadAsync(ct);
            if (stored is null)
            {
                if (createFor is null) return null;
                stored = VapidKey.CreatePrivateKey();
                await secrets.PutAsync(SecretScope.Workspace, Reference.Name, Convert.ToBase64String(stored),
                    SecretActor.Human(createFor), ct);
            }
            return _key = new VapidKey(stored);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]?> ReadAsync(CancellationToken ct)
    {
        try
        {
            return Convert.FromBase64String((await secrets.GetForPlatformAsync(Reference, Purpose, ct)).Value);
        }
        catch (Exception exception) when (exception is SecretNotFoundException or SecretRevokedException)
        {
            SilentCatch.Note(exception, "VapidKeyStore: no push signing key is stored");
            return null;
        }
    }
}
