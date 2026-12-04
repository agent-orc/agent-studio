using System.Text.Json;
using AgentStudio.Shared;

namespace AgentStudio.Pipeline;

/// <param name="FallbackTestedSha">
/// The delivery (result SHA) whose per-task gate passed. Since AGT-3434 the gate
/// tests the delivery merged onto <paramref name="FallbackBaseSha"/>; the
/// candidate fields name that tree. Without a base the gate tested the
/// delivery on its own base.
/// </param>
/// <param name="FallbackBaseSha">Integration tip the per-task candidate was merged onto.</param>
/// <param name="FallbackCandidateSha">Commit the per-task gate tested.</param>
/// <param name="FallbackCandidateTreeSha">Tree of that commit; the publish step compares its merge result with it.</param>
/// <param name="FallbackOwnBase">
/// The merged candidate failed on a tip that is red on its own, so the next
/// gate tests the delivery on its own base.
/// </param>
/// <param name="FallbackGateRunBy">
/// Service instance that charged the per-task gate start now in flight. A
/// later instance that finds it refunds that start (AGT-3647).
/// </param>
public sealed record BatchGateOwnership(
    string ReviewAttemptId, BatchGateSubject Subject,
    string? BatchId = null, string? BatchRunId = null,
    string? FallbackTestedSha = null, string? FallbackEvidencePath = null,
    bool FallbackIntegrated = false, bool FallbackGateActive = false,
    int FallbackGateStarts = 0, string? ContainedInSha = null,
    string? FallbackBaseSha = null, string? FallbackCandidateSha = null,
    string? FallbackCandidateTreeSha = null, bool FallbackOwnBase = false,
    bool CascadeDeferred = false, string? FallbackGateRunBy = null,
    DateTimeOffset? FallbackGateStartedAtUtc = null, string? FallbackGateHost = null);

/// <summary>Card-local admission marker. Its presence makes lane release fail closed.</summary>
public static class BatchGateOwnershipStore
{
    private static readonly AgentStudio.Shared.FileVersionedReadCache<BatchGateOwnership> ReadCache = new();
    private const string Name = "batch-gate-ownership.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static BatchGateOwnership? Read(string taskFolder)
        => ReadCache.Read(Path.Combine(TaskPaths.LogsDir(taskFolder), Name), ReadFile);

    private static BatchGateOwnership? ReadFile(string path)
    {
        if (!TaskIndexWork.Exists(path)) return null;
        AgentStudio.Git.GitProcessTelemetry.RecordFileRead();
        return JsonSerializer.Deserialize<BatchGateOwnership>(TaskIndexWork.ReadBytes(path), Json)
            ?? throw new InvalidDataException("batch-gate-evidence-missing");
    }

    public static void Write(string taskFolder, BatchGateOwnership ownership)
    {
        var folder = TaskPaths.LogsDir(taskFolder);
        Directory.CreateDirectory(folder);
        using var guard = Guard(folder);
        WriteLocked(folder, ownership);
    }

    public static async Task WriteAsync(string taskFolder, BatchGateOwnership ownership,
        CancellationToken ct)
    {
        var folder = TaskPaths.LogsDir(taskFolder);
        Directory.CreateDirectory(folder);
        using var guard = await GuardAsync(folder, ct).ConfigureAwait(false);
        WriteLocked(folder, ownership);
    }

    private static void WriteLocked(string folder, BatchGateOwnership ownership)
    {
        var path = Path.Combine(folder, Name);
        BatchGateDurableWrites.Starting(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, ownership, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        ReadCache.Invalidate(path);
        BatchGateDurableWrites.Completed(path);
    }

    // A marker belongs to one review generation. Superseding that review must
    // not impose its gate on a later per-task delivery.
    public static void ClearIfReviewAttempt(string taskFolder, string reviewAttemptId)
    {
        var folder = TaskPaths.LogsDir(taskFolder);
        if (!Directory.Exists(folder)) return;
        using var guard = Guard(folder);
        var path = Path.Combine(folder, Name);
        if (Read(taskFolder)?.ReviewAttemptId != reviewAttemptId) return;
        BatchGateDurableWrites.Starting(path);
        File.Delete(path);
        ReadCache.Invalidate(path);
        BatchGateDurableWrites.Completed(path);
    }

    private static FileStream Guard(string folder)
        => new(Path.Combine(folder, "batch-gate-ownership.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static async Task<FileStream> GuardAsync(string folder, CancellationToken ct)
    {
        const int retries = 40;
        for (var attempt = 0; attempt < retries; attempt++)
        {
            try
            {
                return Guard(folder);
            }
            catch (IOException)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        return Guard(folder);
    }

    public static BatchGateOwnership RecordContainment(string taskFolder,
        BatchGateOwnership ownership, string containedInSha, TimeProvider time,
        bool fallbackIntegrated = false)
    {
        var name = $"batch-contained-{ownership.ReviewAttemptId}.json";
        var folder = TaskPaths.LogsDir(taskFolder);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        BatchGateDurableWrites.Starting(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new
            {
                ownership.ReviewAttemptId,
                ownership.Subject.TaskKey,
                ownership.Subject.ResultSha,
                ownership.Subject.IntegrationBranch,
                ContainedInSha = containedInSha,
                RecordedAtUtc = time.GetUtcNow(),
            });
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        BatchGateDurableWrites.Completed(path);
        var contained = ownership with
        {
            FallbackEvidencePath = name,
            FallbackIntegrated = fallbackIntegrated,
            ContainedInSha = containedInSha,
        };
        Write(taskFolder, contained);
        return contained;
    }

    /// <summary>
    /// Repairs only the marker observed before the publication fetch. A newer
    /// review may replace it while Git is running, so compare under the same
    /// file lock used by marker writers before recording evidence.
    /// </summary>
    public static BatchGateOwnership? TryRecordContainment(string taskFolder,
        BatchGateOwnership expected, string containedInSha, TimeProvider time)
    {
        var folder = TaskPaths.LogsDir(taskFolder);
        Directory.CreateDirectory(folder);
        using var guard = Guard(folder);
        if (Read(taskFolder) != expected) return null;

        var name = $"batch-contained-{expected.ReviewAttemptId}.json";
        var path = Path.Combine(folder, name);
        BatchGateDurableWrites.Starting(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new
            {
                expected.ReviewAttemptId,
                expected.Subject.TaskKey,
                expected.Subject.ResultSha,
                expected.Subject.IntegrationBranch,
                ContainedInSha = containedInSha,
                RecordedAtUtc = time.GetUtcNow(),
            });
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        BatchGateDurableWrites.Completed(path);
        var contained = expected with
        {
            FallbackEvidencePath = name,
            FallbackIntegrated = true,
            ContainedInSha = containedInSha,
        };
        WriteLocked(folder, contained);
        return contained;
    }

    /// <summary>
    /// The containment record as card integration bookkeeping. A patch
    /// equivalent publication is not an ancestor of the delivery, so the
    /// integration status reads this epoch-bound mapping to the published SHA
    /// that carries the delivery's full tree. The status only counts it while
    /// that SHA stays on the published branch.
    /// </summary>
    public static TaskIntegrationRecord ContainmentMapping(BatchGateOwnership contained,
        DateTimeOffset recordedAt)
        => new()
        {
            Id = $"batch-contained:{contained.ReviewAttemptId}:{contained.ContainedInSha}",
            Classification = IntegrationRecordClasses.CuratedMapping,
            RecordedAtUtc = recordedAt.UtcDateTime,
            IntegrationBranch = contained.Subject.IntegrationBranch,
            SourceSha = contained.Subject.ResultSha,
            IntegrationSha = contained.ContainedInSha,
            DeliveryEpoch = contained.Subject.RunAttempt,
            Evidence = $"Published {contained.ContainedInSha} contains the full tree of result "
                + $"{contained.Subject.ResultSha}; containment record {contained.FallbackEvidencePath}.",
        };

    public static bool IsCurrentGeneration(BatchGateOwnership ownership,
        AttemptAuthorityProjection projection)
        => projection.CurrentRunAttempt?.AttemptId == ownership.Subject.RunAttempt
           && projection.CurrentReviewAttempt?.AttemptId == ownership.ReviewAttemptId
           && projection.CurrentReviewAttempt.Outcome is
               (ReviewTerminalOutcome.Pass or ReviewTerminalOutcome.IntegrationBranchDefect)
           && projection.CurrentRunAttempt.LastFence == ownership.Subject.FencingToken
           && projection.CurrentRunAttempt.AuthorityEpoch == ownership.Subject.DeliveryEpoch
           && string.Equals(projection.CurrentRunAttempt.ResultEnvelope?.ResultSha,
               ownership.Subject.ResultSha, StringComparison.OrdinalIgnoreCase)
           && projection.CurrentRunAttempt.ResultEnvelope?.ImmutableRemoteRef
               == ownership.Subject.ResultRef;

    public static string? ReleaseFailure(BatchGateOwnership ownership,
        AttemptAuthorityProjection projection, BatchGateStore store,
        string taskFolder)
    {
        if (projection.CurrentReviewAttempt is { } currentReview
            && currentReview.AttemptId != ownership.ReviewAttemptId)
            return null;
        var current = ownership.Subject with
        {
            CurrentGeneration = IsCurrentGeneration(ownership, projection),
        };
        // AGT-3103: a member the integration branch already contained left
        // the queue without a gate; its evidence is the containment record.
        if (ownership.ContainedInSha is not null)
            return ownership.FallbackIntegrated && current.CurrentGeneration
                && ownership.FallbackEvidencePath is { } containment
                && Path.GetFileName(containment) == containment
                && File.Exists(Path.Combine(TaskPaths.LogsDir(taskFolder), containment))
                ? null : "batch-gate-evidence-missing";
        if (ownership.FallbackTestedSha is not null)
            return ownership.FallbackIntegrated && current.CurrentGeneration
                && string.Equals(ownership.FallbackTestedSha,
                    current.ResultSha, StringComparison.OrdinalIgnoreCase)
                && ownership.FallbackEvidencePath is { } path
                && Path.GetFileName(path) == path
                && File.Exists(Path.Combine(TaskPaths.LogsDir(taskFolder), path))
                ? null : "batch-gate-evidence-missing";
        if (ownership.BatchId is null || ownership.BatchRunId is null)
            return "batch-gate-evidence-missing";
        return store.CheckRelease(current,
            ownership.BatchId, ownership.BatchRunId).FailureCode;
    }

}
