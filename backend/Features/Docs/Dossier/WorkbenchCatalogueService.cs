using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;

namespace AgentStudio.Docs;

/// <summary>
/// Read-only Wiki-source discovery for Dossiers. Canonical items
/// are folders that carry a <c>workbench.json</c> descriptor and live anywhere
/// under docs/ in the same checkout or configured Git-ref snapshot used by the
/// Wiki viewer. Each Dossier sits with its own theme, for example
/// docs/operations/&lt;id&gt;/ or docs/quality/&lt;id&gt;/. The recursive scan skips
/// dot-directories and node_modules-like folders. The small legacy list is an
/// explicit migration bridge for named, already-existing artifacts, never a
/// heuristic scan of arbitrary HTML.
/// </summary>
public sealed class WorkbenchCatalogueService
{
    private const long MaxHtmlBytes = 20L * 1024 * 1024;

    private readonly TaskScannerService _scanner;
    private readonly ProjectRegistry _registry;
    private readonly GitService _git;
    private readonly WikiPublicationService? _publication;
    private readonly ManagedRepositoryMutationService _repositoryMutations;
    private readonly IAtomicJsonFileWriter _fileWriter;
    private readonly TaskMutationService? _taskMutations;
    private readonly AgentStudio.TeamMembers.TeamMemberCatalogue? _teamMembers;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DecisionCountSnapshot> _decisionCounts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CreatedDateSnapshot> _createdDates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object _createdDateGate = new();

    private static readonly ConcurrentDictionary<string, object> KeyAssignmentGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // AGT-4761: a draft is a current Dossier that has not been proposed yet.
    private static readonly HashSet<string> CurrentStatuses = new(StringComparer.Ordinal)
        { "draft", "active", "decision-pending", "decided" };
    /// <summary>True for a current document, false for history.</summary>
    internal static bool IsCurrent(WorkbenchListItem item) => CurrentStatuses.Contains(item.Status);
    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
        { "draft", "active", "decision-pending", "decided", "documented", "archived" };
    private static readonly string[] AllowedPhaseNames = ["informational", "shaping", "testing", "decision-ready"];
    private static readonly HashSet<string> AllowedPhases = new(AllowedPhaseNames, StringComparer.Ordinal);
    private static readonly HashSet<string> AllowedReviewVerdicts = new(StringComparer.Ordinal)
        { "current", "partially-superseded", "superseded", "historical" };
    private static readonly JsonSerializerOptions ImplementationTaskJson = new(JsonSerializerDefaults.Web);
    private readonly int _reviewDueDays;

    private sealed record LegacyWorkbench(
        string Id, string Title, string Summary, string RepoRelPath, string Phase,
        string[] SourceTaskKeys);
    private sealed record DecisionCountSnapshot(long Length, DateTime LastWriteUtc, int Count);
    private sealed record CreatedDateSnapshot(string HeadStamp, IReadOnlyDictionary<string, DateTime> Dates);

    private static readonly LegacyWorkbench[] LegacyPilot =
    [
        // "Pipeline Dossier" removed 2026-07-24: idea discarded by the operator.
        new("workbench-mockup-family", "Dossier mockup family",
            "Shape the Dossier host, list, viewer, and later decision surfaces.",
            "docs/concepts/mockups/experimentier-workbench.html", "testing", ["AGT-2122"]),
        new("app-survey", "Application survey",
            "Understand the current product surfaces through the visual survey findings.",
            "docs/quality/design/app-survey-2026-07-11.html", "decision-ready", []),
        // "Decoupled lifecycles" removed 2026-08-08: wiki page deleted by the operator.
    ];

    public WorkbenchCatalogueService(
        TaskScannerService scanner,
        ProjectRegistry registry,
        GitService git,
        IAtomicJsonFileWriter? fileWriter = null,
        ManagedRepositoryMutationService? repositoryMutations = null,
        IConfiguration? configuration = null,
        WikiPublicationService? publication = null,
        TaskMutationService? taskMutations = null,
        AgentStudio.TeamMembers.TeamMemberCatalogue? teamMembers = null,
        TimeProvider? clock = null)
    {
        _scanner = scanner;
        _registry = registry;
        _git = git;
        _fileWriter = fileWriter ?? new AtomicJsonFileWriter();
        _repositoryMutations = repositoryMutations
            ?? new ManagedRepositoryMutationService(git);
        _reviewDueDays = Math.Clamp(configuration?.GetValue<int?>("Workbenches:ReviewDueDays") ?? 90, 1, 3650);
        _publication = publication;
        _taskMutations = taskMutations;
        _teamMembers = teamMembers;
        _clock = clock ?? TimeProvider.System;
    }

    public WorkbenchCatalogue? List(string projectName, bool includeHistory = false)
    {
        var source = ResolveSource(projectName);
        if (source == null) return null;
        return ListFromSource(projectName, source, includeHistory);
    }

    /// <summary>
    /// Builds the catalogue from an already-selected Wiki source. The central
    /// Wiki snapshot uses this overload so a moving configured ref cannot be
    /// resolved a second time midway through one cache fill.
    /// </summary>
    internal WorkbenchCatalogue ListFromSource(
        string projectName,
        WikiSourceContext source,
        bool includeHistory = false,
        bool repair = true)
    {
        var root = source.BaseDir;
        var project = ResolveProject(projectName);
        if (repair && project != null && source.Info.Writable) EnsureCanonicalKeys(root, project);

        var docsRoot = ContainedPath(root, "docs");
        var additions = docsRoot != null && Directory.Exists(docsRoot) ? CreatedDates(root, projectName, source.Info) : null;
        var items = DiscoverCatalogue(root, project, repair && source.Info.Writable, additions);
        if (repair && source.Info.Writable && _taskMutations != null)
            DossierCardsService.Backfill(projectName, items, _scanner, _taskMutations);

        return WithLinkedTaskKeys(FilterCatalogue(
            new WorkbenchCatalogue(projectName, true, items.Count, items), includeHistory));
    }

    /// <summary>Cold graph reads reuse catalogue parsing without deriving Git dates or repairing records.</summary>
    internal IReadOnlyList<WorkbenchListItem> ReadDescriptorCatalogue(string root) =>
        DiscoverCatalogue(root, null, false, null);

    private List<WorkbenchListItem> DiscoverCatalogue(string root, ProjectRecord? project, bool requireKey,
        IReadOnlyDictionary<string, DateTime>? additions)
    {
        var items = DiscoverCanonical(root, project, requireKey, additions);
        foreach (var duplicate in items
                     .Where(item => item.Valid)
                     .GroupBy(item => item.Id, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1)
                     .SelectMany(group => group)
                     .ToList())
        {
            var index = items.IndexOf(duplicate);
            items[index] = duplicate with
            {
                Valid = false,
                Status = "invalid",
                Error = "Dossier id is duplicated by another canonical descriptor.",
            };
        }
        foreach (var duplicate in items
                     .Where(item => item.Valid && item.Key != null)
                     .GroupBy(item => item.Key!, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1)
                     .SelectMany(group => group)
                     .ToList())
        {
            var index = items.IndexOf(duplicate);
            items[index] = duplicate with
            {
                Valid = false,
                Status = "invalid",
                Error = "Document reference key is duplicated by another canonical descriptor.",
            };
        }
        var ids = items.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var legacy in LegacyPilot)
        {
            if (ids.Contains(legacy.Id)) continue;
            var full = ContainedPath(root, legacy.RepoRelPath);
            if (full == null || !File.Exists(full)) continue;
            if (!IsHtmlWithinLimit(full))
            {
                items.Add(new WorkbenchListItem(
                    legacy.Id, legacy.Title, legacy.Summary, "invalid", legacy.Phase,
                    File.GetLastWriteTimeUtc(full), legacy.RepoRelPath, false,
                    $"HTML exceeds the {MaxHtmlBytes / (1024 * 1024)} MiB Dossier limit.",
                    legacy.SourceTaskKeys));
                continue;
            }
            items.Add(new WorkbenchListItem(
                legacy.Id, legacy.Title, legacy.Summary, "active", legacy.Phase,
                File.GetLastWriteTimeUtc(full), legacy.RepoRelPath, true, null,
                legacy.SourceTaskKeys));
        }

        return items;
    }

    /// <summary>
    /// Refresh task membership and the documentation projection when a cached
    /// Wiki catalogue is read. Both come from one Dossier membership set, so
    /// the Mark documented gate and the Dossier card list never disagree.
    /// </summary>
    public WorkbenchCatalogue WithLinkedTaskKeys(WorkbenchCatalogue catalogue, string? projectName = null)
    {
        // The Wiki descriptor can be cached across task mutations. Membership
        // must come from the current primary task.dossier snapshot on each read.
        var project = projectName ?? catalogue.ProjectName;
        var ledgers = new Dictionary<TaskInfo, IReadOnlyList<SpawnedTaskRecord>>(ReferenceEqualityComparer.Instance);
        var membership = new DossierMembership(_scanner.ScanAllJobsWithArchiveForBackgroundIndex(), task =>
            ledgers.TryGetValue(task, out var records)
                ? records
                : ledgers[task] = SpawnedTaskLedger.Read(task.FolderPath));
        var referenceIndex = _scanner.GetReferenceIndex();
        return catalogue with
        {
            Items = catalogue.Items.Select(item =>
            {
                var members = membership.Members(project, item);
                var linked = item with
                {
                    LinkedTaskKeys = members
                        .Select(member => member.Task.Key ?? member.Task.Id)
                        .Where(key => !string.IsNullOrWhiteSpace(key))
                        .Select(key => key!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                };
                return linked.Valid ? WithDocumentation(linked, members, referenceIndex) : linked;
            }).ToList(),
        };
    }

    /// <summary>All valid document reference keys currently owned by one project.</summary>
    public IReadOnlySet<string> KnownKeys(string projectName) =>
        (List(projectName, includeHistory: true)?.Items ?? [])
        .Where(item => item.Valid && !string.IsNullOrWhiteSpace(item.Key))
        .Select(item => item.Key!)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns every card that points at <paramref name="key"/> through
    /// <c>references.workbenches</c>. Legacy descriptor keys stay separate so
    /// the next viewer slice can merge them explicitly without presenting
    /// hand-maintained data as a derived edge.
    /// </summary>
    public WorkbenchTaskReferences? References(string projectName, string key)
    {
        var item = List(projectName, includeHistory: true)?.Items.SingleOrDefault(candidate =>
            candidate.Valid && string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));
        if (item == null || item.Key == null) return null;
        var links = _scanner.GetReferenceIndex()
            .Dependents(item.Key, TaskReferenceKinds.Workbenches);
        return new WorkbenchTaskReferences(
            projectName,
            item.Key,
            item.Id,
            item.SourceTaskKeys
                .Concat(item.RelatedTaskKeys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            links);
    }

    /// <summary>
    /// Returns every configured, non-archived project handle that can own a
    /// Workbench. Registry records are authoritative when present; WatchPaths
    /// remain the compatibility source for local and test configurations.
    /// </summary>
    public IReadOnlyList<string> ListProjectNames()
    {
        var names = _registry.List()
            .Where(project => !project.Archived)
            .Select(project => project.DisplayName)
            .Concat(_scanner.GetWatchPaths().Select(entry => entry.Name))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return names;
    }

    /// <summary>
    /// One read model shared by the workspace-wide and project-scoped list
    /// pages. History is included so the client can render discarded and
    /// completed groups independently without issuing a second request.
    /// </summary>
    public WorkbenchOverview ListOverview(IEnumerable<string> projectNames, string? projectName = null)
    {
        var items = new List<WorkbenchOverviewItem>();
        foreach (var name in projectNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var catalogue = List(name, includeHistory: true);
            if (catalogue == null) continue;
            items.AddRange(catalogue.Items.Select(item => new WorkbenchOverviewItem(name, item)));
        }
        return BuildOverview(items, projectName);
    }

    public WorkbenchDocument? Read(string projectName, string id)
    {
        if (!SafeId(id)) return null;
        var source = ResolveSource(projectName);
        if (source == null) return null;
        return ReadFromSource(projectName, id, source);
    }

    internal static string? ReadTaggingContent(WikiSourceContext source, WorkbenchListItem item)
    {
        var path = ContainedPath(source.BaseDir, item.EntryPath);
        return path == null ? null : ReadHtmlWithinLimit(path);
    }

    internal WorkbenchCatalogue? ListForDecisionDesk(ProjectRecord project, WikiContentSnapshot? published)
    {
        var source = DecisionDeskSource(project, published);
        return source is null ? null : ListFromSource(project.DisplayName, source, includeHistory: false, repair: false);
    }

    internal WorkbenchDocument? ReadForDecisionDesk(ProjectRecord project, string id,
        WikiContentSnapshot? published)
    {
        if (!SafeId(id)) return null;
        var source = DecisionDeskSource(project, published);
        if (source is null) return null;
        var catalogue = ListFromSource(project.DisplayName, source, includeHistory: true, repair: false);
        return ReadFromSource(project.DisplayName, id, source, catalogue, readWorkingTreeStatus: false);
    }

    private WikiSourceContext? DecisionDeskSource(ProjectRecord project, WikiContentSnapshot? published)
        => ProjectWikiSourceResolver.Resolve(project.Id, _scanner, _registry, _git, _publication,
            materializeSnapshot: false) ?? published?.Source;

    /// <summary>
    /// Reads a Workbench from the exact source already published by the Wiki
    /// cache. Supplying the cached catalogue keeps list validation and document
    /// resolution on one immutable view.
    /// </summary>
    internal WorkbenchDocument? ReadFromSource(
        string projectName,
        string id,
        WikiSourceContext source,
        WorkbenchCatalogue? catalogue = null,
        bool readWorkingTreeStatus = true)
    {
        if (!SafeId(id)) return null;
        var root = source.BaseDir;
        var item = (catalogue ?? ListFromSource(projectName, source, includeHistory: true)).Items
            .FirstOrDefault(x => x.Id == id);
        if (item is not { Valid: true }) return null;
        var full = ContainedPath(root, item.EntryPath);
        if (full == null || !File.Exists(full)) return null;
        var html = ReadHtmlWithinLimit(full);
        if (html == null) return null;
        var docsRoot = ContainedPath(root, "docs");
        string? descriptorPath = null;
        if (docsRoot != null)
        {
            var descriptorMatches = EnumerateWorkbenchDescriptors(docsRoot)
                .Where(path =>
                    string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), id, StringComparison.Ordinal))
                .Take(2)
                .ToList();
            if (descriptorMatches.Count == 1) descriptorPath = descriptorMatches[0];
        }
        var provenancePaths = new List<string> { item.EntryPath };
        if (descriptorPath != null)
            provenancePaths.Add(Path.GetRelativePath(root, descriptorPath).Replace('\\', '/'));
        var status = readWorkingTreeStatus && source.Info.Writable ? _git.GetStatusForRepoRoot(root) : null;
        var workingTreeModified = status?.IsRepo == true && status.Files.Any(change =>
            provenancePaths.Any(path => ChangeTouchesPath(change.Path, path)));
        var revision = readWorkingTreeStatus && source.Info.Writable
            ? status?.IsRepo == true && status.Error == null && !workingTreeModified
                ? _git.GetHeadShaCached(root)
                : null
            : source.Info.Commit;
        var fingerprint = descriptorPath == null
            ? null
            : ComputeWorkbenchFingerprint(descriptorPath, full);
        var entryFingerprint = ComputeEntryFingerprint(full);
        return new WorkbenchDocument(
            item,
            html,
            source.Info.Writable ? status?.Branch : source.Info.Branch,
            revision,
            workingTreeModified,
            fingerprint,
            entryFingerprint);
    }

    /// <summary>
    /// Applies the public current/history projection to a complete cached
    /// catalogue without scanning or resolving a repository source again.
    /// </summary>
    internal static WorkbenchCatalogue FilterCatalogue(
        WorkbenchCatalogue catalogue,
        bool includeHistory)
    {
        var visible = WorkbenchOverviewPolicy.Sort(catalogue.Items
                .Where(item => !item.Valid || includeHistory || CurrentStatuses.Contains(item.Status))
                .Select(item => new WorkbenchOverviewItem(catalogue.ProjectName, item)))
            .Select(item => item.Workbench)
            .ToList();
        return new WorkbenchCatalogue(
            catalogue.ProjectName,
            includeHistory,
            visible.Count,
            visible);
    }

    internal static WorkbenchOverview BuildOverview(
        IEnumerable<WorkbenchOverviewItem> items,
        string? projectName)
    {
        var sorted = WorkbenchOverviewPolicy.Sort(items);
        return new WorkbenchOverview(
            ProjectName: projectName,
            Count: sorted.Count,
            CurrentCount: sorted.Count(item => CurrentStatuses.Contains(item.Workbench.Status)),
            HistoryCount: sorted.Count(item => item.Workbench.Status is "archived" or "documented"),
            Items: sorted);
    }

    /// <summary>
    /// Resolves the one canonical descriptor owned by a Workbench. Decision
    /// mutations use the catalogue's containment and validation rules; legacy
    /// pilot rows never acquire mutation authority. Both descriptor schemas are
    /// resolvable (AGT-2375): schema v1 still carries the majority of the
    /// repository's Workbenches, and its visibility hangs on the same file.
    /// </summary>
    internal WorkbenchMutationSnapshot? ResolveCanonicalForMutation(string projectName, string id)
    {
        if (!SafeId(id)) return null;
        var root = ResolveWritableRoot(projectName);
        if (root == null) return null;
        var docsRoot = ContainedPath(root, "docs");
        if (docsRoot == null || !Directory.Exists(docsRoot)) return null;
        var matches = EnumerateWorkbenchDescriptors(docsRoot)
            .Where(path => string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), id, StringComparison.Ordinal))
            .ToList();
        if (matches.Count != 1) return null;

        var item = List(projectName, includeHistory: true)?.Items
            .Where(candidate => candidate.Valid && candidate.Id == id)
            .ToList();
        if (item is not { Count: 1 }) return null;

        var descriptorPath = ContainedPath(root, Path.GetRelativePath(root, matches[0]));
        var entryPath = ContainedPath(root, item[0].EntryPath);
        if (descriptorPath == null || entryPath == null) return null;
        try
        {
            var descriptorText = File.ReadAllText(descriptorPath);
            var descriptor = JsonNode.Parse(descriptorText) as JsonObject;
            var schemaVersion = descriptor?["schemaVersion"]?.GetValue<int>();
            if (descriptor == null || schemaVersion is not (1 or 2)) return null;
            var status = _git.GetStatusForRepoRoot(root);
            var descriptorRel = Path.GetRelativePath(root, descriptorPath).Replace('\\', '/');
            var entryRel = Path.GetRelativePath(root, entryPath).Replace('\\', '/');
            var dirty = status.IsRepo && status.Files.Any(change =>
                ChangeTouchesPath(change.Path, descriptorRel)
                || ChangeTouchesPath(change.Path, entryRel));
            return new WorkbenchMutationSnapshot(
                root,
                descriptorPath,
                descriptorRel,
                entryPath,
                entryRel,
                descriptor,
                schemaVersion!.Value,
                ComputeDescriptorFingerprint(descriptorText),
                ComputeWorkbenchFingerprint(descriptorPath, entryPath),
                status.IsRepo ? _git.ReadHeadShaAt(root) : null,
                dirty,
                item[0]);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    internal bool OperationIdOwnedByAnotherWorkbench(
        string projectName, string operationId, string workbenchId)
    {
        var root = ResolveWritableRoot(projectName);
        var docsRoot = root == null ? null : ContainedPath(root, "docs");
        if (docsRoot == null || !Directory.Exists(docsRoot)) return false;
        foreach (var descriptorPath in EnumerateWorkbenchDescriptors(docsRoot))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(descriptorPath));
                var obj = json.RootElement;
                // Both schemas store the receipt under the same key, so both
                // can own an operationId (AGT-2375).
                if (RequiredInt(obj, "schemaVersion") is not (1 or 2)
                    || !obj.TryGetProperty("decision", out var decision)
                    || decision.ValueKind != JsonValueKind.Object
                    || OptionalString(decision, "operationId") != operationId)
                    continue;
                return RequiredString(obj, "id") != workbenchId;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                SilentCatch.Note(ex, "Dossier operation-id ownership scan skipped an invalid descriptor.");
            }
        }
        return false;
    }

    /// <summary>
    /// Generic Wiki classification must not stand in for the reasoned,
    /// explicitly confirmed Workbench archive decision. Both descriptor schemas
    /// own their folder: the sidecar archive bug is a property of the
    /// <c>workbench.json</c> descriptor, not of its version, and schema v1 still
    /// carries the large majority of the repository's Workbenches - gating on
    /// v2 alone would have left every one of them exposed (AGT-2375).
    /// </summary>
    public bool OwnsCanonicalPath(string projectName, string relPath)
    {
        var root = ResolveReadRoot(projectName);
        var docsRoot = root == null ? null : ContainedPath(root, "docs");
        if (root == null || docsRoot == null || !Directory.Exists(docsRoot)) return false;
        var normalized = relPath.Replace('\\', '/').TrimStart('/');
        foreach (var descriptorPath in EnumerateWorkbenchDescriptors(docsRoot))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(descriptorPath));
                var schema = RequiredInt(json.RootElement, "schemaVersion");
                if (schema is not (1 or 2)) continue;
                // pageKind is a schema v2 field; a v1 descriptor is a Workbench
                // by the presence of workbench.json alone.
                if (schema >= 2 && RequiredString(json.RootElement, "pageKind") != "workbench")
                    continue;
                var folder = Path.GetRelativePath(root, Path.GetDirectoryName(descriptorPath)!)
                    .Replace('\\', '/').TrimEnd('/');
                var docsRelativeFolder = Path.GetRelativePath(
                        docsRoot, Path.GetDirectoryName(descriptorPath)!)
                    .Replace('\\', '/').TrimEnd('/');
                if (PathIsWithin(normalized, folder)
                    || PathIsWithin(normalized, docsRelativeFolder))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                SilentCatch.Note(ex, "Dossier Wiki-classification ownership scan skipped an invalid descriptor.");
            }
        }
        return false;
    }

    private static bool PathIsWithin(string candidate, string folder) =>
        candidate.Equals(folder, PathComparison)
        || candidate.StartsWith(folder + "/", PathComparison);

    private List<WorkbenchListItem> DiscoverCanonical(
        string root,
        ProjectRecord? project,
        bool requireKey,
        IReadOnlyDictionary<string, DateTime>? additions)
    {
        var result = new List<WorkbenchListItem>();
        var docsRoot = ContainedPath(root, "docs");
        if (docsRoot == null || !Directory.Exists(docsRoot)) return result;
        foreach (var found in EnumerateWorkbenchDescriptors(docsRoot))
        {
            var dir = Path.GetDirectoryName(found)!;
            var folder = Path.GetFileName(dir);
            var descriptorRel = Path.GetRelativePath(root, found).Replace('\\', '/');
            var safeDir = ContainedPath(root, Path.GetRelativePath(root, dir));
            if (safeDir == null)
            {
                result.Add(Invalid(folder, "Dossier folder is a symbolic link or reparse point.", descriptorRel));
                continue;
            }
            var descriptor = ContainedPath(root,
                Path.GetRelativePath(root, Path.Combine(safeDir, "workbench.json")));
            if (descriptor == null || !File.Exists(descriptor))
            {
                result.Add(Invalid(folder, descriptor == null
                    ? "workbench.json is a symbolic link or reparse point."
                    : "Missing workbench.json.", descriptorRel));
                continue;
            }
            try
            {
                var descriptorText = File.ReadAllText(descriptor);
                using var json = JsonDocument.Parse(descriptorText);
                var obj = json.RootElement;
                var schema = RequiredInt(obj, "schemaVersion");
                if (schema is not (1 or 2)) throw new InvalidDataException("schemaVersion must be 1 or 2.");
                var id = RequiredString(obj, "id");
                var key = OptionalString(obj, "key");
                var title = RequiredString(obj, "title");
                var summary = RequiredString(obj, "summary");
                var entrypoint = RequiredString(obj, "entrypoint");
                var lifecycleState = schema >= 2 ? RequiredString(obj, "lifecycleState") : null;
                if (schema >= 2 && !AllowedLifecycleStates.Contains(lifecycleState!))
                    throw new InvalidDataException($"Unsupported lifecycleState '{lifecycleState}'.");
                var updatedText = schema >= 2 ? RequiredString(obj, "editedAt") : RequiredString(obj, "updatedAt");
                var createdText = OptionalString(obj, "createdAt");
                DateTime? created = null;
                if (createdText != null)
                {
                    if (!IsUtcLifecycleTimestamp(createdText, out var explicitCreated))
                        throw new InvalidDataException("createdAt must be an ISO UTC timestamp ending in Z.");
                    created = explicitCreated.UtcDateTime;
                }
                else if (additions?.TryGetValue(descriptorRel, out var firstAdded) == true)
                    created = firstAdded;
                var editedBy = schema >= 2 ? RequiredString(obj, "editedBy") : OptionalString(obj, "editedBy");
                // Schema v1 records its status moves in an optional history (AGT-4761); it is read leniently.
                var lifecycleHistory = schema >= 2
                    ? RequiredLifecycleHistory(obj, lifecycleState!, editedBy!, updatedText)
                    : OptionalLifecycleHistory(obj);
                if (schema >= 2 && RequiredString(obj, "pageKind") != "workbench")
                    throw new InvalidDataException("pageKind must be workbench.");
                if (schema >= 2 && (obj.TryGetProperty("status", out _) || obj.TryGetProperty("updatedAt", out _)))
                    throw new InvalidDataException("schemaVersion 2 must not store legacy status or updatedAt fields.");
                // Both schemas store the receipt; only v2 couples it to
                // lifecycleState (null below = the reduced v1 projection).
                var decision = ReadDecision(obj, lifecycleState);
                var review = ReadReview(obj);
                var status = schema >= 2
                    ? StatusFromDecision(lifecycleState!, decision)
                    : RequiredString(obj, "status");
                // AGT-5238: a phase outside AllowedPhases reads as absent, like an
                // unknown kind, and the descriptor carries a finding instead of
                // dropping out of the catalogue.
                var phase = OptionalString(obj, "phase");
                var findings = new List<string>();
                if (phase != null && !AllowedPhases.Contains(phase))
                {
                    findings.Add(UnsupportedPhaseFinding(phase));
                    phase = null;
                }
                // AGT-4761: a kind outside the shared map reads as absent instead
                // of invalidating the Dossier. The board column is derived, never stored.
                var kind = OptionalString(obj, "kind") is { } storedKind && DossierKinds.IsKind(storedKind) ? storedKind : null;
                var owner = OptionalString(obj, "owner");
                var contributors = StringArray(obj, "contributors");
                if (!SafeId(id) || id != folder) throw new InvalidDataException("id must match the containing folder.");
                if (project != null && requireKey && string.IsNullOrWhiteSpace(key))
                    throw new InvalidDataException("key is required after project discovery.");
                if (key != null && !TryWorkbenchKeyNumber(key, null, out _))
                    throw new InvalidDataException(
                        "key must use the project reference form 'PROJECT-W<number>'.");
                if (!AllowedStatuses.Contains(status)) throw new InvalidDataException($"Unsupported status '{status}'.");
                if (!IsUtcLifecycleTimestamp(updatedText, out var updated))
                    throw new InvalidDataException($"{(schema >= 2 ? "editedAt" : "updatedAt")} must be an ISO UTC timestamp ending in Z.");
                var entryFormat = EntryFormatOf(entrypoint)
                    ?? throw new InvalidDataException("entrypoint must be HTML or Markdown.");
                var full = ContainedPath(safeDir, entrypoint);
                if (full == null || !File.Exists(full)) throw new InvalidDataException("entrypoint is missing or escapes its Dossier folder.");
                if (!IsHtmlWithinLimit(full))
                    throw new InvalidDataException($"HTML exceeds the {MaxHtmlBytes / (1024 * 1024)} MiB Dossier limit.");
                var repoRel = Path.GetRelativePath(root, full).Replace('\\', '/');
                var decisions = DocumentDecisionEntries.Read(obj);
                var recorded = ReadRecordedResponses(obj);
                result.Add(new WorkbenchListItem(id, title, summary, status, phase,
                    updated.UtcDateTime, repoRel, true, null, DescriptorTaskKeys(obj))
                {
                    Key = key,
                    EntryFormat = entryFormat,
                    CreatedAtUtc = created,
                    Pattern = ArticlePatterns.Normalize(OptionalString(obj, "pattern")),
                    Tags = ReadTags(obj),
                    Goals = WorkbenchGoalService.ReadDescriptorGoals(obj),
                    TaggingStatus = OptionalString(obj, "taggingStatus") switch
                    {
                        "tagged" => "tagged", "tags-proposed" => "tags-proposed", _ => null,
                    },
                    DescriptorSourceTaskKeys = StringArray(obj, "sourceTaskKeys"),
                    RelatedTaskKeys = StringArray(obj, "relatedTaskKeys"),
                    ImplementationTasks = obj.TryGetProperty("implementationTasks", out var implementations)
                        && implementations.ValueKind == JsonValueKind.Array
                        ? implementations.EnumerateArray()
                            .Select((entry, index) => (entry, index))
                            .Where(pair => pair.entry.ValueKind == JsonValueKind.Object)
                            .Select(pair => ConceptImplementationTaskReader.Read(
                                pair.entry, pair.index, ImplementationTaskJson))
                            .ToList()
                        : [],
                    ImplementationTaskKeys = obj.TryGetProperty("implementationTasks", out var keyEntries)
                        && keyEntries.ValueKind == JsonValueKind.Array
                        ? keyEntries.EnumerateArray()
                            .Where(entry => entry.ValueKind == JsonValueKind.String)
                            .Select(entry => entry.GetString()!)
                            .ToArray()
                        : [],
                    LifecycleState = lifecycleState ?? LifecycleFromStatus(status, phase),
                    EditedBy = editedBy,
                    LifecycleHistory = lifecycleHistory,
                    Kind = kind,
                    State = DocumentLifecycleMap.Resolve(kind, OptionalString(obj, "state"), status)?.State,
                    Owner = owner,
                    OwnerTitle = owner == null ? null : TeamMemberTitle(owner),
                    Contributors = contributors,
                    ContributorTitles = contributors.Select(TeamMemberTitle).ToArray(),
                    Decision = decision,
                    DecisionStage = DecisionStage(decision),
                    DecisionEntries = decisions,
                    DecisionRevision = decisions is { Count: > 0 } ? ComputeDescriptorFingerprint(descriptorText) : null,
                    AssumedDecisionCount = decisions?.Count(entry => entry.Status == "assumed") ?? 0,
                    OpenDecisionCount = kind == GoalDocumentPolicy.Kind
                        ? OpenGoalQuestions(full, status, schema, decisions, recorded)
                        : decisions?.Count(entry => entry.Status == "open") ?? OpenDecisionCount(full, status, phase,
                            lifecycleState ?? LifecycleFromStatus(status, phase)),
                    RecordedResponses = recorded,
                    Review = review,
                    Findings = findings.ToArray(),
                });
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
            {
                result.Add(Invalid(folder, ex.Message, descriptorRel, descriptor));
            }
        }
        return result;
    }

    private IReadOnlyDictionary<string, DateTime> CreatedDates(
        string root, string projectName, WikiSourceInfo sourceInfo)
    {
        var stamp = sourceInfo.Writable ? ReadHeadStamp(root) : sourceInfo.Commit;
        if (stamp == null) return new Dictionary<string, DateTime>();
        if (_createdDates.TryGetValue(root, out var cached) && cached.HeadStamp == stamp)
            return cached.Dates;
        lock (_createdDateGate)
        {
            if (_createdDates.TryGetValue(root, out cached) && cached.HeadStamp == stamp)
                return cached.Dates;
            var repoRoot = sourceInfo.Writable ? root : _git.ResolveRepoRootForProject(projectName);
            var dates = repoRoot == null
                ? new Dictionary<string, DateTime>()
                : _git.GetFirstFileAdditionsUnderPathCached(repoRoot, "docs",
                    sourceInfo.Writable ? null : sourceInfo.Commit);
            _createdDates[root] = new CreatedDateSnapshot(stamp, dates);
            return dates;
        }
    }

    private static string? ReadHeadStamp(string root)
    {
        try
        {
            var gitPath = Path.Combine(root, ".git");
            var gitDir = Directory.Exists(gitPath) ? gitPath : null;
            if (gitDir == null && File.Exists(gitPath))
            {
                var pointer = File.ReadAllText(gitPath).Trim();
                if (pointer.StartsWith("gitdir: ", StringComparison.Ordinal))
                    gitDir = Path.GetFullPath(Path.Combine(root, pointer[8..]));
            }
            if (gitDir == null) return null;
            var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
            if (!head.StartsWith("ref: ", StringComparison.Ordinal)) return head;
            var reference = head[5..];
            var refPath = Path.Combine(gitDir, reference.Replace('/', Path.DirectorySeparatorChar));
            var packedRoot = gitDir;
            if (!File.Exists(refPath))
            {
                var commonDirPath = Path.Combine(gitDir, "commondir");
                if (File.Exists(commonDirPath))
                {
                    var commonDir = Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonDirPath).Trim()));
                    refPath = Path.Combine(commonDir, reference.Replace('/', Path.DirectorySeparatorChar));
                    packedRoot = commonDir;
                }
            }
            if (File.Exists(refPath)) return head + ":" + File.ReadAllText(refPath).Trim();
            var packed = Path.Combine(packedRoot, "packed-refs");
            return File.Exists(packed) ? head + ":" + File.GetLastWriteTimeUtc(packed).Ticks : head;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SilentCatch.Note(ex, "Dossier creation-date HEAD marker unavailable.");
            return null;
        }
    }

    /// <summary>
    /// Backfills missing keys before the descriptor is projected. Assignment is
    /// serialized per project, derives the registry floor from the descriptors,
    /// reserves a monotonic sequence, then swaps the complete JSON document into
    /// place through the same atomic persistence boundary as decision writes.
    /// Existing keys are never rewritten.
    /// </summary>
    private void EnsureCanonicalKeys(string root, ProjectRecord project)
    {
        var docsRoot = ContainedPath(root, "docs");
        if (docsRoot == null || !Directory.Exists(docsRoot)) return;
        var gateKey = $"{project.Id}:{Path.GetFullPath(root)}";
        lock (KeyAssignmentGates.GetOrAdd(gateKey, _ => new object()))
        {
            var descriptors = EnumerateWorkbenchDescriptors(docsRoot)
                .OrderBy(path => path, PathComparer)
                .ToList();
            var assignments = new List<(string Path, string RelativePath, JsonObject Descriptor)>();
            _registry.EnsureWorkbenchKeyFloor(project.Id, HighestKeyNumber(descriptors) + 1);

            foreach (var descriptorPath in descriptors)
            {
                try
                {
                    var text = File.ReadAllText(descriptorPath);
                    var descriptor = JsonNode.Parse(text) as JsonObject;
                    if (descriptor == null || descriptor["key"] is JsonValue) continue;
                    var schema = descriptor["schemaVersion"]?.GetValue<int>();
                    var id = descriptor["id"]?.GetValue<string>();
                    var folder = Path.GetFileName(Path.GetDirectoryName(descriptorPath));
                    if (schema is not (1 or 2) || id == null || !SafeId(id) || id != folder)
                        continue;

                    var seq = _registry.IssueNextWorkbenchKey(project.Id);
                    descriptor["key"] = $"{project.ShortCode}-W{seq}";
                    assignments.Add((
                        descriptorPath,
                        Path.GetRelativePath(root, descriptorPath).Replace('\\', '/'),
                        descriptor));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    SilentCatch.Note(ex, "Document reference key assignment failed.");
                }
            }

            if (assignments.Count == 0) return;
            var persisted = _repositoryMutations.Execute(
                project.DisplayName,
                root,
                ManagedRepositoryMutationService.DocumentKeyOperationId,
                "chore(workbench): assign document keys",
                assignments.Select(assignment => assignment.RelativePath).ToArray(),
                () =>
                {
                    foreach (var assignment in assignments)
                    {
                        _fileWriter.Write(assignment.Path, RepositoryTextLayout.IndentedJsonFor(
                            assignment.Path, assignment.Descriptor));
                    }
                });
            if (!persisted.Success)
            {
                SilentCatch.Note(
                    new InvalidOperationException(persisted.Error ?? "Document key persistence failed."),
                    "Document reference keys were not persisted because the managed commit boundary failed.");
            }
        }
    }

    private static int HighestKeyNumber(IEnumerable<string> descriptors)
    {
        var highest = 0;
        foreach (var descriptorPath in descriptors)
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(descriptorPath));
                var key = OptionalString(json.RootElement, "key");
                if (key != null && TryWorkbenchKeyNumber(key, null, out var number))
                    highest = Math.Max(highest, number);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                SilentCatch.Note(ex, "Document key floor skipped an unreadable descriptor.");
            }
        }
        return highest;
    }

    /// <summary>
    /// The writable checkout root and project record a new Dossier folder is
    /// created in (AGT-4761); null when the project's Wiki source is a
    /// read-only snapshot or the project is unknown.
    /// </summary>
    internal (string Root, ProjectRecord Project)? ResolveWritableProject(string projectName)
    {
        var root = ResolveWritableRoot(projectName);
        var project = ResolveProject(projectName);
        return root == null || project == null ? null : (root, project);
    }

    /// <summary>
    /// Issues the next <c>PROJECT-W&lt;n&gt;</c> key for a new descriptor under the
    /// same per-project gate and floor as the key backfill, so a created
    /// Dossier is born with its key (AGT-4761).
    /// </summary>
    internal string IssueDocumentKey(string root, ProjectRecord project)
    {
        var docsRoot = ContainedPath(root, "docs");
        lock (KeyAssignmentGates.GetOrAdd($"{project.Id}:{Path.GetFullPath(root)}", _ => new object()))
        {
            var descriptors = docsRoot != null && Directory.Exists(docsRoot)
                ? EnumerateWorkbenchDescriptors(docsRoot).ToList() : [];
            _registry.EnsureWorkbenchKeyFloor(project.Id, HighestKeyNumber(descriptors) + 1);
            return $"{project.ShortCode}-W{_registry.IssueNextWorkbenchKey(project.Id)}";
        }
    }

    /// <summary>
    /// True when <c>docs/&lt;id&gt;</c> exists or any Dossier folder under docs/
    /// already carries this id: a new Dossier never reuses an id.
    /// </summary>
    internal static bool IdTaken(string root, string id)
    {
        var docsRoot = ContainedPath(root, "docs");
        if (docsRoot == null) return true;
        var folder = ContainedPath(root, $"docs/{id}");
        if (folder == null || Directory.Exists(folder) || File.Exists(folder)) return true;
        return Directory.Exists(docsRoot) && EnumerateWorkbenchDescriptors(docsRoot).Any(path =>
            string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), id, PathComparison));
    }

    internal static string? ContainedRepositoryPath(string root, string rel) => ContainedPath(root, rel);

    internal static bool IsSafeId(string value) => SafeId(value);

    /// <summary>
    /// Recursively yields every <c>workbench.json</c> descriptor under docs/,
    /// skipping dot-directories, node_modules-like folders, the shared assets
    /// tree, and reparse points so a Workbench can live with its own theme.
    /// </summary>
    private static IEnumerable<string> EnumerateWorkbenchDescriptors(string docsRoot)
    {
        var stack = new Stack<string>();
        stack.Push(docsRoot);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files;
            string[] subdirs;
            try
            {
                if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                files = Directory.GetFiles(dir, "workbench.json");
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files) yield return f;
            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith(".", StringComparison.Ordinal)
                    || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("assets", StringComparison.OrdinalIgnoreCase))
                    continue;
                bool isReparse;
                try { isReparse = (new DirectoryInfo(sub).Attributes & FileAttributes.ReparsePoint) != 0; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (isReparse)
                {
                    // A symlinked / junctioned Workbench folder must be surfaced
                    // (and later refused by the ContainedPath guard) rather than
                    // silently skipped - never recurse through the reparse point.
                    var linkedDescriptor = Path.Combine(sub, "workbench.json");
                    if (File.Exists(linkedDescriptor)) yield return linkedDescriptor;
                    continue;
                }
                stack.Push(sub);
            }
        }
    }

    private WorkbenchListItem Invalid(string folder, string error, string entryPath, string? safePath = null) =>
        new(SafeId(folder) ? folder : "invalid-workbench", folder, "Descriptor needs repair.",
            "invalid", null, safePath != null && File.Exists(safePath)
                ? File.GetLastWriteTimeUtc(safePath)
                : _clock.GetUtcNow().UtcDateTime,
            entryPath, false, error, []);

    private WikiSourceContext? ResolveSource(string projectName) =>
        ProjectWikiSourceResolver.Resolve(projectName, _scanner, _registry, _git, _publication);

    private string? ResolveReadRoot(string projectName) => ResolveSource(projectName)?.BaseDir;

    private string? ResolveWritableRoot(string projectName)
    {
        var source = ResolveSource(projectName);
        return source?.Info.Writable == true ? source.BaseDir : null;
    }

    private ProjectRecord? ResolveProject(string projectName) =>
        ProjectWikiSourceResolver.ResolveProject(projectName, _scanner, _registry);

    /// <summary>
    /// The entry document of one catalogued Dossier, read from the given Wiki
    /// source without Git, for the Dossier item resolver (AGT-4756).
    /// </summary>
    internal static string? ReadEntryHtml(WikiSourceContext source, WorkbenchListItem item)
    {
        if (!item.Valid) return null;
        var full = ContainedPath(source.BaseDir, item.EntryPath);
        return full != null && File.Exists(full) ? ReadHtmlWithinLimit(full) : null;
    }

    /// <summary>
    /// The revision of a catalogued Dossier read from a Wiki source without
    /// Git: the fingerprint of its descriptor and entrypoint, the value the
    /// authoring writes compare (AGT-4761). Null when either file is missing.
    /// </summary>
    internal static string? RevisionOf(WikiSourceContext source, WorkbenchListItem item)
    {
        if (!item.Valid) return null;
        var entry = ContainedPath(source.BaseDir, item.EntryPath);
        if (entry == null || !File.Exists(entry)) return null;
        // The descriptor sits in the Dossier folder, which the entrypoint is in or below.
        for (var folder = Path.GetDirectoryName(entry); folder != null && folder.Length > source.BaseDir.Length;
             folder = Path.GetDirectoryName(folder))
        {
            if (!string.Equals(Path.GetFileName(folder), item.Id, StringComparison.Ordinal)) continue;
            var descriptor = Path.Combine(folder, "workbench.json");
            return File.Exists(descriptor) ? ComputeWorkbenchFingerprint(descriptor, entry) : null;
        }
        return null;
    }

    private static string? ContainedPath(string root, string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel)) return null;
        try
        {
            var rootFull = Path.GetFullPath(root);
            var rootPrefix = Path.EndsInDirectorySeparator(rootFull)
                ? rootFull
                : rootFull + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(rootFull,
                rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(rootPrefix, PathComparison)) return null;

            var current = rootFull;
            var segments = Path.GetRelativePath(rootFull, full)
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                if (!File.Exists(current) && !Directory.Exists(current)) continue;
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static bool IsHtmlWithinLimit(string path)
    {
        try { return new FileInfo(path).Length <= MaxHtmlBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? ReadHtmlWithinLimit(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxHtmlBytes) return null;
            using var buffer = new MemoryStream((int)Math.Min(stream.Length, MaxHtmlBytes));
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > MaxHtmlBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private int OpenDecisionCount(string entrypoint, string status, string? phase, string? lifecycleState)
    {
        if (status is "decided" or "documented" or "archived") return 0;
        if (status != "decision-pending" && phase != "decision-ready"
            && lifecycleState != "review-requested") return 0;
        try
        {
            var info = new FileInfo(entrypoint);
            if (_decisionCounts.TryGetValue(entrypoint, out var cached)
                && cached.Length == info.Length
                && cached.LastWriteUtc == info.LastWriteTimeUtc)
                return cached.Count;

            var html = ReadHtmlWithinLimit(entrypoint);
            // A pending legacy document without inline markup still represents
            // one Workbench-level gate. Once points exist, expose their exact
            // count so the queue can prioritize the operator's real workload.
            var count = Math.Max(1, WorkbenchDecisionPointCounter.Count(html ?? ""));
            _decisionCounts[entrypoint] = new(info.Length, info.LastWriteTimeUtc, count);
            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Dossier decision count fell back to its pending lifecycle gate.");
            return 1;
        }
    }

    /// <summary>
    /// The questions on the page of a goal without a recorded answer (AGT-5555).
    /// The page has no promotion decision that closes them, so each recorded
    /// answer closes its own question.
    /// </summary>
    private static int OpenGoalQuestions(string entrypoint, string status, int schema,
        IReadOnlyList<DocumentDecisionEntry>? entries, IReadOnlyList<WorkbenchDecisionResponse> recorded)
    {
        if (!GoalDocumentPolicy.TakesAnswers(GoalDocumentPolicy.Kind, status, schema)) return 0;
        var answered = GoalDocumentPolicy.Answered(recorded);
        if (entries != null)
            return entries.Count(entry => entry.Status == "open" && !answered.Contains(entry.Id)
                && !(entry.DecisionId is { } id && answered.Contains(id)));
        try
        {
            return WorkbenchDecisionPointCounter.Points(ReadHtmlWithinLimit(entrypoint) ?? "", includeDecided: false)
                .Count(point => !answered.Contains(point.Id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "The questions on the page of a goal could not be counted.");
            return 0;
        }
    }

    /// <summary>
    /// The recorded answers. A receipt from before AGT-5555 has one name and
    /// time for all of them, which then stand for each comment.
    /// </summary>
    private static List<WorkbenchDecisionResponse> ReadRecordedResponses(JsonElement descriptor)
    {
        if (!descriptor.TryGetProperty("decision", out var decision)
            || decision.ValueKind != JsonValueKind.Object
            || !decision.TryGetProperty("outcome", out var outcome)
            || outcome.GetString() != "record-only"
            || !decision.TryGetProperty("responses", out var responses)) return [];
        var recorded = responses.Deserialize<List<WorkbenchDecisionResponse>>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        var (by, at) = (OptionalString(decision, "confirmedBy"), OptionalString(decision, "confirmedAt"));
        return recorded.Select(response => response.CommentAt == null && response.SelectedOptionIds.Count > 0
            && !string.IsNullOrWhiteSpace(response.Comment) ? response with { CommentBy = by, CommentAt = at } : response).ToList();
    }

    private static bool ChangeTouchesPath(string changedPath, string targetPath)
    {
        var normalizedTarget = targetPath.Replace('\\', '/').TrimStart('/');
        var normalizedChange = changedPath.Replace('\\', '/').Trim().Trim('"');
        var renameSeparator = normalizedChange.LastIndexOf(" -> ", StringComparison.Ordinal);
        if (renameSeparator >= 0)
            normalizedChange = normalizedChange[(renameSeparator + 4)..].Trim().Trim('"');
        return normalizedChange.Equals(normalizedTarget, PathComparison)
            || normalizedChange.EndsWith('/')
                && normalizedTarget.StartsWith(normalizedChange, PathComparison);
    }

    private static bool SafeId(string value) => value.Length is > 0 and <= 80
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool TryWorkbenchKeyNumber(string key, string? shortCode, out int number)
    {
        number = 0;
        var trimmed = key.Trim();
        if (!string.Equals(key, trimmed, StringComparison.Ordinal)
            || !string.Equals(trimmed, trimmed.ToUpperInvariant(), StringComparison.Ordinal))
            return false;
        var separator = trimmed.LastIndexOf("-W", StringComparison.OrdinalIgnoreCase);
        if (separator <= 0) return false;
        var prefix = trimmed[..separator].ToUpperInvariant();
        if (!ShortCodeGenerator.ValidateFormat(prefix)) return false;
        if (shortCode != null
            && !string.Equals(prefix, shortCode, StringComparison.OrdinalIgnoreCase))
            return false;
        var tail = trimmed[(separator + 2)..];
        return tail.Length > 0
            && tail.All(char.IsAsciiDigit)
            && int.TryParse(tail, out number)
            && number > 0;
    }
    private static string RequiredString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new InvalidDataException($"{name} is required.");
    private static int RequiredInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed)
            ? parsed : throw new InvalidDataException($"{name} is required.");
    private static string? OptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string[] StringArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    /// <summary>
    /// Reads the optional <c>tags[]</c> of a descriptor. The shape is strict -
    /// an array of tag ids in the stable grammar - while membership in the
    /// registry is not checked here: a descriptor must not become invalid
    /// because a tag was retired after it was written.
    /// </summary>
    private static string[] ReadTags(JsonElement obj)
    {
        if (!obj.TryGetProperty("tags", out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("tags must be an array of tag ids.");
        var tags = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("tags must be an array of tag ids.");
            var id = item.GetString() ?? "";
            if (!AreaTaxonomy.IsValidId(id))
                throw new InvalidDataException($"Invalid tag id '{id}' in tags.");
            if (!tags.Contains(id, StringComparer.Ordinal)) tags.Add(id);
        }
        if (tags.Count > 50) throw new InvalidDataException("A Dossier carries at most 50 tags.");
        return [.. tags];
    }

    private static WorkbenchReviewProjection? ReadReview(JsonElement obj)
    {
        if (!obj.TryGetProperty("review", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("review must be an object.");
        var verdict = RequiredString(value, "verdict");
        if (!AllowedReviewVerdicts.Contains(verdict))
            throw new InvalidDataException($"Unsupported review verdict '{verdict}'.");
        var reviewedAt = RequiredString(value, "reviewedAt");
        if (!IsUtcLifecycleTimestamp(reviewedAt, out _))
            throw new InvalidDataException("review reviewedAt must be an ISO UTC timestamp ending in Z.");
        var reviewedBy = RequiredString(value, "reviewedBy");
        if (!WorkbenchReviewContracts.ValidReviewer(reviewedBy))
            throw new InvalidDataException("review reviewedBy must be Operator or a task key.");
        var note = RequiredString(value, "note");
        var supersededBy = StringArrayStrict(value, "supersededBy");
        var error = WorkbenchReviewContracts.Validate(verdict, supersededBy, note);
        if (error != null) throw new InvalidDataException($"Review {error}");
        return new WorkbenchReviewProjection(verdict, supersededBy, reviewedAt, reviewedBy, note);
    }

    private static string[] StringArrayStrict(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array
            || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new InvalidDataException($"{name} must be an array of strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    /// <summary>
    /// Projects a stored decision receipt. <paramref name="lifecycleState"/> is
    /// null for schema v1 descriptors, which have no lifecycle field: the
    /// receipt is then validated on its own terms and simply carries its
    /// provenance (above all the <c>operationId</c> the decision service needs
    /// to answer a retry idempotently). Everything else - shape, outcome,
    /// settled-state invariants - is the same contract for both schemas, so a
    /// receipt accepted on write is never rejected on the next read.
    /// </summary>
    private static WorkbenchDecisionProjection? ReadDecision(JsonElement obj, string? lifecycleState)
    {
        if (!obj.TryGetProperty("decision", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            if (lifecycleState is "decided" or "done")
                throw new InvalidDataException("Settled lifecycleState requires a decision receipt.");
            return null;
        }
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("decision must be an object or null.");

        var outcome = RequiredString(value, "outcome");
        if (outcome is not ("feature-spawn" or "archive" or "rework" or "record-only"))
            throw new InvalidDataException($"Unsupported decision outcome '{outcome}'.");
        var state = RequiredString(value, "state");
        if (state is not ("pending" or "failed" or "succeeded"))
            throw new InvalidDataException($"Unsupported decision state '{state}'.");
        var operationId = RequiredString(value, "operationId");
        if (!WorkbenchDecisionContracts.SafeOperationId(operationId))
            throw new InvalidDataException("decision operationId is malformed.");
        var preparedAt = RequiredString(value, "preparedAt");
        var preparedBy = RequiredString(value, "preparedBy");
        if (!IsUtcLifecycleTimestamp(preparedAt, out _))
            throw new InvalidDataException("decision preparedAt must be an ISO UTC timestamp ending in Z.");
        var sourceRevision = OptionalString(value, "sourceRevision");
        var sourceFingerprint = OptionalString(value, "sourceFingerprint");
        var sourceEntryFingerprint = OptionalString(value, "sourceEntryFingerprint");
        if (string.IsNullOrWhiteSpace(sourceRevision) && string.IsNullOrWhiteSpace(sourceFingerprint))
            throw new InvalidDataException("decision needs sourceRevision or sourceFingerprint.");
        if (sourceRevision != null
            && (sourceRevision.Length is < 7 or > 64 || !sourceRevision.All(Uri.IsHexDigit)))
            throw new InvalidDataException("decision sourceRevision is malformed.");
        if (sourceFingerprint != null
            && (sourceFingerprint.Length != 64 || !sourceFingerprint.All(Uri.IsHexDigit)))
            throw new InvalidDataException("decision sourceFingerprint is malformed.");
        if (sourceEntryFingerprint != null
            && (sourceEntryFingerprint.Length != 64 || !sourceEntryFingerprint.All(Uri.IsHexDigit)))
            throw new InvalidDataException("decision sourceEntryFingerprint is malformed.");
        var action = OptionalString(value, "action") ?? (outcome switch
        {
            "feature-spawn" => "created-card",
            "rework" => "rework-requested",
            "record-only" => "recorded",
            _ => "archived",
        });
        var cliType = OptionalString(value, "cliType");
        var model = OptionalString(value, "model");
        var thinkingLevel = OptionalString(value, "thinkingLevel");
        var confirmedAt = OptionalString(value, "confirmedAt");
        var confirmedBy = OptionalString(value, "confirmedBy");
        if ((confirmedAt == null) != (confirmedBy == null)
            || confirmedAt != null && !IsUtcLifecycleTimestamp(confirmedAt, out _))
            throw new InvalidDataException("decision confirmation provenance is malformed.");
        var decidedAt = OptionalString(value, "decidedAt");
        if (decidedAt != null && !IsUtcLifecycleTimestamp(decidedAt, out _))
            throw new InvalidDataException("decision decidedAt must be an ISO UTC timestamp ending in Z.");
        var reason = OptionalString(value, "reason");
        var failure = OptionalString(value, "failure");
        var request = OptionalString(value, "request");
        var revisionTaskKey = OptionalString(value, "revisionTaskKey");
        if (request is { Length: > 20_000 })
            throw new InvalidDataException("decision request is too long.");
        if (revisionTaskKey is { Length: > 100 })
            throw new InvalidDataException("decision revisionTaskKey is too long.");
        WorkbenchAgentRoute? routeChangedFrom = null;
        if (value.TryGetProperty("routeChangedFrom", out var routeValue))
        {
            if (routeValue.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("decision routeChangedFrom must be an object.");
            routeChangedFrom = new WorkbenchAgentRoute(
                OptionalString(routeValue, "cliType"),
                OptionalString(routeValue, "model"),
                OptionalString(routeValue, "thinkingLevel"));
        }
        var spawned = StringArray(value, "spawnedTaskKeys");
        List<WorkbenchDecisionResponse> responses = [];
        if (value.TryGetProperty("responses", out var responsesValue))
        {
            if (responsesValue.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("decision responses must be an array.");
            try
            {
                responses = responsesValue.Deserialize<List<WorkbenchDecisionResponse>>(
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("decision responses are malformed.", ex);
            }
            var responseError = WorkbenchDecisionContracts.ValidateResponses(
                responses,
                allowPartial: outcome is "rework" or "record-only");
            if (responseError != null)
                throw new InvalidDataException($"Decision {responseError}");
        }

        if (outcome == "archive" && string.IsNullOrWhiteSpace(reason))
            throw new InvalidDataException("Archive decision reason is required.");
        if (outcome == "archive" && value.TryGetProperty("taskDraft", out _))
            throw new InvalidDataException("Archive decisions cannot carry a task draft.");
        WorkbenchTaskDraft? parsedTaskDraft = null;
        if (outcome == "feature-spawn")
        {
            if (value.TryGetProperty("reason", out _))
                throw new InvalidDataException("Feature decisions cannot carry an archive reason.");
            if (!value.TryGetProperty("taskDraft", out var taskDraft)
                || taskDraft.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Feature decision taskDraft is required.");
            try
            {
                parsedTaskDraft = taskDraft.Deserialize<WorkbenchTaskDraft>(
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Feature decision taskDraft is malformed.", ex);
            }
            var draftError = parsedTaskDraft == null
                ? "task draft is missing."
                : WorkbenchDecisionContracts.ValidateTaskDraft(parsedTaskDraft);
            if (draftError != null)
                throw new InvalidDataException($"Feature decision {draftError}");
        }
        if (outcome == "rework")
        {
            if (value.TryGetProperty("taskDraft", out _))
                throw new InvalidDataException("Rework requests cannot carry a task draft.");
            if (string.IsNullOrWhiteSpace(request)
                && !responses.Any(response => !string.IsNullOrWhiteSpace(response.Comment)))
                throw new InvalidDataException("Rework requests need a request or a comment.");
            if (state != "pending")
                throw new InvalidDataException("Rework requests stay pending until a new revision lands.");
        }
        if (outcome == "record-only" && (value.TryGetProperty("taskDraft", out _)
            || spawned.Length != 0))
            throw new InvalidDataException("Record-only decisions cannot carry a task draft or spawned tasks.");
        if (state == "failed" && (confirmedAt == null || string.IsNullOrWhiteSpace(failure)))
            throw new InvalidDataException("Failed decision needs confirmation provenance and failure.");
        if (state == "succeeded")
        {
            if (confirmedAt == null || decidedAt == null)
                throw new InvalidDataException("Succeeded decision needs confirmation and decidedAt provenance.");
            // A settled feature decision may legitimately carry no spawned key:
            // the backend does not create cards, the client does it through the
            // existing task API and reports the keys back opportunistically
            // (AGT-2375). The receipt records the decision, not the card.
            if (outcome == "archive" && spawned.Length != 0)
                throw new InvalidDataException("Archive decisions cannot carry spawned task receipts.");
            var lifecycleMatches = outcome switch
            {
                "archive" => lifecycleState == "done",
                "record-only" => lifecycleState is "in-progress" or "review-requested" or "decided",
                _ => lifecycleState is "decided" or "documented",
            };
            if (lifecycleState != null && !lifecycleMatches)
                throw new InvalidDataException(outcome == "archive"
                    ? "Succeeded archive decision requires lifecycleState 'done'."
                    : outcome == "record-only"
                    ? "Record-only decision requires a current or accepted lifecycleState."
                    : "Succeeded feature decision requires lifecycleState 'decided' or 'documented'.");
        }
        else if (lifecycleState is "decided" or "documented" or "done")
        {
            throw new InvalidDataException("Pending or failed decisions must remain in a current lifecycle state.");
        }
        if (state != "succeeded" && (decidedAt != null || spawned.Length != 0))
            throw new InvalidDataException("Unsettled decisions cannot carry a settled receipt.");

        // Operator choices may be recorded before the Dossier's promotion decision.
        // Keep that receipt durable without consuming the promotion gate.
        if (outcome == "record-only") return null;

        return new WorkbenchDecisionProjection(
            outcome, state, operationId, sourceRevision, sourceFingerprint,
            preparedAt, preparedBy, confirmedAt, confirmedBy, decidedAt,
            reason, failure, spawned, responses, parsedTaskDraft,
            action, cliType, model, thinkingLevel, sourceEntryFingerprint)
        {
            Request = request,
            RevisionTaskKey = revisionTaskKey,
            RouteChangedFrom = routeChangedFrom,
        };
    }

    private static string[] DescriptorTaskKeys(JsonElement descriptor) =>
        StringArray(descriptor, "sourceTaskKeys")
            .Concat(StringArray(descriptor, "relatedTaskKeys"))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string StatusFromDecision(
        string lifecycleState, WorkbenchDecisionProjection? decision)
    {
        if (lifecycleState == "documented") return "documented";
        if (decision == null) return StatusFromLifecycle(lifecycleState);
        if (decision.State is "pending" or "failed") return "decision-pending";
        return decision.Outcome == "archive" ? "archived" : "decided";
    }

    private static string? DecisionStage(WorkbenchDecisionProjection? decision) =>
        decision switch
        {
            null => null,
            { State: "pending", ConfirmedAt: null } => "prepared",
            { State: "pending" } => "pending",
            { State: "failed" } => "failed",
            { State: "succeeded", Outcome: "archive" } => "archived",
            { State: "succeeded" } => "succeeded",
            _ => null,
        };

    internal static string ComputeDescriptorFingerprint(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal static string? ComputeEntryFingerprint(string entryPath)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entryPath))).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Dossier entrypoint fingerprint could not be read.");
            return null;
        }
    }

    internal static string? ComputeWorkbenchFingerprint(string descriptorPath, string entryPath)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(File.ReadAllBytes(descriptorPath));
            hash.AppendData([0]);
            hash.AppendData(File.ReadAllBytes(entryPath));
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly HashSet<string> AllowedLifecycleStates = new(StringComparer.Ordinal)
        { "in-progress", "review-requested", "decided", "documented", "done" };
    private static string StatusFromLifecycle(string state) => state switch
    {
        "in-progress" or "review-requested" => "active",
        "decided" => "decided",
        "documented" => "documented",
        "done" => "archived",
        _ => "invalid",
    };
    private static string UnsupportedPhaseFinding(string phase) =>
        $"Unsupported phase '{phase}' reads as absent; allowed phases are {string.Join(", ", AllowedPhaseNames)}.";
    private static string LifecycleFromStatus(string status, string? phase) => status switch
    {
        "decision-pending" => "review-requested",
        "decided" => "decided",
        "documented" => "documented",
        "archived" => "done",
        _ when phase == "decision-ready" => "review-requested",
        _ => "in-progress",
    };
    /// <summary>The entry format of a Dossier entrypoint, or null for one the catalogue does not render.</summary>
    internal static string? EntryFormatOf(string entrypoint) => Path.GetExtension(entrypoint).ToLowerInvariant() switch
    {
        ".html" or ".htm" => DossierEntryFormats.Html,
        ".md" or ".markdown" => DossierEntryFormats.Markdown,
        _ => null,
    };

    /// <summary>The schema v1 status history: entries with a state, an editor and a UTC time; others are skipped.</summary>
    private static List<WikiLifecycleHistoryEntry> OptionalLifecycleHistory(JsonElement obj)
    {
        if (!obj.TryGetProperty("lifecycleHistory", out var value) || value.ValueKind != JsonValueKind.Array) return [];
        var result = new List<WikiLifecycleHistoryEntry>();
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var state = OptionalString(entry, "state");
            var editedAt = OptionalString(entry, "editedAt");
            if (string.IsNullOrWhiteSpace(state) || editedAt == null || !IsUtcLifecycleTimestamp(editedAt, out _)) continue;
            result.Add(new(state, OptionalString(entry, "editedBy"), editedAt, OptionalString(entry, "note")));
        }
        return result;
    }

    private static List<WikiLifecycleHistoryEntry> RequiredLifecycleHistory(
        JsonElement obj, string currentState, string currentEditor, string currentEditedAt)
    {
        if (!obj.TryGetProperty("lifecycleHistory", out var value)
            || value.ValueKind != JsonValueKind.Array
            || value.GetArrayLength() == 0)
            throw new InvalidDataException("lifecycleHistory needs at least one entry.");
        var result = new List<WikiLifecycleHistoryEntry>();
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Every lifecycleHistory entry must be an object.");
            var state = RequiredString(entry, "state");
            var editedBy = RequiredString(entry, "editedBy");
            var editedAt = RequiredString(entry, "editedAt");
            if (!AllowedLifecycleStates.Contains(state))
                throw new InvalidDataException($"Unsupported lifecycleHistory state '{state}'.");
            if (!IsUtcLifecycleTimestamp(editedAt, out _))
                throw new InvalidDataException("lifecycleHistory editedAt must be an ISO UTC timestamp ending in Z.");
            result.Add(new(state, editedBy, editedAt, OptionalString(entry, "note")));
        }
        var latest = result[^1];
        if (latest.State != currentState || latest.EditedBy != currentEditor || latest.EditedAtUtc != currentEditedAt)
            throw new InvalidDataException("The latest lifecycleHistory entry must match lifecycleState, editedBy, and editedAt.");
        return result;
    }

    private WorkbenchListItem WithDocumentation(
        WorkbenchListItem item,
        IReadOnlyList<DossierMember> members,
        TaskReferenceIndex referenceIndex)
    {
        var references = new Dictionary<string, WorkbenchDocumentationReference>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var key in item.SourceTaskKeys
                     .Concat(item.RelatedTaskKeys)
                     .Concat(item.Decision?.SpawnedTaskKeys ?? []))
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var normalized = key.Trim();
            var task = referenceIndex.Resolve(normalized);
            references[normalized] = new WorkbenchDocumentationReference(
                normalized,
                Exists: task != null,
                Terminal: task != null && WaitsOnEvaluator.IsFulfilledState(task.State),
                Lane: task?.State);
        }

        // Promoted slices are assigned through task.json dossier or the
        // concept promotion ledger only (AGT-3837).
        foreach (var member in members)
        {
            var key = (member.Task.Key ?? member.Task.Id).Trim();
            if (key.Length == 0) continue;
            references[key] = new WorkbenchDocumentationReference(
                key,
                Exists: true,
                Terminal: WaitsOnEvaluator.IsFulfilledState(member.Task.State),
                Lane: member.Task.State);
        }

        if (!string.IsNullOrWhiteSpace(item.Key))
        {
            foreach (var link in referenceIndex.Dependents(item.Key, TaskReferenceKinds.Workbenches))
            {
                var key = (link.SourceKey ?? link.SourceJobId).Trim();
                if (key.Length == 0) continue;
                references[key] = new WorkbenchDocumentationReference(
                    key,
                    Exists: true,
                    Terminal: WaitsOnEvaluator.IsFulfilledState(link.SourceState),
                    Lane: link.SourceState);
            }
        }

        var documentation = WorkbenchDocumentationPolicy.Evaluate(item.Status, references.Values);
        var stored = item.State == null ? null : DocumentLifecycleMap.Find(item.Kind, item.State);
        return item with
        {
            Documentation = documentation,
            ReviewDue = ReviewDue(item.Review, references, referenceIndex),
            Derived = stored == null ? null : DocumentLifecycleMap.Derive(
                item.Kind,
                stored,
                item.Status,
                item.Review?.Verdict,
                documentation.TotalCount - documentation.MissingCount,
                documentation.TerminalCount),
        };
    }

    /// <summary>The team member's title; the id when the team member is not in the catalogue.</summary>
    private string TeamMemberTitle(string id) => _teamMembers?.Find(id)?.Descriptor.Title ?? id;

    private bool ReviewDue(
        WorkbenchReviewProjection? review,
        IReadOnlyDictionary<string, WorkbenchDocumentationReference> references,
        TaskReferenceIndex referenceIndex)
    {
        if (review == null) return false;
        if (!DateTimeOffset.TryParse(review.ReviewedAt, out var reviewedAt)) return false;
        var cards = references.Keys.Select(key =>
        {
            var task = referenceIndex.Resolve(key);
            return new WorkbenchReviewRelatedCard(
                task != null,
                task?.State,
                task?.EnteredLaneAt ?? default);
        }).ToArray();
        return WorkbenchReviewPolicy.IsDue(reviewedAt, _clock.GetUtcNow(), _reviewDueDays, cards);
    }

    private static bool IsUtcLifecycleTimestamp(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        return value.EndsWith('Z')
            && DateTimeOffset.TryParse(value, out parsed)
            && parsed.Offset == TimeSpan.Zero;
    }
}

public record WorkbenchCatalogue(string ProjectName, bool IncludesHistory, int Count, List<WorkbenchListItem> Items);
public record WorkbenchListItem(string Id, string Title, string Summary, string Status, string? Phase,
    DateTime UpdatedAtUtc, string EntryPath, bool Valid, string? Error, string[] SourceTaskKeys)
{
    public DateTime? CreatedAtUtc { get; init; }
    public string? Key { get; init; }
    /// <summary><c>html</c> or <c>markdown</c>: how the Studio renders the entrypoint.</summary>
    public string EntryFormat { get; init; } = DossierEntryFormats.Html;
    public string Pattern { get; init; } = ArticlePatterns.Concept;
    /// <summary>
    /// AGT-2803: the descriptor's <c>tags[]</c>, area and facet ids from the
    /// project's tag vocabulary. Reads are lenient (an id that later leaves the
    /// registry renders as a ghost chip); writes go through
    /// <see cref="WorkbenchTagService"/>, which refuses unknown ids.
    /// </summary>
    public string[] Tags { get; init; } = [];
    public string? TaggingStatus { get; init; }
    /// <summary>
    /// AGT-4768: keys of the goals this Dossier contributes to, from the
    /// descriptor's optional <c>goals[]</c>. Written by <see cref="WorkbenchGoalService"/>.
    /// </summary>
    public string[] Goals { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] DescriptorSourceTaskKeys { get; init; } = [];
    public string[] RelatedTaskKeys { get; init; } = [];
    /// <summary>Cards whose primary task.dossier points at this Dossier.</summary>
    public string[] LinkedTaskKeys { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ConceptImplementationTask> ImplementationTasks { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] ImplementationTaskKeys { get; init; } = [];
    public string? LifecycleState { get; init; }
    public string? EditedBy { get; init; }
    public List<WikiLifecycleHistoryEntry>? LifecycleHistory { get; init; }
    public WorkbenchDecisionProjection? Decision { get; init; }
    public string? DecisionStage { get; init; }
    /// <summary>
    /// Open entries in the descriptor. Older documents use the inline
    /// decision points or the document's pending lifecycle gate.
    /// </summary>
    public int OpenDecisionCount { get; init; }
    public int AssumedDecisionCount { get; init; }
    public IReadOnlyList<DocumentDecisionEntry>? DecisionEntries { get; init; }
    public string? DecisionRevision { get; init; }
    public List<WorkbenchDecisionResponse> RecordedResponses { get; init; } = [];
    public WorkbenchDocumentationProjection? Documentation { get; init; }
    public WorkbenchReviewProjection? Review { get; init; }
    /// <summary>
    /// AGT-5238: descriptor problems that do not invalidate the Dossier, such
    /// as an unsupported <c>phase</c> that the catalogue reads as absent.
    /// </summary>
    public string[] Findings { get; init; } = [];
    public bool ReviewDue { get; init; }
    /// <summary>Document kind (plan, decision, research, guide, story, goal) from <see cref="DossierKinds"/>; null when unset or unknown.</summary>
    public string? Kind { get; init; }
    public string? KindLabel => DocumentLifecycleMap.KindLabel(Kind);
    /// <summary>The stored state in the kind's vocabulary; null for an invalid descriptor.</summary>
    public string? State { get; init; }
    public string? StateLabel => State == null ? null : DocumentLifecycleMap.StateLabel(Kind, State);
    /// <summary>The board column of the stored state.</summary>
    public string? Column => State == null ? null : DocumentLifecycleMap.Find(Kind, State)?.Column;
    public string? ColumnLabel => Column == null ? null : DocumentLifecycleMap.ColumnLabel(Column);
    [System.Text.Json.Serialization.JsonIgnore]
    public DocumentStateDerivation? Derived { get; init; }
    /// <summary>The state the cards, decisions and review suggest; a hint, never written.</summary>
    public string? DerivedState => Derived?.State;
    public string? DerivedStateLabel => Derived?.Label;
    public string? DerivedColumn => Derived?.Column;
    public string? DerivedReason => Derived?.Reason;
    /// <summary>True when the stored and the derived state differ: the Studio shows <c>check</c>.</summary>
    public bool StateCheck => State != null && Derived != null && Derived.State != State;
    /// <summary>Owner team member id and the team member's title.</summary>
    public string? Owner { get; init; }
    public string? OwnerTitle { get; init; }
    public string[] Contributors { get; init; } = [];
    public string[] ContributorTitles { get; init; } = [];
}
public sealed record WorkbenchReviewProjection(
    string Verdict,
    string[] SupersededBy,
    string ReviewedAt,
    string ReviewedBy,
    string Note);
public record WorkbenchTaskReferences(
    string ProjectName,
    string WorkbenchKey,
    string WorkbenchId,
    string[] LegacyTaskKeys,
    IReadOnlyList<TaskReferenceLink> Items);
public sealed record WorkbenchOverviewItem(string ProjectName, WorkbenchListItem Workbench);
public sealed record WorkbenchOverview(
    string? ProjectName,
    int Count,
    int CurrentCount,
    int HistoryCount,
    List<WorkbenchOverviewItem> Items)
{
    public IReadOnlyList<DocumentColumn> Columns => DocumentLifecycleMap.Columns;
    public IReadOnlyList<DocumentKindDefinition> Kinds => DocumentLifecycleMap.Kinds;
    public IReadOnlyList<DocumentStateOption> UnsetKindStates => DocumentLifecycleMap.StatesFor(null);
}
public record WorkbenchDocument(WorkbenchListItem Workbench, string Html, string? Branch, string? Revision,
    bool WorkingTreeModified, string? Fingerprint, string? EntryFingerprint)
{
    public DossierCardList? Cards { get; init; }
    /// <summary>The card a rework request would run its revision on (AGT-3703).</summary>
    public WorkbenchRevisionCard? RevisionCard { get; init; }
    public WorkbenchRevisionRoundResult? RevisionRound { get; init; }
    /// <summary>Whether Create implementation cards can work for this Dossier (AGT-3875).</summary>
    public WorkbenchPromotion? Promotion { get; init; }
    /// <summary>The states the document's kind allows, for the state menu.</summary>
    public IReadOnlyList<DocumentStateOption>? States { get; init; }
}

public sealed record WorkbenchDecisionProjection(
    string Outcome,
    string State,
    string OperationId,
    string? SourceRevision,
    string? SourceFingerprint,
    string PreparedAt,
    string PreparedBy,
    string? ConfirmedAt,
    string? ConfirmedBy,
    string? DecidedAt,
    string? Reason,
    string? Failure,
    string[] SpawnedTaskKeys,
    List<WorkbenchDecisionResponse> Responses,
    WorkbenchTaskDraft? TaskDraft,
    string? Action,
    string? CliType,
    string? Model,
    string? ThinkingLevel,
    string? SourceEntryFingerprint)
{
    /// <summary>The owner's free-text rework request (AGT-3703).</summary>
    public string? Request { get; init; }
    /// <summary>The card a rework request asked to run the revision.</summary>
    public string? RevisionTaskKey { get; init; }
    /// <summary>
    /// The revision card's route before a rework round that changed it; the
    /// receipt's own route is the one the owner confirmed (AGT-3838).
    /// </summary>
    public WorkbenchAgentRoute? RouteChangedFrom { get; init; }
}

internal sealed record WorkbenchMutationSnapshot(
    string Root,
    string DescriptorPath,
    string DescriptorRelPath,
    string EntryPath,
    string EntryRelPath,
    JsonObject Descriptor,
    int SchemaVersion,
    string DescriptorFingerprint,
    string? Fingerprint,
    string? Revision,
    bool Dirty,
    WorkbenchListItem Item);
