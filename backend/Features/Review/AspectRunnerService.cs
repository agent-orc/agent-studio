using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// Runs the multi-aspect quality pass over a 4-auto-review job whose
/// agent reported <c>[[TASK_DONE]]</c>. Each aspect is a separate
/// fast-model call against a small, scoped prompt; each aspect writes
/// its own <c>aspect-{name}.md</c> into the job folder. The aggregate
/// verdict drives one of three lane decisions in the orchestrator:
///
/// <list type="bullet">
///   <item>any <c>block</c> → reissue back to <c>3-progress</c> with a
///         follow-up prompt summarising the per-aspect findings</item>
///   <item>no block but at least one <c>concerns</c> → accept-as-done
///         and hang <c>{namespace}:concerns</c> tags on the job for the
///         human-review lane</item>
///   <item>all <c>pass</c> → accept-as-done with no concern tags</item>
/// </list>
///
/// <para>
/// The pipeline never owns task state: it does not move the job lane or
/// re-issue a follow-up. It may resume terminal aspect evidence from the
/// current fenced pipeline attempt after a backend restart. Lane transitions
/// and attempt authority stay with the orchestrator and task state machine.
/// </para>
/// </summary>
public sealed partial class AspectRunnerService
{
    private static readonly AtomicJsonFileWriter CheckpointWriter = new();
    private readonly RuntimePromptService _prompts;
    private readonly ILogger<AspectRunnerService> _logger;
    private readonly IConfiguration? _configuration;
    private readonly StudioDecisionStore? _versions;

    /// <summary>
    /// CLI runner injection point. Tests substitute a deterministic stub
    /// keyed on the aspect name (passed as the first argument so the test
    /// can return a different reply per aspect without re-parsing the
    /// prompt). Production wires it onto <see cref="ICliOneShot"/> via the
    /// constructor; tests can still overwrite the property directly.
    /// </summary>
    public Func<string, string, string, string, TimeSpan, CancellationToken, Task<string>> CliRunner { get; set; }

    /// <summary>
    /// Backoff before the single environmental retry of an aspect whose reviewing
    /// CLI call died with no verdict (AGT-2021). Defaults to the AGT-1944
    /// environmental backoff; tests override it with a zero delay so the retry
    /// path runs instantly.
    /// </summary>
    public Func<int, TimeSpan> VerdictRetryBackoff { get; set; } = PostProcessingOutcomeTaxonomy.RetryBackoff;

    private readonly AdHocUsageRecorder? _usage;
    private readonly CliOneShotRegistry? _oneShotRegistry;
    private readonly PipelineExecutionLog? _pipelineLog;
    private readonly FileGenerationIndex? _fileGenerationIndex;

    public AspectRunnerService(
        RuntimePromptService prompts,
        ILogger<AspectRunnerService> logger,
        AdHocUsageRecorder? usage = null,
        CliOneShotRegistry? oneShotRegistry = null,
        PipelineExecutionLog? pipelineLog = null,
        FileGenerationIndex? fileGenerationIndex = null,
        IConfiguration? configuration = null,
        DesignReviewDecisions? designDecisions = null,
        StudioDecisionStore? versions = null)
    {
        _prompts = prompts;
        _logger = logger;
        _usage = usage;
        _oneShotRegistry = oneShotRegistry;
        _pipelineLog = pipelineLog;
        _fileGenerationIndex = fileGenerationIndex;
        _configuration = configuration;
        DesignDecisions = designDecisions;
        _versions = versions;
        CliRunner = DefaultRunCliAsync;
    }

    internal async Task<string> RunViaOneShotAsync(string aspectId, string cli, string model, string prompt,
        string? thinkingLevel, TimeSpan timeout, string jobFolderPath, string project, string jobId,
        CancellationToken ct, string? repositoryPath = null, LocalVisualScreenshotEvidence.Selection? visualEvidence = null)
    {
        IReadOnlyList<CliOneShotImage>? Attachments() => aspectId == "visual-review"
            ? LocalVisualScreenshotEvidence.Images(visualEvidence ?? LocalVisualScreenshotEvidence.Select(
                jobFolderPath, repositoryPath, _pipelineLog?.Read(jobFolderPath)?.StartedAt), repositoryPath)
            : null;

        var oneShot = _oneShotRegistry?.Get(cli);
        if (oneShot == null)
        {
            var direct = _oneShotRegistry?.SelectDirect(new CliOneShotRequest(cli, model, prompt)
            {
                ThinkingLevel = thinkingLevel,
                Source = $"aspect-{aspectId}",
                StepId = $"aspect-{aspectId}",
                Project = project,
                JobId = jobId,
            });
            if (direct is { Admission.ShouldLaunch: false })
            {
                var now = DateTime.UtcNow;
                var deferred = CliOneShotResult.SpawnFailure(
                    $"[quota-deferred] {direct.Admission.Reason}", now, now) with
                {
                    QuotaAdmission = direct.Admission,
                    EffectiveCliType = direct.Admission.CliType,
                    EffectiveModel = direct.Admission.Model,
                    EffectiveThinkingLevel = direct.Admission.ThinkingLevel,
                    QuotaDeferred = true,
                };
                return CliOneShotCompatibility.ToClaudeResultEnvelope(deferred, model);
            }
            var admitted = direct?.Admission;
            if (admitted is not null && !string.Equals(admitted.CliType, cli, StringComparison.OrdinalIgnoreCase))
            {
                var selected = await _oneShotRegistry!.RunSelectedAsync(new CliOneShotRequest(
                    admitted.CliType, admitted.Model ?? model, prompt)
                {
                    InlineImages = Attachments(),
                    ThinkingLevel = admitted.ThinkingLevel,
                    Timeout = timeout,
                    Source = AdHocUsageSources.ReviewDecision,
                    RecordUsage = false,
                    JobFolderPath = jobFolderPath,
                    StepId = $"aspect-{aspectId}",
                    Project = project,
                    JobId = jobId,
                }, ct);
                return CliOneShotCompatibility.ToClaudeResultEnvelope(selected, admitted.Model);
            }
            return await CliRunner(aspectId, admitted?.CliType ?? cli,
                admitted?.Model ?? model, prompt, timeout, ct);
        }

        var result = await oneShot.RunAsync(new CliOneShotRequest(
            CliType: cli,
            Model: model,
            Prompt: prompt)
        {
            InlineImages = Attachments(),
            ThinkingLevel = thinkingLevel,
            Timeout = timeout,
            Source = AdHocUsageSources.ReviewDecision,
            RecordUsage = false, // RunAsync caller (this service) records via AdHocClaudeInvoker.Record below
            // Raw-prompt capture: the central dispatch decorator writes the
            // final prompt to .metadata/prompts.jsonl keyed on this step id.
            JobFolderPath = jobFolderPath,
            StepId = $"aspect-{aspectId}",
            Project = project,
            JobId = jobId,
            TemplateRef = Catalogue.TryGetValue(aspectId, out var def) ? def.PromptTemplate : null,
        }, ct);

        if (!result.Ok)
        {
            _logger.LogWarning(
                "Aspect '{AspectId}' CLI call failed: exit={ExitCode} duration={Duration}ms error={Error}",
                aspectId, result.ExitCode, result.Duration.TotalMilliseconds, result.Error);
        }
        // Keep the legacy runner seam stable: its caller expects a Claude-style
        // result envelope so it can reuse ParseOrFallback and usage recording.
        return CliOneShotCompatibility.ToClaudeResultEnvelope(result, model);
    }

    /// <summary>
    /// Static catalogue of the aspects ADR-0025 ships in slice 1, mapping
    /// each id to the namespace used for its concerns tag. The orchestrator
    /// resolves which subset to run via the <c>ReviewDecisionOrchestrator:AspectRunners</c>
    /// configuration array; everything in that array must appear here.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, AspectDefinition> Catalogue =
        new Dictionary<string, AspectDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["requirement-fit"] = new AspectDefinition(
                Id: "requirement-fit",
                ConcernNamespace: "requirement",
                PromptTemplate: "review-aspect-requirement-fit.md",
                Title: "Requirement fit",
                FallbackSystem: "Does the change solve the task's acceptance criteria? Block clear goal misses, redundant already-done work, or half-finished placeholders."),
            ["code-quality"] = new AspectDefinition(
                Id: "code-quality",
                ConcernNamespace: "quality",
                PromptTemplate: "review-aspect-code-quality.md",
                Title: "Code quality",
                FallbackSystem: "Look at the diff and changed-file list. Are there regressions, broken types, redundant unused implementations, or half-finished/stubbed paths visible in the changed files?"),
            ["documentation-impact"] = new AspectDefinition(
                Id: "documentation-impact",
                ConcernNamespace: "docs",
                PromptTemplate: "review-aspect-documentation-impact.md",
                Title: "Documentation impact",
                FallbackSystem: "Does the change require an update to AGENTS.md / ROADMAP / ADRs / cli-skills / docs/start/README.md? Are those updated?"),
            ["tests-and-evidence"] = new AspectDefinition(
                Id: "tests-and-evidence",
                ConcernNamespace: "quality",
                PromptTemplate: "review-aspect-tests-and-evidence.md",
                Title: "Tests and evidence",
                FallbackSystem: "Did the agent ship tests that fail before the change and pass after? Is screenshot/log evidence present where AGENTS.md requires it?"),
            ["visual-review"] = new AspectDefinition(
                Id: "visual-review",
                ConcernNamespace: "visual",
                PromptTemplate: "review-aspect-visual-review.md",
                Title: "Visual review",
                FallbackSystem: "Inspect the delivered screenshots for layout, spacing, separation, alignment, and contrast. Name each screenshot and region in a finding. A frontend template or style change without screenshots is a concern.")
        };

    /// <summary>
    /// Run every configured aspect against the job, write the aspect MDs
    /// into the job folder, and return the per-aspect verdicts so the
    /// caller can decide reissue / accept / accept-with-concerns.
    ///
    /// <para>
    /// Aspects run in parallel: each is an independent CLI call with no
    /// shared state, so the wall-clock cost drops from sum-of-aspects to
    /// max-of-aspects. A <see cref="SemaphoreSlim"/> caps the fan-out so
    /// a misconfigured catalogue cannot exhaust the CLI quota in one
    /// tick. When a <see cref="PipelineExecutionLog"/> is wired, each
    /// step's start / outcome / tokens are recorded into
    /// <c>pipeline-execution.json</c> in the job folder for the Overview
    /// pipeline view to consume.
    /// </para>
    ///
    /// <para>
    /// Verdicts in the returned report are sorted to match the input
    /// <paramref name="aspects"/> order so downstream consumers see
    /// deterministic ordering regardless of which task finished first.
    /// </para>
    /// </summary>
    public async Task<AspectRunReport> RunAsync(
        AspectRunInputs inputs,
        IReadOnlyList<string> aspects,
        string cliBinary,
        string model,
        TimeSpan perAspectTimeout,
        CancellationToken ct,
        Func<string, string>? modelForAspect = null,
        Func<string, string?>? thinkingLevelForAspect = null,
        Func<string, string?>? promptForAspect = null,
        Func<string, string?>? cliForAspect = null,
        Func<string, string?>? modelSourceForAspect = null)
    {
        var now = DateTime.UtcNow;

        // Resolve definitions up-front; unknown ids are skipped silently
        // so the input list can carry config typos without crashing the
        // run (existing behaviour, covered by AspectRunnerTests).
        var resolved = new List<(int Index, string AspectId, AspectDefinition Def)>();
        for (var i = 0; i < aspects.Count; i++)
        {
            var aspectId = aspects[i];
            if (!Catalogue.TryGetValue(aspectId, out var def))
            {
                _logger.LogWarning("Unknown aspect '{AspectId}'; skipping", aspectId);
                continue;
            }
            resolved.Add((i, aspectId, def));
        }
        if (resolved.Count == 0) return AspectRunReport.From(Array.Empty<AspectVerdict>());

        // A replacement backend resumes the same open pipeline attempt. Reuse
        // only verdict artifacts fenced by a terminal step in that attempt;
        // an artifact left by an older attempt is never sufficient on its own.
        var checkpointed = new List<(int Index, AspectVerdict Verdict)>();
        var pending = new List<(int Index, string AspectId, AspectDefinition Def)>();
        foreach (var entry in resolved)
        {
            var verdict = TryReadRestartCheckpoint(inputs, entry.Def, ct);
            if (verdict is null) pending.Add(entry);
            else checkpointed.Add((entry.Index, verdict));
        }

        if (pending.Count == 0)
        {
            return AspectRunReport.From(
                checkpointed.OrderBy(item => item.Index).Select(item => item.Verdict).ToList());
        }

        // Bounded parallel fan-out. The catalogue may contain more than four
        // aspects, so a future addition still has
        // aspects gets a real ceiling instead of unbounded WhenAll.
        var maxParallel = Math.Min(pending.Count, 4);
        using var gate = new SemaphoreSlim(maxParallel, maxParallel);

        var tasks = pending
            .Select(entry =>
            {
                // Per-step model routing: the orchestrator hands us a
                // resolver keyed on the aspect id (aspect-{id}); a null
                // resolver or a null reply means "use the run-wide model".
                var stepModel = modelForAspect?.Invoke(entry.Def.Id);
                if (string.IsNullOrWhiteSpace(stepModel)) stepModel = model;
                var stepThinkingLevel = thinkingLevelForAspect?.Invoke(entry.Def.Id);
                var stepPrompt = promptForAspect?.Invoke(entry.Def.Id);
                var stepCli = cliForAspect?.Invoke(entry.Def.Id);
                if (string.IsNullOrWhiteSpace(stepCli)) stepCli = cliBinary;
                // Without a per-aspect resolver the run-wide model comes from
                // host configuration (ReviewDecisionOrchestrator:AspectModel).
                var stepModelSource = modelSourceForAspect?.Invoke(entry.Def.Id) ?? "config";
                return RunOneAspectAsync(entry.Index, entry.Def, inputs, stepCli, stepModel, stepThinkingLevel,
                    stepPrompt, perAspectTimeout, gate, now, ct, stepModelSource);
            })
            .ToArray();

        var perIndex = await Task.WhenAll(tasks);

        // Re-sort to match the requested aspect order; WhenAll's array is
        // already index-aligned (Select preserved order), but a future
        // refactor to per-completion writing would still get deterministic
        // output via the explicit index sort.
        var verdicts = checkpointed
            .Concat(perIndex)
            .OrderBy(r => r.Index)
            .Select(r => r.Verdict)
            .ToList();

        return AspectRunReport.From(verdicts);
    }

    private AspectVerdict? TryReadRestartCheckpoint(
        AspectRunInputs inputs,
        AspectDefinition definition,
        CancellationToken ct)
    {
        var jobFolderPath = inputs.JobFolderPath;
        var step = _pipelineLog?.ReadRestartCheckpoint(
            jobFolderPath,
            $"aspect-{definition.Id}");
        if (step is null) return null;

        var path = Path.Combine(jobFolderPath, $"aspect-{definition.Id}.json");
        AspectDocument? document;
        try
        {
            document = AspectVerdictParsing.TryParseJson(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A terminal step exists. Defer the review until its verdict can be read.
            throw new AspectCheckpointReadException(definition.Id, ex);
        }
        if (document is null
            || !string.Equals(document.Aspect, definition.Id, StringComparison.OrdinalIgnoreCase)
            || AspectVerdictParsing.ParseStatusToken(document.Status) is not { } status)
            return null;

        var missing = document.Missing;
        if (missing is null)
        {
            // Legacy checkpoints may retain the gap only in the original structured marker.
            AspectVerdictParsing.ParseVerdict(document.Details, out var marker);
            missing = marker?.Missing;
        }

        var finding = NormalizeLocalCitation(new ReviewVerdictDto(
            definition.Id, AspectVerdictParsing.StatusToken(status),
            document.ReviewClassification ?? "local-aspect",
            document.Summary, document.EvidenceChecked, missing), inputs.ChangedPaths);
        var downgraded = status == AspectStatus.Block && ReviewGradingPolicy.IsConcernToken(finding.Status);
        var verdict = new AspectVerdict(
            definition.Id,
            downgraded ? AspectStatus.Concerns : status,
            finding.Summary,
            document.Details,
            document.Tag ?? (downgraded ? $"{definition.ConcernNamespace}:concerns" : null))
        {
            IsInfraFailure = string.Equals(step.Verdict, "environmental", StringComparison.OrdinalIgnoreCase),
            EvidenceChecked = finding.EvidenceChecked,
            Missing = finding.Missing,
            ReviewClassification = downgraded ? finding.Classification : document.ReviewClassification,
            Conditions = document.Conditions,
        };

        if (downgraded || verdict.Missing != document.Missing)
        {
            ct.ThrowIfCancellationRequested();
            // Publish the Markdown first. If either write fails, the verdict
            // never reaches routing and the original JSON can drive the repair again.
            if (downgraded)
                CheckpointWriter.ReplaceExisting(Path.ChangeExtension(path, ".md"),
                    AspectVerdictParsing.RenderReport(verdict, document.CreatedAt));
            CheckpointWriter.ReplaceExisting(path, AspectVerdictParsing.RenderJson(document with
            {
                Status = AspectVerdictParsing.StatusToken(verdict.Status),
                Summary = verdict.Summary,
                Tag = verdict.ConcernTagId,
                Missing = verdict.Missing,
                ReviewClassification = verdict.ReviewClassification,
            }));
        }

        // The JSON can already be repaired if the previous host stopped before
        // updating the pipeline row. Use the original step identity and cost.
        if (verdict.ReviewClassification is ReviewVerdictCitationPolicy.BlockWithoutCitation
                or ReviewDiffEvidencePolicy.ConcernClassification
            && verdict.Status == AspectStatus.Concerns && ReviewGradingPolicy.IsBlockingToken(step.Verdict))
        {
            _pipelineLog!.RecordStep(jobFolderPath, step with
            {
                Verdict = "concerns",
                VerdictSummary = verdict.Summary,
                ReviewFindings = new AgentStudio.Shared.ReviewFindingCounts(Major: 1),
            });
            if (_pipelineLog.ReadRestartCheckpoint(jobFolderPath, step.StepId) is not { Verdict: "concerns" })
                throw new IOException($"Could not record repaired aspect checkpoint for {definition.Id}.");
        }

        return verdict;
    }

    private async Task<(int Index, AspectVerdict Verdict)> RunOneAspectAsync(
        int index,
        AspectDefinition def,
        AspectRunInputs inputs,
        string cliBinary,
        string model,
        string? thinkingLevel,
        string? promptOverride,
        TimeSpan perAspectTimeout,
        SemaphoreSlim gate,
        DateTime now,
        CancellationToken ct,
        string? modelSource = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            var pipelineStepId = $"aspect-{def.Id}";
            var startedAt = DateTime.UtcNow;
            _pipelineLog?.RecordStep(inputs.JobFolderPath, new PipelineStepExecution
            {
                StepId = pipelineStepId,
                Kind = StepKind.Aspect,
                Model = model,
                ThinkingLevel = thinkingLevel,
                ModelSource = modelSource,
                Status = PipelineStepStatus.Running,
                StartedAt = startedAt,
            });

            var prompt = BuildAspectPrompt(
                def,
                inputs,
                model,
                promptOverride,
                pipelineStepId);
            var reviewAttempt = inputs.ReviewAttemptId ?? Guid.NewGuid().ToString("N");
            LocalVisualScreenshotEvidence.Selection? visualEvidence = null;
            string? visualBasePrompt = null;
            string? firstResponse = null;
            ReviewVerdictDto? firstVisual = null;
            var secondPassJudged = false;
            if (def.Id == "visual-review")
            {
                CaptureVisualReviewVersions(inputs.Project, inputs.JobId, reviewAttempt,
                    inputs.RepositoryPath, "HEAD", cliBinary, model, thinkingLevel);
                visualEvidence = LocalVisualScreenshotEvidence.Select(inputs.JobFolderPath, inputs.RepositoryPath,
                    _pipelineLog?.Read(inputs.JobFolderPath)?.StartedAt,
                    LocalVisualScreenshotEvidence.ReadDesign(inputs.JobFolderPath) ?? CardDesignReference.Parse(inputs.TaskBody));
                if (inputs.ChangedPaths is not null)
                    prompt += "\n## Changed files at the reviewed result\n"
                              + (inputs.ChangedPaths.Count == 0
                                  ? "No changed files."
                                  : string.Join("\n", inputs.ChangedPaths));
                visualBasePrompt = prompt;
                prompt += LocalVisualScreenshotEvidence.PromptSection(inputs.JobFolderPath, inputs.RepositoryPath, visualEvidence)
                    + VisualReviewEvidence.CoverageInstructions;
            }
            var callEvidence = visualEvidence;
            long firstDurationMs = 0;
            var skillPrompt = IncludeReviewSkills(prompt, def.Id,
                def.Id is "code-quality" or "visual-review" ? ReadReviewSkillReceipt(inputs.JobFolderPath) : null);
            prompt = skillPrompt.Prompt;
            CaptureReviewSkillVersions(inputs.Project, inputs.JobId, reviewAttempt,
                def.Id, cliBinary, model, thinkingLevel, skillPrompt.Versions);
            string response;
            OrchestratorTokenUsage? callUsage = null;
            long durationMs = 0;
            var ok = true;
            AspectVerdict verdict;

            // Retry every missing or unparseable aspect verdict exactly once.
            // A second non-empty but malformed reply is surfaced as
            // review:unparseable; a second empty/dead reply is infrastructure.
            var envRetries = 0;
            // One repetition asks a content block for the text and file it did not name.
            (ReviewVerdictDto Finding, string Response)? contentClaim = null;
            // A verdict retry is a second paid call; the step row carries the
            // sum of every call so the ledger does not drop the first one.
            long spentInput = 0, spentOutput = 0, spentCacheRead = 0, spentCacheCreation = 0;
            while (true)
            {
                var deferredReason = (string?)null;
                (response, ok, callUsage, durationMs, deferredReason) =
                    await InvokeAspectCliAsync(def, inputs, cliBinary, model, thinkingLevel, prompt,
                        perAspectTimeout, ct, callEvidence);
                if (visualEvidence?.Next is not null)
                    _logger.LogInformation("Visual review pass {Pass} input tokens {InputTokens}",
                        firstVisual is null ? 1 : 2, callUsage?.InputTokens);
                spentInput += callUsage?.InputTokens ?? 0;
                spentOutput += callUsage?.OutputTokens ?? 0;
                spentCacheRead += callUsage?.CacheReadTokens ?? 0;
                spentCacheCreation += callUsage?.CacheCreationTokens ?? 0;

                if (deferredReason is not null && firstVisual is null)
                {
                    _pipelineLog?.RecordStep(inputs.JobFolderPath, new PipelineStepExecution
                    {
                        StepId = pipelineStepId,
                        Kind = StepKind.Aspect,
                        Model = model,
                        ThinkingLevel = thinkingLevel,
                        Status = PipelineStepStatus.Pending,
                        Reason = deferredReason,
                    });
                    var hostWaiting = deferredReason.StartsWith("waiting for a host with ", StringComparison.Ordinal);
                    return (index, new AspectVerdict(def.Id, AspectStatus.Pass,
                        hostWaiting ? deferredReason : "Waiting for quota reset", string.Empty, null)
                    {
                        IsQuotaDeferred = !hostWaiting,
                        IsHostWaiting = hostWaiting,
                    });
                }

                var finding = TryReadFinding(def, response, prompt, inputs.ChangedPaths);
                if (firstVisual is not null)
                {
                    secondPassJudged = ok && finding is not null;
                    finding = VisualReviewEvidence.Combine(firstVisual, ok ? finding : null);
                    ok = true;
                    durationMs += firstDurationMs;
                    response = firstResponse + "\n\n## Second visual pass\n\n" + response;
                }
                else if (ok && finding is not null && visualEvidence?.Next is { } next)
                {
                    firstVisual = finding;
                    firstDurationMs = durationMs;
                    firstResponse = response;
                    callEvidence = next;
                    prompt = visualBasePrompt + LocalVisualScreenshotEvidence.PromptSection(
                        inputs.JobFolderPath, inputs.RepositoryPath, next) + VisualReviewEvidence.FollowUp(finding);
                    prompt = IncludeReviewSkills(prompt, def.Id, ReadReviewSkillReceipt(inputs.JobFolderPath)).Prompt;
                    continue;
                }
                if (contentClaim is { } claim)
                {
                    // A reviewer that could not run named nothing and withdrew nothing: its first verdict stands.
                    var repeated = ok && !string.IsNullOrWhiteSpace(response);
                    response = $"{claim.Response}\n\n---\n\nRepeated because the block named no exact text and file:\n\n{response}";
                    finding = repeated ? ReviewContentClaimPolicy.SettleRepetition(claim.Finding, finding) : claim.Finding;
                    ok = true;
                }
                else if (finding is not null && !inputs.IsReportReview && ReviewContentClaimPolicy.NeedsItems(finding))
                {
                    contentClaim = (finding, response);
                    prompt += ReviewContentClaimPolicy.RepetitionRequest(finding);
                    continue;
                }
                if (finding is not null)
                {
                    verdict = BuildVerdict(def, response,
                        ReviewConditionCheck.Apply(ReviewContentClaimCheck.Apply(finding, inputs), inputs)) with
                    {
                        Pictures = visualEvidence?.Judged(inputs.JobFolderPath, secondPassJudged),
                    };
                    break;
                }

                var decision = PostProcessingOutcomeTaxonomy.DecidePostStepVerdictRetry(envRetries);
                if (decision.Action != EnvironmentalRetryAction.RetryWithBackoff)
                {
                    // Retry budget spent: the reviewer died twice. Record it as an
                    // environmental InfraCrash, never the card's unfinished work.
                    if (ok && !string.IsNullOrWhiteSpace(response))
                    {
                        verdict = BuildUnparseableVerdict(def, response);
                        _logger.LogWarning(
                            "Aspect runner '{AspectId}' returned an unparseable verdict twice for {Project}/{JobId}; surfacing review:unparseable.",
                            def.Id, inputs.Project, inputs.JobId);
                    }
                    else
                    {
                        verdict = BuildInfraFailureVerdict(def, envRetries);
                        _logger.LogWarning(
                            "Aspect runner '{AspectId}' produced no verdict for {Project}/{JobId} even after {Retries} environmental retry; recording InfraCrash flagged environmental (AGT-2021).",
                            def.Id, inputs.Project, inputs.JobId, envRetries);
                    }
                    break;
                }

                envRetries = decision.Attempt;
                var backoff = VerdictRetryBackoff(envRetries);
                _logger.LogWarning(
                    "Aspect runner '{AspectId}' produced no verdict for {Project}/{JobId} (environmental infra fault, ok={Ok}); {Reason} (backoff {Backoff})",
                    def.Id, inputs.Project, inputs.JobId, ok, decision.Reason, backoff);
                if (backoff > TimeSpan.Zero)
                {
                    try { await Task.Delay(backoff, ct); }
                    catch (OperationCanceledException)
                    {
                        verdict = BuildInfraFailureVerdict(def, envRetries);
                        break;
                    }
                }
            }

            if (skillPrompt.Versions.Count > 0 && !verdict.IsInfraFailure)
                RecordReviewSkillFindings(inputs.Project, inputs.JobId, inputs.JobId, reviewAttempt, def.Id,
                    AgentStudio.TaskServer.Contracts.ReviewFindingIdentity.ReadSkillFindings(response));

            // A call without a readable answer judged no picture (AGT-5869).
            if (visualEvidence is not null && verdict.Pictures is null) verdict = verdict with { Pictures = [] };

            if (visualEvidence is { Delivered.Length: 0 }
                && verdict.Status != AspectStatus.Block)
            {
                var changedVisual = (inputs.ChangedPaths
                        ?? Regex.Matches(inputs.DiffSummary,
                                @"frontend/[A-Za-z0-9_./-]+\.(?:html|scss|css)", RegexOptions.IgnoreCase)
                            .Select(match => match.Value)
                            .ToArray())
                    .Where(path => AgentStudio.TaskServer.Contracts.VisualReviewEvidence.IsFrontendVisualChange([path]))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (changedVisual.Length > 0)
                    verdict = verdict with
                    {
                        Status = AspectStatus.Concerns,
                        Summary = "Frontend template or style changed without readable screenshot evidence.",
                        Body = $"Checked: {string.Join(", ", changedVisual)}. Missing: delivered after screenshots under results/.",
                        ConcernTagId = "visual:concerns",
                        EvidenceChecked = string.Join(", ", changedVisual),
                        Missing = "Delivered after screenshots under results/.",
                    };
            }

            if (visualEvidence?.Comparison is { Concerns.Count: > 0 } comparison && !verdict.IsInfraFailure)
            {
                var finding = comparison.Enforce(new ReviewVerdictDto(def.Id, AspectVerdictParsing.StatusToken(verdict.Status),
                    "visual", verdict.Summary, verdict.EvidenceChecked, verdict.Missing));
                verdict = verdict with
                {
                    Status = verdict.Status == AspectStatus.Block ? AspectStatus.Block : AspectStatus.Concerns,
                    Summary = finding.Summary,
                    Body = string.Join("\n", comparison.Concerns) + "\n" + verdict.Body,
                    ConcernTagId = verdict.ConcernTagId ?? "visual:concerns",
                    Missing = finding.Missing,
                };
            }

            try
            {
                var resolvedModel = callUsage?.Model ?? model;
                var endedAt = DateTime.UtcNow;
                var genMeta = new FileGenerationMeta
                {
                    File = string.Empty, // set per artefact below
                    Kind = "aspect",
                    Model = resolvedModel,
                    Cli = cliBinary,
                    TokensIn = spentInput,
                    TokensOut = spentOutput,
                    TokensTotal = spentInput + spentOutput + spentCacheRead + spentCacheCreation,
                    StartedAt = startedAt,
                    EndedAt = endedAt,
                    DurationMs = durationMs > 0 ? durationMs : (long)(endedAt - startedAt).TotalMilliseconds,
                    StepId = pipelineStepId,
                };

                // Human-readable markdown twin: unchanged, so every existing
                // reader (AspectConcernReader, orchestrator tag routing, the
                // legacy Files-tab markdown path) keeps working untouched.
                var report = AspectVerdictParsing.RenderReport(verdict, now);
                var mdName = $"aspect-{def.Id}.md";
                await File.WriteAllTextAsync(Path.Combine(inputs.JobFolderPath, mdName), report, ct);
                _fileGenerationIndex?.Upsert(inputs.JobFolderPath, genMeta with { File = mdName });

                // Structured JSON is the source of truth for two renderings
                // (concept doc §5). Strictly additive: the Files tab prefers it
                // and suppresses the markdown twin from the list, but the twin
                // stays on disk for backend readers and older UIs.
                var jsonBody = AspectVerdictParsing.RenderJson(verdict, resolvedModel, now,
                    skillPrompt.Omission is { } omission ? new Dictionary<string, string> { ["skillOmission"] = omission } : null);
                var jsonName = $"aspect-{def.Id}.json";
                await File.WriteAllTextAsync(Path.Combine(inputs.JobFolderPath, jsonName), jsonBody, ct);
                _fileGenerationIndex?.Upsert(inputs.JobFolderPath, genMeta with { File = jsonName });
                if (def.Id == "requirement-fit")
                {
                    var briefVersion = inputs.ContentBriefVersion
                        ?? AgentStudio.Tasks.CompletionContentEvidence.ReadLocalRunVersion(inputs.JobFolderPath);
                    AgentStudio.Tasks.CompletionContentEvidence.WriteLocalContext(
                        inputs.JobFolderPath, briefVersion, inputs.ContentRunAttemptId, endedAt);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Aspect runner '{AspectId}' failed to write aspect artefacts for {JobId}",
                    def.Id, inputs.JobId);
            }

            var completedAt = DateTime.UtcNow;
            _pipelineLog?.RecordStep(inputs.JobFolderPath, new PipelineStepExecution
            {
                StepId = pipelineStepId,
                Kind = StepKind.Aspect,
                Model = callUsage?.Model ?? model,
                ThinkingLevel = callUsage?.ThinkingLevel ?? thinkingLevel,
                ReviewedResultSha = inputs.ReviewedResultSha,
                ExecutionAttemptId = inputs.ReviewRoundId,
                ModelSource = modelSource,
                EvidenceRef = $"aspect-{def.Id}.md",
                // An infra crash (dead reviewer, no verdict after the retry) is a
                // Failed step flagged environmental so a reviewer never reads it as
                // a failed change; a healthy run is Passed, a soft CLI error is
                // Failed. See BuildInfraFailureVerdict.
                Status = verdict.IsInfraFailure || !ok ? PipelineStepStatus.Failed : PipelineStepStatus.Passed,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                DurationMs = durationMs > 0 ? durationMs : (long)(completedAt - startedAt).TotalMilliseconds,
                InputTokens = spentInput,
                OutputTokens = spentOutput,
                CacheReadTokens = spentCacheRead,
                CacheCreationTokens = spentCacheCreation,
                InputIncludesCached = callUsage?.InputIncludesCached,
                Verdict = verdict.IsInfraFailure ? "environmental" : AspectVerdictParsing.StatusToken(verdict.Status),
                ReviewFindings = verdict.IsInfraFailure ? null : verdict.Status switch
                {
                    AspectStatus.Block => new AgentStudio.Shared.ReviewFindingCounts(Blocker: 1),
                    AspectStatus.Concerns => new AgentStudio.Shared.ReviewFindingCounts(Major: 1),
                    _ => new AgentStudio.Shared.ReviewFindingCounts(),
                },
                ReviewCli = cliBinary,
                Reason = verdict.IsInfraFailure
                    ? "aspect-runner-infra-crash"
                    : ok ? null : "aspect-runner-exception",
            });

            return (index, verdict);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Compose the per-aspect prompt by rendering the aspect's runtime
    /// template with the standard variables. Falls back to a minimal
    /// inline prompt if the template is missing so the pipeline still
    /// produces a verdict (the missing template surfaces as a build /
    /// startup smell, not as a quiet "no-op" run).
    /// </summary>
    internal string BuildAspectPrompt(
        AspectDefinition def,
        AspectRunInputs inputs,
        string model,
        string? promptOverride = null,
        string? pipelineStepId = null,
        IReadOnlyDictionary<string, string?>? extraValues = null)
    {
        if (!string.IsNullOrWhiteSpace(promptOverride))
        {
            var overridden = _prompts.UseProjectOverride(
                def.PromptTemplate,
                promptOverride,
                new PromptCallContext(
                    inputs.Project,
                    pipelineStepId ?? $"aspect-{def.Id}",
                    model));
            return inputs.IsReportReview ? overridden + "\n\n" + BuildReportReviewEvidence(inputs) : overridden;
        }
        var values = new Dictionary<string, string?>
        {
            ["project"] = inputs.Project,
            ["job_id"] = inputs.JobId,
            ["job_title"] = inputs.JobTitle,
            ["aspect_title"] = def.Title,
            ["aspect_namespace"] = def.ConcernNamespace,
            ["task_body"] = inputs.TaskBody,
            ["acceptance_scope"] = string.IsNullOrWhiteSpace(inputs.AcceptanceScope)
                ? RequirementAcceptanceScope.Describe(null, inputs.TaskBody)
                : inputs.AcceptanceScope,
            ["acceptance_conditions"] = ReviewConditionCheck.Numbered(inputs),
            ["recent_log"] = inputs.RecentLog,
            ["diff_summary"] = inputs.DiffSummary,
            ["status_summary"] = inputs.StatusSummary,
            ["status_report_note"] = inputs.StatusReportNote,
            ["results_inventory"] = string.IsNullOrWhiteSpace(inputs.ResultsInventory)
                ? "No results/ inventory available."
                : inputs.ResultsInventory,
            ["card_mode"] = string.IsNullOrWhiteSpace(inputs.CardMode)
                ? ReviewCardMode.Describe(null)
                : inputs.CardMode
        };
        if (extraValues is not null)
            foreach (var (key, value) in extraValues)
                values[key] = value;
        try
        {
            var context = new PromptCallContext(inputs.Project, $"aspect-{def.Id}", model);
            if (string.Equals(def.Id, "code-quality", StringComparison.OrdinalIgnoreCase))
                values["code_quality_checklist"] = _prompts.RenderCodeQualityChecklist(context);
            if (string.Equals(def.Id, "documentation-impact", StringComparison.OrdinalIgnoreCase))
                values["documentation_impact_severity"] = _prompts.RenderDocumentationImpactSeverity(context);

            var rendered = _prompts.Render(
                def.PromptTemplate,
                values,
                context);
            return inputs.IsReportReview && (!rendered.Contains(inputs.ResultsInventory, StringComparison.Ordinal)
                || !rendered.Contains(inputs.StatusSummary, StringComparison.Ordinal))
                ? rendered + "\n\n" + BuildReportReviewEvidence(inputs)
                : rendered;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Aspect template '{Template}' not rendered; falling back to inline prompt",
                def.PromptTemplate);
            return BuildInlineFallbackPrompt(def, inputs);
        }
    }

    private static string BuildReportReviewEvidence(AspectRunInputs inputs) =>
        $"""
        {inputs.CardMode}

        ## Delivery acceptance scope
        {inputs.AcceptanceScope}

        ## Task brief
        {inputs.TaskBody}

        ## Delivery summary and runner record
        {inputs.StatusSummary}

        ## Results inventory and excerpts
        {inputs.ResultsInventory}
        """;

    private static string BuildInlineFallbackPrompt(AspectDefinition def, AspectRunInputs inputs)
    {
        var sb = new StringBuilder();
        sb.AppendLf($"# Aspect review: {def.Title}");
        sb.AppendLf();
        sb.AppendLf(def.FallbackSystem);
        sb.AppendLf();
        sb.AppendLf($"## Project / Job: {inputs.Project} / {inputs.JobId} - {inputs.JobTitle}");
        sb.AppendLf();
        sb.AppendLf(string.IsNullOrWhiteSpace(inputs.CardMode) ? ReviewCardMode.Describe(null) : inputs.CardMode);
        sb.AppendLf();
        sb.AppendLf("## Delivery acceptance scope");
        sb.AppendLf(string.IsNullOrWhiteSpace(inputs.AcceptanceScope)
            ? RequirementAcceptanceScope.Describe(null, inputs.TaskBody)
            : inputs.AcceptanceScope);
        sb.AppendLf();
        sb.AppendLf("## Task body");
        sb.AppendLf("```");
        sb.AppendLf(inputs.TaskBody);
        sb.AppendLf("```");
        sb.AppendLf();
        if (inputs.IsReportReview)
        {
            sb.AppendLf("## Delivery summary and runner record");
            sb.AppendLf(inputs.StatusSummary);
            sb.AppendLf();
        }
        sb.AppendLf("## Recent log");
        sb.AppendLf("```");
        sb.AppendLf(inputs.RecentLog);
        sb.AppendLf("```");
        sb.AppendLf();
        sb.AppendLf("## Diff summary (task branch vs base)");
        sb.AppendLf("```");
        sb.AppendLf(inputs.DiffSummary);
        sb.AppendLf("```");
        sb.AppendLf();
        sb.AppendLf("## results/ folder inventory");
        sb.AppendLf("```");
        sb.AppendLf(string.IsNullOrWhiteSpace(inputs.ResultsInventory) ? "No results/ inventory available." : inputs.ResultsInventory);
        sb.AppendLf("```");
        sb.AppendLf();
        sb.AppendLf("Only treat deliverables as missing when the diff summary shows no branch changes, the results/ inventory is empty, AND no external deliverable (e.g. a docs/ commit) is documented.");
        sb.AppendLf();
        sb.AppendLf("Reply with a short paragraph or two (under 200 words) plus EXACTLY one verdict sentinel on its own line.");
        sb.AppendLf();
        sb.AppendLf("Required sentinel format (literal characters; do NOT wrap in code fences, blockquotes, or quotes):");
        sb.AppendLf();
        sb.AppendLf("[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence, no semicolons or brackets>; evidence_checked=<comma-separated repository paths or none>; missing=<specific finding or none>]]");
        sb.AppendLf();
        sb.AppendLf("Example of a complete reply:");
        sb.AppendLf();
        sb.AppendLf("> The new file is self-contained, uses inline styles, and meets the");
        sb.AppendLf("> stated scope. No tests requested.");
        sb.AppendLf("> ");
        sb.AppendLf("> [[ASPECT_VERDICT: status=pass; summary=Self-contained HTML, scope met, no extra dependencies.]]");
        sb.AppendLf("> [[TASK_DONE]]");
        sb.AppendLf();
        sb.AppendLf("Status values:");
        sb.AppendLf("  pass     - aspect is fine, no follow-up needed");
        sb.AppendLf("  concerns - aspect has issues a human should look at; not blocking");
        sb.AppendLf("  block    - aspect has a defect that must be fixed before sign-off");
        sb.AppendLf();
        sb.AppendLf("After the sentinel, end with [[TASK_DONE]] on its own line.");
        return sb.ToString();
    }

    /// <summary>
    /// Invoke the reviewing CLI once for one aspect, parse the wrapper, and
    /// record ad-hoc usage. Returns the parsed text plus <c>ok=false</c> when the
    /// call threw (the caller treats an exception or an empty reply as an
    /// environmental infra fault worth one retry). Kept as its own method so the
    /// AGT-2021 retry loop can call it repeatedly without duplicating the
    /// timing / usage bookkeeping.
    /// </summary>
    private async Task<(string Response, bool Ok, OrchestratorTokenUsage? Usage, long DurationMs, string? DeferredReason)> InvokeAspectCliAsync(
        AspectDefinition def,
        AspectRunInputs inputs,
        string cliBinary,
        string model,
        string? thinkingLevel,
        string prompt,
        TimeSpan perAspectTimeout,
        CancellationToken ct,
        LocalVisualScreenshotEvidence.Selection? visualEvidence)
    {
        try
        {
            var sw = AdHocClaudeInvoker.StartTiming();
            var rawResponse = _oneShotRegistry is null
                ? await CliRunner(def.Id, cliBinary, model, prompt, perAspectTimeout, ct)
                : await RunViaOneShotAsync(def.Id, cliBinary, model, prompt, thinkingLevel,
                    perAspectTimeout, inputs.JobFolderPath, inputs.Project, inputs.JobId, ct, inputs.RepositoryPath, visualEvidence);
            sw.Stop();
            var durationMs = sw.ElapsedMilliseconds;
            var deferredReason = DeferredReason(rawResponse);
            if (deferredReason is not null)
                return (string.Empty, false, null, durationMs, deferredReason);
            var parsed = AdHocClaudeInvoker.ParseOrFallback(rawResponse, model);
            AdHocClaudeInvoker.Record(_usage, $"aspect-{def.Id}", model, parsed.Usage,
                durationMs, ok: true, cliType: parsed.Usage?.CliType ?? ReviewDecisionOrchestrator.NormalizeReviewCliType(cliBinary), project: inputs.Project, jobId: inputs.JobId,
                thinkingLevel: thinkingLevel,
                participantId: string.IsNullOrWhiteSpace(inputs.ReviewAttemptId) ? null
                    : $"support:review-attempt:{inputs.ReviewAttemptId}:step:aspect-{def.Id}");
            return (parsed.Text, true, parsed.Usage, durationMs, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Aspect runner '{AspectId}' invocation failed for {Project}/{JobId}",
                def.Id, inputs.Project, inputs.JobId);
            // Fail-loud-but-don't-block: on infrastructure failure the caller
            // retries once, then records an InfraCrash rather than durchwinken.
            return (string.Empty, false, null, 0, null);
        }
    }

    private static string? DeferredReason(string rawResponse)
    {
        try
        {
            using var document = JsonDocument.Parse(rawResponse);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return root.TryGetProperty("quotaDeferred", out var deferred)
                   && deferred.ValueKind == JsonValueKind.True
                ? root.TryGetProperty("error", out var error) ? error.GetString() ?? "quota-deferred" : "quota-deferred"
                : root.TryGetProperty("hostWaiting", out var waiting) && waiting.ValueKind == JsonValueKind.True
                    ? root.TryGetProperty("error", out var waitingError) ? waitingError.GetString() ?? "waiting for a host" : "waiting for a host"
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Build the deterministic verdict for an aspect whose reviewing CLI produced
    /// no output even after the single environmental retry (AGT-2021). This is an
    /// infrastructure crash, not the card's work: <see cref="AspectVerdict.IsInfraFailure"/>
    /// is set so the orchestrator records it as an <c>InfraCrash</c> flagged
    /// <c>environmental</c> and burns no reissue budget. No <c>review:unparseable</c>
    /// concern tag is hung - that tag means "the model replied but broke the
    /// format", which is a different (non-infra) signal.
    /// </summary>
    private static AspectVerdict BuildInfraFailureVerdict(AspectDefinition def, int envRetries)
    {
        var retried = envRetries > 0
            ? $" even after {envRetries} environmental retr{(envRetries == 1 ? "y" : "ies")}"
            : string.Empty;
        return new AspectVerdict(
            Aspect: def.Id,
            Status: AspectStatus.Concerns,
            Summary: $"Aspect runner produced no verdict{retried}; environmental infra crash (AGT-2021).",
            Body: BuildBody(string.Empty,
                $"The aspect reviewing CLI produced no output{retried}. This is an infrastructure fault (a dead reviewer), classified environmental - not the card's unfinished work."),
            ConcernTagId: null)
        {
            IsInfraFailure = true,
        };
    }

    private const string DefaultClassification = "local-aspect";

    private static ReviewVerdictDto? TryReadFinding(
        AspectDefinition def, string response, string prompt, IReadOnlyList<string>? changedPaths)
    {
        var parsed = AspectVerdictParsing.ParseVerdict(response, out var marker);
        if (parsed is null) return null;

        var (status, summary) = parsed.Value;
        var declares = CodeQualityReviewPolicy.IsCodeQuality(def.Id) || ReviewContentClaimPolicy.AppliesTo(def.Id);
        var finding = new ReviewVerdictDto(
            def.Id, AspectVerdictParsing.StatusToken(status),
            (declares ? marker?.Classification : null) ?? DefaultClassification,
            summary, marker?.EvidenceChecked, marker?.Missing)
        {
            PreviousEvidenceChecked = marker?.PreviousEvidenceChecked,
            PreviousRecheck = marker?.PreviousRecheck,
            Expected = marker?.Expected,
            ExpectedIn = marker?.ExpectedIn,
        };
        finding = ReviewConditionPolicy.ReadReply(finding, response, prompt);
        finding = CodeQualityReviewPolicy.Normalize(finding, prompt);
        finding = NormalizeLocalCitation(finding, changedPaths);
        if (finding.Classification == ReviewDiffEvidencePolicy.ConcernClassification)
            finding = CodeQualityReviewPolicy.Normalize(finding, prompt);
        return finding;
    }

    private static AspectVerdict BuildVerdict(AspectDefinition def, string response, ReviewVerdictDto finding)
    {
        var status = AspectVerdictParsing.ParseStatusToken(finding.Status) ?? AspectStatus.Concerns;
        // Only code quality stores the reason a reviewer declares. The other
        // aspects store the classification that Studio itself assigned.
        var stored = CodeQualityReviewPolicy.IsCodeQuality(def.Id)
            || finding.Classification is ReviewVerdictCitationPolicy.BlockWithoutCitation
                or ReviewContentClaimPolicy.BlockRefuted;
        return new AspectVerdict(
            Aspect: def.Id,
            Status: status,
            Summary: finding.Summary,
            Body: BuildBody(response, finding.Summary),
            ConcernTagId: status == AspectStatus.Pass ? null : $"{def.ConcernNamespace}:concerns")
        {
            EvidenceChecked = finding.EvidenceChecked,
            Missing = finding.Missing,
            ReviewClassification = stored ? finding.Classification : null,
            Conditions = finding.Conditions,
        };
    }

    private static ReviewVerdictDto NormalizeLocalCitation(ReviewVerdictDto finding, IReadOnlyList<string>? changedPaths)
    {
        finding = ReviewVerdictCitationPolicy.Normalize(finding, semanticAspect: true);
        return CodeQualityReviewPolicy.IsCodeQuality(finding.Aspect)
            ? ReviewDiffEvidencePolicy.Normalize(finding, changedPaths ?? [])
            : finding;
    }

    private static AspectVerdict BuildUnparseableVerdict(AspectDefinition def, string response)
        => new(
            Aspect: def.Id,
            Status: AspectStatus.Concerns,
            Summary: "Aspect runner produced no parseable verdict.",
            Body: BuildBody(response, "No `[[ASPECT_VERDICT]]` sentinel was found in the model reply."),
            ConcernTagId: "review:unparseable");

    private static string BuildBody(string response, string fallback)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return $"_{fallback}_\n";
        }
        return $"## Model reply\n\n```\n{response.Trim()}\n```\n";
    }

    /// <summary>
    /// Legacy fallback CLI runner kept for backward compatibility with the
    /// few tests that construct <see cref="AspectRunnerService"/> without
    /// a <see cref="CliOneShotRegistry"/>. Production paths go through
    /// <see cref="RunViaOneShotAsync"/>. Stdin-piped to match the canonical
    /// pattern; we removed the previous <c>-p &lt;prompt&gt;</c> argv path
    /// that caused the 2026-05-11 empty-reply incident.
    /// </summary>
    private async Task<string> DefaultRunCliAsync(
        string aspectId, string cli, string model, string prompt, TimeSpan timeout, CancellationToken ct)
    {
        if (!Path.GetFileNameWithoutExtension(cli.Replace('\\', '/')).Equals(CliTypes.Claude, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        var networked = _configuration is null || !SecurityProfiles.IsLocal(_configuration);
        using var workspace = networked ? new HostOneShotIsolation.Workspace() : null;
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = networked ? workspace!.Path : Directory.GetCurrentDirectory(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        HostOneShotIsolation.AddClaudeArguments(psi.ArgumentList, model, networked: networked);

        using var p = HostCliSpawnGuard.Start(psi, networked, CliTypes.Claude);
        if (p == null) return string.Empty;
        try
        {
            await p.StandardInput.WriteAsync(HostOneShotIsolation.PreparePrompt(prompt, networked).AsMemory(), ct);
            p.StandardInput.Close();
        }
        catch (Exception __ex) { SilentCatch.Note(__ex, "AspectRunnerService: CLI may have closed stdin already"); /* CLI may have closed stdin already */ }

        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
            _ = await stderrTask;
            return await stdoutTask;
        }
        catch (OperationCanceledException)
        {
            AgentStudio.Diagnostics.CliKillAudit.Trace(p, "AspectRunnerService:512 (entireProcessTree)");
            try { p.Kill(true); } catch (Exception __ex) { SilentCatch.Note(__ex, "AspectRunnerService:513"); }
            try { await p.WaitForExitAsync(CancellationToken.None); } catch (Exception __ex) { SilentCatch.Note(__ex, "AspectRunnerService: wait after kill"); }
            try { _ = await stderrTask; } catch (Exception __ex) { SilentCatch.Note(__ex, "AspectRunnerService: drain stderr after kill"); }
            try { _ = await stdoutTask; } catch (Exception __ex) { SilentCatch.Note(__ex, "AspectRunnerService: drain stdout after kill"); }
            return string.Empty;
        }
    }
}

/// <summary>
/// Static metadata for one aspect: its id, the prompt template file
/// name, the namespace it uses for its concerns tag, and a short
/// fallback prompt body used when the template file is missing.
/// </summary>
public sealed record AspectDefinition(
    string Id,
    string ConcernNamespace,
    string PromptTemplate,
    string Title,
    string FallbackSystem);

/// <summary>
/// Inputs needed by the aspect runner: per-job context that the
/// orchestrator pre-loads once and reuses across aspects so the cost
/// stays bounded.
/// </summary>
public sealed record AspectRunInputs(
    string Project,
    string JobId,
    string JobTitle,
    string JobFolderPath,
    string TaskBody,
    string RecentLog,
    string DiffSummary,
    string StatusSummary)
{
    /// <summary>Exact changed paths when the local reviewer could resolve its Git subject.</summary>
    public IReadOnlyList<string>? ChangedPaths { get; init; }
    public string? ReviewAttemptId { get; init; }

    /// <summary>
    /// Project checkout that holds the Studio design rules file and the
    /// Increment 3 reference images. The visual review reads its soft rules
    /// and references from here (AGT-5041); null attaches neither.
    /// </summary>
    public string? RepositoryPath { get; init; }
    /// <summary>
    /// Inventory of the job's <c>results/</c> folder (file list + short
    /// excerpts). Completes the evidence source so a reviewer never reads an
    /// empty git diff as "deliverables missing" when the deliverable is a
    /// results/ artefact (AGT-2022). Defaults to empty so existing callers /
    /// tests that build inputs positionally keep compiling.
    /// </summary>
    public string ResultsInventory { get; init; } = string.Empty;
    internal bool IsReportReview { get; init; }

    /// <summary>
    /// One-line framing of the card's execution mode (coding vs read-only
    /// planning / research) so an empty code diff on a concept / doc / research
    /// card is read as legitimate rather than as missing work.
    /// </summary>
    public string CardMode { get; init; } = string.Empty;

    /// <summary>
    /// Rendered card-owned delivery boundary. Requirement-fit treats this as
    /// authoritative over broader Dossier or wishlist text in the task body.
    /// </summary>
    public string AcceptanceScope { get; init; } = string.Empty;

    /// <summary>
    /// Requirement-fit note on where round requirements are reported, rendered
    /// into the <c>status_report_note</c> slot. A remote coding review plan sets
    /// it when the generated summary points to <c>results/status.md</c>
    /// (AGT-3880); empty renders nothing.
    /// </summary>
    public string StatusReportNote { get; init; } = string.Empty;

    /// <summary>Exact frozen delivery checked by this local aspect, when available.</summary>
    public string? ReviewedResultSha { get; init; }
    public string? ReviewRoundId { get; init; }

    /// <summary>
    /// Brief version the content verdict is bound to. Null uses the brief the
    /// local run stamped. A report review sets the brief it read (AGT-3565).
    /// </summary>
    public string? ContentBriefVersion { get; init; }

    /// <summary>Run attempt whose delivered report this content verdict reviewed.</summary>
    public string? ContentRunAttemptId { get; init; }
}

internal sealed class AspectCheckpointReadException(string aspectId, Exception innerException)
    : IOException($"Could not read the completed aspect checkpoint for {aspectId}.", innerException);

/// <summary>
/// Aggregated verdict for one job's full multi-aspect pass: the
/// individual <see cref="AspectVerdict"/>s plus a derived overall
/// outcome ready for the orchestrator to route on.
/// </summary>
public sealed record AspectRunReport(
    IReadOnlyList<AspectVerdict> Verdicts,
    AspectStatus Overall,
    IReadOnlyList<string> ConcernTagIds,
    string FollowUpSummary)
{
    /// <summary>
    /// True when at least one aspect infra-crashed even after its single
    /// environmental retry (AGT-2021). The orchestrator short-circuits on this
    /// BEFORE the accept / reissue routing: a dead reviewer is an infra fault, so
    /// the card must not be accepted, reissued, or counted as unfinished work.
    /// </summary>
    public bool HasInfraFailure => Verdicts.Any(v => v.IsInfraFailure);

    /// <summary>True when a quota decision postponed an aspect without a model call.</summary>
    public bool HasQuotaDeferred => Verdicts.Any(v => v.IsQuotaDeferred);
    public bool HasHostWaiting => Verdicts.Any(v => v.IsHostWaiting);

    /// <summary>The aspects that produced no verdict even after the retry.</summary>
    public IReadOnlyList<AspectVerdict> InfraFailures =>
        Verdicts.Where(v => v.IsInfraFailure).ToList();

    public static AspectRunReport From(IReadOnlyList<AspectVerdict> verdicts)
    {
        var overall = AspectStatus.Pass;
        foreach (var v in verdicts)
        {
            if (v.Status == AspectStatus.Block) { overall = AspectStatus.Block; break; }
            if (v.Status == AspectStatus.Concerns) overall = AspectStatus.Concerns;
        }

        // Concern tag set: union across all non-pass verdicts. We
        // de-duplicate so a job that has both `code-quality:concerns`
        // and `tests-and-evidence:concerns` (both share the `quality`
        // namespace) ends up with one `quality:concerns` chip rather
        // than two.
        var tags = verdicts
            .Where(v => v.Status != AspectStatus.Pass && v.ConcernTagId is not null)
            .Select(v => v.ConcernTagId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        foreach (var v in verdicts.Where(v => v.Status != AspectStatus.Pass))
        {
            sb.AppendLine($"- **{v.Aspect}** [{AspectVerdictParsing.StatusToken(v.Status)}]: {v.Summary}");
        }
        var followUp = sb.Length == 0 ? string.Empty : sb.ToString().TrimEnd();

        return new AspectRunReport(verdicts, overall, tags, followUp);
    }
}

/// <summary>
/// Helpers that the orchestrator uses to update the job's tags array
/// without going through <c>TaskMutationService.NormalizeTagId</c>:
/// concern tags use a different grammar (<c>{namespace}:concerns</c>)
/// that the standard tag normaliser would strip the colon from.
/// </summary>
internal static class ConcernTagWriter
{
    /// <summary>
    /// Read the tags array from the job's <c>task.json</c>, merge in the
    /// supplied concern tag ids (deduped, case-insensitive), and write
    /// the result back. Used by the orchestrator after a multi-aspect
    /// run produces concern verdicts.
    /// </summary>
    public static void MergeConcernTags(string jobFolderPath, IReadOnlyList<string> concernTagIds, ILogger logger)
    {
        if (concernTagIds.Count == 0) return;
        var jobJsonPath = Path.Combine(jobFolderPath, "task.json");
        if (!File.Exists(jobJsonPath)) return;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, TaskJsonFile.ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            var existing = new List<string>();
            if (doc.TryGetValue("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                    {
                        var s = t.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) existing.Add(s);
                    }
                }
            }
            var merged = existing
                .Concat(concernTagIds)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            TaskJsonFile.UpdateField(jobFolderPath, "tags", merged, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "ConcernTagWriter: failed to merge concern tags into {TaskFolder}",
                jobFolderPath);
        }
    }

    /// <summary>
    /// Authoritatively reconcile the job's aspect-concern tags against the
    /// supplied current set. Unlike <see cref="MergeConcernTags"/> this is NOT
    /// additive: it keeps every non-concern tag untouched, then sets the
    /// aspect-concern tags (<c>{namespace}:concerns</c> / <c>review:unparseable</c>)
    /// to exactly <paramref name="currentConcernTagIds"/> - which may be empty.
    /// That is what strips stale concern chips an earlier auto-review pass left
    /// behind once a later pass accepts cleanly (or with fewer concerns). Runs
    /// even when the current set is empty - removing stale tags is the whole
    /// point. A no-op when nothing changes, to avoid churning the folder mtime.
    /// </summary>
    public static void ReconcileConcernTags(string jobFolderPath, IReadOnlyList<string> currentConcernTagIds, ILogger logger)
    {
        var jobJsonPath = Path.Combine(jobFolderPath, "task.json");
        if (!File.Exists(jobJsonPath)) return;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, TaskJsonFile.ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            var existing = new List<string>();
            if (doc.TryGetValue("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                    {
                        var s = t.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) existing.Add(s!);
                    }
                }
            }

            // Keep non-concern tags in place; replace the concern set with the
            // current one (deduped, case-insensitive).
            var reconciled = existing
                .Where(t => !TagDriftRule.IsAspectConcernTag(t))
                .Concat(currentConcernTagIds.Where(s => !string.IsNullOrWhiteSpace(s)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var before = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            var after = new HashSet<string>(reconciled, StringComparer.OrdinalIgnoreCase);
            if (before.SetEquals(after)) return;

            TaskJsonFile.UpdateField(jobFolderPath, "tags", reconciled, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "ConcernTagWriter: failed to reconcile concern tags into {TaskFolder}",
                jobFolderPath);
        }
    }

    /// <summary>
    /// Prefix shared by the four quality-grade tags
    /// (<c>code-review:grade-a</c> … <c>code-review:grade-d</c>) the
    /// automatic code-review step hangs on a card. Used to reconcile the
    /// grade so a re-graded task carries exactly one grade tag.
    /// </summary>
    public const string CodeReviewGradeTagPrefix = "code-review:grade-";

    /// <summary>
    /// Set the card's single quality-grade tag to <paramref name="gradeTagId"/>,
    /// dropping any other <c>code-review:grade-*</c> tag a prior run left behind.
    /// Every non-grade tag is untouched. A grade is carried on every pipelined
    /// task, so unlike the concern tags this is authoritative for exactly one
    /// value. No-op when nothing changes, to avoid churning the folder mtime.
    /// </summary>
    public static void ReplaceCodeReviewGradeTag(string jobFolderPath, string gradeTagId, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(gradeTagId)) return;
        ReconcileCodeReviewGradeTag(jobFolderPath, gradeTagId, logger);
    }

    /// <summary>
    /// Remove every stale quality-grade tag while preserving all unrelated
    /// tags. Used when a new grade dispatch failed before producing an
    /// authoritative grade, so the card cannot keep advertising an older A-D
    /// result beside a failed pipeline row.
    /// </summary>
    public static void ClearCodeReviewGradeTags(string jobFolderPath, ILogger logger)
        => ReconcileCodeReviewGradeTag(jobFolderPath, gradeTagId: null, logger);

    private static void ReconcileCodeReviewGradeTag(
        string jobFolderPath,
        string? gradeTagId,
        ILogger logger)
    {
        var jobJsonPath = Path.Combine(jobFolderPath, "task.json");
        if (!File.Exists(jobJsonPath)) return;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, TaskJsonFile.ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            var existing = new List<string>();
            if (doc.TryGetValue("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                    {
                        var s = t.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) existing.Add(s!);
                    }
                }
            }

            var reconciled = existing
                .Where(t => !t.StartsWith(CodeReviewGradeTagPrefix, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!string.IsNullOrWhiteSpace(gradeTagId))
            {
                reconciled.Add(gradeTagId);
            }

            var before = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            var after = new HashSet<string>(reconciled, StringComparer.OrdinalIgnoreCase);
            if (before.SetEquals(after)) return;

            TaskJsonFile.UpdateField(jobFolderPath, "tags", reconciled, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "ConcernTagWriter: failed to reconcile code-review grade tag in {TaskFolder}",
                jobFolderPath);
        }
    }
}
