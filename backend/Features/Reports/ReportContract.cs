using System.Text.Json.Serialization;

namespace AgentStudio.Reports;

public enum ReportKind
{
    Analysis,
    Drift
}

/// <summary>Common metadata for the two report schemas.</summary>
public abstract record Report(
    ReportKind Kind,
    string ReportId,
    DateTime CreatedAt,
    ReportProducer? Producer,
    ReportTrigger Trigger,
    string Summary,
    ReportParseStatus ParseStatus,
    string? ParseError,
    IReadOnlyList<string>? Tags,
    string? MarkdownPath,
    int SchemaVersion)
{
    // The storage directory and route already identify the kind.
    [JsonIgnore]
    public ReportKind Kind { get; } = Kind;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportProducerKind
{
    Manual,
    Scheduled,
    MetaCycle,
    SupportingAgent,
    ExternalMonitor
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportTrigger
{
    Manual,
    Scheduled,
    MetaCycle,
    SupportingAgent,
    ExternalMonitor
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportSeverity
{
    Info,
    Warn,
    High,
    Critical
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportParseStatus
{
    /// <summary>Markdown sibling exists and the JSON sidecar parses cleanly.</summary>
    Structured,
    Unstructured,
    MalformedJson
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportFollowUpPriority
{
    Low,
    Normal,
    High,
    Critical
}

public sealed record ReportProducer(
    ReportProducerKind Kind,
    string? ParticipantId = null,
    string? Agent = null);

public abstract record ReportFollowUpSuggestion(
    string Title,
    string Summary,
    ReportFollowUpPriority Priority,
    string? TargetState,
    string? CreatedJobId);
