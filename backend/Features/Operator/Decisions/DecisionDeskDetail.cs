using System.Text.Json.Serialization;
using AgentStudio.Pipeline;
using AgentStudio.Review;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed record DecisionDeskQuery(
    string OccurrenceId, string SubjectKind, string SubjectKey, string? Project, string? Revision = null,
    string? DecisionId = null, bool AllEntries = false, string? View = null)
{
    internal const string BriefView = "brief";
    internal bool IsBrief => View == BriefView;
}

internal sealed record DeskEvidence<T>(string State, T? Value = default, string? Explanation = null)
{
    public static DeskEvidence<T> Known(T value) => new("known", value);
    public static DeskEvidence<T> Unavailable(string? explanation = null) => new("unavailable", default, explanation);
    public static DeskEvidence<T> Inapplicable() => new("inapplicable");
}

internal sealed record DeskBriefLine(string? Sentence, OperatorEvidenceLink? Source);
internal sealed record DeskBrief(string State, DeskBriefLine Goal, DeskBriefLine ExpectedOutput, DeskBriefLine Acceptance);
internal sealed record DeskBriefEvidence(
    string? CurrentVersion, string? DeliveryVersion, string? ReviewVersion, DeskBrief Original, DeskBrief? Current,
    OperatorEvidenceLink? Difference);
internal sealed record DeskOption(string Id, string Label, string? Consequences = null,
    string? Effort = null, string? Risk = null);
internal sealed record DeskDecisionPoint(string Id, string OccurrenceId, string? Question);
internal sealed record DeskRecommendation(string OptionId, DeskEvidence<string> Reason, OperatorEvidenceLink Provenance);
internal sealed record DeskChoice(IReadOnlyList<string> OptionIds, DeskEvidence<string> Reason, string? Actor, DateTimeOffset? At)
{
    public string? Effect { get; init; }
    public string? EffectReason { get; init; }
    public IReadOnlyList<DeskWait>? AffectedCards { get; init; }
    /// <summary>AGT-5592: <see cref="Reason"/> is the answer in the person's own words; no option was chosen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnAnswer { get; init; }
}
internal sealed record DeskAction(string Id, OperatorEvidenceLink Owner, bool RequiresReason = false);
internal sealed record DeskWait(string Key, OperatorEvidenceLink? Link)
{
    /// <summary>AGT-5592: the title of the card, for a page that shows no keys.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }
    /// <summary>The card is finished or archived, so it waits for nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Finished { get; init; }
}
internal sealed record DeskFollowUp(string FindingId, string Title, string Key, OperatorEvidenceLink? Link);
internal sealed record DeskResult(string Path, long SizeBytes, OperatorEvidenceLink Link);
/// <summary>The commit carries at most the answer's shared share of file names; <c>FileCount</c> counts them all.</summary>
internal sealed record DeskCommit(TaskCommitInfo Commit, OperatorEvidenceLink Files, int FileCount, string? Author);
/// <summary>Full sizes of the lists that <see cref="DecisionDeskLimits"/> can shorten.</summary>
internal sealed record DeskListTotals(int Results, int Commits, int PublicationCommits, int IntegrationCommits,
    int GateNeutralCommits, int ReviewAttempts, int Timeline, int FollowUps, int GapFindings, int GapTargets, int Evidence);
/// <summary>Full sizes of the lists outside the delivery that the brief view can shorten.</summary>
internal sealed record DeskBriefTotals(int WhatWaits, int Evidence, int DecisionPoints);
internal sealed record DeskStop(string Code, string Reason, string? Aspect,
    string? RunAttemptId, string? ReviewAttemptId, DateTime? ReviewedAtUtc, OperatorEvidenceLink? Report,
    string? MissingReport, string? UncoveredPublication)
{
    /// <summary>AGT-5405: <see cref="Reason"/> for a person who does not know the code.</summary>
    public string PlainReason { get => field ?? Operator.PlainReason.Of(Reason); init; }
}
internal sealed record DeskDelivery(
    string Lane, string? Mode, string CardRevision, DeskBriefEvidence Brief,
    DeskEvidence<ReviewSubjectRecord> ReviewSubject,
    DeskEvidence<IReadOnlyList<DeskResult>> Results,
    DeskEvidence<IReadOnlyList<DeskCommit>> Commits,
    DeskEvidence<TaskDeliveryClaimAnswer> Publication,
    DeskEvidence<TaskIntegrationStatus> Integration,
    DeskEvidence<TaskIntegrationVerification> CoveringProof,
    DeskEvidence<ReviewAttempt> CurrentReview, ReviewProjectionView Review,
    CompletionContentFacts? Content, AcceptanceReadinessItem? Readiness, DeskStop? Stop,
    ParkedBlockerStatus? Park, DeskEvidence<IReadOnlyList<TimelineEvent>> Timeline,
    DeskEvidence<IReadOnlyList<DeskFollowUp>> FollowUps)
{
    public DeskGapTransfer? GapTransfer { get; init; }
    public required DeskListTotals Totals { get; init; }
}

internal sealed record DecisionDeskDetail(
    string OccurrenceId, string SubjectKind, string SubjectKey, string? Project, string Revision,
    string Title, OperatorEvidenceLink Owner, string? Question, DeskEvidence<string> Requester, string WhyNow,
    DateTime? ObservedAt, DeskEvidence<IReadOnlyList<DeskWait>> WhatWaits, DeskEvidence<string> NoAnswerOutcome,
    DeskEvidence<DateTimeOffset?> NoAnswerAt, IReadOnlyList<DeskOption> Options, DeskEvidence<DeskRecommendation> Recommendation,
    IReadOnlyList<DeskAction> PermittedActions, DeskEvidence<string> SafeChoice, IReadOnlyList<OperatorEvidenceLink> Evidence,
    DeskEvidence<DeskChoice> RecordedChoice)
{
    /// <summary>AGT-5405: <see cref="WhyNow"/> for a person who does not know the code; the same text as in the attention list.</summary>
    public string PlainReason { get => field ?? Operator.PlainReason.Of(WhyNow); init; }
    public string? DecisionId { get; init; }
    public string? DecisionKind { get; init; }
    public string? RequiredDecider { get; init; }
    /// <summary>AGT-5592: the answer route takes a text in the person's own words instead of an option.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptsOwnAnswer { get; init; }
    public string? CardRevision { get; init; }
    public string? DossierRevision { get; init; }
    public string? DossierFingerprint { get; init; }
    public IReadOnlyList<WorkbenchDecisionResponse>? DossierResponses { get; init; }
    public string? DueState { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public IReadOnlyList<DeskDecisionPoint>? DecisionPoints { get; init; }
    public DeskDelivery? Delivery { get; init; }
    public DeskPersonStep? PersonStep { get; init; }
    /// <summary>The brief view only: <see cref="PlainReason"/>, or the text of the card for a decision card.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeskBriefTotals? Totals { get; init; }
}
