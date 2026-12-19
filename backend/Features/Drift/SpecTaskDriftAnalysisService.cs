using AgentStudio.Reports;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Prompts;

namespace AgentStudio.Drift;

/// <summary>
/// Pure, testable assembly logic for the **Spec / Task / Job Drift** action -
/// the named producer that compares specifications, task prompts, queued and
/// in-flight jobs, completed evidence, and prior analysis reports to find
/// where work is diverging from intent.
/// </summary>
/// <remarks>
/// <para>
/// Three pure steps mirror <see cref="AdrCodeDriftAnalysisService"/> and
/// <see cref="DocsMarketingDriftAnalysisService"/> so each piece is covered by
/// its own test and the action stays read-only:
/// </para>
/// <list type="number">
///   <item><description><see cref="SelectScope"/> walks the spec / planning
///   doc set, the active queue lanes (1-preparation through 5-human-review),
///   the recent-completed lane, and recent drift / analysis reports.
///   It also captures one short prompt excerpt per active job so the agent
///   can spot duplicates, contradictions, and missing-context prompts without
///   having to re-read every prompt.md.</description></item>
///   <item><description><see cref="BuildPrompt"/> renders the runtime prompt
///   template at <c>prompts/runtime/spec-task-job-drift.md</c>.</description></item>
///   <item><description><see cref="TryParseAgentResponse"/> extracts the
///   structured JSON sidecar from the agent's free-form Markdown reply with
///   explicit Structured / Unstructured / MalformedJson fallbacks. A failed
///   parse never hides the Markdown body.</description></item>
/// </list>
/// <para>
/// The action is analysis, not state mutation. It produces a
/// <see cref="DriftReport"/> and proposes follow-up tasks; it never edits a
/// task prompt, never moves a job between lanes, and never relaxes the "one
/// active coding task per project" boundary.
/// </para>
/// </remarks>
public sealed class SpecTaskDriftAnalysisService()
    : DriftAnalysisService<SpecTaskJobDriftScope>(SpecTaskDriftAnalysisService.Topic, DriftDimensionType.TaskJob,
        "Agent reply was empty; no structured spec / task / job drift analysis available.")
{
    /// <summary>Topic slug used to label the report and tag follow-ups.</summary>
    public const string Topic = "spec-task-job-drift";

    /// <summary>How many active jobs per lane to surface in the prompt.</summary>
    public const int QueueJobsPerLaneLimit = 20;

    /// <summary>How many recent completed jobs to surface.</summary>
    public const int RecentCompletedLimit = 12;

    /// <summary>How many characters of <c>prompt.md</c> to inline per job. The
    /// excerpt is large enough for the agent to spot duplicates and missing
    /// context, but capped so a single task with a giant prompt cannot crowd
    /// out the rest of the queue.</summary>
    public const int PromptExcerptLimit = 600;

    /// <summary>Lanes representing active work. Spec / Task / Job drift pays
    /// attention to the full active pipeline because the question "do these
    /// queued tasks still match intent" requires looking at preparation and
    /// in-flight work, not just completed evidence.</summary>
    public static readonly IReadOnlyList<string> ActiveLanes = new[]
    {
        TaskStates.Preparation,
        TaskStates.OrchestratorPrep,
        TaskStates.Ready,
        TaskStates.Progress,
        TaskStates.AutoReview,
        TaskStates.HumanReview,
    };

    /// <summary>Lane sampled for recently shipped evidence (used to spot
    /// completed work that contradicts the current backlog).</summary>
    public const string RecentCompletedLane = TaskStates.Completed;

    /// <summary>Walks the spec / planning doc set, the active queue lanes,
    /// the recent-completed lane, and recent drift / analysis reports.
    /// Returns a typed scope record the prompt template renders against.</summary>
    /// <param name="project">Project name as it appears in the watch path catalogue.</param>
    /// <param name="projectRoot">Filesystem root that contains lane folders.</param>
    /// <param name="repoRoot">Source repository root (the dev checkout).</param>
    /// <param name="driftStore">Optional drift-report store; surfaces recent
    /// reports as evidence pointers.</param>
    /// <param name="analysisStore">Optional analysis-report store.</param>
    /// <param name="workspaceRoot">Workspace root used by both stores.</param>
    /// <param name="now">Wall-clock for the scope record.</param>
    public SpecTaskJobDriftScope SelectScope(
        string project,
        string projectRoot,
        string repoRoot,
        ReportStore<DriftReport>? driftStore = null,
        ReportStore<AnalysisReport>? analysisStore = null,
        string? workspaceRoot = null,
        DateTime? now = null)
    {
        ValidateScopeRoots(project, projectRoot, repoRoot);

        var specDocs = BuildSpecDocList(repoRoot);
        var activeJobs = BuildActiveJobs(projectRoot);
        var recentCompleted = ReadRecentTasks(projectRoot, new[] { RecentCompletedLane }, RecentCompletedLimit);
        var duplicateCandidates = DetectDuplicateTaskCandidates(activeJobs);
        var recentDrift = LookupRecentReports(driftStore, workspaceRoot, project, static _ => "drift");
        var recentAnalysis = LookupRecentReports(analysisStore, workspaceRoot, project, static report => report.Topic);

        return new SpecTaskJobDriftScope
        {
            Project = project,
            ProjectRoot = projectRoot,
            RepoRoot = repoRoot,
            SpecDocs = specDocs,
            ActiveJobs = activeJobs,
            RecentCompleted = recentCompleted,
            DuplicateCandidates = duplicateCandidates,
            RecentDriftReports = recentDrift,
            RecentAnalysisReports = recentAnalysis,
            CapturedAt = now ?? DateTime.UtcNow,
        };
    }

    protected override void AddPromptValues(SpecTaskJobDriftScope scope, Dictionary<string, string?> values)
    {
        values["spec_docs"] = RenderRefList(scope.SpecDocs);
        values["active_jobs"] = RenderActiveJobs(scope.ActiveJobs);
        values["recent_completed"] = RenderTasks(scope.RecentCompleted, "(no recent completed tasks)");
        values["duplicate_candidates"] = RenderDuplicates(scope.DuplicateCandidates);
    }

    /// <summary>
    /// Detects pairs of active jobs that look like duplicates by token-overlap
    /// on the slug and the title. The result is a *hint* surfaced to the
    /// agent in the prompt; the agent makes the final call. Exposed as a
    /// public hook so a test can pin the heuristic.
    /// </summary>
    public static IReadOnlyList<DuplicateTaskPair> DetectDuplicateTaskCandidates(
        IReadOnlyList<ActiveJobRef> jobs,
        double overlapThreshold = 0.6)
    {
        if (jobs is null || jobs.Count < 2) return Array.Empty<DuplicateTaskPair>();

        var tokens = jobs
            .Select(j => (Job: j, Tokens: Tokenize(j.JobId + " " + j.Title)))
            .Where(t => t.Tokens.Count > 0)
            .ToArray();

        var pairs = new List<DuplicateTaskPair>();
        for (int i = 0; i < tokens.Length; i++)
        {
            for (int j = i + 1; j < tokens.Length; j++)
            {
                var a = tokens[i];
                var b = tokens[j];
                if (a.Job.JobId == b.Job.JobId) continue;

                var overlap = JaccardOverlap(a.Tokens, b.Tokens);
                if (overlap >= overlapThreshold)
                {
                    pairs.Add(new DuplicateTaskPair(
                        LeftLane: a.Job.Lane,
                        LeftJobId: a.Job.JobId,
                        RightLane: b.Job.Lane,
                        RightJobId: b.Job.JobId,
                        Overlap: Math.Round(overlap, 3)));
                }
            }
        }

        return pairs
            .OrderByDescending(p => p.Overlap)
            .ToArray();
    }

    private static HashSet<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+")
            .Where(t => t.Length >= 3)
            .ToArray();
        return new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
    }

    private static double JaccardOverlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var intersect = a.Intersect(b, StringComparer.OrdinalIgnoreCase).Count();
        var union = a.Count + b.Count - intersect;
        return union == 0 ? 0 : (double)intersect / union;
    }

    // ------------------------------------------------------------------
    // Scope assembly
    // ------------------------------------------------------------------

    private static IReadOnlyList<DriftRef> BuildSpecDocList(string repoRoot)
    {
        var docs = new List<DriftRef>();
        AddIfExists(docs, repoRoot, "ROADMAP.md", "ROADMAP");
        AddIfExists(docs, repoRoot, "README.md", "README");
        AddIfExists(docs, repoRoot, "AGENTS.md", "AGENTS");
        AddIfExists(docs, repoRoot, "docs/quality/design-principles.md", "Design principles");
        AddIfExists(docs, repoRoot, "docs/system/contracts/agent-task.md", "Agent task contract");
        AddIfExists(docs, repoRoot, "docs/system/contracts/filesystem.md", "Filesystem contract");
        AddIfExists(docs, repoRoot, "docs/system/architecture/decisions/adr-archive.md", "Architecture decisions (ADR archive)");

        // Mockups carry per-project specs. After the 2026-07 docs migration
        // standalone mockups live under docs/concepts/mockups/ (loose HTML or
        // nested subfolders) and the active families were promoted to
        // top-level docs/concepts/<family>/ folders.
        var mockups = Path.Combine(repoRoot, "docs", "concepts", "mockups");
        if (Directory.Exists(mockups))
        {
            foreach (var file in Directory.EnumerateFiles(mockups, "*.html").OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                docs.Add(new DriftRef($"docs/concepts/mockups/{name}", $"Mockup / spec: {Path.GetFileNameWithoutExtension(file)}"));
            }
            foreach (var dir in Directory.EnumerateDirectories(mockups).OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                docs.Add(new DriftRef($"docs/concepts/mockups/{name}/", $"Mockup / spec: {name}"));
            }
        }

        foreach (var family in PromotedMockupFamilies)
        {
            if (Directory.Exists(Path.Combine(repoRoot, "docs", "concepts", family)))
                docs.Add(new DriftRef($"docs/concepts/{family}/", $"Mockup / spec: {family}"));
        }

        return docs;
    }

    // Active mockup families promoted to top-level concept folders during the
    // 2026-07 docs migration (former docs/mockups/<family>/ -> docs/concepts/<family>/).
    private static readonly string[] PromotedMockupFamilies =
    {
        "project-urls",
        "project-overview-dashboard",
        "task-processing-pipeline",
        "task-detail-header-state-actions",
    };

    private static IReadOnlyList<ActiveJobRef> BuildActiveJobs(string projectRoot)
    {
        var jobs = new List<ActiveJobRef>();
        foreach (var lane in ActiveLanes)
        {
            var laneDir = Path.Combine(projectRoot, lane);
            if (!Directory.Exists(laneDir)) continue;

            int countInLane = 0;
            foreach (var dir in Directory.EnumerateDirectories(laneDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (countInLane >= QueueJobsPerLaneLimit) break;
                var entry = ReadActiveJobRef(dir, lane);
                if (entry is null) continue;
                jobs.Add(entry);
                countInLane++;
            }
        }
        return jobs;
    }

    private static ActiveJobRef? ReadActiveJobRef(string dir, string lane)
    {
        var task = ReadTaskRef(dir, lane);
        if (task is null) return null;

        var promptExcerpt = ReadPromptExcerpt(dir);
        var hasStatus = File.Exists(Path.Combine(dir, "status.md"));
        var hasLogs = Directory.Exists(Path.Combine(dir, "logs"));

        return new ActiveJobRef(task.JobId, task.Title, lane, task.LastWriteUtc, promptExcerpt, hasStatus, hasLogs);
    }

    private static string? ReadPromptExcerpt(string dir)
    {
        var prompt = Path.Combine(dir, "prompt.md");
        if (!File.Exists(prompt)) return null;
        try
        {
            var text = File.ReadAllText(prompt);
            text = text.Replace("\r\n", "\n");
            if (text.Length > PromptExcerptLimit)
                text = text[..PromptExcerptLimit] + "...";
            return text.Trim();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    protected override IReadOnlyList<string> BuildSourceRefs(SpecTaskJobDriftScope scope)
    {
        var refs = new List<string>(capacity: 64);
        foreach (var d in scope.SpecDocs) refs.Add(d.Path);
        foreach (var j in scope.ActiveJobs) refs.Add($"{scope.Project}/{j.Lane}/{j.JobId}");
        foreach (var j in scope.RecentCompleted) refs.Add($"{scope.Project}/{j.Lane}/{j.JobId}");
        foreach (var p in scope.RecentDriftReports) refs.Add($"drift:{p.ReportId}");
        foreach (var p in scope.RecentAnalysisReports) refs.Add($"analysis:{p.ReportId}");
        return refs;
    }

    protected override IReadOnlyList<string> BuildEvidenceRefSnapshot(SpecTaskJobDriftScope scope)
    {
        var refs = new List<string>(capacity: 8);
        if (scope.SpecDocs.Count > 0) refs.Add(scope.SpecDocs[0].Path);
        foreach (var d in scope.SpecDocs.Skip(1).Take(2)) refs.Add(d.Path);
        if (scope.ActiveJobs.Count > 0)
            refs.Add($"{scope.Project}/{scope.ActiveJobs[0].Lane}/{scope.ActiveJobs[0].JobId}");
        return refs;
    }

    // ------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------

    private static string RenderActiveJobs(IReadOnlyList<ActiveJobRef> jobs)
    {
        if (jobs.Count == 0) return "(no active queue jobs)";
        var sb = new StringBuilder();
        foreach (var t in jobs)
        {
            sb.Append("- `").Append(t.Lane).Append('/').Append(t.JobId).Append("` - ")
                .Append(t.Title);
            var tags = new List<string>();
            if (t.HasStatus) tags.Add("status.md");
            if (t.HasLogs) tags.Add("logs/");
            if (tags.Count > 0)
            {
                sb.Append(" _(");
                sb.Append(string.Join(", ", tags));
                sb.Append(")_");
            }
            sb.AppendLf();
            if (!string.IsNullOrWhiteSpace(t.PromptExcerpt))
            {
                var excerpt = t.PromptExcerpt!
                    .Replace("\n", " ")
                    .Replace("\r", " ");
                if (excerpt.Length > PromptExcerptLimit)
                    excerpt = excerpt[..PromptExcerptLimit] + "...";
                sb.Append("    > ").AppendLf(excerpt);
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string RenderDuplicates(IReadOnlyList<DuplicateTaskPair> pairs)
    {
        if (pairs.Count == 0) return "(no duplicate candidates flagged by the slug / title heuristic)";
        var sb = new StringBuilder();
        foreach (var p in pairs)
        {
            sb.Append("- `").Append(p.LeftLane).Append('/').Append(p.LeftJobId).Append('`')
                .Append(" vs `").Append(p.RightLane).Append('/').Append(p.RightJobId).Append("` ")
                .Append("(token overlap ").Append(p.Overlap.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).AppendLf(")");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Active-queue job entry. Carries the prompt excerpt and a couple
    /// of "evidence on disk" booleans so the agent can decide where to drill
    /// without re-listing the folder.</summary>
    public sealed record ActiveJobRef(
        string JobId,
        string Title,
        string Lane,
        DateTime? LastWriteUtc,
        string? PromptExcerpt,
        bool HasStatus,
        bool HasLogs);

    /// <summary>One pair of active jobs whose slug + title token sets overlap
    /// above the heuristic threshold. The agent confirms or dismisses; the
    /// host only flags.</summary>
    public sealed record DuplicateTaskPair(
        string LeftLane,
        string LeftJobId,
        string RightLane,
        string RightJobId,
        double Overlap);
}


/// <summary>Snapshot of the spec-doc + active-queue + recent-completed +
/// duplicate-candidate evidence the action gathered before talking to the
/// agent.</summary>
public sealed class SpecTaskJobDriftScope : DriftAnalysisScope
{
    public required IReadOnlyList<DriftRef> SpecDocs { get; init; }
    public required IReadOnlyList<SpecTaskDriftAnalysisService.ActiveJobRef> ActiveJobs { get; init; }
    public required IReadOnlyList<DriftTaskRef> RecentCompleted { get; init; }
    public required IReadOnlyList<SpecTaskDriftAnalysisService.DuplicateTaskPair> DuplicateCandidates { get; init; }
}
