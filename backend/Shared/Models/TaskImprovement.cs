using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

/// <summary>
/// AGT-5422: the loss a card should reduce and the target in minutes per
/// finished card. Persisted as <c>task.json.improvement</c>. The start values
/// come from the newest stored loss list when the field is saved.
/// </summary>
public sealed record TaskImprovement
{
    public const string FieldName = "improvement";

    [JsonPropertyName("lossKey")]
    public string LossKey { get; init; } = "";
    [JsonPropertyName("targetMinutesPerCard")]
    public double TargetMinutesPerCard { get; init; }
    /// <summary>Null when the project had no value for the loss at that time.</summary>
    [JsonPropertyName("startMinutesPerCard")]
    public double? StartMinutesPerCard { get; init; }
    [JsonPropertyName("startDay")]
    public DateOnly? StartDay { get; init; }
    /// <summary>The closed check; null until then. It is written once and never computed again.</summary>
    [JsonPropertyName("effect")]
    public TaskImprovementEffect? Effect { get; init; }
    /// <summary>AGT-5598: what the team decided after the check closed; null until then.</summary>
    [JsonPropertyName("lesson")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskImprovementLesson? Lesson { get; init; }
}

/// <summary>The decision about a measured improvement and its reason.</summary>
public sealed record TaskImprovementLesson
{
    /// <summary>A value of <c>ImprovementLessonDecisions</c>.</summary>
    [JsonPropertyName("decision")]
    public string Decision { get; init; } = "";
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = "";
    /// <summary>The standard in one sentence; set for the decision <c>standard</c> only.</summary>
    [JsonPropertyName("standardText")]
    public string? StandardText { get; init; }
    /// <summary>A file relative to the repository of the project.</summary>
    [JsonPropertyName("documentPath")]
    public string? DocumentPath { get; init; }
    [JsonPropertyName("followUpCard")]
    public string? FollowUpCard { get; init; }
    [JsonPropertyName("author")]
    public string Author { get; init; } = "";
    [JsonPropertyName("atUtc")]
    public DateTime AtUtc { get; init; }
}

/// <summary>What the same loss measured before and after the deploy of the card.</summary>
public sealed record TaskImprovementEffect
{
    [JsonPropertyName("liveSince")]
    public DateTime LiveSince { get; init; }
    [JsonPropertyName("beforeMinutesPerCard")]
    public double? BeforeMinutesPerCard { get; init; }
    [JsonPropertyName("afterMinutesPerCard")]
    public double? AfterMinutesPerCard { get; init; }
    /// <summary>A value of <c>StudioChangeOutcomes</c>.</summary>
    [JsonPropertyName("outcome")]
    public string Outcome { get; init; } = "";
    [JsonPropertyName("targetReached")]
    public bool TargetReached { get; init; }
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = "";
}

/// <summary>Body of <c>PUT /api/tasks/{id}/improvement</c> and the field <c>improvement</c> of a create request.</summary>
public sealed record SetImprovementRequest(string? LossKey = null, double? TargetMinutesPerCard = null);

/// <summary>Body of <c>PUT /api/tasks/{id}/improvement/lesson</c>.</summary>
public sealed record SetImprovementLessonRequest(string? Decision = null, string? Reason = null, string? StandardText = null,
    string? DocumentPath = null, string? FollowUpCard = null);
