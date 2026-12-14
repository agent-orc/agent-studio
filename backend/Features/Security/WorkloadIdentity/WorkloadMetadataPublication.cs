using AgentStudio.CliHosting.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Security;

internal sealed record WorkloadDiscovery(
    string Issuer, string JwksUri, string[] SubjectTypesSupported, string[] IdTokenSigningAlgValuesSupported,
    string[] ResponseTypesSupported);

internal static class WorkloadMetadata
{
    internal static readonly JsonSerializerOptions DiscoveryJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly JsonSerializerOptions JwksJson = new(JsonSerializerDefaults.Web);

    internal static WorkloadDiscovery Discovery(string issuer) =>
        new(issuer, issuer + WorkloadIdentityOptions.JwksSuffix, ["public"], [FileWorkloadSigner.Algorithm], ["id_token"]);

    internal static object Jwks(IReadOnlyList<WorkloadPublicKey> keys) => new { keys };
}

internal interface IWorkloadMetadataPublisher
{
    string DestinationId { get; }
    void Publish(IReadOnlyList<WorkloadPublicKey> keys);
}

internal sealed class DirectoryWorkloadMetadataPublisher(WorkloadIdentityOptions options) : IWorkloadMetadataPublisher
{
    private readonly string _directory = options.PublicationDirectory!;
    public string DestinationId { get; } = Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{options.Issuer}\n{options.PublicationDirectory}")));

    public void Publish(IReadOnlyList<WorkloadPublicKey> keys)
    {
        var root = ProtectedLocalFile.CanonicalPath(Path.TrimEndingDirectorySeparator(_directory));
        var prefix = Path.Combine(root, options.PathPrefix.TrimStart('/'));
        // Install keys before discovery advertises them. Each file is replaced atomically.
        Write(Path.Combine(prefix, WorkloadIdentityOptions.JwksSuffix.TrimStart('/')),
            JsonSerializer.SerializeToUtf8Bytes(WorkloadMetadata.Jwks(keys), WorkloadMetadata.JwksJson));
        Write(Path.Combine(prefix, WorkloadIdentityOptions.DiscoverySuffix.TrimStart('/')),
            JsonSerializer.SerializeToUtf8Bytes(WorkloadMetadata.Discovery(options.Issuer!), WorkloadMetadata.DiscoveryJson));
    }

    private static void Write(string path, byte[] contents)
    {
        if (ProtectedLocalFile.CanonicalPath(path) != path)
            throw new WorkloadIdentityUnavailableException("The publication files must use canonical paths.");
        var file = new FileInfo(path);
        if (file.Exists && file.Length == contents.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(contents))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
