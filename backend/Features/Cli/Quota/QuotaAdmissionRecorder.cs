using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>
/// Shared "make the decision visible" tee for admission paths that do not
/// live inside <see cref="AgentStudio.Runner.ProjectRunner"/> (remote claims,
/// review claims, task-scoped one-shots, and project chat). Writes the same
/// structured log line, task timeline
/// event, chat note, and load-distribution feed entry that
/// <c>ProjectRunner.EmitQuotaAdmissionDecision</c> / the
/// <c>quota_fallback_activated</c> block write for a local launch, so every
/// execution path documents its decision the same way (AGT-2751) even though
/// each path resolves the plan at a different point in its own code.
/// </summary>
public sealed class QuotaAdmissionRecorder
{
    private readonly TimelineLog _timeline;
    private readonly OrchestratorChatLog _chatLog;
    private readonly OrchestratorLog _orchestratorLog;
    private readonly ILogger<QuotaAdmissionRecorder> _logger;
    private readonly ModelSelectionLedger? _ledger;
    private readonly ConcurrentDictionary<string, string> _selectionIds = new();
    private readonly ConcurrentDictionary<string, string> _lastDecisionByJob = new();

    public QuotaAdmissionRecorder(
        TimelineLog timeline,
        OrchestratorChatLog chatLog,
        OrchestratorLog orchestratorLog,
        ILogger<QuotaAdmissionRecorder> logger,
        ModelSelectionLedger? ledger = null)
    {
        _timeline = timeline;
        _chatLog = chatLog;
        _orchestratorLog = orchestratorLog;
        _logger = logger;
        _ledger = ledger;
    }

    /// <summary>
    /// Record a pre-launch/pre-claim admission decision for a job not driven
    /// through <see cref="AgentStudio.Runner.ProjectRunner"/>. Mirrors
    /// <c>ProjectRunner.EmitQuotaAdmissionDecision</c>: always a structured log
    /// line, and - for anything other than a silent healthy launch - a task
    /// timeline entry, a chat note, and a load-distribution feed line.
    /// De-duplicated per job so a runner that re-polls the same deferred card
    /// does not spam its timeline.
    /// </summary>
    public void EmitAdmissionDecision(
        TaskInfo info, QuotaAdmissionPlan plan, string source, string? decisionIdentity = null,
        string? host = null, string? attemptId = null, string? stepId = null)
    {
        var warning = plan.ProjectionWarning;
        var logLevel = warning is null ? LogLevel.Information : LogLevel.Warning;
        var key = $"{source}|{plan.Outcome}|{plan.CliType}|{plan.Model}|{plan.ThinkingLevel}|{plan.Reason}|{plan.BetterCandidates?.EvidenceSnapshot}";
        var jobKey = $"{info.WatchPath}|{info.Id}|{decisionIdentity}";
        var changed = TryReserveDecision(jobKey, key);
        if (source != "review-claim" || changed)
            _logger.Log(
                logLevel,
                "cli_quota_admission_decision source={Source} jobId={JobId} project={Project} outcome={Outcome} cli={Cli} model={Model} isFallback={IsFallback} reason={Reason}",
                source, info.Id, info.ProjectName, plan.Outcome, plan.CliType, plan.Model ?? "<default>", plan.IsFallback, plan.Reason);
        if (!changed)
        {
            // The task timeline stays quiet, while the ledger records how many
            // times the same card was held by this decision.
            if (plan.IsDeferred)
                RecordSelection(plan, source, info.ProjectName, info.TaskKey, info.CliType, info.Model,
                    host, attemptId, stepId);
            return;
        }
        var selectionId = RecordSelection(plan, source, info.ProjectName, info.TaskKey, info.CliType, info.Model,
            host, attemptId, stepId);
        if (selectionId is not null) _selectionIds[$"{info.Id}|{source}"] = selectionId;

        // Keep every admission boundary in the durable decision log. The
        // usage report uses the latest boundary for a job to determine whether
        // a better candidate existed when each token-bearing call ran.
        _orchestratorLog.Append(info.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.LoadDistribution,
            JobId = info.Id,
            Summary = plan.Reason,
            Reasoning = QuotaAdmissionPlanner.DescribeLoadNumbers(plan),
            BetterCandidates = plan.BetterCandidates,
            ModelFallback = plan.ModelFallback,
        });

        if (plan.Outcome == QuotaAdmissionOutcome.LaunchPrimary
            && warning is null
            && plan.BetterCandidates is null && selectionId is null) return;

        _chatLog.Append(info, OrchestratorMessageKind.Decision, "[quota-admission] " + plan.Reason);
        _timeline.Append(
            info.FolderPath,
            TimelineEventKinds.QuotaAdmissionDecision,
            TimelineActors.System,
            summary: plan.Reason,
            details: new()
            {
                ["source"] = source,
                ["outcome"] = plan.Outcome.ToString(),
                ["cli"] = plan.CliType,
                ["model"] = plan.Model ?? string.Empty,
                ["isFallback"] = plan.IsFallback ? "true" : "false",
                ["projectionWarning"] = warning?.Reason ?? string.Empty,
                ["betterCandidates"] = SerializeCandidates(plan.BetterCandidates),
                ["matrixUrl"] = plan.BetterCandidates?.MatrixUrl ?? string.Empty,
                ["modelFallback"] = plan.ModelFallback is null
                    ? string.Empty
                    : JsonSerializer.Serialize(plan.ModelFallback),
                ["selectionEventId"] = selectionId ?? string.Empty,
                ["reasonCode"] = plan.ReasonCode ?? string.Empty,
            });
    }

    private bool TryReserveDecision(string jobKey, string decision)
    {
        while (true)
        {
            if (!_lastDecisionByJob.TryGetValue(jobKey, out var previous))
            {
                if (_lastDecisionByJob.TryAdd(jobKey, decision)) return true;
                continue;
            }
            if (previous == decision) return false;
            if (_lastDecisionByJob.TryUpdate(jobKey, decision, previous)) return true;
        }
    }

    internal static string SerializeCandidates(BetterCandidateNote? note)
        => note is null ? string.Empty : JsonSerializer.Serialize(note);

    /// <summary>
    /// Record a workspace-level one-shot that has no task or project folder,
    /// such as title generation or prompt enrichment. The structured runtime
    /// log is its durable receipt because there is no narrower timeline.
    /// </summary>
    public void EmitUnscopedAdmissionDecision(QuotaAdmissionPlan plan, string source,
        string? requestedCli = null, string? requestedModel = null, string? project = null)
    {
        RecordSelection(plan, source, project, null, requestedCli, requestedModel);
        _logger.LogInformation(
            "cli_quota_admission_decision source={Source} scope=workspace outcome={Outcome} cli={Cli} model={Model} isFallback={IsFallback} reason={Reason} modelFallback={ModelFallback}",
            source,
            plan.Outcome,
            plan.CliType,
            plan.Model ?? "<default>",
            plan.IsFallback,
            plan.Reason,
            plan.ModelFallback is null ? string.Empty : JsonSerializer.Serialize(plan.ModelFallback));
    }

    internal static string DescribeFallback(CliRouteDecision route, ModelFallbackInfo? fallback)
        => fallback?.Reason is AgentStudio.TaskServer.Contracts.SelectionRules.HostCapability or "host-cli-release"
            ? $"Fallback: {route.CliType}/{route.Model}; {route.Reason}"
            : $"Fallback: {route.CliType}/{route.Model}; reason: quota ({route.Reason})";

    /// <summary>
    /// Record the fallback route and its cause when the claim starts.
    /// Mirrors the <c>cli_quota_fallback_activated</c> block in
    /// <c>ProjectRunner.RunCliAsync</c>.
    /// </summary>
    public void EmitFallbackActivated(
        TaskInfo info,
        string? primaryCli,
        string? primaryModel,
        CliRouteDecision route,
        string source,
        ModelFallbackInfo? modelFallback = null)
    {
        var fallbackNote = DescribeFallback(route, modelFallback);
        _selectionIds.TryGetValue($"{info.Id}|{source}", out var selectionId);
        selectionId ??= _ledger is null ? null : RecordFallback(info, primaryCli, primaryModel, route, source, modelFallback);
        _logger.LogWarning(
            "cli_quota_fallback_activated source={Source} jobId={JobId} primaryCli={PrimaryCli} fallbackCli={FallbackCli} fallbackModel={FallbackModel} reason={Reason}",
            source, info.Id, primaryCli, route.CliType, route.Model, route.Reason);
        _chatLog.Append(info, OrchestratorMessageKind.Decision, "[quota-fallback] " + fallbackNote);
        _timeline.Append(
            info.FolderPath,
            TimelineEventKinds.QuotaFallbackActivated,
            TimelineActors.System,
            summary: fallbackNote,
            details: new()
            {
                ["source"] = source,
                ["primaryCli"] = primaryCli ?? string.Empty,
                ["primaryModel"] = primaryModel ?? string.Empty,
                ["fallbackCli"] = route.CliType,
                ["fallbackModel"] = route.Model ?? string.Empty,
                ["reason"] = modelFallback?.Reason ?? route.FallbackReason ?? "quota-cap",
                ["quotaDetail"] = route.Reason ?? string.Empty,
                ["catalogueVersion"] = route.CatalogueVersion ?? string.Empty,
                ["modelFallback"] = modelFallback is null
                    ? string.Empty
                    : JsonSerializer.Serialize(modelFallback),
                ["selectionEventId"] = selectionId ?? string.Empty,
            });
    }

    /// <summary>
    /// Project-scoped equivalent for chat and one-shot calls that have no task
    /// folder. Load steering is still visible in the shared distribution feed.
    /// </summary>
    public void EmitProjectAdmissionDecision(
        string? watchPath,
        string? projectName,
        QuotaAdmissionPlan plan,
        string source,
        string? requestedCli = null,
        string? requestedModel = null)
    {
        RecordSelection(plan, source, projectName, null, requestedCli, requestedModel);
        _logger.Log(
            plan.ProjectionWarning is null ? LogLevel.Information : LogLevel.Warning,
            "cli_quota_admission_decision source={Source} project={Project} outcome={Outcome} cli={Cli} model={Model} isFallback={IsFallback} reason={Reason}",
            source, projectName, plan.Outcome, plan.CliType, plan.Model ?? "<default>", plan.IsFallback, plan.Reason);
        if (plan.Outcome == QuotaAdmissionOutcome.LaunchPrimary
            && plan.ProjectionWarning is null
            && plan.BetterCandidates is null)
            return;
        if (string.IsNullOrWhiteSpace(watchPath)) return;

        var key = $"project|{projectName}|{source}|{plan.Outcome}|{plan.CliType}|{plan.Model}|{plan.Reason}";
        if (!_lastDecisionByJob.TryAdd(key, key)) return;
        _orchestratorLog.Append(watchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.LoadDistribution,
            Summary = plan.Reason,
            Reasoning = $"{source}; {QuotaAdmissionPlanner.DescribeLoadNumbers(plan)}",
            BetterCandidates = plan.BetterCandidates,
            ModelFallback = plan.ModelFallback,
        });
    }

    private string? RecordSelection(QuotaAdmissionPlan plan, string source, string? project, string? taskKey,
        string? requestedCli, string? requestedModel, string? host = null, string? attemptId = null,
        string? stepId = null)
    {
        if (plan.SelectionEventId is not null) return plan.SelectionEventId;
        if (_ledger is null) return null;
        if (plan.Outcome == QuotaAdmissionOutcome.LaunchPrimary && plan.ProjectionWarning is null)
            return _ledger.ReturnToPrimary(source, project, taskKey,
                new ModelSelectionRoute(plan.CliType, plan.Model, plan.ThinkingLevel), plan.Reason)?.Id;
        var kind = plan.IsFallback ? "switched" : plan.IsDeferred ? "waiting" : "health-marked";
        var fallback = plan.ModelFallback;
        var entry = new ModelSelectionEvent
        {
            Kind = kind, Consumer = source, Host = host, Project = project, TaskKey = taskKey,
            AttemptId = attemptId, StepId = stepId,
            From = new ModelSelectionRoute(requestedCli ?? fallback?.CliType ?? plan.CliType,
                requestedModel ?? fallback?.From ?? plan.Model, plan.ThinkingLevel),
            To = plan.IsFallback ? new ModelSelectionRoute(plan.CliType, plan.Model, plan.ThinkingLevel) : null,
            Rule = plan.IsFallback ? fallback?.Reason ?? "quota-cap" : plan.ReasonCode ?? plan.Outcome.ToString(),
            Reason = plan.Reason,
            Quota = plan.Projection is { } p ? new ModelSelectionQuota(requestedCli, p.WindowLabel,
                p.CurrentUsedPct, p.CapPct, p.ProjectedUsedPct, p.ResetAt, null)
                : fallback is { Window: not null } or { UsedPct: not null }
                    ? new ModelSelectionQuota(requestedCli, fallback.Window, fallback.UsedPct, 95, null, plan.NextResetAt, null)
                    : null,
            Equivalence = fallback?.CatalogueVersion is null ? null : new ModelSelectionEquivalence(null, fallback.CatalogueVersion, "catalogue"),
            ReturnToPrimaryAt = plan.NextResetAt,
        };
        return _ledger.Append(entry) ? entry.Id : null;
    }

    private string? RecordFallback(TaskInfo info, string? primaryCli, string? primaryModel, CliRouteDecision route,
        string source, ModelFallbackInfo? fallback)
    {
        var entry = new ModelSelectionEvent
        {
            Kind = "switched", Consumer = source, Project = info.ProjectName, TaskKey = info.TaskKey,
            From = new ModelSelectionRoute(primaryCli, primaryModel, null),
            To = new ModelSelectionRoute(route.CliType, route.Model, route.ThinkingLevel),
            Rule = fallback?.Reason ?? route.FallbackReason ?? "quota-cap", Reason = route.Reason,
            Equivalence = route.CatalogueVersion is null ? null : new ModelSelectionEquivalence(null, route.CatalogueVersion, "catalogue"),
        };
        return _ledger!.Append(entry) ? entry.Id : null;
    }
}
