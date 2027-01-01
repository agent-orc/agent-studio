using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Prompts;
using AgentStudio.Reports;

namespace AgentStudio.Drift;

/// <summary>Builds prompts and reports around the evidence selected by each drift analysis.</summary>
public abstract class DriftAnalysisService<TScope>(
    string topic,
    DriftDimensionType fallbackDimension,
    string emptyReplySummary)
    where TScope : DriftAnalysisScope
{
    public const int RecentReportLimit = 5;
    protected const int MaxArchitectureElements = 10;

    private static readonly Regex JsonFenceRegex = new(
        @"```\s*json\s*\r?\n(?<body>[\s\S]*?)```",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions ParseOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    protected abstract void AddPromptValues(TScope scope, Dictionary<string, string?> values);
    protected abstract IReadOnlyList<string> BuildSourceRefs(TScope scope);
    protected abstract IReadOnlyList<string> BuildEvidenceRefSnapshot(TScope scope);

    public string BuildPrompt(TScope scope, string template)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(template);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["project"] = scope.Project,
            ["captured_at"] = scope.CapturedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["repo_root"] = scope.RepoRoot,
            ["project_root"] = scope.ProjectRoot,
            ["recent_drift_reports"] = RenderReportPointers(scope.RecentDriftReports),
            ["recent_analysis_reports"] = RenderReportPointers(scope.RecentAnalysisReports),
        };
        AddPromptValues(scope, values);

        return Regex.Replace(template, @"\{\{\s*(?<key>[A-Za-z0-9_]+)\s*\}\}", m =>
        {
            var key = m.Groups["key"].Value.Trim();
            return values.TryGetValue(key, out var v) ? v ?? string.Empty : m.Value;
        });
    }

    public virtual DriftAnalysisParseResult TryParseAgentResponse(string? rawText)
        => ParseAgentResponse<AgentResponse>(rawText);

    protected DriftAnalysisParseResult ParseAgentResponse<TResponse>(
        string? rawText,
        Func<TResponse, IReadOnlyList<SoftwareArchitectureElementParse>?>? parseElements = null)
        where TResponse : AgentResponse
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return DriftAnalysisParseResult.EvidenceOnly(emptyReplySummary);

        var match = JsonFenceRegex.Match(rawText);
        if (!match.Success)
            return DriftAnalysisParseResult.EvidenceOnly(
                ExtractFirstHeadingOrLine(rawText) ?? "Agent reply contained no structured JSON sidecar.");

        try
        {
            var dto = JsonSerializer.Deserialize<TResponse>(match.Groups["body"].Value, ParseOptions);
            if (dto is null)
                return Malformed("JSON sidecar parsed to null.", rawText);
            if (string.IsNullOrWhiteSpace(dto.Verdict))
                return Malformed("JSON sidecar missing required field 'verdict'.", rawText);

            var band = ParseScoreBand(dto.ScoreBand);
            if (band is null)
                return Malformed(
                    $"scoreBand must be one of Healthy|Watch|Warn|Critical|Unknown (was '{dto.ScoreBand}').",
                    rawText);

            if (dto.OverallScore is < 0 or > 100)
                return Malformed($"overallScore must be 0..100 (was {dto.OverallScore}).", rawText);

            var dimensions = ParseDimensions(dto.Dimensions);
            var elements = parseElements?.Invoke(dto);
            if (elements is { Count: > MaxArchitectureElements })
                return Malformed(
                    $"architectureModel.elements must contain at most {MaxArchitectureElements} entries (was {elements.Count}).",
                    rawText);

            var followUps = (dto.FollowUpTaskSuggestions ?? Array.Empty<AgentFollowUp>())
                .Select(s => new DriftFollowUpSuggestion(
                    Title: (s.Title ?? string.Empty).Trim(),
                    Summary: (s.Summary ?? string.Empty).Trim(),
                    Priority: ParseFollowUpPriority(s.Priority) ?? ReportFollowUpPriority.Normal,
                    RelatedDimension: ParseDimensionType(s.RelatedDimension)))
                .Where(s => !string.IsNullOrWhiteSpace(s.Title))
                .ToArray();

            return new DriftAnalysisParseResult(
                ReportParseStatus.Structured, band.Value, dto.OverallScore, dto.Verdict.Trim(),
                dimensions, followUps, ParseError: null, ArchitectureElements: elements);
        }
        catch (JsonException ex)
        {
            return Malformed($"JSON sidecar failed to parse: {ex.Message}", rawText);
        }
        catch (Exception ex)
        {
            return Malformed($"JSON sidecar failed validation: {ex.Message}", rawText);
        }
    }

    private static DriftAnalysisParseResult Malformed(string error, string rawText)
        => new(
            ReportParseStatus.MalformedJson, DriftScoreBand.Unknown, 0,
            ExtractFirstHeadingOrLine(rawText)
                ?? "Agent reply contained an unparseable JSON sidecar; Markdown body remains the durable artifact.",
            Dimensions: null, FollowUps: null, ParseError: error);

    public DriftReport BuildReport(
        TScope scope,
        DriftAnalysisParseResult parse,
        string reportId,
        DateTime createdAt,
        ReportTrigger trigger = ReportTrigger.Manual)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(parse);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);

        var sourceRefs = BuildSourceRefs(scope);
        var structured = parse.Status == ReportParseStatus.Structured;
        var report = new DriftReport(
            ReportId: reportId,
            Project: scope.Project,
            CreatedAt: createdAt,
            Trigger: trigger,
            Scope: new DriftReportScope(DriftReportScopeKind.Project, SourceRefs: sourceRefs),
            OverallScore: structured ? parse.OverallScore : 0,
            ScoreBand: structured ? parse.ScoreBand : DriftScoreBand.Unknown,
            Dimensions: BuildDimensions(scope, parse, structured),
            Summary: parse.Summary,
            FollowUpTaskSuggestions: parse.FollowUps ?? Array.Empty<DriftFollowUpSuggestion>(),
            Producer: new ReportProducer(MapProducerKind(trigger), Agent: topic),
            ParseStatus: structured || parse.Status == ReportParseStatus.MalformedJson
                ? parse.Status
                : ReportParseStatus.Unstructured,
            ParseError: parse.ParseError);

        return CompleteReport(scope, parse, report);
    }

    protected virtual DriftReport CompleteReport(TScope scope, DriftAnalysisParseResult parse, DriftReport report)
        => report;

    protected virtual IReadOnlyList<DriftDimension> BuildDimensions(TScope scope, DriftAnalysisParseResult parse, bool structured)
    {
        if (structured && parse.Dimensions is { Count: > 0 })
            return parse.Dimensions;

        var summary = structured ? HealthyDimensionSummary :
            parse.Status == ReportParseStatus.MalformedJson
                ? $"Agent JSON sidecar failed to parse; Markdown body remains the durable artifact. Reason: {parse.ParseError}"
                : EvidenceOnlyDimensionSummary;

        return new[]
        {
            new DriftDimension(
                Type: fallbackDimension,
                Score: structured ? 100 : 0,
                Severity: ReportSeverity.Info,
                Confidence: structured ? 0.5 : 0,
                SourceCoverage: structured ? 0.5 : 0,
                Status: DriftFindingStatus.New,
                Summary: summary,
                EvidenceRefs: BuildEvidenceRefSnapshot(scope),
                RecommendedActions: structured
                    ? Array.Empty<string>()
                    : new[] { "Run the embedded prompt against a CLI agent and POST the reply back." }),
        };
    }

    protected virtual string HealthyDimensionSummary => "No drift findings reported; agent verdict is healthy.";
    protected virtual string EvidenceOnlyDimensionSummary => "No agent narrative supplied; evidence-only scope assembled.";

    protected static void ValidateScopeRoots(string project, string projectRoot, string repoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
    }

    protected static IReadOnlyList<ReportPointer> LookupRecentReports<TReport>(
        ReportStore<TReport>? store, string? workspaceRoot, string project, Func<TReport, string> topic)
        where TReport : Report
    {
        if (store is null || string.IsNullOrWhiteSpace(workspaceRoot)) return Array.Empty<ReportPointer>();
        return store.Snapshot(workspaceRoot, project)
            .OrderByDescending(r => r.CreatedAt)
            .Take(RecentReportLimit)
            .Select(r => new ReportPointer(
                ReportId: r.ReportId,
                Topic: topic(r),
                CreatedAt: r.CreatedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")))
            .ToArray();
    }

    private static ReportProducerKind MapProducerKind(ReportTrigger trigger) => trigger switch
    {
        ReportTrigger.Scheduled => ReportProducerKind.Scheduled,
        ReportTrigger.MetaCycle => ReportProducerKind.MetaCycle,
        ReportTrigger.SupportingAgent => ReportProducerKind.SupportingAgent,
        ReportTrigger.ExternalMonitor => ReportProducerKind.ExternalMonitor,
        _ => ReportProducerKind.Manual,
    };

    protected static IReadOnlyList<DriftTaskRef> ReadRecentTasks(
        string projectRoot, IReadOnlyList<string> lanes, int limit)
    {
        var entries = new List<DriftTaskRef>();
        foreach (var lane in lanes)
        {
            var laneDirectory = Path.Combine(projectRoot, lane);
            if (!Directory.Exists(laneDirectory)) continue;
            foreach (var directory in Directory.EnumerateDirectories(laneDirectory))
            {
                if (ReadTaskRef(directory, lane) is { } task)
                    entries.Add(task);
            }
        }

        return entries.OrderByDescending(task => task.LastWriteUtc ?? DateTime.MinValue)
            .Take(limit)
            .ToArray();
    }

    protected static DriftTaskRef? ReadTaskRef(string directory, string lane)
    {
        var jobJson = Path.Combine(directory, "task.json");
        if (!File.Exists(jobJson)) return null;

        var id = Path.GetFileName(directory);
        var title = id;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jobJson));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                    id = idElement.GetString() ?? id;
                if (root.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String)
                    title = titleElement.GetString() ?? id;
            }
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "Drift analysis: use the task directory name when task.json is malformed.");
        }

        DateTime? touched = null;
        try { touched = Directory.GetLastWriteTimeUtc(directory); }
        catch (Exception ex) { SilentCatch.Note(ex, "Drift analysis: task timestamp unavailable."); }

        return new DriftTaskRef(id, title, lane, touched);
    }

    protected static void AddIfExists(List<DriftRef> docs, string repoRoot, string relativePath, string label)
    {
        var full = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(full))
            docs.Add(new DriftRef(relativePath, label));
    }

    protected static string RenderRefList(IReadOnlyList<DriftRef> refs)
    {
        if (refs.Count == 0) return "(none found)";
        var sb = new StringBuilder();
        foreach (var r in refs)
            sb.Append("- `").Append(r.Path).Append("` - ").AppendLf(r.Label);
        return sb.ToString().TrimEnd();
    }

    protected static string RenderTasks(IReadOnlyList<DriftTaskRef> tasks, string emptyMessage = "(no recent task evidence)")
    {
        if (tasks.Count == 0) return emptyMessage;
        var sb = new StringBuilder();
        foreach (var t in tasks)
        {
            sb.Append("- `").Append(t.Lane).Append('/').Append(t.JobId).Append("` - ")
                .AppendLf(t.Title);
        }
        return sb.ToString().TrimEnd();
    }

    private static string RenderReportPointers(IReadOnlyList<ReportPointer> reports)
    {
        if (reports.Count == 0) return "(none)";
        var sb = new StringBuilder();
        foreach (var r in reports)
            sb.Append("- `").Append(r.ReportId).Append("` _(").Append(r.Topic).Append(", ").Append(r.CreatedAt).AppendLf(")_");
        return sb.ToString().TrimEnd();
    }

    private static string? ExtractFirstHeadingOrLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("```", StringComparison.Ordinal)) continue;
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                var heading = line.TrimStart('#').Trim();
                if (heading.Length == 0) continue;
                const int limit = ReportValidator.MaxDriftSummaryLength;
                if (heading.Length <= limit) return heading;
                var end = char.IsHighSurrogate(heading[limit - 1]) ? limit - 1 : limit;
                return heading[..end];
            }
            return line.Length > 200 ? line[..200] + "..." : line;
        }
        return null;
    }

    private static IReadOnlyList<DriftDimension>? ParseDimensions(AgentDimension[]? raw)
    {
        if (raw is null || raw.Length == 0) return null;
        var dims = new List<DriftDimension>(raw.Length);
        foreach (var d in raw)
        {
            var type = ParseDimensionType(d.Type)
                ?? throw new JsonException(
                    $"dimension.type must be one of the schema's drift dimensions (was '{d.Type}').");
            var severity = ParseSeverity(d.Severity)
                ?? throw new JsonException(
                    $"dimension.severity must be Info|Warn|High|Critical (was '{d.Severity}').");
            var status = ParseFindingStatus(d.Status)
                ?? throw new JsonException(
                    $"dimension.status must be New|Accepted|Ignored|Tracked|Resolved (was '{d.Status}').");
            if (d.Score is < 0 or > 100)
                throw new JsonException($"dimension.score must be 0..100 (was {d.Score}).");
            if (d.Confidence is < 0 or > 1)
                throw new JsonException($"dimension.confidence must be 0..1 (was {d.Confidence}).");
            if (d.SourceCoverage is < 0 or > 1)
                throw new JsonException($"dimension.sourceCoverage must be 0..1 (was {d.SourceCoverage}).");
            if (string.IsNullOrWhiteSpace(d.Summary))
                throw new JsonException($"dimension.summary required for {type}.");

            dims.Add(new DriftDimension(
                Type: type,
                Score: d.Score,
                Severity: severity,
                Confidence: d.Confidence,
                SourceCoverage: d.SourceCoverage,
                Status: status,
                Summary: d.Summary.Trim(),
                EvidenceRefs: (d.EvidenceRefs ?? Array.Empty<string>())
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim()).ToArray(),
                RecommendedActions: (d.RecommendedActions ?? Array.Empty<string>())
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Select(a => a.Trim()).ToArray()));
        }
        return dims;
    }

    protected static ReportSeverity? ParseSeverity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ReportSeverity.Info;
        return Enum.TryParse<ReportSeverity>(raw.Trim(), ignoreCase: true, out var v) ? v : null;
    }

    protected static DriftFindingStatus? ParseFindingStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DriftFindingStatus.New;
        return Enum.TryParse<DriftFindingStatus>(raw.Trim(), ignoreCase: true, out var v) ? v : null;
    }

    private static DriftDimensionType? ParseDimensionType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return Enum.TryParse<DriftDimensionType>(raw.Trim(), ignoreCase: true, out var v) ? v : null;
    }

    private static DriftScoreBand? ParseScoreBand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DriftScoreBand.Unknown;
        return Enum.TryParse<DriftScoreBand>(raw.Trim(), ignoreCase: true, out var v) ? v : null;
    }

    private static ReportFollowUpPriority? ParseFollowUpPriority(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ReportFollowUpPriority.Normal;
        return Enum.TryParse<ReportFollowUpPriority>(raw.Trim(), ignoreCase: true, out var v) ? v : null;
    }

    protected record AgentResponse
    {
        public string? Verdict { get; init; }
        public string? ScoreBand { get; init; }
        public int OverallScore { get; init; }
        public AgentDimension[]? Dimensions { get; init; }
        public AgentFollowUp[]? FollowUpTaskSuggestions { get; init; }
    }

    protected sealed record AgentDimension
    {
        public string? Type { get; init; }
        public int Score { get; init; }
        public string? Severity { get; init; }
        public double Confidence { get; init; }
        public double SourceCoverage { get; init; }
        public string? Status { get; init; }
        public string? Summary { get; init; }
        public string[]? EvidenceRefs { get; init; }
        public string[]? RecommendedActions { get; init; }
    }

    protected sealed record AgentFollowUp
    {
        public string? Title { get; init; }
        public string? Summary { get; init; }
        public string? Priority { get; init; }
        public string? RelatedDimension { get; init; }
    }
}

public abstract class DriftAnalysisScope
{
    public required string Project { get; init; }
    public required string ProjectRoot { get; init; }
    public required string RepoRoot { get; init; }
    public required IReadOnlyList<ReportPointer> RecentDriftReports { get; init; }
    public required IReadOnlyList<ReportPointer> RecentAnalysisReports { get; init; }
    public required DateTime CapturedAt { get; init; }
}

public sealed record DriftRef(string Path, string Label);
public sealed record DriftTaskRef(string JobId, string Title, string Lane, DateTime? LastWriteUtc);
public sealed record ReportPointer(string ReportId, string Topic, string CreatedAt);

/// <summary>One per-element score parsed out of the agent's
/// <c>architectureModel.elements[]</c> sidecar entry.</summary>
public sealed record SoftwareArchitectureElementParse(
    string ElementId,
    int Score,
    ReportSeverity Severity,
    double SourceCoverage,
    DriftFindingStatus Status,
    string? Summary,
    IReadOnlyList<string> EvidenceRefs,
    IReadOnlyList<string> FollowUpTaskSuggestions);

public sealed record DriftAnalysisParseResult(
    ReportParseStatus Status,
    DriftScoreBand ScoreBand,
    int OverallScore,
    string Summary,
    IReadOnlyList<DriftDimension>? Dimensions,
    IReadOnlyList<DriftFollowUpSuggestion>? FollowUps,
    string? ParseError,
    IReadOnlyList<SoftwareArchitectureElementParse>? ArchitectureElements = null)
{
    internal static DriftAnalysisParseResult EvidenceOnly(string summary)
        => new(ReportParseStatus.Unstructured, DriftScoreBand.Unknown, 0, summary,
            Dimensions: null, FollowUps: null, ParseError: null);
}
