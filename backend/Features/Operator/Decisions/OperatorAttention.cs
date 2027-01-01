using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// One open fact of the decision stream as the attention list shows it
/// (AGT-3576). <see cref="Id"/> is the occurrence key, so a row keeps its
/// identity across reads until the fact clears.
/// </summary>
public sealed record OperatorAttentionItem(
    string Id,
    string Type,
    string? Project,
    string? CardKey,
    IReadOnlyList<string> Cards,
    string Reason,
    DateTime ObservedAt,
    IReadOnlyList<string> SuggestedOperations,
    IReadOnlyList<OperatorEvidenceLink> Evidence,
    string? Title = null,
    IReadOnlyList<OperatorOwnerOption>? OwnerOptions = null)
{
    public const string RunnerEnrollmentPending = "runner-enrollment.pending";
    public RunnerEnrollmentRequestView? EnrollmentRequest { get; init; }

    /// <summary>
    /// AGT-5405: <see cref="Reason"/> for a person who does not know the code. A finished
    /// card shows its own text and what is missing for the acceptance instead.
    /// </summary>
    public string PlainReason { get => field ?? Operator.PlainReason.Of(Reason); init; }

    public bool IsDecision => NeedsDecision(Type, OwnerOptions, RequiresPersonalApproval);

    internal static bool NeedsDecision(string type, IReadOnlyList<OperatorOwnerOption>? options, bool requiresApproval) =>
        type is RunnerEnrollmentPending or OperatorDecisionTypes.HumanReviewReady or OperatorDecisionTypes.EscalationOpened
        or OperatorDecisionTypes.DecisionCardOpened or OperatorDecisionTypes.ElevationRateEnded or OperatorDecisionTypes.AuditAlert
        or OperatorDecisionTypes.PushBlocked or OperatorDecisionTypes.ServerCheckoutDamaged or OperatorDecisionTypes.BatchRecordUnreadable or OperatorDecisionTypes.ReleasePending
        or OperatorDecisionTypes.ProviderSignInRequired or OperatorDecisionTypes.TeamRightsEnding or OperatorDecisionTypes.TeamStandstill or DecisionDeskPersonSteps.HostHandoffType || options is { Count: > 0 } || requiresApproval;
    internal bool RequiresPersonalApproval { get; init; }
    internal DecisionDue? Due { get; init; }
    public bool CanDismiss { get; init; }
    /// <summary>AGT-5018: a Human review occurrence of a concept card waiting for its concept review.</summary>
    public bool ConceptReview { get; init; }
    public string? DecisionId { get; init; }
    /// <summary>AGT-5229: the kind of step a held chain head needs; null for other types.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StepCategory { get; init; }
    /// <summary>AGT-5389: what a pending release holds back; null for other types.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingRelease? PendingRelease { get; init; }
    /// <summary>AGT-5490: a finished, integrated card that only this reader's override can accept; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OwnerAcceptance? OwnerAcceptance { get; init; }
    /// <summary>AGT-5391: which members of a team stand still, and why; null for other types.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.TeamMembers.TeamStandstill? TeamStandstill { get; init; }
}

/// <summary>
/// Answer of <c>GET /api/operator/attention</c>. <see cref="Count"/> is the
/// number of <see cref="Items"/>, with separate counts for decisions and notices.
/// </summary>
public sealed record OperatorAttentionResponse(IReadOnlyList<OperatorAttentionItem> Items, int Count)
{
    public int DecisionCount => Items.Count(item => item.IsDecision);
    public int NoticeCount => Count - DecisionCount;
}

/// <summary>
/// Pure projection from the facts the decision stream currently sees to the
/// current rows in the reader's scope. Card occurrences use the live board
/// and post-merge receipts share one row per project integration line.
/// </summary>
public static class OperatorAttention
{
    public static OperatorAttentionResponse Project(
        IEnumerable<OperatorDecisionFact> facts, OperatorDecisionReader reader,
        Func<string, bool>? activeProject = null, OperatorAttentionBoard? board = null,
        Func<string, bool>? readsWorkspace = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = facts
            .Where(fact => fact.Type != OperatorDecisionTypes.WatcherHeartbeat
                && fact.Type != OperatorDecisionTypes.DeployCompleted
                && (OperatorDecisionPolicy.Shows(fact.Type, fact.Project, reader)
                    || fact.TeamStandstill is { } team && readsWorkspace?.Invoke(team.WorkspaceId) == true)
                && (fact.Project is null || activeProject is null || activeProject(fact.Project))
                && seen.Add(fact.Key))
            .Where(fact => board?.IsOpen(fact) != false)
            // Receipts cover the single integration line recorded for each project.
            .OrderByDescending(fact => fact.OwnerOptions is { Count: > 0 })
            .ThenByDescending(fact => fact.ObservedAtUtc)
            .ThenBy(fact => fact.Key, StringComparer.Ordinal)
            .DistinctBy(fact => fact.Type is OperatorDecisionTypes.PostMergeRedIncident or OperatorDecisionTypes.PostMergeRunsMissing
                ? ("branch", fact.Project) : ("occurrence", fact.Key))
            .OrderBy(fact => fact.Type == OperatorDecisionTypes.EnvironmentIncidentOpen ? 0 : 1)
            .ThenBy(fact => fact.ObservedAtUtc)
            .ThenBy(fact => fact.Key, StringComparer.Ordinal)
            .Select(fact => new OperatorAttentionItem(fact.Key, fact.Type, fact.Project, fact.CardKey,
                fact.Cards ?? (fact.CardKey is { } card ? [card] : []), fact.Reason, fact.ObservedAtUtc,
                OperatorOperations.For(fact.Type), fact.Evidence, fact.Title, fact.OwnerOptions)
            {
                PlainReason = fact.PlainReason ?? Operator.PlainReason.Of(fact.Reason),
                RequiresPersonalApproval = fact.RequiresPersonalApproval,
                Due = fact.Due,
                ConceptReview = board?.IsConceptReview(fact) == true,
                StepCategory = fact.StepCategory,
                TeamStandstill = fact.TeamStandstill,
                PendingRelease = fact.PendingRelease is { } release ? release with
                {
                    WaitingCards = release.WaitingCards
                        .Where(card => reader.Unrestricted || reader.AllowsProject(card.Project)).ToArray(),
                } : null,
            })
            .ToArray();
        return new OperatorAttentionResponse(items, items.Length);
    }
}
