using AgentStudio.Deploy;
using AgentStudio.Docs;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;

namespace AgentStudio.Operator;

/// <summary>
/// Joins what is known of one card for <c>GET /api/operator/cards/{key}/brief</c>:
/// the resident card, its timeline, its report and the deploy records. It
/// starts no Git and never refreshes the task index.
/// </summary>
internal sealed class OperatorCardBriefReader(TaskScannerService scanner, TimelineLog timeline, PipelineExecutionLog pipeline,
    TaskLiveStatusProjection liveStatus, TaskListGitProjectionCache gitProjection, ProjectSettingsService projectSettings,
    InstanceDeployService instance, DeployStore deployments, ProjectDocsService docs, ProjectRegistry projects,
    WorkspaceRegistry workspaces, WorkspaceSettingsService workspaceSettings, TimeProvider clock, ILogger<OperatorCardBriefReader> logger)
{
    private const int ReportBytes = 16 * 1024;

    /// <summary>The card as the page shows it. The caller checked that the reader may open it.</summary>
    public OperatorCardBriefResponse Read(HttpContext context, TaskInfo card)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var unavailable = new List<string>();
        var allowed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Allows(string project) => allowed.TryGetValue(project, out var allows) ? allows
            : allowed[project] = ProjectAccessAuthorization.AllowsTasks(context, [project], IamPermissions.ProjectRead, projects);

        var references = scanner.GetCoreReferenceIndex();
        var text = new TeamBriefText(key => Name(key, references, Allows));
        var key = CodingCapacityProjection.Key(card);
        var project = projects.FindByStorageLocation(card.WatchPath) ?? projects.FindByIdOrDisplayName(card.ProjectName);

        var ledger = Part("steps", () => timeline.ReadAll(card.FolderPath), unavailable) ?? [];
        var finishedAt = CompletionAnchors.CompletedAt(card, CompletionAnchors.Find(ledger));
        var version = finishedAt is null ? null : Part("version", () => Version(card.ProjectName, key), unavailable);
        var facts = new NowCardFacts(card, "", card.State is TaskStates.Progress or TaskStates.AutoReview
            ? liveStatus.BuildLookup([card], publishedRunnerStatus: true).GetValueOrDefault(card.TaskKey) : null,
            Part("steps", () => pipeline.Read(card.FolderPath), unavailable));
        var delivered = LaneOrder.Level(card.State) >= LaneOrder.Level(TaskStates.AutoReview);
        var result = !delivered ? null : Part("result", () => OperatorCardBriefProjection.Result(Report(card, "status.md"),
            Report(card, Path.Combine(TaskPaths.ResultsDirName, "status.md")), text), unavailable);
        var pictures = delivered ? Part("result", () => Pictures(context, card, project), unavailable) ?? [] : [];

        return new(now, (Part("timeZone", () => OperatorNowReader.Zone(workspaces, workspaceSettings), unavailable) ?? TimeZoneInfo.Utc).Id,
            key, text.Title(card.Title), project?.DisplayName ?? card.ProjectName,
            OperatorCardBriefProjection.State(card.State, finishedAt, version is not null),
            OperatorNowProjection.Running(facts, now) is not null, OperatorCardBriefProjection.Summary(card, text),
            OperatorCardBriefProjection.Steps(facts, ledger, finishedAt, now),
            WaitsOnEvaluator.IsFulfilledState(card.State) ? [] : Part("waitsFor", () => Waits(card, references, text, Allows), unavailable) ?? [],
            result, pictures.Take(OperatorCardBriefProjection.MaxPictures).ToArray(), pictures.Count, version, unavailable.Distinct().ToArray());
    }

    private CardBriefVersion? Version(string project, string key)
        => instance.Overlay(project) is { } studio ? OperatorCardBriefProjection.Version(key, studio)
            : OperatorCardBriefProjection.Version(key, deployments.ReadReleaseRecords(project), deployments.ReadDeployments(project));

    /// <summary>The cards this one has to wait for. A card the reader may not open is counted and not named.</summary>
    private CardBriefWait[] Waits(TaskInfo card, TaskReferenceIndex references, TeamBriefText text, Func<string, bool> allows)
    {
        if (card.References.DependsOn.Count == 0) return [];
        var integration = gitProjection.ReadDependencyIntegration(references.DependencyTargets([card]));
        return references.EvaluateWaitsOn(card, integration, projectSettings.Get(card.ProjectName).IntegrationBranch).Items
            .Where(item => !item.Fulfilled).Take(OperatorCardBriefProjection.MaxWaits)
            .Select(item => references.Resolve(item.Key) is { } target && allows(target.ProjectName)
                ? new CardBriefWait(CodingCapacityProjection.Key(target), text.Title(target.Title),
                    item.WaitingForRelease ? CardBriefStates.WaitsForRelease
                        : OperatorCardBriefProjection.State(target.State, target.EnteredLaneAt, live: false))
                : new CardBriefWait(null, null, null)).ToArray();
    }

    private static IReadOnlyList<string> Pictures(HttpContext context, TaskInfo card, ProjectRecord? project)
        => project is null ? [] : (DecisionDeskDelivery.Results(card, path => DecisionDeskReadModel.TaskUrl(project, card, path), context).Value
                ?? throw new IOException("The result files could not be listed."))
            .Where(file => DecisionDeskDelivery.IsPicture(file.Path)).Select(file => file.Link.Href).ToArray();

    private static string? Report(TaskInfo card, string name)
    {
        var path = Path.Combine(card.FolderPath, name);
        return File.Exists(path) ? BoundedFileRead.ReadHeadText(path, ReportBytes) : null;
    }

    /// <summary>What a key in a text names, so the reader sees a title instead of the key.</summary>
    private TeamBriefName? Name(string key, TaskReferenceIndex references, Func<string, bool> allows)
    {
        if (references.Resolve(key) is { } card)
            return new(TeamBriefTargets.Card, allows(card.ProjectName) ? DecisionShortText.Plain(card.Title) : null);
        var dash = key.IndexOf('-');
        if (projects.FindByShortCode(key[..dash]) is not { } project) return null;
        return key[dash + 1] switch
        {
            'G' => new(TeamBriefTargets.Goal, null),
            'W' => new(TeamBriefTargets.Document, !allows(project.DisplayName) ? null : docs.GetPublishedWikiWorkbenches(project.Id)
                .FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))?.Title),
            _ => new(TeamBriefTargets.Card, null),
        };
    }

    private T? Part<T>(string name, Func<T?> read, List<string> unavailable) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "operator-card-part-unavailable part={Part}", name);
            unavailable.Add(name);
            return null;
        }
    }
}
