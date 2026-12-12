using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.DecisionRecords;

public static class StudioDecisionStatuses
{
    public const string Open = "open";
    public const string Decided = "decided";
    public const string Overridden = "overridden";
}

public sealed record StudioDecisionOption(string Id, string Label, string? Description = null);
public sealed record StudioDecisionVersion(string Kind, string Id, string Version);
public sealed record StudioDecisionDecider(string Kind, string Identity, string Verdict, DateTime AtUtc, bool Shadow = false)
{
    internal static string ActorKind(string? actor) => actor switch
    {
        { } id when id.StartsWith("human:", StringComparison.Ordinal) => "owner",
        _ => "operator",
    };
}

public sealed record StudioDossierDecisionPlace(string Path, string EntryId, string Kind);

public sealed record StudioDecisionPlaces
{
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
    public StudioDecisionReceiptEvidence? OrchestratorEvidence { get; init; }
}

public sealed record StudioDecisionReceiptEvidence(string GroundsDigest, IReadOnlyList<GroundsFactV1> Facts,
    DecisionModelCallV1 Call, IReadOnlyList<DecisionLateCallV1> OtherBilledCalls);

internal sealed record StudioDecisionWrite(string Source, string? Project, string Question,
    IReadOnlyList<StudioDecisionOption> Options, StudioDecisionPlaces Places, StudioDecisionStep Step,
    string? Operation = null, bool ExistingOnly = false);

public sealed record StudioDecisionRecord(string Id, string? Project, string Question,
    IReadOnlyList<StudioDecisionOption> Options, StudioDecisionPlaces Places,
    IReadOnlyList<StudioDecisionVersion> Versions, IReadOnlyList<StudioDecisionStep> Timeline)
{
    public string Status => Timeline[^1].Status;
    public string? Choice => Timeline[^1].Choice;
    public string? Reasons => Timeline[^1].Reasons;
    public string? Sensitivity => Timeline.LastOrDefault(step => step.Sensitivity is not null)?.Sensitivity;
    public string? OverrideReference => Timeline[^1].OverrideReference;
    public IEnumerable<StudioDecisionDecider> Deciders => Timeline.SelectMany(step => step.Deciders);
}
