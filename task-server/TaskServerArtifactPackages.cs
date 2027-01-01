using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using Microsoft.Data.Sqlite;
using ArtifactIngestRequest = AgentStudio.TaskServer.Contracts.ArtifactIngestRequest;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    /// <summary>
    /// Stores the files of one package in one write transaction (AGT-5484). A
    /// file that would be refused alone is refused with that answer and the
    /// others count; a lost fence or a storage fault refuses the whole package.
    /// </summary>
    public async Task<ArtifactPackageResponse> IngestArtifactPackageAsync(
        string runId, ArtifactPackageRequest package, long maxFileBytes, string actorId, CancellationToken ct)
    {
        RequireWritable();
        if (package.Files is not { Count: > 0 and <= ArtifactPackageProtocol.MaxFiles })
            throw new ArgumentException($"An artifact package carries 1 to {ArtifactPackageProtocol.MaxFiles} files.");
        var stored = new List<string>();
        var refused = new List<ArtifactRefusal>();
        var accepted = new List<(ArtifactIngestRequest Request, byte[] Content, string Sha)>();
        foreach (var file in package.Files)
        {
            var size = TaskServerEndpoints.DecodedArtifactBytes(file.ContentBase64);
            if (size > maxFileBytes)
            {
                refused.Add(new ArtifactRefusal(file.Name, StatusCodes.Status413PayloadTooLarge,
                    JsonSerializer.Serialize(ArtifactRequestLimitMiddleware.ProblemBody(maxFileBytes, size))));
                continue;
            }
            var request = new ArtifactIngestRequest(file.ArtifactId, file.Name, file.MediaType, string.Empty,
                file.Sha256, file.IdempotencyKey, package.Fence, package.RunnerId, package.InstanceId, package.LeaseId);
            try
            {
                var content = DecodeArtifact(file.ContentBase64);
                accepted.Add((request, content, RequireArtifactDigest(content, file.Sha256)));
            }
            catch (ArgumentException invalid)
            {
                refused.Add(new ArtifactRefusal(file.Name, StatusCodes.Status400BadRequest, invalid.Message));
            }
        }

        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var fence = new ArtifactFence(
                this, runId, package.Fence, package.RunnerId, package.InstanceId, package.LeaseId);
            foreach (var (request, content, sha) in accepted)
            {
                try
                {
                    await StoreArtifactAsync(
                        connection, transaction, runId, request, content, sha, actorId, fence, ct);
                    stored.Add(request.Name);
                }
                // Both are decided before the file writes a row.
                catch (ArgumentException invalid)
                {
                    refused.Add(new ArtifactRefusal(request.Name, StatusCodes.Status400BadRequest, invalid.Message));
                }
                catch (TaskServerConflictException conflict) when (conflict.Code == "idempotency-conflict")
                {
                    refused.Add(new ArtifactRefusal(request.Name, StatusCodes.Status409Conflict, conflict.Message));
                }
            }
        }, ct);
        return new ArtifactPackageResponse(stored, refused);
    }

    private static byte[] DecodeArtifact(string? contentBase64)
    {
        if (contentBase64 is null) throw new ArgumentException("Artifact content is required.");
        try { return Convert.FromBase64String(contentBase64); }
        catch (FormatException) { throw new ArgumentException("Artifact content is not valid base64."); }
    }

    private static string RequireArtifactDigest(byte[] content, string? expectedSha)
    {
        var actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase)
            ? actual
            : throw new ArgumentException("Artifact SHA-256 does not match the uploaded content.");
    }

    /// <summary>The run lease an artifact write needs, read once per transaction and only for a file that is new.</summary>
    private sealed class ArtifactFence(
        TaskServerStore store, string runId, long fence, string? runnerId, string? instanceId, string? leaseId)
    {
        private bool _held;

        public async Task RequireAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
        {
            if (_held) return;
            var lease = await ReadLeaseAsync(connection, transaction, runId, ct)
                ?? throw new KeyNotFoundException("Run lease was not found.");
            if (lease.Fence != fence)
                throw new TaskServerConflictException("stale-fence", "Artifact fence does not match the run authority.");
            await store.EnsureOutboxLeaseCurrentAsync(
                connection, transaction, lease, runnerId, instanceId, leaseId, ct, allowCompleted: true);
            _held = true;
        }
    }
}
