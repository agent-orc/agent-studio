using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Tasks;

namespace AgentStudio.Pipeline;

/// <summary>
/// Reads receipts, lane events and batch facts for the gate-economics view.
/// The full scan is cached briefly per window and visible project set, so
/// several open Ops views share one scan instead of one each per poll.
/// </summary>
public sealed class GateEconomicsProjection
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private readonly TaskScannerService _scanner;
    private readonly ProjectRegistry _registry;
    private readonly BatchGateStore _batches;
    private readonly TimeProvider _time;
    private readonly PostMergeRunStore _postMerge;
    private readonly object _sync = new();
    private readonly Dictionary<string, GateEconomicsResponse> _cache = new(StringComparer.Ordinal);

    public GateEconomicsProjection(TaskScannerService scanner, ProjectRegistry registry,
        BatchGateStore batches, TimeProvider time, PostMergeRunStore postMerge)
    {
        _scanner = scanner;
        _registry = registry;
        _batches = batches;
        _time = time;
        _postMerge = postMerge;
    }

    /// <summary>
    /// The rows visible under <paramref name="allowed"/> (null: every project).
    /// Null when a scoped caller is a member of no listed project.
    /// </summary>
    public GateEconomicsResponse? Read(string window, Func<string, bool>? allowed)
    {
        var now = _time.GetUtcNow();
        var (jobs, registered, names) = Visible(allowed);
        if (allowed is not null && names.Length == 0) return null;

        var key = window + "\n" + string.Join("\n", names);
        lock (_sync)
        {
            foreach (var expired in _cache.Where(entry => now - entry.Value.AsOfUtc >= CacheLifetime)
                         .Select(entry => entry.Key).ToArray())
                _cache.Remove(expired);
            if (_cache.TryGetValue(key, out var cached)) return ForCaller(cached, allowed);
        }

        var since = now.AddDays(window == "30d" ? -30 : -7);
        var cache = new GateResultCache();
        var projects = names.Select(name =>
        {
            var record = registered.FirstOrDefault(project => string.Equals(project.DisplayName, name,
                StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> folders = jobs.Where(job => string.Equals(job.ProjectName, name,
                StringComparison.OrdinalIgnoreCase)).Select(job => job.FolderPath).ToArray();
            return (name, folders, cache.Report(name), record?.ShortCode, record?.Color);
        }).ToArray();
        var executions = _batches.ListAllExecutions()
            .Where(fact => fact.CompletedAtUtc >= since && fact.CompletedAtUtc <= now
                && names.Contains(fact.Project, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var batchSamples = executions
            .Where(fact => fact.BatchId is not null && fact.BatchRunId is not null)
            .Select(fact => new BatchGateMetric(fact.Project, Members(fact), fact,
                Published(fact.BatchId!, fact.BatchRunId!), HasParentBatch(fact.BatchId!)))
            .ToArray();
        // Per-task fallback gates and base verdicts cost a full suite each but
        // gate no batch run; the baseline attributes them separately.
        var gateFacts = executions.Where(fact => fact.BatchRunId is null).ToArray();
        var rows = GateEconomicsEndpoints.Rows(projects, batchSamples, since, now, allowed: null, gateFacts).ToArray();
        var states = registered.Where(project => names.Contains(project.DisplayName,
                StringComparer.OrdinalIgnoreCase)).ToDictionary(project => project.DisplayName,
            project => _postMerge.Read(project.Id), StringComparer.OrdinalIgnoreCase);
        rows = rows.Select(row => states.TryGetValue(row.Project, out var state)
            ? row with
            {
                DevelopState = state.Runs.Count == 0 && state.ActiveRun is null ? null : state.DevelopState,
                LastGreenSha = state.LastGreenSha,
                LastNightlyGuard = state.Runs.LastOrDefault(run => run.Kind == "nightly") is { } nightly
                    ? $"{nightly.Status} · {nightly.TipSha[..12]}" : null,
                Baseline = PostMergeMetrics.Decorate(row.Baseline ?? PipelineBaseline.Unknown,
                    [state], since, now),
            }
            : row).ToArray();
        rows[0] = rows[0] with
        {
            DevelopState = rows.Skip(1).Any(row => row.DevelopState == "red") ? "red"
                : rows.Skip(1).Any(row => row.DevelopState == "running") ? "running"
                : rows.Skip(1).Any(row => row.DevelopState == "green") ? "green" : null,
            Baseline = PostMergeMetrics.Decorate(rows[0].Baseline ?? PipelineBaseline.Unknown,
                states.Values.ToArray(), since, now),
        };
        var response = new GateEconomicsResponse(window, now, rows,
            BoardRead: PipelineBaselineMetrics.BoardRead(AgentStudio.Git.GitProcessTelemetry.GetStatsSnapshot(
                AgentStudio.Git.GitTelemetryAdminEndpoints.StatsWindow, _time)),
            BoardReadWindowMinutes: AgentStudio.Git.GitTelemetryAdminEndpoints.StatsWindow.TotalMinutes);
        lock (_sync) _cache[key] = response;
        return ForCaller(response, allowed);
    }

    /// <summary>
    /// The hourly lane report over the last <paramref name="hours"/> hours for
    /// the visible projects, or only <paramref name="project"/>. Null when a
    /// scoped caller is a member of no listed project; an empty row list when
    /// the named project is not visible to the caller.
    /// </summary>
    public LaneHoursResponse? ReadLaneHours(int hours, string? project, Func<string, bool>? allowed)
    {
        var now = _time.GetUtcNow();
        var (jobs, _, names) = Visible(allowed);
        if (allowed is not null && names.Length == 0) return null;
        return LaneHours(jobs.Select(job => (job.ProjectName, job.FolderPath)), names, project, hours, now);
    }

    /// <summary>Reads the lane event files of the named projects' card folders and aggregates them.</summary>
    internal static LaneHoursResponse LaneHours(IEnumerable<(string Project, string Folder)> folders,
        IReadOnlyList<string> visible, string? project, int hours, DateTimeOffset now)
    {
        var names = string.IsNullOrWhiteSpace(project) ? visible
            : visible.Where(name => string.Equals(name, project.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        var all = folders.ToArray();
        var from = IntegrationLaneHours.HourOf(now).AddHours(1 - hours);
        var projects = names.Select(name => (name, (IReadOnlyList<IntegrationLaneEvent>)all
            .Where(job => string.Equals(job.Project, name, StringComparison.OrdinalIgnoreCase))
            .Select(job => job.Folder).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(IntegrationLaneEvents.Read).ToArray()));
        return new LaneHoursResponse(now, from, hours, IntegrationLaneHours.Aggregate(projects, from, now));
    }

    private (IReadOnlyList<TaskInfo> Jobs, ProjectRecord[] Registered, string[] Names) Visible(Func<string, bool>? allowed)
    {
        var jobs = _scanner.ScanAllJobsWithArchive();
        var registered = _registry.List().Where(project => !project.Archived).ToArray();
        var names = registered.Select(project => project.DisplayName)
            .Concat(jobs.Select(job => job.ProjectName))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => allowed is null || allowed(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (jobs, registered, names);
    }

    // Cache evidence, then redact for each caller. Equal visible project lists
    // need not imply equal access to an archived or unlisted holding project.
    internal static GateEconomicsResponse ForCaller(GateEconomicsResponse response, Func<string, bool>? allowed)
        => allowed is null ? response : response with
        {
            Rows = response.Rows.Select(row => row.GateHoldingProject is { } holder && !allowed(holder)
                ? row with { GateHoldingProject = GateEconomicsEndpoints.OtherProject } : row).ToArray(),
        };

    private int Members(BatchGateExecutionFact fact)
    {
        if (fact.MemberKeys is not null) return fact.MemberKeys.Distinct(StringComparer.Ordinal).Count();
        // Older facts have no run membership. Count only durable releases for
        // this exact run; manifest membership includes ejected/deferred cards.
        try
        {
            return _batches.ReadManifest(fact.BatchId!).Members.Count(member =>
                _batches.TryReadMember(fact.BatchId!, member.TaskKey, fact.BatchRunId!) is { } record
                && record.BatchRunId == fact.BatchRunId);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            SilentCatch.Note(ex, "GateEconomics: batch manifest unavailable");
            return 0;
        }
    }

    private bool HasParentBatch(string batchId)
    {
        try
        {
            return _batches.ReadManifest(batchId).ParentBatchId is not null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            SilentCatch.Note(ex, "GateEconomics: batch manifest unavailable");
            return false;
        }
    }

    private bool Published(string batchId, string batchRunId)
    {
        try
        {
            return string.Equals(_batches.ReadPublication(batchId)?.BatchRunId, batchRunId,
                StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            SilentCatch.Note(ex, "GateEconomics: batch publication unavailable");
            return false;
        }
    }
}
