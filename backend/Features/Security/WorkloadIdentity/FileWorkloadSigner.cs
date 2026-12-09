using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Security;

internal sealed class FileWorkloadSigner(WorkloadIdentityOptions options, IKeyEncryptionKeySource keySource,
    TimeProvider clock, IWorkloadMetadataPublisher? publisher = null) : IWorkloadSigner
{
    internal const string Algorithm = "RS256";
    internal static readonly TimeSpan PublicationLead = TimeSpan.FromDays(1);
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private sealed record SigningKey(WorkloadPublicKey Public, byte[] Private, DateTimeOffset ActivatedAt,
        DateTimeOffset? LastExpiry = null);
    private sealed record StagedKey(SigningKey Key, DateTimeOffset UseFrom,
        DateTimeOffset? PublishedAt = null, string? PublishedDestination = null);
    private sealed record RetiredKey(WorkloadPublicKey Public, DateTimeOffset LastExpiry);
    private sealed record KeyRing(string InstallationId, SigningKey Active, StagedKey? Next = null, RetiredKey? Previous = null,
        string[]? PendingInlineRefreshes = null);

    public string InstallationId => WithKeys((ring, _) => ring.InstallationId);

    public IReadOnlyList<WorkloadPublicKey> GetPublicKeys() => WithKeys((ring, _) => PublicKeys(ring));

    internal string[] PendingInlineRefreshes() => WithKeys((ring, _) => ring.PendingInlineRefreshes ?? []);

    internal void AcknowledgeInlineRefresh(string keyId) => WithKeys((ring, save) =>
    {
        var pending = ring.PendingInlineRefreshes ?? [];
        if (pending.Contains(keyId, StringComparer.Ordinal))
            save(ring with { PendingInlineRefreshes = pending.Where(id => id != keyId).ToArray() });
        return true;
    });

    private static IReadOnlyList<WorkloadPublicKey> PublicKeys(KeyRing ring) =>
    [
        ring.Active.Public,
        .. (ring.Next is { } next ? new[] { next.Key.Public } : []),
        .. (ring.Previous is { } previous ? new[] { previous.Public } : [])
    ];

    public WorkloadSignature Sign(byte[] payload, DateTimeOffset expiresAt) => WithKeys((ring, save) =>
    {
        var key = ring.Active;
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(key.Private, out _);
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new { alg = key.Public.Alg, typ = "JWT", kid = key.Public.Kid }));
        var input = $"{header}.{Base64Url.EncodeToString(payload)}";
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        // Persist the retention bound before an assertion can leave Studio.
        if (key.LastExpiry is null || expiresAt > key.LastExpiry)
            save(ring with { Active = key with { LastExpiry = expiresAt } });
        return new WorkloadSignature($"{input}.{Base64Url.EncodeToString(signature)}", key.Public.Kid);
    });

    private T WithKeys<T>(Func<KeyRing, Action<KeyRing>, T> read)
    {
        var path = CustodyPath();
        var mutexName = "AgentStudio.WorkloadSigner." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)));
        using var mutex = new Mutex(false, mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new WorkloadIdentityUnavailableException("The signing key store is busy.");
        }
        catch (AbandonedMutexException exception)
        {
            SilentCatch.Note(exception, "Workload signing key store writer exited.");
        }

        try
        {
            var wrappingKey = keySource.Load(createIfMissing: false).DeriveWorkloadSigningStoreKey();
            try
            {
                return WithKeyRing(path, wrappingKey, read);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(wrappingKey);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private T WithKeyRing<T>(string path, byte[] wrappingKey, Func<KeyRing, Action<KeyRing>, T> read)
    {
        var now = clock.GetUtcNow();
        var stored = File.Exists(path) ? Load(path, wrappingKey) : null;
        var ring = stored ?? new(Guid.NewGuid().ToString("N"), CreateKey(now));
        KeyRing updated = ring;
        try
        {
            updated = Rotate(ring, now);
            if (updated != stored) Save(path, wrappingKey, updated);
            if (publisher is not null)
            {
                publisher.Publish(PublicKeys(updated));
                if (updated.Next is { } next && next.PublishedDestination != publisher.DestinationId)
                {
                    updated = updated with { Next = next with
                    {
                        PublishedAt = clock.GetUtcNow(), PublishedDestination = publisher.DestinationId
                    } };
                    Save(path, wrappingKey, updated);
                }
            }
            return read(updated, state => Save(path, wrappingKey, state));
        }
        finally
        {
            Clear(ring);
            Clear(updated);
        }
    }

    private KeyRing Rotate(KeyRing ring, DateTimeOffset now)
    {
        if (ring.Previous is { } previous && now >= previous.LastExpiry)
            ring = ring with { Previous = null };

        if (ring.Next is { } next && now >= next.UseFrom && ring.Previous is null
            && (publisher is null || (next.PublishedDestination == publisher.DestinationId
                && now >= next.PublishedAt + PublicationLead)))
        {
            var retired = ring.Active.LastExpiry is { } expiry && expiry > now
                ? new RetiredKey(ring.Active.Public, expiry) : null;
            return ring with { Active = next.Key with { ActivatedAt = now }, Next = null, Previous = retired };
        }

        var due = ring.Active.ActivatedAt + options.RotationInterval;
        if (ring.Next is null && now >= due - PublicationLead)
        {
            var key = CreateKey(now);
            return ring with
            {
                Next = new(key, now + PublicationLead),
                PendingInlineRefreshes = [.. (ring.PendingInlineRefreshes ?? []), key.Public.Kid]
            };
        }

        return ring;
    }

    private static SigningKey CreateKey(DateTimeOffset now)
    {
        using var rsa = RSA.Create(3072);
        var publicKey = rsa.ExportParameters(false);
        var kid = Base64Url.EncodeToString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        return new(new(kid, Algorithm, Base64Url.EncodeToString(publicKey.Modulus!),
            Base64Url.EncodeToString(publicKey.Exponent!)), rsa.ExportPkcs8PrivateKey(), now);
    }

    private static void Clear(KeyRing ring)
    {
        CryptographicOperations.ZeroMemory(ring.Active.Private);
        if (ring.Next is { } next) CryptographicOperations.ZeroMemory(next.Key.Private);
    }

    private static KeyRing Load(string path, byte[] wrappingKey)
    {
        OwnerOnlyAccess.RejectForeignAccess(path);
        var encrypted = File.ReadAllBytes(path);
        if (encrypted.Length <= NonceLength + TagLength)
            throw new WorkloadIdentityUnavailableException("The signing key file is invalid.");
        var payload = new byte[encrypted.Length - NonceLength - TagLength];
        try
        {
            using var cipher = new AesGcm(wrappingKey, TagLength);
            cipher.Decrypt(encrypted.AsSpan(0, NonceLength), encrypted.AsSpan(NonceLength + TagLength),
                encrypted.AsSpan(NonceLength, TagLength), payload);
            return JsonSerializer.Deserialize<KeyRing>(payload)
                ?? throw new WorkloadIdentityUnavailableException("The signing key file is invalid.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static void Save(string path, byte[] wrappingKey, KeyRing ring)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(ring);
        var encrypted = new byte[payload.Length + NonceLength + TagLength];
        try
        {
            var nonce = encrypted.AsSpan(0, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(wrappingKey, TagLength);
            cipher.Encrypt(nonce, payload, encrypted.AsSpan(NonceLength + TagLength),
                encrypted.AsSpan(NonceLength, TagLength));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = OwnerOnlyAccess.CreateNewFile(temporary))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string CustodyPath()
    {
        if (options.KeyFile is not { Length: > 0 } configured || !Path.IsPathFullyQualified(configured))
            throw new WorkloadIdentityUnavailableException("Configure an absolute WorkloadIdentity:KeyFile outside the workspace.");
        var path = Path.GetFullPath(configured);
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Workspace));
        var resolved = WorkloadIdentityOptions.ResolveLinks(path);
        var workspaceResolved = WorkloadIdentityOptions.ResolveLinks(workspace);
        if (WorkloadIdentityOptions.ContainsPath(workspace, path)
            || WorkloadIdentityOptions.ContainsPath(workspaceResolved, resolved))
            throw new WorkloadIdentityUnavailableException("The workload signing key file must be outside the workspace.");
        if (resolved != path)
            throw new WorkloadIdentityUnavailableException("Configure the canonical path to the workload signing key file.");
        if (options.PublicationDirectory is { } publication)
        {
            var root = WorkloadIdentityOptions.ResolveLinks(Path.TrimEndingDirectorySeparator(publication));
            if (WorkloadIdentityOptions.ContainsPath(root, path) || WorkloadIdentityOptions.ContainsPath(root, workspaceResolved)
                || WorkloadIdentityOptions.ContainsPath(workspaceResolved, root))
                throw new WorkloadIdentityUnavailableException("The publication directory must be separate from the workspace and signing key.");
        }
        OwnerOnlyAccess.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

}

internal sealed class WorkloadIdentityUnavailableException(string message) : Exception(message)
{
    internal static bool IsExpected(Exception exception) => exception is WorkloadIdentityUnavailableException
        or SecretKeyUnavailableException or IOException or UnauthorizedAccessException or CryptographicException or JsonException;
}
