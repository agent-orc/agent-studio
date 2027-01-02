namespace AgentStudio.Reports;

/// <summary>Validates shared report metadata and each schema's payload.</summary>
public static class ReportValidator
{
    internal const int MaxDriftSummaryLength = 1000;

    public static bool TryValidate(Report? report, out string? error)
    {
        if (report is null) { error = "report is null"; return false; }
        if (string.IsNullOrWhiteSpace(report.ReportId)) { error = "reportId required"; return false; }
        if (report.ReportId.Length < 8) { error = "reportId must be at least 8 characters"; return false; }

        switch (report)
        {
            case AnalysisReport analysis:
                return TryValidateAnalysis(analysis, out error);
            case DriftReport drift:
                return TryValidateDrift(drift, out error);
            default:
                error = "unsupported report kind";
                return false;
        }
    }

    private static bool TryValidateAnalysis(AnalysisReport report, out string? error)
    {
        if (report.CreatedAt == default) { error = "createdAt required"; return false; }
        if (string.IsNullOrWhiteSpace(report.Topic)) { error = "topic required"; return false; }
        if (string.IsNullOrWhiteSpace(report.Summary)) { error = "summary required"; return false; }
        if (report.References is null) { error = "references required"; return false; }
        if (report.FollowUpTaskSuggestions is null) { error = "followUpTaskSuggestions required"; return false; }
        if (!TryValidateSchemaVersion(report, out error)) return false;
        if (!TryValidateScope(report.Scope, out error)) return false;
        if (report.Producer is null) { error = "producer required"; return false; }
        if (!TryValidateParseStatus(report, out error)) return false;

        foreach (var reference in report.References)
        {
            if (reference is null) { error = "references entry is null"; return false; }
            if (string.IsNullOrWhiteSpace(reference.Ref))
            {
                error = $"reference of kind {reference.Kind} missing ref";
                return false;
            }
        }

        foreach (var suggestion in report.FollowUpTaskSuggestions)
        {
            if (!TryValidateSuggestion(suggestion, ReportKind.Analysis, out error)) return false;
        }

        if (report.Findings is not null)
        {
            foreach (var finding in report.Findings)
            {
                if (finding is null) { error = "findings entry is null"; return false; }
                if (string.IsNullOrWhiteSpace(finding.Topic)) { error = "finding missing topic"; return false; }
                if (string.IsNullOrWhiteSpace(finding.Message)) { error = "finding missing message"; return false; }
            }
        }

        error = null;
        return true;
    }

    private static bool TryValidateDrift(DriftReport report, out string? error)
    {
        if (string.IsNullOrWhiteSpace(report.Project)) { error = "project required"; return false; }
        if (report.CreatedAt == default) { error = "createdAt required"; return false; }
        if (string.IsNullOrWhiteSpace(report.Summary)) { error = "summary required"; return false; }
        if (report.Summary.Length > MaxDriftSummaryLength) { error = $"summary must be at most {MaxDriftSummaryLength} characters"; return false; }
        if (report.OverallScore is < 0 or > 100) { error = "overallScore must be 0..100"; return false; }
        if (!TryValidateSchemaVersion(report, out error)) return false;
        if (report.Scope is null) { error = "scope required"; return false; }
        if (report.Producer is null) { error = "producer required"; return false; }
        if (report.Dimensions is null || report.Dimensions.Count == 0)
        {
            error = "dimensions must contain at least one entry";
            return false;
        }
        if (report.FollowUpTaskSuggestions is null) { error = "followUpTaskSuggestions required"; return false; }

        if (!TryValidateParseStatus(report, out error)) return false;
        if (!TryValidateScope(report.Scope, out error)) return false;

        foreach (var dim in report.Dimensions)
        {
            if (dim is null) { error = "dimensions entry is null"; return false; }
            if (dim.Score is < 0 or > 100) { error = $"dimension {dim.Type} score must be 0..100"; return false; }
            if (dim.Confidence is < 0 or > 1) { error = $"dimension {dim.Type} confidence must be 0..1"; return false; }
            if (dim.SourceCoverage is < 0 or > 1) { error = $"dimension {dim.Type} sourceCoverage must be 0..1"; return false; }
            if (string.IsNullOrWhiteSpace(dim.Summary)) { error = $"dimension {dim.Type} summary required"; return false; }
            if (dim.Summary.Length > MaxDriftSummaryLength) { error = $"dimension {dim.Type} summary must be at most {MaxDriftSummaryLength} characters"; return false; }
            if (dim.EvidenceRefs is null) { error = $"dimension {dim.Type} evidenceRefs required"; return false; }
            if (dim.RecommendedActions is null) { error = $"dimension {dim.Type} recommendedActions required"; return false; }
            foreach (var refStr in dim.EvidenceRefs)
            {
                if (string.IsNullOrWhiteSpace(refStr))
                {
                    error = $"dimension {dim.Type} has empty evidenceRef";
                    return false;
                }
            }
            if (!TryValidateScoreInputs(dim, out error)) return false;
            if (!TryValidateFindings(dim, out error)) return false;
        }

        foreach (var suggestion in report.FollowUpTaskSuggestions)
        {
            if (!TryValidateSuggestion(suggestion, ReportKind.Drift, out error)) return false;
        }

        if (report.ArchitectureModel is { } model)
        {
            if (string.IsNullOrWhiteSpace(model.ModelId)) { error = "architectureModel.modelId required"; return false; }
            if (string.IsNullOrWhiteSpace(model.Title)) { error = "architectureModel.title required"; return false; }
            if (model.Elements is null || model.Elements.Count == 0)
            {
                error = "architectureModel.elements must contain at least one entry";
                return false;
            }
            if (model.Elements.Count > 10)
            {
                error = "architectureModel.elements must contain at most ten entries";
                return false;
            }
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var el in model.Elements)
            {
                if (el is null) { error = "architectureModel.elements entry is null"; return false; }
                if (string.IsNullOrWhiteSpace(el.ElementId)) { error = "architecture element elementId required"; return false; }
                if (!seenIds.Add(el.ElementId)) { error = $"architecture element id '{el.ElementId}' is not unique"; return false; }
                if (string.IsNullOrWhiteSpace(el.Label)) { error = $"architecture element {el.ElementId} label required"; return false; }
                if (el.Score is < 0 or > 100) { error = $"architecture element {el.ElementId} score must be 0..100"; return false; }
                if (el.SourceCoverage is < 0 or > 1) { error = $"architecture element {el.ElementId} sourceCoverage must be 0..1"; return false; }
                if (el.EvidenceRefs is null) { error = $"architecture element {el.ElementId} evidenceRefs required"; return false; }
                foreach (var refStr in el.EvidenceRefs)
                {
                    if (string.IsNullOrWhiteSpace(refStr))
                    {
                        error = $"architecture element {el.ElementId} has empty evidenceRef";
                        return false;
                    }
                }
            }
        }

        error = null;
        return true;
    }

    private static bool TryValidateSchemaVersion(Report report, out string? error)
    {
        error = report.SchemaVersion == 1 ? null : $"unsupported schemaVersion {report.SchemaVersion}";
        return error is null;
    }

    private static bool TryValidateParseStatus(Report report, out string? error)
    {
        error = report.ParseStatus == ReportParseStatus.MalformedJson && string.IsNullOrWhiteSpace(report.ParseError)
            ? "parseError required when parseStatus is MalformedJson"
            : null;
        return error is null;
    }

    private static bool TryValidateSuggestion(ReportFollowUpSuggestion? suggestion, ReportKind kind, out string? error)
    {
        if (suggestion is null) { error = "followUpTaskSuggestions entry is null"; return false; }
        if (string.IsNullOrWhiteSpace(suggestion.Title)) { error = "follow-up suggestion missing title"; return false; }
        if (kind == ReportKind.Drift && suggestion.Title.Length > 200)
        {
            error = "follow-up suggestion title must be at most 200 characters";
            return false;
        }
        if (suggestion.TargetState is not (null or TaskStates.Preparation or TaskStates.Ready))
        {
            var field = kind == ReportKind.Drift ? "follow-up suggestion targetState" : "follow-up targetState";
            error = $"{field} must be 1-preparation or 2-ready (was '{suggestion.TargetState}')";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryValidateScope(AnalysisReportScope? scope, out string? error)
    {
        if (scope is null) { error = "scope required"; return false; }
        switch (scope.Kind)
        {
            case AnalysisReportScopeKind.Project:
                if (string.IsNullOrWhiteSpace(scope.Project))
                {
                    error = "scope.project required for Project scope";
                    return false;
                }
                break;
            case AnalysisReportScopeKind.Task:
                if (string.IsNullOrWhiteSpace(scope.Project)) { error = "scope.project required for Task scope"; return false; }
                if (string.IsNullOrWhiteSpace(scope.JobId)) { error = "scope.jobId required for Task scope"; return false; }
                break;
            case AnalysisReportScopeKind.Run:
                if (string.IsNullOrWhiteSpace(scope.Project)) { error = "scope.project required for Run scope"; return false; }
                if (string.IsNullOrWhiteSpace(scope.JobId)) { error = "scope.jobId required for Run scope"; return false; }
                if (scope.RunIndex is null or < 1) { error = "scope.runIndex >= 1 required for Run scope"; return false; }
                break;
            case AnalysisReportScopeKind.TimeWindow:
                if (scope.TimeWindow is null) { error = "scope.timeWindow required for TimeWindow scope"; return false; }
                if (scope.TimeWindow.From == default || scope.TimeWindow.To == default)
                {
                    error = "scope.timeWindow.from and scope.timeWindow.to required";
                    return false;
                }
                if (scope.TimeWindow.To < scope.TimeWindow.From)
                {
                    error = "scope.timeWindow.to must be at or after scope.timeWindow.from";
                    return false;
                }
                break;
        }

        error = null;
        return true;
    }

    private static bool TryValidateScope(DriftReportScope scope, out string? error)
    {
        switch (scope.Kind)
        {
            case DriftReportScopeKind.Task:
                if (string.IsNullOrWhiteSpace(scope.TaskId))
                {
                    error = "scope.taskId required for Task scope";
                    return false;
                }
                break;
            case DriftReportScopeKind.Run:
                if (string.IsNullOrWhiteSpace(scope.TaskId))
                {
                    error = "scope.taskId required for Run scope";
                    return false;
                }
                break;
        }
        error = null;
        return true;
    }

    private static bool TryValidateScoreInputs(DriftDimension dim, out string? error)
    {
        var inputs = dim.ScoreInputs;
        if (inputs is null) { error = null; return true; }

        if (inputs.RecurrenceCount < 0)
        {
            error = $"dimension {dim.Type} scoreInputs.recurrenceCount must be >= 0";
            return false;
        }
        if (inputs.TrackedFindings < 0)
        {
            error = $"dimension {dim.Type} scoreInputs.trackedFindings must be >= 0";
            return false;
        }
        if (inputs.TotalFindings < 0)
        {
            error = $"dimension {dim.Type} scoreInputs.totalFindings must be >= 0";
            return false;
        }
        if (inputs.TrackedFindings > inputs.TotalFindings)
        {
            error = $"dimension {dim.Type} scoreInputs.trackedFindings must not exceed totalFindings";
            return false;
        }
        if (inputs.OldestFindingAgeDays is { } age && age < 0)
        {
            error = $"dimension {dim.Type} scoreInputs.oldestFindingAgeDays must be >= 0";
            return false;
        }
        if (inputs.FindingsBySeverity is { } counts)
        {
            if (counts.Info < 0 || counts.Warn < 0 || counts.High < 0 || counts.Critical < 0)
            {
                error = $"dimension {dim.Type} scoreInputs.findingsBySeverity counts must be >= 0";
                return false;
            }
        }
        if (inputs.AffectedSurfaces is { } surfaces)
        {
            foreach (var s in surfaces)
            {
                if (string.IsNullOrWhiteSpace(s))
                {
                    error = $"dimension {dim.Type} scoreInputs.affectedSurfaces entry must be non-empty";
                    return false;
                }
            }
        }
        error = null;
        return true;
    }

    private static bool TryValidateFindings(DriftDimension dim, out string? error)
    {
        if (dim.Findings is null) { error = null; return true; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in dim.Findings)
        {
            if (f is null) { error = $"dimension {dim.Type} findings entry is null"; return false; }
            if (string.IsNullOrWhiteSpace(f.FindingId))
            {
                error = $"dimension {dim.Type} finding missing findingId";
                return false;
            }
            if (!seen.Add(f.FindingId))
            {
                error = $"dimension {dim.Type} finding id '{f.FindingId}' is not unique within the dimension";
                return false;
            }
            if (string.IsNullOrWhiteSpace(f.Summary))
            {
                error = $"dimension {dim.Type} finding {f.FindingId} missing summary";
                return false;
            }
            if (f.EvidenceRefs is { } refs)
            {
                foreach (var r in refs)
                {
                    if (string.IsNullOrWhiteSpace(r))
                    {
                        error = $"dimension {dim.Type} finding {f.FindingId} has empty evidenceRef";
                        return false;
                    }
                }
            }
        }
        error = null;
        return true;
    }
}
