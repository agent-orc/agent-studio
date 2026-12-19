using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.StudioData;

/// <summary>One goal or rule file of a project in the data repository, with its file version.</summary>
internal sealed record StudioProjectFile(string Name, string Path, string Content, string Version);

/// <summary>
/// The goals and rules of one project at one validated data commit. Until the project's
/// migration commit exists (<see cref="Migrated"/> is false), readers add the legacy files
/// of the project repository for names the data repository does not hold.
/// </summary>
internal sealed record StudioProjectView(StudioDataSnapshot Snapshot, bool Migrated,
    IReadOnlyDictionary<string, StudioProjectFile> Goals, IReadOnlyDictionary<string, StudioProjectFile> Rules);

/// <summary>
/// Goals and rules for agents per project in the installation data repository (AGT-4983).
/// Reads take the validated snapshot with its file versions; a read request starts no Git.
/// The migration copies the legacy project files once and removes them from the project.
/// </summary>
public sealed partial class StudioProjectData
{
    private readonly StudioDataRepository data;
    private readonly ProjectRegistry projects;
    private readonly TaskScannerService scanner;
    private readonly GitService git;
    private readonly ManagedRepositoryMutationService mutations;
    private readonly ILogger<StudioProjectData> logger;

    internal StudioProjectData(StudioDataRepository data, ProjectRegistry projects, TaskScannerService scanner,
        GitService git, ManagedRepositoryMutationService mutations, ILogger<StudioProjectData> logger)
    {
        this.data = data;
        this.projects = projects;
        this.scanner = scanner;
        this.git = git;
        this.mutations = mutations;
        this.logger = logger;
    }

    internal StudioDataRepository Data => data;

    internal sealed record Scope(string ProjectId, string WorkspaceId, string? LegacyRoot)
    {
        public string Receipt => StudioProjectDataPaths.Receipt(WorkspaceId, ProjectId);
        public string GoalPath(string key) => StudioProjectDataPaths.Goal(WorkspaceId, ProjectId, key);
        public string RulePath(string id) => StudioProjectDataPaths.Rule(WorkspaceId, ProjectId, id);
    }

    internal Scope ScopeOf(ProjectRecord project)
    {
        var entry = scanner.GetWatchPaths().FirstOrDefault(path =>
            WatchPathComparison.PathsEqual(path.Path, project.StorageLocation));
        var root = ProjectRepoResolver.Resolve(project, entry);
        return new(project.Id, project.WorkspaceId,
            root is not null && GitRefFiles.GitDirectory(root) is not null ? Path.GetFullPath(root) : null);
    }

    /// <summary>
    /// The current validated snapshot. Inside a read request it is the published snapshot,
    /// which the data worker keeps fresh; elsewhere the local branch is observed.
    /// </summary>
    internal StudioDataSnapshot Snapshot()
    {
        if (!data.Exists) return StudioDataSnapshot.Empty;
        return GitReadRequestGuard.Current is null ? data.Observe() : Published();
    }

    /// <summary>The published snapshot that the data worker keeps fresh; it never starts Git.</summary>
    internal StudioDataSnapshot Published() => !data.Exists ? StudioDataSnapshot.Empty
        : data.Published ?? throw new IOException("The Studio data repository is warming.");

    internal StudioProjectView View(ProjectRecord project) => View(Snapshot(), project.WorkspaceId, project.Id);

    internal static StudioProjectView View(StudioDataSnapshot snapshot, string workspace, string project)
    {
        var goalFolder = StudioProjectDataPaths.GoalFolder(workspace, project) + "/";
        var ruleFolder = StudioProjectDataPaths.RuleFolder(workspace, project) + "/";
        var goals = new Dictionary<string, StudioProjectFile>(StringComparer.Ordinal);
        var rules = new Dictionary<string, StudioProjectFile>(StringComparer.Ordinal);
        foreach (var (path, content) in snapshot.Files)
        {
            if (!snapshot.Versions.TryGetValue(path, out var version)) continue;
            if (path.StartsWith(goalFolder, StringComparison.Ordinal) && StudioProjectDataPaths.GoalKey(path) is { } key)
                goals[key] = new(key, path, content, version);
            else if (path.StartsWith(ruleFolder, StringComparison.Ordinal) && StudioProjectDataPaths.RuleId(path) is { } id)
                rules[id] = new(id, path, content, version);
        }
        return new(snapshot, snapshot.Files.ContainsKey(StudioProjectDataPaths.Receipt(workspace, project)), goals, rules);
    }

    /// <summary>
    /// The rule files of a project for prompt assembly: the data repository files with their
    /// file versions, and until migration the legacy files of <paramref name="legacyRoot"/>
    /// whose id the data repository does not hold. A project without rule files of its own
    /// leaves the shipped defaults alone.
    /// </summary>
    internal ProjectRuleFiles Rules(string? projectName, string? legacyRoot) => Rules(projectName, legacyRoot, Snapshot);

    /// <summary>The rule files of a project from the published snapshot, for read requests.</summary>
    internal ProjectRuleFiles PublishedRules(string? projectName, string? legacyRoot) => Rules(projectName, legacyRoot, Published);

    private ProjectRuleFiles Rules(string? projectName, string? legacyRoot, Func<StudioDataSnapshot> snapshot)
    {
        var project = projectName is null ? null : projects.FindByIdOrDisplayName(projectName);
        if (project is null) return PromptRuleCatalogue.ReadCheckout(legacyRoot);
        StudioProjectView view;
        try { view = View(snapshot(), project.WorkspaceId, project.Id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Project rules for {Project} could not be read from the Studio data repository.", project.Id);
            return new([], [new("project-rule-source-unreadable", StudioProjectDataPaths.RuleFolder(project.WorkspaceId, project.Id),
                error.Message)]);
        }
        var files = view.Rules.Values.Select(file => new ProjectRuleFile(file.Name, file.Path,
            StudioProjectDataPaths.LegacyRule(file.Name), PromptRuleCatalogue.StrictUtf8.GetBytes(file.Content), file.Version)).ToList();
        if (view.Migrated) return new(files, []);
        var legacy = PromptRuleCatalogue.ReadCheckout(legacyRoot);
        files.AddRange(legacy.Files.Where(file => !view.Rules.ContainsKey(file.Id)));
        return new(files, legacy.Warnings);
    }
}
