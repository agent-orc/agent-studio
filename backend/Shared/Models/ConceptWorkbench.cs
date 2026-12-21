namespace AgentStudio.Shared;

/// <summary>
/// Presentation patterns supported by article-style documents. Descriptor
/// readers deliberately fail open to <see cref="Concept"/> so older files and
/// future values remain readable while the two current variants stay explicit.
/// </summary>
public static class ArticlePatterns
{
    public const string Ui = "ui";
    public const string Concept = "concept";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), Ui, StringComparison.OrdinalIgnoreCase)
            ? Ui
            : Concept;
}

/// <summary>One implementation card proposed by a concept Workbench.</summary>
public sealed record ConceptImplementationTask
{
    /// <summary>Slice id, unique within the descriptor. Required when another slice depends on it.</summary>
    public string? Id { get; init; }
    public string Title { get; init; } = "";
    /// <summary>
    /// Ids of earlier slices in the same descriptor that must be delivered
    /// first. Promotion turns each into a plain <c>dependsOn</c> edge between
    /// the implementation cards; the concept card stays a related link.
    /// </summary>
    public List<string> DependsOn { get; init; } = [];
    /// <summary>Stable keys of existing producer cards required for this slice.</summary>
    public List<string> ExternalDependsOn { get; init; } = [];
    public string? Summary { get; init; }
    public string PromptMarkdown { get; init; } = "";
    /// <summary>Optional source section and decision identifiers shown on the card.</summary>
    public string? Section { get; init; }
    public string? DecisionId { get; init; }
    public string[] Environments { get; init; } = [];
    /// <summary>
    /// Optional explicit one-slice boundary. Promotion normalizes every Dossier
    /// item to a bounded acceptance scope; older descriptors without this field
    /// use the item title and prompt as their one-card boundary.
    /// </summary>
    public TaskAcceptanceScope? AcceptanceScope { get; init; }

    /// <summary>
    /// AGT-5236: the finding <see cref="ConceptImplementationTaskReader"/> records
    /// when the stored <c>acceptanceScope</c> had an unsupported shape. The
    /// scope then reads as null, and promotion refuses the entry. Never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AcceptanceScopeFinding { get; init; }

    /// <summary>
    /// Optional single fork the Dossier surfaced. When present, promotion
    /// creates a decision card (kind <c>decision</c> with this options payload)
    /// instead of a coding card; the chosen option's requirements become the
    /// implementation cards once it is decided.
    /// </summary>
    public DecisionContent? Decision { get; init; }
}

/// <summary>
/// The machine-readable descriptor beside a concept Workbench's
/// <c>index.html</c>. It extends the existing Workbench descriptor additively:
/// older Workbenches without <see cref="ImplementationTasks"/> remain readable.
/// </summary>
public sealed record ConceptWorkbenchDescriptor
{
    public int SchemaVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Entrypoint { get; init; } = "index.html";
    public string Status { get; init; } = "decision-pending";
    public string Phase { get; init; } = "shaping";
    public string Pattern { get; init; } = ArticlePatterns.Concept;
    public DateTime UpdatedAt { get; init; } = DateTime.UtcNow;
    /// <summary>
    /// AGT-2803: area and facet tag ids from the project's tag vocabulary.
    /// Part of the descriptor schema, so a scaffolded Dossier already carries
    /// the field and the catalogue projection can surface it.
    /// </summary>
    public List<string> Tags { get; init; } = [];
    public string? TaggingStatus { get; init; }
    public List<string> SourceTaskKeys { get; init; } = [];
    public List<ConceptImplementationTask> ImplementationTasks { get; init; } = [];
}

/// <summary>Durable source-document reference returned by concept promotion.</summary>
public sealed record ConceptSourceDocument
{
    public string RepoRelativePath { get; init; } = "";
    public string Title { get; init; } = "";
    public List<ConceptDecisionAssumption> Decisions { get; init; } = [];
}

public sealed record ConceptDecisionAssumption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string OptionId { get; init; } = "";
    public string OptionLabel { get; init; } = "";
    public bool OperatorSelected { get; init; }
    public bool IsWorkingAssumption { get; init; }
}

public sealed record PromoteConceptResponse
{
    public ConceptSourceDocument Source { get; init; } = new();
    public List<ConceptImplementationTask> Items { get; init; } = [];
    public string Mode { get; init; } = TaskModes.Coding;
    public string TargetState { get; init; } = TaskStates.Preparation;
    public string WatchPath { get; init; } = "";
    public string ProjectName { get; init; } = "";
    /// <summary>Route used for every new implementation card in this plan.</summary>
    public ConceptPromotionRoute? Route { get; init; }
    /// <summary>
    /// Slices that already have a card from an earlier promotion, read from the
    /// source card's spawn ledger. A repeated request returns these cards
    /// instead of creating second ones.
    /// </summary>
    public List<PromotedConceptTask> Promoted { get; init; } = [];
    public ConceptPromotionRecovery? Recovery { get; init; }
}

public sealed record ConceptPromotionRoute
{
    public string CliType { get; init; } = "claude";
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
}

/// <summary>
/// Why no implementation cards can be promoted (AGT-3875). Each code names one
/// missing piece so the refusal and the Dossier control can offer its next step.
/// </summary>
public static class ConceptPromotionRefusals
{
    /// <summary>The Dossier names no concept card, or the card is not a concept card.</summary>
    public const string NoConceptCard = "no-concept-card";
    /// <summary>The concept card never delivered a Dossier, so no concept review ran.</summary>
    public const string NoReview = "no-review";
    /// <summary>The delivered Dossier fails the concept review contract.</summary>
    public const string ReviewFailed = "review-failed";
    /// <summary>The reviewed Dossier proposes no validated implementation cards.</summary>
    public const string NoProposals = "no-proposals";
    /// <summary>The concept card delivered a different Dossier than the one in view.</summary>
    public const string OtherDossier = "other-dossier";
    public const string RepositoryUnavailable = "repository-unavailable";
}

/// <summary>A promotion plan, or the reason it could not be built.</summary>
public sealed record ConceptPromotionPlanRead(
    PromoteConceptResponse? Plan,
    string? RefusalCode,
    string? Refusal,
    string? RepoRelativeDirectory = null)
{
    public static ConceptPromotionPlanRead Refused(string code, string message, string? directory = null) =>
        new(null, code, message, directory);
}

/// <summary>Durable promotion progress returned after failures and on later plan reads.</summary>
public sealed record ConceptPromotionRecovery
{
    public string Phase { get; init; } = "creating-cards";
    public List<string> Reasons { get; init; } = [];
    public List<PromotedConceptTask> Created { get; init; } = [];
    public string NextAction { get; init; } = "Retry promotion. Existing cards will be reused.";
}

public sealed record PromoteConceptRequest
{
    /// <summary>
    /// Zero-based descriptor items to create. Null or empty creates every
    /// proposed implementation item.
    /// </summary>
    public List<int>? ItemIndexes { get; init; }
}

public sealed record PromotedConceptTask
{
    public string JobId { get; init; } = "";
    public string? TaskKey { get; init; }
    public string Title { get; init; } = "";
    /// <summary>Zero-based <see cref="PromoteConceptResponse.Items"/> index; null for a non-slice spawn.</summary>
    public int? ItemIndex { get; init; }
    /// <summary>Lane of the card when the response was built; null when the card was not found.</summary>
    public string? State { get; init; }
}

public sealed record PromoteConceptTasksResponse
{
    public ConceptSourceDocument Source { get; init; } = new();
    public List<PromotedConceptTask> Created { get; init; } = [];
}
