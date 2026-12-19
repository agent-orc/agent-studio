using AgentStudio.Reports;
using System.Text;
using AgentStudio.Prompts;

namespace AgentStudio.Drift;

/// <summary>
/// Pure, testable assembly logic for the **Docs / Marketing Drift** action -
/// the named producer that compares README, ROADMAP, AGENTS, project docs,
/// and marketing / website-planning material against actual product behavior
/// and the current queued work.
/// </summary>
/// <remarks>
/// <para>
/// Three pure steps mirror <see cref="AdrCodeDriftAnalysisService"/> so each
/// piece is covered by its own test and the action stays read-only:
/// </para>
/// <list type="number">
///   <item><description><see cref="SelectScope"/> walks README / ROADMAP /
///   AGENTS / ADR index / design-principles, the mockup doc set, the current
///   queue lanes, recent completed evidence, the optional marketing
///   repository (when configured), and recent drift / analysis reports. No
///   agent calls happen here.</description></item>
///   <item><description><see cref="BuildPrompt"/> renders the runtime prompt
///   template with the assembled scope. The template lives at
///   <c>prompts/runtime/docs-marketing-drift.md</c> so the wording is
///   editable without recompiling the backend.</description></item>
///   <item><description><see cref="TryParseAgentResponse"/> extracts the
///   structured JSON sidecar from the agent's free-form Markdown reply with
///   explicit Structured / Unstructured / MalformedJson fallbacks. A failed
///   parse never hides the Markdown body.</description></item>
/// </list>
/// <para>
/// The action is analysis, not editing. It produces a
/// <see cref="DriftReport"/> and proposes follow-up tasks; it never edits
/// README, AGENTS, ROADMAP, marketing docs, or job folders. The marketing
/// repository path is never hardcoded: callers pass it explicitly so a
/// missing or unconfigured external repo is a normal scope state rather
/// than a crash.
/// </para>
/// </remarks>
public sealed class DocsMarketingDriftAnalysisService()
    : DriftAnalysisService<DocsMarketingDriftScope>(DocsMarketingDriftAnalysisService.Topic, DriftDimensionType.Documentation,
        "Agent reply was empty; no structured docs / marketing drift analysis available.")
{
    /// <summary>Topic slug used to label the report and tag follow-ups.</summary>
    public const string Topic = "docs-marketing-drift";

    /// <summary>How many recent jobs to surface as evidence pointers per lane bucket.</summary>
    public const int QueueJobsPerLaneLimit = 12;

    /// <summary>How many recent completed jobs to surface.</summary>
    public const int RecentCompletedLimit = 8;

    /// <summary>How many marketing docs to surface in the prompt (cap so a
    /// large external repository does not flood the rendered prompt).</summary>
    public const int MarketingDocLimit = 40;

    /// <summary>Lanes representing the current queue. The action asks "do
    /// the docs match what the user is about to ship", so it includes the
    /// in-flight pipeline lanes.</summary>
    public static readonly IReadOnlyList<string> QueueLanes = new[]
    {
        TaskStates.Preparation,
        TaskStates.OrchestratorPrep,
        TaskStates.Ready,
        TaskStates.Progress,
        TaskStates.AutoReview,
        TaskStates.HumanReview,
    };

    /// <summary>Lane sampled for recently shipped evidence.</summary>
    public const string RecentCompletedLane = TaskStates.Completed;

    /// <summary>Walks the canonical doc set, the mockup folders, the current
    /// queue, the recent-completed lane, and (when configured) the external
    /// marketing repository. Returns a typed scope record the prompt template
    /// renders against.</summary>
    /// <param name="project">Project name as it appears in the watch path catalogue.</param>
    /// <param name="projectRoot">Filesystem root that contains lane folders.</param>
    /// <param name="repoRoot">Source repository root (the dev checkout).</param>
    /// <param name="marketingRepoRoot">Optional path to the marketing /
    /// website-planning repository. <c>null</c> or whitespace means "not
    /// configured" - the scope records the absence and the prompt renders
    /// it explicitly so the agent does not invent claims.</param>
    /// <param name="driftStore">Optional drift-report store; surfaces recent
    /// reports as evidence pointers.</param>
    /// <param name="analysisStore">Optional analysis-report store.</param>
    /// <param name="workspaceRoot">Workspace root used by both stores.</param>
    /// <param name="now">Wall-clock for the scope record.</param>
    public DocsMarketingDriftScope SelectScope(
        string project,
        string projectRoot,
        string repoRoot,
        string? marketingRepoRoot = null,
        ReportStore<DriftReport>? driftStore = null,
        ReportStore<AnalysisReport>? analysisStore = null,
        string? workspaceRoot = null,
        DateTime? now = null)
    {
        ValidateScopeRoots(project, projectRoot, repoRoot);

        var canonicalDocs = BuildCanonicalDocList(repoRoot);
        var mockupDocs = BuildMockupDocList(repoRoot);
        var queueJobs = BuildQueueJobs(projectRoot);
        var recentCompleted = ReadRecentTasks(projectRoot, new[] { RecentCompletedLane }, RecentCompletedLimit);
        var marketing = BuildMarketingScope(marketingRepoRoot);
        var recentDrift = LookupRecentReports(driftStore, workspaceRoot, project, static _ => "drift");
        var recentAnalysis = LookupRecentReports(analysisStore, workspaceRoot, project, static report => report.Topic);

        return new DocsMarketingDriftScope
        {
            Project = project,
            ProjectRoot = projectRoot,
            RepoRoot = repoRoot,
            CanonicalDocs = canonicalDocs,
            MockupDocs = mockupDocs,
            QueueJobs = queueJobs,
            RecentCompleted = recentCompleted,
            Marketing = marketing,
            RecentDriftReports = recentDrift,
            RecentAnalysisReports = recentAnalysis,
            CapturedAt = now ?? DateTime.UtcNow,
        };
    }

    protected override void AddPromptValues(DocsMarketingDriftScope scope, Dictionary<string, string?> values)
    {
        values["canonical_docs"] = RenderRefList(scope.CanonicalDocs);
        values["mockup_docs"] = RenderRefList(scope.MockupDocs);
        values["queue_jobs"] = RenderQueueJobs(scope.QueueJobs);
        values["recent_completed"] = RenderTasks(scope.RecentCompleted, "(no recent completed tasks)");
        values["marketing_status"] = RenderMarketingStatus(scope.Marketing);
        values["marketing_docs"] = RenderMarketingDocs(scope.Marketing);
    }

    // ------------------------------------------------------------------
    // Scope assembly
    // ------------------------------------------------------------------

    private static IReadOnlyList<DriftRef> BuildCanonicalDocList(string repoRoot)
    {
        var docs = new List<DriftRef>();
        AddIfExists(docs, repoRoot, "README.md", "README");
        AddIfExists(docs, repoRoot, "ROADMAP.md", "ROADMAP");
        AddIfExists(docs, repoRoot, "AGENTS.md", "AGENTS");
        AddIfExists(docs, repoRoot, "docs/system/architecture/decisions/adr-archive.md", "Architecture decisions (ADR archive)");
        AddIfExists(docs, repoRoot, "docs/quality/design-principles.md", "Design principles");
        AddIfExists(docs, repoRoot, "docs/system/contracts/agent-task.md", "Agent task contract");
        AddIfExists(docs, repoRoot, "docs/concepts/skills-architecture.md", "Skills architecture");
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

    private static IReadOnlyList<DriftRef> BuildMockupDocList(string repoRoot)
    {
        var entries = new List<DriftRef>();

        // Standalone mockups now live directly under docs/concepts/mockups/ as
        // loose HTML pages (or, for future families, as nested subfolders).
        var mockupsDir = Path.Combine(repoRoot, "docs", "concepts", "mockups");
        if (Directory.Exists(mockupsDir))
        {
            foreach (var file in Directory.EnumerateFiles(mockupsDir, "*.html").OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                entries.Add(new DriftRef(
                    Path: $"docs/concepts/mockups/{name}",
                    Label: $"Mockup: {Path.GetFileNameWithoutExtension(file)}"));
            }
            foreach (var dir in Directory.EnumerateDirectories(mockupsDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                entries.Add(new DriftRef(
                    Path: $"docs/concepts/mockups/{name}/",
                    Label: $"Mockup: {name}"));
            }
        }

        // Promoted mockup families sit directly under docs/concepts/.
        foreach (var family in PromotedMockupFamilies)
        {
            if (Directory.Exists(Path.Combine(repoRoot, "docs", "concepts", family)))
                entries.Add(new DriftRef(
                    Path: $"docs/concepts/{family}/",
                    Label: $"Mockup: {family}"));
        }

        return entries;
    }

    private static IReadOnlyList<DriftTaskRef> BuildQueueJobs(string projectRoot)
    {
        var jobs = new List<DriftTaskRef>();
        foreach (var lane in QueueLanes)
        {
            var laneDir = Path.Combine(projectRoot, lane);
            if (!Directory.Exists(laneDir)) continue;

            int countInLane = 0;
            foreach (var dir in Directory.EnumerateDirectories(laneDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (countInLane >= QueueJobsPerLaneLimit) break;
                var entry = ReadTaskRef(dir, lane);
                if (entry is null) continue;
                jobs.Add(entry);
                countInLane++;
            }
        }
        return jobs;
    }

    private static MarketingScope BuildMarketingScope(string? marketingRepoRoot)
    {
        if (string.IsNullOrWhiteSpace(marketingRepoRoot))
        {
            return new MarketingScope(
                Configured: false,
                Exists: false,
                Root: null,
                Docs: Array.Empty<DriftRef>(),
                Note: "Marketing repository path not configured.");
        }

        if (!Directory.Exists(marketingRepoRoot))
        {
            return new MarketingScope(
                Configured: true,
                Exists: false,
                Root: marketingRepoRoot,
                Docs: Array.Empty<DriftRef>(),
                Note: $"Marketing repository configured but not found on disk at '{marketingRepoRoot}'.");
        }

        var docs = new List<DriftRef>();
        try
        {
            foreach (var file in Directory
                .EnumerateFiles(marketingRepoRoot, "*.md", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.Ordinal))
            {
                if (docs.Count >= MarketingDocLimit) break;
                var rel = Path.GetRelativePath(marketingRepoRoot, file).Replace('\\', '/');
                // Skip noisy sub-trees that no marketing-drift run cares about.
                if (rel.StartsWith(".git/", StringComparison.Ordinal)) continue;
                if (rel.StartsWith("node_modules/", StringComparison.Ordinal)) continue;
                docs.Add(new DriftRef(rel, rel));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new MarketingScope(
                Configured: true,
                Exists: true,
                Root: marketingRepoRoot,
                Docs: Array.Empty<DriftRef>(),
                Note: "Marketing repository is not readable; treat as unavailable.");
        }
        catch (IOException)
        {
            return new MarketingScope(
                Configured: true,
                Exists: true,
                Root: marketingRepoRoot,
                Docs: Array.Empty<DriftRef>(),
                Note: "Marketing repository scan failed; treat as unavailable.");
        }

        return new MarketingScope(
            Configured: true,
            Exists: true,
            Root: marketingRepoRoot,
            Docs: docs,
            Note: docs.Count >= MarketingDocLimit
                ? $"Listing capped at {MarketingDocLimit} files; deeper drilling left to the agent."
                : null);
    }

    protected override IReadOnlyList<string> BuildSourceRefs(DocsMarketingDriftScope scope)
    {
        var refs = new List<string>(capacity: 64);
        foreach (var d in scope.CanonicalDocs) refs.Add(d.Path);
        foreach (var d in scope.MockupDocs) refs.Add(d.Path);
        foreach (var j in scope.QueueJobs) refs.Add($"{scope.Project}/{j.Lane}/{j.JobId}");
        foreach (var j in scope.RecentCompleted) refs.Add($"{scope.Project}/{j.Lane}/{j.JobId}");
        if (scope.Marketing.Exists)
        {
            foreach (var d in scope.Marketing.Docs) refs.Add($"marketing:{d.Path}");
        }
        else if (scope.Marketing.Configured)
        {
            refs.Add("marketing:(configured-but-missing)");
        }
        else
        {
            refs.Add("marketing:(not-configured)");
        }
        foreach (var p in scope.RecentDriftReports) refs.Add($"drift:{p.ReportId}");
        foreach (var p in scope.RecentAnalysisReports) refs.Add($"analysis:{p.ReportId}");
        return refs;
    }

    protected override IReadOnlyList<string> BuildEvidenceRefSnapshot(DocsMarketingDriftScope scope)
    {
        var refs = new List<string>(capacity: 8);
        if (scope.CanonicalDocs.Count > 0) refs.Add(scope.CanonicalDocs[0].Path);
        foreach (var d in scope.CanonicalDocs.Skip(1).Take(3)) refs.Add(d.Path);
        if (scope.Marketing.Exists && scope.Marketing.Docs.Count > 0)
            refs.Add($"marketing:{scope.Marketing.Docs[0].Path}");
        return refs;
    }

    // ------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------

    private static string RenderQueueJobs(IReadOnlyList<DriftTaskRef> jobs)
    {
        if (jobs.Count == 0) return "(no queued jobs)";
        var sb = new StringBuilder();
        foreach (var t in jobs)
        {
            sb.Append("- `").Append(t.Lane).Append('/').Append(t.JobId).Append("` - ")
                .AppendLf(t.Title);
        }
        return sb.ToString().TrimEnd();
    }

    private static string RenderMarketingStatus(MarketingScope marketing)
    {
        if (!marketing.Configured)
            return "Status: **not configured**. No marketing repository path was supplied.";
        if (!marketing.Exists)
            return $"Status: **configured but missing on disk** (`{marketing.Root}`). Treat marketing claims as out of scope for this run.";
        var bodyNote = string.IsNullOrWhiteSpace(marketing.Note) ? string.Empty : $" ({marketing.Note})";
        return $"Status: **available** at `{marketing.Root}` ({marketing.Docs.Count} docs surfaced).{bodyNote}";
    }

    private static string RenderMarketingDocs(MarketingScope marketing)
    {
        if (!marketing.Configured) return "(marketing repository not configured)";
        if (!marketing.Exists) return "(marketing repository not found on disk)";
        if (marketing.Docs.Count == 0) return "(marketing repository has no Markdown files)";
        var sb = new StringBuilder();
        foreach (var d in marketing.Docs)
            sb.Append("- `").Append(d.Path).AppendLf("`");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Snapshot of the (optional) external marketing repository.
    /// <see cref="Configured"/> distinguishes "no path supplied" from
    /// <see cref="Exists"/> "path supplied but missing on disk" so the
    /// downstream prompt can render the absence explicitly rather than
    /// inventing claims.</summary>
    public sealed record MarketingScope(
        bool Configured,
        bool Exists,
        string? Root,
        IReadOnlyList<DriftRef> Docs,
        string? Note);
}


/// <summary>Snapshot of the canonical doc + mockup + queue + recent-completed +
/// optional-marketing evidence the action gathered before talking to the
/// agent.</summary>
public sealed class DocsMarketingDriftScope : DriftAnalysisScope
{
    public required IReadOnlyList<DriftRef> CanonicalDocs { get; init; }
    public required IReadOnlyList<DriftRef> MockupDocs { get; init; }
    public required IReadOnlyList<DriftTaskRef> QueueJobs { get; init; }
    public required IReadOnlyList<DriftTaskRef> RecentCompleted { get; init; }
    public required DocsMarketingDriftAnalysisService.MarketingScope Marketing { get; init; }
}
