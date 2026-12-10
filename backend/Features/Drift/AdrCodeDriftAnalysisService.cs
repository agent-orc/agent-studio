using AgentStudio.Reports;
using System.Text;
using AgentStudio.Prompts;

namespace AgentStudio.Drift;

/// <summary>
/// Pure, testable assembly logic for the **ADR / Code Drift** action -
/// the named producer that compares the architecture decisions archive and
/// the architecture documentation against the current source tree, schema
/// set, and recent task evidence.
/// </summary>
/// <remarks>
/// <para>
/// Three pure steps mirror <see cref="RoadmapAlignmentReviewService"/> so
/// each piece is covered by its own test and the action stays read-only:
/// </para>
/// <list type="number">
///   <item><description><see cref="SelectScope"/> walks the ADR archive,
///   architecture notes, the source-tree top level, the per-module split
///   under <c>backend/Services</c> and <c>frontend/src</c>, the schema set,
///   and recent task evidence. No agent calls happen here; the result is a
///   plain data record the prompt template renders against.</description></item>
///   <item><description><see cref="BuildPrompt"/> renders the runtime prompt
///   template with the assembled scope. The template lives at
///   <c>prompts/runtime/adr-code-drift.md</c> so the wording is editable
///   without recompiling the backend.</description></item>
///   <item><description><see cref="TryParseAgentResponse"/> extracts the
///   structured JSON sidecar from the agent's free-form Markdown reply with
///   explicit Structured / Unstructured / MalformedJson fallbacks. A failed
///   parse never hides the Markdown body.</description></item>
/// </list>
/// <para>
/// The action is analysis, not code editing. It produces a
/// <see cref="DriftReport"/> and proposes follow-up tasks; it never writes
/// ADRs, never edits source files, never moves jobs between lanes, and never
/// treats the score as an architecture decision in itself.
/// </para>
/// </remarks>
public sealed class AdrCodeDriftAnalysisService()
    : DriftAnalysisService<AdrCodeDriftScope>(AdrCodeDriftAnalysisService.Topic, DriftDimensionType.Architecture,
        "Agent reply was empty; no structured drift analysis available.")
{
    /// <summary>Topic slug used to label the report and tag follow-ups.</summary>
    public const string Topic = "adr-code-drift";

    /// <summary>How many recent jobs to surface as evidence pointers.</summary>
    public const int RecentTaskLimit = 8;

    /// <summary>
    /// Lanes the action samples for "recent task evidence". Limits to
    /// already-reviewed lanes so the prompt does not pull in active
    /// in-flight work as evidence for drift it has not yet produced.
    /// </summary>
    public static readonly IReadOnlyList<string> RecentTaskLanes = new[]
    {
        TaskStates.HumanReview,
        TaskStates.Completed,
    };

    /// <summary>
    /// Walks the project lane folders for recent task evidence and the repo
    /// root for ADRs, architecture notes, source-tree structure, module
    /// boundaries, and the schema set. Returns a typed scope record the
    /// prompt template will render against.
    /// </summary>
    /// <param name="project">Project name as it appears in the watch path catalogue.</param>
    /// <param name="projectRoot">Filesystem root that contains lane folders.</param>
    /// <param name="repoRoot">Source repository root (the dev checkout).</param>
    /// <param name="driftStore">Optional drift-report store. When supplied, the most
    /// recent <see cref="RecentReportLimit"/> drift reports are surfaced as evidence
    /// pointers so the agent can build on prior runs rather than restart.</param>
    /// <param name="analysisStore">Optional analysis-report store. Used to
    /// surface the most recent generic analysis reports next to drift
    /// reports.</param>
    /// <param name="workspaceRoot">Workspace root used by both stores.</param>
    /// <param name="now">Wall-clock for the scope record. Injected so tests can
    /// pin a deterministic timestamp.</param>
    public AdrCodeDriftScope SelectScope(
        string project,
        string projectRoot,
        string repoRoot,
        ReportStore<DriftReport>? driftStore = null,
        ReportStore<AnalysisReport>? analysisStore = null,
        string? workspaceRoot = null,
        DateTime? now = null)
    {
        ValidateScopeRoots(project, projectRoot, repoRoot);

        var docs = BuildDocList(repoRoot);
        var sourceTree = BuildSourceTree(repoRoot);
        var moduleBoundaries = BuildModuleBoundaries(repoRoot);
        var schemas = BuildSchemaList(repoRoot);
        var recentTasks = ReadRecentTasks(projectRoot, RecentTaskLanes, RecentTaskLimit);
        var recentDrift = LookupRecentReports(driftStore, workspaceRoot, project, static _ => "drift");
        var recentAnalysis = LookupRecentReports(analysisStore, workspaceRoot, project, static report => report.Topic);

        return new AdrCodeDriftScope
        {
            Project = project,
            ProjectRoot = projectRoot,
            RepoRoot = repoRoot,
            Docs = docs,
            SourceTree = sourceTree,
            ModuleBoundaries = moduleBoundaries,
            Schemas = schemas,
            RecentTasks = recentTasks,
            RecentDriftReports = recentDrift,
            RecentAnalysisReports = recentAnalysis,
            CapturedAt = now ?? DateTime.UtcNow,
        };
    }

    protected override void AddPromptValues(AdrCodeDriftScope scope, Dictionary<string, string?> values)
    {
        values["doc_list"] = RenderRefList(scope.Docs);
        values["source_tree"] = RenderRefList(scope.SourceTree);
        values["module_boundaries"] = RenderRefList(scope.ModuleBoundaries);
        values["schema_list"] = RenderRefList(scope.Schemas);
        values["recent_tasks"] = RenderTasks(scope.RecentTasks);
    }

    // ------------------------------------------------------------------
    // Scope assembly
    // ------------------------------------------------------------------

    private static IReadOnlyList<DriftRef> BuildDocList(string repoRoot)
    {
        var docs = new List<DriftRef>();
        AddIfExists(docs, repoRoot, "docs/system/architecture/decisions/adr-archive.md", "Architecture decisions (ADR archive)");
        AddIfExists(docs, repoRoot, "docs/quality/design-principles.md", "Design principles");
        AddIfExists(docs, repoRoot, "ROADMAP.md", "ROADMAP");
        AddIfExists(docs, repoRoot, "README.md", "README");
        AddIfExists(docs, repoRoot, "AGENTS.md", "AGENTS");
        AddIfExists(docs, repoRoot, "docs/system/contracts/agent-task.md", "Agent task contract");
        AddIfExists(docs, repoRoot, "docs/concepts/skills-architecture.md", "Skills architecture");
        AddIfExists(docs, repoRoot, "docs/system/contracts/protocol-style.md", "Protocol & image style");
        AddIfExists(docs, repoRoot, "docs/system/contracts/filesystem.md", "Filesystem contract");
        AddIfExists(docs, repoRoot, "docs/system/reports/analysis-reports.md", "Analysis reports contract");
        return docs;
    }

    /// <summary>
    /// Lists the top-level source folders so the agent can see the actual
    /// shape of the tree before drilling in. Hidden / build folders are
    /// skipped: <c>.git</c>, <c>.vs</c>, <c>node_modules</c>, <c>bin</c>,
    /// <c>obj</c>, <c>dist</c>, <c>test-results</c>, <c>.angular</c>.
    /// </summary>
    private static IReadOnlyList<DriftRef> BuildSourceTree(string repoRoot)
    {
        if (!Directory.Exists(repoRoot)) return Array.Empty<DriftRef>();
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".vs", ".idea", ".github", ".angular", ".vscode",
            "node_modules", "bin", "obj", "dist", "test-results", "logs",
        };
        var entries = new List<DriftRef>();
        foreach (var dir in Directory.EnumerateDirectories(repoRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (skip.Contains(name)) continue;
            entries.Add(new DriftRef(name + "/", $"Top-level folder: {name}"));
        }
        return entries;
    }

    /// <summary>
    /// Lists the per-module subfolders under <c>backend/Services/</c>. These
    /// are the runtime module boundaries the ADR archive most often calls
    /// out (Task Access, CLI, Runner, Supervisor, Analysis, Drift, ...).
    /// </summary>
    private static IReadOnlyList<DriftRef> BuildModuleBoundaries(string repoRoot)
    {
        var backendServices = Path.Combine(repoRoot, "backend", "Services");
        if (!Directory.Exists(backendServices)) return Array.Empty<DriftRef>();

        var entries = new List<DriftRef>();
        foreach (var dir in Directory.EnumerateDirectories(backendServices).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            entries.Add(new DriftRef(
                Path: $"backend/Services/{name}/",
                Label: $"Backend module: {name}"));
        }
        return entries;
    }

    private static IReadOnlyList<DriftRef> BuildSchemaList(string repoRoot)
    {
        var schemaDir = Path.Combine(repoRoot, "docs", "app", "schemas");
        if (!Directory.Exists(schemaDir)) return Array.Empty<DriftRef>();

        var entries = new List<DriftRef>();
        foreach (var file in Directory.EnumerateFiles(schemaDir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            entries.Add(new DriftRef(
                Path: $"docs/app/schemas/{name}",
                Label: name));
        }
        return entries;
    }

    protected override IReadOnlyList<string> BuildSourceRefs(AdrCodeDriftScope scope)
    {
        var refs = new List<string>(capacity: 64);
        foreach (var d in scope.Docs) refs.Add(d.Path);
        foreach (var t in scope.SourceTree) refs.Add(t.Path);
        foreach (var m in scope.ModuleBoundaries) refs.Add(m.Path);
        foreach (var s in scope.Schemas) refs.Add(s.Path);
        foreach (var r in scope.RecentTasks) refs.Add($"{scope.Project}/{r.Lane}/{r.JobId}");
        foreach (var p in scope.RecentDriftReports) refs.Add($"drift:{p.ReportId}");
        foreach (var p in scope.RecentAnalysisReports) refs.Add($"analysis:{p.ReportId}");
        return refs;
    }

    protected override IReadOnlyList<string> BuildEvidenceRefSnapshot(AdrCodeDriftScope scope)
    {
        // Subset of source refs kept to a small, scannable list so the
        // synthesised "no finding" or "evidence only" dimension still cites
        // concrete paths the user can click into.
        var refs = new List<string>(capacity: 8);
        if (scope.Docs.Count > 0) refs.Add(scope.Docs[0].Path);
        foreach (var d in scope.Docs.Skip(1).Take(3)) refs.Add(d.Path);
        if (scope.ModuleBoundaries.Count > 0) refs.Add(scope.ModuleBoundaries[0].Path);
        return refs;
    }

    // ------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------


}

/// <summary>
/// Snapshot of the ADR + architecture-doc + source-tree + schema + recent-task
/// evidence the action gathered before talking to the agent.
/// </summary>
public sealed class AdrCodeDriftScope : DriftAnalysisScope
{
    public required IReadOnlyList<DriftRef> Docs { get; init; }
    public required IReadOnlyList<DriftRef> SourceTree { get; init; }
    public required IReadOnlyList<DriftRef> ModuleBoundaries { get; init; }
    public required IReadOnlyList<DriftRef> Schemas { get; init; }
    public required IReadOnlyList<DriftTaskRef> RecentTasks { get; init; }
}
