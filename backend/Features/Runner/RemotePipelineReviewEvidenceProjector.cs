using System.Text;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using AgentStudio.QualityStudio;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Projects a fenced Remote Review report into the same task-local pipeline,
/// aspect, file-provenance, and timeline views used by local pipeline steps.
/// The ReviewAttempt remains the authority. These files are operator-facing
/// evidence and never decide admission or lease ownership.
/// </summary>
public sealed class RemotePipelineReviewEvidenceProjector
{
    private static readonly AspectDefinition DeepReviewDefinition = new(
        "deep-review", "quality", "", "Deep review",
        "Review authority, security, data loss, resource bounds, concurrency, and state transitions.");
    private readonly ITokenPricing _pricing;
    private readonly PipelineExecutionLog _pipeline;
    private readonly TimelineLog _timeline;
    private readonly FileGenerationIndex _files;
    private readonly AgentStudio.Projects.ProjectSettingsService _settings;
    private readonly TaskMutationService? _mutations;
    private readonly QualityChangeReviewOutbox? _qualityOutbox;

    public RemotePipelineReviewEvidenceProjector(ITokenPricing pricing,
        PipelineExecutionLog pipeline,
        TimelineLog timeline,
        FileGenerationIndex files,
        AgentStudio.Projects.ProjectSettingsService settings,
        TaskMutationService? mutations = null,
        QualityChangeReviewOutbox? qualityOutbox = null)
    {
        _pricing = pricing;
        _pipeline = pipeline;
        _timeline = timeline;
        _files = files;
        _settings = settings;
        _mutations = mutations;
        _qualityOutbox = qualityOutbox;
    }

    /// <summary>Receipt participant prefix for remote review attempt usage.</summary>
    public const string ReviewParticipantPrefix = "support:remote-review:";

    /// <summary>
    /// Synchronous so the evidence worker can apply the task-level projection
    /// (aspect files, pipeline steps, timeline) inside the review-generation
    /// fence of <see cref="AttemptAuthorityService.TryApplyForCurrentReview"/>.
    /// </summary>
    public void Project(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        string evidenceFile,
        DateTime receivedAt)
    {
        var settings = PipelineTypeSettings.ForTask(_settings.Get(task.ProjectName), task);
        var catalogue = ProjectPipelineOrder.Apply(PipelineCatalogue.ForTask(task), settings);
        var execution = _pipeline.EnsureRun(
            task.FolderPath,
            catalogue,
            task.ProjectName,
            task.Id,
            report.Commands.Select(command => command.StartedAt).DefaultIfEmpty(receivedAt).Min());
        using var attempt = _pipeline.EnterAttempt(task.FolderPath, execution.Attempt);

        if (review.Subject.Plan?.DeepReviewDecision is { } deepDecision)
            _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
            {
                StepId = "post-deep-review-decision",
                Kind = StepKind.Orchestrator,
                Attempt = execution.Attempt,
                Status = deepDecision.Dispatched ? PipelineStepStatus.Passed : PipelineStepStatus.Skipped,
                StartedAt = review.CreatedAt,
                CompletedAt = review.CreatedAt,
                Verdict = deepDecision.Dispatched ? "selected" : "observed",
                VerdictSummary = $"{deepDecision.Mode} decision {deepDecision.ReceiptId}",
                Reason = string.Join(", ", deepDecision.Grounds),
                EvidenceRef = "review-subject:" + review.Subject.SubjectId,
            });

        foreach (var command in report.Commands.Where(command => command.Phase == "verification"))
        {
            if (Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
                ProjectAspect(task, review, command, report, receivedAt, execution.Attempt);
        }
        foreach (var verdict in report.Verdicts.Where(verdict =>
                     !string.IsNullOrWhiteSpace(verdict.CarriedOverFrom)))
        {
            ProjectCarriedAspect(task, review, verdict, receivedAt, execution.Attempt);
        }
        ProjectToolGate(task, review, report, evidenceFile, receivedAt, execution.Attempt);
        ProjectReviewGrade(task, review, report, receivedAt, execution.Attempt, catalogue);
        ProjectSkippedAspects(task, review, report, receivedAt, execution.Attempt);
        ProjectTimeline(task, review, report, evidenceFile, receivedAt);
        RecordReviewUsage(task, review, report);
        var repositoryId = _settings.Get(task.ProjectName).QualityStudioRepositoryId
            ?? _settings.Get(task.ProjectName).QualityStudio?.RepositoryId;
        var qualityRound = QualityChangeReviewStore.Project(task, review, report, repositoryId, receivedAt);
        if (qualityRound?.Document is { } document && repositoryId is not null)
            _qualityOutbox?.Enqueue(repositoryId, task.TaskKey, qualityRound, document);
    }

    /// <summary>
    /// Writes the attempt's agent usage into the task token receipt, the
    /// ledger the workspace timeline and project surfaces aggregate
    /// (AGT-2986). One participant per review attempt keeps a replayed
    /// report idempotent. For known splits the runner already normalized input
    /// to the uncached share; unknown splits retain null input semantics.
    /// </summary>
    private void RecordReviewUsage(TaskInfo task, ReviewAttemptDto review, Contract.ReviewReportRequest report)
    {
        if (_mutations is null || string.IsNullOrWhiteSpace(review.AttemptId)) return;
        var calls = BuildReviewUsageCalls(_pricing, review, report);
        if (calls.Count == 0) return;
        if (!_mutations.SetTokenReceiptEntriesOnFolder(
            task.FolderPath,
            ReviewParticipantPrefix + review.AttemptId,
            calls))
        {
            // The evidence worker retries I/O failures and leaves the
            // settlement journal unfinished until the receipt is durable.
            throw new IOException($"Failed to persist remote review usage receipt for {review.AttemptId}");
        }
    }

    internal static IReadOnlyList<TaskTokenCall> BuildReviewUsageCalls(ITokenPricing pricing,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report)
    {
        var host = review.Lease?.HostId ?? report.Environment.HostId;
        var calls = new List<TaskTokenCall>();
        var commandIndex = 0;
        var additionalCommands = report.Verdicts.Where(verdict => verdict.CarriedOverFrom is null)
            .Select(verdict => verdict.NonBlockingReview?.Command)
            .OfType<Contract.ReviewCommandEvidenceDto>();
        foreach (var command in report.Commands.Concat(additionalCommands).Where(command =>
                     Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)))
        {
            var usageIndex = commandIndex++;
            var rows = command.ModelUsage ?? [new Contract.ReviewModelUsageDto(
                command.Model, command.InputTokens, command.OutputTokens, command.CacheReadTokens,
                command.CacheCreationTokens, command.InputIncludesCached, command.PinnedModel,
                command.ModelMismatch, command.ModelSource ?? "legacy")];
            var rowIndex = 0;
            foreach (var usage in rows)
            {
                var modelIndex = rowIndex++;
                var total = usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens + usage.CacheCreationTokens;
                if (total <= 0) continue;
                // A requested fallback remains a pin, never an observed model or
                // evidence that the configured rate actually applied.
                var model = usage.ModelSource == "requested-fallback" ? null : ModelIdentity.StoredId(usage.Model);
                var cost = pricing.EstimateRecorded(
                    model, usage.InputTokens, usage.OutputTokens,
                    usage.CacheReadTokens, usage.CacheCreationTokens, command.FinishedAt,
                    usage.InputIncludesCached, normalization: null);
                calls.Add(new TaskTokenCall
                {
                    Ts = command.FinishedAt,
                    Model = model,
                    DisplayModel = ModelIdentity.Label(model),
                    PinnedModel = usage.PinnedModel ?? command.PinnedModel,
                    ModelMismatch = usage.ModelMismatch,
                    ThinkingLevel = string.IsNullOrWhiteSpace(command.ThinkingLevel) ? null : command.ThinkingLevel.Trim(),
                    CliType = command.CliType ?? CliFromExecutable(command.FileName),
                    Host = string.IsNullOrWhiteSpace(command.HostId) ? host : command.HostId,
                    ParticipantId = ReviewParticipantPrefix + review.AttemptId + ":step:" + command.StepId
                        + ":usage:" + review.AttemptId + ":" + usageIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ":" + modelIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    InputTokens = usage.InputTokens,
                    OutputTokens = usage.OutputTokens,
                    CacheReadTokens = usage.CacheReadTokens,
                    CacheCreationTokens = usage.CacheCreationTokens,
                    InputIncludesCached = usage.InputIncludesCached,
                    EstimatedApiCostUsd = cost.Total,
                    ModelPriced = cost.ModelKnown,
                });
            }
        }
        return calls;
    }

    internal static string? ObservedUsageModel(Contract.ReviewCommandEvidenceDto command)
    {
        // Model stays frozen for report admission. Usage rows carry the
        // observed identities used by receipt and aspect projections.
        if (command.ModelUsage is null) return command.Model;
        var models = command.ModelUsage
            .Select(row => row.ModelSource == "requested-fallback" ? null : row.Model)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return models.Length == 1 ? models[0] : null;
    }

    private static string? CliFromExecutable(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var name = Path.GetFileNameWithoutExtension(fileName.Trim()).ToLowerInvariant();
        return CliTypes.IsValid(name) ? CliTypes.Normalize(name) : null;
    }

    private void ProjectCarriedAspect(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewVerdictDto verdict,
        DateTime receivedAt,
        int pipelineAttempt)
    {
        var stepId = verdict.Aspect.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
            ? verdict.Aspect
            : $"aspect-{verdict.Aspect}";
        var passed = string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase);
        _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
        {
            StepId = stepId,
            Kind = StepKind.Aspect,
            Attempt = pipelineAttempt,
            Status = passed ? PipelineStepStatus.Passed : PipelineStepStatus.Failed,
            StartedAt = receivedAt,
            CompletedAt = receivedAt,
            DurationMs = 0,
            Reason = verdict.Summary,
            Verdict = verdict.Status,
            VerdictSummary = verdict.Summary,
            CarriedOverFrom = verdict.CarriedOverFrom,
            StillOpen = !passed,
            ExecutionLocation = "carried-over",
            ExecutionAttemptId = review.AttemptId,
        });
    }

    private void ProjectAspect(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewCommandEvidenceDto command,
        Contract.ReviewReportRequest report,
        DateTime receivedAt,
        int pipelineAttempt)
    {
        var aspectId = command.StepId.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
            ? command.StepId["aspect-".Length..]
            : command.Aspect;
        if (!AspectRunnerService.Catalogue.TryGetValue(aspectId, out var definition))
        {
            if (!string.Equals(aspectId, "deep-review", StringComparison.OrdinalIgnoreCase)) return;
            definition = DeepReviewDefinition;
        }
        var remoteVerdict = report.Verdicts.LastOrDefault(verdict =>
            string.Equals(verdict.Aspect, command.Aspect, StringComparison.OrdinalIgnoreCase));
        var status = remoteVerdict?.Status.ToLowerInvariant() switch
        {
            "pass" => AspectStatus.Pass,
            "block" or "blocked" or "fail" or "failed" or "infrastructure" => AspectStatus.Block,
            _ => AspectStatus.Concerns,
        };
        var response = ArtifactText(report.Artifacts, command.StdoutSha256);
        var summary = remoteVerdict?.Summary
                      ?? $"Remote aspect '{aspectId}' returned no structured summary.";
        var concernRound = ReviewConcernRoundStore.Read(task.FolderPath);
        var causedConcernRound = concernRound?.AspectIds.Contains(
            aspectId,
            StringComparer.OrdinalIgnoreCase) == true;
        var verdict = new AspectVerdict(
            aspectId,
            status,
            summary,
            string.IsNullOrWhiteSpace(response)
                ? $"_{summary}_\n"
                : $"## Model reply\n\n```\n{response.Trim()}\n```\n",
            status == AspectStatus.Pass ? null : $"{definition.ConcernNamespace}:concerns")
        {
            EvidenceChecked = remoteVerdict?.EvidenceChecked,
            Conditions = remoteVerdict?.Conditions,
            Pictures = remoteVerdict is null ? null : RemoteReviewReportEvidence.JudgedPictures(remoteVerdict),
        };
        var markdownName = $"aspect-{aspectId}.md";
        var jsonName = $"aspect-{aspectId}.json";
        File.WriteAllText(
            Path.Combine(task.FolderPath, markdownName),
            AspectVerdictParsing.RenderReport(verdict, receivedAt),
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(task.FolderPath, jsonName),
            AspectVerdictParsing.RenderJson(verdict, ObservedUsageModel(command), receivedAt),
            new UTF8Encoding(false));

        var duration = Math.Max(0, (long)(command.FinishedAt - command.StartedAt).TotalMilliseconds);
        var generation = new FileGenerationMeta
        {
            Kind = "aspect",
            Model = ObservedUsageModel(command),
            Cli = command.FileName,
            TokensIn = command.InputTokens,
            TokensOut = command.OutputTokens,
            CacheReadTokens = command.CacheReadTokens,
            CacheCreationTokens = command.CacheCreationTokens,
            StartedAt = command.StartedAt,
            EndedAt = command.FinishedAt,
            DurationMs = duration,
            StepId = command.StepId,
            HeadShaAfter = command.ExpectedResultSha,
        };
        _files.Upsert(task.FolderPath, generation with { File = markdownName });
        _files.Upsert(task.FolderPath, generation with { File = jsonName });
        _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
        {
            StepId = command.StepId,
            Kind = StepKind.Aspect,
            Attempt = pipelineAttempt,
            Model = ObservedUsageModel(command),
            ThinkingLevel = command.ThinkingLevel,
            ReviewedResultSha = command.ExpectedResultSha,
            StartedAt = command.StartedAt,
            CompletedAt = command.FinishedAt,
            DurationMs = duration,
            InputTokens = command.InputTokens,
            OutputTokens = command.OutputTokens,
            CacheReadTokens = command.CacheReadTokens,
            CacheCreationTokens = command.CacheCreationTokens,
            InputIncludesCached = command.InputIncludesCached,
            Verdict = AspectVerdictParsing.StatusToken(status),
            ReviewFindings = AspectStepStatus(command) == PipelineStepStatus.Failed ? null : status switch
            {
                AspectStatus.Block => new AgentStudio.Shared.ReviewFindingCounts(Blocker: 1),
                AspectStatus.Concerns => new AgentStudio.Shared.ReviewFindingCounts(Major: 1),
                _ => null,
            },
            ReviewCli = CliFromExecutable(command.FileName),
            ReviewedFileCount = report.Workspace.ReviewedPathCount,
            VerdictSummary = summary,
            EvidenceRef = markdownName,
            // Semantic concerns and blocks are successful aspect executions.
            // A command failure remains a failed pipeline step even though the
            // runner also supplies a semantic block verdict for fail-closed review.
            Status = AspectStepStatus(command),
            Reason = summary,
            FixedInRun = causedConcernRound && status == AspectStatus.Pass
                ? concernRound?.FixRunIndex
                : null,
            StillOpen = causedConcernRound && status != AspectStatus.Pass,
            ExecutionLocation = "remote",
            ExecutionHostId = review.Lease?.HostId ?? report.Environment.HostId,
            ExecutionExecutorId = review.Lease?.ExecutorId ?? report.ExecutorId,
            ExecutionAttemptId = review.AttemptId,
        });
    }

    internal static PipelineStepStatus AspectStepStatus(Contract.ReviewCommandEvidenceDto command)
        => Contract.ReviewFailureAttributionPolicy.Failed(command)
            ? PipelineStepStatus.Failed
            : PipelineStepStatus.Passed;

    private void ProjectReviewGrade(TaskInfo task, ReviewAttemptDto review,
        Contract.ReviewReportRequest report, DateTime receivedAt, int pipelineAttempt,
        TaskPipeline catalogue)
    {
        var agentCommands = report.Commands
            .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToArray();
        var first = agentCommands.MinBy(command => command.StartedAt);
        var last = agentCommands.MaxBy(command => command.FinishedAt);
        var passed = string.Equals(report.Outcome, "Pass", StringComparison.OrdinalIgnoreCase);
        var gradeVerdict = report.Outcome.Trim().ToLowerInvariant() switch
        {
            "productfailure" => "product-failure",
            "reviewinfra" => "review-infra",
            "integrationbranchdefect" => "integration-branch-defect",
            var value => value,
        };
        var logsDir = TaskPaths.LogsDir(task.FolderPath);
        var number = Directory.Exists(logsDir)
            ? Math.Max(1, Directory.EnumerateFiles(logsDir,
                "remote-review-settlement-*.json").Count())
            : 1;
        foreach (var stepId in new[] { PipelineCatalogue.CodeReviewGradeStepId,
                     PipelineCatalogue.OrchestratorDecisionStepId })
        {
            if (!catalogue.AllSteps.Any(step => step.Id == stepId)) continue;
            if (AlreadyProjected(task.FolderPath, stepId, review.AttemptId)) continue;
            _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
            {
                StepId = stepId,
                Kind = StepKind.Orchestrator,
                Attempt = pipelineAttempt,
                Status = passed ? PipelineStepStatus.Passed : PipelineStepStatus.Failed,
                StartedAt = first?.StartedAt ?? receivedAt,
                CompletedAt = receivedAt,
                DurationMs = first is null || last is null ? 0
                    : Math.Max(0, (long)(last.FinishedAt - first.StartedAt).TotalMilliseconds),
                CostBasis = StepCostBasis.Deterministic,
                TokenUsageSource = "Remote review grading policy; no model call",
                Model = null,
                ReviewCli = null,
                Verdict = gradeVerdict,
                VerdictSummary = report.Summary,
                Reason = $"Remote Review attempt {number}: {report.Summary ?? report.Outcome}",
                EvidenceRef = $"remote-review-grade-{review.AttemptId}.md",
                ExecutionLocation = "remote",
                ExecutionAttemptId = review.AttemptId,
                ReviewAttemptNumber = number,
            });
        }
    }

    private void ProjectSkippedAspects(TaskInfo task, ReviewAttemptDto review,
        Contract.ReviewReportRequest report, DateTime receivedAt, int pipelineAttempt)
    {
        foreach (var skipped in report.SkippedAspects ?? [])
        {
            var stepId = skipped.Aspect.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
                ? skipped.Aspect : $"aspect-{skipped.Aspect}";
            if (!AspectRunnerService.Catalogue.ContainsKey(
                    stepId.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
                        ? stepId["aspect-".Length..] : stepId)) continue;
            if (AlreadyProjected(task.FolderPath, stepId, review.AttemptId)) continue;
            _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
            {
                StepId = stepId, Kind = StepKind.Aspect, Attempt = pipelineAttempt,
                Status = PipelineStepStatus.Skipped, StartedAt = receivedAt,
                CompletedAt = receivedAt, Reason = skipped.Reason,
                ExecutionLocation = "remote", ExecutionAttemptId = review.AttemptId,
            });
        }
        var deferred = report.Verdicts.Any(verdict => verdict.Aspect == "build-tests"
            && verdict.Classification == "DeferredToBatch");
        if (!deferred && report.Commands.Any(command => command.Phase == "verification"
            && !Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))) return;
        if (AlreadyProjected(task.FolderPath, PipelineCatalogue.BuildTestGateStepId,
                review.AttemptId)) return;
        _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.BuildTestGateStepId, Kind = StepKind.Tool,
            Attempt = pipelineAttempt, Status = PipelineStepStatus.Skipped,
            StartedAt = receivedAt, CompletedAt = receivedAt,
            Verdict = deferred ? "deferred-to-batch" : "not-run",
            Reason = deferred ? "Build and tests deferred to the batch gate."
                : "This Remote Review did not run build or test commands.",
            ExecutionLocation = "batch", ExecutionAttemptId = review.AttemptId,
        });
    }

    private bool AlreadyProjected(string folder, string stepId, string reviewAttemptId)
        => _pipeline.Read(folder)?.Steps.Any(step => step.StepId == stepId
            && step.ExecutionAttemptId == reviewAttemptId
            && StepCostMeasurement.IsTerminal(step.Status)) == true;

    private void ProjectToolGate(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        string evidenceFile,
        DateTime receivedAt,
        int pipelineAttempt)
    {
        var tools = report.Commands
            .Where(command => command.Phase == "verification"
                              && !Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToArray();
        if (tools.Length == 0) return;
        var passed = tools.All(command => command.ExitCode == 0 && command.Signal is null);
        var citedProductFailure = tools.Any(command => command.Diagnosis?.ChargesCard == true
            || command.NewFailures is { Count: > 0 }
            || command.BaselineExitCode == 0 && command.ExitCode is > 0);
        var first = tools.MinBy(command => command.StartedAt)!;
        var last = tools.MaxBy(command => command.FinishedAt)!;
        _pipeline.RecordStep(task.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.BuildTestGateStepId,
            Kind = StepKind.Tool,
            Attempt = pipelineAttempt,
            ReviewedResultSha = first.ExpectedResultSha,
            Status = passed ? PipelineStepStatus.Passed : PipelineStepStatus.Failed,
            StartedAt = first.StartedAt,
            CompletedAt = receivedAt,
            DurationMs = Math.Max(0, (long)(last.FinishedAt - first.StartedAt).TotalMilliseconds),
            Reason = (passed
                ? $"{tools.Length} remote tool gate command(s) passed at the immutable Result-SHA."
                : "A remote tool gate command failed at the immutable Result-SHA.")
                + (review.Subject.Plan?.BuildTestDeferralDisabledReason is { } reason
                    ? $" Batch deferral disabled: {reason}" : string.Empty),
            Verdict = passed ? "pass" : "block",
            ReviewFindings = !passed && citedProductFailure
                && string.Equals(report.Outcome, "ProductFailure", StringComparison.OrdinalIgnoreCase)
                ? new AgentStudio.Shared.ReviewFindingCounts(Blocker: 1)
                : null,
            EvidenceRef = evidenceFile,
            ExecutionLocation = "remote",
            ExecutionHostId = review.Lease?.HostId ?? report.Environment.HostId,
            ExecutionExecutorId = review.Lease?.ExecutorId ?? report.ExecutorId,
            ExecutionAttemptId = review.AttemptId,
        });
    }

    private void ProjectTimeline(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        string evidenceFile,
        DateTime receivedAt)
    {
        var existing = _timeline.ReadAll(task.FolderPath)
            .Where(item => string.Equals(item.RunId, review.AttemptId, StringComparison.Ordinal))
            .Select(item => $"{item.Kind}:{Detail(item, "stepId")}")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var command in report.Commands)
        {
            var details = Details(review, report, command);
            var startedKey = $"{TimelineEventKinds.PostStepStarted}:{command.StepId}";
            if (existing.Add(startedKey))
            {
                _timeline.Append(task.FolderPath, new TimelineEvent
                {
                    Ts = command.StartedAt,
                    Kind = TimelineEventKinds.PostStepStarted,
                    Actor = TimelineActors.External,
                    Summary = $"Remote pipeline step started: {command.StepId}",
                    RunId = review.AttemptId,
                    PayloadRef = evidenceFile,
                    Details = details,
                });
            }

            var finishedKey = $"{TimelineEventKinds.PostStepFinished}:{command.StepId}";
            if (!existing.Add(finishedKey)) continue;
            _timeline.Append(task.FolderPath, new TimelineEvent
            {
                Ts = command.FinishedAt,
                Kind = TimelineEventKinds.PostStepFinished,
                Actor = TimelineActors.External,
                Summary = $"Remote pipeline step finished: {command.StepId}",
                RunId = review.AttemptId,
                PayloadRef = evidenceFile,
                Details = details,
            });
        }

        ProjectSupersededWorkerRelease(task, review, report, evidenceFile, receivedAt, existing);
        ProjectMissingContentVerdict(task, review, report, evidenceFile, receivedAt, existing);
    }

    /// <summary>
    /// AGT-4691: a review whose plan ran a content aspect without a verdict
    /// settled as review infrastructure. Name the missing aspect on the card
    /// so the operator sees why a review retry, not a coding run, is next.
    /// </summary>
    private void ProjectMissingContentVerdict(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        string evidenceFile,
        DateTime receivedAt,
        HashSet<string> existing)
    {
        if (!string.Equals(report.FailureClassification, Contract.ContentVerdictPolicy.MissingClassification,
                StringComparison.Ordinal)) return;
        if (!existing.Add($"{TimelineEventKinds.ReviewContentVerdictMissing}:")) return;
        var aspect = Contract.ContentVerdictPolicy.MissingPlannedVerdict(review.Subject.Plan, report.Verdicts)
            ?? review.Subject.Plan?.Commands.Select(command => command.Aspect)
                .FirstOrDefault(Contract.ContentVerdictPolicy.IsContentAspect)
            ?? Contract.ContentVerdictPolicy.RequirementFit;
        _timeline.Append(task.FolderPath, new TimelineEvent
        {
            Ts = receivedAt,
            Kind = TimelineEventKinds.ReviewContentVerdictMissing,
            Actor = TimelineActors.System,
            Summary = $"Review {review.AttemptId} returned no {aspect} verdict; settled as review infrastructure. "
                + "Retry the review to re-run the aspect; no coding run is needed.",
            RunId = review.AttemptId,
            PayloadRef = evidenceFile,
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["attemptId"] = review.AttemptId,
                ["aspect"] = aspect,
                ["failureClassification"] = Contract.ContentVerdictPolicy.MissingClassification,
                ["verdictAspects"] = string.Join(",", report.Verdicts.Select(verdict => verdict.Aspect)
                    .Distinct(StringComparer.OrdinalIgnoreCase)),
            },
        });
    }

    /// <summary>
    /// AGT-2863: name the build that actually graded this attempt when it is not
    /// the one the reporting daemon runs. A review-daemon restart adopts running
    /// workers rather than discarding their gate work, so a verdict can come from
    /// a superseded release. The verdict stands; the card just stops hiding it.
    /// </summary>
    private void ProjectSupersededWorkerRelease(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        string evidenceFile,
        DateTime receivedAt,
        HashSet<string> existing)
    {
        var worker = report.Environment.Worker;
        if (Contract.ReviewWorkerProvenancePolicy.SupersededNotice(worker) is not { } notice) return;
        if (!existing.Add($"{TimelineEventKinds.ReviewGradedBySupersededRelease}:")) return;

        _timeline.Append(task.FolderPath, new TimelineEvent
        {
            Ts = receivedAt,
            Kind = TimelineEventKinds.ReviewGradedBySupersededRelease,
            Actor = TimelineActors.External,
            Summary = $"Remote review {notice}",
            RunId = review.AttemptId,
            PayloadRef = evidenceFile,
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["attemptId"] = review.AttemptId,
                ["workerReleaseId"] = worker!.WorkerReleaseId,
                ["daemonReleaseId"] = worker.DaemonReleaseId,
                ["workerBinaryPath"] = worker.WorkerBinaryPath,
                ["fence"] = report.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
        });
    }

    private static Dictionary<string, string> Details(
        ReviewAttemptDto review,
        Contract.ReviewReportRequest report,
        Contract.ReviewCommandEvidenceDto command)
    {
        var hostId = review.Lease?.HostId ?? report.Environment.HostId;
        var executorId = review.Lease?.ExecutorId ?? report.ExecutorId;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stepId"] = command.StepId,
            ["pipelineStepId"] = Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                ? command.StepId
                : PipelineCatalogue.BuildTestGateStepId,
            ["executionKind"] = command.ExecutionKind,
            ["executionLocation"] = "remote",
            ["hostId"] = hostId,
            ["executorId"] = executorId,
            ["attemptId"] = review.AttemptId,
            ["leaseId"] = report.LeaseId,
            ["fence"] = report.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["resultSha"] = command.ExpectedResultSha,
            ["phase"] = command.Phase,
            ["status"] = command.ExitCode == 0 && command.Signal is null ? "passed" : "failed",
            ["durationMs"] = Math.Max(0, (long)(command.FinishedAt - command.StartedAt).TotalMilliseconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["model"] = ObservedUsageModel(command) ?? string.Empty,
            ["pinnedModel"] = command.PinnedModel ?? command.Model ?? string.Empty,
            ["modelMismatch"] = command.ModelMismatch ? "true" : "false",
            ["modelSource"] = command.ModelSource ?? "legacy",
            ["thinkingLevel"] = command.ThinkingLevel ?? string.Empty,
        };
    }

    private static string ArtifactText(
        IReadOnlyList<Contract.ReviewArtifactEvidenceDto> artifacts,
        string digest)
    {
        var artifact = artifacts.LastOrDefault(item =>
            string.Equals(item.Sha256, digest, StringComparison.OrdinalIgnoreCase));
        if (artifact?.ContentBase64 is null) return string.Empty;
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    private static string Detail(TimelineEvent item, string key)
        => item.Details is not null && item.Details.TryGetValue(key, out var value)
            ? value
            : string.Empty;
}
