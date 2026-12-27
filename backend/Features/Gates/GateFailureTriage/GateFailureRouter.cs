using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Gates;

/// <summary>What the router did with one failed merge gate.</summary>
/// <param name="ParkReason">Formatted <c>[category] sentence</c> when <see cref="Parks"/>; otherwise null.</param>
public sealed record GateFailureRouting(
    GateFailureTriage Triage,
    GateFailureRoute Route,
    string? ParkReason,
    string? CauseKey = null)
{
    /// <summary>The card must be parked with <see cref="ParkReason"/>; otherwise an automatic route owns it.</summary>
    public bool Parks => Route.Parks;
}

/// <summary>Durable record of the last routing, so one gate log causes its side effects once.</summary>
public sealed record GateFailureTriageReceipt
{
    public const string FileName = "gate-triage.json";

    public string LogName { get; init; } = string.Empty;
    public string? DeliverySha { get; init; }
    public GateFailureTriage? Triage { get; init; }
    public GateFailureRoute? Route { get; init; }
    public string? ParkReason { get; init; }
    public string? CauseKey { get; init; }
    public DateTime RoutedAt { get; init; }
    public DateTime? MergeCompletedAt { get; init; }

    /// <summary>
    /// For a run-budget stop: the subject when this gate log was first routed
    /// (AGT-5316). A later change of it allows one new attempt.
    /// </summary>
    public GateRunBudgetSubject? RunBudgetSubject { get; init; }
}

/// <summary>
/// Classifies a failed merge gate and carries out its route (AGT-3009). Called
/// by <see cref="DeliveryChainReconciler"/> at the one point where a red gate
/// used to park the card as an unexplained <c>operator-decision</c>.
/// <para>
/// Classification and routing are the pure
/// <see cref="GateFailureTriagePolicy"/> and <see cref="GateFailureRoutingPolicy"/>.
/// This class owns the reads (gate log, ladder receipts, fleet counter) and the
/// writes: it re-types the durable merge step to the class it decided, starts
/// the one fix round, or opens and joins the cause card through
/// <see cref="FailureInterventionService"/>. It never runs or weakens the gate.
/// </para>
/// </summary>
public sealed class GateFailureRouter
{
    public const string FixRoundSource = "gate-failure-fix-round";

    private static readonly string[] GateLogPrefixes =
    [
        IntegrationGateJournal.PreDevelopBuildGateStep,
        "pre-main-test-gate",
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly ProjectSettingsService _settings;
    private readonly TimelineLog _timeline;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GateFailureRouter> _logger;
    private readonly IGateFailureFingerprintCounter? _counter;
    private readonly FailureInterventionService? _interventions;
    private readonly TaskRunnerService? _continuations;
    private readonly Func<TaskInfo, string, CancellationToken, Task>? _fixRoundStarter;
    private readonly TimeProvider _time;
    private readonly GateEnvironmentRetryService? _retries;
    private readonly GateHostOutageMonitor? _hostHealth;

    public GateFailureRouter(
        TaskIntegrationStatusService integrationStatus,
        PipelineExecutionLog pipelineLog,
        ProjectSettingsService settings,
        TimelineLog timeline,
        IConfiguration configuration,
        ILogger<GateFailureRouter> logger,
        IGateFailureFingerprintCounter? counter = null,
        FailureInterventionService? interventions = null,
        TaskRunnerService? continuations = null,
        TimeProvider? time = null,
        Func<TaskInfo, string, CancellationToken, Task>? fixRoundStarter = null,
        GateEnvironmentRetryService? retries = null,
        GateHostOutageMonitor? hostHealth = null)
    {
        _integrationStatus = integrationStatus;
        _pipelineLog = pipelineLog;
        _settings = settings;
        _timeline = timeline;
        _configuration = configuration;
        _logger = logger;
        _counter = counter;
        _interventions = interventions;
        _continuations = continuations;
        _fixRoundStarter = fixRoundStarter;
        _time = time ?? TimeProvider.System;
        _retries = retries;
        _hostHealth = hostHealth;
    }

    /// <summary>
    /// The integration failures this router owns: every red or interrupted merge
    /// gate, and an integration fetch whose Git credential was missing or refused.
    /// </summary>
    public static bool Handles(TaskIntegrationStatus? status)
        => status?.Failure?.Code is AcceptedIntegrationFailureCodes.BuildGateFailed
            or AcceptedIntegrationFailureCodes.GateEvidenceUndecidable
            or AcceptedIntegrationFailureCodes.GateEnvironmentFailure
            or AcceptedIntegrationFailureCodes.GateInterrupted
            or AcceptedIntegrationFailureCodes.GitCredentialUnavailable;

    /// <summary>Failures that wrote no gate log; their typed code is the whole evidence.</summary>
    private static bool HasNoGateLog(TaskIntegrationStatus status)
        => status.Failure?.Code is AcceptedIntegrationFailureCodes.GateInterrupted
            or AcceptedIntegrationFailureCodes.GitCredentialUnavailable;

    public async Task<GateFailureRouting> RouteAsync(
        TaskInfo card, TaskIntegrationStatus status, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(status);

        var deliverySha = DeliverySha(card);
        var step = _integrationStatus.ReadLatestMergeStep(card);
        var newest = HasNoGateLog(status) || deliverySha is null ? null : NewestGateLog(card.FolderPath, deliverySha);
        var logName = LogName(status, newest);
        var receipt = ReadReceipt(card.FolderPath);
        var settled = receipt?.Triage is not null && receipt.Route is not null
            && (newest is not null || HasNoGateLog(status))
            && string.Equals(receipt.LogName, logName, StringComparison.Ordinal)
            && string.Equals(receipt.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase)
            && (receipt.Route.Action != GateFailureRouteAction.AttachToCause
                || !string.IsNullOrWhiteSpace(receipt.CauseKey));
        // The receipt already holds the verdict for this exact log, so a
        // reconciler tick does not re-read a 100 KB log every 30 seconds.
        if (receipt?.Route?.Action == GateFailureRouteAction.WaitForGateHost
            && receipt.MergeCompletedAt != step?.CompletedAt)
            settled = false;
        var triage = settled && receipt!.Triage!.Class is not (GateFailureClasses.Undecidable or GateFailureClasses.IntegrationBranch)
            ? receipt!.Triage!
            : Classify(status.Failure?.Code, newest, step);
        // A side-effecting route already ran for this exact log; repeat its answer.
        // An environment replay is re-decided every time, because the ladder may
        // have spent its last rung since.
        if (triage.Kind == GateEnvironmentKinds.Transport && _retries?.IsReplayInFlight(card) == true)
            return new GateFailureRouting(triage,
                new GateFailureRoute(GateFailureRouteAction.WaitForGate, null, "gate-transport-in-flight"), null);
        var outage = _hostHealth?.Current;
        if (settled && triage.Class == receipt!.Triage!.Class && triage.Class != GateFailureClasses.Undecidable
            && receipt!.Route!.Action != GateFailureRouteAction.ReplayGate
            && (receipt.Route.Action != GateFailureRouteAction.WaitForGateHost || outage is null))
            return new GateFailureRouting(receipt.Triage!, receipt.Route, receipt.ParkReason, receipt.CauseKey);

        var ledger = GateEnvironmentRetryReceipts.Read(_timeline, card.FolderPath, deliverySha, step?.CompletedAt);
        if (triage.Class == GateFailureClasses.Undecidable && ledger.EvidenceReplaySpent)
            triage = triage with { AfterEvidenceReplay = true };

        if ((triage.CanReplayEvidence || GateEnvironmentRetryFactsReader.IsGateEvidenceFailure(status))
            && (_retries?.IsReplayInFlight(card) == true
                || IntegrationGateJournal.Read(card.FolderPath) is not null
                || _integrationStatus.ReadLatestMergeStep(card)?.CompletedAt != step?.CompletedAt))
            return new GateFailureRouting(triage,
                new GateFailureRoute(GateFailureRouteAction.WaitForGate, null, "gate-evidence-in-flight"), null);

        var cardKey = card.Key ?? card.Id;
        IReadOnlyList<string>? cards = null;
        if (triage.FailingItems.Count > 0 && _counter is not null && !settled)
        {
            cards = await _counter.RecordAndReadCardsAsync(
                triage.Fingerprint, cardKey, $"gate-triage:{cardKey}:{logName}:{deliverySha ?? "none"}", ct)
                .ConfigureAwait(false);
        }
        var otherCards = cards?.Where(key => !string.Equals(key, cardKey, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // AGT-5316: the subject is pinned the first time this gate log is routed.
        GateRunBudgetSubject? budgetSubject = null;
        var budgetSubjectChanged = false;
        if (triage.RunBudget is not null)
        {
            var current = GateRunBudgetStops.Current(status, _configuration,
                _settings.Get(card.ProjectName).BuildTestGateTimeoutSeconds);
            var recorded = receipt is { RunBudgetSubject: not null }
                && string.Equals(receipt.LogName, logName, StringComparison.Ordinal)
                && string.Equals(receipt.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase)
                ? receipt.RunBudgetSubject : null;
            budgetSubject = recorded ?? current;
            budgetSubjectChanged = GateRunBudgetStops.Changed(recorded, current);
        }

        var facts = new GateFailureRoutingFacts(
            ReplayBudgetLeft(card, deliverySha, status, triage, ledger),
            otherCards?.Length,
            FixRoundsSpent(card, deliverySha),
            _settings.Get(card.ProjectName).AutomaticFailureContinuationsEnabled,
            FixRoundsSpentForFingerprint(card, triage.Fingerprint),
            EvidenceRetryHasPassedReview: triage.CanReplayEvidence && deliverySha is not null
                && _retries?.HasPassedReview(card.Key ?? card.TaskKey, deliverySha).Passed == true,
            GateHostOutageSinceUtc: outage?.SinceUtc,
            GateHostOutageExpired: OutageExpired(outage),
            RunBudgetSubjectChanged: budgetSubjectChanged);
        var route = GateFailureRoutingPolicy.Decide(triage, facts);
        RetypeMergeStep(card, step, triage);

        string? causeKey = null;
        switch (route.Action)
        {
            case GateFailureRouteAction.FixRound:
                if (!await StartFixRoundAsync(card, status, triage, deliverySha, ct).ConfigureAwait(false))
                    route = new GateFailureRoute(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.Product, "fix-round-could-not-start");
                break;
            case GateFailureRouteAction.AttachToCause:
                causeKey = await AttachToCauseAsync(card, triage, otherCards ?? [], logName, ct)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(causeKey))
                {
                    // A cause creation failure has no durable owner. Leave the
                    // card in place and retry on the next reconciler tick.
                    // In particular, never save an AttachToCause receipt here.
                    return new GateFailureRouting(triage,
                        new GateFailureRoute(GateFailureRouteAction.WaitForCause, null,
                            "cause-card-unavailable"), null);
                }
                break;
        }

        var parkReason = route.Parks || route.Action == GateFailureRouteAction.WaitForGateHost
            ? GateFailureRoutingPolicy.ParkReason(triage, route, causeKey) : null;
        if (!settled || receipt!.Route != route || receipt.Triage?.ReasonLine != triage.ReasonLine)
        {
            WriteReceipt(card.FolderPath, new GateFailureTriageReceipt
            {
                LogName = logName,
                DeliverySha = deliverySha,
                Triage = triage,
                Route = route,
                ParkReason = parkReason,
                CauseKey = causeKey,
                RoutedAt = settled && receipt!.Route!.Action == GateFailureRouteAction.WaitForGateHost
                    ? receipt.RoutedAt : _time.GetUtcNow().UtcDateTime,
                MergeCompletedAt = step?.CompletedAt,
                RunBudgetSubject = budgetSubject,
            });
            _logger.LogInformation(
                "gate-failure-routed project={Project} job={JobId} class={Class} kind={Kind} fingerprint={Fingerprint} action={Action} reason={Reason} otherCards={OtherCards} cause={Cause}",
                card.ProjectName, card.Id, triage.Class, triage.Kind ?? "none", triage.Fingerprint,
                route.Action, route.Reason, otherCards?.Length.ToString() ?? "unavailable", causeKey ?? "none");
            if (triage.Kind == GateEnvironmentKinds.RunBudget)
                _logger.LogWarning(
                    "gate-run-budget-finding project={Project} job={JobId} log={Log}: the merge gate exceeded its gate-run budget; review the budget for this suite",
                    card.ProjectName, card.Id, logName);
        }
        return new GateFailureRouting(triage, route, parkReason, causeKey);
    }

    private static string LogName(TaskIntegrationStatus status, string? newest)
        => HasNoGateLog(status)
            ? status.Failure!.Code!
            : newest is null ? "none" : Path.GetFileName(newest);

    /// <summary>
    /// The newest merge-gate evidence log, classified. An interrupted gate wrote
    /// no verdict, so its class comes from the typed failure code instead.
    /// </summary>
    internal static GateFailureTriage Classify(string? failureCode, string? newest, PipelineStepExecution? step)
    {
        if (failureCode == AcceptedIntegrationFailureCodes.GateInterrupted)
            return GateFailureTriagePolicy.Interrupted();
        if (failureCode == AcceptedIntegrationFailureCodes.GitCredentialUnavailable)
            return GateFailureTriagePolicy.CredentialUnavailable();
        if (newest is null) return GateFailureTriagePolicy.NoLog();
        try
        {
            var triage = GateFailureTriagePolicy.Classify(File.ReadAllText(newest));
            if (!triage.CanReplayEvidence) return triage;
            var record = step?.CompletedAt is { } completed ? $" at {completed.ToUniversalTime():O}" : string.Empty;
            var log = $"post-steps/{Path.GetFileName(newest)}";
            var logEvidence = triage.Kind == GateUndecidableKinds.GreenLog
                ? "records verdict Ok"
                : "records a failure without any named failing items";
            return triage with
            {
                ReasonLine = $"{PipelineExecutionLog.FileName} records {PipelineCatalogue.MergeIntoDevelopStepId} as failed{record}. "
                    + $"The newest merge-gate log ({log}) {logEvidence}.",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GateFailureRouter: the newest gate log is unavailable");
            return GateFailureTriagePolicy.NoLog();
        }
    }

    internal static string? NewestGateLog(string folder, string? deliverySha = null)
    {
        var dir = Path.Combine(folder, "post-steps");
        if (!Directory.Exists(dir)) return null;
        return GateLogPrefixes
            .SelectMany(prefix => Directory.EnumerateFiles(dir, prefix + "-*.log"))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault(path => deliverySha is null || MatchesDelivery(path, deliverySha));
    }

    private static bool MatchesDelivery(string path, string deliverySha)
    {
        try
        {
            using var reader = new StreamReader(path);
            _ = reader.ReadLine();
            return reader.ReadLine()?.Split(' ').Contains("deliverySha=" + deliverySha,
                StringComparer.OrdinalIgnoreCase) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal void CloseRecoveredCause(TaskInfo card, TaskIntegrationStatus? status)
    {
        if (_interventions is null || card.References.BlockedBy.Count == 0)
            return;
        var integrated = status?.Status == IntegrationStatuses.Integrated;
        var green = !integrated && DeliverySha(card) is { } sha
            && NewestGateLog(card.FolderPath, sha) is { } log
            && Classify(null, log, null).Kind == GateUndecidableKinds.GreenLog;
        if (integrated || green)
            _interventions.CloseRecoveredGateCause(card,
                integrated ? "The sole origin integrated." : "The sole origin's current merge gate passed.");
    }

    private bool ReplayBudgetLeft(TaskInfo card, string? deliverySha, TaskIntegrationStatus status,
        GateFailureTriage triage, GateEnvironmentRetryLedger ledger)
    {
        var options = GateEnvironmentRetryOptions.FromConfiguration(_configuration);
        // The ladder sweep skips projects without automatic continuations, so a
        // replay promised there would never run.
        if (!options.Enabled || GateEnvironmentRetryFactsReader.IsOomKilled(status) || deliverySha is null
            || !_settings.Get(card.ProjectName).AutomaticFailureContinuationsEnabled)
            return false;
        // A gate the service's own stop interrupted, or a merge another
        // delivery's handoff held off (AGT-4805), resumes without spending a rung.
        if (GateEnvironmentRetryFactsReader.ResumesWithoutRung(status)) return true;
        if (triage.CanReplayEvidence)
            return !ledger.EvidenceReplaySpent;
        // AGT-5316: a run-budget stop gets one attempt on a fresh ladder.
        if (triage.RunBudget is not null)
            return ledger.AttemptsSpent == 0;
        return !ledger.Parked && ledger.AttemptsSpent < options.MaxAttempts;
    }

    private int FixRoundsSpent(TaskInfo card, string? deliverySha)
        => deliverySha is null ? 0 : _timeline.ReadAll(card.FolderPath).Count(entry =>
            entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && entry.Details?.GetValueOrDefault("source") == FixRoundSource
            && string.Equals(entry.Details.GetValueOrDefault("deliverySha"), deliverySha,
                StringComparison.OrdinalIgnoreCase));

    private int FixRoundsSpentForFingerprint(TaskInfo card, string fingerprint)
        => _timeline.ReadAll(card.FolderPath).Count(entry =>
            entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && entry.Details?.GetValueOrDefault("source") == FixRoundSource
            && string.Equals(entry.Details.GetValueOrDefault("fingerprint"), fingerprint,
                StringComparison.Ordinal));

    /// <summary>
    /// Makes the durable failure code agree with the class: an environment class
    /// becomes <c>gate-environment-failure</c>, which the bounded replay ladder
    /// owns. An inconclusive failure eligible for evidence replay receives
    /// its own code. The raw reason stays, prefixed by the triage line.
    /// </summary>
    private void RetypeMergeStep(TaskInfo card, PipelineStepExecution? step, GateFailureTriage triage)
    {
        if (step is null || step.Status != PipelineStepStatus.Failed) return;
        if (step.FailureCode is AcceptedIntegrationFailureCodes.GateInterrupted
            or AcceptedIntegrationFailureCodes.GitCredentialUnavailable) return;
        var (code, verdict) = triage.IsEnvironment
            ? (AcceptedIntegrationFailureCodes.GateEnvironmentFailure, "gate-environment-failure")
            : (triage.CanReplayEvidence
                ? AcceptedIntegrationFailureCodes.GateEvidenceUndecidable
                : AcceptedIntegrationFailureCodes.BuildGateFailed, "gate-failed");
        // A new gate run records a new merge step, so a step that already
        // carries a triage line was typed for exactly this log.
        var reason = step.Reason ?? string.Empty;
        if (step.FailureCode == code && reason.StartsWith($"[gate-triage {triage.Class}] ", StringComparison.Ordinal)) return;
        _pipelineLog.RecordStep(card.FolderPath, step with
        {
            FailureCode = code,
            Verdict = verdict,
            Reason = $"[gate-triage {triage.Class}] {triage.ReasonLine} {reason}",
        });
    }

    private async Task<bool> StartFixRoundAsync(
        TaskInfo card, TaskIntegrationStatus status, GateFailureTriage triage, string? deliverySha, CancellationToken ct)
    {
        if ((_continuations is null && _fixRoundStarter is null) || deliverySha is null) return false;
        var step = _integrationStatus.ReadLatestMergeStep(card);
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var items = string.Join("; ", triage.FailingItems);
        var prompt = GateFailureFixRoundPrompt.Build(
            card.Key ?? card.Id,
            subject?.ResultRef,
            deliverySha,
            status.IntegrationBranch ?? "develop",
            step?.StepId ?? IntegrationGateJournal.PreDevelopBuildGateStep,
            triage,
            step?.EvidenceRef,
            IntegrationGateReceipts.ReadFailedStage(card.FolderPath, step?.EvidenceRef));
        try
        {
            if (_fixRoundStarter is not null)
                await _fixRoundStarter(card, prompt, ct).ConfigureAwait(false);
            else
                await _continuations!.ContinueJobAsync(
                    card.Id, prompt, card.WatchPath, mode: ContinueModes.Extend, ct: ct,
                    reason: "Merge gate failed on the delivery's own items.", triggeredBy: FixRoundSource)
                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "gate-failure fix round could not start project={Project} job={JobId}",
                card.ProjectName, card.Id);
            return false;
        }
        _timeline.Append(card.FolderPath,
            TimelineEventKinds.IntegrationRecoveryQueued,
            TimelineActors.System,
            $"Automatically queued one fix round for the red merge gate: {triage.ReasonLine}",
            payloadRef: step?.EvidenceRef ?? "pipeline-execution.json",
            details: new Dictionary<string, string>
            {
                ["automatic"] = "true",
                ["source"] = FixRoundSource,
                ["deliverySha"] = deliverySha,
                ["gateClass"] = triage.Class,
                ["fingerprint"] = triage.Fingerprint,
                ["failingItems"] = items,
            });
        return true;
    }

    private async Task<string?> AttachToCauseAsync(
        TaskInfo card, GateFailureTriage triage, IReadOnlyList<string> otherCards, string logName, CancellationToken ct)
    {
        if (_interventions is null) return null;
        // One line, identical on every card with the same items: it is both the
        // intervention ledger's dedupe signature and the evidence in its prompt.
        var fingerprintLine = $"{FailureInterventionPolicy.GateFingerprintLinePrefix}{triage.Fingerprint} " +
                              $"class={triage.Class} items={string.Join(", ", triage.FailingItems)}";
        try
        {
            var raised = await _interventions.RaiseAsync(card, new FailureCommandEvidence(
                FailureInterventionPolicy.GateSharedCauseCode,
                triage.Class,
                StdoutTail: fingerprintLine,
                StderrTail: triage.ReasonLine + (otherCards.Count == 0
                    ? string.Empty
                    : " Also failing: " + string.Join(", ", otherCards) + "."),
                StepId: PipelineCatalogue.MergeIntoDevelopStepId,
                EvidencePointers: ["post-steps/" + logName, GateFailureTriageReceipt.FileName],
                OccurredAt: _time.GetUtcNow().UtcDateTime), ct).ConfigureAwait(false);
            return raised.Intervention.FollowUpKey;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "gate-failure cause card could not be raised project={Project} job={JobId}",
                card.ProjectName, card.Id);
            return null;
        }
    }

    internal static string? DeliverySha(TaskInfo card)
    {
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        return ReviewSubjectStore.IsValidResultSha(subject?.ResultSha) ? subject!.ResultSha : null;
    }

    internal static GateFailureTriageReceipt? ReadReceipt(string folder)
    {
        var path = Path.Combine(folder, "post-steps", GateFailureTriageReceipt.FileName);
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<GateFailureTriageReceipt>(File.ReadAllText(path), Json)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            SilentCatch.Note(ex, "GateFailureRouter: an unreadable receipt is routed again");
            return null;
        }
    }

    private bool OutageExpired(GateHostOutage? outage)
    {
        var minutes = _configuration.GetValue<int?>(GateHostOutagePolicy.EscalateMinutesConfigKey);
        var bound = minutes is > 0 ? TimeSpan.FromMinutes(minutes.Value) : GateHostOutagePolicy.DefaultEscalateAfter;
        return outage is not null && MonolithTransitionAdapter.GateHostOutageEscalates(
            outage.SinceUtc, _time.GetUtcNow(), bound, alreadyEscalated: false);
    }

    // The nullable fact distinguishes an original failure, a current wait, and
    // an expired wait in the delivery-chain decision subject, including Engine mode.
    internal bool? HostWaitExpired(TaskInfo card, TaskIntegrationStatus? status)
    {
        if (!GateEnvironmentRetryFactsReader.IsTransportFailure(status)) return null;
        var receipt = ReadHostOutageRoute(card, _integrationStatus.ReadLatestMergeStep(card));
        if (receipt is null) return null;
        return receipt.Route!.Action == GateFailureRouteAction.ParkExhausted || OutageExpired(_hostHealth?.Current);
    }

    internal static GateFailureTriageReceipt? ReadHostWait(TaskInfo card, PipelineStepExecution? step)
        => ReadHostOutageRoute(card, step) is { Route.Action: GateFailureRouteAction.WaitForGateHost } wait
            ? wait : null;

    /// <summary>
    /// Records on a waiting card why its replay was refused (AGT-5438). A final
    /// refusal replaces the wait by the parked route the delivery chain
    /// escalates; any other refusal keeps the wait and only names its reason.
    /// A repeated refusal with the same reason writes nothing.
    /// </summary>
    internal static void RecordReplayRefusal(string folder, GateFailureTriageReceipt wait, bool final,
        string refusal, DateTime now)
    {
        var route = final ? GateFailureRoutingPolicy.EndHostWait(wait.Route!) : wait.Route!;
        var reason = GateFailureRoutingPolicy.ParkReason(wait.Triage!, route, replayRefusal: refusal);
        if (route == wait.Route && reason == wait.ParkReason) return;
        // RoutedAt orders the waits and names their replay, so a kept wait keeps it.
        WriteReceipt(folder, wait with { Route = route, ParkReason = reason, RoutedAt = final ? now : wait.RoutedAt });
    }

    private static GateFailureTriageReceipt? ReadHostOutageRoute(TaskInfo card, PipelineStepExecution? step)
    {
        if (step?.Status != PipelineStepStatus.Failed) return null;
        var receipt = ReadReceipt(card.FolderPath);
        return receipt is { Triage: not null, Route.GateHostOutageSinceUtc: not null, DeliverySha: not null }
            && receipt.MergeCompletedAt == step.CompletedAt
            && string.Equals(receipt.DeliverySha, DeliverySha(card), StringComparison.OrdinalIgnoreCase)
            && receipt.LogName == Path.GetFileName(NewestGateLog(card.FolderPath, receipt.DeliverySha))
            ? receipt : null;
    }

    private static void WriteReceipt(string folder, GateFailureTriageReceipt receipt)
    {
        var dir = Path.Combine(folder, "post-steps");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, GateFailureTriageReceipt.FileName);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(receipt, Json));
        File.Move(temporary, path, overwrite: true);
        SidecarFileGeneration.Changed(path);
    }
}

/// <summary>The fix-round prompt: the shared continuation contract plus the exact failing items.</summary>
public static class GateFailureFixRoundPrompt
{
    public static string Build(
        string taskKey,
        string? deliveryRef,
        string deliverySha,
        string integrationBranch,
        string stage,
        GateFailureTriage triage,
        string? evidenceRef,
        FailedGateStage? failedStage = null)
        => IntegrationContinuationPrompt.Build(
            taskKey,
            deliveryRef,
            deliverySha,
            integrationBranch,
            stage,
            triage.ReasonLine.TrimEnd('.'),
            gateEvidence: triage.Kind == GateProductKinds.Definition
                ? null : "failing items: " + string.Join("; ", triage.FailingItems),
            evidenceRef: evidenceRef,
            failedStage: failedStage);
}
