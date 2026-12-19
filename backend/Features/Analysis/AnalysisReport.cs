using System.Text.Json.Serialization;
using AgentStudio.Reports;

namespace AgentStudio.Analysis;

/// <summary>
/// Scope kind for one analysis report. Mirrors the schema's
/// <c>scope.kind</c> enum.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnalysisReportScopeKind
{
    Workspace,
    Project,
    Task,
    Run,
    TimeWindow
}

/// <summary>
/// Reference kinds that an analysis report can point at. The report cites
/// these by stable id; it does not copy the underlying bytes.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnalysisReportReferenceKind
{
    Job,
    Run,
    Commit,
    Screenshot,
    BusMessage,
    RuntimeEvent,
    PreviousReport,
    LogSlice,
    Doc
}

/// <summary>
/// Optional grouping label for a follow-up suggestion so the UI can colour or
/// filter candidates. Mirrors the schema's <c>relatedTopic</c> enum.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnalysisReportFollowUpRelatedTopic
{
    QueueHealth,
    DocsDrift,
    RoadmapAlignment,
    StaleJobs,
    Security,
    Architecture,
    Qa,
    TokenSpend,
    RuntimeObservability,
    UxUi,
    Other
}


/// <summary>
/// Wall-clock window for <see cref="AnalysisReportScopeKind.TimeWindow"/>
/// reports.
/// </summary>
public sealed record AnalysisReportTimeWindow(
    DateTime From,
    DateTime To);

/// <summary>
/// Scope record for one analysis report. The kind decides which optional
/// pointers are populated; the <see cref="ReportValidator"/> enforces
/// the scope-specific required fields.
/// </summary>
public sealed record AnalysisReportScope(
    AnalysisReportScopeKind Kind,
    string? Project = null,
    string? JobId = null,
    int? RunIndex = null,
    AnalysisReportTimeWindow? TimeWindow = null);

/// <summary>
/// One typed pointer to evidence. Reports cite by stable id and do not copy
/// raw bytes. Reference shapes are documented in
/// <c>docs/system/reports/analysis-reports.md</c>.
/// </summary>
public sealed record AnalysisReportReference(
    AnalysisReportReferenceKind Kind,
    string Ref,
    string? Label = null);

/// <summary>
/// One typed finding. Optional in the report; helpful when the producer
/// wants the UI to surface a list rather than a single summary.
/// </summary>
public sealed record AnalysisReportFinding(
    string Topic,
    ReportSeverity Severity,
    string Message,
    IReadOnlyList<string>? EvidenceRefs = null);

/// <summary>
/// One follow-up task candidate. Suggestions are typed; creation is
/// explicit. Until <see cref="CreatedJobId"/> is set, the suggestion is a
/// candidate, not a commitment.
/// </summary>
public sealed record AnalysisReportFollowUpTaskSuggestion(
    string Title,
    string Summary,
    ReportFollowUpPriority Priority,
    AnalysisReportFollowUpRelatedTopic? RelatedTopic = null,
    string? TargetState = null,
    string? CreatedJobId = null)
    : ReportFollowUpSuggestion(Title, Summary, Priority, TargetState, CreatedJobId);

/// <summary>
/// One inspection report. Markdown sibling at
/// <c>logs/analysis/&lt;project&gt;/&lt;reportId&gt;.md</c> is the durable
/// human artifact; this JSON record is the additive app contract.
/// </summary>
/// <remarks>
/// Schema: <c>docs/app/schemas/analysis-report.schema.json</c>. Storage rules,
/// producer model, and parse-failure semantics are documented in
/// <c>docs/system/reports/analysis-reports.md</c>.
/// </remarks>
public sealed record AnalysisReport(
    string ReportId,
    DateTime CreatedAt,
    AnalysisReportScope Scope,
    ReportProducer? Producer,
    ReportTrigger Trigger,
    string Topic,
    string Summary,
    ReportSeverity Severity,
    ReportParseStatus ParseStatus,
    IReadOnlyList<AnalysisReportReference> References,
    IReadOnlyList<AnalysisReportFollowUpTaskSuggestion> FollowUpTaskSuggestions,
    string? ParseError = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<AnalysisReportFinding>? Findings = null,
    string? MarkdownPath = null,
    int SchemaVersion = 1)
    : Report(ReportKind.Analysis, ReportId, CreatedAt, Producer, Trigger, Summary, ParseStatus, ParseError, Tags, MarkdownPath, SchemaVersion);
