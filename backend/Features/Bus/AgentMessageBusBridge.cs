using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Bus;

// TaskPaths is internal in AgentStudio.Tasks; same assembly,
// so the bridge can reference it without exposing it publicly.

/// <summary>
/// Single bridge that mirrors existing structured signals (orchestrator chat
/// log, supervisor advisories and interventions, run lifecycle, user prompts,
/// orchestrator token usage) into <see cref="AgentMessageBusStore"/> as typed
/// <see cref="AgentMessage"/> records.
/// </summary>
/// <remarks>
/// <para>
/// V1 is a derived, append-only projection over the raw streams that already
/// exist (<c>cli-output.log</c>, <c>observations.jsonl</c>,
/// <c>interventions.jsonl</c>, <c>orchestrator.jsonl</c>). Those raw streams
/// remain canonical: every legacy reader keeps reading them unchanged. The
/// bus messages reference the originating raw line via an
/// <c>artifact:log-slice</c> when applicable so reviewers can drill from a
/// typed message back to the underlying evidence.
/// </para>
/// <para>
/// Most bridge calls are best-effort. Workspace not configured? Append fails?
/// We log and move on - the bus is observability, not authority. The producers
/// are unaware of any bus failure and their canonical writes are unaffected.
/// Host release alarms propagate failures to their retry-owning watchdog.
/// </para>
/// </remarks>
public sealed class AgentMessageBusBridge
{
    public const string ParticipantRuntime    = "runtime:taskboard";
    public const string ParticipantUser       = "user";
    public const string ParticipantOrchestrator = "orchestrator";
    public const string ParticipantSystemReview = "system-review";

    /// <summary>Bus producer id for the Global Orchestrator Watcher (orchestrator-waechter dossier §4a).</summary>
    public const string ParticipantWatcher = "orchestrator:global-watcher";

    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    private readonly AgentMessageBusStore _store;
    private readonly IConfiguration _config;
    private readonly ILogger<AgentMessageBusBridge> _logger;
    private readonly TimeProvider _time;
    private int _participantsSeeded;

    public AgentMessageBusBridge(
        AgentMessageBusStore store,
        IConfiguration config,
        ILogger<AgentMessageBusBridge> logger,
        TimeProvider? time = null)
    {
        _store = store;
        _config = config;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Stable run-id derivation used across producers so messages emitted on
    /// behalf of one CLI invocation share the same <c>runId</c>. The runs
    /// endpoint surfaces runs by chronological index; the bridge keys off
    /// <c>(jobId, startedAtUtcTicks)</c> so it does not need to consult the
    /// timeline builder.
    /// </summary>
    public static string DeriveRunId(string jobId, DateTime startedAtUtc)
    {
        var ticks = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc).Ticks;
        return $"{jobId}:{ticks}";
    }

    public static string ParticipantForCli(string? cliType)
    {
        var slug = string.IsNullOrWhiteSpace(cliType) ? "unknown" : cliType.Trim().ToLowerInvariant();
        return $"agent:{slug}";
    }

    public static string ParticipantSupervisor(string project) => $"supervisor:{project}";
    public static string ParticipantOrchestratorFor(string project) => $"orchestrator:{project}";

    /// <summary>
    /// Returns the workspace root, or null when <c>TaskRepository</c> is not
    /// configured. The bus is workspace-scoped so without a root we cannot
    /// emit; callers see this as a no-op.
    /// </summary>
    private string? Workspace() => _config["TaskRepository"];

    private static string NewId() => Guid.CreateVersion7().ToString("N");

    /// <summary>One-time registration of the built-in participant set.</summary>
    public async Task SeedBuiltInParticipantsAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _participantsSeeded, 1, 0) != 0) return;
        var ws = Workspace();
        if (string.IsNullOrWhiteSpace(ws)) return;

        var participants = new[]
        {
            new AgentParticipant { Id = ParticipantUser, Kind = "User", DisplayName = "You" },
            new AgentParticipant { Id = ParticipantRuntime, Kind = "Runtime", DisplayName = "Taskboard runtime" },
            new AgentParticipant { Id = ParticipantOrchestrator, Kind = "Orchestrator", DisplayName = "Orchestrator" },
            new AgentParticipant { Id = "agent:claude", Kind = "CodingAgent", DisplayName = "Claude", Cli = "claude" },
            new AgentParticipant { Id = "agent:codex", Kind = "CodingAgent", DisplayName = "Codex", Cli = "codex" },
            new AgentParticipant { Id = "agent:gemini", Kind = "CodingAgent", DisplayName = "Gemini", Cli = "gemini" },
            // support:adhoc covers one-shot Haiku calls (TitleGen, SummaryGen,
            // PromptEnhance, CommitMessage, ReviewDecision, SoftReasoning).
            // AdHocUsageRecorder mirrors every JSONL record onto the bus so
            // token aggregation has a single source of truth.
            new AgentParticipant { Id = "support:adhoc", Kind = "SupportingAgent", DisplayName = "Ad-hoc Haiku call", Cli = "claude" },
        };
        foreach (var p in participants)
        {
            ct.ThrowIfCancellationRequested();
            // A cancelled async write can truncate the participant JSON. Finish the
            // current small file, then stop before starting another participant.
            try { await _store.RegisterParticipantAsync(ws!, p, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Bus participant seed skipped for {Id}", p.Id); }
        }
    }

    /// <summary>
    /// Mirror an orchestrator chat-log line. Mapping:
    /// <c>Decision -&gt; decision/Info</c>, <c>Reissue -&gt; decision/Warn</c>,
    /// <c>HeuristicFallback -&gt; decision/Warn</c>, <c>GiveUp -&gt; decision/High</c>.
    /// The payload identifies the deciding model when one was called.
    /// </summary>
    public Task EmitOrchestratorChatAsync(TaskInfo info, OrchestratorMessageKind kind, string text,
        CancellationToken ct = default, StepModelUsage? decidedBy = null)
    {
        if (info == null) return Task.CompletedTask;
        var severity = kind switch
        {
            OrchestratorMessageKind.GiveUp            => "High",
            OrchestratorMessageKind.PermissionBlocked => "High",
            OrchestratorMessageKind.WatchdogTimeout   => "High",
            OrchestratorMessageKind.EmptyFastExit     => "High",
            OrchestratorMessageKind.InfraCrash        => "High",
            OrchestratorMessageKind.AuthRefreshFailed => "High",
            OrchestratorMessageKind.IntegrationConflict => "High",
            OrchestratorMessageKind.IntegrationError  => "High",
            OrchestratorMessageKind.Reissue           => "Warn",
            OrchestratorMessageKind.HeuristicFallback => "Warn",
            OrchestratorMessageKind.SoftIntervention  => "Warn",
            OrchestratorMessageKind.MissingTerminalSentinel => "Warn",
            OrchestratorMessageKind.HeuristicDone     => "Warn",
            OrchestratorMessageKind.OrchestratorInconclusive => "Warn",
            OrchestratorMessageKind.CliLaunchFailed   => "Warn",
            OrchestratorMessageKind.Steer             => "Warn",
            OrchestratorMessageKind.TaskBranchUnpushed => "Warn",
            _                                         => "Info"
        };
        var topic = kind.ToBusTopic();

        var msg = NewMessage(
            participantId: ParticipantOrchestratorFor(info.ProjectName),
            role: "actor",
            kind: "decision",
            severity: severity,
            project: info.ProjectName,
            jobId: info.Id,
            topic: topic,
            summary: TruncateSummary(text),
            body: text,
            payload: DecisionPayload(decidedBy),
            artifacts: new[] { LogSliceArtifact(info) },
            tags: new[] { "orchestrator-chat", topic });

        return EmitAsync(msg, ct);
    }

    /// <summary>Decision model when present; otherwise an explicit rule marker.</summary>
    public static OrchestratorDecisionPayload DecisionPayload(StepModelUsage? decidedBy)
        => decidedBy is null || string.IsNullOrWhiteSpace(decidedBy.Model)
            ? new OrchestratorDecisionPayload("rule", null, null, null)
            : new OrchestratorDecisionPayload(
                "model", decidedBy.Model,
                string.IsNullOrWhiteSpace(decidedBy.ThinkingLevel) ? null : decidedBy.ThinkingLevel,
                string.IsNullOrWhiteSpace(decidedBy.ModelSource) ? null : decidedBy.ModelSource);

    /// <summary>Projects an engine decision receipt with its deciding model and measured usage.</summary>
    public Task EmitDecisionReceiptAsync(OrchestratorDecisionReceiptV1 receipt, CancellationToken ct = default,
        IReadOnlyList<DecisionLateCallV1>? otherBilledCalls = null)
    {
        if (string.IsNullOrWhiteSpace(receipt.Scope.ProjectId)) return Task.CompletedTask;
        var call = receipt.Call;
        var billed = otherBilledCalls ?? [];
        var tokens = billed.Aggregate(call.Tokens, (total, item) => total.Add(item.Tokens));
        var allPrices = new[] { call.Price }.Concat(billed.Select(item => item.Price)).ToArray();
        var hasPriced = allPrices.Any(item => item.Status == DecisionPriceStatuses.Priced);
        var pricedUsd = (call.Price.Status == DecisionPriceStatuses.Priced
                ? call.Price.EstimatedUsd ?? 0 : 0)
            + billed.Sum(item => item.Price.Status == DecisionPriceStatuses.Priced
                ? item.Price.EstimatedUsd ?? 0 : 0);
        var priceStatus = allPrices.All(item => item.Status == DecisionPriceStatuses.NoUsage)
            ? DecisionPriceStatuses.NoUsage
            : allPrices.All(item => item.Status is DecisionPriceStatuses.NoUsage or DecisionPriceStatuses.Priced)
                ? DecisionPriceStatuses.Priced
                : hasPriced ? DecisionPriceStatuses.Partial : allPrices.First(item =>
                    item.Status != DecisionPriceStatuses.NoUsage).Status;
        var message = NewMessage(
            participantId: ParticipantOrchestratorFor(receipt.Scope.ProjectId),
            role: "actor", kind: "decision",
            severity: receipt.Chosen.Any(choice => choice.Action == DecisionActionKinds.Ask) ? "Warn" : "Info",
            project: receipt.Scope.ProjectId, jobId: receipt.Scope.TaskId,
            topic: "engine-decision", summary: TruncateSummary(receipt.Reasoning ?? receipt.DispatchOutcome),
            body: receipt.Reasoning, createdAt: receipt.EndedAt,
            correlationId: receipt.OccurrenceId,
            payload: new {
                actor = "decision-step", receiptId = receipt.ReceiptId,
                evidenceRef = receipt.EvidenceRef, callStatus = call.Status,
                decidedBy = call.Model is null ? "model-unavailable" : "model",
                decidedByModel = call.Model, decidedByThinkingLevel = call.ThinkingLevel,
                priceStatus, pricedSubtotalUsd = pricedUsd, billedCalls = 1 + billed.Count,
            },
            tokens: new AgentMessageTokens(tokens.UncachedInput, tokens.Output,
                tokens.CachedInput, tokens.CacheWrite, call.Model,
                hasPriced ? (double)pricedUsd : null,
                ThinkingLevel: call.ThinkingLevel),
            tags: ["orchestrator-decision", "engine-receipt"]);
        return EmitAsync(message, ct);
    }

    public Task EmitDecisionLateCallAsync(OrchestratorDecisionReceiptV1 receipt,
        DecisionLateCallV1 call, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(receipt.Scope.ProjectId)) return Task.CompletedTask;
        var tokens = call.Tokens;
        var message = NewMessage(
            participantId: ParticipantOrchestratorFor(receipt.Scope.ProjectId),
            role: "evidence", kind: "token-usage", severity: "Info",
            project: receipt.Scope.ProjectId, jobId: receipt.Scope.TaskId,
            topic: "engine-decision-late-call",
            summary: "Late billed decision call", createdAt: call.EndedAt,
            correlationId: receipt.OccurrenceId,
            payload: new { receiptId = receipt.ReceiptId, call.JobId, call.ProviderCallIds,
                priceStatus = call.Price.Status, pricedSubtotalUsd = call.Price.EstimatedUsd },
            tokens: new AgentMessageTokens(tokens.UncachedInput, tokens.Output,
                tokens.CachedInput, tokens.CacheWrite, call.Model,
                call.Price.Status == DecisionPriceStatuses.Priced
                    ? (double)(call.Price.EstimatedUsd ?? 0) : null),
            tags: ["orchestrator-decision", "late-call"]);
        return EmitAsync(message, ct);
    }

    /// <summary>
    /// Mirror a supervisor chat-log line (the <c>[supervisor]</c>-stream lines
    /// the chat log writes for user-visible interventions like <c>cancel-run</c>,
    /// <c>force-fail</c>, <c>chat-note</c>, <c>escalate</c>,
    /// <c>cycle-resume-failed</c>). One bus message per line.
    /// </summary>
    public Task EmitSupervisorChatAsync(TaskInfo info, string tag, string text, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var msg = NewMessage(
            participantId: ParticipantSupervisor(info.ProjectName),
            role: "actor",
            kind: tag is "cancel-run" or "force-fail" ? "intervention" : "advisory",
            severity: tag is "cycle-resume-failed" or "escalate" ? "High" : "Info",
            project: info.ProjectName,
            jobId: info.Id,
            topic: tag,
            summary: TruncateSummary($"[{tag}] {text}"),
            body: text,
            artifacts: new[] { LogSliceArtifact(info) },
            tags: new[] { "supervisor-chat", tag });

        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Mirror a typed <see cref="SupervisorAdvisory"/> from the hard-health and
    /// soft-reasoning writers. The legacy <c>observations.jsonl</c> record stays
    /// canonical; the bus message references it via an
    /// <c>artifact:supervisor-advisory</c> pointer so a reviewer can pivot from
    /// the timeline back to the originating record.
    /// </summary>
    public Task EmitAdvisoryAsync(SupervisorAdvisory advisory, CancellationToken ct = default)
    {
        if (advisory == null) return Task.CompletedTask;
        var severity = advisory.Severity switch
        {
            SupervisorSeverity.High => "High",
            SupervisorSeverity.Warn => "Warn",
            _                       => "Info"
        };
        var msg = NewMessage(
            participantId: ParticipantSupervisor(advisory.Project),
            role: "evidence",
            kind: "advisory",
            severity: severity,
            project: advisory.Project,
            jobId: advisory.JobId,
            topic: advisory.Topic,
            summary: TruncateSummary(advisory.Message),
            body: advisory.Message,
            createdAt: advisory.CreatedAt,
            artifacts: new[] { SupervisorAdvisoryArtifact(advisory) },
            payload: new { source = advisory.Source.ToString(), advisory.Topic },
            tags: new[] { "supervisor-advisory", advisory.Source.ToString().ToLowerInvariant() });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Mirror a <see cref="SupervisorIntervention"/>. The intervention only
    /// records intent + reason; the actual side effect was applied by the
    /// runner via <see cref="AgentStudio.Runner.TaskRunnerService.StopJob"/>
    /// or <c>SetMode</c>. We tag the message accordingly so the timeline shows
    /// what was triggered and by whom.
    /// </summary>
    public Task EmitInterventionAsync(SupervisorIntervention intervention, CancellationToken ct = default)
    {
        if (intervention == null) return Task.CompletedTask;
        var severity = intervention.Kind switch
        {
            SupervisorInterventionKind.ForceFail   => "High",
            SupervisorInterventionKind.CancelRun   => "Warn",
            SupervisorInterventionKind.PausePickup => "Warn",
            _                                      => "Info"
        };
        var msg = NewMessage(
            participantId: ParticipantSupervisor(intervention.Project),
            role: "actor",
            kind: "intervention",
            severity: severity,
            project: intervention.Project,
            jobId: intervention.JobId,
            topic: intervention.Kind.ToString(),
            summary: TruncateSummary($"{intervention.Kind}: {intervention.Reason}"),
            body: intervention.Reason,
            createdAt: intervention.CreatedAt,
            artifacts: new[] { SupervisorInterventionArtifact(intervention) },
            payload: new
            {
                source = intervention.Source.ToString(),
                kind = intervention.Kind.ToString(),
                pauseTtlSeconds = intervention.PauseTtl?.TotalSeconds,
            },
            tags: new[] { "supervisor-intervention", intervention.Kind.ToString().ToLowerInvariant() });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Mirror one Global Orchestrator Watcher monitoring event (§4a "Watcher
    /// as bus producer"): <c>watcher-finding-raised</c>,
    /// <c>watcher-analysis-complete</c>, or <c>watcher-decision-required</c>.
    /// <paramref name="project"/> is null for workspace-wide findings (quota
    /// probe silence/drift) that are not attributable to one project.
    /// </summary>
    public Task EmitWatcherEventAsync(
        string kind,
        string topic,
        string? project,
        string? jobId,
        string summary,
        string? severity = null,
        object? payload = null,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantWatcher,
            role: "system",
            kind: kind,
            severity: severity,
            project: project,
            jobId: jobId,
            topic: topic,
            summary: TruncateSummary(summary),
            body: summary,
            payload: payload,
            correlationId: correlationId,
            tags: new[] { "watcher" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Mirror a user prompt or follow-up that the runtime persisted to the
    /// CLI output log. Recorded as <c>kind:question</c> from
    /// <see cref="ParticipantUser"/>; this is the message every later orchestrator
    /// or agent reply chains back to via <c>correlationId</c>.
    /// </summary>
    public Task EmitUserPromptAsync(TaskInfo info, string prompt, string mode, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var trimmed = (prompt ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        var msg = NewMessage(
            participantId: ParticipantUser,
            role: "actor",
            kind: "question",
            severity: "Info",
            project: info.ProjectName,
            jobId: info.Id,
            topic: "user-followup",
            summary: TruncateSummary(trimmed.Length == 0 ? "(empty follow-up)" : trimmed),
            body: prompt,
            artifacts: new[] { LogSliceArtifact(info) },
            payload: new { mode },
            tags: new[] { "user-prompt", $"mode:{mode}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Run lifecycle: a fresh CLI process started for the job.
    /// </summary>
    public Task EmitRunStartedAsync(TaskInfo info, string cliType, DateTime startedAtUtc, string? sessionId, string intent, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var runId = DeriveRunId(info.Id, startedAtUtc);
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "lifecycle",
            severity: "Info",
            project: info.ProjectName,
            jobId: info.Id,
            runId: runId,
            cliSessionId: sessionId,
            topic: "RunStarted",
            summary: TruncateSummary($"Run started ({cliType}, intent={intent})"),
            createdAt: startedAtUtc,
            artifacts: new[] { LogSliceArtifact(info) },
            payload: new { cliType, intent },
            tags: new[] { "run-lifecycle", "run-started", $"cli:{cliType}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Run lifecycle: the CLI process finished. <paramref name="status"/> is
    /// the <c>CliExecution.Status</c> string (<c>completed</c>,
    /// <c>failed</c>, <c>cancelled</c>, ...).
    /// </summary>
    public Task EmitRunFinishedAsync(TaskInfo info, string cliType, DateTime startedAtUtc, string status, double? durationSeconds, string? agentOutcome, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var severity = status switch
        {
            "failed"    => "High",
            "cancelled" => "Warn",
            _           => "Info"
        };
        var runId = DeriveRunId(info.Id, startedAtUtc);
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "lifecycle",
            severity: severity,
            project: info.ProjectName,
            jobId: info.Id,
            runId: runId,
            topic: "RunFinished",
            summary: TruncateSummary($"Run {status} ({cliType}{(agentOutcome != null ? $", outcome={agentOutcome}" : string.Empty)})"),
            artifacts: new[] { LogSliceArtifact(info) },
            payload: new { status, cliType, durationSeconds, agentOutcome },
            tags: new[] { "run-lifecycle", $"run-{status}", $"cli:{cliType}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Codex silent-completion observation. Emitted from the per-tick runner
    /// detector (<see cref="CodexSilentCompletionDetector"/>) when Codex
    /// stopped after a successful tool call but never sent a closing
    /// <c>turn.completed</c> or sentinel. Distinct kind / topic from
    /// <c>RunStopRequested</c> so pattern-spotting reviews can grep for
    /// silent-completion events directly. The body carries the last command
    /// + output tail so a reviewer can pivot from the bus message back to
    /// what Codex actually did just before going stale.
    /// </summary>
    public Task EmitCodexSilentCompletionAsync(
        TaskInfo info,
        string? lastCommand,
        string? lastOutputTail,
        double silenceSeconds,
        CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var summary = TruncateSummary(
            $"Codex silent-completion: stopped {silenceSeconds:F0}s after a successful tool call without a closing sentinel.");
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "observation",
            severity: "Warn",
            project: info.ProjectName,
            jobId: info.Id,
            topic: "codex-silent-completion",
            summary: summary,
            body: $"last command: {lastCommand ?? "<unknown>"}\noutput tail:\n{lastOutputTail ?? "(empty)"}",
            artifacts: new[] { LogSliceArtifact(info) },
            payload: new { silenceSeconds, lastCommand, lastOutputTail },
            tags: new[] { "codex-silent-completion", "observation" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Run lifecycle: a stop was requested by the user, the watchdog, or an
    /// auto-mode policy. The actual termination still flows through
    /// <c>RunFinished</c>; this records the trigger.
    /// </summary>
    public Task EmitRunStopRequestedAsync(TaskInfo info, RunStopReason reason, string source, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "lifecycle",
            severity: "Warn",
            project: info.ProjectName,
            jobId: info.Id,
            topic: "RunStopRequested",
            summary: TruncateSummary($"Stop requested ({reason}) by {source}"),
            payload: new { reason = reason.ToString(), source },
            tags: new[] { "run-lifecycle", "run-stop-requested", $"reason:{reason}".ToLowerInvariant() });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Job-folder state lane transition (e.g. <c>3-progress -&gt; 4-review</c>,
    /// <c>1-preparation -&gt; 2-ready</c>). One <c>kind:lifecycle</c> message
    /// per actual transition the runtime applies.
    /// </summary>
    public Task EmitJobLifecycleAsync(TaskInfo info, string topic, string? fromState, string? toState, string? reason, CancellationToken ct = default)
    {
        if (info == null) return Task.CompletedTask;
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "lifecycle",
            severity: "Info",
            project: info.ProjectName,
            jobId: info.Id,
            topic: topic,
            summary: TruncateSummary($"{topic}: {fromState ?? "?"} -> {toState ?? "?"}{(reason is null ? string.Empty : $" ({reason})")}"),
            payload: new { fromState, toState, reason },
            tags: new[] { "job-lifecycle", topic.ToLowerInvariant() });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// One Activity-feed line per stale-branch sweep run (AGT-2794), carrying
    /// the run totals so an operator sees the branch state of each repository
    /// change over time without opening the report file. A reclaim run that
    /// failed to delete something is a warning; everything else is informational.
    /// </summary>
    public Task EmitBranchSweepAsync(
        AgentStudio.Git.BranchSweepReport report,
        CancellationToken ct = default)
    {
        if (report == null) return Task.CompletedTask;
        var failed = report.DeleteFailedCount;
        var summary = report.Error is not null
            ? $"Branch sweep ({report.Mode}) for {report.Project} failed: {report.Error}"
            : $"Branch sweep ({report.Mode}) for {report.Project}: {report.TotalRefs} remote ref(s), "
              + $"{report.EligibleCount} eligible, {report.DeletedCount} deleted, {failed} delete failure(s).";
        var msg = NewMessage(
            participantId: ParticipantOrchestratorFor(report.Project),
            role: "system",
            kind: report.Error is not null || failed > 0 ? "error" : "lifecycle",
            severity: report.Error is not null || failed > 0 ? "Warn" : "Info",
            project: report.Project,
            jobId: null,
            topic: "branch-sweep",
            summary: TruncateSummary(summary),
            body: string.Join(
                "\n",
                report.Totals.Select(totals =>
                    $"{totals.Class}: {totals.Total} refs, {totals.Eligible} eligible, {totals.Deleted} deleted")),
            payload: new
            {
                mode = report.Mode,
                refsBefore = report.RefsBefore,
                refsAfter = report.RefsAfter,
                eligible = report.EligibleCount,
                deleted = report.DeletedCount,
                deleteFailed = failed,
                error = report.Error,
            },
            tags: new[] { "branch-sweep", $"mode:{report.Mode}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Client/runner identity lifecycle event (permanent delete, retired-purge
    /// sweep). Not job-scoped, so it always lands in the <c>_workspace</c> bus
    /// stream instead of a per-project one.
    /// </summary>
    public Task EmitClientLifecycleAsync(
        string clientId,
        string topic,
        string summary,
        object? payload = null,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "lifecycle",
            severity: "Info",
            project: null,
            topic: topic,
            summary: TruncateSummary(summary),
            payload: payload,
            tags: new[] { "client-lifecycle", topic.ToLowerInvariant(), $"client:{clientId}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits the final failure of a platform-owned repository push. Producers
    /// call this only after their retry budget is exhausted so the operator
    /// feed stays useful instead of receiving one message per retry attempt.
    /// </summary>
    public Task EmitManagedRepoPushFailureAsync(
        string? project,
        string? jobId,
        string repository,
        string branch,
        string status,
        string? error,
        int attempts,
        CancellationToken ct = default)
    {
        var scope = string.IsNullOrWhiteSpace(project) ? "workspace" : project;
        var detail = string.IsNullOrWhiteSpace(error) ? status : $"{status}: {error}";
        var msg = NewMessage(
            participantId: string.IsNullOrWhiteSpace(project)
                ? ParticipantOrchestrator
                : ParticipantOrchestratorFor(project),
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            jobId: jobId,
            topic: "managed-repo-push-failed",
            summary: TruncateSummary($"Push failed for {scope}/{branch} after {attempts} attempt(s): {detail}"),
            body: $"Repository: {repository}\nBranch: {branch}\nStatus: {status}\nError: {error ?? "(none)"}",
            payload: new { repository, branch, status, error, attempts },
            tags: new[] { "managed-repo-push", "push-failed", $"branch:{branch}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Records an automatic git lock intervention (AGT-3337): the ref-lock
    /// janitor removed lock files that a killed or crashed git process left
    /// behind, or pruned worktree admin entries whose working tree is gone. One
    /// message per janitor pass lists every removed path.
    /// </summary>
    public Task EmitGitLockInterventionAsync(
        string? project,
        string repository,
        string trigger,
        IReadOnlyList<string> removedLocks,
        IReadOnlyList<string> prunedWorktrees,
        TimeSpan threshold,
        CancellationToken ct = default)
    {
        var parts = new List<string>();
        if (removedLocks.Count > 0) parts.Add($"removed {removedLocks.Count} stale git lock file(s)");
        if (prunedWorktrees.Count > 0) parts.Add($"pruned {prunedWorktrees.Count} orphaned worktree admin entries");
        var msg = NewMessage(
            participantId: string.IsNullOrWhiteSpace(project) ? ParticipantRuntime : ParticipantOrchestratorFor(project),
            role: "system",
            kind: "intervention",
            severity: "Warn",
            project: project,
            topic: "git-stale-lock-cleared",
            summary: TruncateSummary($"Git lock janitor {string.Join(" and ", parts)} in {repository} ({trigger})"),
            body: $"Repository: {repository}\nTrigger: {trigger}\n"
                  + $"Rule: older than {threshold.TotalMinutes:0} minutes and no git process of this server running in the repository.\n"
                  + "A killed git process does not release its locks; while they exist every later update of those refs fails.\n"
                  + (removedLocks.Count > 0 ? "Removed locks:\n" + string.Join("\n", removedLocks) + "\n" : "")
                  + (prunedWorktrees.Count > 0 ? "Pruned worktree entries:\n" + string.Join("\n", prunedWorktrees) : ""),
            payload: new { repository, trigger, removedLocks, prunedWorktrees, thresholdMinutes = threshold.TotalMinutes },
            tags: new[] { "git-lock-janitor", "auto-intervention", $"trigger:{trigger}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Makes a git ref-lock blockage visible (AGT-3337): a fetch failed with
    /// "cannot lock ref" / "Unable to create ... .lock", or a killed git process
    /// left lock files the janitor may not remove yet. Callers rate-limit per
    /// repository so a stuck lock costs one message per window, not one per fetch.
    /// </summary>
    public Task EmitGitRefLockBlockedAsync(
        string? project,
        string repository,
        string trigger,
        IReadOnlyList<string> locks,
        string? error,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: string.IsNullOrWhiteSpace(project) ? ParticipantRuntime : ParticipantOrchestratorFor(project),
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            topic: "git-ref-lock-blocked",
            summary: TruncateSummary(
                $"Git ref locks block updates in {repository} ({trigger}): {locks.Count} lock file(s) present"),
            body: $"Repository: {repository}\nTrigger: {trigger}\nError: {error ?? "(none)"}\n"
                  + "The lock janitor removes a lock once it is older than its threshold and no git process of this server runs in the repository.\n"
                  + (locks.Count > 0 ? "Locks:\n" + string.Join("\n", locks) : ""),
            payload: new { repository, trigger, locks, error },
            tags: new[] { "git-lock-janitor", "ref-lock-blocked", $"trigger:{trigger}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits one operator-feed alert for a deterministic gate that turned red on
    /// an integration branch (AGT-2819). Producers call this only on the
    /// green-to-red transition, so a branch that stays broken for weeks costs one
    /// message, not one per card that passes through it.
    /// </summary>
    public Task EmitIntegrationBranchGateRedAsync(
        string? project,
        string branch,
        string stepId,
        string command,
        string? mergeBaseSha,
        string? lastGreenSha,
        string summary,
        string? jobId = null,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: string.IsNullOrWhiteSpace(project)
                ? ParticipantOrchestrator
                : ParticipantOrchestratorFor(project),
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            jobId: jobId,
            topic: "integration-branch-gate-red",
            summary: TruncateSummary(summary),
            body: $"Branch: {branch}\nStep: {stepId}\nCommand: {command}\n"
                  + $"Red at: {mergeBaseSha ?? "(unmeasured)"}\n"
                  + $"Last green at: {lastGreenSha ?? "(no green measurement)"}\n\n"
                  + "The gate fails on the integration branch itself, so deliveries passing through "
                  + "it are not graded ProductFailure for it. Fix the gate on the branch.",
            payload: new { branch, stepId, command, mergeBaseSha, lastGreenSha },
            tags: new[]
            {
                "integration-branch-gate",
                "gate-red",
                $"branch:{branch}",
                $"step:{stepId}",
            });
        return EmitAsync(msg, ct);
    }

    /// <summary>Records a paused batch's one handoff to individual full-suite gates.</summary>
    public Task EmitBatchPauseHandoffAsync(string project, string batchId, string reason,
        IReadOnlyList<string> members, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantOrchestratorFor(project),
            role: "system",
            kind: "lifecycle",
            severity: "Warn",
            project: project,
            topic: "batch-paused-per-task-handoff",
            summary: TruncateSummary($"Batch {batchId} paused; {members.Count} members moved to per-task gates"),
            body: $"Reason: {reason}\nMembers: {string.Join(", ", members)}\n"
                + "Each member runs a full suite as a gate slot opens. Red escalates; green integrates.",
            payload: new { batchId, reason, members },
            tags: ["batch-gate", "per-task-fallback", $"batch:{batchId}"]);
        return EmitAsync(msg, ct);
    }

    /// <summary>Names the timed out shard and its last observed tests in Activity.</summary>
    public Task EmitBatchShardHangAsync(string project, string batchId, string runId,
        AgentStudio.Gates.GateShardHangEvidence hang, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantOrchestratorFor(project),
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            topic: "batch-test-shard-hang",
            summary: TruncateSummary(hang.Summary()),
            body: $"Batch: {batchId}\nRun: {runId}\n{hang.Summary()}\n"
                + "The run is infrastructure red; members are not charged for this hang.",
            payload: new { batchId, runId, hang },
            tags: ["batch-gate", "infrastructure-hang", $"batch:{batchId}"]);
        return EmitAsync(msg, ct);
    }

    public Task EmitQualityChangeReviewDeliveryExpiredAsync(string cardKey, string repositoryId,
        string key, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "error",
            severity: "Warn",
            project: null,
            jobId: cardKey,
            topic: "quality-change-review-delivery-expired",
            summary: TruncateSummary($"Quality Studio verdict delivery expired for {cardKey}."),
            body: $"Repository: {repositoryId}\nVerdict key: {key}\nThe seven-day retry window ended.",
            payload: new { cardKey, repositoryId, key },
            tags: ["quality-studio", "change-review-delivery-expired"]);
        return EmitAsync(msg, ct);
    }

    /// <summary>Signals a blocked acceptance lane once per observed lane incident.</summary>
    public Task EmitAcceptanceLaneBlockedAsync(string project, string branch, string? repository,
        string deliverySha, string containment, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantOrchestratorFor(project),
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            jobId: null,
            topic: "acceptance-integration-lane-blocked",
            summary: TruncateSummary($"Acceptance integration needs attention on {project}/{branch}"),
            body: $"Branch: {branch}\nRepository: {repository ?? "(unavailable)"}\n"
                  + $"Delivery: {deliverySha}\nPublished containment: {containment}\n"
                  + "Completed cards with published deliveries remain completed. Inspect the integration lane and checkout status.",
            payload: new { branch, repository, deliverySha, containment },
            tags: ["acceptance-integration", $"branch:{branch}"]);
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits one terminal operator-feed event for a host-owned provider sign-in.
    /// Device codes and credentials are intentionally absent from this contract.
    /// </summary>
    public Task EmitProviderSignInAsync(
        string host,
        string provider,
        string actor,
        string outcome,
        CancellationToken ct = default)
    {
        var severity = outcome == "completed" ? "Info" : "Warn";
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "action",
            severity: severity,
            project: null,
            jobId: null,
            topic: "provider_sign_in",
            summary: TruncateSummary($"{provider} sign-in on {host}: {outcome}"),
            payload: new { host, provider, actor, outcome },
            tags: new[] { "provider-sign-in", $"provider:{provider}", $"outcome:{outcome}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits one acute operator-feed alarm of the control plane audit trail
    /// (security model SM-1): a chain that no longer verifies, a gap or
    /// mismatch against the off-host sink, or a sink that stopped accepting
    /// entries. The caller de-duplicates, so one condition is one event.
    /// </summary>
    public Task EmitLineGuardianAsync(string project, string incident, string kind, string summary,
        CancellationToken ct = default)
        => EmitAsync(NewMessage(participantId: "persona:line-guardian:" + project,
            role: "system", kind: "observation", severity: "Info", project: project,
            topic: "line_guardian_" + kind, summary: TruncateSummary(summary),
            payload: new { incident, kind }, tags: ["line-guardian", "incident:" + incident]), ct);

    /// <summary>
    /// AGT-4744: the Studio API passed a share of its memory limit. The event
    /// belongs to the installation, not a project. The monitor raises one
    /// event per level and crossing and sends it again while the append fails.
    /// </summary>
    public Task<bool> EmitApiMemoryPressureAsync(AgentStudio.Diagnostics.ApiMemoryCrossing crossing, CancellationToken ct = default)
    {
        var critical = crossing.Level == AgentStudio.Diagnostics.ApiMemoryPolicy.Critical;
        var top = crossing.TopConsumers.FirstOrDefault();
        var summary = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Studio API memory at {crossing.Percent:0.#} % of its limit "
            + $"({crossing.UsedBytes / 1073741824.0:0.0} of {crossing.LimitBytes / 1073741824.0:0.0} GiB).")
            + (top is null ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $" Largest owner: {top.Owner}.{top.Field}, about {top.EstimatedBytes / 1048576.0:0} MiB."));
        return TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system",
            kind: critical ? "error" : "observation", severity: critical ? "High" : "Warn",
            project: null, jobId: null, topic: "api_memory_pressure",
            summary: TruncateSummary(summary), payload: crossing,
            tags: ["api-memory", "installation", "level:" + crossing.Level]), ct);
    }

    /// <summary>
    /// AGT-4797: the Studio API allocated faster, or ran gen2 collections more
    /// often, than its churn limits over the whole churn window. The event
    /// belongs to the installation; the monitor raises one event per sustained
    /// episode and sends it again while the append fails.
    /// </summary>
    public Task<bool> EmitApiMemoryChurnAsync(AgentStudio.Diagnostics.ApiMemoryChurnCrossing crossing, CancellationToken ct = default)
    {
        var summary = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Studio API memory churn over {crossing.WindowSeconds / 60:0} minutes: "
            + $"{crossing.AllocationBytesPerSecond / 1048576:0} MiB allocated per second, "
            + $"{crossing.Gen2PerMinute:0.#} gen2 collections per minute, "
            + $"{crossing.GcPausePercent:0.#} % of the time in GC pauses.");
        return TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system",
            kind: "observation", severity: "Warn",
            project: null, jobId: null, topic: "api_memory_churn",
            summary: TruncateSummary(summary), payload: crossing,
            tags: ["api-memory", "installation", .. crossing.Reasons.Select(reason => "churn:" + reason)]), ct);
    }

    /// <summary>
    /// AGT-5414: a bounded cache dropped its values faster than it used them.
    /// The event belongs to the installation; the monitor raises one event per
    /// finding and sends it again while the append fails.
    /// </summary>
    public Task<bool> EmitApiMemoryCacheWithoutEffectAsync(AgentStudio.Diagnostics.ApiCacheFinding finding, CancellationToken ct = default)
        => TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system",
            kind: "observation", severity: "Warn",
            project: null, jobId: null, topic: "api_memory_cache_without_effect",
            summary: TruncateSummary(finding.Describe()), payload: finding,
            tags: ["api-memory", "installation"]), ct);

    internal Task<bool> EmitGitMaintenanceWarningAsync(GitMaintenanceWarning warning, CancellationToken ct)
        => TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system", kind: "observation",
            severity: "Warn", project: null, topic: "git_maintenance_failed",
            summary: TruncateSummary($"Git garbage collection failed twice in a row in {warning.GitDirectory}."),
            createdAt: warning.StartedAtUtc.UtcDateTime,
            payload: new { warning.GitDirectory, warning.ExitCode },
            tags: ["git-maintenance", "installation"]) with { Id = warning.Id }, ct);

    internal Task<bool> EmitStudioDataIssueAsync(string id, string kind, string sha, string path, string error)
    {
        if (Workspace() is not { Length: > 0 } workspace) return Task.FromResult(false);
        if (_store.GetById(workspace, null, id) is not null) return Task.FromResult(true);
        var summary = $"Studio data repository: {path}. {error}";
        return TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system", kind: "advisory",
            severity: "Warn", project: null, topic: "studio_data_repository_" + kind,
            summary: TruncateSummary(summary), body: summary, payload: new { sha, path, error },
            tags: ["studio-data", "installation"]) with { Id = id }, default);
    }

    public Task<bool> EmitApiLatencyWarningAsync(AgentStudio.Diagnostics.ApiLatencyCrossing crossing, CancellationToken ct = default)
    {
        var summary = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Studio API {crossing.Method} {crossing.Route} p95 was {crossing.P95Ms:0.#} ms "
            + $"over {crossing.Count} requests in {crossing.WindowMinutes} minutes (threshold {crossing.ThresholdMs:0.#} ms).");
        return TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system",
            kind: "observation", severity: "Warn", project: null, jobId: null, topic: "api_latency_warning",
            createdAt: crossing.DetectedAtUtc.UtcDateTime,
            summary: TruncateSummary(summary), payload: crossing, tags: ["api-latency", "installation"]), ct);
    }

    public Task<bool> EmitCredentialLifecycleWarningAsync(CredentialLifecycleWarningDto warning, CancellationToken ct = default)
        => TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system", kind: "observation",
            severity: "High", project: null, jobId: null, topic: "credential_lifecycle_warning",
            summary: TruncateSummary($"Owner: credential {warning.Subject} due {warning.DueAt:yyyy-MM-dd} ({warning.ThresholdDays}-day warning): {warning.CredentialId}."),
            payload: warning, tags: ["credential-lifecycle", "owner", warning.Subject]), ct);

    /// <summary>
    /// Tells the operator at startup that integration publication has no usable runtime
    /// compatibility artifact catalog, naming the setting to provision (AGT-4758).
    /// </summary>
    public Task<bool> EmitRuntimeCompatibilityUnavailableAsync(string setting, string message, CancellationToken ct = default)
        => TryEmitAsync(NewMessage(participantId: ParticipantRuntime, role: "system", kind: "advisory",
            severity: "Warn", project: null, jobId: null, topic: "runtime_compatibility_unavailable",
            summary: TruncateSummary(message), payload: new { setting },
            tags: ["runtime-compatibility", $"setting:{setting}"]), ct);

    public async Task EmitControlPlaneAuditAlertAsync(string code, string message, long? sequence, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "error",
            severity: "High",
            project: null,
            jobId: null,
            topic: "control_plane_audit_alert",
            summary: TruncateSummary($"Audit trail: {message}"),
            payload: new { code, message, sequence },
            tags: new[] { "control-plane-audit", $"alert:{code}" });
        // Audit alarms need a visible delivery failure. Let the monitor log it once,
        // naming the alert, instead of swallowing it in the best-effort bus warning.
        var workspace = Workspace();
        if (string.IsNullOrWhiteSpace(workspace))
            throw new InvalidOperationException("TaskRepository is not configured for audit alert delivery.");
        await _store.AppendAsync(workspace, msg, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells the Owner about one use of the operator kill switch (security
    /// model SM-2): all operator access ended, one session ended, or a drill
    /// that passed or failed. One use is one event. Returns whether the event
    /// was appended, so the caller can send it again later.
    /// </summary>
    public Task<bool> EmitOperatorKillSwitchAsync(string kind, string trigger, string summary, bool acute, object payload,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "observation",
            severity: acute ? "High" : "Info",
            project: null,
            jobId: null,
            topic: "operator_kill_switch",
            summary: TruncateSummary(summary),
            payload: payload,
            tags: new[] { "operator-kill-switch", $"kind:{kind}", $"trigger:{trigger}" });
        return TryEmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits one operator-feed notice for a new approval request of an operator
    /// session (security model SM-5). It links to the request in Settings &gt;
    /// Access; the decision itself needs the Owner's session and a step-up.
    /// </summary>
    public Task EmitOperatorApprovalRequestedAsync(string approvalId, string operation, string message, string link, CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "action",
            severity: "High",
            project: null,
            topic: "operator_approval_requested",
            summary: TruncateSummary(message),
            payload: new { approvalId, operation, link },
            artifacts: [new AgentArtifactRef { Kind = "link", Uri = link, Label = "Open approval request" }],
            tags: new[] { "operator-approval", $"operation:{operation}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Emits one operator-feed alarm for an execution host whose agent-host
    /// release has been older than the Stable release for longer than the grace
    /// window (AGT-2826). The caller de-duplicates, so one drift is one event.
    /// </summary>
    public Task EmitHostReleaseDriftAsync(
        string hostId,
        string runnerId,
        string role,
        string releaseId,
        string stableVersion,
        double behindHours,
        string reason,
        CancellationToken ct = default,
        bool differs = false)
    {
        var age = behindHours >= 48
            ? $"{Math.Round(behindHours / 24)} days"
            : $"{Math.Round(behindHours)} hours";
        var summary = differs
            ? $"{hostId} ({role}) runs release {releaseId}, a different build than Stable {stableVersion}, for {age}."
            : $"{hostId} ({role}) runs release {releaseId}, {age} behind Stable {stableVersion}.";
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "error",
            severity: "Warn",
            project: null,
            jobId: null,
            topic: "host_release_drift",
            summary: TruncateSummary(summary),
            body: reason,
            payload: new { hostId, runnerId, role, releaseId, stableVersion, behindHours, differs },
            tags: new[] { "host-release-drift", $"host:{hostId}", $"runner:{runnerId}" });
        // This producer retries failed alarms, so it must observe append failures.
        var workspace = Workspace();
        if (string.IsNullOrWhiteSpace(workspace))
            throw new InvalidOperationException("Host release alarm requires TaskRepository.");
        return _store.AppendAsync(workspace, msg, ct);
    }

    /// <summary>
    /// AGT-4790: emits one operator-feed alarm for a run attempt whose
    /// completion has stayed pending longer than the threshold. The card's
    /// next claim is refused until the server acknowledges that completion.
    /// The caller de-duplicates per attempt and retries a failed append.
    /// </summary>
    public Task EmitCompletionPendingOverdueAsync(
        string project,
        string jobId,
        string taskKey,
        string attemptId,
        string? executorId,
        DateTime pendingSince,
        string summary,
        string recovery,
        CancellationToken ct = default)
    {
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: "error",
            severity: "Warn",
            project: project,
            jobId: jobId,
            runId: attemptId,
            topic: "completion_pending_overdue",
            summary: TruncateSummary(summary),
            body: recovery,
            payload: new { taskKey, attemptId, executorId, pendingSince },
            tags: new[] { "completion-pending", $"task:{taskKey}", $"attempt:{attemptId}" });
        var workspace = Workspace();
        if (string.IsNullOrWhiteSpace(workspace))
            throw new InvalidOperationException("Completion pending alarm requires TaskRepository.");
        return _store.AppendAsync(workspace, msg, ct);
    }

    /// <summary>Emits one typed runner-link transition for the operator feed.</summary>
    public Task EmitRunnerLinkTransitionAsync(
        string transition,
        string runnerId,
        string? error,
        int attempt,
        CancellationToken ct = default)
    {
        var severity = transition == "link_up" ? "Info" : "Warn";
        var summary = transition == "link_up"
            ? $"Runner link {runnerId} is up."
            : $"Runner link {runnerId}: {transition}{(string.IsNullOrWhiteSpace(error) ? "." : $" ({error})")}";
        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "system",
            kind: transition == "link_up" ? "lifecycle" : "error",
            severity: severity,
            project: null,
            topic: transition,
            summary: TruncateSummary(summary),
            payload: new { runnerId, error, attempt },
            tags: new[] { "runner-link", transition, $"runner:{runnerId}" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Token-usage attribution for one orchestrator turn or supporting-agent
    /// call. The aggregate rollup view stays in <c>orchestrator.jsonl</c> /
    /// the token summary service; the bus carries one event per recorded
    /// usage so the timeline shows which turn was expensive. Completes with
    /// <c>true</c> once the row is in the ledger and <c>false</c> when it was
    /// not written (append failure or no workspace), so a caller whose only
    /// usage record is this row can observe the loss (AGT-2986).
    /// <paramref name="attributedProject"/> names the project of a row that
    /// stays in the workspace scope (ad-hoc calls): it rides as a
    /// <see cref="TokenUsageAttribution.ProjectTagPrefix"/> tag so cost views
    /// can attribute the row without moving it out of the workspace ledger.
    /// </summary>
    public Task<bool> EmitTokenUsageAsync(string? project, string? jobId, string participantId, string? topic, OrchestratorTokenUsage usage, DateTime? createdAt = null, CancellationToken ct = default, string? attributedProject = null)
    {
        if (usage == null) return Task.FromResult(false);
        var input  = (long)usage.InputTokens;
        var output = (long)usage.OutputTokens;
        var cacheRead   = (long)usage.CacheReadTokens;
        var cacheWrite  = (long)usage.CacheCreationTokens;

        var tokens = new AgentMessageTokens(
            Input: input,
            Output: output,
            CacheRead: cacheRead == 0 ? null : cacheRead,
            CacheWrite: cacheWrite == 0 ? null : cacheWrite,
            Model: usage.Model,
            Dollars: null,
            ThinkingLevel: usage.ThinkingLevel,
            InputIncludesCached: usage.InputIncludesCached,
            UsageNormalization: usage.UsageNormalization,
            PinnedModel: usage.PinnedModel,
            ModelMismatch: usage.ModelMismatch,
            CliType: usage.CliType,
            ReasoningOutput: usage.ReasoningTokens,
            FirstEventAt: usage.FirstEventAt,
            FirstTextAt: usage.FirstTextAt,
            // Producers on another host (remote chat turns) set Host; every
            // other caller runs in-process on the workstation (AGT-2986).
            Host: string.IsNullOrWhiteSpace(usage.Host) ? TokenUsageHost.Local : usage.Host);

        var msg = NewMessage(
            participantId: participantId,
            role: "evidence",
            kind: "token-usage",
            severity: "Info",
            project: project,
            jobId: jobId,
            topic: topic ?? "orchestrator-turn",
            summary: TruncateSummary($"tokens: in={input} out={output} model={usage.Model ?? "?"}"),
            createdAt: createdAt,
            tokens: tokens,
            tags: string.IsNullOrWhiteSpace(project) && !string.IsNullOrWhiteSpace(attributedProject)
                ? new[] { "token-usage", TokenUsageAttribution.ProjectTagPrefix + attributedProject.Trim() }
                : new[] { "token-usage" });
        return TryEmitAsync(msg, ct);
    }

    /// <summary>
    /// Token-usage attribution with optional context-window snapshot and
    /// per-turn latency. Preferred over <see cref="EmitTokenUsageAsync(string, string?, string, string?, OrchestratorTokenUsage, CancellationToken)"/>
    /// when the runner has access to the parsed CLI frame (full
    /// <see cref="ParsedTurnUsage"/>) and timing markers.
    /// </summary>
    public Task EmitTokenUsageRichAsync(
        string project,
        string? jobId,
        string? runId,
        string participantId,
        string? topic,
        ParsedTurnUsage usage,
        AgentMessageLatency? latency = null,
        string? correlationId = null,
        string? thinkingLevel = null,
        string? cliType = null,
        CancellationToken ct = default)
    {
        if (usage == null) return Task.CompletedTask;

        // The CLI frame reports the model but never the reasoning level, so the
        // level is the caller's knowledge (the resolved execution / step
        // config). Recording it here makes model+level the call's identity in
        // the ledger instead of a later guess (AGT-2811).
        // The rich path is the workstation runner's own emit, so the host is
        // local; remote runs reach the ledger through task receipts (AGT-2986).
        var tokens = usage.ToBusTokens() with
        {
            ThinkingLevel = thinkingLevel,
            CliType = string.IsNullOrWhiteSpace(cliType) ? null : cliType.Trim().ToLowerInvariant(),
            Host = TokenUsageHost.Local,
        };
        var pct = usage.ContextWindow?.TotalSize is { } total and > 0
            ? $" ctx={usage.ContextUsed * 100 / total}%"
            : string.Empty;
        var ttfb = latency?.TtfbMs is { } t ? $" ttfb={t}ms" : string.Empty;
        var summary = TruncateSummary(
            $"tokens: in={usage.Input} out={usage.Output} model={usage.Model ?? "?"}{pct}{ttfb}");

        var msg = NewMessage(
            participantId: participantId,
            role: "evidence",
            kind: "token-usage",
            severity: "Info",
            project: project,
            jobId: jobId,
            runId: runId,
            topic: topic ?? "orchestrator-turn",
            summary: summary,
            tokens: tokens,
            latency: latency,
            correlationId: correlationId,
            tags: new[] { "token-usage" });
        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// <summary>
    /// Quota-snapshot observation for one run boundary (AGT-2100). Emitted at
    /// run-start and run-end, this mirrors the currently CACHED quota snapshot
    /// for the CLI that ran - all windows, plus the snapshot's age so a reader
    /// can tell a fresh reading from a stale one. It never forces a fresh probe;
    /// the caller passes whatever <see cref="QuotaService.GetCachedFor"/> holds
    /// (null when nothing is cached). The compact payload is a
    /// <see cref="QuotaSnapshotEvent"/> so downstream cap-forecast tooling reads
    /// one line of stable-named JSON per event.
    /// </summary>
    public Task EmitQuotaSnapshotAsync(
        string? project,
        string? jobId,
        string? runId,
        string cliType,
        string? model,
        string? thinkingLevel,
        string phase,
        QuotaSnapshot? snapshot,
        TimeSpan ttl,
        DateTime? createdAt = null,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var evt = QuotaSnapshotEventBuilder.Build(
            phase, cliType, model, thinkingLevel, snapshot, ttl, now, runId, jobId);

        var msg = NewMessage(
            participantId: ParticipantRuntime,
            role: "evidence",
            kind: "observation",
            severity: "Info",
            project: project,
            jobId: jobId,
            runId: runId,
            topic: "quota-snapshot",
            summary: QuotaSnapshotEventBuilder.Summarize(evt),
            createdAt: createdAt,
            payload: evt,
            tags: new[] { "quota-snapshot", $"phase:{evt.Phase}", $"cli:{cliType}" });
        return EmitAsync(msg, ct);
    }

    /// Free-form structured event emit. Awaitable, so tests and future
    /// producers that want backpressure can chain off the result. Production
    /// callers should discard the task (<c>_ = bridge.EmitAsync(...)</c>) so
    /// the canonical write path is never slowed by bus I/O.
    /// </summary>
    /// <remarks>
    /// Append failures are caught and logged - they never propagate. The bus
    /// is observability; a write failure must not break the producer.
    /// </remarks>
    public Task EmitAsync(AgentMessage message, CancellationToken ct = default) => TryEmitAsync(message, ct);

    /// <summary>
    /// <see cref="EmitAsync"/> that reports whether the message was appended.
    /// Failures are still logged here and never thrown.
    /// </summary>
    private async Task<bool> TryEmitAsync(AgentMessage message, CancellationToken ct)
    {
        var ws = Workspace();
        if (string.IsNullOrWhiteSpace(ws))
        {
            _logger.LogDebug("Bus emit skipped: TaskRepository not configured ({Kind} {Topic})", message.Kind, message.Topic);
            return false;
        }
        try
        {
            await _store.AppendAsync(ws!, message, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bus append failed: kind={Kind} topic={Topic} job={Job}", message.Kind, message.Topic, message.JobId);
            return false;
        }
    }

    private AgentMessage NewMessage(
        string participantId,
        string role,
        string kind,
        string? severity,
        string? project,
        string? jobId = null,
        string? runId = null,
        string? cliSessionId = null,
        string? topic = null,
        string? summary = null,
        string? body = null,
        DateTime? createdAt = null,
        object? payload = null,
        AgentMessageTokens? tokens = null,
        AgentMessageLatency? latency = null,
        IReadOnlyList<AgentArtifactRef>? artifacts = null,
        IReadOnlyList<string>? tags = null,
        string? correlationId = null,
        string? replyToId = null)
    {
        var ts = createdAt ?? _time.GetUtcNow().UtcDateTime;
        if (ts.Kind != DateTimeKind.Utc) ts = DateTime.SpecifyKind(ts, DateTimeKind.Utc);
        JsonElement? payloadElement = null;
        if (payload != null)
        {
            var json = JsonSerializer.SerializeToElement(payload, PayloadOptions);
            payloadElement = json;
        }
        return new AgentMessage
        {
            Id = NewId(),
            CreatedAt = ts,
            ParticipantId = participantId,
            Role = role,
            Kind = kind,
            Severity = severity,
            Project = project,
            JobId = jobId,
            RunId = runId,
            CliSessionId = cliSessionId,
            Topic = topic,
            Summary = summary,
            Body = body,
            Tokens = tokens,
            Latency = latency,
            Artifacts = artifacts,
            Payload = payloadElement,
            Tags = tags,
            CorrelationId = correlationId,
            ReplyToId = replyToId,
        };
    }

    private static string TruncateSummary(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "(empty)";
        return s.Length <= 280 ? s : s[..277] + "...";
    }

    private static AgentArtifactRef LogSliceArtifact(TaskInfo info)
    {
        return new AgentArtifactRef
        {
            Kind = "log-slice",
            Uri = TaskPaths.CliOutputLog(info.FolderPath),
            Label = "cli-output.log",
        };
    }

    private static AgentArtifactRef SupervisorAdvisoryArtifact(SupervisorAdvisory a)
    {
        return new AgentArtifactRef
        {
            Kind = "supervisor-advisory",
            Uri = $"observations.jsonl#{a.Project}",
            Label = a.Topic,
        };
    }

    private static AgentArtifactRef SupervisorInterventionArtifact(SupervisorIntervention i)
    {
        return new AgentArtifactRef
        {
            Kind = "supervisor-intervention",
            Uri = $"interventions.jsonl#{i.Project}",
            Label = i.Kind.ToString(),
        };
    }

    // ---------------------------------------------------------------------
    // Supporting-agent bridge: explicit user-triggered meta workers (roadmap
    // alignment, security audit, docs drift, UX/UI council, source-map skill,
    // architecture review, ...). Each report run produces one bus message
    // referencing the durable artifacts under
    // <c>logs/analysis/&lt;project&gt;/&lt;reportId&gt;.{md,json}</c>. The bus
    // never edits source code; supporting agents are observability + decision
    // records, not coding-agent extensions. See
    // <c>docs/system/architecture/bus/agent-message-bus.md</c> section "Supporting agents" and
    // <c>docs/system/reports/analysis-reports.md</c> section 11.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Stable participant id for a supporting-agent topic.
    /// Convention: <c>support:&lt;topic&gt;</c>, e.g.
    /// <c>support:roadmap-alignment</c>, <c>support:security-audit</c>.
    /// </summary>
    public static string ParticipantSupportingFor(string topic)
    {
        var slug = SafeKebab(topic);
        return $"support:{slug}";
    }

    /// <summary>
    /// Idempotently register a <c>SupportingAgent</c> participant in the
    /// workspace registry. Safe to call before every emit; the store
    /// overwrites on identical id.
    /// </summary>
    public async Task RegisterSupportingAgentAsync(
        string topic,
        string displayName,
        string? cli = null,
        string? skill = null,
        string? project = null,
        CancellationToken ct = default)
    {
        var ws = Workspace();
        if (string.IsNullOrWhiteSpace(ws)) return;
        var participant = new AgentParticipant
        {
            Id = ParticipantSupportingFor(topic),
            Kind = "SupportingAgent",
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? topic : displayName,
            Cli = cli,
            Skill = string.IsNullOrWhiteSpace(skill) ? topic : skill,
            Project = project,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        };
        try { await _store.RegisterParticipantAsync(ws!, participant, ct).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Bus participant register skipped for {Id}", participant.Id); }
    }

    /// <summary>
    /// Emit one bus message that mirrors a supporting-agent
    /// <see cref="AnalysisReport"/> run (e.g. roadmap alignment review,
    /// security audit, docs drift). The Markdown sibling and the optional
    /// JSON sidecar remain canonical on disk under
    /// <c>logs/analysis/</c>; this projection lets the timeline see the run
    /// alongside coding-agent activity and lets a reviewer drill from the
    /// timeline back to the report files.
    /// </summary>
    /// <param name="project">Project slug. Workspace-scoped reports pass
    /// <c>null</c>.</param>
    /// <param name="topic">Analysis topic slug (<c>roadmap-alignment</c>,
    /// <c>docs-drift</c>, <c>security-audit</c>, ...). Drives the participant
    /// id and the topic tag.</param>
    /// <param name="reportId">Stable report id (ULID/UUID v7).</param>
    /// <param name="summary">One-line verdict for the timeline. Truncated to
    /// the bus 280-char limit.</param>
    /// <param name="severity">Analysis-report severity
    /// (<c>Info|Warn|High|Critical</c>). The bus envelope's
    /// <c>severity</c> is capped at <c>High</c>; the original analysis value
    /// is preserved verbatim under <c>payload.analysisSeverity</c> so the
    /// Critical badge survives the projection.</param>
    /// <param name="parseStatus">One of <c>Structured</c>,
    /// <c>Unstructured</c>, <c>MalformedJson</c>. Drives the
    /// <c>parse-*</c> tag and is mirrored on the payload so the UI can render
    /// the raw-fallback warning without re-reading the report.</param>
    /// <param name="markdownPath">Absolute path to the Markdown sibling. The
    /// bus stores the reference; no bytes are inlined.</param>
    /// <param name="jsonSidecarPath">Optional absolute path to the JSON
    /// sidecar when <paramref name="parseStatus"/> is <c>Structured</c>.</param>
    /// <param name="jobId">Optional job slug when the report scope is
    /// <c>Task</c> or <c>Run</c>.</param>
    /// <param name="cli">Optional CLI driver that produced the agent reply
    /// (claude / codex / gemini). Recorded on the participant
    /// registry, surfaced as a tag (<c>cli-&lt;name&gt;</c>) on the message.</param>
    /// <param name="skill">Optional skill or workflow id; surfaced as a tag
    /// (<c>skill-&lt;name&gt;</c>) so the UI can filter by reusable workflow.</param>
    /// <param name="participantId">Override participant id. Defaults to
    /// <c>support:&lt;topic&gt;</c>.</param>
    /// <param name="parseError">When <paramref name="parseStatus"/> is
    /// <c>MalformedJson</c>, the parser error text. Surfaced verbatim on the
    /// payload so the user-visible warning ("the agent reply did not parse")
    /// is one bus query away.</param>
    /// <param name="body">Optional longer-form body (the rendered Markdown
    /// verdict, an extracted finding list, etc.). Heavy evidence stays in the
    /// referenced artifacts.</param>
    /// <param name="tokens">Optional per-call token attribution for
    /// supporting-jobs token accounting. Kept distinct from job tokens
    /// (coding agent) and orchestrator tokens; the participant id
    /// (<c>support:*</c>) is the discriminator the rollup view groups on.</param>
    /// <param name="correlationId">Optional correlation id tying this
    /// message to the originating user request or report.</param>
    /// <param name="createdAt">Optional explicit creation time. Defaults to
    /// the injected <see cref="TimeProvider"/>.</param>
    public Task EmitSupportingAgentReportAsync(
        string? project,
        string topic,
        string reportId,
        string summary,
        string severity,
        string parseStatus,
        string markdownPath,
        string? jsonSidecarPath = null,
        string? jobId = null,
        string? cli = null,
        string? skill = null,
        string? participantId = null,
        string? parseError = null,
        string? body = null,
        AgentMessageTokens? tokens = null,
        string? correlationId = null,
        DateTime? createdAt = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(reportId))
            return Task.CompletedTask;

        var pid = string.IsNullOrWhiteSpace(participantId)
            ? ParticipantSupportingFor(topic)
            : participantId!;
        var topicSlug = SafeKebab(topic);
        var parseSlug = SafeKebab(parseStatus);
        var busSeverity = MapAnalysisSeverityToBusSeverity(severity);

        var artifacts = new List<AgentArtifactRef>();
        if (!string.IsNullOrWhiteSpace(markdownPath))
        {
            artifacts.Add(new AgentArtifactRef
            {
                Kind = "markdown-report",
                Uri = markdownPath,
                Label = $"{topicSlug}/{reportId}.md",
            });
        }
        if (!string.IsNullOrWhiteSpace(jsonSidecarPath))
        {
            artifacts.Add(new AgentArtifactRef
            {
                Kind = "json-document",
                Uri = jsonSidecarPath!,
                Label = $"{topicSlug}/{reportId}.json",
            });
        }

        var tags = new List<string> { "supporting-agent", topicSlug, $"parse-{parseSlug}" };
        if (!string.IsNullOrWhiteSpace(cli)) tags.Add($"cli-{SafeKebab(cli)}");
        if (!string.IsNullOrWhiteSpace(skill)) tags.Add($"skill-{SafeKebab(skill)}");

        // Structured + Unstructured carry a typed verdict, so they map to
        // kind:decision. MalformedJson is an inspection record without a
        // typed verdict the app can act on, so it lands as kind:observation
        // and the warning surfaces in the payload + parse-malformedjson tag.
        var kind = parseStatus.Equals("MalformedJson", StringComparison.OrdinalIgnoreCase)
            ? "observation"
            : "decision";

        var msg = NewMessage(
            participantId: pid,
            role: "evidence",
            kind: kind,
            severity: busSeverity,
            project: project,
            jobId: jobId,
            topic: topicSlug,
            summary: TruncateSummary(summary),
            body: body,
            createdAt: createdAt,
            artifacts: artifacts,
            tokens: tokens,
            correlationId: correlationId,
            payload: new
            {
                reportId,
                topic = topicSlug,
                parseStatus,
                analysisSeverity = severity,
                parseError,
                cli,
                skill,
            },
            tags: tags);

        return EmitAsync(msg, ct);
    }

    /// <summary>
    /// Map the analysis-report severity ladder (Info/Warn/High/Critical) onto
    /// the bus envelope ladder (Info/Warn/High). Critical collapses into
    /// High; the original value is preserved on the payload so the UI badge
    /// can still distinguish the two.
    /// </summary>
    private static string MapAnalysisSeverityToBusSeverity(string severity)
    {
        if (string.IsNullOrWhiteSpace(severity)) return "Info";
        return severity.Trim().ToLowerInvariant() switch
        {
            "critical" => "High",
            "high"     => "High",
            "warn"     => "Warn",
            _           => "Info",
        };
    }

    /// <summary>
    /// Lower-case kebab-case slug for tags. The agent-message schema enforces
    /// <c>^[a-z0-9][a-z0-9-]*$</c> on tag values, so we collapse anything
    /// outside <c>[a-z0-9-]</c> into single dashes and strip leading/trailing
    /// dashes.
    /// </summary>
    private static string SafeKebab(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (ch >= 'a' && ch <= 'z') sb.Append(ch);
            else if (ch >= '0' && ch <= '9') sb.Append(ch);
            else if (ch == '-') sb.Append('-');
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length == 0 ? "unknown" : s;
    }
}

/// <summary>Attribution of an orchestrator decision to a model or rule.</summary>
public sealed record OrchestratorDecisionPayload(
    string DecidedBy,
    string? DecidedByModel,
    string? DecidedByThinkingLevel,
    string? DecidedByModelSource);
