using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>Delegates held acceptance to the published project team. The rail still owns its ordinary decisions.</summary>
public sealed class AcceptanceTeamDecisions
{
    internal const string Kind = OperatorOperationIds.CardAcceptance;
    internal const string Accept = "accept";
    internal const string Reject = "reject";
    internal const string MissingVerdictAction = "team-verdict-missing";
    private static readonly string[] Outcomes = [Accept, Reject];
    private readonly TaskScannerService scanner;
    private readonly TaskIntegrationStatusService integration;
    private readonly TaskTransitionService transitions;
    private readonly AcceptanceReadinessService readiness;
    private readonly TaskRunnerService rounds;
    private readonly ProjectRegistry projects;
    private readonly TeamDefinitionReader teams;
    private readonly TeamMemberActivationStore activations;
    private readonly StudioDecisionStore records;
    private readonly TeamDecisionCoordinator coordinator;
    private readonly ITeamVerdictRunner runner;
    private readonly AttemptAuthorityService? authority;
    private readonly AccessSecurityStore security;
    private readonly TimelineLog timeline;
    private readonly CardConditionStore conditions;
    private readonly PipelineExecutionLog pipeline;
    private readonly TimeProvider clock;
    private readonly ILogger<AcceptanceTeamDecisions> logger;

    internal AcceptanceTeamDecisions(TaskScannerService scanner, TaskIntegrationStatusService integration,
        TaskTransitionService transitions, AcceptanceReadinessService readiness, TaskRunnerService rounds,
        ProjectRegistry projects, TeamDefinitionReader teams, TeamMemberActivationStore activations,
        StudioDecisionStore records, TeamDecisionCoordinator coordinator, ITeamVerdictRunner runner,
        AttemptAuthorityService? authority, AccessSecurityStore security, TimelineLog timeline, CardConditionStore conditions, PipelineExecutionLog pipeline, TimeProvider clock, ILogger<AcceptanceTeamDecisions> logger)
    {
        this.scanner = scanner;
        this.integration = integration;
        this.transitions = transitions;
        this.readiness = readiness;
        this.rounds = rounds;
        this.projects = projects;
        this.teams = teams;
        this.activations = activations;
        this.records = records;
        this.coordinator = coordinator;
        this.runner = runner;
        this.authority = authority;
        this.security = security;
        this.timeline = timeline;
        this.conditions = conditions;
        this.pipeline = pipeline;
        this.clock = clock;
        this.logger = logger;
    }

    internal static bool Eligible(TaskInfo card, TeamDecisionRight right, TaskIntegrationStatus status,
        bool integrationRequired, bool batchGateRefused) =>
        card.State == TaskStates.HumanReview && !card.Fixture
        && right.Right == TeamDecisionRight.WithSecondOpinion
        && right.Mode is null or TeamDecisionRight.Shadow or TeamDecisionRight.Act
        && !(right.OwnerKeptCardKinds ?? []).Any(kind =>
            string.Equals(kind, card.Kind, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, card.Mode, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, card.TaskType, StringComparison.OrdinalIgnoreCase))
        && !batchGateRefused && !status.ReachUnavailable && status.Verification?.GateFailed != true
        && status.Verification?.GateVerdict != nameof(BuildTestGateVerdict.Fail)
        && status.Failure?.Code is not (AcceptedIntegrationFailureCodes.BuildGateFailed or AcceptedIntegrationFailureCodes.DeliveryGateFailed)
        && (integrationRequired ? status.Status == IntegrationStatuses.Integrated
            : status.Status is IntegrationStatuses.NoBranch or IntegrationStatuses.NotApplicable or IntegrationStatuses.Integrated);

    internal async Task ConsiderAsync(TaskInfo card, string holdReason, CancellationToken ct)
    {
        if (card.State != TaskStates.HumanReview || security.OperatorKillRequested) return;
        var project = projects.FindByStorageLocation(card.WatchPath);
        if (project is null || project.Archived) return;
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var resolution = teams.ResolveDecisionHolder(scope, Kind);
        if (resolution is null || resolution.SecondOpinionGiver is null
            || resolution.MemberId == resolution.SecondOpinionGiver
            || !Available(project, resolution.MemberId, resolution.Right.Mode != TeamDecisionRight.Act)
            || !Available(project, resolution.SecondOpinionGiver, resolution.Right.Mode != TeamDecisionRight.Act))
            return;
        var current = Refresh(card.Id, card.WatchPath);
        if (current is null || !EligibleNow(current, resolution.Right, ct)) return;
        if (current.PendingIntent is { } pending)
        {
            // Resume a saved reject round only when its intent belongs to this decision.
            if (records.Read(pending.IntentId ?? "") is { } saved
                && saved.Timeline[0].AcceptanceGrounds is { } grounds
                && grounds.TaskId == current.Id && grounds.WatchPath == current.WatchPath
                && saved.Project == project.Id && !Settled(saved))
                await ApplyAsync(saved, project, resolution.Right, ct).ConfigureAwait(false);
            return;
        }
        await DecideAsync(current, project, resolution, holdReason, ct).ConfigureAwait(false);
    }

    // Shared coordinator runs both reviewers against one captured set of grounds.
    internal async Task DecideAsync(TaskInfo card, ProjectRecord project, TeamResolution resolution,
        string holdReason, CancellationToken ct)
    {
        var delivery = ReadDelivery(card);
        var revision = Revision(card, delivery);
        var source = $"{Kind}:{project.Id}:{card.Key ?? card.Id}:{revision}";
        var id = records.FindId(source);
        if (id is null)
        {
            var evidence = readiness.Evaluate(card, ct);
            var plan = TeamDecisionCoordinator.Plan(resolution, Outcomes) with
            {
                RequireAgreement = true,
                AwaitApplication = true,
            };
            var grounds = new StudioAcceptanceGrounds(revision, card.EnteredLaneAt,
                resolution.Right.Mode != TeamDecisionRight.Act, card.Id, card.WatchPath,
                holdReason, plan, resolution.TeamVersion,
                Evidence(card, evidence, holdReason, transitions.ReadDocsOnlyEvidence(card), delivery));
            id = records.Create(source, project.Id, $"Should held card {card.Key ?? card.Id} be accepted?",
                [new(Accept, "Accept the delivery"), new(Reject, "Request another round")],
                new StudioDecisionPlaces { CardKeys = [card.Key ?? card.Id] },
                new("acceptance-grounds", Now(), StudioDecisionStatuses.Open, null, holdReason, [])
                { AcceptanceGrounds = grounds })!;
        }
        var record = records.Read(id)!;
        if (Settled(record)) return;
        var saved = record.Timeline[0].AcceptanceGrounds!;
        var request = new TeamDecisionRequest(id, new(project.WorkspaceId, project.Id), saved.Plan.MemberId,
            Kind, card.Key ?? card.Id, saved.Revision, saved.Plan.Outcomes, saved, saved.Shadow)
        {
            Retry = new(MemberNames(project, saved.Plan)),
        };
        await coordinator.DecideAsync(request, () => (saved.Plan, saved.TeamVersion), runner,
            () => Refresh(card.Id, card.WatchPath) is { } live ? Revision(live) : null,
            effect: null, ct).ConfigureAwait(false);
        record = records.Read(id)!;
        RecordMissingVerdicts(record);
        await ApplyAsync(record, project, resolution.Right, ct).ConfigureAwait(false);
    }

    private bool EligibleNow(TaskInfo card, TeamDecisionRight right, CancellationToken ct)
    {
        if (RemoteReviewSettlementPolicy.CurrentReviewPathsShortened(card, authority)) return false;
        var gate = pipeline.Read(card.FolderPath)?.Steps.LastOrDefault(step => step.StepId == PipelineCatalogue.BuildTestGateStepId);
        return Eligible(card, right, integration.ReadForAcceptance(card), AcceptanceIntegrationPolicy.IsIntegrationRequired(card),
            transitions.HasAcceptanceBatchGateRefusal(card, ct) || gate?.Status == PipelineStepStatus.Failed
            || string.Equals(gate?.Verdict, "fail", StringComparison.OrdinalIgnoreCase));
    }

    private bool Available(ProjectRecord project, string id, bool shadow) =>
        activations.FindInstance(project.WorkspaceId, id) is { } member
        && (member.State == TeamMemberStates.Active || shadow && member.State == TeamMemberStates.Shadow)
        && TeamMemberGroundsPolicy.AllowsProject(member, project.Id, project.DisplayName);

    private TaskInfo? Refresh(string id, string path)
    {
        var card = scanner.FindJob(id, path);
        return card is null ? null : scanner.ScanJobFolder(card.FolderPath,
            new WatchPathEntry { Name = card.ProjectName, Path = card.WatchPath }, card.State, bypassMemo: true);
    }

    private string Revision(TaskInfo card, ReviewDelivery? delivery = null)
    {
        // Legacy cards have no durable lane stamp. Activity timestamps can
        // change when the decision writes its own timeline or completion claim.
        var generation = AcceptanceReadinessService.GenerationFence(
            card with { EnteredLaneAt = card.RecordedLaneEntryAt ?? DateTime.UnixEpoch }, authority);
        // A plan can be revised in place without publishing a new run or changing lanes.
        delivery ??= ReadDelivery(card);
        return CanonicalFields.Sha256Hex(generation, delivery.Brief, delivery.ResultStatus,
            delivery.Deliverable, delivery.ResultEvidence);
    }

    private async Task ApplyAsync(StudioDecisionRecord record, ProjectRecord project, TeamDecisionRight right, CancellationToken ct)
    {
        var grounds = record.Timeline[0].AcceptanceGrounds!;
        var final = record.Timeline.LastOrDefault(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
        if (final is null || Settled(record)) return;
        var card = Refresh(grounds.TaskId, grounds.WatchPath);
        if (card is null) return;
        if (!RecordVerdicts(record, card) || Reconcile(record, card)) return;
        if (grounds.Shadow || final.Choice is null
            || right.Mode != TeamDecisionRight.Act) return;

        await LeaseEndpoints.ClaimGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            card = Refresh(grounds.TaskId, grounds.WatchPath);
            if (card is null || Reconcile(record, card)) return;
            var retryRound = final.Choice == Reject && card.PendingIntent?.IntentId == record.Id;
            var currentRight = teams.ResolveDecisionHolder(new(project.WorkspaceId, project.Id), Kind);
            if (currentRight?.MemberId != grounds.Plan.MemberId
                || currentRight.SecondOpinionGiver != grounds.Plan.SecondOpinionGiver
                || currentRight.Right.Mode != TeamDecisionRight.Act
                || Revision(retryRound ? card with { PendingIntent = null } : card) != grounds.Revision
                || !EligibleNow(card, currentRight.Right, ct) || card.PendingIntent is not null && !retryRound
                || security.OperatorKillRequested
                || !Available(project, grounds.Plan.MemberId, shadow: false)
                || !Available(project, grounds.Plan.SecondOpinionGiver!, shadow: false))
                return;

            var actor = "team-member:" + grounds.Plan.MemberId;
            var reason = VerdictReasons(record);
            if (final.Choice == Accept)
            {
                // Both the preview and move use ordinary override admission, including all
                // hard content and integration constraints. No HTTP approval is impersonated.
                var preview = transitions.PreviewCompletion(card, reason, ct);
                if (!preview.Accepted)
                {
                    logger.LogWarning("Team acceptance {DecisionId} refused at {Stage}: {Reason}", record.Id, preview.Stage, preview.Message);
                    return;
                }
                var outcome = await transitions.MoveAsync(card.Id, TaskStates.Completed, card.WatchPath, ct,
                    cause: actor, reason: reason, operatorOverride: true,
                    expectedSourceState: TaskStates.HumanReview, expectedSourceEnteredLaneAt: card.RecordedLaneEntryAt,
                    transitionCause: LaneChangeCauses.Accepted, transitionDetail: Kind,
                    operationId: record.Id);
                if (outcome.Status != MoveJobStatus.Success)
                {
                    logger.LogWarning("Team acceptance {DecisionId} move refused: {Reason}", record.Id, outcome.Message);
                    return;
                }
            }
            else
            {
                var response = rounds.QueueAcceptanceRound(card, "Address the two acceptance verdicts.\n\n" + reason, actor, record.Id);
                if (response.Status != "queued") return;
            }

            var moved = Refresh(card.Id, card.WatchPath);
            if (moved is not null)
                Finish(record, moved, "acceptance-applied", final.Choice, reason, actor);
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    internal void ReconcilePending()
    {
        foreach (var record in records.PendingCardAcceptances())
        {
            var grounds = record.Timeline[0].AcceptanceGrounds!;
            var card = Refresh(grounds.TaskId, grounds.WatchPath);
            if (card is null) continue;
            try
            {
                if (record.Timeline.Any(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome))
                {
                    if (RecordVerdicts(record, card)) Reconcile(record, card);
                }
                else if (Revision(card) != grounds.Revision)
                    Finish(record, card, "acceptance-superseded", null, "The card changed before both reviewers finished.", TimelineActors.System);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not reconcile team acceptance {DecisionId}", record.Id);
            }
        }
    }

    // Recover a landed effect from the correlated lane/claim receipt and compare
    // shadow verdicts with the actual human decision even after a restart.
    private bool Reconcile(StudioDecisionRecord record, TaskInfo card)
    {
        var grounds = record.Timeline[0].AcceptanceGrounds!;
        var final = record.Timeline.LastOrDefault(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
        if (final is null) return false;
        var exit = timeline.ReadLaneHistory(card.FolderPath).FirstOrDefault(row =>
            row.Kind == TimelineEventKinds.LaneChanged && row.Ts >= grounds.EnteredLaneAt
            && row.Details?.GetValueOrDefault("from") == TaskStates.HumanReview);
        var correlated = exit?.Details?.GetValueOrDefault("operationId") == record.Id
            || (card.State is TaskStates.Completed or TaskStates.Archive) && card.CompletionClaim?.OperationId == record.Id
            || card.State == TaskStates.Ready && TaskStateMachine.HasCorrelatedReadyMove(card, record.Id, logger);
        if (correlated && !grounds.Shadow && final.Choice is { } choice)
        {
            Finish(record, card, "acceptance-applied", choice, VerdictReasons(record), "team-member:" + grounds.Plan.MemberId);
            return true;
        }
        if (exit is null)
        {
            if (card.State != TaskStates.HumanReview
                || Revision(card with { PendingIntent = null }) == grounds.Revision)
                return false;
            Finish(record, card, "acceptance-superseded", null, "The delivery changed in Human Review.", TimelineActors.System);
            return true;
        }
        var to = exit.Details?.GetValueOrDefault("to");
        var human = TimelineActors.IsHuman(exit.Actor) || TimelineActors.IsOperatorAgent(exit.Actor)
            || TimelineActors.IsServiceAccount(exit.Actor)
            || exit.Details?.GetValueOrDefault(LaneChangeCauses.DetailKey) == LaneChangeCauses.OperatorRequeue
                && exit.Details?.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey)?.StartsWith("follow-up-queued-", StringComparison.Ordinal) == true;
        var actual = human ? to switch
        {
            TaskStates.Completed => Accept,
            TaskStates.Ready or TaskStates.Progress => Reject,
            _ => null,
        } : null;
        if (actual is not null)
        {
            var comparison = string.Join("\n", Verdicts(record).Select(step =>
                $"{step.TeamDecision!.MemberId}: {step.Choice} ({(step.Choice == actual ? "agrees" : "differs")}) - {step.Reasons}"));
            Finish(record, card, "acceptance-human-outcome", actual,
                $"Human decision: {actual}.\n{comparison}\n{exit.Details?.GetValueOrDefault("reason")}", exit.Actor);
        }
        else
            Finish(record, card, "acceptance-superseded", null, "The card left this acceptance window.", exit.Actor);
        return true;
    }

    private void Finish(StudioDecisionRecord record, TaskInfo card, string kind, string? choice, string reason, string actor)
    {
        // Before the receipt below, which ends the repetition of this step after a stop.
        if (kind == "acceptance-applied" && choice == Accept && !AnswerObjections(record, card, actor)) return;
        if (!timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = Now(), Kind = TimelineEventKinds.AcceptanceRailActed, Actor = actor, Summary = reason,
            Details = new() { ["action"] = kind, ["decisionId"] = record.Id, ["outcome"] = choice ?? "superseded" },
        }, row => row.Kind == TimelineEventKinds.AcceptanceRailActed
            && row.Details?.GetValueOrDefault("decisionId") == record.Id && row.Details?.GetValueOrDefault("action") == kind))
            return;
        IReadOnlyList<StudioDecisionDecider> deciders = kind == "acceptance-human-outcome"
            ? [new(StudioDecisionDecider.ActorKind(actor), actor, choice!, Now())] : [];
        records.Append(record.Id, kind, new(kind, Now(), StudioDecisionStatuses.Decided, choice, reason, deciders));
    }

    /// <summary>AGT-5870: a member that accepts the card answers the conditions its review left open, with the reason it gave.</summary>
    private bool AnswerObjections(StudioDecisionRecord record, TaskInfo card, string actor)
    {
        var verdict = Verdicts(record).First(step => step.TeamDecision!.Role == TeamDecisionCoordinator.First);
        var open = conditions.Read(card);
        if (open.Unresolved == 0) return true;
        var project = projects.FindByStorageLocation(card.WatchPath);
        var member = project is null ? null : activations.FindInstance(project.WorkspaceId, verdict.TeamDecision!.MemberId!);
        return open.Items.Where(item => item.Objects).All(item => conditions.Check(card, open.AttemptId!, item, actor,
            member is null ? verdict.TeamDecision!.MemberId! : CardTeamReader.NameOf(member), verdict.Reasons ?? "", Now()));
    }

    private bool RecordVerdicts(StudioDecisionRecord record, TaskInfo card)
    {
        if (!record.Timeline.Any(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome)) return false;
        return timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = Now(), Kind = TimelineEventKinds.AcceptanceRailActed, Actor = TimelineActors.System,
            Summary = (VerdictReasons(record) + "\n" + record.Timeline.Last(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome).Reasons).Trim(),
            Details = new() { ["action"] = "team-verdicts", ["decisionId"] = record.Id,
                ["mode"] = record.Timeline[0].AcceptanceGrounds!.Shadow ? "shadow" : "act" },
        }, row => row.Kind == TimelineEventKinds.AcceptanceRailActed
            && row.Details?.GetValueOrDefault("decisionId") == record.Id
            && row.Details?.GetValueOrDefault("action") == "team-verdicts");
    }

    // One row names every missing verdict. A later pass adds a row only for a member or reason not named before;
    // the time of the latest question is kept on the decision record.
    private void RecordMissingVerdicts(StudioDecisionRecord record)
    {
        if (Settled(record) || record.Timeline.Any(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome)) return;
        var given = Verdicts(record).Select(step => step.TeamDecision!.Role).ToArray();
        var missing = record.Timeline.Where(step => step.TeamDecision is { Missing: not null } team
            && !given.Contains(team.UnavailableRole)).ToArray();
        if (missing.Length == 0) return;
        var grounds = record.Timeline[0].AcceptanceGrounds!;
        if (Refresh(grounds.TaskId, grounds.WatchPath) is not { } card || Revision(card) != grounds.Revision) return;
        var keys = missing.Select(step => $"{step.TeamDecision!.MemberId}@{step.TeamDecision.Missing!.SinceUtc:O}").ToArray();
        timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = Now(), Kind = TimelineEventKinds.AcceptanceRailActed, Actor = TimelineActors.System,
            Summary = string.Join("\n", missing.Select(step => step.Reasons)),
            Details = new() { ["action"] = MissingVerdictAction, ["decisionId"] = record.Id, ["missing"] = string.Join(';', keys) },
        }, row => row.Kind == TimelineEventKinds.AcceptanceRailActed
            && row.Details?.GetValueOrDefault("decisionId") == record.Id
            && row.Details?.GetValueOrDefault("action") == MissingVerdictAction
            && keys.All((row.Details?.GetValueOrDefault("missing") ?? "").Split(';').Contains));
    }

    private Dictionary<string, string> MemberNames(ProjectRecord project, StudioTeamDecisionPlan plan) =>
        new[] { plan.MemberId, plan.SecondOpinionGiver }.OfType<string>().Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => activations.FindInstance(project.WorkspaceId, id) is { } member
                ? member.Name ?? member.DisplayName ?? id : id, StringComparer.Ordinal);

    private static bool Settled(StudioDecisionRecord record) =>
        record.Timeline.Any(step => step.Kind is "acceptance-applied" or "acceptance-human-outcome" or "acceptance-superseded");

    private static IEnumerable<StudioDecisionStep> Verdicts(StudioDecisionRecord record) =>
        record.Timeline.Where(step => step.TeamDecision?.Role is TeamDecisionCoordinator.First or TeamDecisionCoordinator.SecondOpinion);

    private static string VerdictReasons(StudioDecisionRecord record) => string.Join("\n",
        Verdicts(record).Select(step => $"{step.TeamDecision!.MemberId}: {step.Choice}. {step.Reasons}"));

    private sealed record ReviewDelivery(string? Brief, string? ResultStatus, string? Deliverable, string? ResultEvidence);

    private static ReviewDelivery ReadDelivery(TaskInfo card)
    {
        var deliverable = NamedDeliverableReader.Read(card).Path;
        var resultEvidence = deliverable?.StartsWith("results/", StringComparison.Ordinal) == true
            && deliverable != "results/status.md"
            && Path.GetExtension(deliverable).ToLowerInvariant() is ".txt" or ".md" or ".html" or ".json"
            ? ReadText(card, deliverable) : null;
        return new(ReadText(card, "prompt.md"), ReadText(card, "results/status.md"), deliverable, resultEvidence);
    }

    // AGT-5228: both reviewers see whether docs-only evidence stands in for build and test evidence.
    internal static string Evidence(TaskInfo card, AcceptanceReadinessItem readiness, string holdReason,
        DocsOnlyAcceptanceEvidence? docsOnly)
        => Evidence(card, readiness, holdReason, docsOnly, ReadDelivery(card));

    private static string Evidence(TaskInfo card, AcceptanceReadinessItem readiness, string holdReason,
        DocsOnlyAcceptanceEvidence? docsOnly, ReviewDelivery delivery)
        => JsonSerializer.Serialize(new
        {
            card.Title, card.Summary, card.Kind, card.Mode, card.TaskType,
            delivery.Brief, delivery.ResultStatus,
            card.Commits, Readiness = readiness, HoldReason = holdReason,
            delivery.Deliverable, delivery.ResultEvidence,
            AcceptanceEvidence = docsOnly is null ? null : new
            {
                docsOnly.EvidenceClass, docsOnly.Satisfied, docsOnly.Reason, docsOnly.ReviewId, docsOnly.IntegrationSha,
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string? ReadText(TaskInfo card, string relative)
    {
        var path = Path.Combine(card.FolderPath, relative);
        return FilesystemPathBoundary.IsRegularFileUnder(card.FolderPath, path)
            ? BoundedFileRead.ReadAllTextOrNull(path, 64 * 1024) : null;
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
