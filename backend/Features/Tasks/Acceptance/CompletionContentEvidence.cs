using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.OrchestrationDecisions;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>Reads the settled review that belongs to the current delivery.</summary>
public static class CompletionContentEvidence
{
    public const string LocalContextFile = "content-review-context.json";
    public const string LocalRunBriefFile = "local-run-brief-version";
    public const string LocalAdmissionFile = "local-content-admission.json";
    private static readonly JsonSerializerOptions AdmissionJson = new(JsonSerializerDefaults.Web);

    public sealed record AdmissionReceipt(string ReviewAttemptId, string ResultSha, string? BriefVersion,
        string ReportSha256, IReadOnlyList<ReviewContentAdmission> Dispositions, string? FollowUpReceiptRunId = null);

    private sealed record LocalAdmissionReceipt(string ReviewAttemptId, string ResultSha, string DeliveryId,
        string? BriefVersion, IReadOnlyDictionary<string, string> EvidenceHashes,
        IReadOnlyList<ReviewContentAdmission> Dispositions);

    public sealed record LocalReviewEvidence(string DeliveryId, string ContextJson, IReadOnlyDictionary<string, string> Findings);

    /// <summary>Captures the evidence used by this review before later post-steps can replace it.</summary>
    public static LocalReviewEvidence? CaptureLocalReviewEvidence(string folder,
        IReadOnlyList<AspectVerdict> verdicts, IReadOnlyList<AspectVerdict>? carriedVerdicts = null)
    {
        try
        {
            var delivery = ReadLocalDelivery(folder);
            if (delivery is null) return null;
            var context = File.ReadAllText(Path.Combine(folder, LocalContextFile));
            var findings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (verdict, carried) in verdicts.Select(item => (item, false))
                         .Concat((carriedVerdicts ?? []).Select(item => (item, true))))
            {
                if (!Contract.ContentVerdictPolicy.IsContentAspect(verdict.Aspect)) continue;
                var json = File.ReadAllText(Path.Combine(folder, $"aspect-{verdict.Aspect}.json"));
                var saved = AspectVerdictParsing.TryParseJson(json);
                var details = string.IsNullOrWhiteSpace(verdict.Body) ? verdict.Summary : verdict.Body.Trim();
                // Carried verdicts have a synthetic body describing the carry-over.
                // Their original artifact remains the evidence; freeze it unchanged.
                if (saved is null || saved.Aspect != verdict.Aspect
                    || !string.Equals(saved.Status, AspectVerdictParsing.StatusToken(verdict.Status), StringComparison.OrdinalIgnoreCase)
                    || saved.Summary != verdict.Summary || saved.EvidenceChecked != verdict.EvidenceChecked
                    || !carried && saved.Details != details) return null;
                findings.Add(verdict.Aspect, json);
            }
            return new(delivery.Value.Id, context, findings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "CompletionContentEvidence: local review snapshot is unavailable");
            return null;
        }
    }

    private static string ContextWithoutAdmission(string json)
    {
        var context = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject
            ?? throw new InvalidDataException("Local content admission requires an object review context.");
        context.Remove("admissionReviewAttemptId");
        return context.ToJsonString();
    }

    /// <summary>A failed write keeps local acceptance pending for a later review sweep.</summary>
    public static bool TryWriteLocalAdmission(string folder, string reviewAttemptId, string? resultSha,
        IReadOnlyList<ReviewContentAdmission>? dispositions, LocalReviewEvidence? reviewedEvidence,
        Microsoft.Extensions.Logging.ILogger logger,
        AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter? writer = null)
    {
        try
        {
            WriteLocalAdmission(folder, reviewAttemptId, resultSha, dispositions, reviewedEvidence, writer);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logger.LogError(ex,
                "local-content-admission-record-failed folder={FolderPath} review={ReviewAttemptId}",
                folder, reviewAttemptId);
            return false;
        }
    }

    /// <summary>Freezes the shared budget decision after all local acceptance gates have passed.</summary>
    public static void WriteLocalAdmission(string folder, string reviewAttemptId, string? resultSha,
        IReadOnlyList<ReviewContentAdmission>? dispositions, LocalReviewEvidence? reviewedEvidence,
        AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter? writer = null)
    {
        if (dispositions is not { Count: > 0 } || string.IsNullOrWhiteSpace(resultSha)
            || string.IsNullOrWhiteSpace(reviewAttemptId))
            throw new InvalidDataException("Local content admission requires a content disposition, delivery SHA and review identity.");
        var delivery = ReadLocalDelivery(folder);
        if (delivery is null || !string.Equals(delivery.Value.Sha, resultSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Local content admission requires the reviewed delivery to match the current local run.");
        var currentBrief = BriefVersionStore.ReadCurrent(folder);
        if (reviewedEvidence is null || reviewedEvidence.DeliveryId != delivery.Value.Id)
            throw new InvalidDataException("Local content admission requires the original reviewed delivery and evidence snapshot.");
        foreach (var disposition in dispositions)
        {
            var local = ReadLocal(folder, disposition.Aspect);
            if (local is null)
                throw new InvalidDataException("Local content admission requires readable review context and content evidence.");
            if (!string.Equals(local.BriefVersion, currentBrief, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Local content admission requires review evidence for the current brief.");
            if (!string.Equals(local.Status, disposition.OriginalStatus, StringComparison.OrdinalIgnoreCase)
                || reviewedEvidence.Findings.GetValueOrDefault(disposition.Aspect) != local.FindingJson
                || ContextWithoutAdmission(reviewedEvidence.ContextJson) != ContextWithoutAdmission(local.ContextJson))
                throw new InvalidDataException("Local content admission must match the original finding and review context.");
        }
        // The context anchors the receipt independently. A lost receipt must
        // not silently turn a transferred literal pass into an unrestricted pass.
        var contextPath = Path.Combine(folder, LocalContextFile);
        var context = System.Text.Json.Nodes.JsonNode.Parse(reviewedEvidence.ContextJson)!;
        context["admissionReviewAttemptId"] = reviewAttemptId;
        writer ??= new AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter();
        var sealedContext = context.ToJsonString();
        writer.ReplaceExisting(contextPath, sealedContext);
        // Hash the frozen finding, never a later replacement read from disk.
        var hashes = dispositions.ToDictionary(item => item.Aspect,
            item => EvidenceHash(sealedContext, reviewedEvidence.Findings[item.Aspect]), StringComparer.OrdinalIgnoreCase);
        writer.ReplaceExisting(Path.Combine(folder, LocalAdmissionFile), JsonSerializer.Serialize(new LocalAdmissionReceipt(
            reviewAttemptId, resultSha, delivery.Value.Id, currentBrief, hashes, dispositions), AdmissionJson));
        if (hashes.Any(item => LocalEvidenceHash(folder, item.Key) != item.Value)
            || ReadLocalDelivery(folder) != delivery
            || !string.Equals(BriefVersionStore.ReadCurrent(folder), currentBrief, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Local content admission evidence changed while recording the receipt.");
    }

    internal static (string? Sha, string Id)? ReadLocalDelivery(string folder)
    {
        var timeline = RunTimelineBuilder.Build(TaskSessionLog.ReadSessionEventsInFolder(folder),
            AgentStudio.Cli.CliOutputLogParser.ParseFile(TaskPaths.CliOutputLog(folder)), DateTime.UtcNow);
        var run = ReviewDecisionOrchestrator.SelectLastSuccessfulReviewRun(timeline.Runs);
        return run is null ? null : (run.HeadShaAfter,
            $"local:{run.StartedAt:O}:{run.Index}:{run.CapturedSessionId ?? run.InputSessionId}");
    }

    private static string LocalEvidenceHash(string folder, string aspect)
        => EvidenceHash(File.ReadAllText(Path.Combine(folder, LocalContextFile)),
            File.ReadAllText(Path.Combine(folder, $"aspect-{aspect}.json")));

    private static string EvidenceHash(string context, string finding)
        => AttemptAuthorityService.Hash(JsonSerializer.Serialize(new[] { context, finding }));

    public static string AdmissionPath(string folder, string attemptId)
    {
        var journal = RemoteReviewSettlementJournal.PathFor(folder, attemptId);
        return Path.Combine(Path.GetDirectoryName(journal)!, $"content-admission-{attemptId}.json");
    }

    /// <summary>Prepared before authority settlement. An orphan receipt confers no authority.</summary>
    public static void WriteAdmission(string folder, string attemptId,
        AgentStudio.TaskServer.Contracts.ReviewReportRequest report, string reportHash,
        IReadOnlyList<ReviewContentAdmission>? dispositions, string? followUpReceiptRunId = null,
        string? reviewBriefVersion = null)
    {
        if (dispositions is null) return;
        var path = AdmissionPath(folder, attemptId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new AdmissionReceipt(attemptId,
                report.Workspace.ExpectedResultSha, report.BriefSha256 ?? reviewBriefVersion,
                reportHash, dispositions, followUpReceiptRunId), AdmissionJson));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static void StampLocalRun(string folder)
    {
        var path = Path.Combine(folder, ".metadata", LocalRunBriefFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, BriefVersionStore.ReadCurrent(folder));
        File.Delete(Path.Combine(folder, LocalContextFile));
        File.Delete(Path.Combine(folder, LocalAdmissionFile));
    }

    public static string? ReadLocalRunVersion(string folder)
    {
        var path = Path.Combine(folder, ".metadata", LocalRunBriefFile);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    public static CompletionContentFacts Read(TaskInfo task, AttemptAuthorityService? authority)
        => ReadVerdict(task, authority) with { MissingReport = ReportDeliverable.MissingRequiredReport(task) };

    private static CompletionContentFacts ReadVerdict(TaskInfo task, AttemptAuthorityService? authority)
    {
        var current = BriefVersionStore.ReadCurrent(task.FolderPath);
        var required = Contract.ContentVerdictPolicy.RequiredAspect(TaskModes.IsConcept(task.Mode));
        if (authority is not null)
        {
            // Match run claims, including the composite identity of legacy
            // cards without a stable key.
            var projection = authority.GetTaskProjection(TaskIdentity.AuthorityKey(task));
            var run = projection.CurrentRunAttempt;
            if (run is not null)
            {
                var review = projection.CurrentReviewAttempt is
                    { State: AttemptLifecycleState.Completed or AttemptLifecycleState.Failed or AttemptLifecycleState.Cancelled } candidate
                    && candidate.SourceRunAttemptId == run.AttemptId
                    ? candidate : null;
                var read = review is null ? null
                    : RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId);
                var report = read?.Entry?.Report;
                var content = report?.Verdicts.LastOrDefault(item =>
                    string.Equals(item.Aspect, required, StringComparison.OrdinalIgnoreCase));
                var ran = report?.Verdicts.Select(item => item.Aspect)
                    .Concat(report.Commands.Select(command => command.Aspect))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    ?? [];
                var skipped = report?.SkippedAspects?.Select(item => item.Aspect).ToArray() ?? [];
                // Report cards get no remote review: the lightweight pipeline
                // reviews the delivered report on this server and binds the
                // verdict to the run it reviewed (AGT-3565).
                if (review is null && TaskModes.IsReportOnly(task.Mode)
                    && ReadLocal(task.FolderPath, required) is { } local
                    && string.Equals(local.RunAttemptId, run.AttemptId, StringComparison.Ordinal))
                    return new CompletionContentFacts(
                        task.Mode, current, run.BriefVersion, local.BriefVersion,
                        required, local.Status, local.Ran, [],
                        ContentSummary: local.Summary,
                        EvidenceChecked: local.EvidenceChecked,
                        Missing: local.Missing,
                        RunAttemptId: run.AttemptId,
                        ReviewedAtUtc: local.ReviewedAtUtc,
                        ReportRef: $"aspect-{required}.json");
                var reviewVersion = report?.BriefSha256 ?? review?.Subject.Plan?.BriefSha256;
                reviewVersion = NormalizeLegacyConceptReviewVersion(task, current,
                    run.BriefVersion, reviewVersion);
                var facts = new CompletionContentFacts(
                    task.Mode, current, run.BriefVersion,
                    reviewVersion,
                    required, content?.Status, ran, skipped,
                    ContentSummary: content?.Summary,
                    EvidenceChecked: content?.EvidenceChecked,
                    Missing: content?.Missing,
                    RunAttemptId: run.AttemptId,
                    ReviewAttemptId: review?.AttemptId,
                    ReviewedAtUtc: read?.Entry?.ReceivedAtUtc is { } received && received != default ? received : null,
                    ReportRef: review is null ? null : RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId),
                    Settlement: review is null && TaskModes.IsReportOnly(task.Mode)
                        ? new(null, CompletionSettlementProblem.NoReportReview, null)
                        : Settlement(run.AttemptId, projection.CurrentReviewAttempt, review, read));
                // Historic settlements can still contain the material-access concern.
                if (required == "concept-fit" && (report?.FailureClassification == Contract.ConceptRemoteReviewPolicy.MaterialUnavailable
                    || content is not null && Contract.ConceptRemoteReviewPolicy.IsMaterialUnavailable(content, review?.Subject.Plan)))
                    return facts with
                    {
                        ContentStatus = null,
                        AdmissionProblem = "Concept-fit review infrastructure could not read the Dossier. Rerun the review. "
                            + (content is null ? report!.Summary : Contract.ConceptRemoteReviewPolicy.MaterialFailureSummary(content)),
                    };
                return ApplyAdmission(task.FolderPath, facts, run, review, read?.Entry);
            }
        }

        // The local review runner stamps its brief context with its verdict.
        // Old loose aspect files have no lineage and cannot establish a pass.
        if (ReadLocal(task.FolderPath, required) is { } evidence)
        {
            var facts = new CompletionContentFacts(task.Mode, current, evidence.BriefVersion, evidence.BriefVersion, required,
                evidence.Status, evidence.Ran, ["not recorded for local review"],
                ContentSummary: evidence.Summary,
                EvidenceChecked: evidence.EvidenceChecked,
                Missing: evidence.Missing,
                RunAttemptId: evidence.RunAttemptId,
                ReviewedAtUtc: evidence.ReviewedAtUtc,
                ReportRef: $"aspect-{required}.json");
            return ApplyLocalAdmission(task.FolderPath, facts, evidence);
        }
        return new(task.Mode, current, null, null, required, null, [], []);
    }

    private static CompletionContentFacts ApplyLocalAdmission(string folder, CompletionContentFacts facts,
        LocalContent evidence)
    {
        var path = Path.Combine(folder, LocalAdmissionFile);
        if (!File.Exists(path) && evidence.AdmissionReviewAttemptId is null) return facts;
        LocalAdmissionReceipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<LocalAdmissionReceipt>(File.ReadAllText(path), AdmissionJson)
                ?? throw new JsonException("Empty local content admission receipt.");
            var delivery = ReadLocalDelivery(folder);
            if (receipt.ReviewAttemptId != evidence.AdmissionReviewAttemptId
                || string.IsNullOrWhiteSpace(receipt.ReviewAttemptId)
                || delivery is null || receipt.DeliveryId != delivery.Value.Id
                || !string.Equals(receipt.ResultSha, delivery.Value.Sha, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(receipt.BriefVersion, facts.CurrentBriefVersion, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(receipt.BriefVersion, facts.ReviewBriefVersion, StringComparison.OrdinalIgnoreCase)
                || receipt.EvidenceHashes?.GetValueOrDefault(facts.RequiredAspect) != EvidenceHash(evidence.ContextJson, evidence.FindingJson)
                || receipt.EvidenceHashes?.GetValueOrDefault(facts.RequiredAspect) != LocalEvidenceHash(folder, facts.RequiredAspect))
                return facts with { ContentStatus = null,
                    AdmissionProblem = "The local content-admission receipt has stale delivery, brief or review identity; rerun local review." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "CompletionContentEvidence: local content admission receipt needs repair");
            return facts with { ContentStatus = null,
                AdmissionProblem = "The local content-admission receipt is missing or unreadable; rerun local review." };
        }
        facts = facts with { ReviewAttemptId = receipt.ReviewAttemptId };
        var admission = receipt.Dispositions?.LastOrDefault(item => item is not null
            && string.Equals(item.Aspect, facts.RequiredAspect, StringComparison.OrdinalIgnoreCase));
        if (admission is null || !string.Equals(admission.OriginalStatus, facts.ContentStatus, StringComparison.OrdinalIgnoreCase))
            return facts with { ContentStatus = null,
                AdmissionProblem = "The local content-admission receipt does not match the original finding; rerun local review." };
        var followUp = ReviewRoundBudgetStore.Read(folder).Rounds
            .LastOrDefault(round => round.AttemptId == receipt.ReviewAttemptId)?.FollowUpTaskKey;
        if (!admission.Admitted(followUp))
            return facts with { AdmissionProblem = admission.RequiresFollowUp && string.IsNullOrWhiteSpace(followUp)
                ? $"Review {receipt.ReviewAttemptId} still owes its linked follow-up; retry local review before completion."
                : admission.Reason };
        return facts with {
            ContentStatus = "pass",
            ContentSummary = $"{facts.ContentSummary} Content admission: {admission.Disposition}; original {admission.OriginalStatus}. "
                + admission.Reason + (followUp is null ? "" : $" Follow-up: {followUp}.")
                + $" Receipt: {LocalAdmissionFile}; review {receipt.ReviewAttemptId}; delivery {receipt.ResultSha}.",
        };
    }

    private static CompletionContentFacts ApplyAdmission(string folder, CompletionContentFacts facts,
        RunAttemptDto run, ReviewAttemptDto? review, RemoteReviewSettlementEntry? entry)
    {
        if (entry is null || review is null) return facts;
        if (!RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review)
            || !string.Equals(run.ResultSha, review.Subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            return facts with { ContentStatus = null, AdmissionProblem = "The settled content report does not match the current delivery; rerun review." };
        AdmissionReceipt? receipt = null;
        var path = AdmissionPath(folder, review.AttemptId);
        var receiptRef = Path.GetFileName(path);
        try
        {
            if (File.Exists(path))
                receipt = JsonSerializer.Deserialize<AdmissionReceipt>(File.ReadAllText(path), AdmissionJson)
                    ?? throw new JsonException("Empty content admission receipt.");
            // Budget recovery already owns this immutable, hashed decision.
            else if (entry.ReviewBudgetDecision?.ContentAdmissions is { } dispositions)
            {
                receipt = new(review.AttemptId, entry.Report.Workspace.ExpectedResultSha,
                    entry.Report.BriefSha256 ?? review.Subject.Plan?.BriefSha256,
                    RemoteReviewSettlementJournal.ReportHash(entry), dispositions);
                receiptRef = Path.GetFileName(RemoteReviewSettlementJournal.PathFor(folder, review.AttemptId));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "CompletionContentEvidence: content admission receipt needs repair");
            return facts with { ContentStatus = null, AdmissionProblem = "The content-admission receipt is unreadable; repair the settled review receipt." };
        }
        if (receipt is null) return facts;
        if (receipt.ReviewAttemptId != review.AttemptId
            || !string.Equals(receipt.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(receipt.BriefVersion, entry.Report.BriefSha256 ?? review.Subject.Plan?.BriefSha256,
                StringComparison.OrdinalIgnoreCase)
            || receipt.ReportSha256 != RemoteReviewSettlementJournal.ReportHash(entry))
            return facts with { ContentStatus = null, AdmissionProblem = "The content-admission receipt has stale delivery, brief or settlement identity; repair the settled review receipt." };
        var admission = receipt.Dispositions?.LastOrDefault(item =>
            item is not null && string.Equals(item.Aspect, facts.RequiredAspect, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(facts.ContentStatus)) return facts;
        if (admission is null)
            return facts with { ContentStatus = null, AdmissionProblem = $"The content-admission receipt has no {facts.RequiredAspect} disposition; repair the settled review receipt." };
        var originalStatus = entry.ReviewBudgetOriginalVerdicts?.LastOrDefault(item =>
            string.Equals(item.Aspect, facts.RequiredAspect, StringComparison.OrdinalIgnoreCase))?.Status
            ?? facts.ContentStatus;
        if (!string.Equals(admission.OriginalStatus, originalStatus, StringComparison.OrdinalIgnoreCase))
            return facts with { ContentStatus = null, AdmissionProblem = "The content-admission receipt does not match the original finding; repair the settled review receipt." };
        var followUp = ReviewRoundBudgetStore.Read(folder).Rounds
            .LastOrDefault(round => round.AttemptId == review.AttemptId)?.FollowUpTaskKey;
        if (followUp is null && receipt.FollowUpReceiptRunId is { } orchestrationRunId)
        {
            using var timeline = new TimelineLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<TimelineLog>.Instance);
            followUp = timeline.ReadAll(folder).LastOrDefault(item =>
                item.Kind == TimelineEventKinds.ReviewFollowUpRouted
                && item.Details?.GetValueOrDefault("orchestrationRunId") == orchestrationRunId)
                ?.Details?.GetValueOrDefault("followUpTaskKey");
        }
        if (!admission.Admitted(followUp))
            return facts with { AdmissionProblem = admission.RequiresFollowUp && string.IsNullOrWhiteSpace(followUp)
                ? $"Review {review.AttemptId} still owes its linked follow-up; retry settlement recovery before completion."
                : admission.Reason };
        // The completion claim and readiness projection already carry these
        // fields. Preserve the literal finding and the admission receipt there.
        return facts with
        {
            ContentStatus = "pass",
            ContentSummary = $"{facts.ContentSummary} Content admission: {admission.Disposition}; original {admission.OriginalStatus}. "
                + admission.Reason + (followUp is null ? "" : $" Follow-up: {followUp}.")
                + $" Receipt: {receiptRef}; review {review.AttemptId}; delivery {run.ResultSha}.",
        };
    }

    internal static string? NormalizeLegacyConceptReviewVersion(TaskInfo task,
        string current, string? delivery, string? review)
    {
        if (!TaskModes.IsConcept(task.Mode)
            || !string.Equals(current, delivery, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(task.FolderPath, ".metadata", "brief-version")))
            return review;
        var prompt = Path.Combine(task.FolderPath, "prompt.md");
        if (!File.Exists(prompt) || !string.Equals(review,
                AttemptAuthorityService.Hash(File.ReadAllText(prompt)),
                StringComparison.OrdinalIgnoreCase))
            return review;
        // One-time compatibility for a settled review that hashed the whole
        // prompt including follow-up notes. A later authored edit changes the
        // recorded brief version and keeps the older verdict stale.
        return current;
    }

    /// <summary>
    /// Writes the lineage of a local content verdict. A report review names
    /// the run attempt it reviewed, so a verdict for an older run never
    /// counts for a newer delivery.
    /// </summary>
    public static void WriteLocalContext(string folder, string? briefVersion, string? runAttemptId, DateTime reviewedAt)
        => File.WriteAllText(Path.Combine(folder, LocalContextFile),
            JsonSerializer.Serialize(new { briefVersion, runAttemptId, reviewedAt }));

    private sealed record LocalContent(
        string? BriefVersion,
        string? RunAttemptId,
        string? Status,
        IReadOnlyList<string> Ran,
        string? Summary,
        string? EvidenceChecked,
        string? Missing,
        DateTime? ReviewedAtUtc,
        string? AdmissionReviewAttemptId,
        string ContextJson,
        string FindingJson);

    private static LocalContent? ReadLocal(string folder, string required)
    {
        var contextPath = Path.Combine(folder, LocalContextFile);
        var contentPath = Path.Combine(folder, $"aspect-{required}.json");
        if (!File.Exists(contextPath) || !File.Exists(contentPath)) return null;
        try
        {
            var contextJson = File.ReadAllText(contextPath);
            using var context = JsonDocument.Parse(contextJson);
            var version = context.RootElement.GetProperty("briefVersion").GetString();
            var runAttemptId = context.RootElement.TryGetProperty("runAttemptId", out var runValue)
                && runValue.ValueKind == JsonValueKind.String ? runValue.GetString() : null;
            var reviewedAt = context.RootElement.TryGetProperty("reviewedAt", out var date)
                && date.ValueKind == JsonValueKind.String && date.TryGetDateTime(out var parsedDate)
                    ? (DateTime?)parsedDate : null;
            var findingJson = File.ReadAllText(contentPath);
            using var document = JsonDocument.Parse(findingJson);
            var root = document.RootElement;
            var ran = Directory.GetFiles(folder, "aspect-*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => name is not null)
                .Select(name => name!["aspect-".Length..])
                .ToArray();
            return new LocalContent(version, runAttemptId,
                root.GetProperty("status").GetString(), ran,
                root.TryGetProperty("summary", out var summary) ? summary.GetString() : null,
                root.TryGetProperty("evidenceChecked", out var checkedValue) ? checkedValue.GetString() : null,
                root.TryGetProperty("missing", out var missing) ? missing.GetString() : null,
                reviewedAt,
                context.RootElement.TryGetProperty("admissionReviewAttemptId", out var admissionId)
                    ? admissionId.GetString() : null, contextJson, findingJson);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Malformed evidence is treated as absent, never as a pass.
            SilentCatch.Note(ex, "CompletionContentEvidence: malformed local content review evidence");
            return null;
        }
    }

    /// <summary>
    /// Why the current run has no usable settled report, or null when it has
    /// one. Completion names this instead of "only no aspects ran" (AGT-3467).
    /// </summary>
    private static CompletionSettlementProblem? Settlement(
        string runAttemptId,
        ReviewAttemptDto? currentReview,
        ReviewAttemptDto? review,
        RemoteReviewSettlementRead? read)
    {
        if (review is null)
            return new(currentReview?.AttemptId, currentReview is null
                ? CompletionSettlementProblem.NoReview
                : currentReview.SourceRunAttemptId != runAttemptId
                    ? CompletionSettlementProblem.ReviewForOtherRun
                    : CompletionSettlementProblem.ReviewNotSettled, null);
        return read!.Status switch
        {
            RemoteReviewSettlementReadStatus.Ready => null,
            RemoteReviewSettlementReadStatus.Missing => new(review.AttemptId,
                CompletionSettlementProblem.JournalMissing, null),
            _ => new(review.AttemptId, CompletionSettlementProblem.JournalRepair, read.Reason),
        };
    }
}
