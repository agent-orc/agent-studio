using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;
using ArtifactIngestRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;

namespace AgentRunner;

/// <summary>The fenced run a result file belongs to.</summary>
internal sealed record ResultFileOwner(
    string TaskKey, string RunnerId, string LeaseId, long Fence, string? AttemptId, long? AuthorityEpoch);

internal sealed record ResultFileTransferOutcome(int Uploaded, int AlreadyStored, IReadOnlyList<ArtifactTransferIssue> Issues);

/// <summary>
/// Sends the result files of one run attempt. The live run and the recovery
/// after a restart share it (AGT-5484). Files travel in packages; a package the
/// server cannot take as a whole is sent again file by file, so every file ends
/// with its own acknowledgement or its own issue.
/// </summary>
internal sealed class ResultFileTransfer(TaskServerClient client, Action<string> log)
{
    private const int PackageAttempts = 3;

    public async Task<ResultFileTransferOutcome> SendAsync(
        ResultFileOwner owner,
        IReadOnlyList<ArtifactTransferCandidate> files,
        ArtifactTransferLimitsResponse limits,
        ArtifactAcknowledgementJournal acknowledged,
        int fileAttempts,
        CancellationToken ct)
    {
        var missing = files.Where(file => !acknowledged.Contains(file)).ToList();
        var alreadyStored = files.Count - missing.Count;
        if (alreadyStored > 0)
            log($"artifact-transfer resumed task={owner.TaskKey} alreadyStored={alreadyStored} remaining={missing.Count}");
        var issues = new List<ArtifactTransferIssue>();
        var stored = alreadyStored;

        foreach (var package in ArtifactPackagePlanner.Plan(missing, limits, client.LargestPackagedFileBytes))
        {
            var pending = new List<(ArtifactTransferCandidate File, RunnerArtifactUpload Upload)>();
            foreach (var file in package)
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(file.FullPath, ct);
                    var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    if (bytes.LongLength == file.SizeBytes
                        && string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        pending.Add((file, new RunnerArtifactUpload(
                            file.RelativePath, Convert.ToBase64String(bytes), sha)));
                    else
                        Fail(new ArtifactTransferIssue(file.RelativePath, bytes.LongLength,
                            "changed after artifact manifest preparation; skipped to preserve manifest integrity",
                            ArtifactTransferOutcomes.TransferFailed));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Fail(FileIssue(file, ex));
                }
            }

            if (pending.Count > 1)
            {
                try
                {
                    var refused = await SendPackageAsync(pending);
                    foreach (var refusal in refused)
                        Fail(FileIssue(pending.First(item => item.File.RelativePath == refusal.Path).File,
                            new TaskServerException(refusal.StatusCode, refusal.Reason)));
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"artifact-package fallback=single-files task={owner.TaskKey} files={pending.Count} reason={OneLine(ex.Message)}");
                }
            }
            foreach (var item in pending)
            {
                try
                {
                    RemoteTaskRunner.ValidateArtifactAcknowledgement(owner.TaskKey, [item.Upload],
                        await UploadAsync([item], fileAttempts, retryTimeouts: false));
                    Acknowledge([item.File]);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Fail(FileIssue(item.File, ex));
                }
            }
        }
        return new ResultFileTransferOutcome(stored - alreadyStored, alreadyStored, issues);

        async Task<IReadOnlyList<ArtifactRefusal>> SendPackageAsync(
            IReadOnlyList<(ArtifactTransferCandidate File, RunnerArtifactUpload Upload)> items)
        {
            var response = await UploadAsync(items, PackageAttempts, retryTimeouts: true);
            var refused = response?.Refused ?? [];
            var refusedPaths = refused.Select(refusal => refusal.Path).ToHashSet(StringComparer.Ordinal);
            var taken = items.Where(item => !refusedPaths.Contains(item.Upload.Path)).ToList();
            RemoteTaskRunner.ValidateArtifactAcknowledgement(
                owner.TaskKey, taken.Select(item => item.Upload).ToList(), response);
            if (taken.Count + refused.Count != items.Count)
                throw new InvalidDataException($"Task Server refused a file outside the package for '{owner.TaskKey}'.");
            Acknowledge(taken.Select(item => item.File).ToList());
            return refused;
        }

        async Task<ArtifactIngestResponse?> UploadAsync(
            IReadOnlyList<(ArtifactTransferCandidate File, RunnerArtifactUpload Upload)> items,
            int attempts, bool retryTimeouts)
        {
            var request = new ArtifactIngestRequest(
                owner.TaskKey,
                items.Select(item => item.Upload).ToList(),
                RunnerId: owner.RunnerId,
                LeaseId: owner.LeaseId,
                FencingToken: owner.Fence,
                AttemptId: owner.AttemptId,
                Fence: owner.Fence,
                AuthorityEpoch: owner.AuthorityEpoch,
                IdempotencyKey: IdempotencyKey(owner.AttemptId, items.Select(item => item.Upload).ToList()),
                Progress: new ArtifactUploadProgress(stored, files.Count));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await client.UploadArtifactsAsync(request, ct);
                }
                catch (Exception ex) when (IsRetryable(ex)
                    || (retryTimeouts && ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    if (attempt >= attempts)
                    {
                        if (attempts == 1) throw;
                        throw new ArtifactUploadFailedException(attempt, ex);
                    }
                    log($"artifact upload retry task={owner.TaskKey} files={items.Count} attempt={attempt + 1}/{attempts} reason={OneLine(ex.Message)}");
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
                }
            }
        }

        void Acknowledge(IReadOnlyList<ArtifactTransferCandidate> taken)
        {
            stored += taken.Count;
            try
            {
                acknowledged.Record(taken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The server has the files. Without the record a restart sends them once more.
                log($"artifact acknowledgement was not recorded task={owner.TaskKey} files={taken.Count} reason={OneLine(ex.Message)}");
            }
        }

        void Fail(ArtifactTransferIssue issue)
        {
            issues.Add(issue);
            log($"artifact-transfer outcome={issue.Outcome} task={owner.TaskKey} {RemoteTaskRunner.ArtifactFact(issue)}");
        }
    }

    /// <summary>One file keeps the key it always had; a package key covers every path and content.</summary>
    internal static string IdempotencyKey(string? attemptId, IReadOnlyList<RunnerArtifactUpload> uploads)
        => uploads is [var single]
            ? $"artifact:{attemptId}:{single.Path}:{WireDigest.Hash(single.ContentBase64)}"
            : $"artifact-package:{attemptId}:{WireDigest.Hash(string.Join('\n',
                uploads.Select(upload => $"{upload.Path}:{upload.Sha256}").Order(StringComparer.Ordinal)))}";

    private static ArtifactTransferIssue FileIssue(ArtifactTransferCandidate file, Exception fault) => fault switch
    {
        TaskServerException refused when ArtifactTransferPolicy.IsCapacityRejection(refused)
            => new ArtifactTransferIssue(file.RelativePath, file.SizeBytes,
                refused.StatusCode == 413
                    ? OneLine(refused.Message)
                    : "was refused because artifact storage is full (HTTP 507)"),
        ArtifactUploadFailedException exhausted
            => new ArtifactTransferIssue(file.RelativePath, file.SizeBytes,
                $"upload failed after {exhausted.Attempts} attempt(s) ({OneLine(exhausted.InnerException!.Message)})",
                ArtifactTransferOutcomes.TransferFailed, exhausted.Attempts),
        _ => new ArtifactTransferIssue(file.RelativePath, file.SizeBytes,
            $"upload failed ({OneLine(fault.Message)})", ArtifactTransferOutcomes.TransferFailed, Attempts: 1),
    };

    private static bool IsRetryable(Exception exception)
        => exception is HttpRequestException or TimeoutException
           || exception is TaskServerException { StatusCode: 408 or 429 or >= 500 };

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private sealed class ArtifactUploadFailedException(int attempts, Exception innerException)
        : Exception("Artifact upload retry budget was exhausted.", innerException)
    {
        public int Attempts { get; } = attempts;
    }
}
