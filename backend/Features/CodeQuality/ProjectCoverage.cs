using AgentStudio.CodeQualityMetrics;

namespace AgentStudio.CodeQuality;

public sealed record CoveragePart(string Name, CoverageSummary Summary);
public sealed record FeatureBranches(string Part, string Feature, int OpenBranches);
public sealed record ProjectCoverageResponse(bool Measured, string State,
    string? MeasurementCommit, DateTimeOffset? RecordedAtUtc, string? CoverageCommit, DateTimeOffset? MeasuredAtUtc,
    string? BaseCommit, string? BaseLabel, IReadOnlyList<string> IncompleteSuites, CoverageSummary? Summary,
    IReadOnlyList<CoveragePart> Parts, IReadOnlyList<CoverageFile> ChangedFiles,
    IReadOnlyList<FeatureBranches> OpenBranchesByFeature, IReadOnlyList<CoverageFile> Files,
    IReadOnlyList<string> ScheduledSuites);

public static class ProjectCoverage
{
    public static ProjectCoverageResponse Read(CodeQualityRecord? latest, CoverageUpload? run)
    {
        var measurement = latest?.Measurement;
        if (run is null)
            return new(false, "unmeasured", measurement?.Commit, latest?.RecordedAtUtc,
                null, null, null, null, [], null, [], [], [], [], []);

        var sameCommit = string.Equals(measurement?.Commit, run.Commit, StringComparison.OrdinalIgnoreCase);
        var showChanges = run.BaseCommit is not null && (measurement is null || sameCommit
            && string.Equals(measurement.BaseCommit, run.BaseCommit, StringComparison.OrdinalIgnoreCase));
        var files = showChanges ? run.Files : run.Files.Select(file => file with
        {
            IsNew = false,
            Counts = file.Counts is { } counts ? counts with { ChangedLines = null } : null,
        }).ToList();
        var parts = files.GroupBy(f => f.Part).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new CoveragePart(g.Key, CoverageMetrics.Summarize(g, showChanges))).ToList();
        var branches = files.Where(f => f.Counts is not null).GroupBy(f => (f.Part, f.Feature))
            .Select(g => new FeatureBranches(g.Key.Part, g.Key.Feature, g.Sum(f => f.Counts!.Branches.Open)))
            .OrderByDescending(f => f.OpenBranches).ThenBy(f => f.Feature, StringComparer.Ordinal).ToList();
        var changed = files.Where(f => f.Counts?.ChangedLines?.Open > 0)
            .OrderByDescending(f => f.Counts!.ChangedLines!.Open).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
        return new(true, run.IncompleteSuites.Count == 0 ? "complete" : "incomplete",
            measurement?.Commit, latest?.RecordedAtUtc, run.Commit, run.MeasuredAtUtc,
            run.BaseCommit, run.BaseLabel, run.IncompleteSuites, CoverageMetrics.Summarize(files, showChanges),
            parts, changed, branches, files, run.ScheduledSuites ?? []);
    }
}
