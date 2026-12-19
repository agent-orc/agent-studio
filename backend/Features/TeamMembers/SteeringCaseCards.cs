using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.TeamMembers;

/// <summary>The current integration-branch revision of a Steering project, read at admission and again at the effect.</summary>
public interface ISteeringProjectRevision
{
    string? Current(ProjectRecord project);
}

internal sealed class GitSteeringProjectRevision(GitService git, ProjectSettingsService settings) : ISteeringProjectRevision
{
    public string? Current(ProjectRecord project)
    {
        var root = git.ResolveRepoRootForWatchPath(project.StorageLocation) ?? project.RepositoryPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        var branch = git.ResolveIntegrationBranch(root, settings.Get(project.DisplayName).IntegrationBranch);
        var sha = git.GetRefShaFresh(root, "origin/" + branch) ?? git.GetRefShaFresh(root, branch);
        return ReviewSubjectStore.IsValidResultSha(sha) ? sha : null;
    }
}

public sealed record SteeringReconcileResult(string WorkspaceId, string? ProjectId,
    IReadOnlyList<SteeringDecisionRecord> Decisions, IReadOnlyList<SteeringEvidenceCoverage> Coverage);

/// <summary>
/// GP-D8 B case-to-card path. Maps evidence to conditions, asks
/// <see cref="SteeringCardPolicy"/> for each one, and applies only Create or
/// Steer through the ordinary task creation and continuation APIs. Scope,
/// grant, allowance and revision are checked again immediately before each
/// effect. The Dispatcher, review, gates and integration keep every per-run
/// decision.
/// </summary>
public sealed partial class SteeringCaseCards(TeamMemberActivationStore activations, AccessSecurityStore security,
    ProjectRegistry projects, SteeringEvidence evidence, SteeringCaseLedger ledger, ISteeringProjectRevision revisions,
    ISteeringRevisionHistory history, PostMergeRunStore postMerge,
    TaskScannerService scanner, TaskMutationService tasks, IServiceProvider services, TimeProvider time,
    ILogger<SteeringCaseCards> logger)
{
    internal const string Tag = "steering";
    private static readonly TimeSpan AllowanceWindow = TimeSpan.FromDays(7);
    private readonly SemaphoreSlim _reconcile = new(1, 1);

    public async Task<SteeringReconcileResult> ReconcileAsync(string workspaceId, CancellationToken ct)
    {
        await _reconcile.WaitAsync(ct);
        try { return await ReconcileCoreAsync(workspaceId, ct); }
        finally { _reconcile.Release(); }
    }

    private async Task<SteeringReconcileResult> ReconcileCoreAsync(string workspaceId, CancellationToken ct)
    {
        var activation = activations.List(workspaceId).TeamMembers.FirstOrDefault(row => row.Id == SteeringPolicy.Id)?.Activation;
        if (activation is not { Steering: { } scope, State: TeamMemberStates.Active or TeamMemberStates.Shadow or TeamMemberStates.Paused }
            || security.FindTeamMemberPrincipal(workspaceId, activation.InstanceId ?? activation.TeamMemberId) is not { } principal
            || projects.FindById(scope.ProjectId) is not { Archived: false } project)
            return new(workspaceId, null, [], []);

        var target = new Target(workspaceId, project, scope, activation, principal.Id, SteeringPolicy.Confirmation(scope));
        await RecoverAsync(target, ct);
        // GP-D9 B: pin integrated experiments, measure their windows and route reverts before new cases,
        // so an experiment in its trial or revert still holds its project area.
        MeasureOutcomes(target, ct);

        var snapshot = await evidence.ReadAsync(project, scope.Area, principal.Id,
            source => Admit(target, SteeringPolicy.Read, [], evidenceSource: source), ct);
        var baseRevision = revisions.Current(project);
        var decisions = new List<SteeringDecisionRecord>();
        foreach (var condition in snapshot.Conditions)
        {
            ct.ThrowIfCancellationRequested();
            decisions.Add(await DecideAsync(target, condition, snapshot.LastGreen, baseRevision, ct));
        }
        return new(workspaceId, project.Id, decisions, snapshot.Coverage);
    }

    private async Task<SteeringDecisionRecord> DecideAsync(Target target, SteeringCondition condition,
        SteeringVerificationReceipt? lastGreen, string? baseRevision, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ledgerState = ledger.Read(target.WorkspaceId);
        var record = ledgerState.Cases.FirstOrDefault(row => row.ConditionKey == condition.Key);
        if (record is { State: SteeringCaseStates.Creating })
        {
            // Recovery could not confirm or retry the card; the next pass tries again.
            var pending = new SteeringDecisionRecord(condition.Key, nameof(SteeringCardAction.Hold).ToLowerInvariant(),
                "card-creation-pending", condition.Sources, condition.Identity, condition.EvidenceDigest, now);
            ledger.Decide(target.WorkspaceId, pending);
            return pending;
        }
        var card = record is null ? null : FindCard(record, target.Project);
        var lane = record is null or { State: SteeringCaseStates.Refused } ? null : card?.State ?? TaskStates.Archive;
        var (cardsUsed, updatesUsed) = Usage(ledgerState, target.Project.Id, now);
        var linked = lane is not null;
        var operation = linked ? SteeringPolicy.Steer : SteeringPolicy.Create;
        var facts = new SteeringCardFacts(
            Admit(target, operation, target.Scope.AllowedPaths, baseRevision, revisions.Current(target.Project),
                cardsUsed, updatesUsed),
            condition.Identity.Complete,
            lastGreen is not null,
            lane,
            record is not null && (record.EvidenceDigest == condition.EvidenceDigest
                || record.Updates.Any(update => update.EvidenceDigest == condition.EvidenceDigest
                    && update.State != SteeringCaseStates.Refused)),
            ledgerState.Cases.Any(other => other.ConditionKey != condition.Key && other.ProjectId == target.Project.Id
                && other.Area == target.Scope.Area && IsActive(other, target.Project)),
            cardsUsed, target.Activation.Allowance.DraftCardsPerWeek,
            updatesUsed, target.Activation.Allowance.ProposalsPerWeek);
        var decision = MonolithTransitionAdapter.SteeringCard(facts);

        var reason = decision.Reason;
        if (decision.Action == SteeringCardAction.Create)
            reason = Create(target, condition, lastGreen!, baseRevision!, now) ?? reason;
        else if (decision.Action == SteeringCardAction.Steer && card is not null)
            reason = await SteerAsync(target, record!, card, condition, baseRevision!, ct) ?? reason;

        var receipt = new SteeringDecisionRecord(condition.Key, decision.Action.ToString().ToLowerInvariant(), reason,
            condition.Sources, condition.Identity, condition.EvidenceDigest, now);
        ledger.Decide(target.WorkspaceId, receipt);
        return receipt;
    }

    /// <returns>Null when the card exists; otherwise the reason the effect did not happen.</returns>
    private string? Create(Target target, SteeringCondition condition, SteeringVerificationReceipt lastGreen,
        string baseRevision, DateTime now)
    {
        var occurrence = "steer-" + SteeringEvidence.Hash(condition.Key + "\n" + condition.EvidenceDigest)[..24];
        var record = new SteeringCaseRecord(condition.Key, target.WorkspaceId, target.Project.Id, target.Scope.Area,
            CardId(target, condition.Key), target.Activation.ActivationRevision, occurrence, SteeringCaseStates.Creating,
            now, condition.EvidenceDigest, condition.Sources, condition.Identity, condition.FailureClass,
            target.Scope.AllowedPaths, lastGreen.Revision, baseRevision, [], Baseline: condition.Baseline);
        ledger.Put(record);
        var (cardsUsed, updatesUsed) = Usage(ledger.Read(target.WorkspaceId), target.Project.Id, now, exclude: condition.Key);
        if (!Admit(target, SteeringPolicy.Create, target.Scope.AllowedPaths, baseRevision, revisions.Current(target.Project),
                cardsUsed, updatesUsed, recordUse: true))
        {
            ledger.Put(record with { State = SteeringCaseStates.Refused, Reason = SteeringCardReasons.NotAdmitted });
            return SteeringCardReasons.NotAdmitted;
        }
        return Publish(target, record, lastGreen);
    }

    private string? Publish(Target target, SteeringCaseRecord record, SteeringVerificationReceipt? lastGreen)
    {
        var existing = FindCard(record, target.Project);
        if (existing is null)
        {
            var revert = record.RevertOf is null ? null : RevertCard(target, record);
            // A revert card is briefed from its experiment receipt; without it there is nothing to revert to.
            if (record.RevertOf is not null && revert is null) return "experiment-missing";
            tasks.CreateSteeringCard(new CreateTaskRequest
            {
                Id = record.CardId,
                Project = target.Project.Id,
                Title = revert?.Title ?? Title(record, target.Project),
                CreationSource = Source(record),
                CreatedBy = TimelineActors.TeamMember(SteeringPolicy.Id, record.OccurrenceId),
                OwnerClientId = target.Activation.ActivatedBy,
                Mode = TaskModes.Coding,
                TargetState = TaskStates.Ready,
                Tags = [Tag],
                CitedPaths = record.AllowedPaths,
                AcceptanceScope = new TaskAcceptanceScope
                {
                    DeliveryMode = TaskAcceptanceDeliveryModes.BoundedSlice,
                    Slice = "steering-" + record.ConditionKey,
                    Criteria = revert?.Criteria.ToList() ??
                    [
                        "The delivery changes only the allowed paths, including both sides of every rename and every deletion.",
                        "The canary gate attempt of the candidate revision passes the stage named in the brief.",
                        "The brief's stop criteria and revert target are unchanged.",
                    ],
                },
                PromptMarkdown = revert?.Brief ?? Brief(target, record, record.Baseline, lastGreen),
            });
            existing = FindCard(record, target.Project);
        }
        if (existing is null) return "card-create-failed";
        if (existing.CreationSource != Source(record))
        {
            ledger.Put(record with { State = SteeringCaseStates.Refused, Reason = "card-id-in-use" });
            return "card-id-in-use";
        }
        ledger.Put(record with { State = SteeringCaseStates.Created, Reason = null });
        logger.LogInformation("steering_card_created workspace={Workspace} project={Project} card={Card} condition={Condition}",
            target.WorkspaceId, target.Project.Id, existing.Id, record.ConditionKey);
        return null;
    }

    /// <returns>Null when the update reached the card; otherwise the reason it did not.</returns>
    private async Task<string?> SteerAsync(Target target, SteeringCaseRecord record, TaskInfo card,
        SteeringCondition condition, string baseRevision, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var operation = "steer-" + SteeringEvidence.Hash(record.ConditionKey + "\n" + condition.EvidenceDigest)[..24];
        var update = new SteeringUpdateRecord(operation, condition.EvidenceDigest, SteeringCaseStates.Pending, now,
            condition.Sources);
        record = record with { Updates = [.. record.Updates.Where(row => row.OperationId != operation), update] };
        ledger.Put(record);
        var (cardsUsed, updatesUsed) = Usage(ledger.Read(target.WorkspaceId), target.Project.Id, now, excludeUpdate: operation);
        if (!Admit(target, SteeringPolicy.Steer, record.AllowedPaths, baseRevision, revisions.Current(target.Project),
                cardsUsed, updatesUsed, recordUse: true))
            return Settle(record, update with { State = SteeringCaseStates.Refused, Reason = SteeringCardReasons.NotAdmitted });
        return await DeliverAsync(target, record, update, card, condition, ct);
    }

    private async Task<string?> DeliverAsync(Target target, SteeringCaseRecord record, SteeringUpdateRecord update,
        TaskInfo card, SteeringCondition? condition, CancellationToken ct)
    {
        try
        {
            await services.GetRequiredService<TaskRunnerService>().ContinueJobAsync(card.Id,
                UpdatePrompt(record, update, condition), card.WatchPath, mode: ContinueModes.Continue,
                author: TimelineActors.TeamMember(SteeringPolicy.Id, update.OperationId), ct: ct,
                reason: $"Steering update {update.OperationId} for condition {record.ConditionKey}",
                triggeredBy: TimelineActors.TeamMember(SteeringPolicy.Id, update.OperationId),
                operationId: update.OperationId);
        }
        catch (TaskOperationException ex)
        {
            logger.LogWarning("steering_update_refused card={Card} operation={Operation} status={Status} reason={Reason}",
                card.Id, update.OperationId, ex.Status, ex.Message);
            return Settle(record, update with { State = SteeringCaseStates.Refused, Reason = "continuation-refused: " + ex.Message });
        }
        return Settle(record, update with { State = SteeringCaseStates.Applied });
    }

    private string? Settle(SteeringCaseRecord record, SteeringUpdateRecord update)
    {
        ledger.Put(record with { Updates = [.. record.Updates.Where(row => row.OperationId != update.OperationId), update] });
        return update.State == SteeringCaseStates.Applied ? null : update.Reason;
    }

    /// <summary>
    /// Restart and duplicate-delivery reconciliation. A card intent that the
    /// task API already confirmed is marked created; a pending update that
    /// already reached the card is marked applied. Anything else is admitted
    /// again before it is retried.
    /// </summary>
    private async Task RecoverAsync(Target target, CancellationToken ct)
    {
        foreach (var record in ledger.Read(target.WorkspaceId).Cases.Where(row => row.ProjectId == target.Project.Id).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (record.State == SteeringCaseStates.Creating)
            {
                if (FindCard(record, target.Project) is not null)
                    Publish(target, record, null);
                else if (record.ActivationRevision != target.Activation.ActivationRevision
                         || !Admit(target, SteeringPolicy.Create, record.AllowedPaths, record.BaseRevision,
                             revisions.Current(target.Project), 0, 0, revertsRequested: record.RevertOf is null ? null : 0))
                    ledger.Put(record with { State = SteeringCaseStates.Refused, Reason = SteeringCardReasons.NotAdmitted });
                else
                    Publish(target, record, null);
                continue;
            }

            foreach (var update in record.Updates.Where(row => row.State == SteeringCaseStates.Pending).ToArray())
            {
                var card = FindCard(record, target.Project);
                var current = ledger.Find(target.WorkspaceId, record.ConditionKey) ?? record;
                if (card is not null && Delivered(card, update.OperationId))
                    Settle(current, update with { State = SteeringCaseStates.Applied });
                else if (card is null || record.ActivationRevision != target.Activation.ActivationRevision
                         || !Admit(target, SteeringPolicy.Steer, record.AllowedPaths, record.BaseRevision,
                             revisions.Current(target.Project), 0, 0))
                    Settle(current, update with { State = SteeringCaseStates.Refused, Reason = SteeringCardReasons.NotAdmitted });
                else
                    await DeliverAsync(target, current, update, card, null, ct);
            }
        }
    }

    internal static bool Delivered(TaskInfo card, string operationId)
    {
        if (card.PendingIntent?.IntentId == operationId) return true;
        foreach (var name in new[] { "pending-intent.json", "pending-intent.consumed.json" })
        {
            var path = Path.Combine(card.FolderPath, name);
            try
            {
                if (File.Exists(path) && JsonDocument.Parse(File.ReadAllText(path)).RootElement
                        .TryGetProperty("intentId", out var id) && id.GetString() == operationId)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                AgentStudio.Shared.SilentCatch.Note(ex, "Steering: follow-up intent is unreadable");
            }
        }
        var prompt = Path.Combine(card.FolderPath, "prompt.md");
        return File.Exists(prompt) && File.ReadAllText(prompt).Contains(Marker(operationId), StringComparison.Ordinal);
    }

    private bool Admit(Target target, string operation, IReadOnlyList<string> paths, string? expected = null,
        string? current = null, int? cardsUsed = null, int? updatesUsed = null, bool recordUse = false,
        string? evidenceSource = null, int? revertsRequested = null)
        => activations.AdmitSteering(new SteeringRequest(target.PrincipalId, target.WorkspaceId, target.Project.Id,
            target.Scope.Area, operation, target.Activation.ActivationRevision, target.Confirmation, paths,
            evidenceSource, Redacted: false, expected, current, cardsUsed, updatesUsed,
            operation is SteeringPolicy.Create or SteeringPolicy.Steer ? SteeringCardChange.BuildData : null,
            revertsRequested), recordUse);

    /// <summary>A project area runs one experiment: an open card, an integrated change in its window, or an open revert.</summary>
    private bool IsActive(SteeringCaseRecord record, ProjectRecord project) => record.State switch
    {
        SteeringCaseStates.Creating => true,
        SteeringCaseStates.Created => record.Experiment is { } experiment && SteeringExperimentStates.IsOpen(experiment.State)
            || FindCard(record, project) is { } card && MonolithTransitionAdapter.SteeringCardOpen(card.State),
        _ => false,
    };

    private static (int Cards, int Updates) Usage(SteeringLedgerV1 state, string projectId, DateTime now,
        string? exclude = null, string? excludeUpdate = null)
    {
        var since = now - AllowanceWindow;
        var cases = state.Cases.Where(row => row.ProjectId == projectId).ToArray();
        // A revert card has its own bound of one per experiment (GP-D9 B) and does not use the weekly draft allowance.
        return (cases.Count(row => row.ConditionKey != exclude && row.RevertOf is null && row.State != SteeringCaseStates.Refused
                && row.CreatedAtUtc >= since),
            cases.SelectMany(row => row.Updates).Count(update => update.OperationId != excludeUpdate
                && update.State != SteeringCaseStates.Refused && update.AtUtc >= since));
    }

    private TaskInfo? FindCard(SteeringCaseRecord record, ProjectRecord project)
    {
        var found = scanner.FindJob(record.CardId, project.StorageLocation);
        // A restart can occur after the task files are written and before the index publishes the card.
        return found ?? (Directory.Exists(project.StorageLocation) && scanner.GetWatchPaths()
                .Any(entry => WatchPathComparison.PathsEqual(entry.Path, project.StorageLocation))
            ? TaskScannerService.FindMatches(scanner.ScanWatchPathRaw(project.StorageLocation), record.CardId,
                project.StorageLocation).SingleOrDefault()
            : null);
    }

    internal static string Source(SteeringCaseRecord record)
        => SteeringCardPolicy.SourcePrefix + record.WorkspaceId + "/" + record.ConditionKey;

    private static string CardId(Target target, string key)
        => "steering-" + SteeringEvidence.Hash(target.WorkspaceId + "\n" + target.Project.Id + "\n" + key)[..20];

    private static string Marker(string operationId) => $"Steering update {operationId}.";

    private static string Title(SteeringCaseRecord record, ProjectRecord project)
        => $"Steering: {record.Identity.StageId} {Describe(record.FailureClass)} in {project.DisplayName}";

    private static string Describe(string? failureClass) => failureClass switch
    {
        nameof(GateStageOutcome.OomKilled) => "OOM kills",
        nameof(GateStageOutcome.ExecutionTimedOut) => "execution timeouts",
        nameof(GateStageOutcome.AdmissionTimedOut) => "admission timeouts",
        nameof(GateStageOutcome.CapacityRefused) => "capacity refusals",
        nameof(GateStageOutcome.LaunchFailed) => "launch failures",
        _ => "failures",
    };

    private static string Brief(Target target, SteeringCaseRecord record, SteeringBaseline? baseline,
        SteeringVerificationReceipt? lastGreen)
    {
        var stage = record.Identity.StageId;
        var text = new StringBuilder();
        text.AppendLine($"# Steering experiment: {stage} {Describe(record.FailureClass)}");
        text.AppendLine();
        text.AppendLine($"The Steering team member of workspace {target.WorkspaceId} opened this card under the Owner-activated GP-D8 B grant " +
            $"(activation revision {record.ActivationRevision}, occurrence {record.OccurrenceId}). Normal delivery, verification and human approval apply.");
        text.AppendLine();
        text.AppendLine("## Case linkage");
        foreach (var source in record.Sources)
            text.AppendLine($"- {source.Kind} `{source.Id}` revision {source.Revision}, observed {source.ObservedAtUtc:O}");
        text.AppendLine($"- Condition `{record.ConditionKey}`, evidence digest `{record.EvidenceDigest}`");
        text.AppendLine();
        text.AppendLine("## Identity");
        text.AppendLine($"- Project {record.ProjectId}, stage `{stage}`, revision `{record.Identity.Revision}`");
        text.AppendLine($"- Gate attempts: {string.Join(", ", record.Identity.Attempts.Select(id => "`" + id + "`"))}");
        text.AppendLine($"- Unknown: {(record.Identity.Unknowns.Count == 0 ? "none" : string.Join(", ", record.Identity.Unknowns))}");
        text.AppendLine();
        text.AppendLine("## Hypothesis");
        text.AppendLine(Hypothesis(stage!, record.FailureClass, baseline));
        text.AppendLine();
        text.AppendLine("## Allowed paths");
        foreach (var path in record.AllowedPaths) text.AppendLine($"- `{path}`");
        text.AppendLine("Change nothing else. The platform refuses a delivery before review and before integration when any changed, " +
            "deleted or renamed path (both sides) lies outside this list. Script changes, deletions, renames and removed " +
            "declaration lines are routed to a person as indirect effects. Do not weaken mandatory verification.");
        text.AppendLine();
        text.AppendLine("## Smallest proposed change");
        text.AppendLine($"Change only the declared resources, per-host cap, environment or project script of stage `{stage}` that the hypothesis names.");
        text.AppendLine();
        text.AppendLine("## Baseline");
        text.AppendLine(baseline is null
            ? "Unavailable: gate-stage receipts could not be read."
            : string.Create(CultureInfo.InvariantCulture,
                $"{baseline.FromUtc:O} to {baseline.ToUtc:O}: {baseline.Attempts} attempts of `{stage}`, {baseline.Failures} not passed " +
                $"({string.Join(", ", baseline.Outcomes.Select(pair => pair.Key + " " + pair.Value))}); " +
                $"p95 peak RSS {Bytes(baseline.P95PeakRssBytes)} over {baseline.RssMeasured} measured attempts; " +
                $"p95 duration {Ms(baseline.P95DurationMs)}; p95 admission wait {Ms(baseline.P95AdmissionMs)}."));
        text.AppendLine();
        text.AppendLine("## Canary");
        text.AppendLine($"The first gate attempt on the candidate revision must run `{stage}` with outcome Passed and no OOM kill, " +
            "execution timeout or verification red. A failing canary lets the gate block the candidate.");
        text.AppendLine();
        text.AppendLine("## Comparison window (GP-D9 B)");
        text.AppendLine("Start when a gate receipt proves the new revision is in use. Compare adjacent seven-day baseline and trial windows " +
            "with at least 30 eligible attempts per arm in comparable host and stage classes. Record denominators and coverage. " +
            "Incomplete or incomparable windows are inconclusive.");
        text.AppendLine();
        text.AppendLine("## Stop criteria");
        text.AppendLine($"- A new attributable verification failure, OOM kill or execution timeout of `{stage}` stops the experiment immediately.");
        text.AppendLine("- The trial failure rate exceeds the baseline by more than 5 percentage points.");
        text.AppendLine("- p95 duration or p95 admission wait exceeds the baseline by more than 20 percent; p95 peak RSS by more than 10 percent.");
        text.AppendLine();
        text.AppendLine("## Revert target");
        text.AppendLine(lastGreen is null
            ? $"`{record.RevertTarget}` (last green verification receipt)."
            : $"`{record.RevertTarget}`, the last green verification receipt ({lastGreen.GateStep} of {lastGreen.SourceJobId}, {lastGreen.RecordedAtUtc:O}). " +
              "A revert is a new card through the same reviewed and gated path.");
        text.AppendLine();
        text.AppendLine($"Admission revision: `{record.BaseRevision}`.");
        return text.ToString();
    }

    private static string Hypothesis(string stage, string? failureClass, SteeringBaseline? baseline)
    {
        var rate = baseline is { Attempts: > 0 }
            ? string.Create(CultureInfo.InvariantCulture, $"{100.0 * baseline.Failures / baseline.Attempts:0.#}%")
            : "the baseline rate";
        return failureClass switch
        {
            nameof(GateStageOutcome.OomKilled) =>
                $"Declaring a memory reservation or per-host cap for `{stage}` that matches its measured peak lowers its not-passed rate below {rate} without raising p95 duration by more than 20 percent.",
            nameof(GateStageOutcome.ExecutionTimedOut) =>
                $"Bounding `{stage}` so that a stalled child fails promptly lowers its not-passed rate below {rate} without raising failures of ordinary builds.",
            nameof(GateStageOutcome.AdmissionTimedOut) or nameof(GateStageOutcome.CapacityRefused) =>
                $"Declaring a reservation for `{stage}` that fits the eligible gate hosts lowers its not-passed rate below {rate} without raising peak RSS by more than 10 percent.",
            _ => $"Correcting the declared environment or project script of `{stage}` lowers its not-passed rate below {rate} without new verification reds.",
        };
    }

    private static string UpdatePrompt(SteeringCaseRecord record, SteeringUpdateRecord update, SteeringCondition? condition)
    {
        var identity = condition?.Identity ?? record.Identity;
        return $"""
            {Marker(update.OperationId)}
            New evidence for condition `{record.ConditionKey}` (evidence digest `{update.EvidenceDigest}`).
            Sources: {string.Join(", ", update.Sources.Select(source => $"{source.Kind} `{source.Id}` revision {source.Revision}"))}.
            Stage `{identity.StageId}`, revision `{identity.Revision}`, gate attempts {string.Join(", ", identity.Attempts)}.
            Unknown: {(identity.Unknowns.Count == 0 ? "none" : string.Join(", ", identity.Unknowns))}.
            Keep the allowed paths, canary, stop criteria and revert target of the brief unchanged.
            """;
    }

    private static string Bytes(long? value) => value is { } bytes
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d / 1024 / 1024:0.##} GiB") : "unknown";

    private static string Ms(long? value) => value is { } ms
        ? string.Create(CultureInfo.InvariantCulture, $"{ms / 1000d:0.#} s") : "unknown";

    private sealed record Target(string WorkspaceId, ProjectRecord Project, SteeringBinding Scope,
        TeamMemberActivationV1 Activation, string PrincipalId, string Confirmation);
}
