using AgentStudio.CliHosting.RuntimeAssets;

namespace AgentStudio.Integration;

/// <summary>
/// A held publication as the pipeline log records it, without the age that
/// depends on the time of the read. <c>Line</c> is the first detail line.
/// </summary>
internal sealed record RuntimePublicationBlockerFacts(
    DateTime Since, string Status, string? Line, DateTime? CompletedAt);

public sealed partial class MergeIntoDevelopRunner
{
    internal const string RuntimeCompatibilityBlockerType = "runtime-compatibility";

    private MergeIntoIntegrationResult WaitForRuntimeCatalog(string repoRoot,
        IReadOnlyDictionary<string, string> anchors, RemoteDeliveryIntegrationRequest request,
        string status, string? detail)
    {
        var rollback = RollBackSupersededPublication(repoRoot, anchors, out var clean,
            preservePublishedCommits: true, refusal: $"Publication refused ({status}). {detail}");
        // Without a handoff, restore the local ref before the wait write can fail.
        return clean ? RecordRuntimeCatalogWait(request, status, detail) : rollback;
    }

    private MergeIntoIntegrationResult RecordRuntimeCatalogWait(RemoteDeliveryIntegrationRequest request,
        string status, string? detail)
    {
        var record = _pipelineLog.Read(request.JobFolderPath)
            ?? _pipelineLog.EnsureRun(request.JobFolderPath, PipelineCatalogue.Standard, request.Project, request.JobId);
        using var attempt = _pipelineLog.EnterAttempt(request.JobFolderPath, record.Attempt);
        var now = _gateTime.GetUtcNow().UtcDateTime;
        var prior = ReadRuntimeCatalogWait(record, request.ReviewedResultSha);
        if (prior?.Verdict == RuntimeAssetPublicationPolicy.CatalogTimedOut)
            return CatalogTimeout(prior.Reason);
        var reason = $"Waiting for the runtime catalog ({status}). {detail}".TrimEnd();
        var wait = new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Pending,
            Verdict = RuntimeAssetPublicationPolicy.CatalogWaiting,
            Reason = reason,
            VerdictSummary = detail,
            RuntimeCompatibilityStatus = status,
            StartedAt = prior?.StartedAt ?? now,
            CompletedAt = now,
            Attempt = record.Attempt,
            ReviewedResultSha = request.ReviewedResultSha,
        };
        if (IsCatalogWaitExpired(wait))
            return ExpireCatalogWait(request, wait, detail ?? status);
        WriteRuntimeCatalogStep(request, wait);
        return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting, error: reason);
    }

    internal bool ShouldDeferMissingCatalogPush(PipelineStepExecution? push, PipelineStepExecution merge,
        DateTime nowUtc)
        => push is { Verdict: RuntimeAssetPublicationPolicy.EvidenceUnavailable, CompletedAt: { } failedAt }
            && merge.CompletedAt <= failedAt
            && nowUtc < failedAt + MonolithTransitionAdapter.MissingRuntimeCatalogRetryDelay(
                push.MissingRuntimeCatalogAttempts ?? 1)
            && !_git.RuntimeCatalogFileExists();

    /// <summary>
    /// Whether the blocker of <paramref name="record"/> depends on the result SHA of the
    /// card's review subject.
    /// </summary>
    internal static bool NamesRuntimeCatalogWait(PipelineExecutionRecord record)
        => record.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId)
            ?.Verdict == RuntimeAssetPublicationPolicy.CatalogWaiting;

    /// <summary>
    /// The held publication <paramref name="record"/> names, or null. The result SHA counts
    /// only while <see cref="NamesRuntimeCatalogWait"/> holds.
    /// </summary>
    internal static RuntimePublicationBlockerFacts? ReadRuntimePublicationBlockerFacts(
        PipelineExecutionRecord record, string? resultSha)
    {
        var push = record.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        if (push?.StartedAt is not { } since) return null;

        string? status;
        if (NamesRuntimeCatalogWait(record))
        {
            if (ReadRuntimeCatalogWait(record, resultSha) is null) return null;
            status = push.RuntimeCompatibilityStatus
                ?? (push.Reason?.StartsWith(
                    $"Waiting for the runtime catalog ({RuntimeAssetPublicationPolicy.EvidenceChanged}).", StringComparison.Ordinal) == true
                    ? RuntimeAssetPublicationPolicy.EvidenceChanged : RuntimeAssetPublicationPolicy.EvidenceUnavailable);
        }
        else
        {
            var merge = record.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
            if (push.Status != PipelineStepStatus.Failed || merge?.StartedAt > push.CompletedAt) return null;
            status = push.Verdict;
        }

        if (!IsRuntimePublicationBlocker(status) || status is null) return null;
        var detail = push.VerdictSummary ?? push.Reason;
        foreach (var prefix in new[] { $"Waiting for the runtime catalog ({status}). ", $"Publication failed ({status}); " })
        {
            if (detail?.StartsWith(prefix, StringComparison.Ordinal) == true)
                detail = detail[prefix.Length..];
        }
        var line = detail?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return new RuntimePublicationBlockerFacts(since, status, line, push.CompletedAt);
    }

    internal static ParkedBlockerStatus BuildRuntimePublicationBlocker(
        RuntimePublicationBlockerFacts facts, string lane, DateTime nowUtc)
        => new(
            RuntimeCompatibilityBlockerType, "runtime-compatibility-evidence",
            "The deployed readers must resolve in the runtime catalog and accept the delivery.",
            facts.Since, (long)Math.Max(0, (nowUtc - facts.Since).TotalSeconds),
            facts.Line is null ? facts.Status : $"{facts.Status}: {facts.Line}", ParkedBlockerStatuses.Blocked,
            facts.CompletedAt, facts.Line ?? "Runtime compatibility verification held publication.")
        {
            Lane = lane,
            Cause = "integration-publication-held",
            CauseDetail = facts.Status,
        };

    private static bool IsRuntimePublicationBlocker(string? status)
        => status is RuntimeAssetPublicationPolicy.EvidenceUnavailable or RuntimeAssetPublicationPolicy.EvidenceChanged
            or RuntimeAssetPublicationResult.IncompatibleStatus;

    private void RefreshRuntimePublicationBlocker(string folder)
        => _taskScanner?.InvalidateCache(changedPath: Path.Combine(folder, PipelineExecutionLog.FileName));

    internal async Task<MergeIntoIntegrationResult?> CheckRuntimeCatalogWaitAsync(
        RemoteDeliveryIntegrationRequest request, bool operatorRetry)
    {
        if (ReadRuntimeCatalogWait(_pipelineLog.Read(request.JobFolderPath), request.ReviewedResultSha) is not { } wait)
            return null;
        if (wait.Verdict == RuntimeAssetPublicationPolicy.CatalogTimedOut && !operatorRetry)
            return CatalogTimeout(wait.Reason);
        var refusal = await _git.ReadRuntimeCatalogRefusalAsync(CancellationToken.None).ConfigureAwait(false);
        if (refusal is null) return null;
        if (wait.Verdict == RuntimeAssetPublicationPolicy.CatalogTimedOut)
            return CatalogTimeout(wait.Reason);
        if (!IsCatalogWaitExpired(wait))
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting,
                error: $"Waiting for the runtime catalog. {refusal}");

        return ExpireCatalogWait(request, wait, refusal);
    }

    private bool IsCatalogWaitExpired(PipelineStepExecution wait)
        => MonolithTransitionAdapter.RuntimeCatalogWaitExpired(
            new DateTimeOffset(wait.StartedAt!.Value, TimeSpan.Zero), _gateTime.GetUtcNow());

    private MergeIntoIntegrationResult ExpireCatalogWait(RemoteDeliveryIntegrationRequest request,
        PipelineStepExecution wait, string refusal)
    {
        var reason = $"The runtime catalog did not resolve within six hours. {refusal} "
            + "Restore compatibility evidence for the running versions, then use Retry integration.";
        WriteRuntimeCatalogStep(request, wait with
        {
            Status = PipelineStepStatus.Failed,
            Verdict = RuntimeAssetPublicationPolicy.CatalogTimedOut,
            CompletedAt = _gateTime.GetUtcNow().UtcDateTime,
            Reason = reason,
        });
        return CatalogTimeout(reason);
    }

    private static MergeIntoIntegrationResult CatalogTimeout(string? reason)
        => MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut, error: reason);

    private void WriteRuntimeCatalogStep(RemoteDeliveryIntegrationRequest request, PipelineStepExecution step)
    {
        _pipelineLog.RecordStep(request.JobFolderPath, step);
        if (ReadRuntimeCatalogWait(_pipelineLog.Read(request.JobFolderPath), request.ReviewedResultSha)
            is not { } saved || saved.Verdict != step.Verdict || saved.Reason != step.Reason)
            throw new IOException("The runtime catalog wait could not be recorded.");
        RefreshRuntimePublicationBlocker(request.JobFolderPath);
        RequestIntegrationProjectionRefresh(request.Project, "runtime-catalog-wait");
    }

    internal static PipelineStepExecution? ReadRuntimeCatalogWait(PipelineExecutionRecord? record, string? sha)
    {
        if (!ReviewSubjectStore.IsValidResultSha(sha)) return null;
        var push = record?.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        var merge = record?.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        return push is { StartedAt: not null, Verdict: RuntimeAssetPublicationPolicy.CatalogWaiting
                    or RuntimeAssetPublicationPolicy.CatalogTimedOut }
            && string.Equals(push.ReviewedResultSha, sha, StringComparison.OrdinalIgnoreCase)
            && (merge?.Status != PipelineStepStatus.Failed
                || merge.FailureCode == AcceptedIntegrationFailureCodes.GateInterrupted
                || merge.CompletedAt <= (push.CompletedAt ?? push.StartedAt))
            ? push : null;
    }
}
