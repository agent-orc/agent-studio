using AgentStudio.CodeQualityMetrics;
using AgentStudio.Deploy;

namespace AgentStudio.CodeQuality;

/// <summary>Coordinates ingestion (item 11) and the read endpoints (item 12). Pure policy plus the
/// one durable side effect (<see cref="CodeQualityStore"/>); no git process, ever, from here.</summary>
public sealed class CodeQualityService(CodeQualityStore store, DeployService deploy, ILogger<CodeQualityService> logger)
{
    private const int MaxFiles = 200_000;
    private const int MaxFindings = 200_000;
    private const int MaxPathLength = 1024;
    private const int MinPageSize = 1, MaxPageSize = 200, DefaultPageSize = 50;
    private const int MinPage = 1, MaxPage = 10_000_000;

    private static bool IsCommit(string? hash) =>
        hash is { Length: 40 } && hash.All(Uri.IsHexDigit);

    /// <summary>Item 11: "validate size/paths" before trusting a payload from an enrolled host.</summary>
    public static string? Validate(MeasurementResult measurement)
    {
        if (!IsCommit(measurement.Commit))
            return "commit must be a full Git commit SHA.";
        if (measurement.BaseCommit is { } b && !IsCommit(b))
            return "baseCommit must be a full Git commit SHA.";
        if (measurement.Trend is null || measurement.Trend.Any(point =>
            point is null || (point.Commit is { } hash && !IsCommit(hash))))
            return "trend must contain points with a full Git commit SHA when supplied.";
        if (measurement.Files is null || measurement.Findings is null || measurement.ChangedTogetherPairs is null)
            return "files, findings and changedTogetherPairs are required.";
        if (measurement.Files.Count > MaxFiles) return $"measurement names more than {MaxFiles} files.";
        if (measurement.Findings.Count > MaxFindings) return $"measurement names more than {MaxFindings} findings.";
        foreach (var file in measurement.Files)
        {
            if (file is null || file.Uses is null || file.UsedBy is null || file.TestFilesNamingIt is null)
                return "missing file or linked paths.";
            if (file.Uses.Any(p => !ValidPath(p)) || file.UsedBy.Any(p => !ValidPath(p))
                || file.TestFilesNamingIt.Any(p => !ValidPath(p))) return "invalid linked file path.";
            if (!ValidPath(file.Path)) return $"invalid file path: {Truncate(file.Path)}";
        }
        foreach (var pair in measurement.ChangedTogetherPairs)
        {
            if (pair is null || !ValidPath(pair.FileA) || !ValidPath(pair.FileB)) return "invalid changed-together path.";
        }
        foreach (var finding in measurement.Findings)
        {
            if (finding is null) return "missing finding.";
            if (!ValidPath(finding.Path)) return $"invalid finding path: {Truncate(finding.Path)}";
        }
        return null;
    }

    private static bool ValidPath(string? path) =>
        path is { Length: > 0 and <= MaxPathLength }
        && !Path.IsPathRooted(path)
        && !path.Contains('\0')
        && !(path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        && !path.Contains("..", StringComparison.Ordinal)
        && !path.Contains('\\');

    private static string Truncate(string? value) =>
        value is null ? "(null)" : value.Length <= 64 ? value : value[..64] + "...";

    public CodeQualityStore.SaveResult Ingest(string project, MeasurementResult measurement)
    {
        var record = store.Save(project, measurement);
        Prune(project, measurement.Commit);
        return record;
    }

    public void IngestCoverage(string project, CoverageUpload upload)
    {
        store.SaveCoverage(project, upload with { Commit = upload.Commit.ToLowerInvariant() });
        Prune(project, upload.Commit);
    }

    private void Prune(string project, string commit)
    {
        try { store.Prune(); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Code quality retention failed after recording {Project}/{Commit}",
                project, commit);
        }
    }

    /// <summary>Item 2/3: whether a new commit of develop is due for a measurement now, and the
    /// base to measure it against. Rate limiting lives here (server-side), not on the runner, so
    /// "at most one new commit of develop in 12 hours per project" survives a runner restart.</summary>
    public CodeQualityDueResponse Due(string project, string tipCommit, DateTimeOffset now)
    {
        var (baseCommit, baseLabel) = ResolveBase(project, tipCommit);
        var (latest, reason) = store.Reserve(project, tipCommit, now);
        return new CodeQualityDueResponse(reason is null, reason, baseCommit, baseLabel, latest?.Measurement.Trend);
    }

    /// <summary>Item 3: the base is the last successful production deploy, or the deploy before it
    /// when the measured commit is that deploy. No deploy means no base.</summary>
    public (string? Commit, string? Label) ResolveBase(string project, string measuredCommit)
    {
        var production = deploy.Environments(project)?.FirstOrDefault(e => e.Kind == EnvironmentKinds.Production);
        if (production is null) return (null, null);
        var successful = deploy.Deployments(project, production.Id)
            ?.Where(d => d.State == DeploymentStates.Succeeded).ToList();
        if (successful is not { Count: > 0 }) return (null, null);
        var releases = deploy.ReleaseRecords(project)?.ToDictionary(r => r.Id, StringComparer.Ordinal);
        if (releases is null) return (null, null);

        Release? ReleaseOf(Deployment d) => releases.GetValueOrDefault(d.ReleaseId);

        var top = successful.Select(ReleaseOf).FirstOrDefault(r => r is not null);
        if (top is null) return (null, null);
        if (!string.Equals(top.CommitSha, measuredCommit, StringComparison.OrdinalIgnoreCase))
            return (top.CommitSha, Label(top));

        var previous = successful.Select(ReleaseOf).Skip(1).FirstOrDefault(r => r is not null);
        return previous is null ? (null, null) : (previous.CommitSha, Label(previous));
    }

    private static string Label(Release release) => $"Deploy {release.Version}";

    public static string? ValidateCoverage(CoverageUpload upload)
    {
        static bool Sha(string? sha) => sha is { Length: 40 } && sha.All(Uri.IsHexDigit);
        static bool Valid(CoverageCount? count) => count is { Covered: >= 0, Total: >= 0 and <= 10000000 }
            && count.Covered <= count.Total;

        if (!Sha(upload.Commit) || upload.BaseCommit is not null && !Sha(upload.BaseCommit)
            || upload.MeasuredAtUtc == default || upload.BaseLabel?.Length > 256
            || upload.BaseCommit is null && upload.BaseLabel is not null)
            return "Invalid commit, deploy or measurement time.";
        static bool ValidSuites(IReadOnlyList<string> suites) => suites.Count <= 1000
            && suites.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 256);

        if (upload.IncompleteSuites is null || !ValidSuites(upload.IncompleteSuites)
            || upload.ScheduledSuites is { } scheduled && (!ValidSuites(scheduled)
                || upload.IncompleteSuites.Except(scheduled).Any()))
            return "Invalid suite list.";
        if (upload.Files is null || upload.Files.Count > MaxFiles) return "Invalid coverage file list.";
        var paths = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in upload.Files)
        {
            if (file is null || !ValidPath(file.Path) || !paths.Add(file.Path)
                || !RepositoryFiles.IsMeasuredCode(file.Path) || RepositoryFiles.IsTestFile(file.Path)
                || file.Part is not { Length: > 0 and <= MaxPathLength } || file.Feature is not { Length: > 0 and <= MaxPathLength }
                || file.Repairs < 0 || file.IsNew && upload.BaseCommit is null)
                return "Invalid coverage file.";
            if (file.Counts is not { } counts) continue;
            if (!Valid(counts.Lines) || counts.Lines.Total == 0 || !Valid(counts.Methods) || !Valid(counts.Branches)
                || (upload.BaseCommit is null) != (counts.ChangedLines is null)
                || counts.ChangedLines is { } diff && (!Valid(diff) || diff.Covered > counts.Lines.Covered
                    || diff.Open > counts.Lines.Open || file.IsNew && diff != counts.Lines))
                return "Invalid coverage counts.";
            total += (long)counts.Lines.Total + counts.Methods.Total + counts.Branches.Total;
            if (total > int.MaxValue) return "Coverage totals exceed the supported range.";
        }
        return null;
    }

    public ProjectCoverageResponse Coverage(string project)
    {
        var latest = store.Latest(project);
        return ProjectCoverage.Read(latest, store.Coverage(project, latest?.Measurement.Commit));
    }

    /// <summary>The latest measurement with its files and the coverage that belongs to it, each read once.</summary>
    internal (CodeQualityRecord? Measurement, CoverageUpload? Coverage) Reports(string project)
    {
        var latest = store.Latest(project);
        return (latest, store.Coverage(project, latest?.Measurement.Commit));
    }

    /// <summary>Changes whenever <see cref="Reports"/> would answer something else.</summary>
    internal string ReportKey(string project) => store.ReportKey(project);

    public CodeQualityLatestResponse Latest(string project)
    {
        var record = store.Summary(project);
        if (record is null)
            return new CodeQualityLatestResponse(false, "no measurement has been recorded for this project yet",
                null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        var m = record.Measurement;
        if (m.State == RepositoryState.NoSupportedCode)
            return new CodeQualityLatestResponse(false, "the measured commit has no supported code",
                m.SchemaVersion, m.Commit, m.BaseCommit, m.BaseLabel, m.State.ToString(), m.Run,
                record.RecordedAtUtc, null, null, null, null, null, null, null);
        var byRule = m.Findings.ToLookup(finding => finding.Rule);
        var counts = RuleFindings.Rules.Union(byRule.Select(group => group.Key)).Select(rule =>
        {
            var findings = byRule[rule];
            return new FindingCounts(rule, findings.Count(f => !f.IsFixed),
                findings.Count(f => f.IsNew && !f.IsFixed), findings.Count(f => f.IsFixed));
        }).ToList();
        return new CodeQualityLatestResponse(true, null, m.SchemaVersion, m.Commit, m.BaseCommit, m.BaseLabel,
            m.State.ToString(), m.Run, record.RecordedAtUtc, m.Parts, m.ChangedTogetherPairs, m.PointsToTrouble,
            m.History, m.Trend, record.FileCount ?? m.Files.Count, counts.Sum(c => c.Current), counts, m.Rings, m.BaseRings);
    }

    /// <summary>A page of the measured files; with <paramref name="path"/> only the file of that exact path.</summary>
    public CodeQualityFilesResponse? Files(string project, int page, int pageSize, string? path = null)
    {
        var record = store.Latest(project);
        if (record is null) return null;
        var (safePage, safeSize) = SafePaging(page, pageSize);
        IReadOnlyList<FileMetrics> files = string.IsNullOrWhiteSpace(path) ? record.Measurement.Files
            : record.Measurement.Files.Where(file => file.Path == path).ToList();
        var slice = files.Skip((safePage - 1) * safeSize).Take(safeSize).ToList();
        return new CodeQualityFilesResponse(record.Measurement.Commit, files.Count, safePage, safeSize,
            slice.Select(f => f.Path).ToList(),
            slice.Select(f => f.Part).ToList(),
            slice.Select(f => f.Feature).ToList(),
            slice.Select(f => f.IsTestFile).ToList(),
            slice.Select(f => f.Lines).ToList(),
            slice.Select(f => f.Branches).ToList(),
            slice.Select(f => f.LongestMethodLines).ToList(),
            slice.Select(f => f.MostBranchesInMethod).ToList(),
            slice.Select(f => f.DeepestNesting).ToList(),
            slice.Select(f => f.DuplicateLines).ToList(),
            slice.Select(f => f.Changes).ToList(),
            slice.Select(f => f.Repairs).ToList(),
            slice.Select(f => f.Status.ToString()).ToList(),
            slice.Select(f => f.Uses).ToList(),
            slice.Select(f => f.UsedBy.Count).ToList(),
            slice.Select(f => f.TestFilesNamingIt.Count).ToList());
    }

    public CodeQualityDependenciesResponse Dependencies(string project)
    {
        var record = store.Summary(project);
        if (record is null)
            return new CodeQualityDependenciesResponse(false, "no measurement has been recorded for this project yet",
                null, null, null, null, null);
        var m = record.Measurement;
        if (m.State == RepositoryState.NoSupportedCode)
            return new CodeQualityDependenciesResponse(false, "the measured commit has no supported code",
                m.Commit, m.BaseCommit, m.BaseLabel, null, null);
        var legacy = m.Features is null || m.Links is null
            ? LinkGraph.Dependencies(m.Files)
            : null;
        return new CodeQualityDependenciesResponse(true, null, m.Commit, m.BaseCommit, m.BaseLabel, m.Rings, m.BaseRings,
            m.Features ?? legacy?.Features, m.Links ?? legacy?.Links, m.BaseFeatures, m.BaseLinks);
    }

    public CodeQualityFindingsResponse? Findings(string project, string state, int page, int pageSize)
    {
        var record = store.Summary(project);
        if (record is null) return null;
        var (safePage, safeSize) = SafePaging(page, pageSize);
        var all = record.Measurement.Findings.AsEnumerable();
        all = state switch
        {
            "new" => all.Where(f => f.IsNew),
            "fixed" => all.Where(f => f.IsFixed),
            _ => all,
        };
        var items = all.ToList();
        var slice = items.Skip((safePage - 1) * safeSize).Take(safeSize).ToList();
        return new CodeQualityFindingsResponse(slice, items.Count, safePage, safeSize, record.Measurement.Commit);
    }

    public static bool ValidFindingState(string? state) => state is null or "new" or "fixed" or "all";

    public static (int Page, int PageSize) SafePaging(int page, int pageSize) =>
        (Math.Clamp(page <= 0 ? MinPage : page, MinPage, MaxPage),
         Math.Clamp(pageSize <= 0 ? DefaultPageSize : pageSize, MinPageSize, MaxPageSize));
}
