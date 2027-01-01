using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using ReviewFindingClaim = AgentStudio.TaskServer.Contracts.ReviewFindingClaim;
using ReviewGradingPolicy = AgentStudio.TaskServer.Contracts.ReviewGradingPolicy;

namespace AgentStudio.Operator;

internal sealed record DeskGapTarget(string Key, string Title, string Lane, OperatorEvidenceLink Link);
internal sealed record DeskGapFinding(string Id, string Aspect, string Status, string Finding, string RunAttemptId,
    string ReviewAttemptId, string Result, OperatorEvidenceLink? Report, bool RequiresOverride,
    DeskGapTarget? Target, bool TargetFixed, ReviewGapObligation? Saved);
internal sealed record DeskGapTransfer(IReadOnlyList<DeskGapFinding> Findings, IReadOnlyList<DeskGapTarget> Targets);
internal sealed record DeskGapRequest(string? FindingId, string? TargetKey, string? TargetLane, string? Title,
    string? Work, string? Criterion);
internal sealed record DeskGapReceipt(string FindingId, string TargetKey, OperatorEvidenceLink Link, bool Created);

internal sealed class DecisionDeskGapTransfer(TaskScannerService scanner, TaskMutationService mutations,
    LaneMutexRegistry lanes, TimeProvider clock)
{
    internal const string EvidencePrefix = "desk-gap:";
    private const string CreationSource = "decision-desk-gap";
    private const string Preparation = TaskStates.Preparation;

    internal DeskGapTransfer? Describe(TaskInfo source, ProjectRecord project, ReviewAttempt? review,
        CompletionContentFacts? content, string? resultSha, OperatorEvidenceLink? report,
        IReadOnlyList<ReviewEvidenceEntry> evidence, Func<string, string> taskUrl, bool canOverride, int targetLimit,
        out int targetTotal)
    {
        targetTotal = 0;
        if (review is null || content is null || content.Settlement is not null || content.MissingReport is not null
            || content.ContentStatus is null || content.RunAttemptId is not { Length: > 0 } run
            || string.IsNullOrWhiteSpace(review.AttemptId) || report is null
            || !SameBrief(content.CurrentBriefVersion, content.DeliveryBriefVersion)
            || !SameBrief(content.CurrentBriefVersion, content.ReviewBriefVersion)) return null;
        if (review.SubjectSha is { Length: > 0 } reviewedSha && resultSha is not null
            && !string.Equals(reviewedSha, resultSha, StringComparison.OrdinalIgnoreCase)) return null;

        var result = resultSha ?? review.SubjectSha;
        if (result is null && TaskModes.Normalize(source.Mode) == TaskModes.Research)
        {
            result = DecisionDeskBrief.ReadOptional(() =>
            {
                using var file = File.OpenRead(ReportDeliverable.ResearchReportFile(source.FolderPath));
                return ReportDeliverable.ResearchReportPath + " · SHA-256 " + Convert.ToHexStringLower(SHA256.HashData(file));
            });
        }
        if (result is null) return null;

        var transfers = evidence.Where(row => row.GapObligation is not null).ToDictionary(row => row.Id);
        var settlement = review.Plane == ReviewPlane.Remote
            ? RemoteReviewSettlementJournal.Read(source.FolderPath, review.AttemptId).Entry : null;
        var settlementKey = ReviewRoundBudgetStore.Read(source.FolderPath).Rounds
            .FirstOrDefault(round => round.AttemptId == review.AttemptId)?.FollowUpTaskKey;
        var settledCard = settlementKey is not null && review.Plane == ReviewPlane.Local
            ? scanner.FindJob(settlementKey, project.StorageLocation) : null;
        var settledPrompt = settledCard is null ? null : DecisionDeskBrief.ReadOptional(() =>
            BoundedFileRead.ReadAllTextOrNull(Path.Combine(settledCard.FolderPath, "prompt.md"), BoundedFileRead.EvidenceTextBytes));
        var findings = new List<DeskGapFinding>();
        foreach (var verdict in review.Aspects)
        {
            var contentFinding = verdict.Aspect is "requirement-fit" or "concept-fit";
            var exact = settlement?.Report.Verdicts.LastOrDefault(row => row.Aspect == verdict.Aspect && row.Summary == verdict.Summary);
            var original = settlement?.ReviewBudgetOriginalVerdicts?.LastOrDefault(row =>
                row.Aspect == verdict.Aspect && row.Summary == verdict.Summary && row.Missing == exact?.Missing);
            var status = original?.Status ?? verdict.Status;
            var findingReport = review.Plane == ReviewPlane.Local
                ? DecisionDeskDelivery.ReportLink($"aspect-{verdict.Aspect}.json", taskUrl) : report;
            var requiresOverride = contentFinding || !string.Equals(content.ContentStatus, "pass", StringComparison.OrdinalIgnoreCase);
            if (requiresOverride && (!canOverride || !contentFinding)
                || string.IsNullOrWhiteSpace(verdict.Summary)
                || !(ReviewGradingPolicy.IsConcernToken(status) || ReviewGradingPolicy.IsConcernToken(verdict.Status)
                    || contentFinding && ReviewGradingPolicy.IsBlockingToken(status))
                || review.Aspects.Any(other => other.Aspect != verdict.Aspect && ReviewGradingPolicy.IsBlockingToken(other.Status)))
                continue;

            var missing = exact?.Missing ?? (contentFinding ? content.Missing : null);
            var summary = string.IsNullOrWhiteSpace(missing) ? verdict.Summary : verdict.Summary + "\n" + missing;
            var claims = exact?.FindingClaims;
            var texts = claims is { Count: > 0 }
                ? claims.Select(ClaimText)
                : [summary];
            foreach (var finding in texts)
            {
                var id = EvidencePrefix + Digest(new { project.Id, Source = OperatorDecisionFacts.CardKey(source),
                    Run = run, Review = review.AttemptId, Result = result, verdict.Aspect, Status = status, Finding = finding });
                transfers.TryGetValue(id, out var saved);
                // The round link alone does not establish that it covered a
                // newly named finding. Match the frozen verdict and its text.
                var covered = original is not null && !string.Equals(original.Status, "pass", StringComparison.OrdinalIgnoreCase)
                    && (claims is not { Count: > 0 } || original.FindingClaims?.Any(claim => ClaimText(claim) == finding) == true)
                    || settledPrompt?.Split('\n').Any(line =>
                        line.TrimEnd() == $"## {verdict.Aspect}: {verdict.Summary}") == true;
                var settledTarget = covered ? settlementKey : null;
                var fixedId = saved?.FollowupJobId ?? saved?.GapObligation?.TargetId ?? settledTarget;
                var target = fixedId is null ? null : ResolveTarget(source, project, fixedId, allowSettled: true);
                findings.Add(new(id, verdict.Aspect, status, finding, run, review.AttemptId, result, findingReport,
                    requiresOverride, target, fixedId is not null && (target is not null || fixedId != CreatedId(id)),
                    saved?.GapObligation));
            }
        }

        if (findings.Count == 0) return null;
        var targets = scanner.ScanAllAutomationJobs()
            .Where(task => CanTarget(source, task) && Queued(task.State))
            .OrderBy(task => task.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        targetTotal = targets.Length;
        return new(findings.DistinctBy(finding => finding.Id).ToArray(),
            targets.Take(targetLimit).Select(task => Target(project, task)).ToArray());
    }

    internal IResult? Validate(TaskInfo source, ProjectRecord project, DeskGapFinding finding, DeskGapRequest request,
        string reason)
    {
        if (finding.TargetFixed && (finding.Target?.Key is not { } fixedKey
                || !string.Equals(request.TargetKey, fixedKey, StringComparison.OrdinalIgnoreCase)))
            return Conflict("Use the follow-up already linked to this finding.");
        if (request.TargetKey is { } key)
        {
            var target = ResolveTarget(source, project, key, finding.TargetFixed);
            if (target is null || target.Lane != request.TargetLane || target.Title != request.Title)
                return Conflict("The selected follow-up is unavailable or changed. Review the destination again.");
        }
        else if (request.TargetLane != Preparation || string.IsNullOrWhiteSpace(request.Title))
            return Conflict("Choose a title for the follow-up in Preparation.");

        if (finding.Saved is { } saved && (saved.Work != Redact(request.Work!) || saved.Criterion != Redact(request.Criterion!)
            || saved.Reason != Redact(reason) || request.TargetKey is null && saved.TargetTitle != Redact(request.Title!)))
            return Conflict("Use the work, criterion and reason saved with this transfer.");
        return null;
    }

    internal IResult? Link(TaskInfo source, ProjectRecord project, DeskGapFinding finding, DeskGapRequest request,
        string reason, Action<DeskGapReceipt> linked, string? decisionId = null)
    {
        using var lane = lanes.TryAcquireStrict(source.WatchPath);
        if (lane is null || !Directory.Exists(source.FolderPath)) return Conflict("The source card is moving. Retry the decision.");

        // The receipt gate serializes DD-03 in this process. This lease also
        // fences transfer writers sharing the source folder during a handover.
        using var transfer = new FileStream(Path.Combine(source.FolderPath, ".review-gap-transfer.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var prior = Read(source, finding.Id);
        var selected = request.TargetKey ?? CreatedId(finding.Id);
        var target = ResolveTarget(source, project, selected, finding.TargetFixed);
        var targetId = target?.Key ?? selected;
        if (prior?.GapObligation is { } saved)
        {
            // Recover a card written before publishing its scanner entry.
            target = ResolveTarget(source, project, saved.TargetId, allowSettled: true, recover: true);
            if ((!string.Equals(saved.TargetId, targetId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(target?.Key, targetId, StringComparison.OrdinalIgnoreCase))
                || request.TargetKey is not null && (target?.Lane != request.TargetLane || target.Title != request.Title)
                || saved.Work != Redact(request.Work!) || saved.Criterion != Redact(request.Criterion!)
                || saved.Reason != Redact(reason))
                return Conflict("A different confirmation already reserved this finding.");
            targetId = saved.TargetId;
        }
        else if (request.TargetKey is not null && (target is null || target.Lane != request.TargetLane || target.Title != request.Title))
            return Conflict("The selected follow-up is unavailable or changed. Review the destination again.");

        var obligation = prior?.GapObligation ?? new(targetId, target?.Title ?? Redact(request.Title!),
            Redact(request.Work!), Redact(request.Criterion!), Redact(reason));
        var sourceKey = OperatorDecisionFacts.CardKey(source);
        var entry = prior ?? new ReviewEvidenceEntry
        {
            Id = finding.Id, Source = ReviewEvidenceSources.HumanNote, Severity = ReviewEvidenceSeverities.Warn,
            Title = $"Open review gap · {finding.Aspect}", CreatedAt = clock.GetUtcNow().UtcDateTime,
            Body = Body(sourceKey, finding, obligation),
            GapObligation = obligation,
        };
        if (prior is null) ReviewEvidenceLog.Append(source.FolderPath, entry, durable: true);
        if (target is null && entry.FollowupJobId is null && obligation.TargetId == CreatedId(finding.Id))
        {
            var brief = Brief(sourceKey, finding, obligation);
            var createdId = mutations.CreateReviewGapFollowUp(brief.Apply(TaskReviewEvidenceEndpoints.FollowupRequest(source,
                obligation.TargetTitle, brief.Prompt, Preparation) with
                {
                    Id = obligation.TargetId, CreationSource = CreationSource, TriggeredBy = decisionId,
                }));
            if (createdId is not null)
                target = ResolveTarget(source, project, createdId, allowSettled: true, recover: true);
        }
        if (target is null)
            return Conflict("The follow-up could not be found or created. The parent remains in Human Review.");

        var destination = scanner.FindJob(target.Key, project.StorageLocation) ?? FindUnpublished(target.Key, project);
        if (destination is null || !Directory.Exists(destination.FolderPath))
            return Conflict("The follow-up moved while linking. Retry the decision.");
        var reciprocal = Read(destination, entry.Id);
        if (reciprocal is null)
            ReviewEvidenceLog.Append(destination.FolderPath, entry with
            {
                FollowupJobId = null, SourceTaskKey = sourceKey, GapObligation = null,
            }, durable: true);
        else if (reciprocal.SourceTaskKey != sourceKey || reciprocal.Body != entry.Body)
            return Conflict("The follow-up already has a conflicting link for this finding.");

        if (entry.FollowupJobId != target.Key)
            ReviewEvidenceLog.Append(source.FolderPath, entry with { FollowupJobId = target.Key }, durable: true);
        linked(new(finding.Id, target.Key, target.Link, obligation.TargetId == CreatedId(finding.Id)));
        return null;
    }

    internal DeskGapReceipt? Recover(TaskInfo source, ProjectRecord project, string id)
    {
        var entry = Read(source, id);
        if (entry?.FollowupJobId is not { } key || ResolveTarget(source, project, key, allowSettled: true) is not { } target)
            return null;
        return new(id, target.Key, target.Link, entry.GapObligation?.TargetId == CreatedId(id));
    }

    internal static bool Valid(DeskGapRequest? request) => request is
    {
        FindingId.Length: > 0 and <= 128,
        Work.Length: > 0 and <= 4000,
        Criterion.Length: > 0 and <= 4000,
    } && !string.IsNullOrWhiteSpace(request.Work) && !string.IsNullOrWhiteSpace(request.Criterion)
      && request.TargetKey is null or { Length: > 0 and <= 128 }
      && request.Title is { Length: > 0 and <= 200 };

    private DeskGapTarget? ResolveTarget(TaskInfo source, ProjectRecord project, string id, bool allowSettled, bool recover = false)
    {
        var task = scanner.FindJob(id, project.StorageLocation) ?? (recover ? FindUnpublished(id, project) : null);
        return task is not null && CanTarget(source, task) && (allowSettled || Queued(task.State))
            && (!id.StartsWith("review-gap-", StringComparison.Ordinal) || task.CreationSource == CreationSource && task.Id == id)
            ? Target(project, task) : null;
    }

    private TaskInfo? FindUnpublished(string id, ProjectRecord project)
        => TaskScannerService.FindMatches(scanner.ScanWatchPathRaw(project.StorageLocation), id, project.StorageLocation).SingleOrDefault();

    private static bool CanTarget(TaskInfo source, TaskInfo task)
        => !task.Fixture && !TaskKinds.IsDecision(task.Kind) && task.Id != source.Id
            && WatchPathComparison.PathsEqual(task.WatchPath, source.WatchPath)
            && !string.IsNullOrWhiteSpace(task.Key ?? task.TaskKey);

    private static bool Queued(string lane) => lane is TaskStates.Backlog or TaskStates.Preparation or TaskStates.Ready;

    private static DeskGapTarget Target(ProjectRecord project, TaskInfo task)
    {
        var key = OperatorDecisionFacts.CardKey(task);
        return new(key, task.Title, task.State, new(key,
            $"/api/tasks/{Uri.EscapeDataString(key)}?project={Uri.EscapeDataString(project.Id)}"));
    }

    private static ReviewEvidenceEntry? Read(TaskInfo task, string id)
        => ReviewEvidenceLog.ReadLatestPerId(task.FolderPath, requireReadable: true).FirstOrDefault(row => row.Id == id);

    private static string ClaimText(ReviewFindingClaim claim)
        => $"{claim.Subject} · {claim.Contract}\n{claim.Violation}\n{claim.Evidence}";

    private static bool SameBrief(string? a, string? b) => !string.IsNullOrWhiteSpace(a)
        && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Digest(object value) => ControlPlaneAuditLog.Sha256Hex(JsonSerializer.Serialize(value));
    private static string CreatedId(string id) => "review-gap-" + id[EvidencePrefix.Length..];
    private static string Redact(string value) => OperatorCoordinationStore.Redact(value.Trim());
    private static IResult Conflict(string message) => Results.Conflict(new { error = "gap-transfer-held", message });

    // The follow-up card carries the evidence body in the card-writing guide form.
    private static CardBrief Brief(string sourceKey, DeskGapFinding finding, ReviewGapObligation obligation) => new(
        Summary: $"The review of {sourceKey} left an open gap in {finding.Aspect}, and the operator accepted the source delivery with it. "
            + $"This card carries the remaining work: {obligation.Work}",
        Goal: $"Close the open review gap in {finding.Aspect} that the review of {sourceKey} found.",
        Why: $"""
            ### Review finding

            {finding.Finding}

            Source {sourceKey}, run {finding.RunAttemptId}, review {finding.ReviewAttemptId}.
            Result {finding.Result}

            ### Reason for accepting the source delivery

            {obligation.Reason}
            """,
        Do: obligation.Work,
        NotInThisCard: $"Rework of the accepted delivery of {sourceKey}; it stays accepted.",
        Acceptance: obligation.Criterion);

    private static string Body(string sourceKey, DeskGapFinding finding, ReviewGapObligation obligation) =>
        $"""
        ## Review finding

        {finding.Finding}

        Source {sourceKey}, run {finding.RunAttemptId}, review {finding.ReviewAttemptId}.
        Result {finding.Result}

        ## Remaining work

        {obligation.Work}

        ## Acceptance criterion

        {obligation.Criterion}

        ## Reason for accepting the source delivery

        {obligation.Reason}
        """;
}
