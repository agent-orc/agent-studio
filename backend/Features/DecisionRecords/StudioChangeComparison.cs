namespace AgentStudio.DecisionRecords;

/// <summary>Where a comparison run of a prompt or skill change stands (owner decision E57, AGT-4979).</summary>
public static class StudioComparisonStates
{
    public const string Running = "running";
    public const string Completed = "completed";
    /// <summary>Every case ended without a verdict, for example because the model was unavailable.</summary>
    public const string Failed = "failed";
    /// <summary>The Studio stopped while the run was going; the cases scored so far stay.</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>The summary over the scored cases: the new version better, worse or the same.</summary>
public static class StudioComparisonSummaries
{
    public const string NewBetter = "new-better";
    public const string NewWorse = "new-worse";
    public const string Same = "same";
}

/// <summary>A judge's verdict on one version of one case.</summary>
public static class StudioComparisonVerdicts
{
    public const string Better = "better";
    public const string Worse = "worse";
    public const string Same = "same";
}

/// <summary>The kinds of runs whose inputs the Studio stores.</summary>
public static class StudioComparisonCaseKinds
{
    /// <summary>A team member run: its assembled instructions and its stored grounds.</summary>
    public const string TeamMember = "team-member";
    /// <summary>An engine decision call: the prompt its job sent, checked against the receipt's grounds digest.</summary>
    public const string Engine = "engine";
    public const string Coding = "coding";
}

/// <summary>One sampled run, before the comparison starts, with the estimate of its three calls.</summary>
public sealed record StudioComparisonCandidate(string Run, string Kind, DateTime AtUtc, string? Cli, string Model,
    string? ThinkingLevel, decimal EstimatedUsd, bool Priced, bool Replayable = true);

/// <summary>
/// What a comparison of one change would run (Do steps 1 and 2): the sampled cases with the model and
/// level each ran on, and the cost estimate the Owner sees before starting. <c>Available</c> is false,
/// with the reason, when no comparison is possible.
/// </summary>
public sealed record StudioChangeComparisonPlan(string DecisionId, string ObjectKind, string ObjectId,
    string? BeforeVersion, string? AfterVersion, bool Available, string? Reason, int Limit, int MaxLimit,
    IReadOnlyList<StudioComparisonCandidate> Cases, decimal EstimatedUsd, bool Priced);

/// <summary>
/// One version's result on one case: the judge's score (1 to 5), its verdict against the other version
/// and the judge's note on this result.
/// </summary>
public sealed record StudioComparisonSide(int? Score, string? Verdict, string? Note, decimal CostUsd);

/// <summary>
/// One replayed case: the old and the new version ran in Shadow on the same input and a judge scored
/// both without knowing which version made which result. <c>Scoring</c> names how it was scored.
/// </summary>
public sealed record StudioComparisonCase(string Run, string Kind, DateTime AtUtc, string Model, string? ThinkingLevel,
    string Scoring, StudioComparisonSide Old, StudioComparisonSide New, decimal CostUsd, string? Error = null,
    IReadOnlyDictionary<string, string>? Criteria = null, string? JudgeModel = null);

/// <summary>
/// AGT-4979: a comparison run of the old and the new version of a prompt or skill, kept on its change
/// record. It is optional per change and started only by the Owner after seeing the estimate (E57).
/// </summary>
public sealed record StudioChangeComparison(string DecisionId, string ObjectKind, string ObjectId,
    string BeforeVersion, string AfterVersion, string State, string? Summary, int Limit, string StartedBy,
    DateTime StartedAtUtc, DateTime? FinishedAtUtc, decimal EstimatedUsd, decimal ActualUsd,
    IReadOnlyList<StudioComparisonCase> Cases)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Running => State == StudioComparisonStates.Running;

    public SkillComparisonReport? Report => ObjectKind == StudioVersionKinds.Skill
        && (Limit == SkillComparisonReport.Required || Cases.Any(item => item.Kind == StudioComparisonCaseKinds.Coding))
        ? SkillComparisonReport.From(this) : null;
}
