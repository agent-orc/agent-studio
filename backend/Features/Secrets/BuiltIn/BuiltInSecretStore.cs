using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Shared;

using AgentStudio.TaskServer.RootKeys;

namespace AgentStudio.Secrets;

/// <summary>
/// The built-in encrypted store in the workspace's owner-only
/// <c>.security/secrets</c> directory. Layout, chosen so a file-level backup
/// taken at any moment restores consistently:
/// <code>
/// items/&lt;id&gt;/v000001.sealed.json  immutable, one per active version (envelope encrypted)
/// items/&lt;id&gt;/metadata.json        replaced atomically, authenticated with an HMAC
/// audit/&lt;yyyy-MM&gt;.jsonl            append-only audit (see SecretAuditLog)
/// </code>
/// A version file is durable before the metadata names it, so a crash leaves
/// at most an unreferenced version file. A revoked version's file is deleted
/// once the metadata records the revocation, so restoring an older metadata
/// file cannot make that version resolvable again. The key-encryption key is
/// never part of this directory; a restore needs the same key from its own
/// location. The store creates a key only while it holds no item, and seals a
/// new name only under a key that one of its items names.
/// </summary>
public sealed class BuiltInSecretStore : ISecretStore
{
    public const string Id = "builtin";
    private const int MetadataFormat = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    private readonly string _root;
    internal RootKeyRotation Rotation { get; }
    private readonly IKeyEncryptionKeySource _keys;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BuiltInSecretStore(IConfiguration configuration, IKeyEncryptionKeySource keys)
        : this(SecretStorePaths.DataRoot(configuration), keys, SecretStorePaths.SecurityRoot(configuration))
    {
    }

    public BuiltInSecretStore(string root, IKeyEncryptionKeySource keys) : this(root, keys, root) { }

    private BuiltInSecretStore(string root, IKeyEncryptionKeySource keys, string rotationRoot)
    {
        Rotation = new(rotationRoot);
        _root = root;
        _keys = keys;
    }

    public string StoreId => Id;
    public string Root => _root;
    private string ItemsRoot => Path.Combine(_root, "items");

    public static string SecretId(SecretScope scope, string name)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope.Key.ToLowerInvariant() + "\n" + name)))[..32];

    public static string VersionFileName(int version)
        => "v" + version.ToString("D6", CultureInfo.InvariantCulture) + ".sealed.json";

    public async Task<SecretListing> ListAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var records = new List<SecretRecord>();
            var unreadable = new List<UnreadableSecret>();
            foreach (var id in ItemIds())
            {
                // One item that fails its key or integrity check is flagged; the rest still list.
                try
                {
                    if (ReadMetadata(id) is { } record) records.Add(record);
                }
                catch (SecretKeyUnavailableException ex) { unreadable.Add(Unreadable(id, UnreadableSecret.KeyUnavailable, ex.Message)); }
                catch (SecretIntegrityException ex) { unreadable.Add(Unreadable(id, UnreadableSecret.IntegrityFailed, ex.Message)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The exception message names absolute paths; viewers get the type only.
                    unreadable.Add(Unreadable(id, UnreadableSecret.ReadFailed, "The item could not be read: " + ex.GetType().Name + "."));
                }
            }
            return new SecretListing(
                records.OrderBy(item => item.Scope, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.Ordinal).ToList(),
                unreadable.OrderBy(item => item.Id, StringComparer.Ordinal).ToList());
        }
        finally { _gate.Release(); }
    }

    public async Task<SecretRecord?> FindAsync(SecretScope scope, string name, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return ReadMetadata(SecretId(scope, name)); }
        finally { _gate.Release(); }
    }

    public async Task<SecretRecord> AppendVersionAsync(
        SecretScope scope, string name, ReadOnlyMemory<byte> value,
        Func<SecretRecord?, SecretRecord> transition, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Rotation.RequireIdle();
            var id = SecretId(scope, name);
            var current = ReadMetadata(id);
            var next = transition(current) with { Id = id, Scope = scope.Key, Name = name };
            var version = next.Versions.Max(item => item.Version);
            if (current is not null && version <= current.Versions.Max(item => item.Version))
                throw new InvalidOperationException("A new secret version must be newer than every stored version.");

            // A key is created only for an empty store; once items exist only the key that sealed them may open them.
            var existing = ItemIds().ToList();
            var kek = _keys.Load(createIfMissing: existing.Count == 0);
            if (current is null) RequireKeyOfExistingItems(kek, existing);
            var sealedVersion = SecretEnvelope.Seal(kek, id, version, value.Span);
            var directory = EnsureDirectory(Path.Combine(ItemsRoot, id));
            WriteAtomically(Path.Combine(directory, VersionFileName(version)),
                JsonSerializer.SerializeToUtf8Bytes(sealedVersion, Json));
            WriteMetadata(kek, next);
            DeleteRevokedVersionFiles(next);
            return next;
        }
        finally { _gate.Release(); }
    }

    public async Task<SecretRecord> UpdateAsync(SecretScope scope, string name, Func<SecretRecord, SecretRecord> transition, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Rotation.RequireIdle();
            var id = SecretId(scope, name);
            var current = ReadMetadata(id) ?? throw new SecretNotFoundException(new SecretReference(scope, name).ToString());
            var next = transition(current) with { Id = id, Scope = scope.Key, Name = name };
            if (!ReferenceEquals(next, current) && next != current)
            {
                WriteMetadata(_keys.Load(createIfMissing: false), next);
                DeleteRevokedVersionFiles(next);
            }
            return next;
        }
        finally { _gate.Release(); }
    }

    public async Task<byte[]> ReadValueAsync(SecretScope scope, string name, int version, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = SecretId(scope, name);
            var record = ReadMetadata(id) ?? throw new SecretNotFoundException(new SecretReference(scope, name).ToString());
            var stored = record.Versions.FirstOrDefault(item => item.Version == version)
                         ?? throw new SecretNotFoundException(new SecretReference(scope, name, version).ToString());
            // Checked under the store lock: a revocation that won the race since the caller picked the version stops issuance.
            if (!stored.Active) throw new SecretRevokedException(new SecretReference(scope, name, version).ToString());
            var path = Path.Combine(ItemsRoot, id, VersionFileName(version));
            if (!File.Exists(path))
                throw new SecretIntegrityException($"Version {version} is named by the metadata but its sealed file is missing.");
            var key = _keys.Load(createIfMissing: false);
            var sealedVersion = DecodeVersion(File.ReadAllBytes(Rotation.ResolveRead(path, key.Id)));
            return SecretEnvelope.Open(key, sealedVersion, id, version);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteAsync(SecretScope scope, string name, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Rotation.RequireIdle();
            var directory = Path.Combine(ItemsRoot, SecretId(scope, name));
            if (!Directory.Exists(directory)) return false;
            // Rename first so a crash never leaves metadata pointing at half-deleted versions.
            var tombstone = directory + ".deleted-" + Guid.NewGuid().ToString("N");
            Directory.Move(directory, tombstone);
            Directory.Delete(tombstone, recursive: true);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Runs the checks of a first put without sealing anything: the key loads
    /// (an empty store creates it, as its first write would), it may seal a new
    /// name, and the items directory takes a file.
    /// </summary>
    public async Task EnsureWritableAsync(SecretScope scope, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Rotation.RequireIdle();
            var existing = ItemIds().ToList();
            RequireKeyOfExistingItems(_keys.Load(createIfMissing: existing.Count == 0), existing);
            var probe = Path.Combine(EnsureDirectory(ItemsRoot), ".write-check-" + Guid.NewGuid().ToString("N") + ".tmp");
            WriteAtomically(probe, []);
            File.Delete(probe);
        }
        finally { _gate.Release(); }
    }

    private IEnumerable<string> ItemIds()
        => Directory.Exists(ItemsRoot)
            ? Directory.EnumerateDirectories(ItemsRoot).Select(Path.GetFileName).OfType<string>()
                .Where(id => !id.Contains('.', StringComparison.Ordinal))
            : [];

    /// <summary>
    /// Refuses to seal a new name under a valid but wrong key (stale or
    /// mistyped environment key): when the store holds sealed items, at least
    /// one of them must name the loaded key, or the store would fork.
    /// </summary>
    private void RequireKeyOfExistingItems(KeyEncryptionKey kek, IReadOnlyList<string> ids)
    {
        var sealedKeys = ids.Select(MetadataKeyId).OfType<string>().ToList();
        if (sealedKeys.Count == 0 || sealedKeys.Contains(kek.Id, StringComparer.Ordinal)) return;
        throw new SecretKeyUnavailableException(
            $"The configured key-encryption key {kek.Id} sealed none of the {sealedKeys.Count} stored items "
            + $"(they name {string.Join(", ", sealedKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}). "
            + "A new secret is not sealed under it, so the store does not fork: configure the key that sealed the items.");
    }

    /// <summary>The key id an item's metadata names, unverified; null when the item has no readable metadata.</summary>
    private string? MetadataKeyId(string id)
    {
        var path = Path.Combine(ItemsRoot, id, "metadata.json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<MetadataEnvelope>(File.ReadAllBytes(path), Json)?.KeyId is { Length: > 0 } keyId ? keyId : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Scope and name come from the unverified payload, for display only; either may be null.</summary>
    private UnreadableSecret Unreadable(string id, string problem, string reason)
    {
        string? scope = null, name = null;
        try
        {
            var envelope = JsonSerializer.Deserialize<MetadataEnvelope>(File.ReadAllBytes(Path.Combine(ItemsRoot, id, "metadata.json")), Json);
            if (envelope?.Payload is { Length: > 0 } payload
                && JsonSerializer.Deserialize<UnverifiedIdentity>(payload, PayloadJson) is { } claimed)
            {
                scope = SecretScope.TryParse(claimed.Scope, out var parsed) ? parsed.Key : null;
                name = SecretReference.IsValidName(claimed.Name) ? claimed.Name : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            reason += " Its scope and name cannot be read either: " + ex.GetType().Name + ".";
        }
        return new UnreadableSecret(id, scope, name, problem, reason);
    }

    /// <summary>Removes the sealed file of every revoked version after the metadata recorded the revocation.</summary>
    private void DeleteRevokedVersionFiles(SecretRecord record)
    {
        foreach (var version in record.Versions.Where(item => !item.Active))
        {
            var path = Path.Combine(ItemsRoot, record.Id, VersionFileName(version.Version));
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private SecretRecord? ReadMetadata(string id)
    {
        var path = Path.Combine(ItemsRoot, id, "metadata.json");
        if (!File.Exists(path)) return null;
        var key = _keys.Load(createIfMissing: false);
        return DecodeMetadata(File.ReadAllBytes(Rotation.ResolveRead(path, key.Id)), id, key);
    }

    private static SecretRecord DecodeMetadata(byte[] bytes, string id, KeyEncryptionKey kek)
    {
        MetadataEnvelope? envelope;
        try { envelope = JsonSerializer.Deserialize<MetadataEnvelope>(bytes, Json); }
        catch (JsonException) { throw new SecretIntegrityException($"Secret metadata {id} is not valid JSON."); }
        if (envelope is null || envelope.Format != MetadataFormat || string.IsNullOrEmpty(envelope.Payload) || string.IsNullOrEmpty(envelope.Mac))
            throw new SecretIntegrityException($"Secret metadata {id} has an unsupported shape.");
        if (!string.Equals(envelope.KeyId, kek.Id, StringComparison.Ordinal))
            throw new SecretKeyUnavailableException(
                $"Secret metadata {id} was written with key-encryption key {envelope.KeyId}; the configured key is {kek.Id}.");
        byte[] expected;
        try { expected = Convert.FromBase64String(envelope.Mac); }
        catch (FormatException) { throw new SecretIntegrityException($"Secret metadata {id} carries a malformed MAC."); }
        if (!CryptographicOperations.FixedTimeEquals(Mac(kek, id, envelope.Payload), expected))
            throw new SecretIntegrityException($"Secret metadata {id} failed its integrity check.");
        var record = JsonSerializer.Deserialize<SecretRecord>(envelope.Payload, PayloadJson)
            ?? throw new SecretIntegrityException($"Secret metadata {id} is empty.");
        if (!string.Equals(record.Id, id, StringComparison.Ordinal))
            throw new SecretIntegrityException($"Secret metadata {id} names another secret.");
        return record;
    }

    private void WriteMetadata(KeyEncryptionKey kek, SecretRecord record)
    {
        var directory = EnsureDirectory(Path.Combine(ItemsRoot, record.Id));
        WriteAtomically(Path.Combine(directory, "metadata.json"), EncodeMetadata(kek, record));
    }

    private static byte[] EncodeMetadata(KeyEncryptionKey key, SecretRecord record)
    {
        var payload = JsonSerializer.Serialize(record, PayloadJson);
        var envelope = new MetadataEnvelope(MetadataFormat, key.Id, payload, Convert.ToBase64String(Mac(key, record.Id, payload)));
        return JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
    }

    internal IEnumerable<string> RotationFiles(KeyEncryptionKey key)
    {
        foreach (var id in ItemIds())
        {
            var folder = Path.Combine(ItemsRoot, id);
            var metadata = Path.Combine(folder, "metadata.json");
            if (File.Exists(metadata))
            {
                var record = DecodeMetadata(File.ReadAllBytes(metadata), id, key);
                foreach (var version in record.Versions.Where(version => version.Active))
                    if (!File.Exists(Path.Combine(folder, VersionFileName(version.Version))))
                        throw new SecretIntegrityException("An active secret version is missing.");
                yield return metadata;
            }
            foreach (var path in Directory.EnumerateFiles(folder, "v*.sealed.json").Order(StringComparer.Ordinal))
                yield return path;
        }
    }

    internal byte[] RewrapFile(string path, KeyEncryptionKey current, KeyEncryptionKey replacement)
    {
        var bytes = File.ReadAllBytes(path);
        var id = Path.GetFileName(Path.GetDirectoryName(path))!;
        if (Path.GetFileName(path) == "metadata.json")
            return EncodeMetadata(replacement, DecodeMetadata(bytes, id, current));
        var envelope = DecodeVersion(bytes);
        return JsonSerializer.SerializeToUtf8Bytes(
            SecretEnvelope.Rewrap(current, replacement, envelope, id, VersionFromPath(path)), Json);
    }

    internal static void VerifyFile(string path, byte[] bytes, KeyEncryptionKey key)
    {
        var id = Path.GetFileName(Path.GetDirectoryName(path))!;
        if (Path.GetFileName(path) == "metadata.json") DecodeMetadata(bytes, id, key);
        else SecretEnvelope.Verify(key, DecodeVersion(bytes), id, VersionFromPath(path));
    }

    private static SealedSecretVersion DecodeVersion(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<SealedSecretVersion>(bytes, Json)
                ?? throw new SecretIntegrityException("The sealed version file is empty.");
        }
        catch (JsonException) { throw new SecretIntegrityException("The sealed version file is not valid JSON."); }
    }

    private static int VersionFromPath(string path)
    {
        var name = Path.GetFileName(path);
        if (!int.TryParse(name.AsSpan(1, name.Length - 1 - ".sealed.json".Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out var version) || VersionFileName(version) != name)
            throw new SecretIntegrityException("A sealed version filename is invalid.");
        return version;
    }

    private static byte[] Mac(KeyEncryptionKey kek, string id, string payload)
    {
        var key = kek.DeriveMetadataKey();
        try { return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(id + "\n" + payload)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private string EnsureDirectory(string directory)
    {
        foreach (var path in new[] { _root, ItemsRoot, directory })
            OwnerOnlyAccess.CreateDirectory(path);
        return directory;
    }

    internal static void WriteAtomically(string path, byte[] content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        OwnerOnlyAccess.ApplyCreateMode(options);
        var stream = new FileStream(temporary, options);
        try
        {
            using (stream)
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            // Preserve the original write failure even if the volume also refuses cleanup.
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "Temporary secret file cleanup failed");
            }
            throw;
        }
    }

    private sealed record MetadataEnvelope(int Format, string KeyId, string Payload, string Mac);
    private sealed record UnverifiedIdentity(string? Scope, string? Name);
}
