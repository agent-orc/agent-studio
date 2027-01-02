using AgentStudio.Reports;
using System.Text;
using System.Text.Json;
using AgentStudio.Prompts;

namespace AgentStudio.Drift;

/// <summary>
/// Pure, testable assembly logic for the **Software / Architecture Drift**
/// action - the named producer that compares the documented high-level
/// architecture model against the current source tree, schemas, tests,
/// runtime signals, and recent task evidence.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors <see cref="AdrCodeDriftAnalysisService"/> in shape: scope ->
/// prompt -> parse -> report. Adds a small architecture-model frontmatter
/// reader so the action is the first in-process consumer of
/// <c>docs/app/schemas/architecture-model.schema.json</c> (per
/// <c>docs/system/architecture/model.md</c> Section 8 "Implementation status and
/// parser ownership"). The model file lives with project evidence; the
/// reader looks under the watched project's
/// <c>architecture/&lt;modelId&gt;.md</c> first, then under the workspace's
/// <c>projects/&lt;projectKey&gt;/architecture/</c> folder.
/// </para>
/// <para>
/// The analyzer enforces the schema's hard ten-element ceiling at parse
/// time. A model with more than ten elements is rejected and surfaced as a
/// Critical Architecture finding; a missing model is surfaced as a High
/// Architecture finding ("not yet defined") rather than silently producing
/// an empty marble surface.
/// </para>
/// </remarks>
public sealed class SoftwareArchitectureDriftAnalysisService()
    : DriftAnalysisService<SoftwareArchitectureDriftScope>(SoftwareArchitectureDriftAnalysisService.Topic, DriftDimensionType.Architecture,
        "Agent reply was empty; no structured architecture-drift analysis available.")
{
    /// <summary>Topic slug used to label the report and tag follow-ups.</summary>
    public const string Topic = "software-architecture-drift";

    /// <summary>How many recent jobs to surface as evidence pointers.</summary>
    public const int RecentTaskLimit = 8;

    /// <summary>Lanes the action samples for "recent task evidence".</summary>
    public static readonly IReadOnlyList<string> RecentTaskLanes = new[]
    {
        TaskStates.HumanReview,
        TaskStates.Completed,
    };

    /// <summary>
    /// Walks the architecture model file (when present), the ADR archive,
    /// architecture notes, source tree, module boundaries, schemas, test
    /// directories, and recent task evidence. Returns a typed scope record
    /// the prompt template renders against.
    /// </summary>
    /// <param name="project">Project name as it appears in the watch path catalogue.</param>
    /// <param name="projectRoot">Filesystem root that contains lane folders.</param>
    /// <param name="repoRoot">Source repository root (the dev checkout).</param>
    /// <param name="watchedProjectRoot">Optional path to the watched project's
    /// repository (where <c>architecture/&lt;modelId&gt;.md</c> normally
    /// lives). When null, the workspace fallback is used.</param>
    /// <param name="workspaceRoot">Workspace root used by the report stores
    /// and by the architecture-model fallback lookup.</param>
    /// <param name="driftStore">Optional drift-report store used to surface
    /// the most recent <see cref="RecentReportLimit"/> drift reports as
    /// evidence pointers.</param>
    /// <param name="analysisStore">Optional analysis-report store. Used to
    /// surface the most recent generic analysis reports next to drift
    /// reports.</param>
    /// <param name="now">Wall-clock for the scope record. Injected so tests
    /// can pin a deterministic timestamp.</param>
    public SoftwareArchitectureDriftScope SelectScope(
        string project,
        string projectRoot,
        string repoRoot,
        string? watchedProjectRoot = null,
        string? workspaceRoot = null,
        ReportStore<DriftReport>? driftStore = null,
        ReportStore<AnalysisReport>? analysisStore = null,
        DateTime? now = null)
    {
        ValidateScopeRoots(project, projectRoot, repoRoot);

        var (model, modelLookup) = LoadArchitectureModel(project, watchedProjectRoot, workspaceRoot);
        var docs = BuildDocList(repoRoot);
        var sourceTree = BuildSourceTree(repoRoot);
        var moduleBoundaries = BuildModuleBoundaries(repoRoot);
        var schemas = BuildSchemaList(repoRoot);
        var testDirs = BuildTestDirs(repoRoot);
        var recentTasks = ReadRecentTasks(projectRoot, RecentTaskLanes, RecentTaskLimit);
        var recentDrift = LookupRecentReports(driftStore, workspaceRoot, project, static _ => "drift");
        var recentAnalysis = LookupRecentReports(analysisStore, workspaceRoot, project, static report => report.Topic);

        return new SoftwareArchitectureDriftScope
        {
            Project = project,
            ProjectRoot = projectRoot,
            RepoRoot = repoRoot,
            ArchitectureModel = model,
            ArchitectureModelLookup = modelLookup,
            Docs = docs,
            SourceTree = sourceTree,
            ModuleBoundaries = moduleBoundaries,
            Schemas = schemas,
            TestDirs = testDirs,
            RecentTasks = recentTasks,
            RecentDriftReports = recentDrift,
            RecentAnalysisReports = recentAnalysis,
            CapturedAt = now ?? DateTime.UtcNow,
        };
    }

    protected override void AddPromptValues(SoftwareArchitectureDriftScope scope, Dictionary<string, string?> values)
    {
        values["architecture_model"] = RenderArchitectureModel(scope.ArchitectureModel, scope.ArchitectureModelLookup);
        values["doc_list"] = RenderRefList(scope.Docs);
        values["source_tree"] = RenderRefList(scope.SourceTree);
        values["module_boundaries"] = RenderRefList(scope.ModuleBoundaries);
        values["schema_list"] = RenderRefList(scope.Schemas);
        values["test_dirs"] = RenderRefList(scope.TestDirs);
        values["recent_tasks"] = RenderTasks(scope.RecentTasks);
    }

    public override DriftAnalysisParseResult TryParseAgentResponse(string? rawText)
        => ParseAgentResponse<ArchitectureAgentResponse>(
            rawText, static dto => ParseArchitectureElements(dto.ArchitectureModel?.Elements));

    protected override string HealthyDimensionSummary =>
        "No architecture drift findings reported; agent verdict is healthy.";

    protected override string EvidenceOnlyDimensionSummary =>
        "No agent narrative supplied; evidence-only scope assembled from architecture model.";

    protected override IReadOnlyList<DriftDimension> BuildDimensions(
        SoftwareArchitectureDriftScope scope, DriftAnalysisParseResult parse, bool structured)
        => scope.ArchitectureModel is null
            ? new[] { BuildMissingModelDimension(scope, scope.ArchitectureModelLookup) }
            : base.BuildDimensions(scope, parse, structured);

    protected override DriftReport CompleteReport(
        SoftwareArchitectureDriftScope scope, DriftAnalysisParseResult parse, DriftReport report)
    {
        if (scope.ArchitectureModel is null)
            return report.ScoreBand == DriftScoreBand.Healthy
                ? report with { ScoreBand = DriftScoreBand.Warn }
                : report;

        var elements = parse.Status == ReportParseStatus.Structured ? parse.ArchitectureElements : null;
        return report with { ArchitectureModel = ProjectArchitectureModel(scope.ArchitectureModel, elements) };
    }

    // ------------------------------------------------------------------
    // Architecture model lookup + parser
    // ------------------------------------------------------------------

    private static (ArchitectureModelDocument? model, ArchitectureModelLookup lookup) LoadArchitectureModel(
        string project, string? watchedProjectRoot, string? workspaceRoot)
    {
        var attempted = new List<string>();
        var rejection = (string?)null;

        // Watched project repository: architecture/<modelId>.md (preferred).
        if (!string.IsNullOrWhiteSpace(watchedProjectRoot))
        {
            var dir = Path.Combine(watchedProjectRoot, "architecture");
            attempted.Add(dir);
            var hit = TryFindAndParse(dir, ref rejection);
            if (hit.found)
                return (hit.model, new ArchitectureModelLookup(hit.path!, attempted, rejection));
        }

        // Workspace fallback: <workspace>/projects/<project>/architecture/<modelId>.md.
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var dir = Path.Combine(workspaceRoot, "projects", project, "architecture");
            attempted.Add(dir);
            var hit = TryFindAndParse(dir, ref rejection);
            if (hit.found)
                return (hit.model, new ArchitectureModelLookup(hit.path!, attempted, rejection));
        }

        return (null, new ArchitectureModelLookup(SourcePath: null, AttemptedPaths: attempted, RejectionReason: rejection));
    }

    private static (bool found, ArchitectureModelDocument? model, string? path) TryFindAndParse(
        string dir, ref string? rejection)
    {
        if (!Directory.Exists(dir)) return (false, null, null);
        foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                var (model, error) = ParseArchitectureModelFile(file);
                if (model is not null)
                    return (true, model, file);
                if (error is not null)
                    rejection ??= $"{Path.GetFileName(file)}: {error}";
            }
            catch (Exception ex)
            {
                rejection ??= $"{Path.GetFileName(file)}: {ex.Message}";
            }
        }
        return (false, null, null);
    }

    /// <summary>
    /// Reads the first YAML frontmatter block of an architecture-model
    /// Markdown file and applies the schema's hard rules: at least one and at
    /// most ten elements, kebab-case ids, required per-element fields. Returns
    /// (null, error) when the file is not a valid model.
    /// </summary>
    internal static (ArchitectureModelDocument? model, string? error) ParseArchitectureModelFile(string path)
    {
        var text = File.ReadAllText(path);
        var trimmed = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (!trimmed.StartsWith("---", StringComparison.Ordinal))
            return (null, "missing YAML frontmatter delimiter");

        var afterOpen = trimmed.AsSpan(3);
        var newline = afterOpen.IndexOf('\n');
        if (newline < 0) return (null, "frontmatter delimiter not followed by content");

        var rest = afterOpen[(newline + 1)..];
        var closeIdx = FindFrontmatterClose(rest);
        if (closeIdx < 0) return (null, "frontmatter closing delimiter not found");

        var block = rest[..closeIdx].ToString();
        try
        {
            var node = MiniYaml.Parse(block);
            if (node is not MiniYamlMap map) return (null, "frontmatter root must be a mapping");
            return BuildModelFromYaml(map, path);
        }
        catch (FormatException ex)
        {
            return (null, ex.Message);
        }
    }

    private static int FindFrontmatterClose(ReadOnlySpan<char> rest)
    {
        int idx = 0;
        while (idx < rest.Length)
        {
            int lineStart = idx;
            while (idx < rest.Length && rest[idx] != '\n') idx++;
            var line = rest[lineStart..idx];
            var trimmed = line;
            while (trimmed.Length > 0 && (trimmed[^1] == '\r' || trimmed[^1] == ' ' || trimmed[^1] == '\t'))
                trimmed = trimmed[..^1];
            if (trimmed.SequenceEqual("---".AsSpan()) || trimmed.SequenceEqual("...".AsSpan()))
                return lineStart;
            if (idx < rest.Length) idx++;
        }
        return -1;
    }

    private static (ArchitectureModelDocument? model, string? error) BuildModelFromYaml(MiniYamlMap root, string sourcePath)
    {
        string? Get(string key) => root.TryGetScalar(key, out var v) ? v : null;
        var modelId = Get("modelId");
        var title = Get("title");
        var project = Get("project");
        var updatedAt = Get("updatedAt");
        var owner = Get("owner");
        var summary = Get("summary");
        var diagramHint = Get("diagramHint");
        var schemaVersion = Get("schemaVersion");

        if (string.IsNullOrWhiteSpace(modelId)) return (null, "modelId required");
        if (string.IsNullOrWhiteSpace(title)) return (null, "title required");
        if (!IsKebabCase(modelId)) return (null, $"modelId '{modelId}' is not kebab-case");
        if (!root.TryGetSequence("elements", out var elementsSeq))
            return (null, "elements required");
        if (elementsSeq.Count == 0)
            return (null, "elements must contain at least one entry");
        if (elementsSeq.Count > MaxArchitectureElements)
            return (null, $"elements must contain at most {MaxArchitectureElements} entries (was {elementsSeq.Count})");

        var elements = new List<ArchitectureModelElement>(elementsSeq.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in elementsSeq)
        {
            if (item is not MiniYamlMap em) return (null, "elements entry must be a mapping");
            var elementId = em.TryGetScalar("elementId", out var eid) ? eid : null;
            var label = em.TryGetScalar("label", out var lbl) ? lbl : null;
            var expectedRole = em.TryGetScalar("expectedRole", out var role) ? role : null;
            if (string.IsNullOrWhiteSpace(elementId)) return (null, "element.elementId required");
            if (!IsKebabCase(elementId)) return (null, $"element.elementId '{elementId}' is not kebab-case");
            if (!seen.Add(elementId)) return (null, $"element.elementId '{elementId}' is not unique");
            if (string.IsNullOrWhiteSpace(label)) return (null, $"element {elementId} label required");
            if (string.IsNullOrWhiteSpace(expectedRole)) return (null, $"element {elementId} expectedRole required");

            em.TryGetSequenceOfStrings("ownershipBoundary", out var ownership);
            if (ownership is null || ownership.Count == 0)
                return (null, $"element {elementId} ownershipBoundary required (at least one entry)");
            em.TryGetSequenceOfStrings("guidelines", out var guidelines);
            em.TryGetSequenceOfStrings("allowedDependencies", out var allowedDeps);
            em.TryGetSequenceOfStrings("sourceRefs", out var sourceRefs);
            em.TryGetSequenceOfStrings("relevantTests", out var relTests);
            em.TryGetSequenceOfStrings("relevantSchemas", out var relSchemas);
            em.TryGetSequenceOfStrings("runtimeSignals", out var runtimeSignals);

            elements.Add(new ArchitectureModelElement(
                ElementId: elementId,
                Label: label,
                ExpectedRole: expectedRole,
                OwnershipBoundary: ownership,
                Guidelines: guidelines ?? Array.Empty<string>(),
                AllowedDependencies: allowedDeps ?? Array.Empty<string>(),
                SourceRefs: sourceRefs ?? Array.Empty<string>(),
                RelevantTests: relTests ?? Array.Empty<string>(),
                RelevantSchemas: relSchemas ?? Array.Empty<string>(),
                RuntimeSignals: runtimeSignals ?? Array.Empty<string>()));
        }

        return (new ArchitectureModelDocument(
            ModelId: modelId,
            Title: title,
            Project: project,
            UpdatedAt: updatedAt,
            Owner: owner,
            Summary: summary,
            DiagramHint: diagramHint,
            SchemaVersion: int.TryParse(schemaVersion, out var sv) ? sv : 1,
            Elements: elements,
            SourcePath: sourcePath), null);
    }

    private static bool IsKebabCase(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 64) return false;
        if (!(char.IsLower(s[0]) || char.IsDigit(s[0]))) return false;
        for (int i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (!(char.IsLower(c) || char.IsDigit(c) || c == '-')) return false;
        }
        return true;
    }

    private static DriftArchitectureModel ProjectArchitectureModel(
        ArchitectureModelDocument source,
        IReadOnlyList<SoftwareArchitectureElementParse>? elements)
    {
        var byId = elements?.ToDictionary(e => e.ElementId, StringComparer.Ordinal)
                   ?? new Dictionary<string, SoftwareArchitectureElementParse>(StringComparer.Ordinal);
        var sourceRef = source.SourcePath is null
            ? null
            : Path.GetFileName(source.SourcePath);

        var projected = new List<DriftArchitectureElement>(source.Elements.Count);
        foreach (var el in source.Elements)
        {
            byId.TryGetValue(el.ElementId, out var scored);
            var evidenceRefs = scored?.EvidenceRefs is { Count: > 0 } refs
                ? refs
                : DefaultEvidenceRefsFor(el);
            projected.Add(new DriftArchitectureElement(
                ElementId: el.ElementId,
                Label: el.Label,
                ExpectedRole: el.ExpectedRole,
                Score: scored?.Score ?? 0,
                Severity: scored?.Severity ?? ReportSeverity.Info,
                SourceCoverage: scored?.SourceCoverage ?? 0,
                Status: scored?.Status ?? DriftFindingStatus.New,
                EvidenceRefs: evidenceRefs,
                Guidelines: el.Guidelines,
                AllowedDependencies: el.AllowedDependencies,
                SourceRefs: el.SourceRefs,
                Summary: scored?.Summary,
                FollowUpTaskSuggestions: scored?.FollowUpTaskSuggestions ?? Array.Empty<string>()));
        }
        return new DriftArchitectureModel(
            ModelId: source.ModelId,
            Title: source.Title,
            Elements: projected,
            SourceRef: sourceRef);
    }

    private static IReadOnlyList<string> DefaultEvidenceRefsFor(ArchitectureModelElement el)
    {
        // Cite the element's own ownership boundaries as evidence so the
        // marble surface always points at concrete paths even when the agent
        // did not enumerate evidence for this element.
        var refs = new List<string>(capacity: 4);
        foreach (var b in el.OwnershipBoundary.Take(3)) refs.Add(b);
        if (refs.Count == 0) refs.Add(el.ElementId);
        return refs;
    }

    private DriftDimension BuildMissingModelDimension(
        SoftwareArchitectureDriftScope scope, ArchitectureModelLookup lookup)
    {
        var summary = lookup.RejectionReason is { Length: > 0 } rj
            ? $"Architecture model rejected: {rj}. Marble surface will be empty until a valid model is committed under architecture/<modelId>.md."
            : "Architecture model not yet defined for this project. Add architecture/<modelId>.md per docs/system/architecture/model.md so the marble surface can score elements.";

        var refs = new List<string>();
        foreach (var p in lookup.AttemptedPaths) refs.Add(p);
        if (refs.Count == 0) refs.Add("docs/system/architecture/model.md");

        return new DriftDimension(
            Type: DriftDimensionType.Architecture,
            Score: 0,
            Severity: ReportSeverity.High,
            Confidence: 1.0,
            SourceCoverage: 0,
            Status: DriftFindingStatus.New,
            Summary: summary,
            EvidenceRefs: refs,
            RecommendedActions: new[]
            {
                "Author an architecture/<modelId>.md per docs/system/architecture/model.md.",
                "Re-run Software / Architecture Drift after committing the model.",
            });
    }

    // ------------------------------------------------------------------
    // Scope helpers (mirror AdrCodeDriftAnalysisService)
    // ------------------------------------------------------------------

    private static IReadOnlyList<DriftRef> BuildDocList(string repoRoot)
    {
        var docs = new List<DriftRef>();
        AddIfExists(docs, repoRoot, "docs/system/architecture/model.md", "Architecture model contract");
        AddIfExists(docs, repoRoot, "docs/system/architecture/decisions/adr-archive.md", "Architecture decisions (ADR archive)");
        AddIfExists(docs, repoRoot, "docs/quality/design-principles.md", "Design principles");
        AddIfExists(docs, repoRoot, "ROADMAP.md", "ROADMAP");
        AddIfExists(docs, repoRoot, "AGENTS.md", "AGENTS");
        AddIfExists(docs, repoRoot, "docs/system/contracts/agent-task.md", "Agent task contract");
        AddIfExists(docs, repoRoot, "docs/system/contracts/protocol-style.md", "Protocol & image style");
        AddIfExists(docs, repoRoot, "docs/system/contracts/filesystem.md", "Filesystem contract");
        AddIfExists(docs, repoRoot, "docs/system/reports/drift-reports.md", "Drift reports contract");
        return docs;
    }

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

    private static IReadOnlyList<DriftRef> BuildTestDirs(string repoRoot)
    {
        var entries = new List<DriftRef>();
        AddDirIfExists(entries, repoRoot, "backend.Tests/", "Backend xUnit tests");
        AddDirIfExists(entries, repoRoot, "frontend/e2e/", "Frontend Playwright tests");
        AddDirIfExists(entries, repoRoot, "frontend/src/app/", "Frontend unit tests live alongside components");
        return entries;
    }

    private static void AddDirIfExists(List<DriftRef> list, string repoRoot, string relativeDir, string label)
    {
        var full = Path.Combine(repoRoot, relativeDir.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(full)) list.Add(new DriftRef(relativeDir, label));
    }

    protected override IReadOnlyList<string> BuildSourceRefs(SoftwareArchitectureDriftScope scope)
    {
        var refs = new List<string>(capacity: 64);
        if (scope.ArchitectureModel?.SourcePath is { Length: > 0 } modelPath)
            refs.Add(modelPath);
        foreach (var d in scope.Docs) refs.Add(d.Path);
        foreach (var t in scope.SourceTree) refs.Add(t.Path);
        foreach (var m in scope.ModuleBoundaries) refs.Add(m.Path);
        foreach (var s in scope.Schemas) refs.Add(s.Path);
        foreach (var t in scope.TestDirs) refs.Add(t.Path);
        foreach (var r in scope.RecentTasks) refs.Add($"{scope.Project}/{r.Lane}/{r.JobId}");
        foreach (var p in scope.RecentDriftReports) refs.Add($"drift:{p.ReportId}");
        foreach (var p in scope.RecentAnalysisReports) refs.Add($"analysis:{p.ReportId}");
        return refs;
    }

    protected override IReadOnlyList<string> BuildEvidenceRefSnapshot(SoftwareArchitectureDriftScope scope)
    {
        var refs = new List<string>(capacity: 8);
        if (scope.ArchitectureModel?.SourcePath is { Length: > 0 } modelPath)
            refs.Add(modelPath);
        if (scope.Docs.Count > 0) refs.Add(scope.Docs[0].Path);
        foreach (var d in scope.Docs.Skip(1).Take(3)) refs.Add(d.Path);
        if (scope.ModuleBoundaries.Count > 0) refs.Add(scope.ModuleBoundaries[0].Path);
        return refs;
    }

    // ------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------

    private static string RenderArchitectureModel(
        ArchitectureModelDocument? model, ArchitectureModelLookup lookup)
    {
        if (model is null)
        {
            var sb = new StringBuilder();
            sb.AppendLf("(no architecture model found)");
            if (lookup.RejectionReason is { Length: > 0 } rj)
                sb.Append("Rejected candidate: ").AppendLf(rj);
            if (lookup.AttemptedPaths.Count > 0)
            {
                sb.AppendLf("Looked under:");
                foreach (var p in lookup.AttemptedPaths)
                    sb.Append("- `").Append(p).AppendLf("`");
            }
            sb.AppendLf();
            sb.AppendLf("Treat the architecture model as **not yet defined** and emit a high-severity Architecture finding instead of inventing elements.");
            return sb.ToString().TrimEnd();
        }

        var body = new StringBuilder();
        body.Append("**Model:** `").Append(model.ModelId).Append("` - ").AppendLf(model.Title);
        if (!string.IsNullOrWhiteSpace(model.SourcePath))
            body.Append("Source: `").Append(model.SourcePath).AppendLf("`");
        if (!string.IsNullOrWhiteSpace(model.UpdatedAt))
            body.Append("Updated: ").AppendLf(model.UpdatedAt);
        body.AppendLf();
        for (int i = 0; i < model.Elements.Count; i++)
        {
            var el = model.Elements[i];
            body.Append("### ").Append(i + 1).Append(". `").Append(el.ElementId).Append("` - ").AppendLf(el.Label);
            body.Append("- expectedRole: ").AppendLf(el.ExpectedRole);
            if (el.OwnershipBoundary.Count > 0)
            {
                body.Append("- ownershipBoundary: ");
                body.AppendLf(string.Join(", ", el.OwnershipBoundary.Select(b => "`" + b + "`")));
            }
            if (el.AllowedDependencies.Count > 0)
            {
                body.Append("- allowedDependencies: ");
                body.AppendLf(string.Join(", ", el.AllowedDependencies.Select(b => "`" + b + "`")));
            }
            if (el.Guidelines.Count > 0)
            {
                body.Append("- guidelines: ");
                body.AppendLf(string.Join("; ", el.Guidelines));
            }
            if (el.SourceRefs.Count > 0)
            {
                body.Append("- sourceRefs: ");
                body.AppendLf(string.Join(", ", el.SourceRefs.Select(b => "`" + b + "`")));
            }
            if (el.RelevantTests.Count > 0)
            {
                body.Append("- relevantTests: ");
                body.AppendLf(string.Join(", ", el.RelevantTests.Select(b => "`" + b + "`")));
            }
            if (el.RelevantSchemas.Count > 0)
            {
                body.Append("- relevantSchemas: ");
                body.AppendLf(string.Join(", ", el.RelevantSchemas.Select(b => "`" + b + "`")));
            }
            if (el.RuntimeSignals.Count > 0)
            {
                body.Append("- runtimeSignals: ");
                body.AppendLf(string.Join(", ", el.RuntimeSignals.Select(b => "`" + b + "`")));
            }
            body.AppendLf();
        }
        return body.ToString().TrimEnd();
    }

    private static IReadOnlyList<SoftwareArchitectureElementParse>? ParseArchitectureElements(
        SoftwareArchitectureElementDto[]? raw)
    {
        if (raw is null || raw.Length == 0) return null;
        var list = new List<SoftwareArchitectureElementParse>(raw.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in raw)
        {
            if (string.IsNullOrWhiteSpace(el.ElementId))
                throw new JsonException("architectureModel.element.elementId required.");
            var elementId = el.ElementId.Trim();
            if (!seen.Add(elementId))
                throw new JsonException($"architectureModel.element id '{elementId}' is not unique.");
            if (el.Score is < 0 or > 100)
                throw new JsonException($"architectureModel.element {el.ElementId} score must be 0..100 (was {el.Score}).");
            if (el.SourceCoverage is < 0 or > 1)
                throw new JsonException($"architectureModel.element {el.ElementId} sourceCoverage must be 0..1 (was {el.SourceCoverage}).");
            var severity = ParseSeverity(el.Severity)
                ?? throw new JsonException($"architectureModel.element {el.ElementId} severity must be Info|Warn|High|Critical (was '{el.Severity}').");
            var status = ParseFindingStatus(el.Status)
                ?? throw new JsonException($"architectureModel.element {el.ElementId} status must be New|Accepted|Ignored|Tracked|Resolved (was '{el.Status}').");
            list.Add(new SoftwareArchitectureElementParse(
                ElementId: elementId,
                Score: el.Score,
                Severity: severity,
                SourceCoverage: el.SourceCoverage,
                Status: status,
                Summary: string.IsNullOrWhiteSpace(el.Summary) ? null : el.Summary.Trim(),
                EvidenceRefs: (el.EvidenceRefs ?? Array.Empty<string>())
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim()).ToArray(),
                FollowUpTaskSuggestions: (el.FollowUpTaskSuggestions ?? Array.Empty<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim()).ToArray()));
        }
        return list;
    }

    private sealed record ArchitectureAgentResponse : AgentResponse
    {
        public SoftwareArchitectureModelDto? ArchitectureModel { get; init; }
    }

    private sealed record SoftwareArchitectureModelDto
    {
        public SoftwareArchitectureElementDto[]? Elements { get; init; }
    }

    private sealed record SoftwareArchitectureElementDto
    {
        public string? ElementId { get; init; }
        public int Score { get; init; }
        public string? Severity { get; init; }
        public double SourceCoverage { get; init; }
        public string? Status { get; init; }
        public string? Summary { get; init; }
        public string[]? EvidenceRefs { get; init; }
        public string[]? FollowUpTaskSuggestions { get; init; }
    }
}

/// <summary>
/// Snapshot of the architecture-model + ADR + source-tree + schema +
/// test-dirs + recent-task evidence the action gathered before talking to
/// the agent.
/// </summary>
public sealed class SoftwareArchitectureDriftScope : DriftAnalysisScope
{
    public required ArchitectureModelDocument? ArchitectureModel { get; init; }
    public required ArchitectureModelLookup ArchitectureModelLookup { get; init; }
    public required IReadOnlyList<DriftRef> Docs { get; init; }
    public required IReadOnlyList<DriftRef> SourceTree { get; init; }
    public required IReadOnlyList<DriftRef> ModuleBoundaries { get; init; }
    public required IReadOnlyList<DriftRef> Schemas { get; init; }
    public required IReadOnlyList<DriftRef> TestDirs { get; init; }
    public required IReadOnlyList<DriftTaskRef> RecentTasks { get; init; }
}

/// <summary>
/// Where the action looked for the architecture model and why it ended up
/// where it did. Both the success and failure paths surface in the prompt
/// so a missing or rejected model is explicit, not silent.
/// </summary>
public sealed record ArchitectureModelLookup(
    string? SourcePath,
    IReadOnlyList<string> AttemptedPaths,
    string? RejectionReason);

/// <summary>
/// In-memory projection of one architecture-model Markdown file's
/// frontmatter. Mirrors the load-bearing fields in
/// <c>docs/app/schemas/architecture-model.schema.json</c>; per-element scoring
/// fields are added by the drift report, not the source model.
/// </summary>
public sealed record ArchitectureModelDocument(
    string ModelId,
    string Title,
    string? Project,
    string? UpdatedAt,
    string? Owner,
    string? Summary,
    string? DiagramHint,
    int SchemaVersion,
    IReadOnlyList<ArchitectureModelElement> Elements,
    string? SourcePath);

/// <summary>One element record inside an <see cref="ArchitectureModelDocument"/>.</summary>
public sealed record ArchitectureModelElement(
    string ElementId,
    string Label,
    string ExpectedRole,
    IReadOnlyList<string> OwnershipBoundary,
    IReadOnlyList<string> Guidelines,
    IReadOnlyList<string> AllowedDependencies,
    IReadOnlyList<string> SourceRefs,
    IReadOnlyList<string> RelevantTests,
    IReadOnlyList<string> RelevantSchemas,
    IReadOnlyList<string> RuntimeSignals);

// ------------------------------------------------------------------
// Mini-YAML reader scoped to the architecture-model frontmatter shape.
// Handles top-level scalars, top-level sequences of strings, and a
// sequence of mappings (the elements: list). Single- and double-quoted
// scalars are unquoted; everything else is treated as a literal string.
// Block scalars (|, >) and inline flow ([], {}) are not supported - the
// schema does not need them and refusing them keeps the parser tight.
// ------------------------------------------------------------------

internal abstract record MiniYamlNode;

internal sealed record MiniYamlScalar(string Value) : MiniYamlNode;

internal sealed record MiniYamlMap(IReadOnlyDictionary<string, MiniYamlNode> Entries) : MiniYamlNode
{
    public bool TryGetScalar(string key, out string value)
    {
        if (Entries.TryGetValue(key, out var node) && node is MiniYamlScalar s)
        {
            value = s.Value;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public bool TryGetSequence(string key, out IReadOnlyList<MiniYamlNode> seq)
    {
        if (Entries.TryGetValue(key, out var node) && node is MiniYamlSequence s)
        {
            seq = s.Items;
            return true;
        }
        seq = Array.Empty<MiniYamlNode>();
        return false;
    }

    public bool TryGetSequenceOfStrings(string key, out IReadOnlyList<string>? values)
    {
        if (Entries.TryGetValue(key, out var node) && node is MiniYamlSequence s)
        {
            var list = new List<string>(s.Items.Count);
            foreach (var item in s.Items)
            {
                if (item is MiniYamlScalar sc) list.Add(sc.Value);
            }
            values = list;
            return true;
        }
        values = null;
        return false;
    }
}

internal sealed record MiniYamlSequence(IReadOnlyList<MiniYamlNode> Items) : MiniYamlNode;

internal static class MiniYaml
{
    public static MiniYamlNode Parse(string text)
    {
        var lines = SplitLines(text);
        int idx = 0;
        return ParseMap(lines, ref idx, 0);
    }

    private static List<RawLine> SplitLines(string text)
    {
        var raw = text.Replace("\r\n", "\n").Split('\n');
        var output = new List<RawLine>(raw.Length);
        foreach (var line in raw)
        {
            int indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            var content = line[indent..];
            // Strip trailing comments (only when preceded by whitespace or BOL).
            int hash = -1;
            bool inSingle = false, inDouble = false;
            for (int i = 0; i < content.Length; i++)
            {
                var c = content[i];
                if (c == '\'' && !inDouble) inSingle = !inSingle;
                else if (c == '"' && !inSingle) inDouble = !inDouble;
                else if (c == '#' && !inSingle && !inDouble && (i == 0 || content[i - 1] == ' '))
                {
                    hash = i;
                    break;
                }
            }
            if (hash >= 0) content = content[..hash];
            content = content.TrimEnd();
            if (content.Length == 0) continue;
            output.Add(new RawLine(indent, content));
        }
        return output;
    }

    private static MiniYamlMap ParseMap(List<RawLine> lines, ref int idx, int indent)
    {
        var entries = new Dictionary<string, MiniYamlNode>(StringComparer.Ordinal);
        while (idx < lines.Count)
        {
            var line = lines[idx];
            if (line.Indent < indent) break;
            if (line.Indent > indent)
                throw new FormatException($"unexpected indentation (line: '{line.Content}')");
            if (line.Content.StartsWith("- ", StringComparison.Ordinal) || line.Content == "-")
                break;

            var colon = FindKeyColon(line.Content);
            if (colon < 0)
                throw new FormatException($"missing ':' in mapping line '{line.Content}'");
            var key = line.Content[..colon].Trim();
            var rest = line.Content[(colon + 1)..].TrimStart();
            idx++;
            if (rest.Length == 0)
            {
                // Block child - either a sequence or a nested mapping.
                if (idx < lines.Count && lines[idx].Indent > indent)
                {
                    var childIndent = lines[idx].Indent;
                    if (lines[idx].Content.StartsWith("- ", StringComparison.Ordinal) || lines[idx].Content == "-")
                    {
                        var seq = ParseSequence(lines, ref idx, childIndent);
                        entries[key] = seq;
                    }
                    else
                    {
                        var map = ParseMap(lines, ref idx, childIndent);
                        entries[key] = map;
                    }
                }
                else
                {
                    entries[key] = new MiniYamlScalar(string.Empty);
                }
            }
            else
            {
                entries[key] = new MiniYamlScalar(UnquoteScalar(rest));
            }
        }
        return new MiniYamlMap(entries);
    }

    private static MiniYamlSequence ParseSequence(List<RawLine> lines, ref int idx, int indent)
    {
        var items = new List<MiniYamlNode>();
        while (idx < lines.Count)
        {
            var line = lines[idx];
            if (line.Indent < indent) break;
            if (line.Indent > indent)
                throw new FormatException($"unexpected indent inside sequence (line: '{line.Content}')");
            if (!(line.Content.StartsWith("- ", StringComparison.Ordinal) || line.Content == "-"))
                break;

            var rest = line.Content == "-" ? string.Empty : line.Content[2..].TrimStart();
            idx++;
            if (rest.Length == 0)
            {
                // Block child mapping under the dash.
                if (idx < lines.Count && lines[idx].Indent > indent)
                {
                    var childIndent = lines[idx].Indent;
                    var map = ParseMap(lines, ref idx, childIndent);
                    items.Add(map);
                }
                else
                {
                    items.Add(new MiniYamlScalar(string.Empty));
                }
            }
            else if (LooksLikeKeyValue(rest))
            {
                // Inline mapping start: "- key: value" plus optional siblings on
                // the next indented lines. The inline key sits at indent + 2.
                var inline = new List<RawLine> { new(indent + 2, rest) };
                while (idx < lines.Count && lines[idx].Indent >= indent + 2)
                {
                    inline.Add(lines[idx]);
                    idx++;
                }
                int inlineIdx = 0;
                var map = ParseMap(inline, ref inlineIdx, indent + 2);
                items.Add(map);
            }
            else
            {
                items.Add(new MiniYamlScalar(UnquoteScalar(rest)));
            }
        }
        return new MiniYamlSequence(items);
    }

    private static int FindKeyColon(string content)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == ':' && !inSingle && !inDouble) return i;
        }
        return -1;
    }

    private static bool LooksLikeKeyValue(string content)
    {
        var colon = FindKeyColon(content);
        if (colon <= 0) return false;
        var key = content[..colon];
        foreach (var c in key)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-')) return false;
        }
        return true;
    }

    private static string UnquoteScalar(string value)
    {
        if (value.Length >= 2)
        {
            if (value[0] == '"' && value[^1] == '"') return value[1..^1];
            if (value[0] == '\'' && value[^1] == '\'') return value[1..^1];
        }
        return value;
    }

    private readonly record struct RawLine(int Indent, string Content);
}
