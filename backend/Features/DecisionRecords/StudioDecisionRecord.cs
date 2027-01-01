using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using System.Text.Json;

namespace AgentStudio.DecisionRecords;

public static class StudioDecisionStatuses
{
    public const string Open = "open";
    public const string Decided = "decided";
    public const string Overridden = "overridden";
}

public sealed record StudioDecisionOption(string Id, string Label, string? Description = null);
public sealed record StudioDecisionVersion(string Kind, string Id, string Version)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Number { get; init; }
}
public sealed record StudioDecisionDecider(string Kind, string Identity, string Verdict, DateTime AtUtc, bool Shadow = false)
{
    /// <summary>AGT-5592: the verdict of an answer in the decider's own words. The step has no choice; its reasons are the answer.</summary>
    internal const string OwnAnswer = "own-answer";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingLevel { get; init; }
    public IReadOnlyList<StudioDecisionSource>? ReadSources { get; init; }
    public IReadOnlyList<StudioDecisionCitation>? Citations { get; init; }
    /// <summary>The run whose version set this decider contributes to the decision record (AGT-4975).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RunId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<StudioDecisionInfluence>? SourceInfluence => ReadSources?.Select(source =>
        new StudioDecisionInfluence(source, Citations?.Any(citation =>
            citation.Ref == source.Ref && citation.Weight == DecisionCitationV1.Decisive) == true
            ? DecisionCitationV1.Decisive
            : Citations?.Any(citation => citation.Ref == source.Ref) == true ? DecisionCitationV1.Cited : "read"));

    internal StudioDecisionDecider WithSources(IReadOnlyList<StudioDecisionSource> sources,
        IEnumerable<DecisionCitationV1>? citations = null) => this with
    {
        ReadSources = sources,
        Citations = (citations ?? []).Select(citation => new StudioDecisionCitation(
            citation.Ref, citation.Weight, citation.Quote, !sources.Any(source => source.Ref == citation.Ref))).ToArray(),
    };

    internal StudioDecisionDecider WithRun(string? run) => run is null ? this : this with { RunId = run };

    internal static string ActorKind(string? actor) => actor switch
    {
        { } id when id.StartsWith("human:", StringComparison.Ordinal) => "owner",
        _ => "operator",
    };
}

public sealed record StudioDossierDecisionPlace(string Path, string EntryId, string Kind);

public sealed record StudioDecisionPlaces
{
    public IReadOnlyList<string> GoalKeys { get; init; } = [];
    public IReadOnlyList<string> CardKeys { get; init; } = [];
    public IReadOnlyList<string> DossierPaths { get; init; } = [];
    public IReadOnlyList<StudioDossierDecisionPlace> DossierEntries { get; init; } = [];
    public IReadOnlyList<string> DocumentPaths { get; init; } = [];
    public IReadOnlyList<string> MagazineSlugs { get; init; } = [];
    public IReadOnlyList<string> TeamMemberIds { get; init; } = [];
}

public sealed record StudioDecisionStep(string Kind, DateTime AtUtc, string Status, string? Choice,
    string? Reasons, IReadOnlyList<StudioDecisionDecider> Deciders, string? Sensitivity = null,
    string? OverrideReference = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Override { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioDecisionReceiptEvidence? OrchestratorEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioBriefHoldEvidence? BriefHold { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SensitivityReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RequiredChange { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesignDecisionGrounds? DesignGrounds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.Deploy.ProdPromotionRequest? ProdPromotion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.Deploy.BetaReleaseGrounds? BetaRelease { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioAcceptanceGrounds? AcceptanceGrounds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RuleId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioTeamChange? TeamChange { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioTeamHireApproval? TeamHireApproval { get; init; }
    /// <summary>A People partner proposal from the monthly review, open for the Owner or the team top (AGT-4984).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioMemberProposal? MemberProposal { get; init; }
    /// <summary>The changed object, its versions, actor and short diff of a <c>change</c> or <c>team-change</c> step (AGT-4976).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChange? Change { get; init; }
    /// <summary>The preview shown before a watched change was saved (owner decision E55, AGT-4977).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChangePreview? ConsequencesShown { get; init; }

    /// <summary>One step of a team decision flow: right, team version, role and comparison (AGT-4982).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioTeamDecisionStep? TeamDecision { get; init; }

    /// <summary>The Organisation department's expected effect of a change (AGT-4980).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioExpectedEffect? ExpectedEffect { get; init; }
    /// <summary>The Organisation department's verdict after the change's window closed (AGT-4980).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChangeVerdict? Verdict { get; init; }
    /// <summary>The change a revert proposal would undo, its addressee and action (owner decision E59).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioRevertProposal? RevertProposal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChatProposal? ChatProposal { get; init; }

    /// <summary>The readings, window states, allowed, chosen and refused moves of a quota distribution round (AGT-5246).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.Cli.DistributionRound? DistributionRound { get; init; }

    /// <summary>A fit table change the fit outcomes support, open for the Owner (AGT-5249, QD-D5 option B).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.OrchestrationDecisions.FitOutcomeProposal? FitProposal { get; init; }

    // The department's expectation and verdict describe a change; they never change its status (AGT-4980).
    internal bool IsAdvisory => Kind is "brief-check-shadow" or "brief-check-shadow-unavailable"
        or StudioChangeWatch.ExpectedEffectKind or StudioChangeWatch.VerdictKind
        || TeamDecision is { Shadow: true };
}

/// <summary>
/// A step written by the team decision coordinator. <c>Flow</c> is the target revision the
/// flow decides; <c>Plan</c> appears only on the start step and pins the team version (E33).
/// </summary>
public sealed record StudioTeamDecisionStep(string Flow, string Role, string DecisionKind, string Right,
    string? TeamVersion, string Target, string TargetRevision, bool Shadow)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioTeamDecisionPlan? Plan { get; init; }
    /// <summary><c>agree</c> or <c>split</c> on a comparison step.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Comparison { get; init; }
    /// <summary>The role of a check that ended with a model or transport error.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnavailableRole { get; init; }
    /// <summary>Why a retried decision still lacks this member's verdict (AGT-5471).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioMissingVerdict? Missing { get; init; }
    /// <summary>The member a check, proposal or dispute step was asked of.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MemberId { get; init; }
}

/// <summary>
/// A verdict that could not be given yet. <c>SinceUtc</c> is the first pass with this reason;
/// <c>FailedAttempts</c> leaves out refusals for capacity or quota.
/// </summary>
public sealed record StudioMissingVerdict(string Reason, DateTime SinceUtc, int FailedAttempts);

/// <summary>The rights and relations a team decision uses until it ends, read once from the team file.</summary>
public sealed record StudioTeamDecisionPlan(string MemberId, string Right, string? SecondOpinionGiver,
    string? DisputeDecider, string? ReportsTo, IReadOnlyList<string> EscalationPath, IReadOnlyList<string> Outcomes,
    string? WorkspaceTeamVersion = null, string? Note = null,
    bool RequireAgreement = false, bool AwaitApplication = false);

public sealed record StudioChatProposal(string ContextKey, string ProposalId, string Kind, JsonElement Args,
    string Mode, string? LeadHandle);

public sealed record StudioTeamChange(string WorkspaceId, string? ProjectId, string Action,
    JsonElement? Before, JsonElement? After, decimal WeeklyCostChangeUsd, string? MemberId = null,
    string? BeforeVersion = null, string? AfterVersion = null, int? MemberHistoryCount = null,
    string? PreviousTemplateOrigin = null);

public sealed record StudioTeamHireApproval(string WorkspaceId, string? ProjectId, string ShortlistId, string CandidateId,
    string Candidate, decimal EstimatedWeeklyUsd, decimal CurrentWeeklyUsd, decimal? WeeklyBudgetUsd,
    IReadOnlyList<string> Rights, string RequestedBy);

/// <summary>
/// One proposal of a People partner monthly review (AGT-4984, owner decisions X8 and E59): the
/// member, its team, who decides (<c>owner</c> or the team top's instance id) and the change an
/// acceptance saves. <see cref="Kind"/> is <c>model</c>, <c>cadence</c>, <c>trim-sources</c> or <c>retire</c>.
/// </summary>
public sealed record StudioMemberProposal(string WorkspaceId, string? ProjectId, string MemberId, string Kind,
    string Month, string AddressedTo, string Summary)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelCategory { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SessionsPerWeek { get; init; }
    /// <summary>The source kinds a trim proposal stops reading.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExcludedSources { get; init; }
    /// <summary>The largest sources of the last session (profile value P6) a trim proposal names.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StudioDecisionSource>? LargestSources { get; init; }
}

public sealed record DesignDecisionGrounds(
    string DecisionKind, string ResultSha, bool Shadow, string? Verdict,
    IReadOnlyList<DesignReviewReferences.SoftRule> Rules, IReadOnlyList<string> Screenshots,
    IReadOnlyList<DesignReviewReferences.ReferenceImage> References, string? Diff);

public sealed record StudioAcceptanceGrounds(string Revision, DateTime EnteredLaneAt, bool Shadow,
    string TaskId, string WatchPath, string HoldReason, StudioTeamDecisionPlan Plan, string TeamVersion, string EvidenceJson);

public sealed record StudioBriefHoldEvidence(string Revision, IReadOnlyList<string> FindingKeys);

public sealed record StudioDecisionReceiptEvidence(string GroundsDigest, IReadOnlyList<GroundsFactV1> Facts,
    DecisionModelCallV1 Call, IReadOnlyList<DecisionLateCallV1> OtherBilledCalls);

internal sealed record StudioDecisionWrite(string Source, string? Project, string Question,
    IReadOnlyList<StudioDecisionOption> Options, StudioDecisionPlaces Places, StudioDecisionStep Step,
    string? Operation = null, bool ExistingOnly = false);

public sealed record StudioDecisionRecord(string Id, string? Project, string Question,
    IReadOnlyList<StudioDecisionOption> Options, StudioDecisionPlaces Places,
    IReadOnlyList<StudioDecisionVersion> Versions, IReadOnlyList<StudioDecisionStep> Timeline)
{
    public IEnumerable<StudioDecisionInfluence> SourceInfluence => Deciders
        .SelectMany(decider => decider.SourceInfluence ?? [])
        .GroupBy(entry => entry.Source)
        .Select(group => group.OrderByDescending(entry => entry.Influence switch
        {
            DecisionCitationV1.Decisive => 2,
            DecisionCitationV1.Cited => 1,
            _ => 0,
        }).First());

    internal bool EscalatedToOwner() =>
        (Timeline[0].DesignGrounds is { Shadow: false } || Timeline[0].ProdPromotion is not null
            || Timeline[0].BetaRelease is not null)
        && Timeline[^1] is { TeamDecision.Role: TeamDecisionCoordinator.Outcome, Choice: null };

    internal StudioDecisionStep EffectiveStep
    {
        get
        {
            var last = Timeline.Last(step => !step.IsAdvisory);
            // One member's verdict is not the result while the other member's is missing.
            return last is { Status: StudioDecisionStatuses.Open, Choice: not null, TeamDecision: { } given }
                ? Timeline.LastOrDefault(step => step.TeamDecision is { Missing: not null } missing && missing.Flow == given.Flow
                    && !Timeline.Any(other => other.TeamDecision?.Flow == missing.Flow
                        && other.TeamDecision.Role == missing.UnavailableRole)) ?? last
                : last;
        }
    }

    public string Status => EffectiveStep.Status;
    public string? Choice => EffectiveStep.Choice;
    public string? Reasons => EffectiveStep.Reasons;
    public string? Sensitivity => Timeline.LastOrDefault(step => step.Sensitivity is not null)?.Sensitivity;
    public string? OverrideReference => EffectiveStep.OverrideReference;
    public IEnumerable<StudioDecisionDecider> Deciders => Timeline.SelectMany(step => step.Deciders);
}
