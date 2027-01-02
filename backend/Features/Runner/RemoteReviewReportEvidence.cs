using System.Text;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Persists the fenced Remote Review report beside the task. The attempt
/// authority remains the canonical protocol record; this Markdown projection
/// makes the report visible and keeps it attached when the task folder moves.
/// </summary>
internal static class RemoteReviewReportEvidence
{
    /// <summary>
    /// Deterministic grade-file name for an attempt, computable without the I/O
    /// in <see cref="WriteAsync"/>. The report endpoint uses this to reference
    /// the file (e.g. as a timeline PayloadRef) before the background evidence
    /// queue has actually written it (AGT-2762).
    /// </summary>
    public static string EvidenceFileName(string attemptId)
        => $"remote-review-grade-{SafeFilePart(attemptId)}.md";

    public static async Task<string> WriteAsync(
        string jobFolder,
        string attemptId,
        string subjectId,
        Contract.ReviewReportRequest request,
        string reportSha256,
        DateTime receivedAt,
        CancellationToken ct,
        StableReleaseIdentity? stable = null)
    {
        var fileName = EvidenceFileName(attemptId);
        var path = Path.Combine(jobFolder, fileName);
        var artifactFiles = await PersistArtifactsAsync(
            jobFolder,
            attemptId,
            request.Artifacts,
            ct);
        var report = Render(
            attemptId,
            subjectId,
            request,
            reportSha256,
            receivedAt,
            artifactFiles,
            stable);
        await File.WriteAllTextAsync(path, report, new UTF8Encoding(false), ct);
        return fileName;
    }

    /// <summary>The grade file keeps the judged pictures of every round; the aspect file has only the last one (AGT-5869).</summary>
    internal const string ReviewedPicturesField = "reviewedPictures";
    internal const string PictureSeparator = " | ";

    internal static bool IsCarriedOver(Contract.ReviewVerdictDto verdict) => !string.IsNullOrWhiteSpace(verdict.CarriedOverFrom);

    /// <summary>
    /// The pictures a verdict judged in the round that reports it. A carried verdict judged none: its own, earlier
    /// round has them. Null when the reviewer did not name them.
    /// </summary>
    internal static IReadOnlyList<string>? JudgedPictures(Contract.ReviewVerdictDto verdict)
        => IsCarriedOver(verdict) ? [] : verdict.Pictures;

    /// <summary>Null, and so no entry in the grade file, when no verdict of this round recorded its pictures.</summary>
    private static string[]? ReviewedPictures(Contract.ReviewReportRequest request)
    {
        var recorded = request.Verdicts
            .Where(verdict => !IsCarriedOver(verdict)).Select(JudgedPictures).OfType<IReadOnlyList<string>>().ToArray();
        return recorded.Length == 0 ? null
            : recorded.SelectMany(pictures => pictures).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string Render(
        string attemptId,
        string subjectId,
        Contract.ReviewReportRequest request,
        string reportSha256,
        DateTime receivedAt,
        IReadOnlyDictionary<string, string> artifactFiles,
        StableReleaseIdentity? stable = null)
    {
        var text = new StringBuilder();
        text.AppendLine("---");
        text.AppendLine("type: remote-review-grade");
        text.AppendLine($"attemptId: {Yaml(attemptId)}");
        text.AppendLine($"subjectId: {Yaml(subjectId)}");
        text.AppendLine($"receivedAt: {receivedAt:O}");
        text.AppendLine($"outcome: {Yaml(request.Outcome)}");
        var coverage = request.SuiteSelection is { } suites
            ? $"Suites ran: {string.Join(", ", suites.AttemptedSuites)}. "
                + $"Suites selected but not started: {string.Join(", ", suites.SelectedSuites.Except(suites.AttemptedSuites))}. "
                + $"Suites omitted: {string.Join(", ", suites.OmittedSuites)}. {string.Join(" ", suites.Reasons)}"
                + (suites.OmittedBuilds is { Count: > 0 } builds
                    ? $" Build commands omitted: {string.Join(" ", builds.Select(build => $"{build.Command}: {build.Reason}"))}" : "")
            : null;
        if (coverage is not null) text.AppendLine($"suiteCoverage: {Yaml(coverage)}");
        if (!string.IsNullOrWhiteSpace(request.FailureClassification))
            text.AppendLine($"failureClassification: {Yaml(request.FailureClassification)}");
        if (request.Outcome is Contract.ReviewOutcomeKinds.ReviewInfra or Contract.ReviewOutcomeKinds.DeliveryPredatesReviewPlan
            && !string.IsNullOrWhiteSpace(request.Summary))
            text.AppendLine($"summary: {Yaml(request.Summary.Trim())}");
        text.AppendLine($"expectedResultSha: {Yaml(request.Workspace.ExpectedResultSha)}");
        if (!string.IsNullOrWhiteSpace(request.Workspace.MergeBaseSha))
            text.AppendLine($"mergeBaseSha: {Yaml(request.Workspace.MergeBaseSha)}");
        if (!string.IsNullOrWhiteSpace(request.QualityStudioCodeQualityMode))
            text.AppendLine($"qualityStudioCodeQualityMode: {Yaml(request.QualityStudioCodeQualityMode)}");
        text.AppendLine($"actualHead: {Yaml(request.Workspace.ActualHead)}");
        text.AppendLine($"reportSha256: {Yaml(reportSha256)}");
        if (ReviewedPictures(request) is { } pictures)
            text.AppendLine($"{ReviewedPicturesField}: {Yaml(string.Join(PictureSeparator, pictures))}");
        if (!string.IsNullOrWhiteSpace(request.BriefSha256))
            text.AppendLine($"briefSha256: {Yaml(request.BriefSha256)}");
        if (request.Environment.Worker is { } workerProvenance)
        {
            text.AppendLine($"workerReleaseId: {Yaml(workerProvenance.WorkerReleaseId)}");
            text.AppendLine($"daemonReleaseId: {Yaml(workerProvenance.DaemonReleaseId)}");
            if (Contract.ReviewWorkerProvenancePolicy.SupersededNotice(workerProvenance)
                is { } supersededNotice)
                text.AppendLine($"workerReleaseSuperseded: {Yaml(supersededNotice)}");
            // AGT-3689: say so when the grading build is not the Stable build.
            if (HostReleaseDriftPolicy.GradedAgainstStableNotice(workerProvenance.WorkerReleaseId, stable)
                is { } stableNotice)
                text.AppendLine($"workerReleaseStable: {Yaml(stableNotice)}");
        }
        var baselineReuse = BaselineReuseCitations(request.Commands);
        if (baselineReuse is not null)
        {
            text.AppendLine("baselineReused: true");
            text.AppendLine($"baselineReuse: {Yaml(baselineReuse)}");
        }
        var verifyReuse = VerifyReuseCitations(request.Commands);
        if (verifyReuse is not null)
        {
            text.AppendLine("verifyReused: true");
            text.AppendLine($"verifyReuse: {Yaml(verifyReuse)}");
        }
        // AGT-4753: what receipt reuse saved, and red runs that contradict a receipt.
        if (request.VerifyReuse is { } reuse)
        {
            text.AppendLine($"verifyReuseSavedSeconds: {reuse.SavedSeconds}");
            if (reuse.Reused.Count > 0)
                text.AppendLine($"verifyReuseSources: {Yaml(string.Join("; ", reuse.Reused.Select(item =>
                    $"{item.StepId} from attempt {item.SourceAttemptId} on {item.SourceHostId ?? "unknown host"}"
                    + $" ({item.OriginalDurationMs / 1000}s"
                    + (item.RecordedRedRuns > 0 ? $", {item.RecordedRedRuns} red run(s) recorded since" : "") + ")")))}");
            if (reuse.Conflicts.Count > 0)
                text.AppendLine($"verifyReceiptConflicts: {Yaml(string.Join("; ", reuse.Conflicts.Select(item =>
                    $"{item.StepId} exited {item.ExitCode} here, green in attempt {item.GreenAttemptId}")))}");
        }
        text.AppendLine("---");
        text.AppendLine();
        text.AppendLine("# Remote Review Grade");
        text.AppendLine();
        var status = string.IsNullOrWhiteSpace(request.FailureClassification)
            ? request.Outcome
            : $"{request.Outcome} / {request.FailureClassification}";
        text.AppendLine($"**Outcome:** {status}");
        text.AppendLine();
        if (!string.IsNullOrWhiteSpace(request.Summary))
        {
            text.AppendLine($"**Detail:** {request.Summary.Trim()}");
            text.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(request.BriefSha256))
        {
            text.AppendLine($"**Authored brief version:** `{request.BriefSha256}`");
            text.AppendLine();
        }

        if (coverage is not null)
        {
            text.AppendLine("## Test suite coverage");
            text.AppendLine();
            text.AppendLine(coverage);
            text.AppendLine();
        }
        text.AppendLine("## Skipped applicable aspects");
        text.AppendLine();
        if (request.SkippedAspects is not { Count: > 0 })
            text.AppendLine("_None._");
        else
        {
            text.AppendLine("| Aspect | Reason |");
            text.AppendLine("| --- | --- |");
            foreach (var skipped in request.SkippedAspects)
                text.AppendLine($"| {Cell(skipped.Aspect)} | {Cell(skipped.Reason)} |");
        }
        text.AppendLine();

        text.AppendLine("## Aspect verdicts");
        text.AppendLine();
        if (request.Verdicts.Count == 0)
        {
            text.AppendLine("_No aspect verdicts were supplied._");
        }
        else
        {
            text.AppendLine("| Aspect | Status | Classification | Evidence checked | Missing | Summary | Reviewer |");
            text.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var verdict in request.Verdicts)
            {
                var displayedStatus = string.IsNullOrWhiteSpace(verdict.CarriedOverFrom)
                    ? verdict.Status
                    : $"{verdict.Status} (carried over from review {verdict.CarriedOverFrom})";
                var additional = verdict.NonBlockingReview;
                var primaryModel = additional is null ? null : request.Commands.FirstOrDefault(command =>
                    command.Aspect == verdict.Aspect && Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))?.Model;
                text.AppendLine(
                    $"| [{Cell(verdict.Aspect)}](aspect-{SafeFilePart(verdict.Aspect)}.md) | {Cell(displayedStatus)} | {Cell(verdict.Classification)} | " +
                    $"{Cell(verdict.EvidenceChecked ?? "not reported")} | {Cell(verdict.Missing ?? "not reported")} | " +
                    $"{Cell(verdict.Summary)} | {Cell(primaryModel is null ? "" : $"Blocking reviewer · {primaryModel}")} |");
                if (additional is not null)
                    text.AppendLine($"| {Cell(verdict.Aspect)} | {Cell(additional.Status)} | {Cell(additional.Classification)} | " +
                        $"{Cell(additional.EvidenceChecked ?? "not reported")} | {Cell(additional.Missing ?? "not reported")} | " +
                        $"{Cell(additional.Summary)} | {Cell($"Non-blocking reviewer · {additional.Model}")} |");
            }
        }

        if (request.FindingRound is { } round)
        {
            text.AppendLine();
            text.AppendLine("## Code quality findings");
            text.AppendLine();
            text.AppendLine("| Finding ID | Subject | Contract | Violation | Evidence |");
            text.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var finding in request.Verdicts.SelectMany(verdict => verdict.FindingClaims ?? []))
                text.AppendLine($"| {Cell(finding.Id!)} | {Cell(finding.Subject)} | {Cell(finding.Contract)} | {Cell(finding.Violation)} | {Cell(finding.Evidence)} |");

            if (round.Rechecks.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("| Prior finding ID | Disposition | Evidence | Subject | Reason |");
                text.AppendLine("| --- | --- | --- | --- | --- |");
                var subjects = round.OpenFindings.ToDictionary(item => item.Id!, item => item.Subject);
                foreach (var recheck in round.Rechecks)
                    text.AppendLine($"| {Cell(recheck.Id)} | {Cell(recheck.Disposition)} | {Cell(recheck.Evidence ?? "")} | " +
                        $"{Cell(subjects.GetValueOrDefault(recheck.Id, ""))} | {Cell(recheck.Reason ?? "")} |");
            }
        }

        text.AppendLine();
        var agentCommands = request.Commands
            .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToArray();
        text.AppendLine("## Aspect cache usage");
        text.AppendLine();
        text.AppendLine("| Aspect | Cache creation tokens | Cache read tokens |");
        text.AppendLine("| --- | ---: | ---: |");
        foreach (var command in agentCommands)
            text.AppendLine($"| {Cell(command.Aspect)} | {command.CacheCreationTokens} | {command.CacheReadTokens} |");
        text.AppendLine($"| **Review total** | **{agentCommands.Sum(command => command.CacheCreationTokens)}** | **{agentCommands.Sum(command => command.CacheReadTokens)}** |");
        text.AppendLine();

        text.AppendLine("## Command evidence");
        text.AppendLine();
        if (request.Commands.Count == 0)
        {
            text.AppendLine("_No command evidence was supplied._");
        }
        else
        {
            text.AppendLine("| Phase | Workspace | Step | Location | Host / executor | Command | Exit | Budget | Output | Errors | Baseline | Result |");
            text.AppendLine("| --- | --- | --- | --- | --- | --- | ---: | --- | --- | --- | --- | --- |");
            foreach (var command in request.Commands)
            {
                var budget = command.Budget is null
                    ? "not reported"
                    : $"{command.Budget.Name}: {command.Budget.ConsumedMs}/{command.Budget.LimitMs} ms" +
                      (command.Budget.Violated ? " (violated)" : "");
                text.AppendLine(
                    $"| {Cell(command.Phase)} | {Cell(command.WorkspaceRole)} | {Cell(command.StepId)} | " +
                    $"{Cell(command.ExecutionLocation)} | " +
                    $"{Cell($"{command.HostId ?? request.Environment.HostId} / {command.ExecutorId ?? request.ExecutorId}")} | " +
                    $"`{Cell(CommandLine(command))}` | {Cell(command.ExitCode?.ToString() ?? command.Signal ?? "n/a")} | " +
                    $"{Cell(budget)} | {ArtifactLink("stdout", command.StdoutSha256, artifactFiles)} | " +
                    $"{ArtifactLink("stderr", command.StderrSha256, artifactFiles)} | " +
                    $"{Cell(BaselineProvenance(command))} | {Cell(ResultProvenance(command))} |");
            }
        }

        if (request.Artifacts.FirstOrDefault(artifact => artifact.Name == Contract.ReviewArtifactNames.WorkerMemory
                && artifact.ContentBase64 is not null) is { } workerMemory)
        {
            text.AppendLine();
            text.AppendLine("## Worker memory limit");
            text.AppendLine();
            foreach (var line in Encoding.UTF8.GetString(Convert.FromBase64String(workerMemory.ContentBase64!))
                         .Split('\n', StringSplitOptions.RemoveEmptyEntries))
                text.AppendLine($"- {Cell(line)}");
        }

        text.AppendLine();
        text.AppendLine("## Immutable subject proof");
        text.AppendLine();
        text.AppendLine($"- Repository: `{request.Workspace.RepositoryId}`");
        text.AppendLine($"- Expected result: `{request.Workspace.ExpectedResultSha}`");
        text.AppendLine($"- Materialized result: `{request.Workspace.ActualHead}`");
        text.AppendLine($"- Tree: `{request.Workspace.TreeHash}`");
        text.AppendLine($"- Integration ref: `{request.Workspace.IntegrationRef ?? "unknown"}`");
        text.AppendLine($"- Reviewed integration tip: `{request.Workspace.IntegrationTipSha ?? "unknown"}`");
        text.AppendLine($"- Merge base: `{request.Workspace.MergeBaseSha ?? "unknown"}`");
        text.AppendLine($"- Dirty before: `{request.Workspace.DirtyBefore.ToString().ToLowerInvariant()}`");
        text.AppendLine($"- Dirty after: `{request.Workspace.DirtyAfter.ToString().ToLowerInvariant()}`");
        text.AppendLine($"- Executor: `{request.ExecutorId}`");
        text.AppendLine($"- Fence: `{request.Fence}`");
        text.AppendLine($"- Authority epoch: `{request.AuthorityEpoch}`");
        // AGT-2863: a detached review worker outlives the daemon that launched
        // it, so the executor and the fence alone cannot say which agent-host
        // build produced this verdict. The worker names itself.
        if (request.Environment.Worker is { } worker)
        {
            text.AppendLine($"- Worker release: `{worker.WorkerReleaseId}`");
            text.AppendLine($"- Worker binary: `{worker.WorkerBinaryPath}`");
            text.AppendLine($"- Daemon release: `{worker.DaemonReleaseId}`");
            if (Contract.ReviewWorkerProvenancePolicy.SupersededNotice(worker) is { } notice)
                text.AppendLine($"- Release provenance: {notice}");
        }
        return text.ToString();
    }

    private static async Task<IReadOnlyDictionary<string, string>> PersistArtifactsAsync(
        string jobFolder,
        string attemptId,
        IReadOnlyList<Contract.ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts)
        {
            if (artifact.ContentBase64 is null) continue;
            var bytes = Convert.FromBase64String(artifact.ContentBase64);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                .ToLowerInvariant();
            if (!string.Equals(digest, artifact.Sha256, StringComparison.OrdinalIgnoreCase)
                || bytes.LongLength != artifact.SizeBytes)
                throw new InvalidDataException(
                    $"Remote Review artifact '{artifact.Name}' does not match its declared digest or size.");
            var fileName =
                $"remote-review-{SafeFilePart(attemptId)}-{SafeFilePart(artifact.Name)}";
            await File.WriteAllBytesAsync(Path.Combine(jobFolder, fileName), bytes, ct);
            files[artifact.Sha256] = fileName;
        }
        return files;
    }

    /// <summary>
    /// How this command's baseline side was produced. A reused result names the
    /// attempt it came from and how old it was, so a reader can tell a skipped
    /// baseline run from one this attempt actually executed (AGT-2843).
    /// </summary>
    private static string BaselineProvenance(Contract.ReviewCommandEvidenceDto command)
    {
        if (!string.IsNullOrWhiteSpace(command.BaselineReusedFromAttemptId))
            return Contract.ReviewBaselineReuse.Citation(
                command.BaselineReusedFromAttemptId,
                command.BaselineReusedAgeSeconds);
        return string.IsNullOrWhiteSpace(command.BaselineSha)
            ? "n/a"
            : Contract.ReviewBaselineReuse.ExecutedInThisAttempt;
    }

    private static string? BaselineReuseCitations(
        IReadOnlyList<Contract.ReviewCommandEvidenceDto> commands)
    {
        var citations = commands
            .Where(command => !string.IsNullOrWhiteSpace(command.BaselineReusedFromAttemptId))
            .Select(command => Contract.ReviewBaselineReuse.Citation(
                command.BaselineReusedFromAttemptId!,
                command.BaselineReusedAgeSeconds))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return citations.Count == 0 ? null : string.Join("; ", citations);
    }

    /// <summary>
    /// Whether this command ran in this attempt or carried a passed result over
    /// from a verification receipt of an earlier attempt (AGT-2841, AGT-4753).
    /// </summary>
    private static string ResultProvenance(Contract.ReviewCommandEvidenceDto command)
        => string.IsNullOrWhiteSpace(command.VerifyReusedFromAttemptId)
            ? Contract.ReviewVerifyReuse.ExecutedInThisAttempt
            : Contract.ReviewVerifyReuse.Citation(
                command.VerifyReusedFromAttemptId,
                command.VerifyReusedAgeSeconds);

    private static string? VerifyReuseCitations(
        IReadOnlyList<Contract.ReviewCommandEvidenceDto> commands)
    {
        var citations = commands
            .Where(command => !string.IsNullOrWhiteSpace(command.VerifyReusedFromAttemptId))
            .Select(command => $"{command.StepId}: " + Contract.ReviewVerifyReuse.Citation(
                command.VerifyReusedFromAttemptId!,
                command.VerifyReusedAgeSeconds))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return citations.Count == 0 ? null : string.Join("; ", citations);
    }

    private static string ArtifactLink(
        string label,
        string digest,
        IReadOnlyDictionary<string, string> artifactFiles)
        => artifactFiles.TryGetValue(digest, out var file)
            ? $"[{label}]({file})"
            : $"{label} `{digest[..Math.Min(12, digest.Length)]}`";

    private static string CommandLine(Contract.ReviewCommandEvidenceDto command)
        => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
            ? $"{command.FileName} read-only ({command.Model ?? "default model"})"
            : string.Join(' ', new[] { command.FileName }.Concat(command.Arguments));

    private static string SafeFilePart(string value)
        => new(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());

    private static string Yaml(string value)
        => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal) + "\"";

    private static string Cell(string value)
        => value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}
