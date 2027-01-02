using System.Text.Json.Serialization;
using AgentStudio.Operations.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

/// <summary>
/// The authority an operator agent request needs (security model SM-4):
/// T0 observe is always admitted to an active session, T1 routine needs a
/// standing grant, T2 high risk needs the Owner's approval of the exact request.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperatorTier>))]
public enum OperatorTier
{
    [JsonStringEnumMemberName("T0")] T0,
    [JsonStringEnumMemberName("T1")] T1,
    [JsonStringEnumMemberName("T2")] T2,
}

/// <summary>What one operation acts on, and so which grant scope can cover it.</summary>
public static class OperatorScopeKinds
{
    public const string Workspace = "workspace";
    public const string Project = "project";
    public const string Environment = "environment";
    public const string Host = "host";

    public static readonly IReadOnlyList<string> All = [Workspace, Project, Environment, Host];
}

public static class OperatorOperationIds
{
    public const string ToolUseRead = TeamMemberToolUseOperation.Id;
    public const string Observe = "observe";
    public const string HostInspect = "host.inspect";
    public const string RouteRequestApply = "project.route-request.apply";
    public const string RouteRequestPreview = "project.route-request.preview";
    public const string CardRequeue = "card.requeue";
    public const string CardSteer = "card.steer";
    public const string CardAttention = "card.attention";
    /// <summary>AGT-4743: archive a card with a written reason; the level of <see cref="CardArchiveOverride"/> decides whether it may discard delivery.</summary>
    public const string CardArchive = "card.archive";
    /// <summary>
    /// AGT-4747: accept a card in Human Review by a plain move into Completed.
    /// The move's completion check admits it only with green evidence: the
    /// review content verdict and, where required, the integration.
    /// </summary>
    public const string CardAccept = "card.accept";
    public const string CardAcceptance = "card.acceptance";
    /// <summary>AGT-4746: set the route (CLI, model, thinking level, pin) of a card that is not running.</summary>
    public const string CardRoute = "card.route";
    public const string CardPlan = "card.plan";
    /// <summary>AGT-5029: mark a card to run alone in its project with a reason, or clear the mark.</summary>
    public const string CardExclusive = "card.exclusive";
    /// <summary>AGT-5509: name the loss a card should reduce and its target, or remove both.</summary>
    public const string CardImprovement = "card.improvement";
    /// <summary>AGT-4746: append a section to the prompt of a card that is not running.</summary>
    public const string CardPromptAppend = "card.prompt-append";
    /// <summary>AGT-4746: set or undo the model of review steps of one project.</summary>
    public const string StepRouteSet = "project.step-route.set";
    /// <summary>AGT-4746: prefer one provider for new and waiting cards, or end it.</summary>
    public const string DistributionApply = "routing.distribution.apply";
    /// <summary>AGT-5247: the Quota steward refers a distribution move outside the round's allowed set to the Owner.</summary>
    public const string DistributionEscalate = "routing.distribution.escalate";
    public const string ProviderPreferenceSet = "routing.provider-preference";
    /// <summary>
    /// AGT-4768: create a goal, set its fields, move its state, continue an
    /// Outcome as a Guardrail, or set a Dossier's goal links. Rank, hard limit
    /// and threshold confirmation stay with the Owner.
    /// </summary>
    public const string GoalChange = "goal.change";
    public const string GoalPursue = "goal.pursue";
    public const string GoalDraft = "goal.draft";
    public const string AttentionDismiss = "attention.dismiss";
    public const string OperatorArtifactRetry = "operator-artifact.retry";
    public const string OperatorLogAppend = "operator-log.append";
    /// <summary>AGT-4761: create a draft Dossier in a new docs/ folder.</summary>
    public const string DossierCreate = "dossier.create";
    /// <summary>AGT-4761: publish a page into a Dossier.</summary>
    public const string DossierPublish = "dossier.publish";
    /// <summary>AGT-4761: set a Dossier's kind, area, tags, title or summary.</summary>
    public const string DossierSet = "dossier.set";
    /// <summary>AGT-4761: move a Dossier's status with a reason; archiving is routine, like a card archive.</summary>
    public const string DossierMove = "dossier.move";
    public const string DossierDecision = "dossier.decision";
    /// <summary>AGT-5024: propose a milestone of a project from a release, an approved concept or a reached goal.</summary>
    public const string MilestonePropose = "milestone.propose";
    /// <summary>AGT-5024: confirm or reject a proposed milestone with a reason; writes its decision record.</summary>
    public const string MilestoneDecide = "milestone.decide";
    /// <summary>AGT-5024: mark a milestone seen for the calling user.</summary>
    public const string MilestoneSeen = "milestone.seen";
    /// <summary>AGT-5024: send a course correction of a milestone; writes a decision record with its text.</summary>
    public const string MilestoneCourseCorrect = "milestone.course-correct";
    public const string ServiceRestart = "service.restart";
    public const string HostDrain = "host.drain";
    public const string HostResume = "host.resume";
    public const string HostLogsCollect = "host.logs.collect";
    public const string HostConfigurationApply = "host.configuration.apply";
    public const string HostCertificateIssue = "host.certificate.issue";
    public const string HostCertificateRevoke = "host.certificate.revoke";
    public const string GateRerun = "gate.rerun";
    public const string DeployRecord = "deploy.record";
    public const string StageDeploy = "stage.deploy";
    public const string ProductionPromote = "production.promote";
    public const string RunnerCapacityTrial = "runner-capacity-trial";
    public const string HostedGitCreate = "project.hosted-git.create";
    public const string ProjectTestingSet = "project.testing.set";
    public const string SecretsChange = "secrets.change";
    public const string ExposureChange = "exposure.change";
    public const string DataDelete = "data.delete";
    public const string HistoryRewrite = "history.rewrite";
    public const string GateBypass = "gate.bypass";
    public const string CardAcceptOverride = "card.accept-override";
    public const string CardArchiveOverride = "card.archive-override";

    /// <summary>
    /// The operations whose Owner approval adds
    /// <see cref="IamPermissions.ProjectCardsOverride"/> to the one request it
    /// admits (ES-2).
    /// </summary>
    public static readonly IReadOnlyList<string> CardOverride = [CardAcceptOverride, CardArchiveOverride];
    public const string KeysRotate = "keys.rotate";
    public const string HostEnrollment = "host.enrollment";
    public const string AccessChange = "access.change";
    public const string GrantChange = "grant.change";
    public const string CatalogueChange = "catalogue.change";
    public const string DeployBlockerOverride = "deploy.blocker-override";
    public const string PostMergeStopLift = "post-merge.stop-lift";
    public const string CardObject = "card.object";
    public const string TeamMemberChangeRequest = "team-member.change-request";
    public const string TeamMemberItemPublish = "team-member.item.publish";
    public const string TeamMemberReportPublish = "team-member.report.publish";
    public const string TeamMemberProposalDraft = "team-member.proposal.draft";
    public const string TeamMemberDecisionRequest = "team-member.decision.request";
    public const string TeamMemberProposalAccept = "team-member.proposal.accept";
    public const string TeamMemberImportanceAdjust = "team-member.importance.adjust";
    public const string TeamMemberBudgetRebalance = "team-member.budget.rebalance";
    public const string TeamMemberPause = "team-member.pause";
    public const string DesignRuleChange = "design.rule.change";
    public const string DesignReviewUi = "design.review.ui";

    public static readonly IReadOnlyList<string> TeamMemberPublish =
        [TeamMemberItemPublish, TeamMemberReportPublish, TeamMemberProposalDraft, TeamMemberDecisionRequest];
    public static readonly IReadOnlyList<string> TeamMemberManager =
        [TeamMemberProposalAccept, TeamMemberImportanceAdjust, TeamMemberBudgetRebalance, TeamMemberPause];
    public static readonly IReadOnlyList<string> TeamMemberAll = [.. TeamMemberPublish, .. TeamMemberManager];
    // The chief of staff also requeues through the team member operation route; card.requeue
    // stays a plain T1 operator operation and never requires a team member principal elsewhere.
    public static readonly IReadOnlyList<string> TeamMemberManagerRoute = [.. TeamMemberManager, CardRequeue];
    public static readonly IReadOnlyList<string> TeamMemberRoute = [.. TeamMemberPublish, .. TeamMemberManagerRoute];
}

/// <summary>One catalogued operation: exactly one tier and the kind of scope it acts on.</summary>
public sealed record OperatorOperation(string Id, OperatorTier Tier, string ScopeKind, string Title)
{
    internal TeamDecisionOperation? TeamDecision { get; init; }
}

internal sealed record TeamDecisionOperation(IReadOnlyList<string> Paths, string? Trigger,
    IReadOnlyList<TeamDecisionOutcome> Outcomes);

internal sealed record TeamDecisionOutcome(string Id, bool RequiresRuleIdAndReason = false);

/// <summary>
/// How a route's request body refines its operation. The rule names the
/// operation a request has when the refinement does not change it.
/// </summary>
public enum OperatorRouteRefinement
{
    None,
    /// <summary>
    /// The target lane decides: a queue lane is a requeue, a move into Human
    /// Review skips the gate. With <c>operatorOverride</c> a move into
    /// Completed is an override acceptance, and with <c>archiveOverride</c> a
    /// move into Archive is an archive override (ES-2); a plain move into
    /// Archive is the routine archive (AGT-4743), which the move route refuses
    /// for a card with unintegrated delivery unless the level of the archive
    /// override is <c>free</c> (AGT-5883), and a plain move into Completed
    /// is the acceptance the completion check admits only with green evidence
    /// (AGT-4747).
    /// </summary>
    CardMove,
    /// <summary>The operation stays routine only for a commit with full gate evidence (D2); otherwise it bypasses the gate.</summary>
    GateEvidence,
    /// <summary>The target environment decides between a stage deploy and a production promotion, then gate evidence.</summary>
    ReleaseDeployment,
    TeamMemberOperation,
}

/// <summary>The request facts a refinement reads; the classifier collects them.</summary>
public sealed record OperatorRequestFacts(string? TargetLane = null, string? EnvironmentKind = null,
    bool FullGateEvidence = false, string? TeamMemberOperationId = null,
    bool OperatorOverride = false, bool ArchiveOverride = false);

/// <summary>
/// The operator agent's operation catalogue (security model SM-4, decisions
/// D2 and D3). Each catalogued operation has one tier and one scope kind.
/// Every request of an operator session or operator API token resolves
/// through it: a read is T0 observe; a write is catalogued only by a rule
/// below, and an uncatalogued write is refused to an operator session and
/// left to the role of a token. Direct pushes to protected branches have no
/// operation (D3): a change reaches them as a card through the gate. The
/// operation list stays code; what each operation asks of the Owner is the
/// installation's confirmation level (<see cref="OperatorConfirmationLevels"/>,
/// Owner decision 06.12.2026).
/// <para>
/// Route patterns use the syntax of <see cref="RoutePermissionCatalog"/>:
/// a literal segment, <c>{}</c> for a route parameter, <c>*</c> for any one
/// segment and a trailing <c>**</c> for any rest. Rules are narrow and must
/// not overlap; the inventory test fails for a route two rules match.
/// </para>
/// </summary>
public static class OperatorOperationCatalog
{
    public sealed record RouteRule(string Methods, string Pattern, string OperationId,
        OperatorRouteRefinement Refinement = OperatorRouteRefinement.None)
    {
        internal string[] Segments { get; } = Pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Scoped team member operations with no generic operator route.</summary>
    internal static IReadOnlyList<string> ScopedTeamMemberOperations { get; } =
        [.. SteeringPolicy.Operations, OperatorOperationIds.CardObject, OperatorOperationIds.GoalDraft, OperatorOperationIds.GoalPursue, OperatorOperationIds.CardPlan,
            OperatorOperationIds.DesignRuleChange, OperatorOperationIds.DesignReviewUi, OperatorOperationIds.CardAcceptance,
            OperatorOperationIds.DistributionEscalate, OperatorOperationIds.ToolUseRead];

    public static readonly IReadOnlyList<OperatorOperation> Operations =
    [
        new(OperatorOperationIds.ToolUseRead, OperatorTier.T0, OperatorScopeKinds.Workspace, "Read tool-use metrics"),
        new(OperatorOperationIds.Observe, OperatorTier.T0, OperatorScopeKinds.Workspace,
            "Read board, cards, runs, logs, metrics, host status, audit and credential metadata"),
        new(OperatorOperationIds.HostInspect, OperatorTier.T0, OperatorScopeKinds.Host, "Inspect a host"),
        new(OperatorOperationIds.RouteRequestPreview, OperatorTier.T0, OperatorScopeKinds.Project, "Preview one scoped route request"),
        new(SteeringPolicy.Read, OperatorTier.T1, OperatorScopeKinds.Project, "Read scoped Steering evidence"),
        new(SteeringPolicy.Publish, OperatorTier.T1, OperatorScopeKinds.Project, "Publish a redacted Steering finding"),
        new(SteeringPolicy.Create, OperatorTier.T1, OperatorScopeKinds.Project, "Create an ordinary Steering card"),
        new(SteeringPolicy.Steer, OperatorTier.T1, OperatorScopeKinds.Project, "Continue an ordinary Steering card"),
        new(OperatorOperationIds.CardRequeue, OperatorTier.T1, OperatorScopeKinds.Project, "Requeue a card"),
        new(OperatorOperationIds.CardSteer, OperatorTier.T1, OperatorScopeKinds.Project, "Steer a card's run"),
        new(OperatorOperationIds.CardAttention, OperatorTier.T1, OperatorScopeKinds.Project, "Take card attention"),
        new(OperatorOperationIds.CardArchive, OperatorTier.T1, OperatorScopeKinds.Project,
            "Archive a card with a written reason"),
        new(OperatorOperationIds.CardAccept, OperatorTier.T1, OperatorScopeKinds.Project,
            "Accept a card in Human Review whose evidence the completion check admits"),
        new(OperatorOperationIds.CardAcceptance, OperatorTier.T1, OperatorScopeKinds.Project,
            "Decide acceptance of a held card with a blind second opinion")
        {
            TeamDecision = new([], "held Human Review card", [new("accept"), new("reject")]),
        },
        new(OperatorOperationIds.CardRoute, OperatorTier.T1, OperatorScopeKinds.Project,
            "Set the route of a card that is not running"),
        new(OperatorOperationIds.CardExclusive, OperatorTier.T1, OperatorScopeKinds.Project,
            "Mark a card to run alone in its project with a reason, or clear the mark"),
        new(OperatorOperationIds.CardImprovement, OperatorTier.T1, OperatorScopeKinds.Project,
            "Name the loss a card should reduce and its target, remove both, or write the lesson of its closed check"),
        new(OperatorOperationIds.CardPromptAppend, OperatorTier.T1, OperatorScopeKinds.Project,
            "Append a section to the prompt of a card that is not running"),
        new(OperatorOperationIds.StepRouteSet, OperatorTier.T1, OperatorScopeKinds.Project,
            "Set or undo the model of review steps"),
        new(OperatorOperationIds.DistributionApply, OperatorTier.T1, OperatorScopeKinds.Workspace,
            "Apply or undo a temporary card distribution move or a whole distribution round"),
        new(OperatorOperationIds.DistributionEscalate, OperatorTier.T2, OperatorScopeKinds.Workspace,
            "Refer a distribution move outside the round's allowed set to the Owner"),
        new(OperatorOperationIds.ProviderPreferenceSet, OperatorTier.T1, OperatorScopeKinds.Workspace,
            "Prefer one provider for new and waiting cards, or end it"),
        new(OperatorOperationIds.CardPlan, OperatorTier.T1, OperatorScopeKinds.Project,
            "Plan cards from a project brief in a team member occurrence"),
        new(OperatorOperationIds.GoalPursue, OperatorTier.T1, OperatorScopeKinds.Project,
            "Pursue one goal as its team lead"),
        new(OperatorOperationIds.GoalDraft, OperatorTier.T1, OperatorScopeKinds.Project,
            "Propose a Draft goal in a team member occurrence"),
        new(OperatorOperationIds.DesignRuleChange, OperatorTier.T1, OperatorScopeKinds.Project,
            "Decide on changes to Studio design rules")
        {
            TeamDecision = new(["docs/quality/design/**"], null, [new("accept"), new("changes-required")]),
        },
        new(OperatorOperationIds.DesignReviewUi, OperatorTier.T1, OperatorScopeKinds.Project,
            "Decide on visual review concerns")
        {
            TeamDecision = new([], "visual-review verdict `concerns` citing a DR id",
                [new("accept"), new("changes-required"), new("waive", RequiresRuleIdAndReason: true)]),
        },
        new(OperatorOperationIds.GoalChange, OperatorTier.T1, OperatorScopeKinds.Project,
            "Move a goal or set the goals a Dossier links"),
        new(OperatorOperationIds.AttentionDismiss, OperatorTier.T1, OperatorScopeKinds.Workspace, "Dismiss open operator attention items"),
        new(OperatorOperationIds.OperatorArtifactRetry, OperatorTier.T1, OperatorScopeKinds.Host, "Request one exact artifact retry"),
        new(OperatorOperationIds.OperatorLogAppend, OperatorTier.T1, OperatorScopeKinds.Project, "Append an operator log entry"),
        new(OperatorOperationIds.DossierCreate, OperatorTier.T1, OperatorScopeKinds.Project, "Create a draft Dossier"),
        new(OperatorOperationIds.DossierPublish, OperatorTier.T1, OperatorScopeKinds.Project, "Publish a Dossier page"),
        new(OperatorOperationIds.DossierSet, OperatorTier.T1, OperatorScopeKinds.Project,
            "Set a Dossier's kind, area, tags, title or summary"),
        new(OperatorOperationIds.DossierDecision, OperatorTier.T1, OperatorScopeKinds.Project,
            "Edit or confirm a decision in a document"),
        new(OperatorOperationIds.MilestonePropose, OperatorTier.T1, OperatorScopeKinds.Project,
            "Propose a milestone from a release, an approved concept or a reached goal"),
        new(OperatorOperationIds.MilestoneDecide, OperatorTier.T1, OperatorScopeKinds.Project,
            "Confirm or reject a proposed milestone with a reason"),
        new(OperatorOperationIds.MilestoneSeen, OperatorTier.T1, OperatorScopeKinds.Project,
            "Mark a milestone seen for the calling user"),
        new(OperatorOperationIds.MilestoneCourseCorrect, OperatorTier.T1, OperatorScopeKinds.Project,
            "Send a course correction of a milestone to the team lead"),
        new(OperatorOperationIds.DossierMove, OperatorTier.T1, OperatorScopeKinds.Project,
            "Move a Dossier's status with a written reason, archiving included"),
        new(OperatorOperationIds.ServiceRestart, OperatorTier.T1, OperatorScopeKinds.Host, "Restart an allowlisted service"),
        new(OperatorOperationIds.HostDrain, OperatorTier.T1, OperatorScopeKinds.Host, "Drain a host"),
        new(OperatorOperationIds.HostResume, OperatorTier.T1, OperatorScopeKinds.Host, "Resume a host"),
        new(OperatorOperationIds.HostLogsCollect, OperatorTier.T0, OperatorScopeKinds.Host, "Collect allowlisted host logs"),
        new(OperatorOperationIds.HostConfigurationApply, OperatorTier.T1, OperatorScopeKinds.Host,
            "Apply a reviewed host configuration file"),
        new(OperatorOperationIds.HostCertificateIssue, OperatorTier.T1, OperatorScopeKinds.Host,
            "Issue a short host certificate"),
        new(OperatorOperationIds.HostCertificateRevoke, OperatorTier.T1, OperatorScopeKinds.Host,
            "Revoke a host certificate"),
        new(OperatorOperationIds.GateRerun, OperatorTier.T1, OperatorScopeKinds.Project, "Re-run a gate"),
        new(OperatorOperationIds.DeployRecord, OperatorTier.T1, OperatorScopeKinds.Project, "Record deploy"),
        new(OperatorOperationIds.StageDeploy, OperatorTier.T1, OperatorScopeKinds.Environment,
            "Deploy a gate-verified commit to stage"),
        new(OperatorOperationIds.ProductionPromote, OperatorTier.T1, OperatorScopeKinds.Environment,
            "Promote a commit with full gate evidence"),
        new(OperatorOperationIds.RouteRequestApply, OperatorTier.T2, OperatorScopeKinds.Project, "Confirm one scoped route operation"),
        new(OperatorOperationIds.TeamMemberChangeRequest, OperatorTier.T2, OperatorScopeKinds.Workspace, "Confirm a team member change"),
        new(OperatorOperationIds.RunnerCapacityTrial, OperatorTier.T2, OperatorScopeKinds.Project, "Confirm a runner capacity trial"),
        new(OperatorOperationIds.HostedGitCreate, OperatorTier.T1, OperatorScopeKinds.Project, "Create hosted repository"),
        new(OperatorOperationIds.ProjectTestingSet, OperatorTier.T2, OperatorScopeKinds.Project, "Set the testing strategy"),
        new(OperatorOperationIds.SecretsChange, OperatorTier.T2, OperatorScopeKinds.Project, "Change secrets"),
        new(OperatorOperationIds.ExposureChange, OperatorTier.T2, OperatorScopeKinds.Project, "Change firewall or exposure"),
        new(OperatorOperationIds.DataDelete, OperatorTier.T2, OperatorScopeKinds.Project, "Delete data"),
        new(OperatorOperationIds.HistoryRewrite, OperatorTier.T2, OperatorScopeKinds.Project, "Force push or rewrite history"),
        new(OperatorOperationIds.GateBypass, OperatorTier.T2, OperatorScopeKinds.Project, "Bypass a gate"),
        new(OperatorOperationIds.CardAcceptOverride, OperatorTier.T2, OperatorScopeKinds.Project,
            "Accept a card with an override and a written reason"),
        new(OperatorOperationIds.CardArchiveOverride, OperatorTier.T2, OperatorScopeKinds.Project,
            "Archive a card with an override and a written reason"),
        new(OperatorOperationIds.KeysRotate, OperatorTier.T2, OperatorScopeKinds.Workspace, "Rotate keys"),
        new(OperatorOperationIds.HostEnrollment, OperatorTier.T2, OperatorScopeKinds.Host, "Enroll or remove a host"),
        new(OperatorOperationIds.AccessChange, OperatorTier.T2, OperatorScopeKinds.Workspace, "Change access"),
        new(OperatorOperationIds.GrantChange, OperatorTier.T2, OperatorScopeKinds.Workspace, "Change standing grants"),
        new(OperatorOperationIds.CatalogueChange, OperatorTier.T2, OperatorScopeKinds.Workspace,
            "Change the operation catalogue"),
        new(OperatorOperationIds.DeployBlockerOverride, OperatorTier.T2, OperatorScopeKinds.Workspace,
            "Override a deploy or restart preflight blocker"),
        new(OperatorOperationIds.PostMergeStopLift, OperatorTier.T2, OperatorScopeKinds.Project,
            "Lift a develop stop caused by an environment fault"),
        new(OperatorOperationIds.CardObject, OperatorTier.T1, OperatorScopeKinds.Project, "Object to a card during brief check"),
        new(OperatorOperationIds.TeamMemberItemPublish, OperatorTier.T1, OperatorScopeKinds.Workspace, "Publish a team member item"),
        new(OperatorOperationIds.TeamMemberReportPublish, OperatorTier.T1, OperatorScopeKinds.Workspace, "Publish a team member report"),
        new(OperatorOperationIds.TeamMemberProposalDraft, OperatorTier.T1, OperatorScopeKinds.Workspace, "Draft a team member proposal"),
        new(OperatorOperationIds.TeamMemberDecisionRequest, OperatorTier.T1, OperatorScopeKinds.Workspace, "Request an Owner decision"),
        new(OperatorOperationIds.TeamMemberProposalAccept, OperatorTier.T1, OperatorScopeKinds.Workspace, "Accept a proposal"),
        new(OperatorOperationIds.TeamMemberImportanceAdjust, OperatorTier.T1, OperatorScopeKinds.Workspace, "Adjust importance"),
        new(OperatorOperationIds.TeamMemberBudgetRebalance, OperatorTier.T1, OperatorScopeKinds.Workspace, "Rebalance team member budget"),
        new(OperatorOperationIds.TeamMemberPause, OperatorTier.T1, OperatorScopeKinds.Workspace, "Pause a team member"),
    ];

    /// <summary>Typed host operations of the Operations Server, by their definition id.</summary>
    public static readonly IReadOnlyDictionary<string, string> TypedOperations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [OperationCatalogue.HostInspect.Id] = OperatorOperationIds.HostInspect,
        [OperationCatalogue.ServiceRestart.Id] = OperatorOperationIds.ServiceRestart,
        [OperationCatalogue.HostDrain.Id] = OperatorOperationIds.HostDrain,
        [OperationCatalogue.HostResume.Id] = OperatorOperationIds.HostResume,
        [OperationCatalogue.HostLogsCollect.Id] = OperatorOperationIds.HostLogsCollect,
        [OperationCatalogue.HostConfigurationApply.Id] = OperatorOperationIds.HostConfigurationApply,
    };

    /// <summary>Lanes a requeue may move a card into: ahead of a run, never past the gate.</summary>
    public static readonly IReadOnlySet<string> QueueLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { TaskStates.Backlog, TaskStates.Preparation, TaskStates.OrchestratorPrep, TaskStates.Ready };

    /// <summary>Lanes only the gate and review may move a card into; a direct move bypasses the gate.</summary>
    public static readonly IReadOnlySet<string> DeliveredLanes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { TaskStates.HumanReview, TaskStates.Completed };

    /// <summary>Write rules. Reads (GET, HEAD, OPTIONS and read-only POSTs) are <see cref="OperatorOperationIds.Observe"/>.</summary>
    public static readonly IReadOnlyList<RouteRule> Routes =
    [
        // --- T1 routine ------------------------------------------------------
        new("POST", "/api/projects/{}/operator-admission/route-change/requests", OperatorOperationIds.RouteRequestPreview),
        new("POST", "/api/tasks/{}/move", OperatorOperationIds.CardRequeue, OperatorRouteRefinement.CardMove),
        new("POST", "/api/tasks/{}/restore-from-failed-pickup", OperatorOperationIds.CardRequeue),
        // AGT-4782: parking holds a card out of dispatch in its lane, the authority of a requeue to Backlog.
        new("POST", "/api/tasks/{}/park", OperatorOperationIds.CardRequeue),
        new("POST", "/api/tasks/{}/unpark", OperatorOperationIds.CardRequeue),
        new("POST", "/api/tasks/{}/continue", OperatorOperationIds.CardSteer),
        new("POST", "/api/tasks/{}/attention", OperatorOperationIds.CardAttention),
        new("PUT", "/api/tasks/{}/route", OperatorOperationIds.CardRoute),
        new("PUT", "/api/tasks/{}/exclusive", OperatorOperationIds.CardExclusive),
        new("PUT", "/api/tasks/{}/improvement", OperatorOperationIds.CardImprovement),
        new("DELETE", "/api/tasks/{}/improvement", OperatorOperationIds.CardImprovement),
        new("PUT", "/api/tasks/{}/improvement/lesson", OperatorOperationIds.CardImprovement),
        new("POST", "/api/tasks/{}/prompt/append", OperatorOperationIds.CardPromptAppend),
        new("POST", "/api/projects/{}/step-routes", OperatorOperationIds.StepRouteSet),
        new("POST", "/api/projects/{}/step-routes/{}/undo", OperatorOperationIds.StepRouteSet),
        new("POST", "/api/quota-distribution/moves", OperatorOperationIds.DistributionApply),
        new("POST", "/api/quota-distribution/moves/{}/undo", OperatorOperationIds.DistributionApply),
        new("POST", "/api/quota-distribution/step-moves/{}/undo", OperatorOperationIds.DistributionApply),
        new("POST", "/api/quota-distribution/rounds/{}/undo", OperatorOperationIds.DistributionApply),
        new("W", "/api/model-selection/policy/provider-preference", OperatorOperationIds.ProviderPreferenceSet),
        new("POST", "/api/operator/attention/dismiss", OperatorOperationIds.AttentionDismiss),
        new("POST", "/api/projects/{}/goals/{}/move", OperatorOperationIds.GoalChange),
        new("POST", "/api/projects/{}/goals/{}/milestones", OperatorOperationIds.GoalChange),
        new("PUT", "/api/projects/{}/goals/{}/milestones/{}", OperatorOperationIds.GoalChange),
        new("POST", "/api/projects/{}/goals/{}/milestones/{}/criteria/{}", OperatorOperationIds.GoalChange),
        new("POST", "/api/projects/{}/goals/{}/milestones/{}/move", OperatorOperationIds.GoalChange),
        new("POST", "/api/projects/{}/goals/{}/milestones/{}/reach", OperatorOperationIds.GoalChange),
        new("POST", "/api/projects/{}/goals/{}/milestones/{}/miss", OperatorOperationIds.GoalChange),
        new("PUT", "/api/projects/{}/workbenches/{}/goals", OperatorOperationIds.GoalChange),
        // AGT-4747: the desk's plain accept applies only a delivery its completion check admits: green acceptance.
        new("POST", "/api/operator/attention/{}/cards/{}/accept", OperatorOperationIds.CardAccept),
        new("POST", "/api/operator/attention/{}/cards/{}/accept-with-reason", OperatorOperationIds.CardAcceptOverride),
        new("POST", "/api/operator/attention/{}/cards/{}/accept-and-move-gap", OperatorOperationIds.GateBypass),
        // AGT-4727: releasing a card despite brief check findings, or exempting it, bypasses the check.
        new("POST", "/api/tasks/{}/brief-check/run-anyway", OperatorOperationIds.GateBypass),
        new("POST", "/api/tasks/{}/brief-check/skip", OperatorOperationIds.GateBypass),
        new("POST", "/api/operator/attention/{}/cards/{}/accept-and-move-gap-with-override", OperatorOperationIds.CardAcceptOverride),
        new("POST", "/api/operator/attention/{}/cards/{}/send-back", OperatorOperationIds.CardSteer),
        new("POST", "/api/projects/{}/operator-admission/{}/preview", OperatorOperationIds.TeamMemberReportPublish),
        new("POST", "/api/operator/log", OperatorOperationIds.OperatorLogAppend),
        new("POST", "/api/operator/log/article", OperatorOperationIds.OperatorLogAppend),
        // AGT-5285: an operator entry in a goal journal is an operator note on the goal.
        new("POST", "/api/projects/{}/goals/{}/journal", OperatorOperationIds.OperatorLogAppend),
        // AGT-4761: Dossier authoring from the terminal.
        new("POST", "/api/projects/{}/dossiers", OperatorOperationIds.DossierCreate),
        // CH-8: deleting a Draft Dossier is a delete like DELETE /api/tasks/{}; the route refuses a published one.
        new("DELETE", "/api/projects/{}/dossiers/{}", OperatorOperationIds.DataDelete),
        new("PUT", "/api/projects/{}/dossiers/{}/page", OperatorOperationIds.DossierPublish),
        new("PUT", "/api/projects/{}/dossiers/{}/fields", OperatorOperationIds.DossierSet),
        new("POST", "/api/projects/{}/dossiers/{}/decisions", OperatorOperationIds.DossierDecision),
        new("POST", "/api/projects/{}/milestones", OperatorOperationIds.MilestonePropose),
        new("POST", "/api/projects/{}/milestones/{}/confirm", OperatorOperationIds.MilestoneDecide),
        new("POST", "/api/projects/{}/milestones/{}/reject", OperatorOperationIds.MilestoneDecide),
        new("POST", "/api/projects/{}/milestones/{}/seen", OperatorOperationIds.MilestoneSeen),
        new("POST", "/api/projects/{}/milestones/{}/course-corrections", OperatorOperationIds.MilestoneCourseCorrect),
        new("POST", "/api/projects/{}/dossiers/{}/move", OperatorOperationIds.DossierMove),
        new("POST", "/api/hosts/{}/certificates", OperatorOperationIds.HostCertificateIssue),
        new("POST", "/api/hosts/{}/certificates/{}/revoke", OperatorOperationIds.HostCertificateRevoke),
        new("POST", "/api/hosts/{}/inspect", OperatorOperationIds.HostInspect),
        new("POST", "/api/hosts/{}/restart", OperatorOperationIds.ServiceRestart),
        new("POST", "/api/hosts/{}/drain", OperatorOperationIds.HostDrain),
        new("POST", "/api/hosts/{}/resume", OperatorOperationIds.HostResume),
        // AGT-3647: the deploy drain of one runner identity on a host.
        new("POST", "/api/clients/{}/drain", OperatorOperationIds.HostDrain),
        new("POST", "/api/clients/{}/resume", OperatorOperationIds.HostResume),
        new("POST", "/api/clients/{}/deploy-switch", OperatorOperationIds.HostDrain),
        new("POST", "/api/clients/{}/deploy-cancel", OperatorOperationIds.HostResume),
        // AGT-4781: re-probing one capability of a runner identity inspects the host.
        new("POST", "/api/clients/{}/capabilities/reprobe", OperatorOperationIds.HostInspect),
        new("POST", "/api/hosts/{}/logs", OperatorOperationIds.HostLogsCollect),
        new("POST", "/api/hosts/{}/configuration", OperatorOperationIds.HostConfigurationApply),
        new("POST", "/api/tasks/{}/integration/retry", OperatorOperationIds.GateRerun),
        new("POST", "/api/tasks/{}/review/retry", OperatorOperationIds.GateRerun),
        new("POST", "/api/tasks/{}/pipeline/steps/{}/run", OperatorOperationIds.GateRerun),
        new("POST", "/api/projects/{}/develop-check/fresh-run", OperatorOperationIds.GateRerun),
        new("POST", "/api/projects/{}/deploy/records", OperatorOperationIds.DeployRecord),
        new("POST", "/api/projects/{}/deploy/version-summary", OperatorOperationIds.DeployRecord),
        new("POST", "/api/projects/{}/environments/releases", OperatorOperationIds.StageDeploy,
            OperatorRouteRefinement.GateEvidence),
        new("POST", "/api/projects/{}/environments/promotions/approve", OperatorOperationIds.ProductionPromote,
            OperatorRouteRefinement.GateEvidence),
        new("POST", "/api/projects/{}/deploy/releases/{}/deployments", OperatorOperationIds.StageDeploy,
            OperatorRouteRefinement.ReleaseDeployment),
        new("POST", "/api/workspaces/{}/team-members/{}/change-requests", OperatorOperationIds.TeamMemberChangeRequest),
        new("POST", "/api/bench/runs", OperatorOperationIds.TeamMemberChangeRequest),
        new("POST", "/api/workspaces/{}/team-members/{}/operations/{}", OperatorOperationIds.TeamMemberItemPublish,
            OperatorRouteRefinement.TeamMemberOperation),

        // --- T2 high risk ----------------------------------------------------
        new("POST", "/api/projects/{}/operator-admission/route-change/requests/{}/{}", OperatorOperationIds.RouteRequestApply),
        new("POST", "/api/projects/{}/operator-admission/{}/permits/{}/confirm-capacity-trial", OperatorOperationIds.RunnerCapacityTrial),
        new("POST", "/api/projects/{}/operator-admission/{}/permits/{}/restore-capacity-trial", OperatorOperationIds.RunnerCapacityTrial),
        new("POST", "/api/projects/{}/hosted-repository", OperatorOperationIds.HostedGitCreate),
        new("PUT", "/api/projects/{}/testing", OperatorOperationIds.ProjectTestingSet),
        new("W", "/api/secrets/**", OperatorOperationIds.SecretsChange),
        new("W", "/api/projects/{}/secrets/**", OperatorOperationIds.SecretsChange),
        new("W", "/api/projects/{}/secret-bindings/**", OperatorOperationIds.SecretsChange),
        new("W", "/api/projects/{}/environments/{}/secrets/**", OperatorOperationIds.SecretsChange),
        new("W", "/api/projects/{}/urls/**", OperatorOperationIds.ExposureChange),
        new("POST", "/api/projects/{}/publish/website", OperatorOperationIds.ExposureChange),
        new("POST", "/api/projects/{}/publish/package", OperatorOperationIds.ExposureChange),
        new("DELETE", "/api/tasks/{}", OperatorOperationIds.DataDelete),
        new("DELETE", "/api/tasks/orphan-folder", OperatorOperationIds.DataDelete),
        new("W", "/api/projects/{}/environments/{}/volumes/**", OperatorOperationIds.DataDelete),
        new("POST", "/api/clients/retired/purge", OperatorOperationIds.DataDelete),
        new("W", "/api/git/cleanup/**", OperatorOperationIds.HistoryRewrite),
        new("W", "/api/git/branch-sweep/**", OperatorOperationIds.HistoryRewrite),
        new("W", "/api/git/branch-reclaim/**", OperatorOperationIds.HistoryRewrite),
        new("POST", "/api/tasks/{}/integration/rebase", OperatorOperationIds.HistoryRewrite),
        new("W", "/api/tasks/{}/merge/**", OperatorOperationIds.GateBypass),
        new("POST", "/api/tasks/{}/external-completion", OperatorOperationIds.GateBypass),
        new("W", "/api/projects/{}/environments/{}/telemetry/tokens", OperatorOperationIds.KeysRotate),
        new("W", "/api/projects/{}/environments/{}/telemetry/tokens/{}", OperatorOperationIds.KeysRotate),
        new("DELETE", "/api/clients/{}", OperatorOperationIds.HostEnrollment),
        new("DELETE", "/api/clients/{}/permanent", OperatorOperationIds.HostEnrollment),
        new("POST", "/api/clients/{}/retire", OperatorOperationIds.HostEnrollment),
        new("W", "/api/auth/runner-enrollments/**", OperatorOperationIds.HostEnrollment),
        new("DELETE", "/api/auth/runners/{}", OperatorOperationIds.HostEnrollment),
        new("POST", "/api/auth/runners/{}/credentials", OperatorOperationIds.KeysRotate),
        new("DELETE", "/api/auth/runners/{}/credentials/{}", OperatorOperationIds.KeysRotate),
        new("PUT", "/api/auth/runners/{}/projects", OperatorOperationIds.AccessChange),
        new("PUT", "/api/auth/runners/{}/renewal", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/iam/standing-grants/**", OperatorOperationIds.GrantChange),
        new("W", "/api/auth/iam/operator-approvals/**", OperatorOperationIds.GrantChange),
        new("W", "/api/auth/iam/operator-confirmation-levels/**", OperatorOperationIds.CatalogueChange),
        new("W", "/api/auth/users/**", OperatorOperationIds.AccessChange),
        new("POST", "/api/auth/invitations", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/api-tokens/**", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/iam/bindings/**", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/iam/groups/**", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/iam/service-accounts/**", OperatorOperationIds.AccessChange),
        new("W", "/api/auth/iam/operator-agents/**", OperatorOperationIds.AccessChange),
        new("POST", "/api/operator/preflight/{}/override", OperatorOperationIds.DeployBlockerOverride),
        new("POST", "/api/projects/{}/develop-check/lift-environment-stop", OperatorOperationIds.PostMergeStopLift),
    ];

    private static readonly Dictionary<string, OperatorOperation> ById =
        Operations.ToDictionary(operation => operation.Id, StringComparer.Ordinal);

    public static OperatorOperation? Find(string? id) => id is not null && ById.TryGetValue(TeamMemberDataNames.CurrentToken(id), out var operation) ? operation : null;

    /// <summary>The catalogue operation of a typed host operation, or <c>null</c> when it is not catalogued.</summary>
    public static OperatorOperation? ForTypedOperation(string typedOperationId)
        => TypedOperations.TryGetValue(typedOperationId, out var id) ? Find(id) : null;

    /// <summary>
    /// The rule that catalogues a write to a normalized route pattern such as
    /// <c>/api/tasks/{}/move</c>, or <c>null</c> when the write is not catalogued.
    /// </summary>
    public static RouteRule? ResolveWrite(string method, string normalizedPattern)
    {
        var segments = normalizedPattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Routes.FirstOrDefault(rule => MethodMatches(rule.Methods, method) && SegmentsMatch(rule.Segments, segments));
    }

    /// <summary>Every write rule matching the pattern; the inventory test requires at most one.</summary>
    public static IReadOnlyList<RouteRule> MatchingWrites(string method, string normalizedPattern)
    {
        var segments = normalizedPattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Routes.Where(rule => MethodMatches(rule.Methods, method) && SegmentsMatch(rule.Segments, segments)).ToList();
    }

    /// <summary>
    /// The operation a request has once its refinement read the facts.
    /// <c>null</c> means the request is not catalogued.
    /// </summary>
    public static OperatorOperation? Refine(RouteRule rule, OperatorRequestFacts facts)
    {
        var id = rule.Refinement switch
        {
            OperatorRouteRefinement.CardMove => facts.TargetLane is { } lane
                ? QueueLanes.Contains(lane) ? OperatorOperationIds.CardRequeue
                : facts.OperatorOverride && string.Equals(lane, TaskStates.Completed, StringComparison.OrdinalIgnoreCase)
                    ? OperatorOperationIds.CardAcceptOverride
                : !facts.OperatorOverride && !facts.ArchiveOverride
                  && string.Equals(lane, TaskStates.Completed, StringComparison.OrdinalIgnoreCase)
                    ? OperatorOperationIds.CardAccept
                : facts.ArchiveOverride && string.Equals(lane, TaskStates.Archive, StringComparison.OrdinalIgnoreCase)
                    ? OperatorOperationIds.CardArchiveOverride
                : !facts.OperatorOverride && string.Equals(lane, TaskStates.Archive, StringComparison.OrdinalIgnoreCase)
                    ? OperatorOperationIds.CardArchive
                : DeliveredLanes.Contains(lane) ? OperatorOperationIds.GateBypass
                : null
                : null,
            OperatorRouteRefinement.GateEvidence => facts.FullGateEvidence ? rule.OperationId : OperatorOperationIds.GateBypass,
            OperatorRouteRefinement.ReleaseDeployment => facts.EnvironmentKind switch
            {
                IamEnvironments.Stage or IamEnvironments.Production when !facts.FullGateEvidence => OperatorOperationIds.GateBypass,
                IamEnvironments.Stage => OperatorOperationIds.StageDeploy,
                IamEnvironments.Production => OperatorOperationIds.ProductionPromote,
                _ => null,
            },
            OperatorRouteRefinement.TeamMemberOperation => Find(facts.TeamMemberOperationId) is { } memberOperation
                && OperatorOperationIds.TeamMemberRoute.Contains(memberOperation.Id) ? memberOperation.Id : null,
            _ => rule.OperationId,
        };
        return Find(id);
    }

    /// <summary>Every operation a rule can resolve to, for the inventory test.</summary>
    public static IReadOnlyList<string> PossibleOperations(RouteRule rule) => rule.Refinement switch
    {
        OperatorRouteRefinement.CardMove => [OperatorOperationIds.CardRequeue, OperatorOperationIds.GateBypass,
            OperatorOperationIds.CardAcceptOverride, OperatorOperationIds.CardArchiveOverride, OperatorOperationIds.CardArchive,
            OperatorOperationIds.CardAccept],
        OperatorRouteRefinement.GateEvidence => [rule.OperationId, OperatorOperationIds.GateBypass],
        OperatorRouteRefinement.ReleaseDeployment =>
            [OperatorOperationIds.StageDeploy, OperatorOperationIds.ProductionPromote, OperatorOperationIds.GateBypass],
        OperatorRouteRefinement.TeamMemberOperation => OperatorOperationIds.TeamMemberRoute,
        _ => [rule.OperationId],
    };

    private static bool MethodMatches(string rule, string method) => rule switch
    {
        "W" => !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)),
        _ => string.Equals(rule, method, StringComparison.OrdinalIgnoreCase),
    };

    private static bool SegmentsMatch(string[] rule, string[] path)
    {
        for (var index = 0; index < rule.Length; index++)
        {
            if (rule[index] == "**") return true;
            if (index >= path.Length) return false;
            if (rule[index] == "*") continue;
            if (!string.Equals(rule[index], path[index], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return rule.Length == path.Length;
    }
}
